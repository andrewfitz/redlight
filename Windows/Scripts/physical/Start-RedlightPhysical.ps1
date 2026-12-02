#Requires -Version 5.1
#Requires -PSEdition Desktop

$ErrorActionPreference = 'Stop'
try {
    . (Join-Path $PSScriptRoot 'PhysicalChoices.ps1')
    if (-not ('RedlightAcceptance.HdrProfileProbe' -as [type])) {
        Add-Type -Path (Join-Path $PSScriptRoot 'HdrProfileProbe.cs')
    }
    $displays = @([RedlightAcceptance.HdrProfileProbe]::Read())
    $selection = Select-RedlightPhysicalRun $displays
    if (!$selection) { exit 2 }
    $surfaces = [string](Read-Host 'Also compare filtering of Start, Search, Quick Settings and the Redlight tray menu? Enter Y to record observations [y/N]')
    if (!(Test-RedlightPhysicalSelection $selection @([RedlightAcceptance.HdrProfileProbe]::Read()))) {
        throw 'The Windows display configuration changed. Reopen the launcher and select the test again.'
    }
    $arguments = $selection.Arguments
    if ($surfaces.Trim() -ieq 'y') { $arguments.ObserveWindowsSurfaces = $true }
    if ($arguments.HdrDisplay) {
        $arguments.ExpectedHdrPathId = $selection.PathId
        $arguments.ExpectedHdrMonitorPath = $selection.MonitorPath
    } else { $arguments.ConfirmSdrDesktop = $true }
    & (Join-Path $PSScriptRoot 'Test-RedlightPhysical.ps1') -ObserveInstallation @arguments
    exit 0
} catch {
    Write-Host $_.Exception.Message
    exit 1
}
