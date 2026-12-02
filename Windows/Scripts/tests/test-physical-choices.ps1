#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path $PSScriptRoot) 'physical/PhysicalChoices.ps1')
. (Join-Path (Split-Path $PSScriptRoot) 'physical/ShellSurfaceObservation.ps1')

function Require($Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}

function New-Display([int]$Number, [string]$Mode, [bool]$Mhc2) {
    @{
        Source = '\\.\DISPLAY' + $Number
        Name = "Monitor $Number"
        MonitorPath = 'monitor' + $Number
        PathId = "path$Number"
        Mode = $Mode
        CalibrationResult = 0
        SupportsMhc2 = $Mhc2
        CalibrationLutEntries = 16
        CalibrationMatrixRows = 3
        CalibrationMatrixColumns = 3
        ScopeResult = 0
        Scope = 1
        User = @{ AssociationResult = 0; Standard = @{ Result = 0 }; Extended = @{ Result = 0 } }
        System = @{ AssociationResult = 0; Standard = @{ Result = 0 }; Extended = @{ Result = 0 } }
    }
}

function Choose([object[]]$Displays, [string[]]$Replies) {
    $queue = [Collections.Generic.Queue[string]]::new([string[]]$Replies)
    $result = Select-RedlightPhysicalRun $Displays {
        param($Prompt)
        if (!$queue.Count) { throw "Unexpected prompt: $Prompt" }
        $queue.Dequeue()
    }
    Require ($queue.Count -eq 0) 'The launcher skipped a required prompt.'
    $result
}

# The Windows probe returns objects with named properties.
$sdr = [pscustomobject](New-Display 1 'sdr' $false)
$native = [pscustomobject](New-Display 2 'hdr' $true)
$fallback = [pscustomobject](New-Display 3 'hdr' $false)
$unknown = [pscustomobject](New-Display 4 'unknown' $false)
$mirrored = [pscustomobject](New-Display 5 'hdr' $true)
$mirrored.Source = $native.Source

$result = Choose @($sdr) @('9', '2')
Require ($result.Arguments.Backend -eq 'MonitorCompositor') 'SDR choices must use the existing backend parameters.'
Require (Test-RedlightPhysicalSelection $result @($sdr)) 'An all-SDR desktop must allow the SDR route.'
Require (!(Test-RedlightPhysicalSelection $result @($sdr, $fallback))) 'An active HDR path must invalidate a pending SDR selection.'
Require (!(Choose @($sdr) @('0'))) 'Skip must not route to the SDR test.'
Require (!(Choose @($sdr, $unknown) @())) 'An unknown display mode must not be assumed to be SDR.'
Require (!(Choose @($native, $mirrored) @())) 'A mirrored HDR source must not offer a runnable HDR test.'

$result = Choose @($sdr, $native, $fallback) @('2', '3', '')
Require ($result.Arguments.HdrDisplay -eq $fallback.Source -and $result.Arguments.HdrFallback -eq 'ScRgb' -and
    !$result.Arguments.ContainsKey('AllowTemporaryHdrProfile')) 'Select the specified HDR monitor and profile-free scRGB route.'
Require (Test-RedlightPhysicalSelection $result @($sdr, $native, $fallback)) 'The scRGB route should remain eligible.'
$fallback.CalibrationResult = -1
Require (!(Test-RedlightPhysicalSelection $result @($sdr, $native, $fallback))) 'A lost fallback capability must invalidate the pending route.'
$fallback.CalibrationResult = 0

Require (!(Choose @($native) @('1', '1', ''))) 'No temporary profile test without explicit consent.'
$result = Choose @($native) @('1', '1', 'YES', 'y')
Require ($result.Arguments.HdrDisplay -eq $native.Source -and $result.Arguments.AllowTemporaryHdrProfile -and
    $result.Arguments.ObserveHdr -and !$result.Arguments.ContainsKey('HdrFallback')) 'Explicit consent and visual evidence select the native HDR test.'
$native.MonitorPath = 'replacement'
Require (!(Test-RedlightPhysicalSelection $result @($native))) 'Do not retarget to a replacement monitor which reused the same display IDs.'
$native.MonitorPath = $result.MonitorPath
$native.PathId = 'changed'
Require (!(Test-RedlightPhysicalSelection $result @($native))) 'Do not retarget after display IDs change.'

$result = Choose @($native) @('1', '2', '')
Require ($result.Arguments.HdrFallback -eq 'Layered' -and !$result.Arguments.ContainsKey('AllowTemporaryHdrProfile')) 'Layered remains separate from native profile changes.'
$result = Choose @($fallback) @('1', '2', '')
Require ($result.Arguments.HdrFallback -eq 'Auto' -and !$result.Arguments.ContainsKey('AllowTemporaryHdrProfile')) 'Auto is offered when hardware calibration is unavailable.'
$sdr.User.AssociationResult = -1
Require (!(Choose @($sdr, $fallback) @())) 'Profile-free routes require a verifiable profile readback on all active displays.'
$fallback.System = $null
Require (!(Choose @($fallback) @())) 'A missing profile readback must not be treated as success.'

Require ((Get-RedlightVisualEvidence @{} $true $true) -eq 'notObserved') 'Requesting visual prompts without observations does not supply evidence.'
Require ((Get-RedlightVisualEvidence @{ warm = @{ observation = 'skip' } } $true $true) -eq 'skipped') 'Skip alone does not supply positive visual evidence.'
$phases = @{ warm = @{ observation = 'pass' }; pause = @{ observation = 'skip' } }
Require ((Get-RedlightVisualEvidence $phases $true $true) -eq 'partial') 'A mix of observed and skipped phases is partial evidence.'
$phases.pause.observation = 'fail'
Require ((Get-RedlightVisualEvidence $phases $true $true) -eq 'failed') 'An operator failure must remain distinguishable.'
foreach ($name in 'warm', 'pause', 'peekReleased', 'off', 'dim', 'displayOff', 'quit') {
    $phases[$name] = @{ observation = 'pass' }
}
Require ((Get-RedlightVisualEvidence $phases $true $true) -eq 'operatorObservation') 'All fallback visual phases must pass for complete visual evidence.'
Require ((Get-RedlightVisualEvidence $phases $true $false) -eq 'partial') 'Native checks also need observations of saturation and inversion.'

$surfaceKey = 'windows:monitor:' + $sdr.MonitorPath.ToUpperInvariant()
Require ((Get-RedlightSurfaceDisplay @($sdr, $native) $sdr.Source 'sdr' $surfaceKey).PathId -eq $sdr.PathId) 'Identify the exact SDR surface monitor.'
Require (!(Get-RedlightSurfaceDisplay @($native, $mirrored) $native.Source 'hdr' 'windows:monitor:MONITOR2')) 'Reject mirrored sources.'
Require (!(Get-RedlightSurfaceDisplay @($sdr) $sdr.Source 'hdr' $surfaceKey)) 'A changed mode invalidates the surface target.'
$replacement = [pscustomobject](New-Display 1 'sdr' $false)
$replacement.MonitorPath = 'replacement'
Require (!(Test-RedlightSurfaceDisplay @($replacement) $sdr $surfaceKey)) 'Reject replacement hardware with the same Windows source.'

$surfaces = New-RedlightSurfaceObservation
$surfaces.backend = 'Windows desktop-wide color transform'
$surfaces.display = @{ source = $sdr.Source; name = $sdr.Name }
$answers = [Collections.Generic.Queue[string]]::new([string[]]@('seen', '', 'seen', 'pass', 'fail'))
$read = { param($Prompt) $answers.Dequeue() }
Read-RedlightSurfaceObservation $surfaces 'neutral' { $true } $read
Read-RedlightSurfaceObservation $surfaces 'warm' { $true } $read
Require ($surfaces.neutralVerified -and $surfaces.warmVerified -and $answers.Count -eq 0) 'Both states must be verified and comparison prompts must skip unobserved baselines.'
Require ($surfaces.surfaces.Start.result -eq 'pass' -and $surfaces.surfaces.Search.result -eq 'skip' -and
    $surfaces.surfaces['Quick Settings'].result -eq 'fail') 'Keep positive, skipped and failed surface observations distinct.'

$changed = New-RedlightSurfaceObservation
$script:verifications = 0
$aborted = $false
try {
    Read-RedlightSurfaceObservation $changed 'neutral' { (++$script:verifications) -eq 1 } { 'seen' }
} catch {
    $aborted = $_.Exception.Message -match 'changed during observation'
}
Require ($aborted -and !$changed.neutralVerified -and $changed.surfaces.Start.neutral -eq 'notObserved') 'Do not accept answers after the monitor or effect changes.'
Write-Host 'Physical launcher routing and consent checks passed.'
