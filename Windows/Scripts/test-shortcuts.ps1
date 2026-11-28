# Run on an unlocked Windows desktop with the packaged ARM64 or x64 host.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [string]$EvidencePath
)

$ErrorActionPreference = 'Stop'
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class ShortcutInput {
    [StructLayout(LayoutKind.Sequential)]
    struct Input { public uint Type; public Payload Data; }
    [StructLayout(LayoutKind.Explicit)]
    struct Payload {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct MouseInput { public int X, Y; public uint Data, Flags, Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)]
    struct KeyboardInput { public ushort Key, Scan; public uint Flags, Time; public UIntPtr Extra; }
    [DllImport("user32", SetLastError = true)]
    static extern uint SendInput(uint count, Input[] data, int size);
    [DllImport("user32", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindow(string className, string title);
    [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] public static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetWindowLong(IntPtr handle, int index);
    [DllImport("user32")] public static extern bool GetWindowDisplayAffinity(IntPtr handle, out uint affinity);

    public static void Key(ushort key, bool down) {
        var input = new Input { Type = 1, Data = new Payload { Keyboard = new KeyboardInput { Key = key, Flags = down ? 0u : 2u } } };
        if (SendInput(1, new [] { input }, Marshal.SizeOf(typeof(Input))) != 1)
            throw new System.ComponentModel.Win32Exception();
    }
}
'@

$package = (Resolve-Path $PackageDirectory).Path
$cli = Join-Path $package 'redlight.exe'
$hostPath = Join-Path $package 'Redlight.Host.exe'
if (!(Test-Path $hostPath)) { $hostPath = Join-Path $package 'RedlightHost.exe' }
$previousProfile = $env:REDLIGHT_PROFILE_DIR
$profile = Join-Path ([IO.Path]::GetTempPath()) ("redlight-shortcuts-" + [guid]::NewGuid().ToString("N"))
$env:REDLIGHT_PROFILE_DIR = $profile
$checks = [ordered]@{}

function Status {
    $json = & $cli status --json
    if ($LASTEXITCODE -eq 0) { return ($json | ConvertFrom-Json) }
}

function Command([string[]]$Arguments) {
    $reply = & $cli @Arguments --json
    if ($LASTEXITCODE -ne 0) { throw "redlight $Arguments failed with exit code $LASTEXITCODE" }
    return ($reply | ConvertFrom-Json)
}

function Set-Shortcut([hashtable]$Binding) {
    # The user-facing CLI omits editing commands, so use the shell's framed pipe protocol.
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $profileHash = [Security.Cryptography.SHA256]::Create()
    try {
        $hash = $profileHash.ComputeHash([Text.Encoding]::UTF8.GetBytes($profile.ToUpperInvariant()))
        $suffix = ([BitConverter]::ToString($hash) -replace '-').Substring(0, 24)
        $name = "Redlight.Command.$($identity.User.Value).$session.$suffix"
    }
    finally {
        $identity.Dispose()
        $profileHash.Dispose()
    }
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $name, [IO.Pipes.PipeDirection]::InOut,
        [IO.Pipes.PipeOptions]::None, [Security.Principal.TokenImpersonationLevel]::Identification)
    try {
        $pipe.Connect(3000)
        $request = ConvertTo-Json -InputObject @{ v = 9; command = $Binding } -Depth 4 -Compress
        $bytes = [Text.Encoding]::UTF8.GetBytes($request)
        $length = [BitConverter]::GetBytes($bytes.Length)
        $pipe.Write($length, 0, $length.Length)
        $pipe.Write($bytes, 0, $bytes.Length)
        $pipe.Flush()
        $reader = [IO.BinaryReader]::new($pipe)
        $reply = [Text.Encoding]::UTF8.GetString($reader.ReadBytes($reader.ReadInt32())) | ConvertFrom-Json
        $pipe.WriteByte(0)
        if (!$reply.ok) { throw $reply.error.message }
        return $reply.status
    }
    finally { $pipe.Dispose() }
}

function Until([string]$Name, [scriptblock]$Test) {
    $deadline = [DateTime]::UtcNow.AddSeconds(4)
    do {
        if (& $Test) { return }
        Start-Sleep -Milliseconds 20
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "$Name did not happen."
}

function Press([int]$Key) {
    [ShortcutInput]::Key(0x11, $true)
    [ShortcutInput]::Key(0x12, $true)
    [ShortcutInput]::Key($Key, $true)
}

function Release([int]$Key) {
    [ShortcutInput]::Key($Key, $false)
    [ShortcutInput]::Key(0x12, $false)
    [ShortcutInput]::Key(0x11, $false)
}

try {
    $null = New-Item -ItemType Directory $profile
    @'
[{"action":"TogglePause","modifiers":3,"virtualKey":80},
 {"action":"Warmer","modifiers":3,"virtualKey":219}]
'@ | Set-Content -Encoding Ascii (Join-Path $profile 'hotkeys.json')
    $hostProcess = Start-Process $hostPath -WorkingDirectory $package -PassThru
    Until 'host startup' { (Status).running }
    $state = Status
    if ($state.hotkeyFailures.Count) { throw ($state.hotkeyFailures | ConvertTo-Json -Depth 4) }
    $null = Command @('on')
    $null = Command @('adaptive', 'off')
    $null = Command @('color', '80')

    $foreground = [ShortcutInput]::GetForegroundWindow()
    Press 0x50
    Start-Sleep -Milliseconds 120
    Release 0x50
    Until 'pause HUD' {
        $window = [ShortcutInput]::FindWindow('Redlight.ValueHud', ("Paused " + [char]0xb7 + " 30 minutes"))
        $window -ne [IntPtr]::Zero -and [ShortcutInput]::IsWindowVisible($window)
    }
    $window = [ShortcutInput]::FindWindow('Redlight.ValueHud', ("Paused " + [char]0xb7 + " 30 minutes"))
    if ([ShortcutInput]::GetForegroundWindow() -ne $foreground) { throw 'HUD took foreground focus.' }
    [uint32]$affinity = 0
    $checks.captureAffinitySupported = [ShortcutInput]::GetWindowDisplayAffinity($window, [ref]$affinity)
    $checks.captureAffinity = $affinity
    if ($checks.captureAffinitySupported -and $affinity -ne 0x11) { throw 'HUD did not request capture exclusion.' }
    if (([ShortcutInput]::GetWindowLong($window, -20) -band 0x08080020) -ne 0x08080020) {
        throw 'HUD lacks the nonactivating, layered, click-through styles.'
    }
    Until 'pause after tap' { $s = Status; $null -ne $s.pausedUntil -and !$s.peeking }
    $checks.tapPausedWithoutFocusChange = $true
    Until 'HUD auto-hide' { ![ShortcutInput]::IsWindowVisible($window) }

    Press 0x50
    Start-Sleep -Milliseconds 120
    Release 0x50
    Until 'resume after tap' { $s = Status; $s.on -and !$s.pausedUntil -and !$s.peeking }
    $checks.tapResumed = $true

    Press 0x50
    Until 'peek startup' { (Status).peeking }
    Start-Sleep -Milliseconds 4500
    if (!(Status).peeking) { throw 'Held peek expired despite the key still being held.' }
    Release 0x50
    Until 'release restores the configured output' {
        $s = Status; $s.on -and !$s.peeking -and !$s.pausedUntil -and !$s.fading -and $s.color.target -eq 80
    }
    $checks.releaseRestoredAfterLeaseRenewal = $true

    Press 0x50
    Until 'second peek startup' { (Status).peeking }
    [ShortcutInput]::Key(0x1b, $true)
    Start-Sleep -Milliseconds 80
    [ShortcutInput]::Key(0x1b, $false)
    Until 'Escape restores output while chord remains held' {
        $s = Status; $s.on -and !$s.peeking -and !$s.pausedUntil -and $s.color.target -eq 80
    }
    Release 0x50
    $checks.escapeRestored = $true

    Press 0xdb
    Until 'first step' { (Status).color.set -le 75 }
    Until 'held step repeats' { (Status).color.set -le 65 }
    Release 0xdb
    Start-Sleep -Milliseconds 180
    $stable = (Status).color.set
    $window = [ShortcutInput]::FindWindow('Redlight.ValueHud', "Color Temp $stable%")
    if ($window -eq [IntPtr]::Zero) { throw 'HUD did not report the final actual color value.' }
    Start-Sleep -Milliseconds 450
    if ((Status).color.set -ne $stable) { throw 'Stepping continued after release.' }
    $checks.holdRepeatedAndStopped = $true

    Press 0x50
    Until 'peek before rebind' { (Status).peeking }
    $afterRebind = Set-Shortcut @{ command = 'setHotkey'; action = 'TogglePause' }
    if (!$afterRebind.on -or $afterRebind.peeking -or $afterRebind.pausedUntil) {
        throw 'Rebinding left a peek or pause active.'
    }
    Release 0x50
    $checks.rebindRestoredBeforeRelease = $true

    $null = Set-Shortcut @{ command = 'setHotkey'; action = 'TogglePause'; modifiers = 3; virtualKey = 80 }
    Press 0x50
    Until 'peek before quit' { (Status).peeking }
    $null = Command @('quit')
    if (!$hostProcess.WaitForExit(5000)) { throw 'The test host did not exit with a shortcut held.' }
    Release 0x50
    $checks.quitWhileHeld = $true
}
finally {
    Release 0x50
    Release 0xdb
    [ShortcutInput]::Key(0x1b, $false)
    if ($hostProcess -and !$hostProcess.HasExited) {
        & $cli quit --json | Out-Null
        if (!$hostProcess.WaitForExit(5000)) { throw 'The test host did not exit after quit.' }
    }
    $env:REDLIGHT_PROFILE_DIR = $previousProfile
}

$json = $checks | ConvertTo-Json
if ($EvidencePath) { $json | Set-Content -Encoding UTF8 $EvidencePath }
$json
