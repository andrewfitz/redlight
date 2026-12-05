#Requires -Version 5.1
# Exercise the installer's process lifecycle without running setup or touching the desktop.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$installer = Join-Path (Split-Path -Parent $PSScriptRoot) 'Packaging/Install-Redlight.ps1'
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($installer, [ref]$tokens, [ref]$errors)
if ($errors.Count) { throw $errors[0] }
foreach ($function in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
    $node.Name -in @('Stop-InstalledRedlight', 'Initialize-WindowsIntegration') }, $true)) {
    . ([scriptblock]::Create($function.Extent.Text))
}
Initialize-WindowsIntegration
$sessionId = 1
$destination = $PSScriptRoot
$shellPath = 'installed-shell'
$hostPath = 'installed-host'
$cliPath = 'installed-cli'
function Test-Path { param($LiteralPath) return $true }
function Request-InstalledShellExit($Process) { $script:sawPanel = $true }
function New-FixtureProcess([int]$Id, [string]$Path, [int]$Parent) {
    # Make the synthetic creation order independent of Windows clock granularity.
    $started = if ($Id -eq 1) { [DateTime]::UtcNow.AddMinutes(-1) } else { [DateTime]::UtcNow.AddSeconds($Id) }
    $item = [pscustomobject]@{ Id = $Id; Handle = $Id; Path = $Path; SessionId = 1; Parent = $Parent
        HasExited = $false; ExitCode = 0; StartTime = $started }
    $item | Add-Member ScriptMethod Dispose {}
    $item | Add-Member ScriptMethod Refresh {}
    $item | Add-Member ScriptMethod CloseMainWindow { return $false }
    $item
}
function Get-InstalledProcess($Path) {
    $script:processes | Where-Object { $_.Path -eq $Path -and !$_.HasExited }
}
function Get-CimInstance($ClassName, $Filter) {
    if ($Filter -notmatch '^ProcessId = (\d+)$') { throw "Unexpected filter $Filter" }
    $process = $script:processes | Where-Object Id -eq ([int]$Matches[1])
    [pscustomobject]@{ ParentProcessId = $process.Parent }
}
function Invoke-RestorationCommand($Executable, $Arguments, [switch]$CheckRunning) {
    if ($Executable -ne $cliPath -or $Arguments -ne 'quit --maintenance' -or !$CheckRunning) { throw 'Wrong restoration command.' }
    $script:quits++
    if ($script:scenario -eq 'startingHost' -and $script:quits -eq 1) { return $false }
    if ($script:scenario -eq 'restoreError') { throw 'CLI restoration failed' }
    $hostProcess = @(Get-InstalledProcess $hostPath)[0]
    $hostProcess.HasExited = $true
    if ($script:scenario -eq 'hostError') { $hostProcess.ExitCode = 7 }
    if ($script:quits -eq 1 -and $script:scenario -in @('lateChild','independent')) {
        $parentId = if ($script:scenario -eq 'lateChild') { $hostProcess.Id } else { 999 }
        $script:processes += New-FixtureProcess 2 $shellPath $parentId
    }
    return $true
}
function Start-Sleep($Milliseconds) {
    # An in-flight startup shell launches the replacement host then exits.
    $panel = $script:processes | Where-Object { $_.Id -eq 2 -and !$_.HasExited }
    if ($panel -and $script:sawPanel) {
        $panel.HasExited = $true
        $script:processes += New-FixtureProcess 3 $hostPath $panel.Id
    }
    [Threading.Thread]::Sleep(25)
}
foreach ($scenario in @('empty','startingHost','lateChild','independent','restoreError','hostError')) {
    $script:processes = @()
    $script:quits = 0
    $script:sawPanel = $false
    if ($scenario -ne 'empty') { $script:processes += New-FixtureProcess 1 $hostPath 999 }
    $expected = switch ($scenario) {
        independent { 'Redlight restarted during setup*' }
        restoreError { 'CLI restoration failed' }
        hostError { 'The Redlight host exited with an error*' }
    }
    $failure = $null
    try { $restart = Stop-InstalledRedlight } catch { $failure = $_.Exception.Message }
    if ($expected) {
        if ($failure -notlike $expected) { throw "$scenario expected '$expected', got '$failure'." }
    } elseif ($failure -or $restart -ne ($scenario -ne 'empty') -or
        ($scenario -ne 'empty' -and $script:quits -ne 2)) { throw "$scenario failed: $failure" }
}
Write-Host 'Installer process drain checks passed.'
