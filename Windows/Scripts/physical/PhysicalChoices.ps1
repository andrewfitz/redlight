function Get-RedlightHdrOptions($Target, [object[]]$Displays) {
    $eligiblePath = $Target.Mode -eq 'hdr' -and $Target.Source -and $Target.PathId -and $Target.MonitorPath -and
        $Target.MonitorPath -notmatch '[\s"\p{Cc}]' -and
        @($Displays | Where-Object Source -eq $Target.Source).Count -eq 1
    $currentUser = $Target.ScopeResult -eq 0 -and $Target.Scope -eq 1
    $mhc2 = $Target.CalibrationResult -eq 0 -and $Target.SupportsMhc2 -and
        $Target.CalibrationLutEntries -ge 2 -and $Target.CalibrationMatrixRows -ge 3 -and
        $Target.CalibrationMatrixColumns -ge 3
    $knownFallback = ($Target.ScopeResult -eq 0 -and $Target.Scope -eq 0) -or
        ($Target.CalibrationResult -eq 0 -and !$mhc2)
    $emptyOrSuccess = @(0, -2147024894, -2147023728)
    $profileBaseline = if ($Target.User.Extended.Name) {
        $Target.User.Extended.Sha256 -and $Target.User.Extended.Name -notlike 'Redlight-HDR-*'
    } else {
        $Target.User.Extended.Result -in $emptyOrSuccess -and $Target.System.Extended.Result -in $emptyOrSuccess -and
            !$Target.System.Extended.Name
    }
    $fallbackBaseline = $true
    foreach ($display in $Displays) {
        foreach ($scope in @($display.System, $display.User)) {
            if (!$scope -or !$scope.Standard -or !$scope.Extended -or
                $scope.AssociationResult -notin $emptyOrSuccess -or $scope.Standard.Result -notin $emptyOrSuccess -or
                $scope.Extended.Result -notin $emptyOrSuccess) {
                $fallbackBaseline = $false
            }
        }
    }
    @{
        Native = $eligiblePath -and $mhc2 -and $currentUser -and $Target.User.Extended -and $Target.System.Extended -and
            $Target.User.AssociationResult -in $emptyOrSuccess -and $profileBaseline
        Layered = $eligiblePath -and $fallbackBaseline
        Auto = $eligiblePath -and $fallbackBaseline -and $knownFallback
        ScRgb = $eligiblePath -and $fallbackBaseline -and $knownFallback
    }
}

function Test-RedlightSdrDesktop([object[]]$Displays) {
    $Displays.Count -gt 0 -and @($Displays | Where-Object Mode -ne 'sdr').Count -eq 0
}

function Read-RedlightMenuChoice([scriptblock]$Read, [string]$Prompt, [int]$Count) {
    while ($true) {
        $reply = [string](& $Read "$Prompt [0 to skip]")
        if (!$reply.Trim()) { return 0 }
        $number = 0
        if ([int]::TryParse($reply, [ref]$number) -and $number -ge 0 -and $number -le $Count) { return $number }
        Write-Host "Enter a number from 0 to $Count."
    }
}

function Select-RedlightPhysicalRun([object[]]$Displays, [scriptblock]$Read = { param($Prompt) Read-Host $Prompt }) {
    if (Test-RedlightSdrDesktop $Displays) {
        Write-Host 'Windows reports an SDR desktop. To run an HDR check, first turn on Use HDR in Settings > System > Display and reopen this launcher.'
        Write-Host '1. SDR standard test'
        Write-Host '2. SDR experimental per-display compositor'
        Write-Host '3. SDR DirectComposition tint'
        Write-Host '4. SDR layered tint'
        $choice = Read-RedlightMenuChoice $Read 'Select an SDR test' 4
        if (!$choice) { return $null }
        $arguments = @{ Backend = @('Default', 'MonitorCompositor', 'GpuTint', 'Layered')[$choice - 1] }
        $sleepWake = [string](& $Read 'Also test recovery after putting this PC to Sleep and waking it? Enter Y to include this check [y/N]')
        if ($sleepWake.Trim() -ieq 'y') { $arguments.ExerciseSleepWake = $true }
        return @{ Arguments = $arguments }
    }

    $targets = @(
        foreach ($display in ($Displays | Where-Object Mode -eq 'hdr')) {
            $options = Get-RedlightHdrOptions $display $Displays
            if ($options.Native -or $options.Layered) { @{ Display = $display; Options = $options } }
        }
    )
    if (!$targets.Count) {
        Write-Host 'No active HDR monitor is eligible for these checks, and the desktop is not confirmed as SDR.'
        Write-Host 'In Settings > System > Display, use Extend for multiple screens and enable Use HDR on the monitor you want to test.'
        Write-Host 'To run the SDR checks, switch all active displays to SDR, then reopen this launcher.'
        return $null
    }

    Write-Host 'Windows reports an active HDR desktop. To run the SDR checks instead, turn off HDR on each active display and reopen this launcher.'
    for ($index = 0; $index -lt $targets.Count; ++$index) {
        $display = $targets[$index].Display
        $name = $display.Name -replace '[\p{Cc}]', ''
        Write-Host "$($index + 1). $name ($($display.Source))"
    }
    $choice = Read-RedlightMenuChoice $Read 'Select the HDR monitor' $targets.Count
    if (!$choice) { return $null }
    $target = $targets[$choice - 1]
    $modes = @('Native', 'Layered', 'Auto', 'ScRgb' | Where-Object { $target.Options[$_] })
    $labels = @{
        Native = 'Windows HDR calibration profile (temporary profile changes; requires consent)'
        Layered = 'Layered HDR fallback (keeps Windows profiles unchanged)'
        Auto = 'Automatic HDR fallback (keeps Windows profiles unchanged)'
        ScRgb = 'DirectComposition scRGB HDR fallback (keeps Windows profiles unchanged)'
    }
    for ($index = 0; $index -lt $modes.Count; ++$index) { Write-Host "$($index + 1). $($labels[$modes[$index]])" }
    if (!$target.Options.Native) {
        Write-Host 'Windows did not report a usable current-user HDR calibration baseline for the native profile check.'
    }
    $choice = Read-RedlightMenuChoice $Read 'Select an HDR test' $modes.Count
    if (!$choice) { return $null }
    $mode = $modes[$choice - 1]
    $arguments = @{ HdrDisplay = $target.Display.Source }
    if ($mode -eq 'Native') {
        Write-Host 'The kit will temporarily install and select generated color profiles on this monitor, then verify restoration.'
        $consent = [string](& $Read 'Type YES to allow these temporary changes, or press Enter to skip')
        if ($consent.Trim() -cne 'YES') { return $null }
        $arguments.AllowTemporaryHdrProfile = $true
        if (Test-RedlightModeRecoveryBaseline $Displays) {
            $modeRecovery = [string](& $Read 'Also test recovery by turning HDR off and back on when prompted? Enter Y to include this check [y/N]')
            if ($modeRecovery.Trim() -ieq 'y') { $arguments.CheckHdrModeRecovery = $true }
        }
    } else {
        $arguments.HdrFallback = $mode
    }
    $observe = [string](& $Read 'Record visual HDR observations? Enter Y for the reference material prompts [y/N]')
    if ($observe.Trim() -ieq 'y') { $arguments.ObserveHdr = $true }
    @{ Arguments = $arguments; PathId = $target.Display.PathId; MonitorPath = $target.Display.MonitorPath; Mode = $mode }
}

function Test-RedlightPhysicalSelection($Selection, [object[]]$Displays) {
    if (!$Selection.Arguments.HdrDisplay) { return Test-RedlightSdrDesktop $Displays }
    $display = @($Displays | Where-Object {
        $_.Source -eq $Selection.Arguments.HdrDisplay -and $_.PathId -eq $Selection.PathId -and
            $_.MonitorPath -eq $Selection.MonitorPath
    })
    $display.Count -eq 1 -and (Get-RedlightHdrOptions $display[0] $Displays)[$Selection.Mode] -and
        (!$Selection.Arguments.CheckHdrModeRecovery -or (Test-RedlightModeRecoveryBaseline $Displays))
}

function Get-RedlightModeRecoveryDisplay($Target, [object[]]$Displays, [string]$Mode) {
    $matching = @($Displays | Where-Object {
        $_.Source -eq $Target.Source -or $_.PathId -eq $Target.PathId -or $_.MonitorPath -eq $Target.MonitorPath
    })
    if ($matching.Count -eq 1 -and $matching[0].Source -eq $Target.Source -and
        $matching[0].PathId -eq $Target.PathId -and $matching[0].MonitorPath -eq $Target.MonitorPath -and
        $matching[0].Mode -eq $Mode) { $matching[0] }
}

function Test-RedlightModeRecoveryBaseline([object[]]$Displays) {
    $emptyOrSuccess = @(0, -2147024894, -2147023728)
    foreach ($display in $Displays) {
        foreach ($scope in @($display.System, $display.User)) {
            if (!$scope -or $scope.AssociationResult -notin $emptyOrSuccess) { return $false }
            foreach ($profile in @($scope.Standard, $scope.Extended)) {
                if (!$profile -or $profile.Result -notin $emptyOrSuccess -or
                    ($profile.Name -and !$profile.Sha256)) { return $false }
            }
        }
    }
    $Displays.Count -gt 0
}

function Get-RedlightVisualEvidence([Collections.IDictionary]$Phases, [bool]$Requested, [bool]$Fallback, [bool]$ModeRecovery) {
    if (!$Requested) { return 'notObserved' }
    $expected = @('warm', 'pause', 'peekReleased', 'off', 'dim', 'displayOff', 'quit')
    if (!$Fallback) { $expected += 'desaturate', 'invert' }
    if ($ModeRecovery) { $expected += 'modeRecoveryHdr' }
    $answers = @($expected | ForEach-Object { $Phases[$_].observation })
    if ('fail' -in $answers) { return 'failed' }
    $count = @($answers | Where-Object { $_ -eq 'pass' }).Count
    if ($count -eq $expected.Count) { return 'operatorObservation' }
    if ($count -gt 0) { return 'partial' }
    if ('skip' -in $answers) { return 'skipped' }
    return 'notObserved'
}
