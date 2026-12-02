#Requires -Version 5.1
#Requires -PSEdition Desktop

# Run in an unlocked local Windows PowerShell 5.1 desktop on physical AMD64 or ARM64 hardware.
[CmdletBinding(DefaultParameterSetName = 'Sdr')]
param(
    [Parameter(ParameterSetName = 'Sdr')]
    [Parameter(ParameterSetName = 'Hdr')]
    [Parameter(ParameterSetName = 'HdrFallback')]
    [string]$ProductZip,

    [Parameter(ParameterSetName = 'Sdr')]
    [ValidateSet('Default', 'MonitorCompositor', 'GpuTint', 'Layered')]
    [string]$Backend = 'Default',

    [Parameter(ParameterSetName = 'Sdr')]
    [switch]$ConfirmSdrDesktop,

    [Parameter(ParameterSetName = 'Sdr')]
    [switch]$ExerciseSleepWake,

    [Parameter(Mandatory, ParameterSetName = 'ListHdr')]
    [switch]$ListHdrDisplays,

    [Parameter(Mandatory, ParameterSetName = 'Hdr')]
    [Parameter(Mandatory, ParameterSetName = 'HdrFallback')]
    [string]$HdrDisplay,

    [Parameter(ParameterSetName = 'Hdr')]
    [Parameter(ParameterSetName = 'HdrFallback')]
    [string]$ExpectedHdrPathId,

    [Parameter(ParameterSetName = 'Hdr')]
    [Parameter(ParameterSetName = 'HdrFallback')]
    [string]$ExpectedHdrMonitorPath,

    [Parameter(Mandatory, ParameterSetName = 'Hdr')]
    [switch]$AllowTemporaryHdrProfile,

    [Parameter(ParameterSetName = 'Hdr')]
    [switch]$CheckHdrModeRecovery,

    [Parameter(Mandatory, ParameterSetName = 'HdrFallback')]
    [ValidateSet('Auto', 'ScRgb', 'Layered')]
    [string]$HdrFallback,

    [Parameter(ParameterSetName = 'Hdr')]
    [Parameter(ParameterSetName = 'HdrFallback')]
    [switch]$ObserveHdr,

    [Parameter(ParameterSetName = 'Sdr')]
    [Parameter(ParameterSetName = 'Hdr')]
    [Parameter(ParameterSetName = 'HdrFallback')]
    [switch]$ObserveWindowsSurfaces,

    [Parameter(ParameterSetName = 'Sdr')]
    [Parameter(ParameterSetName = 'Hdr')]
    [Parameter(ParameterSetName = 'HdrFallback')]
    [switch]$ObserveInstallation,

    [Parameter(ParameterSetName = 'Sdr')]
    [Parameter(ParameterSetName = 'Hdr')]
    [Parameter(ParameterSetName = 'HdrFallback')]
    [string]$EvidenceRoot = (Join-Path $env:LOCALAPPDATA 'Redlight-Physical-Evidence')
)

$ErrorActionPreference = 'Stop'
if ($ObserveWindowsSurfaces) { . (Join-Path $PSScriptRoot 'ShellSurfaceObservation.ps1') }
$hdrRun = $PSCmdlet.ParameterSetName -in @('Hdr', 'HdrFallback')
if ($PSCmdlet.ParameterSetName -eq 'Hdr' -and !$AllowTemporaryHdrProfile) {
    throw 'Temporary HDR profile changes require explicit opt-in.'
}
if ($ListHdrDisplays) {
    if (-not ('RedlightAcceptance.HdrProfileProbe' -as [type])) {
        Add-Type -Path (Join-Path $PSScriptRoot 'HdrProfileProbe.cs')
    }
    [RedlightAcceptance.HdrProfileProbe]::Read() |
        Select-Object Source, Name, Mode, BitsPerColorChannel, Scope,
            @{ Name = 'UserHdrProfile'; Expression = { $_.User.Extended.Name } }
    return
}
$harness = Join-Path $PSScriptRoot 'test-product.ps1'
if (!(Test-Path -LiteralPath $harness -PathType Leaf)) {
    $harness = Join-Path (Split-Path $PSScriptRoot) 'test-product.ps1'
}

$productPattern = '^Redlight-([a-zA-Z0-9.+-]+)-win-(arm64|x64)\.zip$'
if (!$ProductZip) {
    $bundles = @(Get-ChildItem -LiteralPath $PSScriptRoot -File -Filter 'Redlight-*-win-*.zip' |
        Where-Object Name -cmatch $productPattern)
    if ($bundles.Count -ne 1) { throw 'Supply -ProductZip with the path to the published ARM64 or x64 product ZIP.' }
    $ProductZip = $bundles[0].FullName
}
$archive = Get-Item -LiteralPath $ProductZip
if ($archive.PSIsContainer -or $archive.Name -cnotmatch $productPattern) {
    throw 'Supply a published Redlight ARM64 or x64 product ZIP.'
}
$packageVersion = $Matches[1]
$architecture = $Matches[2]
. (Join-Path $PSScriptRoot 'InstalledObservation.ps1')
$platform = Get-RedlightPhysicalArchitecture $architecture
$checksum = (Get-Content -LiteralPath "$($archive.FullName).sha256" -Raw).Trim()
if ($checksum -notmatch '^([0-9A-Fa-f]{64})\s+(.+)$' -or $Matches[2] -cne $archive.Name) {
    throw 'The published SHA256 sidecar must name the product ZIP exactly.'
}
$expectedHash = $Matches[1]
$actualHash = (Get-FileHash -LiteralPath $archive.FullName -Algorithm SHA256).Hash
if ($actualHash -ne $expectedHash) { throw 'Product ZIP SHA256 verification failed.' }

$sessionId = [Diagnostics.Process]::GetCurrentProcess().SessionId
if (!$sessionId -or ![Environment]::UserInteractive -or $env:SESSIONNAME -like 'RDP-*') {
    throw 'Run from an unlocked local desktop session on the physical PC.'
}
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run the physical check from an unelevated Windows PowerShell window. The Redlight host rejects administrator tokens.'
    }
} finally { $identity.Dispose() }
$processors = @(Get-CimInstance Win32_Processor | Select-Object Name, Architecture)
if (!$processors.Count -or @($processors | Where-Object Architecture -ne $platform.processor).Count) {
    throw "This kit requires a native $($platform.name) Windows PC to match $($archive.Name)."
}
$os = Get-CimInstance Win32_OperatingSystem | Select-Object Caption, Version, BuildNumber, ProductType
if ($os.ProductType -ne 1 -or [int]$os.BuildNumber -lt 26100) {
    throw 'Windows 11 24H2 or newer is required.'
}
Assert-RedlightNativePowerShell $platform (Join-Path (Split-Path $harness) 'ProductSwatch.cs')
Assert-RedlightNativePayload $archive.FullName $archive.BaseName $platform.machine
$running = @(Get-Process -Name Redlight.Host, RedlightShell -ErrorAction SilentlyContinue |
    Where-Object SessionId -eq $sessionId)
if ($running.Count) { throw 'Quit Redlight from the tray before running the test. The test will leave your running copy alone.' }

$requestedBackend = if ($HdrFallback) { "HDR-Fallback-$HdrFallback" } elseif ($hdrRun) { 'HDR' } else { $Backend }
$runName = '{0}-{1}-{2}' -f [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ'), $requestedBackend, ([guid]::NewGuid().ToString('N').Substring(0, 8))
$run = New-Item -ItemType Directory -Path (Join-Path $EvidenceRoot $runName) -Force
$stage = Join-Path $run.FullName 'package'
$result = Join-Path $run.FullName 'product.json'
$inventory = [ordered]@{
    startedAtUtc = [DateTime]::UtcNow.ToString('o')
    package = $archive.Name
    sha256 = $actualHash
    architecture = $platform.name
    requestedBackend = $requestedBackend
    os = $os
    processors = $processors
    computer = Get-CimInstance Win32_ComputerSystem | Select-Object Manufacturer, Model
    videoControllers = @(Get-CimInstance Win32_VideoController |
        Select-Object Name, DriverVersion, CurrentHorizontalResolution, CurrentVerticalResolution, CurrentRefreshRate)
}
$inventory | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $run.FullName 'inventory.json') -Encoding UTF8
Write-Host "Evidence directory $($run.FullName)"

$backendVariables = @('REDLIGHT_WINDOWS_SDR_GAMMA', 'REDLIGHT_WINDOWS_DESKTOP_TRANSFORM',
    'REDLIGHT_WINDOWS_MONITOR_COMPOSITOR', 'REDLIGHT_WINDOWS_FORCE_LAYERED_OVERLAY', 'REDLIGHT_WINDOWS_GPU_TINT')
$previousEnvironment = @{}
foreach ($name in $backendVariables) {
    $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}
try {
    foreach ($name in $backendVariables) {
        [Environment]::SetEnvironmentVariable($name, $null, 'Process')
    }
    if ($Backend -eq 'MonitorCompositor') { $env:REDLIGHT_WINDOWS_MONITOR_COMPOSITOR = '1' }
    $tintChecks = @{}
    if ($Backend -eq 'GpuTint') {
        $env:REDLIGHT_WINDOWS_GPU_TINT = '1'
        $tintChecks.ExpectedTintBackend = 'DirectComposition'
    } elseif ($Backend -eq 'Layered') {
        $env:REDLIGHT_WINDOWS_GPU_TINT = '0'
        $tintChecks.ExpectedTintBackend = 'Layered'
    }
    Expand-Archive -LiteralPath $archive.FullName -DestinationPath $stage
    $payload = Join-Path $stage $archive.BaseName
    if ($ObserveInstallation) {
        try {
            $installed = Get-RedlightInstalledObservation ([Environment]::GetFolderPath('LocalApplicationData')) `
                $payload $packageVersion $architecture
            $installed | ConvertTo-Json -Depth 6 |
                Set-Content -LiteralPath (Join-Path $run.FullName 'installed-observation.json') -Encoding UTF8
            Write-Host "Installed copy observation: $($installed.status). $($installed.reason)"
        } catch {
            Write-Warning 'Could not record the installed copy observation. The portable checks will continue.' -WarningAction Continue
        }
    }
    $shell = Join-Path $payload 'RedlightShell.exe'
    if ($hdrRun) {
        $hdrOptions = if ($HdrFallback) { @{ Fallback = $HdrFallback } } else {
            @{ AllowTemporaryHdrProfile = $true; CheckHdrModeRecovery = $CheckHdrModeRecovery }
        }
        & (Join-Path $PSScriptRoot 'Test-RedlightHdr.ps1') -Executable $shell -DisplaySource $HdrDisplay `
            -ExpectedPathId $ExpectedHdrPathId -ExpectedMonitorPath $ExpectedHdrMonitorPath `
            -ObserveHdr:$ObserveHdr -ObserveWindowsSurfaces:$ObserveWindowsSurfaces -EvidencePath $result @hdrOptions
    } else {
        if ($ConfirmSdrDesktop -or $ObserveWindowsSurfaces) {
            . (Join-Path $PSScriptRoot 'PhysicalChoices.ps1')
            if (-not ('RedlightAcceptance.HdrProfileProbe' -as [type])) {
                Add-Type -Path (Join-Path $PSScriptRoot 'HdrProfileProbe.cs')
            }
            if (!(Test-RedlightSdrDesktop @([RedlightAcceptance.HdrProfileProbe]::Read()))) {
                throw 'Windows no longer reports an SDR desktop. Reopen the launcher and select the test again.'
            }
        }
        & $harness -Executable $shell -Architecture $platform.name -HostArchitecture $platform.name -EvidencePath $result `
            -CollectDiagnostics -ExerciseDisplayIsolation -ObserveWindowsSurfaces:$ObserveWindowsSurfaces `
            -ExerciseSleepWake:$ExerciseSleepWake @tintChecks | Out-Null
        if ($ExerciseSleepWake) {
            $sleepWake = (Get-Content -LiteralPath $result -Raw | ConvertFrom-Json).sleepWake
            if ($sleepWake.state -eq 'unverified') { Write-Warning "Sleep and wake unverified. $($sleepWake.reason)" }
            else { Write-Host "Sleep and wake: $($sleepWake.state)." }
        }
    }
    if (!$ObserveWindowsSurfaces) { Write-Host "Product checks passed. See $result." }
} catch {
    ($_ | Format-List * -Force | Out-String) |
        Set-Content -LiteralPath (Join-Path $run.FullName 'failure.txt') -Encoding UTF8
    throw
} finally {
    foreach ($name in $backendVariables) {
        [Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name], 'Process')
    }
    $records = foreach ($file in 'inventory.json', 'product.json', 'failure.txt', 'installed-observation.json') {
        $path = Join-Path $run.FullName $file
        if (Test-Path -LiteralPath $path -PathType Leaf) { $path }
    }
    $resultsZip = Join-Path $run.FullName "Redlight-results-$runName.zip"
    try {
        Compress-Archive -LiteralPath $records -DestinationPath $resultsZip -ErrorAction Stop
        Write-Host "Results file: $resultsZip"
    } catch {
        Write-Warning "Could not bundle the results. The records are in $($run.FullName)."
    }
}
if ($ObserveWindowsSurfaces) {
    $report = Get-Content -LiteralPath $result -Raw | ConvertFrom-Json
    Write-RedlightPhysicalObservationResult $report $result
}
