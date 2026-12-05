#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$scripts = Split-Path $PSScriptRoot
. (Join-Path $scripts 'physical/ShellSurfaceObservation.ps1')
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile(
    (Join-Path $scripts 'test-product.ps1'), [ref]$tokens, [ref]$errors)
if ($errors) { throw ($errors -join [Environment]::NewLine) }
foreach ($name in 'Assert-True', 'Assert-DefaultDesktopColorTransformMode', 'Assert-DefaultDesktopColorTransformOutput') {
    $definition = $ast.Find({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $false)
    if (!$definition) { throw "Cannot find the production harness function $name." }
    . ([scriptblock]::Create($definition.Extent.Text))
}

function Expect-Rejection([scriptblock]$Check, [string]$Message) {
    try { & $Check }
    catch {
        if ($_.Exception.Message -match $Message) { return }
        throw
    }
    throw "Expected rejection matching '$Message'."
}

$Architecture = 'ARM64'
$HostArchitecture = 'ARM64'
$ExpectedTintBackend = $null
$RequireAutomaticCompositor = $false
$TrayFilterOnly = $false
$ExerciseDisplayIsolation = $false
$overrides = 'REDLIGHT_WINDOWS_SDR_GAMMA', 'REDLIGHT_WINDOWS_DESKTOP_TRANSFORM',
    'REDLIGHT_WINDOWS_MONITOR_COMPOSITOR', 'REDLIGHT_WINDOWS_FORCE_LAYERED_OVERLAY', 'REDLIGHT_WINDOWS_GPU_TINT'
$saved = @{}
foreach ($variable in $overrides) {
    $saved[$variable] = [Environment]::GetEnvironmentVariable($variable, 'Process')
    [Environment]::SetEnvironmentVariable($variable, $null, 'Process')
}
try {
    Assert-DefaultDesktopColorTransformMode
    Expect-Rejection { $Architecture = 'x64'; Assert-DefaultDesktopColorTransformMode } 'requires a native package'
    Expect-Rejection { $ExpectedTintBackend = 'Layered'; Assert-DefaultDesktopColorTransformMode } 'cannot be combined'
    Expect-Rejection { $RequireAutomaticCompositor = $true; Assert-DefaultDesktopColorTransformMode } 'cannot be combined'
    Expect-Rejection { $TrayFilterOnly = $true; Assert-DefaultDesktopColorTransformMode } 'cannot be combined'
    Expect-Rejection { $ExerciseDisplayIsolation = $true; Assert-DefaultDesktopColorTransformMode } 'cannot be combined'
    foreach ($variable in $overrides) {
        [Environment]::SetEnvironmentVariable($variable, '1', 'Process')
        Expect-Rejection { Assert-DefaultDesktopColorTransformMode } "Clear $variable"
        [Environment]::SetEnvironmentVariable($variable, $null, 'Process')
    }
} finally {
    foreach ($variable in $overrides) { [Environment]::SetEnvironmentVariable($variable, $saved[$variable], 'Process') }
}

$source = '\\.\DISPLAY1'
$key = 'windows:monitor:MONITOR1'
$monitor = [pscustomobject]@{ Source = $source; Mode = 'sdr'; PathId = 'source>target'; MonitorPath = 'monitor1' }
$matrix = [pscustomobject]@{ key = $key; state = 'active'; backend = 'Windows desktop-wide color transform' }
$status = @{ outputReports = @($matrix) }
Assert-DefaultDesktopColorTransformOutput @($monitor) $status $source $key
Expect-Rejection { Assert-DefaultDesktopColorTransformOutput @($monitor, $monitor) $status $source $key } 'exactly one unmirrored SDR'
Expect-Rejection { Assert-DefaultDesktopColorTransformOutput @($monitor) $status 'another-source' $key } 'matching the primary display'
Expect-Rejection { Assert-DefaultDesktopColorTransformOutput @($monitor) @{ outputReports = @($matrix, $matrix) } $source $key } 'did not use the desktop-wide transform'
$monitor.Mode = 'hdr'
Expect-Rejection { Assert-DefaultDesktopColorTransformOutput @($monitor) $status $source $key } 'exactly one unmirrored SDR'
$monitor.Mode = 'sdr'
$matrix.state = 'partial'
Expect-Rejection { Assert-DefaultDesktopColorTransformOutput @($monitor) $status $source $key } 'did not use the desktop-wide transform'
$matrix.state = 'active'
foreach ($fallback in 'Windows SDR gamma ramp', 'Win32 layered overlay', 'Windows per-display compositor') {
    $matrix.backend = $fallback
    Expect-Rejection { Assert-DefaultDesktopColorTransformOutput @($monitor) $status $source $key } 'did not use the desktop-wide transform'
}
Write-Host 'Strict desktop color transform mode and backend checks passed.'
