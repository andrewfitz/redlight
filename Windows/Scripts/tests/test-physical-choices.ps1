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

$changedMode = [pscustomobject](New-Display 2 'sdr' $true)
Require ((Get-RedlightModeRecoveryDisplay $native @($sdr, $changedMode) 'sdr').PathId -eq $native.PathId) 'Accept SDR on the same unmirrored target with other monitors connected.'
Require (!(Get-RedlightModeRecoveryDisplay $native @($sdr, $changedMode) 'hdr')) 'Require HDR to return on the original target, even when another SDR display is present.'
Require (!(Get-RedlightModeRecoveryDisplay $native @($sdr, $native) 'sdr')) 'Reject a toggle on the wrong monitor.'
Require (!(Get-RedlightModeRecoveryDisplay $native @($changedMode, $mirrored) 'sdr')) 'Reject a mirrored source during recovery.'
$changedMode.MonitorPath = 'replacement'
Require (!(Get-RedlightModeRecoveryDisplay $native @($changedMode) 'sdr')) 'Reject hardware replacement that reuses source and path IDs.'
$changedMode.MonitorPath = $native.MonitorPath
$changedMode.PathId = 'newPath'
Require (!(Get-RedlightModeRecoveryDisplay $native @($changedMode) 'sdr')) 'Reject a path change on the same monitor.'
$changedMode.PathId = $native.PathId
$changedMode.Mode = 'advancedColor'
Require (!(Get-RedlightModeRecoveryDisplay $native @($changedMode) 'sdr')) 'Require a confirmed SDR mode.'
Require (Test-RedlightModeRecoveryBaseline @($native, $sdr)) 'Known missing defaults permit a recovery check.'
$sdr.System.Standard.Name = 'calibration.icc'
Require (!(Test-RedlightModeRecoveryBaseline @($native, $sdr))) 'Require the file hash for a named profile on another active display.'
$sdr.System.Standard.Sha256 = 'fixture-hash'
Require (Test-RedlightModeRecoveryBaseline @($native, $sdr)) 'Verified named profiles permit a recovery check.'

$result = Choose @($sdr) @('9', '2', '')
Require ($result.Arguments.Backend -eq 'MonitorCompositor' -and !$result.Arguments.ExerciseSleepWake) 'SDR choices must retain their backend with no sleep check by default.'
Require (Test-RedlightPhysicalSelection $result @($sdr)) 'An all-SDR desktop must allow the SDR route.'
Require (!(Test-RedlightPhysicalSelection $result @($sdr, $fallback))) 'An active HDR path must invalidate a pending SDR selection.'
$result = Choose @($sdr) @('1', 'y')
Require ($result.Arguments.Backend -eq 'Default' -and $result.Arguments.ExerciseSleepWake) 'Opt in to the sleep and wake check from the SDR launcher.'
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
$result = Choose @($native) @('1', '1', 'YES', '', 'y')
Require ($result.Arguments.HdrDisplay -eq $native.Source -and $result.Arguments.AllowTemporaryHdrProfile -and
    $result.Arguments.ObserveHdr -and !$result.Arguments.CheckHdrModeRecovery -and
    !$result.Arguments.ContainsKey('HdrFallback')) 'Explicit consent and visual evidence select the native HDR test without mode recovery by default.'
$native.MonitorPath = 'replacement'
Require (!(Test-RedlightPhysicalSelection $result @($native))) 'Do not retarget to a replacement monitor which reused the same display IDs.'
$native.MonitorPath = $result.MonitorPath
$native.PathId = 'changed'
Require (!(Test-RedlightPhysicalSelection $result @($native))) 'Do not retarget after display IDs change.'

$result = Choose @($native, $sdr) @('1', '1', 'YES', 'Y', '')
Require ($result.Arguments.CheckHdrModeRecovery -and (Test-RedlightPhysicalSelection $result @($native, $sdr))) 'Opt in to mode recovery on an eligible native HDR monitor.'
$sdr.System.Standard.Sha256 = $null
Require (!(Test-RedlightPhysicalSelection $result @($native, $sdr))) 'Recheck readback for every monitor before starting mode recovery.'
$result = Choose @($native, $sdr) @('1', '1', 'YES', '')
Require (!$result.Arguments.CheckHdrModeRecovery -and (Test-RedlightPhysicalSelection $result @($native, $sdr))) 'The ordinary native check can still run when mode recovery readback is unavailable.'
$sdr.System.Standard.Sha256 = 'fixture-hash'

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
$phases.desaturate = @{ observation = 'pass' }
$phases.invert = @{ observation = 'pass' }
Require ((Get-RedlightVisualEvidence $phases $true $false $true) -eq 'partial') 'Mode recovery runs require observation of the recovered HDR effect for complete visual evidence.'
$phases.modeRecoveryHdr = @{ observation = 'pass' }
Require ((Get-RedlightVisualEvidence $phases $true $false $true) -eq 'operatorObservation') 'Record the return of the HDR effect as part of complete visual evidence.'

$surfaceKey = 'windows:monitor:' + $sdr.MonitorPath.ToUpperInvariant()
$single = Get-RedlightSurfaceDisplay @($sdr, $native) $sdr.Source 'sdr' $surfaceKey
Require ($single.Members[0].PathId -eq $sdr.PathId) 'Identify the exact SDR surface monitor.'
Require (!(Get-RedlightSurfaceDisplay @($native, $mirrored) $native.Source 'hdr' 'windows:monitor:MONITOR2')) 'Reject mirrored sources.'
Require (!(Get-RedlightSurfaceDisplay @($sdr) $sdr.Source 'hdr' $surfaceKey)) 'A changed mode invalidates the surface target.'
$replacement = [pscustomobject](New-Display 1 'sdr' $false)
$replacement.MonitorPath = 'replacement'
Require (!(Test-RedlightSurfaceDisplay @($replacement) $single $surfaceKey)) 'Reject replacement hardware with the same Windows source.'

$surfaces = New-RedlightSurfaceObservation
$surfaces.backend = 'Windows desktop-wide color transform'
Require (Select-RedlightSurfaceWitnesses $surfaces $single $surfaceKey { throw 'Single monitors need no witness prompt.' }) 'Record the single monitor directly.'
$answers = [Collections.Generic.Queue[string]]::new([string[]]@('seen', '', 'seen', 'seen', 'pass', 'skip', 'fail'))
$read = { param($Prompt) $answers.Dequeue() }
Read-RedlightSurfaceObservation $surfaces 'neutral' { $true } $read
Read-RedlightSurfaceObservation $surfaces 'warm' { $true } $read
Require ($surfaces.neutralVerified -and $surfaces.warmVerified -and $answers.Count -eq 0) 'Both states must be verified and comparison prompts must skip unobserved baselines.'
Require ($surfaces.surfaces.Start.result -eq 'pass' -and $surfaces.surfaces.Search.result -eq 'skip' -and
    $surfaces.surfaces['Quick Settings'].result -eq 'skip' -and
    $surfaces.surfaces['Redlight tray menu'].result -eq 'fail') 'Record an unchanged tray menu as a failure even when Start visibly warms.'
$verdict = Get-RedlightSurfaceVerdict $surfaces $true
$readback = @{ passed = $true; qualificationStatus = $verdict.qualificationStatus; windowsSurfaces = $verdict } |
    ConvertTo-Json -Depth 5 | ConvertFrom-Json
$reportedFailure = $false
try { Write-RedlightPhysicalObservationResult $readback 'product.json' }
catch {
    $reportedFailure = $_.Exception.Message -match 'Automated product checks passed. Windows surface observation failed: Redlight tray menu.'
}
Require ($reportedFailure -and $readback.qualificationStatus -eq 'failed') 'A reported surface failure must fail qualification after automation passes.'

$surfaces.surfaces['Redlight tray menu'].result = 'skip'
$verdict = Get-RedlightSurfaceVerdict $surfaces $true
$readback.qualificationStatus = $verdict.qualificationStatus
$readback.windowsSurfaces = $verdict
$message = Write-RedlightPhysicalObservationResult $readback 'product.json' 6>&1 | Out-String
Require ($readback.qualificationStatus -eq 'partial' -and $message -match 'observations were partial \(1 of 4 passed\)') 'Show an explicit partial result.'
$surfaces.surfaces.Start.result = 'skip'
$verdict = Get-RedlightSurfaceVerdict $surfaces $true
$readback.qualificationStatus = $verdict.qualificationStatus
$readback.windowsSurfaces = $verdict
$message = Write-RedlightPhysicalObservationResult $readback 'product.json' 6>&1 | Out-String
Require ($readback.qualificationStatus -eq 'partial' -and $message -match 'observations were skipped') 'Show an explicit skipped result.'

$allSurfaces = New-RedlightSurfaceObservation
Read-RedlightSurfaceObservation $allSurfaces 'neutral' { $true } { 'seen' }
Read-RedlightSurfaceObservation $allSurfaces 'warm' { $true } { 'pass' }
$verdict = Get-RedlightSurfaceVerdict $allSurfaces $true
$passedAll = $verdict.qualificationStatus -eq 'passed' -and $verdict.summary -eq 'All 4 desktop surface observations passed.'
Require $passedAll 'Require a warm comparison for the tray menu as well as the three Windows panels.'

$changed = New-RedlightSurfaceObservation
$script:verifications = 0
$aborted = $false
try {
    Read-RedlightSurfaceObservation $changed 'neutral' { (++$script:verifications) -eq 1 } { 'seen' }
} catch {
    $aborted = $_.Exception.Message -match 'changed during observation'
}
Require ($aborted -and !$changed.neutralVerified -and $changed.surfaces.Start.neutral -eq 'notObserved') 'Do not accept answers after the monitor or effect changes.'
$settled = New-RedlightSurfaceObservation
$script:verifications = 0
Read-RedlightSurfaceObservation $settled 'neutral' { (++$script:verifications) -ge 2 } { '' } -SettleSeconds 2
Require ($settled.neutralVerified -and $script:verifications -eq (2 + $settled.surfaces.Count)) 'Wait for the effect to settle before the first prompt.'

$first = [pscustomobject](New-Display 6 'sdr' $false)
$second = [pscustomobject](New-Display 7 'sdr' $false)
$first.PathId = 'adapter/0>adapter/1'
$second.PathId = 'adapter/0>adapter/2'
$second.Source = $first.Source
$cloneKey = 'windows:source:' + $first.Source.ToUpperInvariant()
$clones = Get-RedlightSurfaceDisplay @($second, $first) $first.Source 'sdr' $cloneKey
Require ($clones.Members.Count -eq 2 -and (Test-RedlightSurfaceDisplay @($first, $second) $clones $cloneKey)) 'Pin every all-SDR clone member independently of enumeration order.'
Require (!(Test-RedlightSurfaceDisplay @($first) $clones $cloneKey)) 'Reject a disconnected duplicate.'
$newSecond = $second.PSObject.Copy()
$newSecond.MonitorPath = 'replacement'
Require (!(Test-RedlightSurfaceDisplay @($first, $newSecond) $clones $cloneKey)) 'Reject a replaced duplicate.'
$newSecond.MonitorPath = $first.MonitorPath
Require (!(Get-RedlightSurfaceDisplay @($first, $newSecond) $first.Source 'sdr' $cloneKey)) 'Reject duplicate physical IDs.'
$newSecond.MonitorPath = $second.MonitorPath
$newSecond.Mode = 'unknown'
Require (!(Get-RedlightSurfaceDisplay @($first, $newSecond) $first.Source 'sdr' $cloneKey)) 'Do not infer SDR on an unknown clone member.'
$newSecond.Mode = 'hdr'
Require (!(Get-RedlightSurfaceDisplay @($first, $newSecond) $first.Source 'sdr' $cloneKey)) 'Reject an HDR/SDR duplicate group.'
$newSecond.Mode = 'sdr'
$newSecond.PathId = 'other/4>adapter/2'
Require (!(Get-RedlightSurfaceDisplay @($first, $newSecond) $first.Source 'sdr' $cloneKey)) 'Reject ambiguous GDI source aliases.'
$cloneEvidence = New-RedlightSurfaceObservation
Require (Select-RedlightSurfaceWitnesses $cloneEvidence $clones $cloneKey { '2' }) 'Allow observing one duplicate.'
Require ($cloneEvidence.display.members.Count -eq 2 -and $cloneEvidence.display.witnessedMembers.Count -eq 1 -and
    $cloneEvidence.display.witnessedMembers[0].monitorPath -eq $second.MonitorPath) 'Do not generalize from one duplicate.'
Require (Select-RedlightSurfaceWitnesses $cloneEvidence $clones $cloneKey { 'a' }) 'Allow expressly observing all duplicates.'
Require ($cloneEvidence.display.witnessedMembers.Count -eq 2) 'Record all witnessed members only with consent.'
$skipped = New-RedlightSurfaceObservation
Require (!(Select-RedlightSurfaceWitnesses $skipped $clones $cloneKey { '0' })) 'Allow skipping the duplicate observation.'
Require ($skipped.surfaces.Start.result -eq 'skip') 'No duplicate observation should count as a pass by default.'

# Match the runner's actual commands to the sequence exercised against ProductEngine in HdrPhysicalSequenceTests.
$hdrRunner = Join-Path (Split-Path $PSScriptRoot) 'physical/Test-RedlightHdr.ps1'
$tokens = $null
$errors = $null
$scriptAst = [Management.Automation.Language.Parser]::ParseFile($hdrRunner, [ref]$tokens, [ref]$errors)
Require (!$errors.Count) 'The HDR runner must parse before its command sequence can be checked.'
$runner = Join-Path (Split-Path $PSScriptRoot) 'physical/Test-RedlightPhysical.ps1'
$null = [Management.Automation.Language.Parser]::ParseFile($runner, [ref]$tokens, [ref]$errors)
Require (!$errors.Count) 'The physical runner must parse with the mode recovery switch.'
& {
    $phaseReader = $scriptAst.Find({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Save-HdrPhase'
    }, $false)
    # The real readback poller must discard earlier matches after a transient mode change.
    $body = [scriptblock]::Create($phaseReader.Extent.Text)
    . $body
    $samples = [Collections.Generic.Queue[string]]::new([string[]]@('sdr', 'sdr', 'unknown', 'sdr', 'sdr', 'sdr'))
    $report = @{ phases = @{} }
    $Fallback = $false
    $ObserveHdr = $false
    function Read-HdrPhase { @{ mode = $samples.Dequeue() } }
    function Start-Sleep { param([int]$Milliseconds) }
    Save-HdrPhase 'modeRecoverySdr' { param($readback) $readback.mode -eq 'sdr' } '' -StableSamples 3
    Require ($samples.Count -eq 0 -and $report.phases.modeRecoverySdr.consecutiveMatchingSamples -eq 3) `
        'A transient mode must reset the consecutive matching samples required for recovery.'
}
$workflow = $scriptAst.EndBlock.Statements | Where-Object { $_ -is [Management.Automation.Language.TryStatementAst] } | Select-Object -Last 1
$sequence = @($workflow.Body.FindAll({ param($node)
    $node -is [Management.Automation.Language.CommandAst] -and
        $node.GetCommandName() -in @('Invoke-HdrCli', 'Save-Restored', 'Save-Active')
}, $false) | ForEach-Object { $_.Extent.Text })
$warm = [Array]::FindIndex([string[]]$sequence, [Predicate[string]]{ param($command) $command.StartsWith("Save-Active 'warm'") })
Require ($warm -eq 5 -and
    $sequence[0] -ceq "Invoke-HdrCli @('display', 'all', 'off')" -and
    $sequence[1] -ceq "Invoke-HdrCli @('preset', 'day')" -and
    $sequence[2] -ceq "Invoke-HdrCli @('color', '55')" -and
    $sequence[3].StartsWith("Save-Restored 'setup'") -and
    $sequence[4] -ceq 'Invoke-HdrCli @(''display'', $selector, ''on'')') `
    'Prepare and verify the neutral HDR baseline before explicitly enabling the selected display.'
Write-Host 'Physical launcher routing and consent checks passed.'
