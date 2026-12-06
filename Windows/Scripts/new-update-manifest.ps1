#Requires -Version 7.0
# Writes <archive>.psd1, the signed update manifest that an installed Redlight checks
# before it downloads and installs a release ZIP. The private key comes from an
# environment variable so it never appears on a command line or in a log.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Archive,
    [string]$PublicKey = (Join-Path $PSScriptRoot '../Packaging/UPDATE-PUBLIC-KEY.xml'),
    [string]$PrivateKeyVariable = 'REDLIGHT_UPDATE_SIGNING_KEY'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$zip = Get-Item -LiteralPath $Archive
if ($zip.Name -cnotmatch '\ARedlight-(?<version>(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*))-win-(?<architecture>x64|arm64)\.zip\z') {
    throw "Unexpected Redlight package filename: $($zip.Name)"
}
$version, $architecture = $Matches.version, $Matches.architecture
$manifest = "$($zip.FullName).psd1"
if (Test-Path -LiteralPath $manifest) { throw "Output already exists: $manifest" }
$pem = [Environment]::GetEnvironmentVariable($PrivateKeyVariable)
if (!$pem) { throw "Set $PrivateKeyVariable to the PEM update signing key." }

$hash = (Get-FileHash -LiteralPath $zip.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
# Update-Redlight.ps1 builds the same message in Get-UpdateMessage.
$message = [Text.Encoding]::UTF8.GetBytes("Redlight Windows update`n$($zip.Name)`n$version`n$architecture`n$hash`n")
$sha256 = [Security.Cryptography.HashAlgorithmName]::SHA256
$padding = [Security.Cryptography.RSASignaturePadding]::Pkcs1
$signer = [Security.Cryptography.RSA]::Create()
$verifier = [Security.Cryptography.RSA]::Create()
try {
    $signer.ImportFromPem($pem)
    $signature = $signer.SignData($message, $sha256, $padding)
    $verifier.FromXmlString((Get-Content -LiteralPath $PublicKey -Raw))
    if ($verifier.KeySize -lt 3072 -or !$verifier.VerifyData($message, $signature, $sha256, $padding)) {
        throw "The signing key does not match the update public key in $PublicKey."
    }
}
finally {
    $signer.Dispose()
    $verifier.Dispose()
}

$content = "@{ Version = '$version'; Architecture = '$architecture'; FileName = '$($zip.Name)'; " +
    "SHA256 = '$hash'; Signature = '$([Convert]::ToBase64String($signature))' }`r`n"
[IO.File]::WriteAllText($manifest, $content, [Text.UTF8Encoding]::new($false))
Get-Item -LiteralPath $manifest
