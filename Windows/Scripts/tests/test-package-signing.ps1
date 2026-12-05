#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$TestDirectory,
    [string]$SignTool
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script = Join-Path $PSScriptRoot '../package-redlight.ps1'
$output = Join-Path $TestDirectory ('.signing-preflight-' + [Guid]::NewGuid().ToString('N'))
$inputs = @{
    Architecture = 'arm64'
    OutputDirectory = $output
    AutomationLibrary = Join-Path $TestDirectory 'unused-automation.dll'
    SwiftRuntimeDirectory = Join-Path $TestDirectory 'unused-runtime'
}
$thumbprint = '0000000000000000000000000000000000000000'
$timestamp = 'https://timestamp.example.invalid/'

function Assert-Rejected([hashtable]$Options, [string]$ExpectedMessage) {
    try { & $script @inputs @Options }
    catch {
        if (!$_.Exception.Message.Contains($ExpectedMessage)) { throw }
        if (Test-Path -LiteralPath $output) { throw "Signing preflight created $output." }
        return
    }
    throw "Expected packaging to reject the signing settings: $ExpectedMessage"
}

Assert-Rejected @{ SigningCertificateThumbprint = $thumbprint } '-SigningCertificateThumbprint requires -SignRelease'
Assert-Rejected @{ SigningCertificateStoreLocation = 'LocalMachine' } '-SigningCertificateStoreLocation requires -SignRelease'
Assert-Rejected @{ SignTool = 'signtool.exe' } '-SignTool requires -SignRelease'
Assert-Rejected @{ TimestampServer = $timestamp } '-TimestampServer requires -SignRelease'
Assert-Rejected @{ SignRelease = $true; TimestampServer = $timestamp } 'Release signing requires -SigningCertificateThumbprint'
Assert-Rejected @{ SignRelease = $true; SigningCertificateThumbprint = $thumbprint } 'an absolute HTTP(S) RFC 3161'
foreach ($invalidUrl in @('relative/path', 'ftp://timestamp.example.invalid/', 'https://user:secret@timestamp.example.invalid/', "$timestamp#fragment")) {
    Assert-Rejected @{ SignRelease = $true; SigningCertificateThumbprint = $thumbprint; TimestampServer = $invalidUrl } 'an absolute HTTP(S) RFC 3161'
}

$release = @{ SignRelease = $true; SigningCertificateThumbprint = $thumbprint; TimestampServer = $timestamp }
if (!$IsWindows) {
    Assert-Rejected $release 'Release signing requires Windows'
} else {
    $release.SignTool = 'custom-signer.exe'
    Assert-Rejected $release 'Pass Windows SDK signtool.exe'
    if ($SignTool) {
        $release.SignTool = $SignTool
        Assert-Rejected $release 'The signing certificate and its private key must be available'
    }
}

# Import only the verifier functions. Mock the Windows trust provider while using real file hashes and PSD1 parsing.
$helper = Join-Path $PSScriptRoot '../../Packaging/Update-Redlight.ps1'
$parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($helper, [ref]$null, [ref]$parseErrors)
if ($parseErrors) { throw $parseErrors[0] }
foreach ($definition in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] }, $false)) {
    . ([scriptblock]::Create($definition.Extent.Text))
}
$publisher = @{
    Thumbprint = 'installed'
    SubjectName = @{ RawData = [byte[]]@(1) }
    IssuerName = @{ RawData = [byte[]]@(2) }
    Extensions = @{ '2.5.29.35' = @{ RawData = [byte[]]@(3) } }
    IssuerPublicKey = 'expected key'
}
$certificate = $publisher.Clone()
$mockSignature = @{ Status = 'Valid'; SignatureType = 'Authenticode'; SignerCertificate = $certificate; TimeStamperCertificate = 'timestamp' }
function Get-AuthenticodeSignature([string]$LiteralPath) { return $mockSignature }
function Get-IssuerPublicKey($Certificate) { return $Certificate.IssuerPublicKey }
$Version = '2.1.0'
$architecture = 'arm64'
$fileName = 'Redlight-2.1.0-win-arm64.zip'
[void][IO.Directory]::CreateDirectory($output)
$zip = Join-Path $output $fileName
$manifest = "$zip.psd1"
function Assert-VerifierRejects([string]$Expected) {
    try {
        $verified = Get-VerifiedManifest $manifest
        Assert-VerifiedArchive $zip $verified.SHA256
    }
    catch { if ($_.Exception.Message.Contains($Expected)) { return }; throw }
    throw "Expected rejection: $Expected"
}
try {
    [IO.File]::WriteAllText($zip, 'packaged bytes')
    $hash = (Get-FileHash -LiteralPath $zip).Hash
    $metadata = "@{ Version = '$Version'; Architecture = '$architecture'; FileName = '$fileName'; SHA256 = '$hash' }"
    [IO.File]::WriteAllText($manifest, $metadata, [Text.Encoding]::Unicode)
    $verified = Get-VerifiedManifest $manifest
    Assert-VerifiedArchive $zip $verified.SHA256
    $certificate.Thumbprint = 'renewed'
    if ((Get-VerifiedManifest $manifest).Thumbprint -ne 'renewed') { throw 'Expected renewal to be accepted.' }
    foreach ($field in @('SubjectName', 'IssuerName', 'Extensions')) {
        $certificate[$field] = if ($field -eq 'Extensions') { @{} } else { @{ RawData = [byte[]]@(9) } }
        Assert-VerifierRejects 'publisher mismatch'
        $certificate[$field] = $publisher[$field]
    }
    $certificate.IssuerPublicKey = 'unexpected key'
    Assert-VerifierRejects 'publisher mismatch'
    $certificate.IssuerPublicKey = $publisher.IssuerPublicKey
    $mockSignature.Status = 'NotSigned'
    Assert-VerifierRejects 'Missing trusted'
    $mockSignature.Status = 'Valid'
    foreach ($field in @($Version,$architecture,$fileName)) {
        [IO.File]::WriteAllText($manifest, $metadata.Replace($field,'different'))
        Assert-VerifierRejects 'metadata'
    }
    [IO.File]::WriteAllText($manifest,$metadata)
    [IO.File]::AppendAllText($zip,'changed bytes')
    Assert-VerifierRejects 'checksum mismatch'
    foreach ($machine in @(0xaa64,0x8664)) {
        $pe = [byte[]]::new(72)
        [BitConverter]::GetBytes([uint16]0x5a4d).CopyTo($pe,0)
        [BitConverter]::GetBytes([uint32]64).CopyTo($pe,60)
        [BitConverter]::GetBytes([uint32]0x4550).CopyTo($pe,64)
        [BitConverter]::GetBytes([uint16]$machine).CopyTo($pe,68)
        [IO.File]::WriteAllBytes($zip,$pe)
        $expected = if ($machine -eq 0xaa64) { 'arm64' } else { 'x64' }
        if ((Get-ShellArchitecture $zip) -ne $expected) { throw 'Incorrect PE architecture.' }
    }
} finally {
    Remove-Item -LiteralPath $manifest,$zip -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $output -Force
}
Write-Host 'Package signing preflight and update trust checks passed.'
