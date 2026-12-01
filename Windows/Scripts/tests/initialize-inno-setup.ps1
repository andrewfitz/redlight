#Requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$WorkDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$version = '6.7.3'
$digest = '9c73c3bae7ed48d44112a0f48e66742c00090bdb5bef71d9d3c056c66e97b732'
$root = Join-Path ([IO.Path]::GetFullPath($WorkDirectory)) "redlight-inno-setup-$version"
[void][IO.Directory]::CreateDirectory($root)
$download = Join-Path $root "innosetup-$version.exe"
$destination = Join-Path $root 'compiler'
if (Test-Path -LiteralPath $destination) { throw "Inno Setup build directory is already in use: $destination" }
$tag = 'is-' + $version.Replace('.', '_')
Invoke-WebRequest -Uri "https://github.com/jrsoftware/issrc/releases/download/$tag/innosetup-$version.exe" -OutFile $download
if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $digest) {
    throw 'The Inno Setup compiler download does not match the pinned checksum.'
}
$install = Start-Process -FilePath $download -ArgumentList @('/SP-', '/VERYSILENT', '/SUPPRESSMSGBOXES',
    '/NORESTART', '/CURRENTUSER', "/DIR=`"$destination`"") -Wait -PassThru
$iscc = Join-Path $destination 'ISCC.exe'
if ($install.ExitCode -ne 0 -or !(Test-Path -LiteralPath $iscc -PathType Leaf)) {
    throw "Could not provision Inno Setup $version (exit $($install.ExitCode))."
}
$iscc
