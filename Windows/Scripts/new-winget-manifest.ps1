#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidatePattern('\A[0-9]+\.[0-9]+\.[0-9]+\z')][string]$Version,
    [Parameter(Mandatory)][string]$ArchiveDirectory,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9A-Fa-f]{40}\z')][string]$SigningCertificateThumbprint,
    [Parameter(Mandatory)][string]$OutputDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Release package Authenticode verification requires Windows.' }

$packageId = 'AndrewFitzgerald.Redlight'
$schemaVersion = '1.10.0'
$projectUrl = 'https://github.com/andrewfitz/redlight'
$OutputDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$destination = Join-Path $OutputDirectory $Version
if (Test-Path -LiteralPath $destination) { throw "Manifest destination already exists: $destination" }

$installers = foreach ($architecture in 'x64', 'arm64') {
    $payload = "Redlight-$Version-win-$architecture"
    $name = "$payload.zip"
    $archive = Get-Item -LiteralPath (Join-Path $ArchiveDirectory $name)

    # Prevent writes to the ZIP while verification and hashing read the same bytes.
    $stream = [IO.File]::Open($archive.FullName, 'Open', 'Read', 'Read')
    try {
        & (Join-Path $PSScriptRoot 'verify-signed-package.ps1') -Archive $archive.FullName `
            -SigningCertificateThumbprint $SigningCertificateThumbprint
        $hash = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash
    } finally {
        $stream.Dispose()
    }

    @"
- Architecture: $architecture
  InstallerUrl: $projectUrl/releases/download/v$Version/$name
  InstallerSha256: $hash
  NestedInstallerFiles:
  - RelativeFilePath: $payload/RedlightShell.exe
  - RelativeFilePath: $payload/redlight.exe
"@
}

$common = @"
PackageIdentifier: $packageId
PackageVersion: $Version
ManifestVersion: $schemaVersion
"@

$files = @{
    "$packageId.yaml" = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.version.$schemaVersion.schema.json
$common
DefaultLocale: en-US
ManifestType: version
"@
    "$packageId.installer.yaml" = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.installer.$schemaVersion.schema.json
$common
InstallerType: zip
NestedInstallerType: portable
ArchiveBinariesDependOnPath: true
Scope: user
MinimumOSVersion: 10.0.26100.0
RequireExplicitUpgrade: true
Commands:
- RedlightShell
- redlight
Installers:
$($installers -join "`n")
ManifestType: installer
"@
    "$packageId.locale.en-US.yaml" = @"
# yaml-language-server: `$schema=https://aka.ms/winget-manifest.defaultLocale.$schemaVersion.schema.json
$common
PackageLocale: en-US
Publisher: Andrew Fitzgerald
PackageName: Redlight (Portable)
PackageUrl: $projectUrl
PublisherSupportUrl: $projectUrl/issues
License: PolyForm Shield License 1.0.0
LicenseUrl: $projectUrl/blob/v$Version/LICENSE.md
ShortDescription: A screen dimmer and blue light filter for Windows.
ManifestType: defaultLocale
"@
}

$null = [IO.Directory]::CreateDirectory($OutputDirectory)
$scratch = Join-Path $OutputDirectory ('.winget-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($scratch)
try {
    foreach ($file in $files.GetEnumerator()) {
        [IO.File]::WriteAllText((Join-Path $scratch $file.Key), ($file.Value + "`n"))
    }
    [IO.Directory]::Move($scratch, $destination)
} finally {
    if ([IO.Directory]::Exists($scratch)) { [IO.Directory]::Delete($scratch, $true) }
}
Write-Host "Draft WinGet manifests saved to $destination."
