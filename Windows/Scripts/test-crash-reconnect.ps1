#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$EvidencePath,
    [switch]$TerminateOwnedFixtureProcesses
)

$ErrorActionPreference = 'Stop'
$TimeoutSeconds = 35
if (!$TerminateOwnedFixtureProcesses) { throw 'Pass -TerminateOwnedFixtureProcesses on a dedicated QA desktop.' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
Add-Type -Path (Join-Path $PSScriptRoot 'ProductSwatch.cs')
Add-Type @'
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class RedlightCrashFixture
{
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
}
'@
$functionNames = 'Assert-True','Assert-Equal','Wait-For','Invoke-Redlight','Start-Redlight',
    'Get-ShellWindow','Find-TrayButton','Click-TrayButton','Get-RedlightIcon','Wait-Control','Invoke-Control','Wait-DesktopMatrix'
$parseErrors = $null
$acceptance = [System.Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $PSScriptRoot 'test-product.ps1'), [ref]$null, [ref]$parseErrors)
if ($parseErrors) { throw ($parseErrors | Out-String) }
$helpers = $acceptance.FindAll({
    param($node)
    $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -in $functionNames
}, $false)
if ($helpers.Count -ne $functionNames.Count) { throw 'Required stock acceptance helpers are missing.' }
foreach ($helper in $helpers) { . ([scriptblock]::Create($helper.Extent.Text)) }

$package = (Resolve-Path -LiteralPath $PackageDirectory).ProviderPath
$exe = Join-Path $package 'RedlightShell.exe'
$runtimeExe = Join-Path $package 'Redlight.Host.exe'
$cli = Join-Path $package 'redlight.exe'
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    $sid = $identity.User.Value
    Assert-True ($session -ne 0 -and [Environment]::UserInteractive -and
        !$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) 'Use an unelevated interactive Windows session.'
} finally { $identity.Dispose() }
if (@(Get-Process Redlight.Host,RedlightShell -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session).Count) {
    throw 'The QA desktop already has a Redlight process.'
}
$profile = Join-Path ([IO.Path]::GetTempPath()) ('Redlight.CrashAcceptance.' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($profile)
$previousProfile = $env:REDLIGHT_PROFILE_DIR
$env:REDLIGHT_PROFILE_DIR = $profile
$hash = [Security.Cryptography.SHA256]::Create()
try {
    $digest = $hash.ComputeHash([Text.Encoding]::UTF8.GetBytes($profile.ToUpperInvariant()))
    $suffix = ([BitConverter]::ToString($digest) -replace '-').Substring(0,24)
} finally { $hash.Dispose() }
$pipeName = "Redlight.Command.$sid.$session.$suffix"
$results = [ordered]@{ passed = $false; package = $package; session = $session; profile = $profile;
    commands = [Collections.Generic.List[object]]::new() }
$shell = $null
$timer = [Diagnostics.Stopwatch]::StartNew()
$dpi = [RedlightAcceptance.Native]::SetThreadDpiAwarenessContext([IntPtr]::new(-4))
$executionState = [RedlightAcceptance.Native]::KeepDisplayAwake()

function Get-QaHostPid {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $pipeName, [IO.Pipes.PipeDirection]::InOut,
        [IO.Pipes.PipeOptions]::None, [Security.Principal.TokenImpersonationLevel]::Identification)
    try {
        try { $pipe.Connect(250) } catch [TimeoutException] { return }
        [uint32]$serverPid = 0
        if (![RedlightCrashFixture]::GetNamedPipeServerProcessId($pipe.SafePipeHandle, [ref]$serverPid)) {
            throw [ComponentModel.Win32Exception]::new()
        }
        return [int]$serverPid
    } finally { $pipe.Dispose() }
}

function Assert-OwnedFixture($Process, [string]$ExpectedImage) {
    Assert-True ($Process -and !$Process.HasExited -and $Process.SessionId -eq $session) 'Target is not live in the test session.'
    $image = [RedlightAcceptance.Native]::ProcessImage($Process.Handle)
    Assert-Equal $image $ExpectedImage "Fixture PID $($Process.Id) executable"
}

function Stop-OwnedFixture($Process, [string]$ExpectedImage) {
    Assert-OwnedFixture $Process $ExpectedImage
    if ($ExpectedImage -eq $runtimeExe) {
        Assert-Equal (Get-QaHostPid) $Process.Id 'Private profile pipe owner immediately before termination'
    }
    $started = $timer.ElapsedMilliseconds
    $Process.Kill()
    Assert-True ($Process.WaitForExit(5000)) "Fixture PID $($Process.Id) did not exit."
    [ordered]@{ pid = $Process.Id; image = $ExpectedImage; exitCode = $Process.ExitCode;
        elapsedMs = $timer.ElapsedMilliseconds - $started; atMs = $timer.ElapsedMilliseconds }
}

function Get-ReopenedShell {
    foreach ($candidate in @(Get-Process RedlightShell -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session)) {
        if ([RedlightAcceptance.Native]::ProcessImage($candidate.Handle) -eq $exe -and (Get-ShellWindow $candidate)) {
            return $candidate
        }
    }
}

try {
    $results.baselineMatrix = Wait-DesktopMatrix 100 100
    $shell = Start-Redlight
    Assert-OwnedFixture $shell $exe
    $window = Wait-For 'Initial visible popup' { Get-ShellWindow $shell } { param($window) $window }
    $null = Wait-Control $window 'Master'
    $initialPid = Wait-For 'Private profile host pipe' { Get-QaHostPid } { param($candidate) $candidate -gt 0 }
    $runtime = Get-Process -Id $initialPid
    Assert-OwnedFixture $runtime $runtimeExe
    $results.initial = [ordered]@{ shellPid = $shell.Id; hostPid = $runtime.Id;
        shellSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash;
        hostSha256 = (Get-FileHash -LiteralPath $runtimeExe -Algorithm SHA256).Hash }
    $null = Invoke-Redlight @('adaptive','off')
    $null = Invoke-Redlight @('display','all','on')
    $null = Invoke-Redlight @('color','55')
    $null = Invoke-Redlight @('whitepoint','85')
    $null = Invoke-Redlight @('on')
    $active = Wait-For 'Active output before interruption' { Invoke-Redlight @('status') } {
        param($state)
        $state.on -and !$state.fading -and @($state.outputReports | Where-Object {
            $_.state -eq 'active' -and $_.backend -eq 'Windows desktop-wide color transform'
        }).Count -eq 1
    }
    $results.initial.output = $active.outputReports
    $results.initial.matrix = Wait-DesktopMatrix 55 85

    $results.shellInterruption = Stop-OwnedFixture $shell $exe
    $shell.Dispose()
    $shell = $null
    $samples = for ($index = 0; $index -lt 3; $index++) {
        $currentMatrix = Wait-DesktopMatrix 55 85
        $serverBeforeStatus = Get-QaHostPid
        Assert-Equal $serverBeforeStatus $initialPid 'Host PID with shell absent'
        $status = Invoke-Redlight @('status')
        Assert-True ($status.running -and $status.on -and !$status.fading) 'CLI or active output lost continuity.'
        Assert-True (!(Get-ReopenedShell)) 'A shell reappeared during the shell crash sample.'
        [ordered]@{ atMs = $timer.ElapsedMilliseconds; hostPid = $serverBeforeStatus; cliOn = $status.on; matrix = $currentMatrix }
        Start-Sleep -Milliseconds 150
    }
    $results.shellInterruption.samples = $samples
    $icon = Get-RedlightIcon
    if (!$icon) {
        $overflow = Wait-For 'Explorer overflow button' {
            Find-TrayButton '^SystemTray(?:\.Overflow|Overflow)|HiddenIcons|\|Show hidden icons$'
        } { param($button) $button }
        Click-TrayButton $overflow
        $icon = Wait-For 'Redlight icon inside overflow' { Get-RedlightIcon } { param($button) $button }
    }
    $started = $timer.ElapsedMilliseconds
    Click-TrayButton $icon
    $shell = Wait-For 'New fixture shell after tray click' { Get-ReopenedShell } { param($candidate) $candidate }
    Assert-OwnedFixture $shell $exe
    Assert-True ($shell.Id -ne $results.initial.shellPid) 'Expected a new shell process.'
    $window = Get-ShellWindow $shell
    $null = Wait-Control $window 'Master'
    $null = Wait-Control $window 'Slider-color'
    $null = Wait-Control $window 'OpenSettings'
    Assert-Equal (Get-QaHostPid) $initialPid 'Host PID after tray-open recovery'
    $results.shellRecovery = [ordered]@{ elapsedMs = $timer.ElapsedMilliseconds - $started; pid = $shell.Id;
        hostPid = $initialPid; trayIcon = $icon.name; pinned = $icon.docked; controls = 'Master, Slider-color, OpenSettings' }

    $results.hostInterruption = Stop-OwnedFixture $runtime $runtimeExe
    $postCrashMatrix = [RedlightAcceptance.Native]::DesktopColorMatrix()
    $results.hostInterruption.immediateMatrix = $postCrashMatrix
    Start-Sleep -Milliseconds 800
    $results.hostInterruption.unconnectedMatrix = [RedlightAcceptance.Native]::DesktopColorMatrix()
    $results.hostInterruption.pipePidBeforeReconnect = Get-QaHostPid
    Assert-True (!$results.hostInterruption.pipePidBeforeReconnect) 'The dead host already has a new pipe owner before the reconnect action.'
    $window = Get-ShellWindow $shell
    $reconnect = Wait-Control $window 'Reconnect'
    $started = $timer.ElapsedMilliseconds
    Invoke-Control $reconnect
    $newPid = Wait-For 'New private host pipe after Reconnect' { Get-QaHostPid } { param($candidate) $candidate -gt 0 }
    Assert-True ($newPid -ne $initialPid) 'Reconnect did not create a new host process.'
    $newRuntime = Get-Process -Id $newPid
    Assert-OwnedFixture $newRuntime $runtimeExe
    $after = Invoke-Redlight @('status')
    Assert-True ($after.running -and $after.on -and !$after.adaptive) 'Reopened profile lost active manual mode.'
    Assert-Equal $after.color.set 55 'Retained Color Temp'
    Assert-Equal $after.whitepoint.set 85 'Retained White Point'
    $window = Get-ShellWindow $shell
    $null = Wait-Control $window 'Master'
    $null = Wait-Control $window 'Slider-color'
    $results.hostRecovery = [ordered]@{ elapsedMs = $timer.ElapsedMilliseconds - $started; pid = $newPid;
        shellPid = $shell.Id; color = $after.color.set; whitepoint = $after.whitepoint.set;
        output = $after.outputReports; matrix = (Wait-DesktopMatrix 55 85) }

    Invoke-Control (Wait-Control $window 'OpenSettings')
    $started = $timer.ElapsedMilliseconds
    Invoke-Control (Wait-Control $window 'QuitRedlight')
    Assert-True ($newRuntime.WaitForExit(10000) -and $shell.WaitForExit(10000)) 'Settings Quit did not stop the scoped host and shell.'
    $results.quit = [ordered]@{ elapsedMs = $timer.ElapsedMilliseconds - $started; hostExitCode = $newRuntime.ExitCode;
        shellExitCode = $shell.ExitCode; matrix = (Wait-DesktopMatrix 100 100) }
    Assert-True (!(Get-QaHostPid)) 'A scoped host pipe exists after Quit.'
    $results.passed = $true
} catch {
    $results.failure = $_.ToString()
    $results.stack = $_.ScriptStackTrace
    throw
} finally {
    try {
        if (Get-QaHostPid) { $null = Invoke-Redlight @('quit') }
        if ($shell -and !$shell.HasExited) { $null = Stop-OwnedFixture $shell $exe }
        if (Test-Path -LiteralPath $profile) { [IO.Directory]::Delete($profile, $true) }
    } catch { $results.cleanupFailure = $_.ToString(); $results.passed = $false }
    $env:REDLIGHT_PROFILE_DIR = $previousProfile
    if ($dpi -ne [IntPtr]::Zero) { [void][RedlightAcceptance.Native]::SetThreadDpiAwarenessContext($dpi) }
    if ($executionState -ne 0) { [void][RedlightAcceptance.Native]::SetThreadExecutionState($executionState) }
    $results | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $EvidencePath -Encoding UTF8
}
if (!$results.passed) { exit 1 }
