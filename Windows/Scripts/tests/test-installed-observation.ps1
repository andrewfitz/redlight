#Requires -Version 5.1
param([ValidateSet('arm64', 'x64')][string]$Architecture = 'x64')

$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path $PSScriptRoot) 'physical/InstalledObservation.ps1')

function Get-RedlightSetupRegistration {
    if ($script:denyRegistration) { throw [UnauthorizedAccessException]::new() }
    return $script:registration
}

function Write-ExecutableFixture([string]$Path, [uint16]$Machine, [byte]$Marker) {
    $bytes = [byte[]]::new(128)
    [BitConverter]::GetBytes([uint16]0x5a4d).CopyTo($bytes, 0)
    [BitConverter]::GetBytes([uint32]96).CopyTo($bytes, 60)
    [BitConverter]::GetBytes([uint32]0x4550).CopyTo($bytes, 96)
    [BitConverter]::GetBytes($Machine).CopyTo($bytes, 100)
    $bytes[127] = $Marker
    [IO.File]::WriteAllBytes($Path, $bytes)
}

$root = Join-Path ([IO.Path]::GetTempPath()) ('redlight-installed-observation-' + [guid]::NewGuid().ToString('N'))
$localAppData = Join-Path $root 'LocalAppData'
$install = Join-Path (Join-Path $localAppData 'Programs') 'Redlight'
$version = '2.0.0'
$platform = Get-RedlightPhysicalArchitecture $Architecture
$other = Get-RedlightPhysicalArchitecture $(if ($Architecture -eq 'arm64') { 'x64' } else { 'arm64' })
$expectedMachine = '0x{0:x4}' -f $platform.machine
$wrongMachine = '0x{0:x4}' -f $other.machine
$packageName = "Redlight-$version-win-$Architecture"
$payload = Join-Path $root $packageName
try {
    [void][IO.Directory]::CreateDirectory($install)
    [void][IO.Directory]::CreateDirectory($payload)
    foreach ($name in 'Redlight.Host.exe', 'RedlightShell.exe', 'redlight.exe') {
        Write-ExecutableFixture (Join-Path $payload $name) $platform.machine 1
        Copy-Item -LiteralPath (Join-Path $payload $name) -Destination $install
    }
    foreach ($name in 'Redlight.Host.dll', 'RedlightShell.dll', 'Redlight.Engine.dll', 'Redlight.Output.dll', 'Redlight.Updates.dll', 'SHA256SUMS.txt') {
        [IO.File]::WriteAllText((Join-Path $payload $name), "stock $name")
        Copy-Item -LiteralPath (Join-Path $payload $name) -Destination $install
    }

    $archive = Join-Path $root "$packageName.zip"
    # Preserve the product ZIP's entry names across PowerShell ZIP implementations.
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in Get-ChildItem -LiteralPath $payload -File) {
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $file.FullName, "$packageName/$($file.Name)")
        }
    }
    finally { $zip.Dispose() }
    Assert-RedlightNativePayload $archive $packageName $platform.machine
    try { Assert-RedlightNativePayload $archive $packageName $other.machine }
    catch {
        if ($_.Exception.Message -notlike '*in the product ZIP must have PE machine*') { throw }
        $rejected = $true
    }
    if (!$rejected) { throw 'An archive with the wrong PE architecture was accepted.' }

    $script:registration = $null
    $result = Get-RedlightInstalledObservation $localAppData $payload $version $Architecture
    if ($result.status -cne 'missing' -or $result.files) { throw 'Missing registration was not reported.' }

    $script:denyRegistration = $true
    $result = Get-RedlightInstalledObservation $localAppData $payload $version $Architecture
    if ($result.status -cne 'inaccessible') { throw 'An unreadable registration was treated as missing.' }
    $script:denyRegistration = $false

    $script:registration = [pscustomobject]@{
        ProductId = 'Redlight.Windows.PerUser.37f92d88-6913-4915-b902-9dcc504215fa'
        InstallLocation = $install
        DisplayVersion = $version
    }
    $result = Get-RedlightInstalledObservation $localAppData $payload $version $Architecture
    if ($result.status -cne 'match' -or $result.architecture -cne $platform.name -or $result.files.Count -ne 9 -or
        $result.files['redlight.exe'].installedSha256 -ne $result.files['redlight.exe'].packageSha256) {
        throw 'Matching registration and sampled files were not recognized.'
    }

    $script:registration.InstallLocation = $payload
    $result = Get-RedlightInstalledObservation $localAppData $payload $version $Architecture
    if ($result.status -cne 'mismatch' -or $result.files) { throw 'A noncanonical registered path was followed.' }
    $script:registration.InstallLocation = $install
    $script:registration.DisplayVersion = '1.9.0'
    $result = Get-RedlightInstalledObservation $localAppData $payload $version $Architecture
    if ($result.status -cne 'mismatch' -or $result.registration.versionMatches) {
        throw 'An older registration was treated as an exact match.'
    }
    $script:registration.DisplayVersion = $version

    foreach ($name in 'Redlight.Engine.dll', 'Redlight.Output.dll', 'SHA256SUMS.txt') {
        [IO.File]::WriteAllText((Join-Path $install $name), "different $name")
        $result = Get-RedlightInstalledObservation $localAppData $payload $version $Architecture
        if ($result.status -cne 'mismatch' -or $result.files[$name].status -cne 'mismatch' -or
            $result.files['Redlight.Host.exe'].status -cne 'match') {
            throw "A different $name with the same version and executables was accepted."
        }
        Copy-Item -LiteralPath (Join-Path $payload $name) -Destination $install -Force
    }

    $hostPath = Join-Path $install 'Redlight.Host.exe'
    Write-ExecutableFixture $hostPath $platform.machine 2
    $result = Get-RedlightInstalledObservation $localAppData $payload $version $Architecture
    if ($result.status -cne 'mismatch' -or $result.files['Redlight.Host.exe'].status -cne 'mismatch' -or
        $result.files['Redlight.Host.exe'].machine -cne $expectedMachine) {
        throw 'A same-version, same-architecture executable with different bytes was accepted.'
    }
    Write-ExecutableFixture $hostPath $other.machine 1
    $result = Get-RedlightInstalledObservation $localAppData $payload $version $Architecture
    if ($result.status -cne 'mismatch' -or $result.files['Redlight.Host.exe'].machine -cne $wrongMachine) {
        throw 'A wrong-architecture file was not recognized.'
    }
    [IO.File]::Delete($hostPath)
    $result = Get-RedlightInstalledObservation $localAppData $payload $version $Architecture
    if ($result.status -cne 'missing' -or $result.files['Redlight.Host.exe'].status -cne 'missing') {
        throw 'A missing registered executable was not recognized.'
    }
    Write-Host "Native archive and installed copy observation checks passed for $Architecture."
}
finally {
    if ([IO.Directory]::Exists($root)) { [IO.Directory]::Delete($root, $true) }
}
