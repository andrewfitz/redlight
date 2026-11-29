# Read cumulative per-engine times at the edges of a workload. A desktop manager
# instance also includes the rest of that Windows session's composition work.
function Get-GpuEngineSample($HostProcess, $ShellProcess) {
    $roles = @{}
    $roles[[int]$HostProcess.Id] = 'host'
    $roles[[int]$ShellProcess.Id] = 'shell'
    foreach ($desktop in @(Get-Process -Name dwm -ErrorAction SilentlyContinue | Where-Object SessionId -eq $ShellProcess.SessionId)) {
        $roles[[int]$desktop.Id] = 'desktopWindowManager'
    }
    $engines = @{}
    try {
        $filter = @($roles.Keys | ForEach-Object { "Name LIKE 'pid_${_}_%'" }) -join ' OR '
        $rows = Get-CimInstance -ClassName Win32_PerfRawData_GPUPerformanceCounters_GPUEngine -Filter $filter -Property Name,RunningTime,Timestamp_Sys100NS -OperationTimeoutSec 5 -ErrorAction Stop
        foreach ($row in $rows) {
            if ($row.Name -match '^pid_(\d+)_' -and $roles.ContainsKey([int]$Matches[1]) -and
                $null -ne $row.RunningTime -and $null -ne $row.Timestamp_Sys100NS) {
                $engines[$row.Name] = @{
                    role = $roles[[int]$Matches[1]]
                    running = [decimal]$row.RunningTime
                    timestamp = [decimal]$row.Timestamp_Sys100NS
                }
            }
        }
        return @{ engines = $engines }
    } catch {
        return @{ error = $_.Exception.Message }
    }
}

function Compare-GpuEngineSamples($Before, $After) {
    if ($Before.error) { return @{ available = $false; reason = $Before.error } }
    if ($After.error) { return @{ available = $false; reason = $After.error } }
    $measurements = @(foreach ($name in ($After.engines.Keys | Sort-Object)) {
        if (!$Before.engines.ContainsKey($name)) { continue }
        $start = $Before.engines[$name]
        $end = $After.engines[$name]
        $elapsed = $end.timestamp - $start.timestamp
        $busy = $end.running - $start.running
        if ($elapsed -le 0 -or $busy -lt 0) { continue }
        [ordered]@{
            process = $end.role; instance = $name
            busyMs = [Math]::Round($busy / 10000, 3)
            sampleMs = [Math]::Round($elapsed / 10000, 3)
            utilizationPercent = [Math]::Round(100 * $busy / $elapsed, 3)
        }
    })
    return [ordered]@{
        available = $measurements.Count -gt 0
        instancesBefore = $Before.engines.Count; instancesAfter = $After.engines.Count
        engines = $measurements
    }
}

function Wait-TintBackend([string]$Backend, [bool]$ExcludeFromCapture) {
    Wait-For "Active '$Backend' with capture exclusion $ExcludeFromCapture" { Invoke-Redlight @('status') } {
        param($state)
        $state.on -and !$state.fading -and !$state.outputError -and
            $state.outputPreferences.excludeCompositorFromCapture -eq $ExcludeFromCapture -and
            @($state.outputReports | Where-Object {
                $_.key -eq $display.key -and $_.backend -eq $Backend -and $_.state -eq 'active'
            }).Count -eq 1
    }
}

function Read-TintSwatches {
    [ordered]@{
        white = Read-Swatch $swatch
        color = Read-Swatch $swatch 84
        black = Read-Swatch $swatch 12
    }
}

function Test-Rgb($Actual, $Expected, [int]$Tolerance) {
    for ($channel = 0; $channel -lt 3; $channel++) {
        if ([Math]::Abs($Actual[$channel] - $Expected[$channel]) -gt $Tolerance) { return $false }
    }
    return $true
}

function Wait-RetainedSwatches {
    # 55% color, 85% white point and the retained tint's 217/255 opacity limit.
    Wait-For 'Retained tint blends over white, colored and black swatches' { Read-TintSwatches } {
        param($samples)
        (Test-Rgb $samples.white @(226,125,38) 4) -and
            (Test-Rgb $samples.color @(221,94,14) 4) -and
            (Test-Rgb $samples.black @(188,87,0) 4)
    }
}

function Test-RetainedTint([string]$Backend, $Report) {
    $Report.included = Wait-RetainedSwatches
    $popup = Open-FromTray
    Invoke-Control (Wait-Control $popup 'OpenSettings')
    Invoke-Control (Wait-Control $popup 'Settings-diagnostics')

    Invoke-Control (Wait-Control $popup 'ExcludeCompositorFromCapture')
    $Report.excludedOutput = (Wait-TintBackend $Backend $true).outputReports
    $Report.excluded = Wait-For 'Capture exclusion shows the original swatches' { Read-TintSwatches } {
        param($samples)
        (Test-Rgb $samples.white $results.capture.baseline 2) -and
            (Test-Rgb $samples.color $results.capture.colorPatch 2) -and
            (Test-Rgb $samples.black @(0,0,0) 2)
    }
    Invoke-Control (Wait-Control $popup 'ExcludeCompositorFromCapture')
    $null = Wait-TintBackend $Backend $false
    $Report.includedAgain = Wait-RetainedSwatches

    if ($env:REDLIGHT_WINDOWS_FORCE_LAYERED_OVERLAY -ne '1') {
        Invoke-Control (Wait-Control $popup 'UseMonitorCompositor')
        $Report.explicitCompositor = (Wait-TintBackend 'Windows per-display compositor' $false).outputReports
        $Report.explicitCompositorBlack = Wait-For 'The per-display compositor preserves black' { Read-Swatch $swatch 12 } {
            param($pixel) Test-Rgb $pixel @(0,0,0) 8
        }
        Invoke-Control (Wait-Control $popup 'UseMonitorCompositor')
        $restored = Wait-TintBackend $Backend $false
        Assert-True ($null -eq $restored.outputPreferences.useMonitorCompositor) 'Expected automatic output after releasing the compositor preference.'
        $Report.restoredAutomaticOutput = $restored.outputReports
        $Report.restoredAutomatic = Wait-RetainedSwatches
    }
    Press-TrayEscape $popup
}
