#Requires -Version 5.1
[CmdletBinding(SupportsShouldProcess)]
param(
    [switch]$Uninstall,
    [switch]$StartAtLogin,
    [switch]$NoStartAtLogin,
    [switch]$AddToPath,
    [switch]$AutomaticUpdate,
    [switch]$RecoveryOnly,
    [switch]$AllowUnsignedPackage,
    [switch]$ShowUninstallErrors
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$localAppData = [Environment]::GetFolderPath('LocalApplicationData')
$destination = Join-Path $localAppData 'Programs\Redlight'
$installParent = Split-Path -Parent $destination
$backup = Join-Path $installParent 'Redlight.backup'
$tombstone = Join-Path $installParent 'Redlight.uninstall'
$stage = Join-Path $installParent 'Redlight.staging'
$uninstallLauncher = Join-Path $installParent 'Redlight.Uninstall.ps1'
$recoveryLauncher = Join-Path $installParent 'Redlight.Recover.ps1'
$packageId = 'Redlight.Windows.PerUser.37f92d88-6913-4915-b902-9dcc504215fa'
$startMenu = Join-Path ([Environment]::GetFolderPath('Programs')) 'Redlight.lnk'
$resetShortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Redlight - Reset display.lnk'
$appPathSubkey = 'Software\Microsoft\Windows\CurrentVersion\App Paths\redlight.exe'
$uninstallSubkey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\Redlight'
$runSubkey = 'Software\Microsoft\Windows\CurrentVersion\Run'
$appPathKey = "HKCU:\$appPathSubkey"
$uninstallKey = "HKCU:\$uninstallSubkey"
$runKey = "HKCU:\$runSubkey"
$approvalKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run'
$runName = 'Redlight'
$recoveryRunName = 'Redlight.SetupRecovery'
$windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
$recoveryCommand = '"{0}" -NoProfile -NonInteractive -WindowStyle Hidden -ExecutionPolicy RemoteSigned -File "{1}" -RecoveryOnly' -f $windowsPowerShell, $recoveryLauncher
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

function Assert-OwnershipMarker([string]$Directory) {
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

}

function Assert-OwnedInstallation([string]$Directory) {
    Assert-OwnershipMarker $Directory
    $managed = Read-PayloadInventory $Directory
    $managed.Add('SHA256SUMS.txt', '')
    $managed.Add('package-authenticity.psd1', '')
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

function Get-VerifiedSigner([string]$Path) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $null -eq $signature.SignerCertificate) {
        throw "Setup could not verify the Authenticode signature on $Path. Download the release from the official release page."
    }
    return $signature.SignerCertificate.Thumbprint
}

function Copy-VerifiedPayload([string]$StagingDirectory) {
    [void][IO.Directory]::CreateDirectory($StagingDirectory)
    [IO.File]::WriteAllText((Join-Path $StagingDirectory 'PACKAGE-ID'), $packageId)
    $stagedInventory = Join-Path $StagingDirectory 'SHA256SUMS.txt'
    [IO.File]::Copy((Join-Path $PSScriptRoot 'SHA256SUMS.txt'), $stagedInventory)
    $authenticityFile = Join-Path $PSScriptRoot 'package-authenticity.psd1'
    $signature = Get-AuthenticodeSignature -LiteralPath $PSCommandPath
    $publisher = $null
    if (-not ($AllowUnsignedPackage -and -not $AutomaticUpdate -and $signature.Status -eq 'NotSigned' -and
            -not (Test-Path -LiteralPath $authenticityFile))) {
        $publisher = Get-VerifiedSigner $PSCommandPath
        $stagedManifest = Join-Path $StagingDirectory 'package-authenticity.psd1'
        [IO.File]::Copy($authenticityFile, $stagedManifest)
        if ((Get-VerifiedSigner $stagedManifest) -ne $publisher) {
            throw 'The package inventory and setup script have different Authenticode signers.'
        }
        $manifest = Import-PowerShellDataFile -LiteralPath $stagedManifest
        if ($manifest.SHA256 -notmatch '^[0-9a-f]{64}$' -or
            (Get-FileHash -LiteralPath $stagedInventory).Hash -ne $manifest.SHA256) {
            throw 'The package inventory does not match the signed manifest.'
        }
    }

    $entries = Read-PayloadInventory $StagingDirectory
    foreach ($entry in $entries.GetEnumerator()) {
        $sourceFile = Join-Path $PSScriptRoot $entry.Key
        $stagedFile = Join-Path $StagingDirectory $entry.Key
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($stagedFile))
        if ($entry.Key -eq 'PACKAGE-ID' -and [IO.File]::ReadAllText($sourceFile).Trim() -ne $packageId) {
            throw 'The package identifier is invalid.'
        }
        [IO.File]::Copy($sourceFile, $stagedFile, $entry.Key -eq 'PACKAGE-ID')
        if ((Get-FileHash -LiteralPath $stagedFile).Hash -ne $entry.Value) {
            throw "Payload hash mismatch: $($entry.Key)"
        }
        if ($publisher -and $entry.Key -match '(^|/)redlight[^/]*\.(exe|dll)$' -and
            (Get-VerifiedSigner $stagedFile) -ne $publisher) {
            throw "The Authenticode signer of $($entry.Key) differs from setup."
        }
        Unblock-File -LiteralPath $stagedFile
    }
    Assert-OwnedInstallation $StagingDirectory
}

function Move-SetupDirectory([string]$From, [string]$To) {
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        if ($From -eq $destination) {
            foreach ($image in @($hostPath, $shellPath)) {
                foreach ($process in Get-InstalledProcess $image) {
                    try { if (!$process.HasExited) { throw 'Redlight restarted during setup. Close it before trying again.' } }
                    finally { $process.Dispose() }
                }
            }
        }
        try {
            [IO.Directory]::Move($From, $To)
            return
        }
        catch {
            $cause = $_.Exception.GetBaseException()
            if ($attempt -eq 19 -or ($cause -isnot [IO.IOException] -and
                    $cause -isnot [UnauthorizedAccessException])) { throw }
            if ($From -eq $destination) { Stop-StreamDeckCli }
            Start-Sleep -Milliseconds 100
        }
    }
}

function Stop-StreamDeckCli {
    foreach ($process in Get-InstalledProcess $cliPath) {
        $details = Get-CimInstance -ClassName Win32_Process -Filter "ProcessId = $($process.Id)"
        if ($null -ne $details -and $details.ExecutablePath -eq $cliPath -and
            $details.CommandLine -match '(?:^|\s)"?--stdio"?\s*$') {
            try {
                if (-not $process.HasExited) {
                    $null = $process.Handle
                    $process.Kill()
                    [void]$process.WaitForExit(1000)
                }
            }
            catch { if (-not $process.HasExited) { throw } }
        }
    }
}

function Remove-DetachedInstallation([string]$Directory) {
    Assert-PlainDirectory $Directory
    if (@(Get-ChildItem -LiteralPath $Directory -Force).Count -eq 0) {
        [IO.Directory]::Delete($Directory)
        return
    }

    Assert-OwnershipMarker $Directory
    if ($Directory -eq $stage -and @(Get-ChildItem -LiteralPath $Directory -Force).Count -eq 1) {
        Remove-Item -LiteralPath (Join-Path $Directory 'PACKAGE-ID') -Force
        [IO.Directory]::Delete($Directory)
        return
    }
    try { Assert-OwnedInstallation $Directory }
    catch {
        $saved = Join-Path $installParent ('Redlight.saved-' + [Guid]::NewGuid().ToString('N'))
        Move-SetupDirectory $Directory $saved
        Write-Warning "Setup preserved remaining files at $saved."
        return
    }

    # Leave the ownership marker and inventory intact until content removal succeeds.
    foreach ($item in Get-ChildItem -LiteralPath $Directory -Force) {
        if ($item.Name -in 'PACKAGE-ID', 'SHA256SUMS.txt') { continue }
        if ($item.PSIsContainer) { [IO.Directory]::Delete($item.FullName, $true) }
        else { Remove-Item -LiteralPath $item.FullName -Force }
    }
    Remove-Item -LiteralPath (Join-Path $Directory 'SHA256SUMS.txt') -Force
    Remove-Item -LiteralPath (Join-Path $Directory 'PACKAGE-ID') -Force
    [IO.Directory]::Delete($Directory)
}

# Keep the file outside the install, state and download directories so replacing
# those directories cannot create a second lock. Never unlink a lock file.
function Enter-OperationLock([string]$LocalData, [string]$Operation) {
    $directory = Join-Path $LocalData 'Redlight.OperationLocks'
    [void][IO.Directory]::CreateDirectory($directory)
    if ([IO.File]::GetAttributes($directory) -band [IO.FileAttributes]::ReparsePoint) {
        throw "The operation lock directory is redirected: $directory"
    }
    $path = Join-Path $directory "$Operation.lock"
    try {
        if ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) {
            throw "The operation lock is redirected: $path"
        }
    }
    catch [IO.FileNotFoundException] {}
    try { $file = [IO.File]::Open($path, 'OpenOrCreate', 'ReadWrite', 'None') }
    catch [IO.IOException] {
        if (($_.Exception.GetBaseException().HResult -band 0xffff) -in 32, 33) { return }
        throw
    }

    $legacy = $null
    $keep = $false
    try {
        # Older scripts use the global mutex. Ignore objects owned by another
        # account, including objects whose permissions prevent opening them.
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        try { $sid = $identity.User }
        finally { $identity.Dispose() }
        try {
            $legacy = [Threading.Mutex]::new($false, "Global\Redlight.$Operation.$sid")
            $security = if ($PSVersionTable.PSEdition -eq 'Desktop') { $legacy.GetAccessControl() }
                else { [Threading.ThreadingAclExtensions]::GetAccessControl($legacy) }
            $owner = $security.GetOwner([Security.Principal.SecurityIdentifier])
            if ($owner.Value -notin $sid.Value, 'S-1-5-32-544') {
                $legacy.Dispose()
                $legacy = $null
            }
        }
        catch [UnauthorizedAccessException], [Threading.WaitHandleCannotBeOpenedException], [IO.IOException] {
            if ($legacy) { $legacy.Dispose(); $legacy = $null }
        }
        if ($legacy) {
            try { if (-not $legacy.WaitOne(0)) { return } }
            catch [Threading.AbandonedMutexException] {}
        }
        $keep = $true
        return @{ File = $file; Legacy = $legacy }
    }
    finally {
        if (-not $keep) {
            if ($legacy) { $legacy.Dispose() }
            $file.Dispose()
        }
    }
}

function Exit-OperationLock($Lock) {
    if (-not $Lock) { return }
    try {
        if ($Lock.Legacy) {
            try { $Lock.Legacy.ReleaseMutex() }
            finally { $Lock.Legacy.Dispose() }
        }
    }
    finally { $Lock.File.Dispose() }
}

function Remove-UpdateCache {
    $cache = Join-Path $localAppData 'Redlight\Updates'
    if (-not (Test-Path -LiteralPath $cache)) { return }
    $updateLock = $null
    try {
        $updateLock = Enter-OperationLock $localAppData 'Update'
        if (-not $updateLock) {
            Write-Warning 'An update is using the download cache. The cache was kept.'
            return
        }
        Assert-PlainDirectory (Split-Path -Parent $cache)
        Assert-PlainDirectory $cache
        [IO.Directory]::Delete($cache, $true)
    }
    catch { Write-Warning "Setup could not clear the download cache. $($_.Exception.Message)" }
    finally { Exit-OperationLock $updateLock }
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

function Invoke-RestorationCommand([string]$Executable, [string]$Arguments, [switch]$CheckRunning) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable, $Arguments)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    if ($CheckRunning) {
        $start.Arguments += ' --json'
        $start.RedirectStandardOutput = $true
    }
    $command = [Diagnostics.Process]::Start($start)
    try {
        if ($null -eq $command) { throw 'Could not start the Redlight CLI to request display restoration.' }
        $null = $command.Handle
        if ($CheckRunning) { $output = $command.StandardOutput.ReadToEndAsync() }
        if (-not $command.WaitForExit(15000)) { throw 'Redlight did not acknowledge the restore request.' }
        if ($command.ExitCode -ne 0) {
            throw "Redlight $Arguments returned exit code $($command.ExitCode). The installation was preserved."
        }
        if ($CheckRunning) {
            $status = ConvertFrom-Json -InputObject $output.GetAwaiter().GetResult()
            if ($status.running -isnot [bool]) { throw 'Redlight returned an invalid shutdown acknowledgement.' }
            return $status.running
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

function Request-InstalledShellExit($Process) {
    Initialize-WindowsIntegration
    if (![RedlightSetup.WindowsIntegration]::RequestShellExit($Process.Id)) {
        try { $Process.Refresh(); if (!$Process.HasExited) { [void]$Process.CloseMainWindow() } }
        catch { if (!$Process.HasExited) { throw } }
    }
}

function Stop-InstalledRedlight {
    $cutoff = [DateTime]::UtcNow
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $known = @{}
    $lateStarts = 0
    $hadHost = $false
    $quietSince = $null
    try {
        do {
            $arrivals = @()
            foreach ($image in @($shellPath, $hostPath)) {
                foreach ($process in Get-InstalledProcess $image) {
                    if ($known.ContainsKey($process.Id)) { $process.Dispose(); continue }
                    try {
                        $null = $process.Handle
                        if ($process.HasExited -or $process.Path -ne $image -or $process.SessionId -ne $sessionId) {
                            $process.Dispose()
                            continue
                        }
                        $started = $process.StartTime.ToUniversalTime()
                    } catch {
                        if (!$process.HasExited) { throw }
                        $process.Dispose()
                        continue
                    }
                    # Retain the handle through the drain so the PID cannot be recycled.
                    $entry = @{ Process = $process; HostImage = $image -eq $hostPath; Started = $started; QuitSent = $false }
                    $known[$process.Id] = $entry
                    if ($started -gt $cutoff) { $arrivals += $entry }
                }
            }
            foreach ($entry in $arrivals) {
                $process = $entry.Process
                $details = Get-CimInstance Win32_Process -Filter "ProcessId = $($process.Id)"
                if ($process.HasExited) { continue }
                $parent = if ($details) { $known[[int]$details.ParentProcessId] }
                # The opening panel can start the host, and a tray activation can
                # start a panel. Never drain an independent user/controller relaunch.
                $lateStarts++
                if (!$parent -or $parent.Started -gt $entry.Started -or
                    $parent.HostImage -eq $entry.HostImage -or $lateStarts -gt 2) {
                    throw 'Redlight restarted during setup. Close it before trying again.'
                }
            }
            $live = $false
            foreach ($entry in $known.Values) {
                $process = $entry.Process
                if ($entry.HostImage) { $hadHost = $true }
                if ($process.HasExited) {
                    if ($entry.HostImage -and $process.ExitCode -ne 0) {
                        throw 'The Redlight host exited with an error during shutdown. The installation was preserved.'
                    }
                    continue
                }
                $live = $true
                if ($entry.HostImage) {
                    if (!$entry.QuitSent) {
                        if (!(Test-Path -LiteralPath $cliPath)) { throw 'Redlight is running and its CLI is missing.' }
                        $quit = if (Test-Path -LiteralPath (Join-Path $destination 'Update-Redlight.ps1')) { 'quit --maintenance' } else { 'quit' }
                        # A starting host can exist before it has opened its pipe.
                        # Retry only the explicit successful "not running" response.
                        $entry.QuitSent = Invoke-RestorationCommand $cliPath $quit -CheckRunning
                    }
                } else {
                    Request-InstalledShellExit $process
                }
            }
            if ($live) { $quietSince = $null }
            elseif (!$known.Count -or ($null -ne $quietSince -and $clock.ElapsedMilliseconds - $quietSince -ge 500)) {
                return $hadHost
            } elseif ($null -eq $quietSince) { $quietSince = $clock.ElapsedMilliseconds }
            Start-Sleep -Milliseconds 100
        } while ($clock.ElapsedMilliseconds -lt 30000)
        throw 'Redlight did not finish restoring and stopping. The installation was preserved.'
    } finally {
        foreach ($entry in $known.Values) { $entry.Process.Dispose() }
    }
}

function Initialize-WindowsIntegration {
    if ('RedlightSetup.WindowsIntegration' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace RedlightSetup
{
    public static class WindowsIntegration
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey
        {
            public Guid Format;
            public uint Id;
        }

        // PROPVARIANT's largest member includes a pointer and a count.
        [StructLayout(LayoutKind.Sequential)]
        private struct PropVariant
        {
            public ushort Type;
            private ushort reserved1, reserved2, reserved3;
            public IntPtr Value;
            private IntPtr padding;
        }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            void GetCount(out uint count);
            void GetAt(uint index, out PropertyKey key);
            void GetValue(ref PropertyKey key, out PropVariant value);
            void SetValue(ref PropertyKey key, ref PropVariant value);
            void Commit();
        }

        private delegate bool WindowCallback(IntPtr hwnd, IntPtr data);
        [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int number);
        [DllImport("kernel32.dll")] private static extern bool GetConsoleMode(IntPtr handle, out uint mode);

        public static bool HasRedirectedStream()
        {
            // Settings can launch without a console. An absent handle is different
            // from a controller supplying an actual input/output pipe or file.
            foreach (int number in new int[] { -10, -11, -12 }) {
                IntPtr handle = GetStdHandle(number);
                uint mode;
                if (handle != IntPtr.Zero && handle != new IntPtr(-1) && !GetConsoleMode(handle, out mode))
                    return true;
            }
            return false;
        }

        private delegate int PropertyCallback(IntPtr hwnd, IntPtr name, IntPtr value, IntPtr data);
        [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr data);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll", ExactSpelling = true)] private static extern int EnumPropsExW(IntPtr hwnd, PropertyCallback callback, IntPtr data);

        public static bool RequestShellExit(int pid)
        {
            // WM_CLOSE hides the popup. Use the shell's Exit event after matching
            // its own panel HWND to the installed process pinned by setup.
            string scope = null;
            EnumWindows(delegate(IntPtr hwnd, IntPtr unused) {
                uint owner;
                GetWindowThreadProcessId(hwnd, out owner);
                if (owner != (uint)pid) return true;
                EnumPropsExW(hwnd, delegate(IntPtr window, IntPtr name, IntPtr value, IntPtr ignored) {
                    if ((ulong)name.ToInt64() <= 65535 || value != new IntPtr(1)) return 1;
                    string property = Marshal.PtrToStringUni(name);
                    const string prefix = "Redlight.Shell.";
                    if (!property.StartsWith(prefix + "Redlight.Command.", StringComparison.Ordinal)) return 1;
                    scope = property.Substring(prefix.Length);
                    return 0;
                }, IntPtr.Zero);
                return scope == null;
            }, IntPtr.Zero);
            System.Threading.EventWaitHandle signal;
            if (scope == null || !System.Threading.EventWaitHandle.TryOpenExisting(@"Local\" + scope + ".ShellExit", out signal))
                return false;
            using (signal) { return signal.Set(); }
        }

        public static void SetShortcutIdentity(string path, string appId)
        {
            var linkClass = new Guid("00021401-0000-0000-C000-000000000046");
            object link = Activator.CreateInstance(Type.GetTypeFromCLSID(linkClass));
            try
            {
                var file = (IPersistFile)link;
                file.Load(path, 2); // STGM_READWRITE
                var key = new PropertyKey {
                    Format = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5
                };
                var value = new PropVariant {
                    Type = 31, Value = Marshal.StringToCoTaskMemUni(appId) // VT_LPWSTR
                };
                try
                {
                    var store = (IPropertyStore)link;
                    store.SetValue(ref key, ref value);
                    store.Commit();
                    file.Save(path, true);
                }
                finally { Marshal.FreeCoTaskMem(value.Value); }
            }
            finally { Marshal.ReleaseComObject(link); }
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam,
            string lParam, uint flags, uint timeout, out UIntPtr result);

        public static void NotifyEnvironmentChanged()
        {
            UIntPtr result;
            SendMessageTimeout(new IntPtr(0xffff), 0x001a, UIntPtr.Zero, "Environment", 2, 1000, out result);
        }
    }
}
'@
}

function Get-UserPathEntries([string]$Value) {
    # A quoted directory can itself contain a semicolon.
    if ([regex]::Matches($Value, '"').Count % 2) {
        throw 'The user PATH contains an unmatched quote. Correct it before changing the Redlight PATH entry.'
    }
    return ,([regex]::Split($Value, ';(?=(?:[^"]*"[^"]*")*[^"]*$)'))
}

function Update-UserPath([switch]$Remove) {
    $ownershipName = 'SetupPathEntry'
    $ownership = Get-OptionalRegistryValue $uninstallKey $ownershipName
    if ($Remove -and $ownership -notin 'Created', 'Appended') { return }

    $environment = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Environment')
    try {
        $value = $environment.GetValue('Path', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        if ($null -eq $value -and $Remove) { return }
        $kind = if ($null -eq $value) { [Microsoft.Win32.RegistryValueKind]::ExpandString }
                else { $environment.GetValueKind('Path') }
        try {
            if ($kind -notin 'String', 'ExpandString') { throw 'The user PATH is not a string value.' }
            $entries = Get-UserPathEntries $value
        }
        catch {
            if (-not $Remove) { throw }
            Write-Warning "Setup could not identify its entry in the user PATH. $($_.Exception.Message)"
            return
        }
        if ($Remove) {
            $ownedEntries = @($entries | Where-Object { $_ -ceq $destination })
            if ($ownedEntries.Count -gt 1) {
                Write-Warning 'The user PATH contains multiple identical Redlight entries. Setup preserved them.'
                return
            }
            if ($ownedEntries.Count -eq 0) { return }
            $remaining = @($entries | Where-Object { $_ -cne $destination })
            if ($ownership -eq 'Created' -and $remaining.Count -eq 0) { $environment.DeleteValue('Path') }
            else { $environment.SetValue('Path', ($remaining -join ';'), $kind) }
        } else {
            if ($destination -match '[;"]' -or ($kind -eq 'ExpandString' -and $destination.Contains('%'))) {
                throw 'The installation directory cannot be represented safely in the user PATH.'
            }
            foreach ($entry in $entries) {
                $path = $entry.Trim().Trim('"')
                if ($kind -eq 'ExpandString') { $path = [Environment]::ExpandEnvironmentVariables($path) }
                if ($path.Replace('/', '\').TrimEnd('\') -eq $destination) { return }
            }
            $ownership = if ($null -eq $value) { 'Created' } else { 'Appended' }
            [void](New-ItemProperty -LiteralPath $uninstallKey -Name $ownershipName -Value $ownership -PropertyType String -Force)
            try {
                $updated = if ([string]::IsNullOrEmpty($value)) { $destination } else { "$value;$destination" }
                $environment.SetValue('Path', $updated, $kind)
            }
            catch {
                Remove-ItemProperty -LiteralPath $uninstallKey -Name $ownershipName
                throw
            }
        }
    }
    finally { $environment.Dispose() }
    Initialize-WindowsIntegration
    [RedlightSetup.WindowsIntegration]::NotifyEnvironmentChanged()
}

function Set-Shortcut([string]$Path, [string]$Target, [string]$Arguments) {
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($Path)
    $link.TargetPath = $Target
    $link.Arguments = $Arguments
    $link.WorkingDirectory = $destination
    $link.IconLocation = "$(Join-Path $destination 'Redlight.ico'),0"
    $link.Save()
}

function Set-Integration([string]$Version) {
    $signature = Get-AuthenticodeSignature -LiteralPath $installedScript
    $policy = if ($signature.Status -eq 'NotSigned') { 'Bypass' } else { 'AllSigned' }
    $publisher = if ($policy -eq 'AllSigned') {
        $null = Get-VerifiedSigner $installedScript
        $signature.SignerCertificate.GetNameInfo([Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false)
    } else { 'Redlight development build' }
    $uninstallCommand = '"{0}" -NoProfile -ExecutionPolicy {1}' -f $windowsPowerShell, $policy
    $uninstallArguments = '-File "{0}" -Uninstall' -f $uninstallLauncher
    [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($uninstallSubkey).Dispose()
    [void](New-ItemProperty -Path $uninstallKey -Name 'ProductId' -Value $packageId -PropertyType String -Force)
    $launcherCopy = $uninstallLauncher + '.pending'
    try {
        [IO.File]::Copy($installedScript, $launcherCopy, $true)
        if ([IO.File]::Exists($uninstallLauncher)) {
            [IO.File]::Replace($launcherCopy, $uninstallLauncher, [NullString]::Value)
        }
        else { [IO.File]::Move($launcherCopy, $uninstallLauncher) }
    }
    finally {
        if ([IO.File]::Exists($launcherCopy)) { [IO.File]::Delete($launcherCopy) }
    }
    Set-Shortcut $startMenu $shellPath ''
    Initialize-WindowsIntegration
    [RedlightSetup.WindowsIntegration]::SetShortcutIdentity($startMenu, 'Cinesomatic.Redlight')
    Set-Shortcut $resetShortcut $cliPath 'reset --force'
    $appPath = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($appPathSubkey)
    try { $appPath.SetValue('', $cliPath, [Microsoft.Win32.RegistryValueKind]::String) }
    finally { $appPath.Dispose() }

    $properties = @{
        DisplayName = 'Redlight'
        DisplayVersion = $Version
        Publisher = $publisher
        InstallLocation = $destination
        DisplayIcon = Join-Path $destination 'Redlight.ico'
        UninstallString = "$uninstallCommand -WindowStyle Hidden $uninstallArguments -ShowUninstallErrors"
        QuietUninstallString = "$uninstallCommand -NonInteractive $uninstallArguments"
        URLInfoAbout = 'https://github.com/andrewfitz/redlight'
        InstallDate = (Get-Date -Format 'yyyyMMdd')
    }
    foreach ($item in $properties.GetEnumerator()) {
        [void](New-ItemProperty -Path $uninstallKey -Name $item.Key -Value $item.Value -PropertyType String -Force)
    }
    foreach ($flag in @('NoModify', 'NoRepair')) {
        [void](New-ItemProperty -Path $uninstallKey -Name $flag -Value 1 -PropertyType DWord -Force)
    }
    $bytes = (Get-ChildItem -LiteralPath $destination -Recurse -Force -File | Measure-Object -Property Length -Sum).Sum
    [void](New-ItemProperty -Path $uninstallKey -Name 'EstimatedSize' -Value ([int][Math]::Ceiling($bytes / 1KB)) -PropertyType DWord -Force)
}

function Remove-OwnedEntry([string]$Path) {
    if (Test-Path -LiteralPath $Path) { Remove-Item -LiteralPath $Path -Force }
}

function Clear-UpgradeRecovery {
    if ((Get-OptionalRegistryValue $runKey $recoveryRunName) -ne $recoveryCommand) { return }
    if (Test-Path -LiteralPath $recoveryLauncher) {
        $item = Get-Item -LiteralPath $recoveryLauncher -Force
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Expected an ordinary recovery script at $recoveryLauncher."
        }
        [IO.File]::Delete($recoveryLauncher)
    }
    Remove-ItemProperty -LiteralPath $runKey -Name $recoveryRunName
}

function Enable-UpgradeRecovery {
    if ($recoveryCommand.Length -gt 260) {
        throw 'The per-user installation path is too long to register upgrade recovery.'
    }
    if ($null -ne (Get-OptionalRegistryValue $runKey $recoveryRunName) -or
        (Test-Path -LiteralPath $recoveryLauncher)) {
        throw 'Setup found an existing recovery entry it cannot replace.'
    }
    [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($runSubkey).Dispose()
    [void](New-ItemProperty -LiteralPath $runKey -Name $recoveryRunName -Value $recoveryCommand -PropertyType String)
    try { [IO.File]::Copy((Join-Path $stage 'Install-Redlight.ps1'), $recoveryLauncher) }
    catch {
        Clear-UpgradeRecovery
        throw
    }
}

function Restore-InterruptedUpgrade([switch]$ResumeAtLogin) {
    if ((Get-OptionalRegistryValue $runKey $recoveryRunName) -ne $recoveryCommand) { return }
    $hadBackup = Test-Path -LiteralPath $backup
    $restored = $false
    if ($hadBackup -and -not (Test-Path -LiteralPath $destination)) {
        Assert-OwnedInstallation $backup
        Move-SetupDirectory $backup $destination
        $restored = $true
    }
    if ($hadBackup) {
        Assert-OwnedInstallation $destination
        $version = (Get-Content -LiteralPath (Join-Path $destination 'VERSION') -Raw).Trim()
        Set-Integration $version
    }
    if ($ResumeAtLogin -and $restored -and (Get-OptionalRegistryValue $runKey $runName) -eq $hostCommand) {
        $approval = Get-OptionalRegistryValue $approvalKey $runName
        if (-not ($approval -is [byte[]] -and $approval.Length -gt 0 -and $approval[0] -in 3, 7) -and
            @(Get-InstalledProcess $hostPath).Count -eq 0) {
            Start-Process -FilePath $hostPath -WorkingDirectory $destination
        }
    }
    Clear-UpgradeRecovery
    if (Test-Path -LiteralPath $stage) { Remove-DetachedInstallation $stage }
    if (Test-Path -LiteralPath $backup) { Remove-DetachedInstallation $backup }
}

function Restore-StartupValue($Value) {
    if ($null -eq $Value) {
        if ($null -ne (Get-OptionalRegistryValue $runKey $runName)) {
            Remove-ItemProperty -LiteralPath $runKey -Name $runName
        }
    } else {
        [void](New-ItemProperty -LiteralPath $runKey -Name $runName -Value $Value -PropertyType String -Force)
    }
}

function Remove-Integration {
    Update-UserPath -Remove
    foreach ($entry in @($startMenu, $resetShortcut, $appPathKey)) { Remove-OwnedEntry $entry }
    if ((Get-OptionalRegistryValue $runKey $runName) -eq $hostCommand) {
        Remove-ItemProperty -Path $runKey -Name $runName
        if ($null -ne (Get-OptionalRegistryValue $approvalKey $runName)) {
            Remove-ItemProperty -Path $approvalKey -Name $runName
        }
    }
    Remove-OwnedEntry $uninstallLauncher
    Remove-OwnedEntry ($uninstallLauncher + '.pending')
    Remove-OwnedEntry $uninstallKey
}

function Assert-Shortcut([string]$Path, [string]$Target, [string]$Arguments) {
    if (-not (Test-Path -LiteralPath $Path)) { return }
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Expected an ordinary Start menu shortcut: $Path"
    }
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($Path)
    if ($link.TargetPath -ne $Target -or $link.Arguments -ne $Arguments) {
        throw "A different application already uses the Start menu shortcut at $Path."
    }
}

$operation = if ($Uninstall) { 'Uninstall Redlight' }
    elseif ($RecoveryOnly) { 'Recover Redlight after an interrupted upgrade' }
    else { 'Install Redlight' }
if (-not $PSCmdlet.ShouldProcess($destination, $operation)) { return }
if (-not $Uninstall -and [Environment]::OSVersion.Version.Build -lt 26100) {
    throw 'Redlight requires Windows 11 version 24H2 or later.'
}
if ($StartAtLogin -and $NoStartAtLogin) { throw 'Choose either -StartAtLogin or -NoStartAtLogin.' }
if ($AddToPath -and ($Uninstall -or $AutomaticUpdate)) { throw '-AddToPath requires a manual install or upgrade.' }
$sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
$setupLock = $null
$setupFailure = $null
try {
    $setupLock = Enter-OperationLock $localAppData 'Setup'
    if (-not $setupLock) { throw 'Another Redlight setup is running.' }

    if (Test-Path -LiteralPath $installParent) { Assert-PlainDirectory $installParent }
    Assert-Shortcut $startMenu $shellPath ''
    Assert-Shortcut $resetShortcut $cliPath 'reset --force'
    if ((Test-Path -LiteralPath $appPathKey) -and (Get-OptionalRegistryValue $appPathKey '') -ne $cliPath) {
        throw 'A different application already owns the redlight.exe App Paths registration.'
    }
    if ((Test-Path -LiteralPath $uninstallKey) -and
        (Get-OptionalRegistryValue $uninstallKey 'ProductId') -ne $packageId) {
        throw 'A different application already uses the Redlight uninstall registration.'
    }
    foreach ($path in @($uninstallLauncher, ($uninstallLauncher + '.pending'))) {
        if (Test-Path -LiteralPath $path) {
            $item = Get-Item -LiteralPath $path -Force
            if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                (Get-OptionalRegistryValue $uninstallKey 'ProductId') -ne $packageId) {
                throw "Setup cannot identify the Redlight uninstall launcher at $path."
            }
        }
    }
    if ($StartAtLogin) {
        $existingStartup = Get-OptionalRegistryValue $runKey $runName
        if ($existingStartup -and $existingStartup -ne $hostCommand) {
            throw 'A different Redlight executable is already registered to start at login.'
        }
    }

    Push-Location -LiteralPath $localAppData
    try {
        if ($RecoveryOnly) {
            if ($PSCommandPath -ne $recoveryLauncher -or
                (Get-OptionalRegistryValue $uninstallKey 'ProductId') -ne $packageId) {
                throw 'Upgrade recovery must run from the registered Redlight recovery script.'
            }
            Restore-InterruptedUpgrade -ResumeAtLogin
            return
        }
        Restore-InterruptedUpgrade
        if (Test-Path -LiteralPath $tombstone) {
            Remove-DetachedInstallation $tombstone
            if (-not (Test-Path -LiteralPath $destination)) { Remove-Integration }
        }
        if (Test-Path -LiteralPath $stage) { Remove-DetachedInstallation $stage }
        if ((Test-Path -LiteralPath $backup) -and -not (Test-Path -LiteralPath $destination)) {
            Assert-OwnedInstallation $backup
            Move-SetupDirectory $backup $destination
        }
        $currentExists = Test-Path -LiteralPath $destination

        if ($Uninstall) {
            if ($currentExists) {
                Assert-OwnershipMarker $destination
                if (Test-Path -LiteralPath $backup) { Remove-DetachedInstallation $backup }
                [void](Stop-InstalledRedlight)
                Restore-OwnedHdrProfiles $cliPath
                Stop-StreamDeckCli
                Move-SetupDirectory $destination $tombstone
                Remove-DetachedInstallation $tombstone
            }
            Remove-Integration
            Remove-UpdateCache
            Write-Host 'Redlight was uninstalled. Your settings were kept.'
            return
        }
        if ($currentExists) { Assert-OwnedInstallation $destination }

        if ([IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\') -eq $destination) {
            throw 'Extract the new ZIP into a separate folder and run setup there.'
        }

        [void][IO.Directory]::CreateDirectory($installParent)
        $restart = $false
        try {
            Copy-VerifiedPayload $stage
            $architecture = (Get-Content -LiteralPath (Join-Path $stage 'ARCHITECTURE') -Raw).Trim()
            $native = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
            if ($architecture -ne $native) { throw "Use the $native Redlight package on this computer." }
            $version = (Get-Content -LiteralPath (Join-Path $stage 'VERSION') -Raw).Trim()
            $previousRun = Get-OptionalRegistryValue $runKey $runName

            if ($currentExists) {
                if ($AutomaticUpdate -and [version]$version -le [version]([IO.File]::ReadAllText((Join-Path $destination 'VERSION')).Trim())) {
                    throw 'The installed version has already reached or exceeded this update.'
                }
                $restart = Stop-InstalledRedlight
                Restore-OwnedHdrProfiles (Join-Path $stage 'redlight.exe')
                if (Test-Path -LiteralPath $backup) { Remove-DetachedInstallation $backup }
                Stop-StreamDeckCli
                Enable-UpgradeRecovery
                try { Move-SetupDirectory $destination $backup }
                catch {
                    Clear-UpgradeRecovery
                    throw
                }
            }
            $published = $false
            $startupChanged = $false
            try {
                Move-SetupDirectory $stage $destination
                $published = $true
                Set-Integration $version
                if ($StartAtLogin -or (-not $currentExists -and -not $NoStartAtLogin -and -not $previousRun)) {
                    if ($hostCommand.Length -gt 260) {
                        throw 'The Redlight launch-at-login command exceeds the Windows 260-character limit. Retry with -NoStartAtLogin.'
                    }
                    [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($runSubkey).Dispose()
                    $startupChanged = $true
                    [void](New-ItemProperty -Path $runKey -Name $runName -Value $hostCommand -PropertyType String -Force)
                } elseif ($NoStartAtLogin -and $previousRun -eq $hostCommand) {
                    $startupChanged = $true
                    Remove-ItemProperty -Path $runKey -Name $runName
                }
            }
            catch {
                if ($startupChanged) {
                    try {
                        Restore-StartupValue $previousRun
                    }
                    catch { Write-Warning "Setup could not restore launch-at-login settings. $($_.Exception.Message)" }
                }
                if ($published) { Move-SetupDirectory $destination $stage }
                if (Test-Path -LiteralPath $backup) {
                    Move-SetupDirectory $backup $destination
                    $previousVersion = (Get-Content -LiteralPath (Join-Path $destination 'VERSION') -Raw).Trim()
                    Set-Integration $previousVersion
                    Clear-UpgradeRecovery
                } else {
                    Remove-Integration
                }
                throw
            }
            if (Test-Path -LiteralPath $backup) {
                Clear-UpgradeRecovery
                try { Remove-DetachedInstallation $backup }
                catch { Write-Warning "Setup retained the previous installation for cleanup on the next run. $($_.Exception.Message)" }
            }
        }
        finally {
            try {
                if (Test-Path -LiteralPath $stage) { Remove-DetachedInstallation $stage }
            }
            finally {
                if ($restart -and !$AutomaticUpdate -and (Test-Path -LiteralPath $hostPath)) {
                    Start-Process -FilePath $hostPath
                }
            }
        }
        if ($AddToPath) {
            try { Update-UserPath }
            catch { Write-Warning "Redlight is installed, but setup could not add it to the user PATH. $($_.Exception.Message)" }
        }
        Write-Host "Redlight $version installed to $destination"
    }
    finally { Pop-Location }
}
catch {
    $setupFailure = $_
}
finally {
    Exit-OperationLock $setupLock
}
if ($null -ne $setupFailure) {
    if ($ShowUninstallErrors -and [Environment]::UserInteractive) {
        try {
            Initialize-WindowsIntegration
            if (![RedlightSetup.WindowsIntegration]::HasRedirectedStream()) {
                Add-Type -AssemblyName System.Windows.Forms
                [void][Windows.Forms.MessageBox]::Show($setupFailure.Exception.Message, 'Redlight uninstall',
                    [Windows.Forms.MessageBoxButtons]::OK, [Windows.Forms.MessageBoxIcon]::Error)
            }
        } catch { Write-Warning "Could not show the uninstall error. $($_.Exception.Message)" }
    }
    throw $setupFailure
}
