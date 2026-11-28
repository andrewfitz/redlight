#Requires -Version 5.1
# Use a disposable local user account. Full verification requires an unlocked desktop.
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Archive,
    [string]$EvidencePath,
    [switch]$Headless
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$archivePath = (Resolve-Path -LiteralPath $Archive).Path
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    $windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $arguments = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $PSCommandPath, '-Archive', $archivePath)
    if ($EvidencePath) { $arguments += @('-EvidencePath', $EvidencePath) }
    if ($Headless) { $arguments += '-Headless' }
    & $windowsPowerShell @arguments
    if ($LASTEXITCODE -ne 0) { throw "Installer verification exited with $LASTEXITCODE." }
    return
}
$localAppData = [Environment]::GetFolderPath('LocalApplicationData')
$installed = Join-Path $localAppData 'Programs\Redlight'
$backup = $installed + '.backup'
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$approvalKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Redlight'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Redlight.lnk'
$shell = Join-Path $installed 'RedlightShell.exe'
$hostExe = Join-Path $installed 'Redlight.Host.exe'
$cli = Join-Path $installed 'redlight.exe'
$setup = Join-Path $installed 'Install-Redlight.ps1'
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
$packageName = [IO.Path]::GetFileNameWithoutExtension($archivePath)
if ($packageName -notmatch '^Redlight-(\d+\.\d+\.\d+)-win-(arm64|x64)$') {
    throw 'Pass a ZIP produced by package-redlight.ps1.'
}
$version = $Matches[1]
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ("Redlight.InstallTest." + [Guid]::NewGuid().ToString('N'))
$previousProfile = $env:REDLIGHT_PROFILE_DIR
$ownsInstallation = $false
$identity = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$testMutex = [Threading.Mutex]::new($false, "Global\Redlight.Setup.$identity")
$acquired = $false
$results = [ordered]@{
    passed = $false
    date = (Get-Date).ToString('o')
    archive = $archivePath
    installed = $installed
    powerShell = $PSVersionTable.PSVersion.ToString()
    headless = $Headless.IsPresent
}

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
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

function Get-OptionalRegistryValue([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        $key = Get-Item -LiteralPath $Path
        try { return ,($key.GetValue('Redlight', $null)) }
        finally { $key.Dispose() }
    }
}

try {
    try { $acquired = $testMutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $acquired = $true }
    Assert-True $acquired 'Another Redlight setup or test is running.'
    foreach ($path in @($installed, $backup, $shortcut, $uninstallKey)) {
        Assert-True (-not (Test-Path -LiteralPath $path)) "Existing test state at $path."
    }
    $installParent = Split-Path -Parent $installed
    if (Test-Path -LiteralPath $installParent) {
        $parent = Get-Item -LiteralPath $installParent -Force
        $redirected = $parent.Attributes -band [IO.FileAttributes]::ReparsePoint
        Assert-True ($parent.PSIsContainer -and -not $redirected) 'The per-user Programs folder is redirected.'
    }
    Assert-True (-not (Get-OptionalRegistryValue $runKey)) 'A Redlight launch-at-login registration already exists.'
    $existingApproval = Get-OptionalRegistryValue $approvalKey
    Assert-True ($null -eq $existingApproval) 'A Redlight launch-at-login approval already exists.'
    $competitors = @(Get-Process -Name Redlight.Host, RedlightShell -ErrorAction SilentlyContinue |
        Where-Object { $_.SessionId -eq $session })
    Assert-True ($competitors.Count -eq 0) 'The desktop session already has a Redlight process.'
    if (-not $Headless) {
        Assert-True ($session -ne 0 -and [Environment]::UserInteractive) 'Use an interactive Windows session.'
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
    $portableVersion = (& $portableCli --version | Out-String).Trim()
    Assert-True ($LASTEXITCODE -eq 0 -and $portableVersion -eq $version) "Portable CLI version was '$portableVersion'."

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
    try { & $portableSetup }
    catch { $rejected = $_.Exception.Message -like '*cannot identify a Redlight installation*' }
    Assert-True ($rejected -and [IO.File]::ReadAllText($unrelatedFile) -eq 'preserve this') 'Setup modified a directory it does not own.'
    Remove-Item -LiteralPath $unrelatedFile, $unrelatedInventory
    [IO.Directory]::Delete($installed)
    $results.protectedUnrelatedDirectory = $true

    & $portableSetup -StartAtLogin
    $ownsInstallation = $true
    Assert-True (Test-Path -LiteralPath $cli -PathType Leaf) 'CLI is missing from the Stream Deck discovery path.'
    $installedVersion = (& $cli --version | Out-String).Trim()
    Assert-True ($LASTEXITCODE -eq 0 -and $installedVersion -eq $version) "Installed CLI version was '$installedVersion'."
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($shortcut)
    Assert-True ($link.TargetPath -eq $shell) 'Start menu shortcut points to the wrong executable.'
    Assert-True ((Get-ItemPropertyValue -Path $uninstallKey -Name DisplayVersion) -eq $version) 'Installed Apps version mismatch.'
    $hostCommand = '"{0}"' -f $hostExe
    Assert-True ((Get-OptionalRegistryValue $runKey) -eq $hostCommand) 'The login Run entry is incorrect.'
    $results.install = $true

    $unownedFile = Join-Path $installed 'user-file.txt'
    [IO.File]::WriteAllText($unownedFile, 'keep this')
    $rejected = $false
    try { & $portableSetup }
    catch { $rejected = $_.Exception.Message -like '*Move this file or folder*' }
    Assert-True ($rejected -and [IO.File]::ReadAllText($unownedFile) -eq 'keep this') 'Setup did not preserve an unowned file.'
    Remove-Item -LiteralPath $unownedFile
    [IO.Directory]::Move($installed, $backup)
    & $portableSetup
    Assert-True ((Test-Path -LiteralPath $cli) -and -not (Test-Path -LiteralPath $backup)) 'Setup did not recover an interrupted upgrade.'
    $results.protectedUnownedFiles = $true
    $results.recoveredInterruptedUpgrade = $true
    Assert-True ((Get-OptionalRegistryValue $runKey) -eq $hostCommand) 'Upgrade lost the login preference.'

    if (-not $Headless) {
        $window = Start-Process -FilePath $link.TargetPath -WorkingDirectory $link.WorkingDirectory -PassThru
        $null = $window.Handle
        Wait-Window $window
        $before = Wait-Host $hostExe
        $null = $before.Handle
        $null = Wait-Status $cli
        $null = Invoke-Cli $cli @('off')
        & $portableSetup
        Assert-True ($before.HasExited -and $before.ExitCode -eq 0) 'The original host survived upgrade or failed on shutdown.'
        Assert-True ($window.WaitForExit(10000)) 'The shell survived upgrade.'
        Assert-True ((Get-OptionalRegistryValue $runKey) -eq $hostCommand) 'Upgrade lost the login preference.'
        $after = Wait-Host $hostExe
        Assert-True ($after.Id -ne $before.Id) 'Upgrade did not restart the host.'
        $null = $after.Handle
        $status = Wait-Status $cli
        Assert-True ($status.running -and -not $status.on) 'The restarted host did not preserve Redlight off.'
        $results.reinstallWhileRunning = $true
    }

    & $setup -Uninstall
    if (-not $Headless) {
        Assert-True ($after.HasExited -and $after.ExitCode -eq 0) 'Uninstall did not stop the host cleanly.'
    }
    foreach ($path in @($installed, $shortcut, $uninstallKey)) {
        Assert-True (-not (Test-Path -LiteralPath $path)) "Uninstall left behind $path."
    }
    Assert-True (-not (Get-OptionalRegistryValue $runKey)) 'Uninstall left behind the login Run entry.'
    Assert-True ((Get-ChildItem -LiteralPath $env:REDLIGHT_PROFILE_DIR -File | Measure-Object).Count -gt 0) 'Uninstall removed settings.'
    $results.uninstall = $true
    $results.passed = $true
}
catch {
    $results.error = $_.ToString()
    throw
}
finally {
    try {
        if ($ownsInstallation -and ((Test-Path -LiteralPath $installed) -or (Test-Path -LiteralPath $backup))) {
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
        $json = $results | ConvertTo-Json
        if ($EvidencePath) { Set-Content -LiteralPath $EvidencePath -Value $json -Encoding UTF8 }
        else { $json }
    }
}
