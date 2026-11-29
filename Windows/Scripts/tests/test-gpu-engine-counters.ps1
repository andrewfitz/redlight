# Check the raw 100 ns counters without requiring a WDDM device.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../GpuEngineCounters.ps1"

$start = @{ engines = @{ engine0 = @{ role = 'shell'; timestamp = 100; running = 10 } } }
$end = @{ engines = @{ engine0 = @{ role = 'shell'; timestamp = 1000100; running = 200010 } } }
$sample = Compare-GpuEngineSamples $start $end
if (!$sample.available -or $sample.engines.Count -ne 1) { throw 'Expected one engine' }
$engine = $sample.engines[0]
if ($engine.busyMs -ne 20 -or $engine.sampleMs -ne 100 -or $engine.utilizationPercent -ne 20) {
    throw 'Incorrect busy time or utilization'
}
$rewound = Compare-GpuEngineSamples $end $start
if ($rewound.available) { throw 'Counted a reset timer' }
$missing = Compare-GpuEngineSamples @{ engines = @{} } $end
if ($missing.available) { throw 'Counted an engine with no baseline' }
$unsupported = Compare-GpuEngineSamples $start @{ error = 'unsupported' }
if ($unsupported.available -or $unsupported.reason -ne 'unsupported') { throw 'Missing provider error' }
'GPU engine counter checks passed.'
