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

Write-Host 'Package signing preflight checks passed.'
