#Requires -Version 5.1
[CmdletBinding(SupportsShouldProcess)]
param(
    [switch]$Uninstall,
    [switch]$StartAtLogin,
    [switch]$AutomaticUpdate
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$localAppData = [Environment]::GetFolderPath('LocalApplicationData')
$destination = Join-Path $localAppData 'Programs\Redlight'
$installParent = Split-Path -Parent $destination
$backup = Join-Path $installParent 'Redlight.backup'
$packageId = 'Redlight.Windows.PerUser.37f92d88-6913-4915-b902-9dcc504215fa'
$startMenu = Join-Path ([Environment]::GetFolderPath('Programs')) 'Redlight.lnk'
$uninstallSubkey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\Redlight'
$uninstallKey = "HKCU:\$uninstallSubkey"
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$approvalKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
$runName = 'Redlight'
$hostPath = Join-Path $destination 'Redlight.Host.exe'
$hostCommand = '"{0}"' -f $hostPath
$shellPath = Join-Path $destination 'RedlightShell.exe'
$cliPath = Join-Path $destination 'redlight.exe'
$installedScript = Join-Path $destination 'Install-Redlight.ps1'

function Read-PayloadInventory([string]$Directory) {
    $inventory = Join-Path $Directory 'SHA256SUMS.txt'
    $entries = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($line in Get-Content -LiteralPath $inventory -Encoding UTF8) {
        if ($line -notmatch '^([0-9a-f]{64})  (.+)$') { throw "Invalid inventory entry: $line" }
        $hash = $Matches[1]
        $name = $Matches[2]
        if ($name -match '(^|/)[ .]|[. ](/|$)|[:\\<>|"?*]|^/|/$|//') {
            throw "Invalid payload path: $name"
        }
        if ($entries.ContainsKey($name)) { throw "Duplicate payload path: $name" }
        $entries.Add($name, $hash)
    }
    foreach ($required in @('PACKAGE-ID', 'redlight.exe', 'RedlightShell.exe', 'Redlight.Host.exe', 'ARCHITECTURE',
            'VERSION', 'Redlight.ico', 'Install-Redlight.ps1')) {
        if (-not $entries.ContainsKey($required)) { throw "Missing required payload: $required" }
    }
    return ,$entries
}

function Assert-PlainDirectory([string]$Directory) {
    $item = Get-Item -LiteralPath $Directory -Force
    if (-not $item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Expected an ordinary directory: $Directory"
    }
}

function Assert-OwnedInstallation([string]$Directory) {
    Assert-PlainDirectory $Directory
    $markerPath = Join-Path $Directory 'PACKAGE-ID'
    if (-not (Test-Path -LiteralPath $markerPath -PathType Leaf)) {
        throw "Setup cannot identify a Redlight installation at $Directory."
    }
    $marker = Get-Item -LiteralPath $markerPath -Force
    if (($marker.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        [IO.File]::ReadAllText($marker.FullName).Trim() -ne $packageId) {
        throw "Setup cannot identify a Redlight installation at $Directory."
    }

    $managed = Read-PayloadInventory $Directory
    $managed.Add('SHA256SUMS.txt', '')
    $managedDirectories = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($name in $managed.Keys) {
        $separator = $name.LastIndexOf('/')
        while ($separator -gt 0) {
            $name = $name.Substring(0, $separator)
            [void]$managedDirectories.Add($name)
            $separator = $name.LastIndexOf('/')
        }
    }
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($Directory)
    while ($pending.Count -gt 0) {
        foreach ($entry in Get-ChildItem -LiteralPath ($pending.Pop()) -Force) {
            $name = $entry.FullName.Substring($Directory.Length + 1).Replace('\', '/')
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw "Setup found a redirected entry in the installation: $($entry.FullName)"
            }
            if ($entry.PSIsContainer -and $managedDirectories.Contains($name)) {
                $pending.Push($entry.FullName)
            } elseif ($entry.PSIsContainer -or -not $managed.ContainsKey($name)) {
                throw "Move this file or folder out of the installation before continuing: $($entry.FullName)"
            }
        }
    }
}

function Copy-VerifiedPayload([string]$StagingDirectory) {
    $entries = Read-PayloadInventory $PSScriptRoot
    foreach ($entry in $entries.GetEnumerator()) {
        $sourceFile = Join-Path $PSScriptRoot $entry.Key
        $stagedFile = Join-Path $StagingDirectory $entry.Key
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($stagedFile))
        [IO.File]::Copy($sourceFile, $stagedFile)
        if ((Get-FileHash -LiteralPath $stagedFile).Hash -ne $entry.Value) {
            throw "Payload hash mismatch: $($entry.Key)"
        }
    }
    [IO.File]::Copy((Join-Path $PSScriptRoot 'SHA256SUMS.txt'), (Join-Path $StagingDirectory 'SHA256SUMS.txt'))
    Assert-OwnedInstallation $StagingDirectory
}

function Get-InstalledProcess([string]$Path) {
    Get-Process -Name ([IO.Path]::GetFileNameWithoutExtension($Path)) -ErrorAction SilentlyContinue |
        Where-Object { $_.SessionId -eq $sessionId -and $_.Path -eq $Path }
}

function Get-OptionalRegistryValue([string]$Path, [string]$Name) {
    if (Test-Path -LiteralPath $Path) {
        $key = Get-Item -LiteralPath $Path
        try { return ,($key.GetValue($Name, $null)) }
        finally { $key.Dispose() }
    }
}

function Invoke-RestorationCommand([string]$Executable, [string]$Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable, $Arguments)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $command = [Diagnostics.Process]::Start($start)
    try {
        if ($null -eq $command) { throw 'Could not start the Redlight CLI to request display restoration.' }
        $null = $command.Handle
        if (-not $command.WaitForExit(15000)) { throw 'Redlight did not acknowledge the restore request.' }
        if ($command.ExitCode -ne 0) {
            throw "Redlight $Arguments returned exit code $($command.ExitCode). The installation was preserved."
        }
    }
    finally { if ($null -ne $command) { $command.Dispose() } }
}

function Restore-OwnedHdrProfiles([string]$Executable) {
    $journal = Join-Path $localAppData 'Redlight\State\Hdr\ownership.json'
    if (Test-Path -LiteralPath $journal -ErrorAction Stop) {
        # A terminated host can leave a persisted EXTENDED association on its display.
        Invoke-RestorationCommand $Executable 'restore-hdr'
        if (Test-Path -LiteralPath $journal -ErrorAction Stop) {
            throw 'HDR recovery is pending. Reconnect the display and retry setup. The installation was preserved.'
        }
    }
}

function Stop-InstalledRedlight {
    $shells = @(Get-InstalledProcess $shellPath)
    foreach ($shell in $shells) {
        if (-not $shell.HasExited) { $null = $shell.Handle }
    }
    $runningHosts = @(Get-InstalledProcess $hostPath)
    if ($runningHosts.Count -gt 0) {
        if (-not (Test-Path -LiteralPath $cliPath)) { throw 'Redlight is running and its CLI is missing.' }
        foreach ($runningHost in $runningHosts) { $null = $runningHost.Handle }
        $quit = if (Test-Path -LiteralPath (Join-Path $destination 'Update-Redlight.ps1')) { 'quit --maintenance' } else { 'quit' }
        Invoke-RestorationCommand $cliPath $quit
        foreach ($runningHost in $runningHosts) {
            if (-not $runningHost.WaitForExit(15000)) {
                throw 'Redlight did not finish restoring and stopping. The installation was preserved.'
            }
            if ($runningHost.ExitCode -ne 0) {
                throw 'The Redlight host exited with an error during shutdown. The installation was preserved.'
            }
        }
    }
    foreach ($shell in $shells) {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        while (-not $shell.HasExited -and $timer.ElapsedMilliseconds -lt 15000) {
            $shell.Refresh()
            if (-not $shell.HasExited) { [void]$shell.CloseMainWindow() }
            if ($shell.WaitForExit(500)) { break }
        }
        if (-not $shell.HasExited) { throw 'Close the Redlight window before trying again.' }
    }
    if (@(Get-InstalledProcess $hostPath).Count -gt 0 -or @(Get-InstalledProcess $shellPath).Count -gt 0) {
        throw 'Redlight restarted during setup. Close it before trying again.'
    }
    return ($runningHosts.Count -gt 0)
}

function Set-Integration([string]$Version) {
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($startMenu)
    $link.TargetPath = $shellPath
    $link.WorkingDirectory = $destination
    $link.IconLocation = "$(Join-Path $destination 'Redlight.ico'),0"
    $link.Save()

    $powerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $uninstallCommand = '"{0}" -NoProfile -ExecutionPolicy Bypass -File "{1}" -Uninstall' -f $powerShell, $installedScript
    # A fresh account may have no per-user Uninstall branch yet.
    [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($uninstallSubkey).Dispose()
    [void](New-ItemProperty -Path $uninstallKey -Name 'ProductId' -Value $packageId -PropertyType String -Force)
    $properties = @{
        DisplayName = 'Redlight'
        DisplayVersion = $Version
        Publisher = 'Andrew Fitzgerald'
        InstallLocation = $destination
        DisplayIcon = Join-Path $destination 'Redlight.ico'
        UninstallString = $uninstallCommand
    }
    foreach ($item in $properties.GetEnumerator()) {
        [void](New-ItemProperty -Path $uninstallKey -Name $item.Key -Value $item.Value -PropertyType String -Force)
    }
    foreach ($flag in @('NoModify', 'NoRepair')) {
        [void](New-ItemProperty -Path $uninstallKey -Name $flag -Value 1 -PropertyType DWord -Force)
    }
}

$operation = if ($Uninstall) { 'Uninstall Redlight' } else { 'Install Redlight' }
if (-not $PSCmdlet.ShouldProcess($destination, $operation)) { return }
if (-not $Uninstall -and [Environment]::OSVersion.Version.Build -lt 26100) {
    throw 'Redlight requires Windows 11 version 24H2 or later.'
}
if ($StartAtLogin -and $hostCommand.Length -gt 260) {
    throw 'The Redlight launch-at-login command exceeds the Windows 260-character limit.'
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
$mutex = [Threading.Mutex]::new($false, "Global\Redlight.Setup.$identity")
$acquired = $false
try {
    try { $acquired = $mutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $acquired = $true }
    if (-not $acquired) { throw 'Another Redlight setup is running.' }

    if (Test-Path -LiteralPath $installParent) { Assert-PlainDirectory $installParent }
    if (Test-Path -LiteralPath $startMenu) {
        $shortcutItem = Get-Item -LiteralPath $startMenu -Force
        if ($shortcutItem.PSIsContainer -or ($shortcutItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Expected an ordinary Start menu shortcut: $startMenu"
        }
        $link = (New-Object -ComObject WScript.Shell).CreateShortcut($startMenu)
        if ($link.TargetPath -ne $shellPath) { throw "The Start menu shortcut already exists: $startMenu" }
    }
    if ((Test-Path -LiteralPath $uninstallKey) -and
        (Get-OptionalRegistryValue $uninstallKey 'ProductId') -ne $packageId) {
        throw 'A different application already uses the Redlight uninstall registration.'
    }
    if ($StartAtLogin) {
        $existingStartup = Get-OptionalRegistryValue $runKey $runName
        if ($existingStartup -and $existingStartup -ne $hostCommand) {
            throw 'A different Redlight executable is already registered to start at login.'
        }
    }

    Push-Location -LiteralPath $localAppData
    try {
        if (Test-Path -LiteralPath $backup) {
            Assert-OwnedInstallation $backup
            if (-not (Test-Path -LiteralPath $destination)) {
                [IO.Directory]::Move($backup, $destination)
            }
        }
        $currentExists = Test-Path -LiteralPath $destination
        if ($currentExists) { Assert-OwnedInstallation $destination }

        if ($Uninstall) {
            if ($currentExists) {
                [void](Stop-InstalledRedlight)
                Restore-OwnedHdrProfiles $cliPath
                Remove-Item -LiteralPath $destination -Recurse -Force
            }
            if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force }
            Remove-Item -LiteralPath $startMenu, $uninstallKey -Force -ErrorAction SilentlyContinue
            $runValue = Get-OptionalRegistryValue $runKey $runName
            if ($runValue -eq $hostCommand) {
                Remove-ItemProperty -Path $runKey -Name $runName
                if ($null -ne (Get-OptionalRegistryValue $approvalKey $runName)) {
                    Remove-ItemProperty -Path $approvalKey -Name $runName
                }
            }
            Write-Host 'Redlight was uninstalled. Your settings were kept.'
            return
        }

        if ([IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\') -eq $destination) {
            throw 'Extract the new ZIP into a separate folder and run setup there.'
        }

        [void][IO.Directory]::CreateDirectory($installParent)
        $transaction = [Guid]::NewGuid().ToString('N')
        $stage = Join-Path $installParent "Redlight.install-$transaction"
        $restart = $false
        try {
            Copy-VerifiedPayload $stage
            $architecture = (Get-Content -LiteralPath (Join-Path $stage 'ARCHITECTURE') -Raw).Trim()
            $native = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
            if ($architecture -ne $native) { throw "Use the $native Redlight package on this computer." }
            $version = (Get-Content -LiteralPath (Join-Path $stage 'VERSION') -Raw).Trim()

            if ($currentExists) {
                if ($AutomaticUpdate -and [version]$version -le [version]([IO.File]::ReadAllText((Join-Path $destination 'VERSION')).Trim())) {
                    throw 'The installed version has already reached or exceeded this update.'
                }
                $restart = Stop-InstalledRedlight
                Restore-OwnedHdrProfiles (Join-Path $stage 'redlight.exe')
                if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force }
                [IO.Directory]::Move($destination, $backup)
            }
            $published = $false
            try {
                [IO.Directory]::Move($stage, $destination)
                $published = $true
                Set-Integration $version
                if ($StartAtLogin) {
                    if (-not (Test-Path -LiteralPath $runKey)) { [void](New-Item -Path $runKey) }
                    $approval = Get-OptionalRegistryValue $approvalKey $runName
                    if ($approval -is [byte[]] -and $approval.Length -gt 0 -and $approval[0] -in 3, 7) {
                        Remove-ItemProperty -Path $approvalKey -Name $runName
                    }
                    [void](New-ItemProperty -Path $runKey -Name $runName -Value $hostCommand -PropertyType String -Force)
                }
            }
            catch {
                if ($published) { Remove-Item -LiteralPath $destination -Recurse -Force }
                if (Test-Path -LiteralPath $backup) {
                    [IO.Directory]::Move($backup, $destination)
                    $previousVersion = (Get-Content -LiteralPath (Join-Path $destination 'VERSION') -Raw).Trim()
                    Set-Integration $previousVersion
                } else {
                    Remove-Item -LiteralPath $startMenu, $uninstallKey -Force -ErrorAction SilentlyContinue
                }
                throw
            }
            if (Test-Path -LiteralPath $backup) { Remove-Item -LiteralPath $backup -Recurse -Force }
        }
        finally {
            if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
            if ($restart -and !$AutomaticUpdate -and (Test-Path -LiteralPath $hostPath)) { Start-Process -FilePath $hostPath }
        }
        Write-Host "Redlight $version installed to $destination"
    }
    finally { Pop-Location }
}
finally {
    if ($acquired) { $mutex.ReleaseMutex() }
    $mutex.Dispose()
}
