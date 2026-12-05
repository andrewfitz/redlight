#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][ValidatePattern('\ARedlight-\d+\.\d+\.\d+-win-(arm64|x64)\z')][string]$PackageName,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-f]{64}\z')][string]$SHA256,
    [Parameter(Mandatory)][string]$FailureFile,
    [switch]$AllowUnsignedPackage
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
try {
    # Setup starts its own Windows PowerShell process. A terminal can pass it the
    # module path of a different PowerShell installation through the setup EXE.
    $env:PSModulePath = [IO.Path]::Combine($PSHOME, 'Modules')
    if ((Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash -ne $SHA256) {
        throw 'The package embedded in Redlight Setup is damaged. Download Setup again.'
    }
    $extracted = Join-Path $PSScriptRoot 'package'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($Archive, $extracted)
    $setup = Join-Path (Join-Path $extracted $PackageName) 'Install-Redlight.ps1'
    if (!$AllowUnsignedPackage) {
        $signature = Get-AuthenticodeSignature -LiteralPath $setup
        if ($signature.Status -ne 'Valid' -or !$signature.SignerCertificate) {
            throw 'Windows could not verify the Redlight publisher. Download Setup from the official release page.'
        }
    }
    & $setup -AllowUnsignedPackage:$AllowUnsignedPackage
} catch {
    [IO.File]::WriteAllText($FailureFile, $_.Exception.Message, [Text.UTF8Encoding]::new($false))
    exit 1
}
