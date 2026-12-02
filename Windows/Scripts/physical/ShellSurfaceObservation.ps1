function Get-RedlightSurfaceDisplay([object[]]$Displays, [string]$Source, [string]$Mode, [string]$DisplayKey) {
    $matches = @($Displays | Where-Object Source -eq $Source)
    if ($matches.Count -ne 1) { return }
    $display = $matches[0]
    if ($display.Mode -eq $Mode -and $display.PathId -and $display.MonitorPath -and
        ('windows:monitor:' + $display.MonitorPath.ToUpperInvariant()) -eq $DisplayKey) { $display }
}

function Test-RedlightSurfaceDisplay([object[]]$Displays, $Display, [string]$DisplayKey) {
    $current = Get-RedlightSurfaceDisplay $Displays $Display.Source $Display.Mode $DisplayKey
    $null -ne $current -and $current.PathId -eq $Display.PathId -and $current.MonitorPath -eq $Display.MonitorPath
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
        }
    }
}

function Read-RedlightSurfaceObservation($Evidence, [ValidateSet('neutral', 'warm')][string]$Phase,
    [scriptblock]$Verify, [scriptblock]$Read = { param($Prompt) Read-Host $Prompt }) {
    $keys = [ordered]@{ Start = 'Windows key'; Search = 'Win+S'; 'Quick Settings' = 'Win+A' }
    $phaseLabel = if ($Phase -eq 'neutral') { 'Neutral' } else { 'Warm' }
    $verifiedField = $Phase + 'Verified'
    if ($Phase -eq 'warm' -and !$Evidence.neutralVerified) {
        throw 'Verify the neutral appearance before recording a warm comparison.'
    }
    if (!(& $Verify)) {
        $Evidence.reason = "$phaseLabel effect or monitor could not be verified."
        throw $Evidence.reason
    }
    $name = $Evidence.display.name -replace '[\p{Cc}]', ''
    Write-Host "$phaseLabel appearance on $name ($($Evidence.display.source))."
    foreach ($surface in $keys.Keys) {
        $entry = $Evidence.surfaces[$surface]
        if ($Phase -eq 'warm' -and $entry.neutral -ne 'seen') { continue }
        $verb = if ($Phase -eq 'neutral') { 'Enter seen or skip.' } else {
            'Enter pass if the panel visibly warmed/dimmed, fail if it stayed unchanged, or skip if unsure.'
        }
        Write-Host "Open $surface ($($keys[$surface])) on the indicated monitor. Skip if it opens on a different monitor. Close it before returning here. $verb"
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
