#Requires -Version 5.1
#Requires -PSEdition Desktop

# Run on an unlocked Windows desktop with the packaged ARM64 or x64 host.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [string]$EvidencePath
)

$ErrorActionPreference = 'Stop'
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
if ($session -eq 0 -or ![Environment]::UserInteractive) {
    throw 'Run in an interactive Windows desktop session.'
}
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run this test from an unelevated Windows PowerShell window. The Redlight host rejects administrator tokens.'
    }
} finally { $identity.Dispose() }
$competing = @(Get-Process -Name Redlight.Host, RedlightHost, RedlightShell -ErrorAction SilentlyContinue |
    Where-Object SessionId -eq $session)
if ($competing.Count -ne 0) {
    throw 'Exit any existing Redlight host and shell in this session before testing.'
}

if (-not ('ShortcutInput' -as [type])) {
    Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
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
    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr handle, StringBuilder text, int capacity);
    [DllImport("user32")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32")] public static extern bool IsWindowVisible(IntPtr handle);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern int GetWindowLong(IntPtr handle, int index);
    [DllImport("user32")] public static extern bool GetWindowDisplayAffinity(IntPtr handle, out uint affinity);
    [DllImport("user32")] public static extern bool GetLayeredWindowAttributes(IntPtr handle,
        out uint key, out byte alpha, out uint flags);
    [DllImport("user32", CharSet = CharSet.Unicode)] public static extern bool SystemParametersInfo(
        uint action, uint parameter, out int value, uint flags);

    public static IntPtr FindHud() { return FindWindow("Redlight.ValueHud", null); }

    public static string WindowTitle(IntPtr handle) {
        var text = new StringBuilder(256);
        GetWindowText(handle, text, text.Capacity);
        return text.ToString();
    }

    static long pressBefore, pressAfter, releaseBefore, releaseAfter;
    public static long TickFrequency { get { return System.Diagnostics.Stopwatch.Frequency; } }
    public static long[] LastPKeyCalls() {
        return new long[] { pressBefore, pressAfter, releaseBefore, releaseAfter };
    }

    public static void Key(ushort key, bool down) {
        var input = new Input { Type = 1, Data = new Payload { Keyboard = new KeyboardInput { Key = key, Flags = down ? 0u : 2u } } };
        if (key != 0x50) {
            if (SendInput(1, new [] { input }, Marshal.SizeOf(typeof(Input))) != 1)
                throw new System.ComponentModel.Win32Exception();
            return;
        }
        var data = new [] { input };
        int size = Marshal.SizeOf(typeof(Input));
        long before = System.Diagnostics.Stopwatch.GetTimestamp();
        uint sent = SendInput(1, data, size);
        long after = System.Diagnostics.Stopwatch.GetTimestamp();
        if (sent != 1) throw new System.ComponentModel.Win32Exception();
        if (down) {
            pressBefore = before;
            pressAfter = after;
        } else {
            releaseBefore = before;
            releaseAfter = after;
        }
    }
}
'@
}

$package = (Resolve-Path -LiteralPath $PackageDirectory).Path
$cli = Join-Path $package 'redlight.exe'
$hostPath = Join-Path $package 'Redlight.Host.exe'
if (!(Test-Path -LiteralPath $hostPath -PathType Leaf)) { $hostPath = Join-Path $package 'RedlightHost.exe' }
foreach ($path in $cli, $hostPath) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing packaged executable '$path'." }
}
$previousProfile = $env:REDLIGHT_PROFILE_DIR
$profileRoot = Join-Path ([IO.Path]::GetTempPath()) ("redlight-shortcuts-" + [guid]::NewGuid().ToString("N"))
$hostProcess = $null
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

function Invoke-DesktopCommand([hashtable]$Command) {
    # The user-facing CLI omits these commands, so use the shell's framed pipe protocol.
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $profileHash = [Security.Cryptography.SHA256]::Create()
    try {
        $hash = $profileHash.ComputeHash([Text.Encoding]::UTF8.GetBytes($profileRoot.ToUpperInvariant()))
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
        $request = ConvertTo-Json -InputObject @{ v = 9; command = $Command } -Depth 4 -Compress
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

function Tap([int]$Key) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    Press $Key
    Start-Sleep -Milliseconds 120
    Release $Key
    return [Math]::Round($timer.Elapsed.TotalMilliseconds, 1)
}

function Get-PKeyTiming {
    $downBefore, $downAfter, $upBefore, $upAfter = [ShortcutInput]::LastPKeyCalls()
    $frequency = [ShortcutInput]::TickFrequency
    [ordered]@{
        downBeforeTicks = $downBefore
        downAfterTicks = $downAfter
        upBeforeTicks = $upBefore
        upAfterTicks = $upAfter
        ticksPerSecond = $frequency
        minMs = [Math]::Round((1000.0 * ($upBefore - $downAfter)) / $frequency, 3)
        maxMs = [Math]::Round((1000.0 * ($upAfter - $downBefore)) / $frequency, 3)
    }
}

function Get-HudObservation {
    $hwnd = [ShortcutInput]::FindHud()
    if ($hwnd -eq [IntPtr]::Zero) { return $null }
    [uint32]$affinity = 0
    $hasAffinity = [ShortcutInput]::GetWindowDisplayAffinity($hwnd, [ref]$affinity)
    return [ordered]@{
        title = [ShortcutInput]::WindowTitle($hwnd)
        visible = [ShortcutInput]::IsWindowVisible($hwnd)
        affinity = if ($hasAffinity) { $affinity } else { $null }
    }
}

try {
    $null = [IO.Directory]::CreateDirectory($profileRoot)
    $env:REDLIGHT_PROFILE_DIR = $profileRoot
    @'
[{"action":"TogglePause","modifiers":3,"virtualKey":80},
 {"action":"Warmer","modifiers":3,"virtualKey":219}]
'@ | Set-Content -Encoding Ascii -LiteralPath (Join-Path $profileRoot 'hotkeys.json')
    $hostProcess = Start-Process $hostPath -WorkingDirectory $package -PassThru
    Until 'host startup' { (Status).running }
    $state = Status
    if ($state.hotkeyFailures.Count) { throw ($state.hotkeyFailures | ConvertTo-Json -Depth 4) }
    $null = Command @('on')
    $null = Command @('adaptive', 'off')
    $null = Command @('color', '80')
    $windowsBuild = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion').CurrentBuildNumber
    $excludeFromCapture = [int]$windowsBuild -ge 19041
    $null = Invoke-DesktopCommand @{ command = 'outputPreferences'; excludeCompositorFromCapture = $excludeFromCapture }

    $foreground = [ShortcutInput]::GetForegroundWindow()
    $checks.pauseTapInjectionMs = Tap 0x50
    $checks.pausePKeySendInput = Get-PKeyTiming
    $pauseHudTitle = 'Paused ' + [char]0xb7 + ' 30 min'
    Until 'pause HUD' {
        $window = [ShortcutInput]::FindWindow('Redlight.ValueHud', $pauseHudTitle)
        $window -ne [IntPtr]::Zero -and [ShortcutInput]::IsWindowVisible($window)
    }
    $window = [ShortcutInput]::FindWindow('Redlight.ValueHud', $pauseHudTitle)
    if ([ShortcutInput]::GetForegroundWindow() -ne $foreground) { throw 'HUD took foreground focus.' }
    [uint32]$affinity = 0
    $checks.captureAffinitySupported = [ShortcutInput]::GetWindowDisplayAffinity($window, [ref]$affinity)
    $checks.captureAffinity = $affinity
    $expectedAffinity = if ($excludeFromCapture) { 0x11 } else { 0 }
    if ($checks.captureAffinitySupported -and $affinity -ne $expectedAffinity) {
        throw 'HUD did not apply the initial capture preference.'
    }
    if (([ShortcutInput]::GetWindowLong($window, -20) -band 0x08080020) -ne 0x08080020) {
        throw 'HUD lacks the nonactivating, layered, click-through styles.'
    }
    [int]$animations = 0
    if ([ShortcutInput]::SystemParametersInfo(0x1042, 0, [ref]$animations, 0) -and $animations -ne 0) {
        Until 'HUD fade' {
            [uint32]$key = 0
            [byte]$alpha = 0
            [uint32]$flags = 0
            [ShortcutInput]::IsWindowVisible($window) -and
                [ShortcutInput]::GetLayeredWindowAttributes($window, [ref]$key, [ref]$alpha, [ref]$flags) -and
                $alpha -gt 0 -and $alpha -lt 255
        }
        $checks.fade = $true
    }
    Until 'HUD auto-hide' { ![ShortcutInput]::IsWindowVisible($window) }
    Until 'pause after tap' { $s = Status; $null -ne $s.pausedUntil -and !$s.peeking }
    $checks.tapPausedWithoutFocusChange = $true

    $null = Invoke-DesktopCommand @{ command = 'outputPreferences'; excludeCompositorFromCapture = $false }
    $checks.resumeTapInjectionMs = Tap 0x50
    $checks.resumePKeySendInput = Get-PKeyTiming
    Until 'resume HUD' {
        $resume = [ShortcutInput]::FindWindow('Redlight.ValueHud', 'Resumed')
        $resume -ne [IntPtr]::Zero -and [ShortcutInput]::IsWindowVisible($resume)
    }
    $resume = [ShortcutInput]::FindWindow('Redlight.ValueHud', 'Resumed')
    if ($checks.captureAffinitySupported) {
        if (![ShortcutInput]::GetWindowDisplayAffinity($resume, [ref]$affinity) -or $affinity -ne 0) {
            throw 'HUD did not apply capture inclusion.'
        }
        $checks.captureInclusion = $true
    }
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
    $afterRebind = Invoke-DesktopCommand @{ command = 'setHotkey'; action = 'TogglePause' }
    if (!$afterRebind.on -or $afterRebind.peeking -or $afterRebind.pausedUntil) {
        throw 'Rebinding left a peek or pause active.'
    }
    Release 0x50
    $checks.rebindRestoredBeforeRelease = $true

    $null = Invoke-DesktopCommand @{ command = 'setHotkey'; action = 'TogglePause'; modifiers = 3; virtualKey = 80 }
    Press 0x50
    Until 'peek before quit' { (Status).peeking }
    $null = Command @('quit')
    if (!$hostProcess.WaitForExit(5000)) { throw 'The test host did not exit with a shortcut held.' }
    Release 0x50
    $checks.quitWhileHeld = $true
}
catch {
    # Sample the HUD before querying the host or cleaning up the profile.
    $failure = [ordered]@{ message = $_.Exception.Message }
    try { $failure.hud = Get-HudObservation }
    catch { $failure.hudError = $_.Exception.Message }
    if ($hostProcess -and !$hostProcess.HasExited) {
        try {
            $s = Status
            $failure.state = $s | Select-Object running, on, pausedUntil, peeking, hotkeyFailures, trayError
        }
        catch { $failure.stateError = $_.Exception.Message }
    }
    $checks.failure = $failure
    try {
        $partial = $checks | ConvertTo-Json -Depth 6
        if ($EvidencePath) { $partial | Set-Content -Encoding UTF8 -LiteralPath $EvidencePath }
        Write-Host $partial
    }
    catch { Write-Warning "Could not save shortcut failure evidence: $_" }
    throw
}
finally {
    try {
        if ($hostProcess) {
            try {
                Release 0x50
                Release 0xdb
                [ShortcutInput]::Key(0x1b, $false)
            }
            finally {
                if (!$hostProcess.HasExited) {
                    & $cli quit --json | Out-Null
                    if (!$hostProcess.WaitForExit(5000)) {
                        throw "The test host did not exit after quit. Its profile is '$profileRoot'."
                    }
                }
            }
        }
    }
    finally {
        $env:REDLIGHT_PROFILE_DIR = $previousProfile
        try {
            if ((!$hostProcess -or $hostProcess.HasExited) -and [IO.Directory]::Exists($profileRoot)) {
                [IO.Directory]::Delete($profileRoot, $true)
            }
        }
        finally {
            if ($hostProcess) { $hostProcess.Dispose() }
        }
    }
}

$json = $checks | ConvertTo-Json -Depth 6
if ($EvidencePath) { $json | Set-Content -Encoding UTF8 $EvidencePath }
$json
