#Requires -Version 5.1
#Requires -PSEdition Desktop

# Invoked by the physical kit after package and desktop validation.
[CmdletBinding(DefaultParameterSetName = 'Profile')]
param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$DisplaySource,
    [string]$ExpectedPathId,
    [string]$ExpectedMonitorPath,
    [Parameter(Mandatory)][string]$EvidencePath,
    [Parameter(Mandatory, ParameterSetName = 'Profile')][switch]$AllowTemporaryHdrProfile,
    [Parameter(ParameterSetName = 'Profile')][switch]$CheckHdrModeRecovery,
    [Parameter(Mandatory, ParameterSetName = 'Fallback')]
    [ValidateSet('Auto', 'ScRgb', 'Layered')][string]$Fallback,
    [switch]$ObserveHdr,
    [switch]$ObserveWindowsSurfaces
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'PhysicalChoices.ps1')
if (!$Fallback -and !$AllowTemporaryHdrProfile) { throw 'Temporary HDR profile changes require explicit opt-in.' }
if (-not ('RedlightAcceptance.HdrProfileProbe' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'HdrProfileProbe.cs')
}
$cli = Join-Path (Split-Path $Executable) 'redlight.exe'
$hostExe = Join-Path (Split-Path $Executable) 'Redlight.Host.exe'
$sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run the HDR check from an unelevated Windows PowerShell window. The Redlight host rejects administrator tokens.'
    }
} finally { $identity.Dispose() }
$journal = Join-Path $env:LOCALAPPDATA 'Redlight\State\Hdr\ownership.json'
$previousProfile = $env:REDLIGHT_PROFILE_DIR
$previousForcedOverlay = $env:REDLIGHT_WINDOWS_FORCE_LAYERED_OVERLAY
$profileRoot = Join-Path (Split-Path $EvidencePath) 'isolated-profile'
$backend = 'Windows HDR calibration profile'
$layeredBackend = 'Win32 layered overlay'
$scRgbBackend = 'DirectComposition HDR tint overlay'
$fallbackBackends = switch ($Fallback) {
    'Auto' { $scRgbBackend; $layeredBackend }
    'ScRgb' { $scRgbBackend }
    'Layered' { $layeredBackend }
}
# Win32 FILE_NOT_FOUND and NOT_FOUND both represent a missing default or association list.
$emptyOrSuccess = @(0, -2147024894, -2147023728)
$report = [ordered]@{
    passed = $false
    mode = $(if ($Fallback) { 'hdrFallback' } else { 'hdr' })
    requestedFallback = $(if ($Fallback) { $Fallback })
    visualEvidence = 'notObserved'
    displaySource = $DisplaySource
    phases = [ordered]@{}
    hdrModeRecovery = [ordered]@{
        outcome = $(if ($CheckHdrModeRecovery) { 'pending' } else { 'skipped' })
        reason = $(if ($Fallback) { 'Requires the HDR calibration profile route.' } elseif (!$CheckHdrModeRecovery) { 'Not requested.' })
    }
    commands = [Collections.Generic.List[string]]::new()
    errors = [Collections.Generic.List[string]]::new()
}
if ($ObserveWindowsSurfaces) {
    . (Join-Path $PSScriptRoot 'ShellSurfaceObservation.ps1')
    $report.windowsSurfaces = New-RedlightSurfaceObservation
}
$attemptedStart = $false
$baseline = $null
$installedBefore = @()
$displayKey = $null
$restoreHdrMode = $false

function ComparisonJson($Value) {
    ConvertTo-Json -InputObject $Value -Depth 8 -Compress
}

function Invoke-HdrCli([string[]]$Arguments) {
    $report.commands.Add($Arguments -join ' ')
    $info = [Diagnostics.ProcessStartInfo]::new($cli)
    # Arguments are fixed tokens and a validated monitor device key. Use the
    # key for writes so display renumbering cannot redirect them.
    $info.Arguments = ($Arguments + '--json') -join ' '
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(15000)) {
            $process.Kill()
            throw "Timed out running Redlight $($Arguments -join ' ')."
        }
        if (![Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($stdout, $stderr), 15000)) {
            throw "Redlight $($Arguments -join ' ') left a command output stream open."
        }
        if ($process.ExitCode -ne 0) {
            throw "Redlight $($Arguments -join ' ') exited $($process.ExitCode). $($stderr.Result)"
        }
        if ($stdout.Result.Trim()) { ConvertFrom-Json -InputObject $stdout.Result }
    } finally {
        $process.Dispose()
    }
}

function Read-HdrPhase {
    $status = Invoke-HdrCli @('status')
    $native = @([RedlightAcceptance.HdrProfileProbe]::Read())
    $installed = @([RedlightAcceptance.HdrProfileProbe]::InstalledRedlightProfiles())
    $phase = [ordered]@{
        native = $native
        hostRunning = [bool]$status.running
        output = $status.outputReports | Where-Object key -eq $displayKey | Select-Object -First 1
        otherActiveOutputs = @($status.outputReports | Where-Object { $_.key -ne $displayKey -and $_.state -in @('active', 'partial') })
        outputError = $status.outputError
        pausedUntil = $status.pausedUntil
        peeking = [bool]$status.peeking
        fading = [bool]$status.fading
        on = [bool]$status.on
        color = $status.color.target
        whitepoint = $status.whitepoint.target
        displayEnabled = [bool]($status.displays | Where-Object key -eq $displayKey | Select-Object -First 1).enabled
        generatedFilesStillInstalled = @($installed | Where-Object { $_ -notin $installedBefore })
        previousGeneratedFilesMissing = @($installedBefore | Where-Object { $_ -notin $installed })
    }
    if ($CheckHdrModeRecovery) {
        $hostProcess = @(Get-Process -Name 'Redlight.Host' -ErrorAction SilentlyContinue |
            Where-Object { $_.SessionId -eq $sessionId -and $_.Path -eq $hostExe })
        $phase.hostIdentity = if ($hostProcess.Count -eq 1) {
            [ordered]@{ id = $hostProcess[0].Id; startedUtcTicks = $hostProcess[0].StartTime.ToUniversalTime().Ticks }
        }
    }
    $phase
}

function Test-ActiveProfile($Readback) {
    $active = $Readback.native | Where-Object PathId -eq $target.PathId | Select-Object -First 1
    $output = $Readback.output
    if (!$active -or !$Readback.hostRunning -or $Readback.fading -or $Readback.outputError -or
        $output.backend -ne $backend -or $output.state -ne 'active' -or
        $output.displayMode -ne 'hdr' -or $output.profileState -ne 'active') { return $false }
    $generated = $active.User.Extended
    if ($active.Mode -ne 'hdr' -or $active.ScopeResult -ne 0 -or $active.Scope -ne 1 -or
        $active.User.AssociationResult -notin $emptyOrSuccess -or $generated.Result -ne 0 -or !$generated.Sha256 -or
        $generated.Name -notmatch '^Redlight-HDR-[a-f0-9]{32}\.icc$' -or
        $Readback.generatedFilesStillInstalled.Count -ne 1 -or
        $Readback.previousGeneratedFilesMissing.Count -ne 0 -or
        $generated.Name -notin $Readback.generatedFilesStillInstalled -or
        $generated.Sha256 -eq $target.User.Extended.Sha256) {
        return $false
    }
    # The generic association list may omit the active EXTENDED profile.
    $reported = ComparisonJson @($active.User.Associations | Sort-Object)
    $original = ComparisonJson @($target.User.Associations | Sort-Object)
    $withCandidate = ComparisonJson @(($target.User.Associations + $generated.Name) | Sort-Object)
    if ($reported -cne $original -and $reported -cne $withCandidate) {
        return $false
    }
    (ComparisonJson $active.System) -ceq (ComparisonJson $target.System) -and
        (ComparisonJson $active.User.Standard) -ceq (ComparisonJson $target.User.Standard) -and
        (ComparisonJson @($Readback.native | Where-Object PathId -ne $target.PathId)) -ceq
            (ComparisonJson @($baseline | Where-Object PathId -ne $target.PathId))
}

function Test-UnchangedProfiles($Readback) {
    $Readback.generatedFilesStillInstalled.Count -eq 0 -and $Readback.previousGeneratedFilesMissing.Count -eq 0 -and
        (ComparisonJson $Readback.native) -ceq (ComparisonJson $baseline)
}

function Test-ActiveFallback($Readback) {
    $output = $Readback.output
    $Readback.hostRunning -and !$Readback.fading -and !$Readback.outputError -and
        $Readback.otherActiveOutputs.Count -eq 0 -and $output.backend -in $fallbackBackends -and
        $output.state -eq 'active' -and $output.displayMode -eq 'hdr' -and $output.profileState -ne 'active'
}

function Save-HdrPhase([string]$Name, [scriptblock]$Accept, [string]$Prompt, [int]$StableSamples = 1) {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    $consecutive = 0
    do {
        $readback = Read-HdrPhase
        $report.phases[$Name] = $readback
        if ($Fallback -and !(Test-UnchangedProfiles $readback)) {
            throw "The display configuration or profile readback changed during HDR fallback phase $Name."
        }
        if (& $Accept $readback) { $consecutive++ } else { $consecutive = 0 }
        if ($StableSamples -gt 1) { $readback.consecutiveMatchingSamples = $consecutive }
        if ($consecutive -ge $StableSamples) {
            if ($ObserveHdr -and $Prompt) {
                do { $answer = Read-Host "$Prompt Enter pass, fail or skip" }
                until ($answer -in @('pass', 'fail', 'skip'))
                $readback.observation = $answer.ToLowerInvariant()
                if ($answer -eq 'fail') { throw "Operator observed a failure during $Name." }
            }
            Write-Host "HDR $Name verified."
            return
        }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "HDR $Name did not reach the expected state. See the Windows profile and host readback."
}

function Test-ModeRecoveryHost($Readback, $Before) {
    $Readback.hostIdentity -and (ComparisonJson $Readback.hostIdentity) -ceq (ComparisonJson $Before.hostIdentity) -and
        $Readback.hostRunning -and $Readback.on -and $Readback.displayEnabled -and !$Readback.fading -and
        !$Readback.pausedUntil -and !$Readback.peeking -and !$Readback.outputError -and
        $Readback.otherActiveOutputs.Count -eq 0 -and $Readback.color -eq $Before.color -and
        $Readback.whitepoint -eq $Before.whitepoint
}

function Confirm-HdrModeRecovery {
    $before = $report.phases.displayOn
    if (!(Test-ModeRecoveryHost $before $before) -or $before.whitepoint -ne 55) {
        throw 'The active HDR readback did not identify one running packaged host with dimming enabled.'
    }
    $monitor = "$($target.Name -replace '[\p{Cc}]', '') ($($target.Source))"
    $script:restoreHdrMode = $true
    $null = Read-Host "On $monitor, turn Use HDR OFF in Settings > System > Display > HDR. Keep the display connected and press Enter when it settles"
    Save-HdrPhase 'modeRecoverySdr' {
        param($r)
        $sdr = Get-RedlightModeRecoveryDisplay $target $r.native 'sdr'
        $sdr -and (Test-ModeRecoveryHost $r $before) -and $r.output.displayMode -eq 'sdr' -and
            $r.output.profileState -ne 'active' -and $r.generatedFilesStillInstalled.Count -eq 0 -and
            $r.previousGeneratedFilesMissing.Count -eq 0 -and $sdr.ScopeResult -eq $target.ScopeResult -and
            $sdr.Scope -eq $target.Scope -and (ComparisonJson $sdr.System) -ceq (ComparisonJson $target.System) -and
            (ComparisonJson $sdr.User) -ceq (ComparisonJson $target.User) -and
            (ComparisonJson @($r.native | Where-Object PathId -ne $target.PathId)) -ceq
                (ComparisonJson @($baseline | Where-Object PathId -ne $target.PathId))
    } '' -StableSamples 3
    $null = Read-Host "On the same $monitor, turn Use HDR back ON and press Enter when it settles"
    Save-HdrPhase 'modeRecoveryHdr' {
        param($r)
        (Get-RedlightModeRecoveryDisplay $target $r.native 'hdr') -and
            (Test-ModeRecoveryHost $r $before) -and (Test-ActiveProfile $r)
    } 'Did the HDR dimming return on the selected monitor?' -StableSamples 3
    $script:restoreHdrMode = $false
}

function Save-Restored([string]$Name, [string]$Prompt, [scriptblock]$Check = { $true }) {
    Save-HdrPhase $Name {
        param($readback)
        !$readback.fading -and !$readback.outputError -and $readback.output.profileState -ne 'active' -and
            (Test-UnchangedProfiles $readback) -and
            (!$Fallback -or ($readback.output.state -ne 'active' -and $readback.output.state -ne 'partial' -and
                $readback.otherActiveOutputs.Count -eq 0)) -and (& $Check $readback)
    } $Prompt
}

function Save-Active([string]$Name, [string]$Prompt) {
    if ($Fallback) {
        Save-HdrPhase $Name { param($readback) Test-ActiveFallback $readback } $Prompt
        $report.phases[$Name].renderer = if ($report.phases[$Name].output.backend -eq $scRgbBackend) { 'scRGB' } else { 'layered' }
    } else {
        Save-HdrPhase $Name { param($readback) Test-ActiveProfile $readback } $Prompt
    }
}

function Stop-HdrHost {
    $null = Invoke-HdrCli @('quit')
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        $running = @(Get-Process -Name 'Redlight.Host' -ErrorAction SilentlyContinue |
            Where-Object { $_.SessionId -eq $sessionId -and $_.Path -eq $hostExe })
        if (!$running.Count) { return }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $deadline)
    throw 'The isolated Redlight host did not quit.'
}

try {
    if (Test-Path -LiteralPath $journal) {
        throw 'An HDR recovery journal already exists. Restore the previous Redlight run before qualifying this package.'
    }
    $baseline = @([RedlightAcceptance.HdrProfileProbe]::Read())
    $installedBefore = @([RedlightAcceptance.HdrProfileProbe]::InstalledRedlightProfiles())
    $report.phases.baseline = $baseline
    $report.installedRedlightProfilesAtBaseline = $installedBefore
    $selected = @($baseline | Where-Object Source -eq $DisplaySource)
    if ($selected.Count -ne 1 -or $selected[0].Mode -ne 'hdr' -or !$selected[0].MonitorPath) {
        throw 'Select one unmirrored active HDR display from -ListHdrDisplays. Enable Use HDR on that display first.'
    }
    $target = $selected[0]
    if (($ExpectedPathId -and $target.PathId -ne $ExpectedPathId) -or
        ($ExpectedMonitorPath -and $target.MonitorPath -ne $ExpectedMonitorPath)) {
        throw 'The selected HDR display changed. Reopen the launcher and select the display again.'
    }
    if ($CheckHdrModeRecovery -and (!(Get-RedlightModeRecoveryDisplay $target $baseline 'hdr') -or
        !(Test-RedlightModeRecoveryBaseline $baseline))) {
        throw 'The HDR mode recovery check requires one stable target and a verifiable Windows profile baseline on every active display.'
    }
    $currentUserScope = $target.ScopeResult -eq 0 -and $target.Scope -eq 1
    $usableMhc2 = $target.CalibrationResult -eq 0 -and $target.SupportsMhc2 -and
        $target.CalibrationLutEntries -ge 2 -and $target.CalibrationMatrixRows -ge 3 -and $target.CalibrationMatrixColumns -ge 3
    if ($Fallback) {
        # The unforced product can write a profile on a capable current-user path.
        # For a profile-free test, establish that one of its required gates is unavailable.
        $knownFallback = ($target.ScopeResult -eq 0 -and $target.Scope -eq 0) -or
            ($target.CalibrationResult -eq 0 -and !$usableMhc2)
        if ($Fallback -ne 'Layered' -and !$knownFallback) {
            throw 'Windows did not confirm that hardware calibration is unavailable. Use -HdrFallback Layered for a profile-free test.'
        }
        foreach ($path in $baseline) {
            foreach ($scope in @($path.System, $path.User)) {
                if ($scope.AssociationResult -notin $emptyOrSuccess -or $scope.Standard.Result -notin $emptyOrSuccess -or
                    $scope.Extended.Result -notin $emptyOrSuccess) {
                    throw "Windows did not provide a verifiable profile baseline for $($path.Source)."
                }
            }
        }
    } else {
        if (!$usableMhc2) { throw 'Windows did not report a usable MHC2 calibration pipeline for this monitor.' }
        if (!$currentUserScope -or $target.User.AssociationResult -notin $emptyOrSuccess) {
            throw 'The selected monitor must use current-user Windows color profiles.'
        }
        if ($target.User.Extended.Name) {
            if (!$target.User.Extended.Sha256 -or
                $target.User.Extended.Name -like 'Redlight-HDR-*') {
                throw 'The current-user HDR calibration profile is unreadable or already owned by Redlight.'
            }
            $report.baseline = 'namedUserProfile'
        } else {
            if ($target.User.Extended.Result -notin $emptyOrSuccess -or
                $target.System.Extended.Result -notin $emptyOrSuccess -or
                $target.System.Extended.Name) {
                throw 'Windows did not provide an unambiguous driver HDR baseline.'
            }
            $report.baseline = 'driverDefault'
        }
    }
    if ($target.MonitorPath -match '[\s"\p{Cc}]') {
        throw 'The selected Windows monitor has an unsupported device identifier.'
    }
    $report.display = $target.Name
    $report.secondaryDisplays = $baseline.Count - 1
    if ($ObserveHdr) {
        $report.observationSetup = Read-Host 'Open HDR-Reference.png or other HDR material on the selected display. Enter its name, the viewer and whether it reports HDR'
    }
    $preflight = @([RedlightAcceptance.HdrProfileProbe]::Read())
    if ((ComparisonJson $preflight) -cne (ComparisonJson $baseline)) {
        throw 'The Windows display configuration or profiles changed during setup. List displays again before retrying.'
    }

    [void][IO.Directory]::CreateDirectory($profileRoot)
    $env:REDLIGHT_PROFILE_DIR = $profileRoot
    if ($Fallback -eq 'Layered') { $env:REDLIGHT_WINDOWS_FORCE_LAYERED_OVERLAY = '1' }
    $displayKey = 'windows:monitor:' + $target.MonitorPath.ToUpperInvariant()
    $selector = 'key:' + $displayKey
    $attemptedStart = $true
    # The clean profile starts with neutral levels. Disable all outputs before requesting an effect.
    $initial = Invoke-HdrCli @('display', 'all', 'off')
    $display = @($initial.displays | Where-Object key -eq $displayKey)
    if ($display.Count -ne 1 -or !$initial.running -or [int]$display[0].number -lt 1) {
        throw 'The packaged host did not identify the selected Windows monitor.'
    }
    $displayNumber = [string][int]$display[0].number
    $report.displayNumber = $displayNumber
    $null = Invoke-HdrCli @('preset', 'day')
    $null = Invoke-HdrCli @('color', '55')
    Save-Restored 'setup' '' { param($r) $r.hostRunning -and !$r.on }
    $surfaceDisplay = $null
    if ($ObserveWindowsSurfaces) {
        $surfaceDisplay = Get-RedlightSurfaceDisplay $baseline $target.Source 'hdr' $displayKey
        if (!$surfaceDisplay) {
            $report.windowsSurfaces.reason = 'Windows did not confirm one unmirrored HDR monitor for the surface comparison.'
        }
    }
    if ($surfaceDisplay -and (Select-RedlightSurfaceWitnesses $report.windowsSurfaces $surfaceDisplay $displayKey)) {
        Read-RedlightSurfaceObservation $report.windowsSurfaces 'neutral' -SettleSeconds 15 -Verify {
            $phase = Read-HdrPhase
            $phase.hostRunning -and !$phase.on -and !$phase.fading -and !$phase.outputError -and
                $phase.output.profileState -ne 'active' -and (Test-UnchangedProfiles $phase) -and
                (Test-RedlightSurfaceDisplay $phase.native $surfaceDisplay $displayKey)
        }
    }
    # Enabling a display turns the effect on. Target this display explicitly because a
    # fresh profile's master On has no remembered selection and can enable the primary instead.
    $null = Invoke-HdrCli @('display', $selector, 'on')
    Save-Active 'warm' 'Did neutral HDR patches become visibly warmer on the selected monitor only?'
    if ($surfaceDisplay) {
        $report.windowsSurfaces.backend = $report.phases.warm.output.backend
        Read-RedlightSurfaceObservation $report.windowsSurfaces 'warm' -SettleSeconds 15 -Verify {
            $phase = Read-HdrPhase
            $active = if ($Fallback) {
                (Test-ActiveFallback $phase) -and (Test-UnchangedProfiles $phase)
            } else { Test-ActiveProfile $phase }
            $active -and $phase.on -and $phase.color -eq 55 -and $phase.whitepoint -eq $report.phases.warm.whitepoint -and
                $phase.output.backend -eq $report.windowsSurfaces.backend -and
                (Test-RedlightSurfaceDisplay $phase.native $surfaceDisplay $displayKey)
        }
    }

    $null = Invoke-HdrCli @('pause', '10')
    Save-Restored 'pause' 'Did Pause restore the baseline appearance?' { param($r) $r.pausedUntil }
    $null = Invoke-HdrCli @('resume')
    Save-Active 'resume'
    if ($ObserveHdr) { Write-Host 'Watch the display now for the briefly restored appearance during Peek.' }
    $null = Invoke-HdrCli @('peek', 'on')
    Save-Restored 'peek' '' { param($r) $r.peeking }
    $null = Invoke-HdrCli @('peek', 'off')
    Save-Active 'peekReleased' 'Did Peek briefly restore the baseline appearance?'

    $null = Invoke-HdrCli @('off')
    Save-Restored 'off' 'Did Off restore the baseline appearance?' { param($r) !$r.on }
    $null = Invoke-HdrCli @('preset', 'day')
    $null = Invoke-HdrCli @('whitepoint', '55')
    $null = Invoke-HdrCli @('on')
    Save-Active 'dim' 'Did bright HDR patches become visibly dimmer on the selected monitor only?'

    if (!$Fallback) {
        $null = Invoke-HdrCli @('preset', 'day')
        Save-Restored 'beforeDesaturate'
        $null = Invoke-HdrCli @('saturation', '0')
        $null = Invoke-HdrCli @('saturation', 'on')
        Save-Active 'desaturate' 'Did the HDR color patches become gray?'
        $null = Invoke-HdrCli @('saturation', 'off')
        Save-Restored 'beforeInvert'
        $null = Invoke-HdrCli @('display', $selector, 'invert', 'on')
        Save-Active 'invert' 'Did the dark and bright HDR patches switch polarity?'
        $null = Invoke-HdrCli @('display', $selector, 'invert', 'off')
        Save-Restored 'afterInvert'

        $hashes = foreach ($phase in 'warm', 'dim', 'desaturate', 'invert') {
            ($report.phases[$phase].native | Where-Object PathId -eq $target.PathId).User.Extended.Sha256
        }
        if (@($hashes | Sort-Object -Unique).Count -ne 4) {
            throw 'Distinct HDR effects produced identical default profile bytes.'
        }

        $null = Invoke-HdrCli @('whitepoint', '55')
        Save-Active 'beforeDisplayOff'
    }
    $null = Invoke-HdrCli @('display', $selector, 'off')
    Save-Restored 'displayOff' 'Did disabling the selected display restore its baseline appearance?' { param($r) !$r.displayEnabled }
    $null = Invoke-HdrCli @('display', $selector, 'on')
    Save-Active 'displayOn'
    if ($CheckHdrModeRecovery) { Confirm-HdrModeRecovery }
    Stop-HdrHost
    Save-Restored 'quit' 'Did Quit restore the baseline appearance?' { param($r) !$r.hostRunning }
    if (Test-Path -LiteralPath $journal) { throw 'The HDR recovery journal remains after Quit.' }
    if ($CheckHdrModeRecovery) { $report.hdrModeRecovery.outcome = 'passed' }
    $attemptedStart = $false
    $report.passed = $true
} catch {
    $report.errors.Add($_.Exception.Message)
    if ($CheckHdrModeRecovery) {
        $report.hdrModeRecovery.outcome = 'failed'
        $report.hdrModeRecovery.reason = $_.Exception.Message
    }
    throw
} finally {
    if ($attemptedStart) {
        if ($restoreHdrMode) {
            Write-Warning 'Set Use HDR back to ON for the selected monitor in Windows Settings to restore the original display mode.'
        }
        try {
            Stop-HdrHost
        } catch {
            $report.errors.Add($_.Exception.Message)
            Write-Warning "The HDR host could not be stopped. Keep the isolated profile and evidence under $(Split-Path $EvidencePath)."
        }
        try {
            if ($restoreHdrMode) {
                $null = Read-Host 'In Settings, confirm Use HDR is back ON for the selected monitor, then press Enter to verify cleanup'
            }
            Save-Restored 'cleanup' '' { param($r) !$r.hostRunning }
            if (Test-Path -LiteralPath $journal) { throw 'The HDR recovery journal remains after cleanup.' }
        } catch {
            $report.errors.Add($_.Exception.Message)
            Write-Warning "HDR cleanup requires attention. Keep the isolated profile and evidence under $(Split-Path $EvidencePath)."
        }
    }
    $env:REDLIGHT_PROFILE_DIR = $previousProfile
    $env:REDLIGHT_WINDOWS_FORCE_LAYERED_OVERLAY = $previousForcedOverlay
    $report.visualEvidence = Get-RedlightVisualEvidence $report.phases ([bool]$ObserveHdr) ([bool]$Fallback) ([bool]$CheckHdrModeRecovery)
    if ($ObserveWindowsSurfaces) {
        $verdict = Get-RedlightSurfaceVerdict $report.windowsSurfaces $report.passed
        $report.windowsSurfaces.outcome = $verdict.outcome
        $report.windowsSurfaces.summary = $verdict.summary
        $report.qualificationStatus = $verdict.qualificationStatus
    }
    $report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $EvidencePath -Encoding UTF8
    if ($report.passed) {
        $visualResult = switch ($report.visualEvidence) {
            'operatorObservation' { 'all visual phases passed' }
            'partial' { 'only some visual phases were observed' }
            'skipped' { 'visual observations were skipped' }
            default { 'no visual observations were recorded' }
        }
        Write-Host "Automated HDR checks passed; $visualResult."
    }
}
