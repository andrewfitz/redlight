#Requires -Version 5.1
# Use a disposable local user account. Full verification requires an unlocked desktop.
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Archive,
    [string]$EvidencePath,
    [string]$SetupExe,
    [switch]$Headless,
    [switch]$ManualPhysical
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# The physical kit puts its launcher beside this script. Direct invocation from the kit always requires consent.
if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'Run-Redlight-Physical-Check.cmd') -PathType Leaf) {
    $ManualPhysical = $true
}
$archivePath = (Resolve-Path -LiteralPath $Archive).Path
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    $windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, '-Archive', $archivePath)
    if ($EvidencePath) { $arguments += @('-EvidencePath', $EvidencePath) }
    if ($SetupExe) { $arguments += @('-SetupExe', (Resolve-Path -LiteralPath $SetupExe).Path) }
    if ($Headless) { $arguments += '-Headless' }
    if ($ManualPhysical) { $arguments += '-ManualPhysical' }
    & $windowsPowerShell @arguments
    if ($LASTEXITCODE -ne 0) { throw "Installer verification exited with $LASTEXITCODE." }
    return
}
$localAppData = [Environment]::GetFolderPath('LocalApplicationData')
$installed = Join-Path $localAppData 'Programs\Redlight'
$backup = $installed + '.backup'
$stage = $installed + '.staging'
$tombstone = $installed + '.uninstall'
$launcher = Join-Path (Split-Path -Parent $installed) 'Redlight.Uninstall.ps1'
$recoveryLauncher = Join-Path (Split-Path -Parent $installed) 'Redlight.Recover.ps1'
$recoveryRunName = 'Redlight.SetupRecovery'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$approvalKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Redlight'
$appPathKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\App Paths\redlight.exe'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Redlight.lnk'
$resetShortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Redlight - Reset display.lnk'
$shell = Join-Path $installed 'RedlightShell.exe'
$hostExe = Join-Path $installed 'Redlight.Host.exe'
$cli = Join-Path $installed 'redlight.exe'
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
$packageName = [IO.Path]::GetFileNameWithoutExtension($archivePath)
if ($packageName -notmatch '^Redlight-(\d+\.\d+\.\d+)-win-(arm64|x64)$') {
    throw 'Pass a ZIP produced by package-redlight.ps1.'
}
$version = $Matches[1]
$architecture = $Matches[2]
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ("Redlight.InstallTest." + [Guid]::NewGuid().ToString('N'))
$previousProfile = $env:REDLIGHT_PROFILE_DIR
$ownsInstallation = $false
$identity = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$testMutex = [Threading.Mutex]::new($false, "Global\Redlight.InstallTest.$identity")
$acquired = $false
$results = [ordered]@{
    passed = $false
    date = (Get-Date).ToString('o')
    archive = $archivePath
    installed = $installed
    powerShell = $PSVersionTable.PSVersion.ToString()
    headless = $Headless.IsPresent
    registeredUninstalls = [ordered]@{}
}

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function Get-VerifiedPhysicalFile([string]$Path) {
    $file = Get-Item -LiteralPath $Path
    $sidecar = Get-Item -LiteralPath "$($file.FullName).sha256"
    foreach ($entry in $file, $sidecar) {
        Assert-True (!$entry.PSIsContainer -and !($entry.Attributes -band [IO.FileAttributes]::ReparsePoint)) `
            "Expected an ordinary file at $($entry.FullName)."
    }
    $digest = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    $published = (Get-Content -LiteralPath $sidecar.FullName -Raw).TrimEnd()
    Assert-True ($published -ieq "$digest  $($file.Name)" -and $published.EndsWith("  $($file.Name)", [StringComparison]::Ordinal)) `
        "SHA256 or name differs from the sidecar for $($file.Name)."
    $digest.ToLowerInvariant()
}

function Assert-PhysicalSetupPayload([string]$ArchivePath, [string]$InstallerPath, [string]$ArchiveSha256) {
    # The shipped Inno wizard embeds the ZIP verbatim with nocompression.
    $archive = [IO.BinaryReader]::new([IO.File]::OpenRead($ArchivePath))
    $setup = [IO.BinaryReader]::new([IO.File]::OpenRead($InstallerPath))
    $digest = [Security.Cryptography.SHA256]::Create()
    try {
        $length = $archive.BaseStream.Length
        $header = $archive.ReadBytes(128)
        Assert-True ($header.Length -eq 128) 'The kit ZIP is too short.'
        $encoding = [Text.Encoding]::GetEncoding(28591)
        $needle = $encoding.GetString($header)
        $start = 0L
        $buffer = New-Object byte[] (1MB)
        while ($start -le $setup.BaseStream.Length - $length) {
            $setup.BaseStream.Position = $start
            $chunk = $setup.ReadBytes(1MB)
            $found = $encoding.GetString($chunk).IndexOf($needle, [StringComparison]::Ordinal)
            if ($found -lt 0) {
                $start += $chunk.Length - $header.Length + 1
                continue
            }
            $offset = $start + $found
            if ($offset -gt $setup.BaseStream.Length - $length) { break }
            $setup.BaseStream.Position = $offset
            $digest.Initialize()
            $remaining = $length
            while ($remaining -gt 0) {
                $count = $setup.BaseStream.Read($buffer, 0, [int][Math]::Min($remaining, $buffer.Length))
                Assert-True ($count -gt 0) 'Setup ended before its embedded ZIP was read.'
                [void]$digest.TransformBlock($buffer, 0, $count, $buffer, 0)
                $remaining -= $count
            }
            [void]$digest.TransformFinalBlock([byte[]]@(), 0, 0)
            if ([BitConverter]::ToString($digest.Hash).Replace('-', '') -ieq $ArchiveSha256) { return }
            $start = $offset + 1
        }
        throw 'Setup does not embed the exact kit ZIP. Download both files from the same build.'
    } finally { $digest.Dispose(); $setup.Dispose(); $archive.Dispose() }
}

function Confirm-ManualPhysicalSetup([string]$SetupName) {
    Write-Host 'This test installs, reinstalls, and removes a disposable Redlight copy in this account. Use a fresh account and keep this desktop unlocked.'
    if ($SetupName -clike '*-unsigned.exe') { Write-Host 'This is an unsigned development build. Continue only if you trust its source.' }
    Assert-True ((Read-Host 'Type TEST SETUP to approve installing and removing the fixture') -ceq 'TEST SETUP') 'Setup lifecycle test declined.'
}

function Assert-ManualPhysicalState {
    Assert-True (!$previousProfile -and ![Environment]::GetEnvironmentVariable('REDLIGHT_PROFILE_DIR', 'User') -and
        ![Environment]::GetEnvironmentVariable('REDLIGHT_PROFILE_DIR', 'Machine')) 'A Redlight profile override already exists.'
    foreach ($path in @((Join-Path $localAppData 'Redlight'),
            (Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'Redlight'), "$launcher.pending",
            'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Cinesomatic.Redlight_is1')) {
        Assert-True (!(Test-Path -LiteralPath $path)) "Existing Redlight state at $path. Use a fresh disposable Windows account."
    }
    $saved = @(Get-ChildItem -LiteralPath $installParent -Filter 'Redlight.saved-*' -Force -ErrorAction SilentlyContinue)
    Assert-True (!$saved.Count) 'Saved Redlight installation files already exist.'
    $userPath = Get-RawUserPath
    Assert-True (!$userPath -or $installed -notin ($userPath.Value -split ';')) 'The user PATH already points to Redlight.'
    $active = @(Get-Process -Name redlight -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session)
    Assert-True (!$active.Count) 'A Redlight command is active in this session.'
}

function Invoke-StandaloneSetup([bool]$AllowUnsigned, [int]$ExpectedExitCode, [string]$LogName) {
    $log = Join-Path $testRoot $LogName
    $arguments = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', "/LOG=`"$log`"")
    if ($AllowUnsigned) { $arguments += '/ALLOWUNSIGNED' }
    # Setup may restart the tray host. Wait for the wizard itself to exit.
    $process = Start-Process -FilePath $SetupExe -ArgumentList $arguments -PassThru
    try {
        $null = $process.Handle
        $process.WaitForExit()
        $exitCode = $process.ExitCode
    } finally { $process.Dispose() }
    if (-not $AllowUnsigned -and $ExpectedExitCode -eq 0 -and (Test-Path -LiteralPath $log)) {
        $unsignedConsent = (Get-Content -LiteralPath $log -Raw) -like '*Unsigned development builds require explicit consent*'
        Assert-True (-not $unsignedConsent) 'Signed Setup entered the unsigned consent path.'
    }
    if ($exitCode -ne $ExpectedExitCode) {
        if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log | Out-Host }
        throw "Standalone setup returned $exitCode, expected $ExpectedExitCode."
    }
    return $log
}

function Invoke-Cli([string]$Path, [string[]]$Arguments) {
    $output = & $Path @Arguments --json
    Assert-True ($LASTEXITCODE -eq 0) "CLI failed for $($Arguments -join ' ') from $Path with exit $LASTEXITCODE."
    if ($output) { return ($output | Out-String | ConvertFrom-Json) }
}

function Wait-Host([string]$HostPath) {
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $process = Get-Process -Name Redlight.Host -ErrorAction SilentlyContinue |
            Where-Object { $_.SessionId -eq $session -and $_.Path -eq $HostPath }
        if ($process) { return $process }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Host did not start from $HostPath."
}

function Wait-Status([string]$Path) {
    $deadline = [DateTime]::UtcNow.AddSeconds(20)
    do {
        $status = Invoke-Cli $Path @('status')
        if ($status.running) { return $status }
        Start-Sleep -Milliseconds 100
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "The host did not respond to $Path."
}

function Wait-Window([Diagnostics.Process]$Process) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $Process.Refresh()
        if ($Process.HasExited) { throw 'The Redlight shell closed before opening its window.' }
        if ($Process.MainWindowHandle -ne [IntPtr]::Zero) { return }
        Start-Sleep -Milliseconds 100
    } while ($timer.ElapsedMilliseconds -lt 20000)
    throw 'The Redlight shell did not open its window.'
}

function Invoke-RegisteredUninstall([ValidateSet('UninstallString', 'QuietUninstallString')][string]$Name) {
    $command = Get-ItemPropertyValue -LiteralPath $uninstallKey -Name $Name
    if ($command -notmatch '^"([^"]+)" (.+)$') { throw "$Name is malformed." }
    $executable, $arguments = $Matches[1], $Matches[2]
    $expectedPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $expectedScript = [regex]::Escape('-File "' + $launcher + '" -Uninstall')
    Assert-True ($executable -eq $expectedPowerShell -and $arguments -match "(?:^|\s)$expectedScript(?:\s|$)") "$Name points outside the test installation."
    if ($Name -eq 'UninstallString') {
        Assert-True ($arguments -match '\s-ShowUninstallErrors(?:\s|$)' -and $arguments -notmatch '\s-NonInteractive(?:\s|$)') `
            'The interactive uninstall registration does not select interactive error reporting.'
    } else {
        Assert-True ($arguments -match '\s-NonInteractive(?:\s|$)' -and $arguments -notmatch '\s-ShowUninstallErrors(?:\s|$)') `
            'The quiet uninstall registration does not select noninteractive mode.'
    }

    $info = [Diagnostics.ProcessStartInfo]::new($executable, $arguments)
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $testMutex.ReleaseMutex()
    $script:acquired = $false
    $process = $null
    try {
        $process = [Diagnostics.Process]::Start($info)
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $process.StandardInput.Close()
        $timedOut = -not $process.WaitForExit(90000)
        if ($timedOut -and !$process.HasExited) { $process.Kill() }
        $null = $process.WaitForExit(5000)
        $null = [Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($stdout, $stderr), 5000)
        $record = [ordered]@{
            exitCode = $(if ($process.HasExited) { $process.ExitCode } else { $null })
            stdout = $(if ($stdout.IsCompleted) { $stdout.Result } else { '' })
            stderr = $(if ($stderr.IsCompleted) { $stderr.Result } else { '' })
        }
        $results.registeredUninstalls[$Name] = $record
        if ($timedOut -or $record.exitCode -ne 0) {
            throw "$Name failed (timed out: $timedOut, exit code: $($record.exitCode)).`n$($record.stderr)`n$($record.stdout)"
        }
        Assert-True ($stdout.IsCompleted -and $stderr.IsCompleted) "$Name left its output streams open."
    }
    finally {
        if ($process) { $process.Dispose() }
        try { $script:acquired = $testMutex.WaitOne(15000) }
        catch [Threading.AbandonedMutexException] { $script:acquired = $true }
        Assert-True $script:acquired 'Could not reacquire the test mutex after uninstall.'
    }
}

function Get-OptionalRegistryValue([string]$Path, [string]$Name = 'Redlight') {
    if (Test-Path -LiteralPath $Path) {
        $key = Get-Item -LiteralPath $Path
        try { return ,($key.GetValue($Name, $null)) }
        finally { $key.Dispose() }
    }
}

function Get-RawUserPath {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment')
    if ($null -eq $key) { return }
    try {
        $value = $key.GetValue('Path', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        if ($null -ne $value) { return @{ Value = $value; Kind = $key.GetValueKind('Path') } }
    }
    finally { $key.Dispose() }
}

function Assert-CleanInstallerTestState {
    foreach ($path in @($installed, $backup, $stage, $tombstone, $launcher, $recoveryLauncher, $shortcut, $resetShortcut, $appPathKey, $uninstallKey)) {
        Assert-True (-not (Test-Path -LiteralPath $path)) "Existing test state at $path."
    }
    if (Test-Path -LiteralPath $installParent) {
        $parent = Get-Item -LiteralPath $installParent -Force
        $redirected = $parent.Attributes -band [IO.FileAttributes]::ReparsePoint
        Assert-True ($parent.PSIsContainer -and -not $redirected) 'The per-user Programs folder is redirected.'
    }
    Assert-True (-not (Get-OptionalRegistryValue $runKey)) 'A Redlight launch-at-login registration already exists.'
    Assert-True ($null -eq (Get-OptionalRegistryValue $runKey $recoveryRunName)) 'A Redlight recovery entry already exists.'
    $existingApproval = Get-OptionalRegistryValue $approvalKey
    Assert-True ($null -eq $existingApproval) 'A Redlight launch-at-login approval already exists.'
    $competitors = @(Get-Process -Name Redlight.Host, RedlightShell -ErrorAction SilentlyContinue |
        Where-Object { $_.SessionId -eq $session })
    Assert-True ($competitors.Count -eq 0) 'The desktop session already has a Redlight process.'
    if (-not $Headless) {
        Assert-True ($session -ne 0 -and [Environment]::UserInteractive) 'Use an interactive Windows session.'
    }
}

$installParent = Split-Path -Parent $installed
$manualEvidenceApproved = $false
try {
    try { $acquired = $testMutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $acquired = $true }
    Assert-True $acquired 'Another Redlight installer test is running.'
    Assert-CleanInstallerTestState
    if ($ManualPhysical) {
        Assert-True (!$Headless -and $SetupExe -and $env:SESSIONNAME -notlike 'RDP-*') `
            'Manual physical Setup checks require an archive and its matching Setup in an unlocked local desktop session.'
        $windowsIdentity = [Security.Principal.WindowsIdentity]::GetCurrent()
        try {
            $principal = [Security.Principal.WindowsPrincipal]::new($windowsIdentity)
            Assert-True (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) 'Run from an unelevated disposable standard account.'
        } finally { $windowsIdentity.Dispose() }
        $helpers = Join-Path $PSScriptRoot 'InstalledObservation.ps1'
        if (!(Test-Path -LiteralPath $helpers -PathType Leaf)) {
            $helpers = Join-Path $PSScriptRoot 'physical/InstalledObservation.ps1'
        }
        . $helpers
        $platform = Get-RedlightPhysicalArchitecture $architecture
        $processors = @(Get-CimInstance Win32_Processor)
        $os = Get-CimInstance Win32_OperatingSystem
        Assert-True ($processors.Count -gt 0 -and !@($processors | Where-Object Architecture -ne $platform.processor).Count -and
            $os.ProductType -eq 1 -and [int]$os.BuildNumber -ge 26100) "Use a native $($platform.name) PC running Windows 11 24H2 or newer to match the ZIP."
        Assert-RedlightNativePowerShell $platform (Join-Path $PSScriptRoot 'ProductSwatch.cs')
        Assert-ManualPhysicalState
        $SetupExe = (Resolve-Path -LiteralPath $SetupExe).Path
        $setupName = [IO.Path]::GetFileName($SetupExe)
        Assert-True ($setupName -cin @("$packageName-setup.exe", "$packageName-setup-unsigned.exe")) 'Setup must be the matching standalone installer for this ZIP.'
        $results.archiveSha256 = Get-VerifiedPhysicalFile $archivePath
        Assert-RedlightNativePayload $archivePath $packageName $platform.machine
        $results.architecture = $platform.name
        $results.setupFile = $setupName
        $results.setupSha256 = Get-VerifiedPhysicalFile $SetupExe
        Assert-PhysicalSetupPayload $archivePath $SetupExe $results.archiveSha256
        $results.setupContainsExactArchive = $true
        $results.windowsBuild = [int]$os.BuildNumber
        if (!$EvidencePath) { $EvidencePath = "Redlight-installer-$([Guid]::NewGuid().ToString('N')).json" }
        $EvidencePath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($EvidencePath)
        Assert-True (!(Test-Path -LiteralPath $EvidencePath) -and (Test-Path -LiteralPath (Split-Path -Parent $EvidencePath) -PathType Container)) `
            'Use a new evidence file in an existing directory.'
        Confirm-ManualPhysicalSetup $setupName
        Assert-True ((Get-VerifiedPhysicalFile $archivePath) -ceq $results.archiveSha256 -and
            (Get-VerifiedPhysicalFile $SetupExe) -ceq $results.setupSha256) 'The verified files changed while waiting for consent.'
        Assert-CleanInstallerTestState
        Assert-ManualPhysicalState
        $manualEvidenceApproved = $true
    }

    [void][IO.Directory]::CreateDirectory($testRoot)
    $env:REDLIGHT_PROFILE_DIR = Join-Path $testRoot 'settings'
    if ($Headless) {
        [void][IO.Directory]::CreateDirectory($env:REDLIGHT_PROFILE_DIR)
        [IO.File]::WriteAllText((Join-Path $env:REDLIGHT_PROFILE_DIR 'keep.txt'), 'preserve this')
    }
    $extracted = Join-Path $testRoot 'archive'
    Expand-Archive -LiteralPath $archivePath -DestinationPath $extracted
    $package = Join-Path $extracted $packageName
    $portableCli = Join-Path $package 'redlight.exe'
    $portableHost = Join-Path $package 'Redlight.Host.exe'
    $portableSetup = Join-Path $package 'Install-Redlight.ps1'
    $setupOptions = @{}
    $unsigned = -not (Test-Path -LiteralPath (Join-Path $package 'package-authenticity.psd1'))
    if ($unsigned) {
        $rejected = $false
        try { & $portableSetup }
        catch { $rejected = $_.Exception.Message -like '*could not verify the Authenticode signature*' }
        Assert-True ($rejected -and -not (Test-Path -LiteralPath $installed)) 'Setup accepted an unsigned ZIP without an explicit opt-in.'
        $setupOptions.AllowUnsignedPackage = $true
        $results.rejectedUnsigned = $true
    } else {
        $inventoryPath = Join-Path $package 'SHA256SUMS.txt'
        $inventory = [IO.File]::ReadAllBytes($inventoryPath)
        try {
            $modifiedInventory = [Text.Encoding]::UTF8.GetString($inventory)
            $firstHashCharacter = if ($modifiedInventory[0] -eq '0') { '1' } else { '0' }
            [IO.File]::WriteAllText($inventoryPath, $firstHashCharacter + $modifiedInventory.Substring(1))
            $rejected = $false
            try { & $portableSetup }
            catch { $rejected = $_.Exception.Message -like '*does not match the signed manifest*' }
            Assert-True ($rejected -and -not (Test-Path -LiteralPath $installed)) 'Setup accepted a modified signed-package inventory.'
            $results.rejectedModifiedSignedInventory = $true
        }
        finally { [IO.File]::WriteAllBytes($inventoryPath, $inventory) }
    }
    $portableVersion = (& $portableCli --version | Out-String).Trim()
    # A Git build shows the abbreviated commit alongside the release version.
    $versionPattern = '\A' + [regex]::Escape($version) + '(?: \([0-9a-f]{12}\))?\z'
    Assert-True ($LASTEXITCODE -eq 0 -and $portableVersion -cmatch $versionPattern) "Portable CLI version was '$portableVersion'."

    if (-not $Headless) {
        $portable = Start-Process -FilePath $portableHost -WorkingDirectory $package -PassThru
        $null = $portable.Handle
        $null = Wait-Host $portableHost
        $null = Wait-Status $portableCli
        $null = Invoke-Cli $portableCli @('off')
        $status = Invoke-Cli $portableCli @('status')
        Assert-True ($status.running -and -not $status.on) 'Portable host did not report itself running with Redlight off.'
        $null = Invoke-Cli $portableCli @('quit')
        Assert-True ($portable.WaitForExit(10000) -and $portable.ExitCode -eq 0) 'Portable host did not exit cleanly.'
        $results.portable = $true
    }

    [void][IO.Directory]::CreateDirectory($installed)
    $unrelatedFile = Join-Path $installed 'unrelated.txt'
    $unrelatedInventory = Join-Path $installed 'SHA256SUMS.txt'
    [IO.File]::WriteAllText($unrelatedFile, 'preserve this')
    [IO.File]::WriteAllText($unrelatedInventory, 'unrelated inventory')
    $rejected = $false
    try { & $portableSetup @setupOptions }
    catch { $rejected = $_.Exception.Message -like '*cannot identify a Redlight installation*' }
    Assert-True ($rejected -and [IO.File]::ReadAllText($unrelatedFile) -eq 'preserve this') 'Setup modified a directory it does not own.'
    Remove-Item -LiteralPath $unrelatedFile, $unrelatedInventory
    [IO.Directory]::Delete($installed)
    $results.protectedUnrelatedDirectory = $true

    $lockDirectory = Join-Path $localAppData 'Redlight.OperationLocks'
    [void][IO.Directory]::CreateDirectory($lockDirectory)
    $setupLockPath = Join-Path $lockDirectory 'Setup.lock'
    $heldSetupLock = [IO.File]::Open($setupLockPath, 'OpenOrCreate', 'ReadWrite', 'None')
    try {
        $rejected = $false
        try { & $portableSetup @setupOptions }
        catch { $rejected = $_.Exception.Message -like '*Another Redlight setup is running*' }
        Assert-True ($rejected -and -not (Test-Path -LiteralPath $installed)) 'Setup ran while its per-user lock was held.'
    }
    finally { $heldSetupLock.Dispose() }

    $previousUserPath = Get-RawUserPath
    # A process can reserve the old global name with a different kernel object type.
    $squatter = [Threading.EventWaitHandle]::new($false, 'ManualReset', "Global\Redlight.Setup.$identity")
    try {
        if ($SetupExe) {
            if ($unsigned) {
                $log = Invoke-StandaloneSetup $false 7 'setup-consent.log'
                Assert-True ((Get-Content -LiteralPath $log -Raw) -like '*require explicit consent*') 'Setup rejected the unsigned build for the wrong reason.'
                Assert-True (-not (Test-Path -LiteralPath $installed)) 'The standalone installer accepted unsigned payload without consent.'
                $results.standaloneRejectedUnsigned = $true
            }
            # Reproduce launching Setup from a terminal whose module path omits
            # Windows PowerShell's inbox modules. The subsequent upgrade uses the normal path.
            $originalModulePath = $env:PSModulePath
            try {
                $env:PSModulePath = Join-Path $testRoot 'terminal-modules'
                $null = Invoke-StandaloneSetup $unsigned 0 'setup-install.log'
            }
            finally { $env:PSModulePath = $originalModulePath }
            $results.standaloneInstallWithCustomModulePath = $true
            $results.standaloneInstall = $true
        } else {
            & $portableSetup @setupOptions
        }
        $ownsInstallation = $true
    }
    finally { $squatter.Dispose() }
    Assert-True (Test-Path -LiteralPath $setupLockPath -PathType Leaf) 'Setup removed its lock file after release.'
    $results.privateSetupLock = $true
    $defaultUserPath = Get-RawUserPath
    Assert-True (($defaultUserPath | ConvertTo-Json -Compress) -ceq ($previousUserPath | ConvertTo-Json -Compress)) 'Setup changed PATH without opt-in.'
    Assert-True (Test-Path -LiteralPath $cli -PathType Leaf) 'CLI is missing from the Stream Deck discovery path.'
    $installedVersion = (& $cli --version | Out-String).Trim()
    Assert-True ($LASTEXITCODE -eq 0 -and $installedVersion -ceq $portableVersion) "Installed CLI version was '$installedVersion'."
    if ($ManualPhysical) {
        $stockInventory = (Get-FileHash -LiteralPath (Join-Path $package 'SHA256SUMS.txt')).Hash
        $installedInventory = (Get-FileHash -LiteralPath (Join-Path $installed 'SHA256SUMS.txt')).Hash
        Assert-True ($installedInventory -ceq $stockInventory) 'Setup installed a different inventory from the verified kit ZIP.'
        $results.installedInventorySha256 = $installedInventory.ToLowerInvariant()
    }
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut)
    Assert-True ($link.TargetPath -eq $shell) 'Start menu shortcut points to the wrong executable.'
    $shellFolder = (New-Object -ComObject Shell.Application).NameSpace((Split-Path -Parent $shortcut))
    $shellItem = $shellFolder.ParseName((Split-Path -Leaf $shortcut))
    Assert-True ($shellItem.ExtendedProperty('System.AppUserModel.ID') -ceq 'Cinesomatic.Redlight') 'Start menu shortcut has the wrong AppUserModelID.'
    $results.startMenuIdentity = $true
    $reset = (New-Object -ComObject WScript.Shell).CreateShortcut($resetShortcut)
    Assert-True ($reset.TargetPath -eq $cli -and $reset.Arguments -eq 'reset --force') 'Reset display shortcut is incorrect.'
    $appPath = Get-Item -LiteralPath $appPathKey
    try { Assert-True ($appPath.GetValue('') -eq $cli) 'Win+R registration points to the wrong executable.' }
    finally { $appPath.Dispose() }
    Assert-True ((Get-ItemPropertyValue -Path $uninstallKey -Name DisplayVersion) -eq $version) 'Installed Apps version mismatch.'
    $hostCommand = '"{0}"' -f $hostExe
    Assert-True ((Get-OptionalRegistryValue $runKey) -eq $hostCommand) 'The login Run entry is incorrect.'
    $results.install = $true
    if ($SetupExe) {
        $duplicate = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Cinesomatic.Redlight_is1'
        Assert-True (-not (Test-Path -LiteralPath $duplicate)) 'The standalone installer registered a duplicate Installed Apps entry.'
        $null = Invoke-StandaloneSetup $unsigned 0 'setup-upgrade.log'
        Assert-True ((Get-ItemPropertyValue -LiteralPath $uninstallKey -Name DisplayVersion) -eq $version) 'Standalone upgrade changed the Installed Apps version.'
        Assert-True ((Get-OptionalRegistryValue $runKey) -eq $hostCommand) 'Standalone upgrade lost the login preference.'
        $results.standaloneUpgrade = $true
    }

    $unownedFile = Join-Path $installed 'user-file.txt'
    [IO.File]::WriteAllText($unownedFile, 'keep this')
    $rejected = $false
    try { & $portableSetup @setupOptions }
    catch { $rejected = $_.Exception.Message -like '*Move this file or folder*' }
    Assert-True ($rejected -and [IO.File]::ReadAllText($unownedFile) -eq 'keep this') 'Setup did not preserve an unowned file.'
    Remove-Item -LiteralPath $unownedFile
    [IO.Directory]::Move($installed, $backup)
    [void][IO.Directory]::CreateDirectory($stage)
    & $portableSetup @setupOptions -AddToPath
    Assert-True ((Test-Path -LiteralPath $cli) -and -not (Test-Path -LiteralPath $backup)) 'Setup did not recover an interrupted upgrade.'
    Assert-True (-not (Test-Path -LiteralPath $stage)) 'Setup did not recover an abandoned staging directory.'
    Assert-True (-not (Test-Path -LiteralPath $recoveryLauncher)) 'Successful setup retained an upgrade recovery launcher.'
    Assert-True ($null -eq (Get-OptionalRegistryValue $runKey $recoveryRunName)) 'Successful setup retained an upgrade recovery entry.'
    $results.protectedUnownedFiles = $true
    $results.recoveredInterruptedUpgrade = $true
    Assert-True ((Get-OptionalRegistryValue $runKey) -eq $hostCommand) 'Upgrade lost the login preference.'
    $updatedUserPath = Get-RawUserPath
    $expectedUserPath = if ($null -eq $previousUserPath -or $previousUserPath.Value -eq '') { $installed }
                        else { "$($previousUserPath.Value);$installed" }
    Assert-True ($updatedUserPath.Value -ceq $expectedUserPath) 'Setup did not append to the user PATH as requested.'
    if ($null -ne $previousUserPath) {
        Assert-True ($updatedUserPath.Kind -eq $previousUserPath.Kind) 'Setup changed the user PATH registry type.'
    }
    $originalProcessPath = $env:Path
    Push-Location -LiteralPath $testRoot
    try {
        $env:Path = ([Environment]::GetEnvironmentVariable('Path', 'Machine'),
            [Environment]::GetEnvironmentVariable('Path', 'User')) -join ';'
        $command = Get-Command redlight.exe -CommandType Application
        Assert-True ($command.Source -eq $cli) 'PATH resolved redlight.exe to a different executable.'
        $pathVersion = (& redlight.exe --version | Out-String).Trim()
        Assert-True ($LASTEXITCODE -eq 0 -and $pathVersion -ceq $portableVersion) 'PATH-discovered CLI returned an unexpected version.'
    }
    finally {
        $env:Path = $originalProcessPath
        Pop-Location
    }
    $results.cliOnPath = $true

    if (-not $Headless) {
        $window = Start-Process -FilePath $link.TargetPath -WorkingDirectory $link.WorkingDirectory -PassThru
        $null = $window.Handle
        Wait-Window $window
        $before = Wait-Host $hostExe
        $null = $before.Handle
        $null = Wait-Status $cli
        $null = Invoke-Cli $cli @('adaptive', 'off')
        $null = Invoke-Cli $cli @('color', '42')
        $null = Invoke-Cli $cli @('off')
        if ($SetupExe) {
            $null = Invoke-StandaloneSetup $unsigned 0 'setup-reinstall-while-running.log'
        } else {
            & $portableSetup @setupOptions
        }
        Assert-True ($before.HasExited -and $before.ExitCode -eq 0) 'The original host survived upgrade or failed on shutdown.'
        Assert-True ($window.WaitForExit(10000)) 'The shell survived upgrade.'
        Assert-True ((Get-OptionalRegistryValue $runKey) -eq $hostCommand) 'Upgrade lost the login preference.'
        $after = Wait-Host $hostExe
        Assert-True ($after.Id -ne $before.Id) 'Upgrade did not restart the host.'
        $null = $after.Handle
        $status = Wait-Status $cli
        Assert-True ($status.running -and -not $status.on) 'The restarted host did not preserve Redlight off.'
        Assert-True ($status.color.target -eq 42) 'The restarted host lost the saved Manual color.'
        $results.reinstallWhileRunning = $true
        if ($SetupExe) {
            $results.standaloneReinstallWhileRunning = $true
            $results.previousHostPid = $before.Id
            $results.restartedHostPid = $after.Id
            $results.restoredManualColor = $status.color.target
        }
        $uninstallWindow = Start-Process -FilePath $shell -WorkingDirectory $installed -PassThru
        $null = $uninstallWindow.Handle
        Wait-Window $uninstallWindow
        Assert-True ($uninstallWindow.Path -eq $shell) 'The reopened window does not belong to the installed Redlight shell.'
        Assert-True ((Wait-Host $hostExe).Id -eq $after.Id -and (Wait-Status $cli).running) `
            'The installed host or its IPC was unavailable with the reopened shell.'
        $results.uninstallHostPid = $after.Id
        $results.uninstallShellPid = $uninstallWindow.Id
    }

    [IO.File]::WriteAllText($unownedFile, 'keep this')
    $savedPrefix = 'Redlight.saved-*'
    $savedBefore = @(Get-ChildItem -LiteralPath $installParent -Filter $savedPrefix -Directory |
        ForEach-Object { $_.FullName })
    if ($Headless) {
        Invoke-RegisteredUninstall 'QuietUninstallString'
    } else {
        Invoke-RegisteredUninstall 'UninstallString'
        Assert-True ($after.WaitForExit(10000) -and $after.ExitCode -eq 0) 'Uninstall did not stop the original host cleanly.'
        Assert-True ($uninstallWindow.WaitForExit(10000)) 'Uninstall did not close the original shell.'
        $remaining = @(Get-Process -Name Redlight.Host, RedlightShell -ErrorAction SilentlyContinue |
            Where-Object SessionId -eq $session)
        Assert-True ($remaining.Count -eq 0) 'A Redlight host or shell remained in the test session after uninstall.'
        $results.interactiveUninstallWhileRunning = $true
    }
    $savedAfter = @(Get-ChildItem -LiteralPath $installParent -Filter $savedPrefix -Directory |
        Where-Object { $_.FullName -notin $savedBefore })
    Assert-True ($savedAfter.Count -eq 1) 'Uninstall did not move the folder containing unmanaged files to safety.'
    $savedFile = Join-Path $savedAfter[0].FullName 'user-file.txt'
    Assert-True ([IO.File]::ReadAllText($savedFile) -eq 'keep this') 'Uninstall did not preserve the unmanaged file.'
    [IO.Directory]::Delete($savedAfter[0].FullName, $true)
    foreach ($path in @($installed, $backup, $stage, $tombstone, $launcher, $recoveryLauncher,
            $shortcut, $resetShortcut, $appPathKey, $uninstallKey)) {
        Assert-True (-not (Test-Path -LiteralPath $path)) "Uninstall left behind $path."
    }
    Assert-True (-not (Get-OptionalRegistryValue $runKey)) 'Uninstall left behind the login Run entry.'
    Assert-True ($null -eq (Get-OptionalRegistryValue $runKey $recoveryRunName)) 'Uninstall left behind the recovery Run entry.'
    $finalUserPath = Get-RawUserPath
    Assert-True (($finalUserPath | ConvertTo-Json -Compress) -ceq ($previousUserPath | ConvertTo-Json -Compress)) 'Uninstall did not restore the original user PATH.'
    $results.restoredUserPath = $true
    Assert-True ((Get-ChildItem -LiteralPath $env:REDLIGHT_PROFILE_DIR -File | Measure-Object).Count -gt 0) 'Uninstall removed settings.'
    $results.uninstall = $true
    & $portableSetup @setupOptions -NoStartAtLogin
    Assert-True (-not (Get-OptionalRegistryValue $runKey)) 'Setup did not respect -NoStartAtLogin.'
    $windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $recoveryCommand = '"{0}" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy RemoteSigned -File "{1}" -RecoveryOnly' -f $windowsPowerShell, $recoveryLauncher
    [IO.File]::Copy((Join-Path $installed 'Install-Redlight.ps1'), $recoveryLauncher)
    [void](New-ItemProperty -LiteralPath $runKey -Name $recoveryRunName -Value $recoveryCommand -PropertyType String)
    [IO.Directory]::Move($installed, $backup)
    & $recoveryLauncher -RecoveryOnly
    Assert-True ((Test-Path -LiteralPath $cli) -and -not (Test-Path -LiteralPath $backup)) 'Login recovery did not restore the previous install.'
    Assert-True (-not (Test-Path -LiteralPath $recoveryLauncher)) 'Login recovery retained its launcher.'
    Assert-True ($null -eq (Get-OptionalRegistryValue $runKey $recoveryRunName)) 'Login recovery did not remove its startup registration.'
    Assert-True (-not (Get-OptionalRegistryValue $runKey)) 'Login recovery ignored the previous launch-at-login preference.'
    $recoveredProcesses = @(Get-Process -Name Redlight.Host -ErrorAction SilentlyContinue |
        Where-Object { $_.SessionId -eq $session -and $_.Path -eq $hostExe })
    Assert-True ($recoveredProcesses.Count -eq 0) 'Login recovery launched Redlight despite -NoStartAtLogin.'
    $results.recoveredAtLogin = $true
    [IO.Directory]::Move($installed, $tombstone)
    Remove-Item -LiteralPath (Join-Path $tombstone 'Install-Redlight.ps1') -Force
    if ($Headless) { & $launcher -Uninstall }
    else { Invoke-RegisteredUninstall 'QuietUninstallString' }
    Assert-True (-not (Test-Path -LiteralPath $tombstone)) 'Setup did not finish an interrupted uninstall.'
    Assert-True (-not (Test-Path -LiteralPath $uninstallKey)) 'Interrupted uninstall left its Installed Apps entry.'
    $results.recoveredInterruptedUninstall = $true
    $results.passed = $true
}
catch {
    $results.error = $_.ToString()
    throw
}
finally {
    try {
        if ($ownsInstallation -and ((Test-Path -LiteralPath $installed) -or (Test-Path -LiteralPath $backup) -or
                (Test-Path -LiteralPath $tombstone) -or (Test-Path -LiteralPath $uninstallKey))) {
            & $portableSetup -Uninstall
        }
        if (-not $Headless -and $null -ne (Get-Variable portableCli -ErrorAction SilentlyContinue) -and
            (Test-Path -LiteralPath $portableCli)) {
            $null = & $portableCli quit --json
        }
        if (Test-Path -LiteralPath $testRoot) { Remove-Item -LiteralPath $testRoot -Recurse -Force }
    }
    catch {
        $results.cleanupError = $_.ToString()
        $results.passed = $false
        throw
    }
    finally {
        if ($acquired) { $testMutex.ReleaseMutex() }
        $testMutex.Dispose()
        $env:REDLIGHT_PROFILE_DIR = $previousProfile
        $json = $results | ConvertTo-Json -Depth 4
        if ($ManualPhysical -and $manualEvidenceApproved) {
            $stream = [IO.File]::Open($EvidencePath, [IO.FileMode]::CreateNew)
            try {
                $writer = [IO.StreamWriter]::new($stream)
                try { $writer.WriteLine($json) } finally { $writer.Dispose() }
            } finally { $stream.Dispose() }
            Write-Host "Installer evidence: $EvidencePath"
        }
        elseif (!$ManualPhysical -and $EvidencePath) { Set-Content -LiteralPath $EvidencePath -Value $json -Encoding UTF8 }
        elseif (!$ManualPhysical) { $json }
    }
}
