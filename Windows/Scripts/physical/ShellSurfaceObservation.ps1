function Get-RedlightSurfaceDisplay([object[]]$Displays, [string]$Source, [string]$Mode, [string]$DisplayKey) {
    $members = @($Displays | Where-Object Source -eq $Source | Sort-Object PathId)
    if (!$members.Count -or @($members | Where-Object {
        $_.Mode -ne $Mode -or [string]::IsNullOrWhiteSpace($_.PathId) -or [string]::IsNullOrWhiteSpace($_.MonitorPath)
    }).Count) {
        return
    }
    if ($members.Count -eq 1) {
        if (('windows:monitor:' + $members[0].MonitorPath.ToUpperInvariant()) -ne $DisplayKey) { return }
    } else {
        if ($Mode -ne 'sdr' -or ('windows:source:' + $Source.ToUpperInvariant()) -ne $DisplayKey -or
            @($members.PathId | ForEach-Object { ($_ -split '>', 2)[0] } | Sort-Object -Unique).Count -ne 1 -or
            @($members | Where-Object { $_.PathId -notmatch '^[^>]+>[^>]+$' }).Count) { return }
    }
    foreach ($member in $members) {
        if (@($Displays | Where-Object PathId -eq $member.PathId).Count -ne 1 -or
            @($Displays | Where-Object MonitorPath -eq $member.MonitorPath).Count -ne 1) { return }
    }
    @{ Source = $Source; Mode = $Mode; Members = $members }
}

function Test-RedlightSurfaceDisplay([object[]]$Displays, $Display, [string]$DisplayKey) {
    $current = Get-RedlightSurfaceDisplay $Displays $Display.Source $Display.Mode $DisplayKey
    if (!$current -or $current.Members.Count -ne $Display.Members.Count) { return $false }
    for ($index = 0; $index -lt $current.Members.Count; ++$index) {
        if ($current.Members[$index].PathId -ne $Display.Members[$index].PathId -or
            $current.Members[$index].MonitorPath -ne $Display.Members[$index].MonitorPath) { return $false }
    }
    return $true
}

function New-RedlightSurfaceObservation {
    [ordered]@{
        method = 'operatorComparison'
        display = $null
        backend = $null
        neutralVerified = $false
        warmVerified = $false
        reason = $null
        surfaces = [ordered]@{
            Start = [ordered]@{ neutral = 'notObserved'; result = 'notObserved' }
            Search = [ordered]@{ neutral = 'notObserved'; result = 'notObserved' }
            'Quick Settings' = [ordered]@{ neutral = 'notObserved'; result = 'notObserved' }
            'Redlight tray menu' = [ordered]@{ neutral = 'notObserved'; result = 'notObserved' }
        }
    }
}

function Select-RedlightSurfaceWitnesses($Evidence, $Display, [string]$DisplayKey,
    [scriptblock]$Read = { param($Prompt) Read-Host $Prompt }) {
    $members = @($Display.Members | ForEach-Object {
        [ordered]@{ name = $_.Name; pathId = $_.PathId; monitorPath = $_.MonitorPath }
    })
    $Evidence.display = [ordered]@{
        source = $Display.Source; mode = $Display.Mode; key = $DisplayKey
        members = $members; witnessedMembers = @()
    }
    if ($members.Count -eq 1) {
        $Evidence.display.witnessedMembers = $members
        return $true
    }
    Write-Host 'These monitors duplicate one SDR desktop. Choose a monitor you can identify, or A only if you can observe every duplicate.'
    for ($index = 0; $index -lt $members.Count; ++$index) {
        $member = $members[$index]
        $name = $member.name -replace '[\p{Cc}]', ''
        Write-Host "$($index + 1). $name ($($member.monitorPath))"
    }
    while ($true) {
        $reply = ([string](& $Read 'Which monitor can you observe? [monitor number/A for all/0 to skip]')).Trim()
        if (!$reply -or $reply -eq '0') {
            $Evidence.reason = 'Operator skipped monitor selection.'
            foreach ($entry in $Evidence.surfaces.Values) { $entry.neutral = $entry.result = 'skip' }
            return $false
        }
        if ($reply -ieq 'a') {
            $Evidence.display.witnessedMembers = $members
            return $true
        }
        $number = 0
        if ([int]::TryParse($reply, [ref]$number) -and $number -ge 1 -and $number -le $members.Count) {
            $Evidence.display.witnessedMembers = @($members[$number - 1])
            return $true
        }
    }
}

function Read-RedlightSurfaceObservation($Evidence, [ValidateSet('neutral', 'warm')][string]$Phase,
    [scriptblock]$Verify, [scriptblock]$Read = { param($Prompt) Read-Host $Prompt }, [int]$SettleSeconds = 0) {
    $keys = [ordered]@{
        Start = 'Windows key'
        Search = 'Win+S'
        'Quick Settings' = 'Win+A'
        'Redlight tray menu' = 'click the Redlight icon, under Show hidden icons if needed'
    }
    $phaseLabel = if ($Phase -eq 'neutral') { 'Neutral' } else { 'Warm' }
    $verifiedField = $Phase + 'Verified'
    if ($Phase -eq 'warm' -and !$Evidence.neutralVerified) {
        throw 'Verify the neutral appearance before recording a warm comparison.'
    }
    $deadline = [DateTime]::UtcNow.AddSeconds($SettleSeconds)
    $ready = & $Verify
    while (!$ready -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 100
        $ready = & $Verify
    }
    if (!$ready) {
        $Evidence.reason = "$phaseLabel effect or monitor could not be verified."
        throw $Evidence.reason
    }
    $names = @($Evidence.display.witnessedMembers | ForEach-Object { $_.name -replace '[\p{Cc}]', '' })
    Write-Host "$phaseLabel appearance on the selected monitor(s): $($names -join ', ') ($($Evidence.display.source))."
    foreach ($surface in $keys.Keys) {
        $entry = $Evidence.surfaces[$surface]
        if ($Phase -eq 'warm' -and $entry.neutral -ne 'seen') { continue }
        $verb = if ($Phase -eq 'neutral') { 'Enter seen or skip.' } else {
            'Enter pass if the panel visibly warmed/dimmed, fail if it stayed unchanged, or skip if unsure.'
        }
        Write-Host "Open $surface ($($keys[$surface])) on the selected monitor(s). If you chose all duplicates, observe every one. Skip if you cannot confirm the panel there. Close it before returning here. $verb"
        if ($surface -eq 'Redlight tray menu') {
            Write-Host 'Compare the menu background behind the Redlight title. Press Escape to close the menu.'
        }
        $options = if ($Phase -eq 'neutral') { @('seen', 'skip') } else { @('pass', 'fail', 'skip') }
        do {
            $answer = ([string](& $Read "$surface ($($options -join '/'))")).Trim().ToLowerInvariant()
            if (!$answer) { $answer = 'skip' }
        } until ($answer -in $options)
        if (!(& $Verify)) {
            $Evidence.reason = "$phaseLabel effect or monitor changed during observation of $surface."
            throw $Evidence.reason
        }
        if ($Phase -eq 'neutral') {
            $entry.neutral = $answer
            if ($answer -eq 'skip') { $entry.result = 'skip' }
        } else { $entry.result = $answer }
    }
    $Evidence[$verifiedField] = $true
    if ($Phase -eq 'warm') {
        Write-Host "Windows surfaces on $($Evidence.backend): $(
            ($keys.Keys | ForEach-Object { "$_ $($Evidence.surfaces[$_].result)" }) -join ', '
        )."
    }
}

function Get-RedlightSurfaceVerdict($Evidence, [bool]$AutomatedPassed) {
    $answers = @($Evidence.surfaces.GetEnumerator())
    $failed = @($answers | Where-Object { $_.Value.result -eq 'fail' } | ForEach-Object Key)
    $passed = @($answers | Where-Object { $_.Value.result -eq 'pass' }).Count
    $skipped = @($answers | Where-Object { $_.Value.result -eq 'skip' }).Count
    $outcome = if ($failed.Count) { 'failed' }
        elseif ($passed -eq $answers.Count -and $passed -gt 0 -and $Evidence.neutralVerified -and $Evidence.warmVerified) { 'passed' }
        elseif ($passed -gt 0) { 'partial' }
        elseif ($skipped -gt 0) { 'skipped' }
        else { 'notObserved' }
    @{
        outcome = $outcome
        qualificationStatus = $(if (!$AutomatedPassed -or $outcome -eq 'failed') { 'failed' }
            elseif ($outcome -eq 'passed') { 'passed' } else { 'partial' })
        summary = $(switch ($outcome) {
            'failed' { "Windows surface observation failed: $($failed -join ', ')." }
            'passed' { "All $passed desktop surface observations passed." }
            'partial' { "Windows surface observations were partial ($passed of $($answers.Count) passed)." }
            'skipped' { 'Windows surface observations were skipped.' }
            default { 'No Windows surface observations were recorded.' }
        })
    }
}

function Write-RedlightPhysicalObservationResult($Report, [string]$EvidencePath) {
    if (!$Report.passed) { throw "Automated product checks did not pass. See $EvidencePath." }
    if (!$Report.windowsSurfaces.summary -or $Report.qualificationStatus -notin @('passed', 'partial', 'failed')) {
        throw "Windows surface observations could not be read. See $EvidencePath."
    }
    $message = "Automated product checks passed. $($Report.windowsSurfaces.summary) See $EvidencePath."
    if ($Report.qualificationStatus -eq 'failed') { throw $message }
    Write-Host $message
}
