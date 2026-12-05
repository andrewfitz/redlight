#Requires -Version 5.1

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
