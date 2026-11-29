#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9A-Fa-f]{40}\z')][string]$SigningCertificateThumbprint
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Authenticode verification requires Windows.' }
$zip = Get-Item -LiteralPath $Archive
$name = $zip.Name
if ($name -cnotmatch '\ARedlight-(?<version>[0-9]+\.[0-9]+\.[0-9]+)-win-(?<architecture>x64|arm64)\.zip\z') {
    throw "Unexpected release archive name: $name"
}
$version, $architecture = $Matches.version, $Matches.architecture
$manifest = "$($zip.FullName).psd1"

function Assert-Publisher([string]$Path) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
        !$signature.SignerCertificate -or !$signature.TimeStamperCertificate -or
        $signature.SignerCertificate.Thumbprint -ne $SigningCertificateThumbprint) {
        throw "Missing valid, timestamped signature from the release publisher on $Path."
    }
}

Assert-Publisher $manifest
$metadata = Import-PowerShellDataFile -LiteralPath $manifest
$hash = (Get-FileHash -LiteralPath $zip.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
if ($metadata.Version -cne $version -or $metadata.Architecture -cne $architecture -or
    $metadata.FileName -cne $name -or $metadata.SHA256 -cne $hash -or
    (Get-Content -LiteralPath "$($zip.FullName).sha256" -Raw).TrimEnd() -cne "$hash  $name") {
    throw 'The release metadata or checksum does not match the archive.'
}

$scratch = Join-Path ([IO.Path]::GetTempPath()) ('redlight-verification-' + [guid]::NewGuid().ToString('N'))
try {
    [IO.Compression.ZipFile]::ExtractToDirectory($zip.FullName, $scratch)
    $payload = Join-Path $scratch ([IO.Path]::GetFileNameWithoutExtension($name))
    $authenticity = Join-Path $payload 'package-authenticity.psd1'
    $inventory = Join-Path $payload 'SHA256SUMS.txt'
    Assert-Publisher $authenticity
    if ((Import-PowerShellDataFile -LiteralPath $authenticity).SHA256 -ne
        (Get-FileHash -LiteralPath $inventory -Algorithm SHA256).Hash) {
        throw 'The package inventory does not match its signed checksum.'
    }
    $tracked = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $null = $tracked.Add('SHA256SUMS.txt')
    $null = $tracked.Add('package-authenticity.psd1')
    foreach ($line in Get-Content -LiteralPath $inventory) {
        if ($line -cnotmatch '\A([a-f0-9]{64})  (.+)\z') { throw "Invalid package inventory entry: $line" }
        $digest, $relative = $Matches[1], $Matches[2]
        if ($relative -match '(^|/)[ .]|[. ](/|$)|[:\\<>|"?*]|^/|/$|//' -or !$tracked.Add($relative)) {
            throw "Invalid or duplicate inventory path: $relative"
        }
        $file = Join-Path $payload $relative
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $digest) {
            throw "Package checksum mismatch: $relative"
        }
    }
    foreach ($file in Get-ChildItem -LiteralPath $scratch -File -Recurse -Force) {
        $relative = [IO.Path]::GetRelativePath($payload, $file.FullName).Replace('\', '/')
        if (!$tracked.Contains($relative)) { throw "Untracked package file: $relative" }
        if ($file.Extension -in '.exe', '.dll', '.winmd' -and
            (Get-AuthenticodeSignature -LiteralPath $file.FullName).Status -ne 'Valid') {
            throw "Untrusted executable or assembly: $relative"
        }
    }
    foreach ($relative in 'RedlightShell.exe', 'RedlightShell.dll', 'Redlight.Host.exe', 'redlight.exe',
        'RedlightAutomation.dll', 'Install-Redlight.ps1', 'Update-Redlight.ps1') {
        Assert-Publisher (Join-Path $payload $relative)
    }
    Write-Host "Verified $name and its authenticated inventory."
} finally {
    if (Test-Path -LiteralPath $scratch) { Remove-Item -LiteralPath $scratch -Recurse -Force }
}
