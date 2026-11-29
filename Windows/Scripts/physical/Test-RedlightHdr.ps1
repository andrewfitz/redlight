# Invoked by the physical kit after package and desktop validation.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$DisplaySource,
    [Parameter(Mandatory)][string]$EvidencePath,
    [Parameter(Mandatory)][switch]$AllowTemporaryHdrProfile,
    [switch]$ObserveHdr
)

$ErrorActionPreference = 'Stop'
if (!$AllowTemporaryHdrProfile) { throw 'Temporary HDR profile changes require explicit opt-in.' }
if (-not ('RedlightAcceptance.HdrProfileProbe' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'HdrProfileProbe.cs')
}
$cli = Join-Path (Split-Path $Executable) 'redlight.exe'
$hostExe = Join-Path (Split-Path $Executable) 'Redlight.Host.exe'
$sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
$journal = Join-Path $env:LOCALAPPDATA 'Redlight\State\Hdr\ownership.json'
$previousProfile = $env:REDLIGHT_PROFILE_DIR
$profileRoot = Join-Path (Split-Path $EvidencePath) 'isolated-profile'
$backend = 'Windows HDR calibration profile'
$report = [ordered]@{
    passed = $false
    mode = 'hdr'
    visualEvidence = if ($ObserveHdr) { 'operatorObservation' } else { 'notObserved' }
    displaySource = $DisplaySource
    phases = [ordered]@{}
    commands = [Collections.Generic.List[string]]::new()
    errors = [Collections.Generic.List[string]]::new()
}
$attemptedStart = $false
$baseline = $null
$installedBefore = @()
$displayKey = $null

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
    [ordered]@{
        native = $native
        hostRunning = [bool]$status.running
        output = $status.outputReports | Where-Object key -eq $displayKey | Select-Object -First 1
        outputError = $status.outputError
        pausedUntil = $status.pausedUntil
        peeking = [bool]$status.peeking
        fading = [bool]$status.fading
        on = [bool]$status.on
        displayEnabled = [bool]($status.displays | Where-Object key -eq $displayKey | Select-Object -First 1).enabled
        generatedFilesStillInstalled = @($installed | Where-Object { $_ -notin $installedBefore })
        previousGeneratedFilesMissing = @($installedBefore | Where-Object { $_ -notin $installed })
    }
}

function Test-ActiveProfile($Readback) {
    $active = $Readback.native | Where-Object PathId -eq $target.PathId | Select-Object -First 1
    $output = $Readback.output
    if (!$active -or !$Readback.hostRunning -or $Readback.fading -or $Readback.outputError -or
        $output.backend -ne $backend -or $output.state -ne 'active' -or
        $output.displayMode -ne 'hdr' -or $output.profileState -ne 'active') { return $false }
    $generated = $active.User.Extended
    if ($active.Mode -ne 'hdr' -or $active.ScopeResult -ne 0 -or $active.Scope -ne 1 -or
        $active.User.AssociationResult -ne 0 -or $generated.Result -ne 0 -or !$generated.Sha256 -or
        $generated.Name -notmatch '^Redlight-HDR-[a-f0-9]{32}\.icc$' -or
        $Readback.generatedFilesStillInstalled.Count -ne 1 -or
        $Readback.previousGeneratedFilesMissing.Count -ne 0 -or
        $generated.Name -notin $Readback.generatedFilesStillInstalled -or
        $generated.Sha256 -eq $target.User.Extended.Sha256 -or $generated.Name -notin $active.User.Associations -or
        $active.User.Associations.Count -ne ($target.User.Associations.Count + 1)) {
        return $false
    }
    foreach ($name in $target.User.Associations) {
        if ($name -notin $active.User.Associations) { return $false }
    }
    (ComparisonJson $active.System) -ceq (ComparisonJson $target.System) -and
        (ComparisonJson $active.User.Standard) -ceq (ComparisonJson $target.User.Standard) -and
        (ComparisonJson @($Readback.native | Where-Object PathId -ne $target.PathId)) -ceq
            (ComparisonJson @($baseline | Where-Object PathId -ne $target.PathId))
}

function Save-HdrPhase([string]$Name, [scriptblock]$Accept, [string]$Prompt) {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        $readback = Read-HdrPhase
        $report.phases[$Name] = $readback
        if (& $Accept $readback) {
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

function Save-Restored([string]$Name, [string]$Prompt, [scriptblock]$Check = { $true }) {
    Save-HdrPhase $Name {
        param($readback)
        !$readback.fading -and !$readback.outputError -and $readback.output.profileState -ne 'active' -and
            $readback.generatedFilesStillInstalled.Count -eq 0 -and $readback.previousGeneratedFilesMissing.Count -eq 0 -and
            (ComparisonJson $readback.native) -ceq (ComparisonJson $baseline) -and (& $Check $readback)
    } $Prompt
}

function Save-Active([string]$Name, [string]$Prompt) {
    Save-HdrPhase $Name { param($readback) Test-ActiveProfile $readback } $Prompt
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
    if ($target.CalibrationResult -ne 0 -or !$target.SupportsMhc2 -or $target.CalibrationLutEntries -lt 2 -or
        $target.CalibrationMatrixRows -lt 3 -or $target.CalibrationMatrixColumns -lt 3) {
        throw 'Windows did not report a usable MHC2 calibration pipeline for this monitor.'
    }
    if ($target.ScopeResult -ne 0 -or $target.Scope -ne 1 -or $target.User.AssociationResult -ne 0) {
        throw 'The selected monitor must use current-user Windows color profiles.'
    }
    if ($target.User.Extended.Name) {
        if (!$target.User.Extended.Sha256 -or $target.User.Extended.Name -notin $target.User.Associations -or
            $target.User.Extended.Name -like 'Redlight-HDR-*') {
            throw 'The current-user HDR calibration profile is unreadable, unassociated or already owned by Redlight.'
        }
        $report.baseline = 'namedUserProfile'
    } else {
        $notFound = -2147023728 # HRESULT_FROM_WIN32(ERROR_NOT_FOUND), 0x80070490
        if ($target.User.Extended.Result -notin @(0, $notFound) -or
            $target.System.Extended.Result -notin @(0, $notFound) -or
            $target.System.Extended.Name -or $target.User.Associations.Count -ne 0) {
            throw 'Windows did not provide an unambiguous driver HDR baseline.'
        }
        $report.baseline = 'driverDefault'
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
    $null = Invoke-HdrCli @('off')
    $null = Invoke-HdrCli @('display', $selector, 'on')
    $null = Invoke-HdrCli @('preset', 'day')
    $null = Invoke-HdrCli @('color', '55')
    Save-Restored 'setup' '' { param($r) $r.hostRunning -and !$r.on }
    $null = Invoke-HdrCli @('on')
    Save-Active 'warm' 'Did neutral HDR patches become visibly warmer on the selected monitor only?'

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
    $null = Invoke-HdrCli @('display', $selector, 'off')
    Save-Restored 'displayOff' 'Did disabling the selected display restore its baseline appearance?' { param($r) !$r.displayEnabled }
    $null = Invoke-HdrCli @('display', $selector, 'on')
    Save-Active 'displayOn'
    Stop-HdrHost
    Save-Restored 'quit' 'Did Quit restore the baseline appearance?' { param($r) !$r.hostRunning }
    if (Test-Path -LiteralPath $journal) { throw 'The HDR recovery journal remains after Quit.' }
    $attemptedStart = $false
    $report.passed = $true
} catch {
    $report.errors.Add($_.Exception.Message)
    throw
} finally {
    if ($attemptedStart) {
        try {
            Stop-HdrHost
            Save-Restored 'cleanup' '' { param($r) !$r.hostRunning }
        } catch {
            $report.errors.Add($_.Exception.Message)
            Write-Warning "HDR cleanup requires attention. Keep the isolated profile and evidence under $(Split-Path $EvidencePath)."
        }
    }
    $env:REDLIGHT_PROFILE_DIR = $previousProfile
    $report | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $EvidencePath -Encoding UTF8
}
