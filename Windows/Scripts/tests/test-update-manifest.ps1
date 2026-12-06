#Requires -Version 7.0
# Checks the signed update manifest round trip with disposable keys: new-update-manifest.ps1
# signs, and the verifier functions from the installed updater accept or reject.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$TestDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$output = Join-Path $TestDirectory ('.update-manifest-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($output)

# Import only the updater's functions. They read $Version, $architecture, $fileName and
# $updatePublicKey from the calling scope, as they do in the installed script.
$helper = Join-Path $PSScriptRoot '../../Packaging/Update-Redlight.ps1'
$parseErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($helper, [ref]$null, [ref]$parseErrors)
if ($parseErrors) { throw $parseErrors[0] }
foreach ($definition in $ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] }, $false)) {
    . ([scriptblock]::Create($definition.Extent.Text))
}

function New-KeyPair([string]$Name) {
    $key = [Security.Cryptography.RSA]::Create(3072)
    try {
        $public = Join-Path $output "$Name.xml"
        [IO.File]::WriteAllText($public, $key.ToXmlString($false))
        return @{ Public = $public; Private = $key.ExportPkcs8PrivateKeyPem() }
    } finally { $key.Dispose() }
}

function Assert-VerifierRejects([string]$Expected) {
    try {
        $verified = Get-VerifiedManifest $manifest
        Assert-VerifiedArchive $zip $verified.SHA256
    }
    catch { if ($_.Exception.Message.Contains($Expected)) { return }; throw }
    throw "Expected rejection: $Expected"
}

$signer = Join-Path $PSScriptRoot '../new-update-manifest.ps1'
$Version = '2.1.0'
$architecture = 'arm64'
$fileName = "Redlight-$Version-win-$architecture.zip"
$zip = Join-Path $output $fileName
$manifest = "$zip.psd1"
try {
    $release = New-KeyPair 'release'
    $other = New-KeyPair 'other'
    [IO.File]::WriteAllText($zip, 'packaged bytes')

    $env:REDLIGHT_UPDATE_SIGNING_KEY = $other.Private
    try { & $signer -Archive $zip -PublicKey $release.Public; throw 'Signed with a key that does not match the pinned public key.' }
    catch { if (!$_.Exception.Message.Contains('does not match the update public key')) { throw } }
    if (Test-Path -LiteralPath $manifest) { throw 'A rejected signing key left a manifest behind.' }

    $env:REDLIGHT_UPDATE_SIGNING_KEY = $release.Private
    $null = & $signer -Archive $zip -PublicKey $release.Public
    $signed = [IO.File]::ReadAllText($manifest)
    Remove-Item -LiteralPath $manifest
    $null = & $signer -Archive $zip -PublicKey $release.Public
    if ([IO.File]::ReadAllText($manifest) -cne $signed) { throw 'Signing the same archive twice must give identical bytes.' }

    $updatePublicKey = $release.Public
    $verified = Get-VerifiedManifest $manifest
    Assert-VerifiedArchive $zip $verified.SHA256

    $updatePublicKey = $other.Public
    Assert-VerifierRejects 'signature mismatch'
    $updatePublicKey = $release.Public

    $data = Import-PowerShellDataFile -LiteralPath $manifest
    $forged = $signed.Replace($data.SHA256, ('0' * 64))
    [IO.File]::WriteAllText($manifest, $forged)
    Assert-VerifierRejects 'signature mismatch'
    $flipped = $data.Signature.Substring(0, 10) + ($(if ($data.Signature[10] -ceq 'A') { 'B' } else { 'A' })) + $data.Signature.Substring(11)
    [IO.File]::WriteAllText($manifest, $signed.Replace($data.Signature, $flipped))
    Assert-VerifierRejects 'signature mismatch'
    [IO.File]::WriteAllText($manifest, $signed.Replace($data.Signature, 'not base64!'))
    Assert-VerifierRejects 'signature mismatch'
    [IO.File]::WriteAllText($manifest, $signed.Replace("; Signature = '$($data.Signature)'", ''))
    Assert-VerifierRejects 'metadata'
    foreach ($field in @($Version, $architecture)) {
        [IO.File]::WriteAllText($manifest, $signed.Replace("'$field'", "'different'"))
        Assert-VerifierRejects 'metadata'
    }
    [IO.File]::WriteAllText($manifest, $signed.Replace("FileName = '$fileName'", "FileName = 'different'"))
    Assert-VerifierRejects 'metadata'

    [IO.File]::WriteAllText($manifest, $signed)
    [IO.File]::AppendAllText($zip, 'changed bytes')
    Assert-VerifierRejects 'checksum mismatch'

    foreach ($machine in @(0xaa64, 0x8664)) {
        $pe = [byte[]]::new(72)
        [BitConverter]::GetBytes([uint16]0x5a4d).CopyTo($pe, 0)
        [BitConverter]::GetBytes([uint32]64).CopyTo($pe, 60)
        [BitConverter]::GetBytes([uint32]0x4550).CopyTo($pe, 64)
        [BitConverter]::GetBytes([uint16]$machine).CopyTo($pe, 68)
        [IO.File]::WriteAllBytes($zip, $pe)
        $expected = if ($machine -eq 0xaa64) { 'arm64' } else { 'x64' }
        if ((Get-ShellArchitecture $zip) -ne $expected) { throw 'Incorrect PE architecture.' }
    }
} finally {
    Remove-Item Env:REDLIGHT_UPDATE_SIGNING_KEY -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $output -Recurse -Force
}
Write-Host 'Update manifest signing and verification checks passed.'
