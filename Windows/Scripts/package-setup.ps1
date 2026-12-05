#Requires -Version 7.0
[CmdletBinding(DefaultParameterSetName = 'Signed')]
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [string]$Iscc = 'ISCC.exe',
    [Parameter(Mandatory, ParameterSetName = 'Development')][switch]$UnsignedDevelopment,
    [Parameter(Mandatory, ParameterSetName = 'Signed')]
    [ValidatePattern('\A[0-9A-Fa-f]{40}\z')][string]$SigningCertificateThumbprint,
    [Parameter(ParameterSetName = 'Signed')]
    [ValidateSet('CurrentUser', 'LocalMachine')][string]$SigningCertificateStoreLocation = 'CurrentUser',
    [Parameter(Mandatory, ParameterSetName = 'Signed')][uri]$TimestampServer,
    [Parameter(ParameterSetName = 'Signed')][string]$SignTool = 'signtool.exe'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Build Redlight Setup on Windows with Inno Setup 6.7.' }
$zip = Get-Item -LiteralPath $Archive
if ($zip.Name -cnotmatch '\ARedlight-(?<version>\d+\.\d+\.\d+)-win-(?<architecture>x64|arm64)\.zip\z') {
    throw "Unexpected Redlight package filename: $($zip.Name)"
}
$version, $architecture = $Matches.version, $Matches.architecture
$archiveHash = (Get-FileHash -LiteralPath $zip.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
if ((Get-Content -LiteralPath "$($zip.FullName).sha256" -Raw).TrimEnd() -cne "$archiveHash  $($zip.Name)") {
    throw 'The stock ZIP does not match its package checksum.'
}

if ($UnsignedDevelopment) {
    $packageZip = [IO.Compression.ZipFile]::OpenRead($zip.FullName)
    try {
        if ($packageZip.GetEntry("$($zip.BaseName)/package-authenticity.psd1") -or
            (Test-Path -LiteralPath "$($zip.FullName).psd1")) {
            throw 'Use the signed installer build path for an authenticated release ZIP.'
        }
        if (!$packageZip.GetEntry("$($zip.BaseName)/Install-Redlight.ps1")) {
            throw 'The ZIP is missing the Redlight installation engine.'
        }
    }
    finally { $packageZip.Dispose() }
} else {
    if (!$TimestampServer.IsAbsoluteUri -or $TimestampServer.Scheme -notin 'http', 'https' -or
        !$TimestampServer.Host -or $TimestampServer.UserInfo -or $TimestampServer.Fragment) {
        throw 'Provide an absolute HTTP(S) RFC 3161 timestamp URL without credentials or a fragment.'
    }
    & (Join-Path $PSScriptRoot 'verify-signed-package.ps1') -Archive $zip.FullName `
        -SigningCertificateThumbprint $SigningCertificateThumbprint | Out-Host
}

$output = [IO.Path]::GetFullPath($OutputDirectory)
$outputName = "$($zip.BaseName)-setup"
if ($UnsignedDevelopment) { $outputName += '-unsigned' }
$target = Join-Path $output "$outputName.exe"
if ((Test-Path -LiteralPath $target) -or (Test-Path -LiteralPath "$target.sha256")) {
    throw "Output already exists: $target"
}
$compiler = (Get-Command -Name $Iscc -CommandType Application | Select-Object -First 1).Source
$source = Join-Path $PSScriptRoot '../Packaging/RedlightSetup.iss'
$nativeArchitecture = if ($architecture -eq 'x64') { 'x64os' } else { 'arm64' }
$unsignedBuild = [int]$UnsignedDevelopment.IsPresent
[void][IO.Directory]::CreateDirectory($output)
$work = Join-Path $output ('.setup-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($work)
try {
    & $compiler /Qp "/O$work" "/DProductVersion=$version" "/DNativeArchitecture=$nativeArchitecture" `
        "/DOutputName=$outputName" "/DArchivePath=$($zip.FullName)" "/DPackageName=$($zip.BaseName)" `
        "/DArchiveHash=$archiveHash" "/DUnsignedBuild=$unsignedBuild" $source | Out-Host
    $installer = Join-Path $work "$outputName.exe"
    if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath $installer -PathType Leaf)) {
        throw "Inno Setup compilation failed (exit $LASTEXITCODE)."
    }
    if (!$UnsignedDevelopment) {
        $signer = (Get-Command -Name $SignTool -CommandType Application | Select-Object -First 1).Source
        $signingOptions = @('sign', '/sha1', $SigningCertificateThumbprint,
            '/fd', 'SHA256', '/tr', $TimestampServer.AbsoluteUri, '/td', 'SHA256')
        if ($SigningCertificateStoreLocation -eq 'LocalMachine') { $signingOptions += '/sm' }
        & $signer @signingOptions $installer | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "Signing Redlight Setup failed (exit $LASTEXITCODE)." }
        $signature = Get-AuthenticodeSignature -LiteralPath $installer
        if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
            !$signature.TimeStamperCertificate -or $signature.SignerCertificate.Thumbprint -ne $SigningCertificateThumbprint) {
            throw 'Redlight Setup does not have a valid, timestamped release publisher signature.'
        }
    }
    $digest = (Get-FileHash -LiteralPath $installer -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksum = Join-Path $work "$outputName.exe.sha256"
    Set-Content -LiteralPath $checksum -Value "$digest  $outputName.exe" -Encoding ascii
    [IO.File]::Move($installer, $target)
    [IO.File]::Move($checksum, "$target.sha256")
    Get-Item -LiteralPath $target
}
finally {
    [IO.Directory]::Delete($work, $true)
}
