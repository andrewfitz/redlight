#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('arm64', 'x64')][string]$Architecture,
    [Parameter(Mandatory)][string]$AutomationLibrary,
    [Parameter(Mandatory)][string]$SwiftRuntimeDirectory,
    [Parameter(Mandatory)][string]$TestDirectory,
    [Parameter(Mandatory)][uri]$TimestampServer,
    [string]$Iscc
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$local = [Environment]::GetFolderPath('LocalApplicationData')
$install = Join-Path $local 'Programs/Redlight'
$version = '0.0.2'
$name = "Redlight-$version-win-$Architecture.zip"
$cache = Join-Path $local "Redlight/Updates/Redlight-$version-win-$Architecture"
$gate = Join-Path $local 'Redlight.OperationLocks/Update.lock'
if ((Test-Path -LiteralPath $install) -or (Test-Path -LiteralPath "$install.backup") -or
    (Test-Path -LiteralPath $cache) -or
    (Test-Path -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\Redlight')) {
    throw 'Use a disposable Windows user without a Redlight installation or update cache.'
}

$kits = Get-ItemPropertyValue 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots' KitsRoot10
$signTool = Join-Path $kits "bin/10.0.26100.0/$Architecture/signtool.exe"
$windowsPowerShell = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
$scratch = Join-Path $TestDirectory ("signed-update-" + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $scratch
$certificate = $null
$publicCertificate = $null
$publisherStore = $null
$trust = [Security.Cryptography.X509Certificates.X509Store]::new('Root', 'CurrentUser')

function Invoke-WindowsPowerShell([string]$Script, [string[]]$Arguments, [string]$ExpectedError) {
    $output = & $windowsPowerShell -NoProfile -NonInteractive -ExecutionPolicy AllSigned -File $Script @Arguments 2>&1
    $exitCode = $LASTEXITCODE
    if ((!$ExpectedError -and $exitCode -ne 0) -or
        ($ExpectedError -and ($exitCode -eq 0 -or ($output -join "`n") -notlike "*$ExpectedError*"))) {
        throw "$Script $Arguments exited with $exitCode. $output"
    }
    $output | Out-Host
}

function Invoke-ManagedHandoff {
    $project = Join-Path $PSScriptRoot '../../Redlight.UpdateTests/Redlight.UpdateTests.csproj'
    $fixture = Join-Path $scratch 'managed-handoff'
    & dotnet publish $project -c Release -r "win-$Architecture" --self-contained true -o $fixture `
        --artifacts-path (Join-Path $scratch 'dotnet') -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
    if ($LASTEXITCODE -ne 0) { throw 'Could not publish the managed updater fixture.' }
    $entry = Join-Path $fixture 'Redlight.UpdateTests.exe'
    & $signTool sign /sha1 $certificate.Thumbprint /fd SHA256 /tr $TimestampServer.AbsoluteUri /td SHA256 $entry
    if ($LASTEXITCODE -ne 0) { throw 'Could not sign the managed updater fixture.' }

    # Reuse the real installed updater and canonical host path without starting display services.
    $hostPath = Join-Path $install 'Redlight.Host.exe'
    [IO.File]::Copy($entry, $hostPath, $true)
    $start = [Diagnostics.ProcessStartInfo]::new($hostPath)
    $start.UseShellExecute = $false
    $start.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = Join-Path $scratch 'bundle'
    $start.ArgumentList.Add('--signed-handoff')
    $start.ArgumentList.Add($version)
    $process = [Diagnostics.Process]::Start($start)
    try {
        if (!$process.WaitForExit(45000)) {
            $process.Kill($true)
            [void]$process.WaitForExit(10000)
            throw 'The managed updater probe or handoff timed out.'
        }
        if ($process.ExitCode -ne 0) { throw "The managed updater fixture exited with $($process.ExitCode)." }
    } finally { $process.Dispose() }

    # The ready handshake occurs while the updater holds this gate. Wait for the installer to finish.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try {
            $completed = [IO.File]::Open($gate, 'Open', 'ReadWrite', 'None')
            $completed.Dispose()
            return
        } catch [IO.IOException] { Start-Sleep -Milliseconds 100 }
    } while ($timer.Elapsed -lt [TimeSpan]::FromMinutes(3))
    throw 'The handed-off update did not release its gate.'
}

try {
    $certificate = New-SelfSignedCertificate -Type CodeSigningCert -CertStoreLocation 'Cert:\CurrentUser\My' `
        -Subject "CN=Redlight disposable CI $([guid]::NewGuid())" -NotAfter (Get-Date).AddDays(1)
    $publicCertificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new(
        $certificate.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
    $trust.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
    $trust.Add($publicCertificate)
    $publisherStore = [Security.Cryptography.X509Certificates.X509Store]::new('TrustedPublisher', 'CurrentUser')
    $publisherStore.Open([Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
    $publisherStore.Add($publicCertificate)

    $options = @{
        Architecture = $Architecture
        AutomationLibrary = $AutomationLibrary
        SwiftRuntimeDirectory = $SwiftRuntimeDirectory
        SignRelease = $true
        SigningCertificateThumbprint = $certificate.Thumbprint
        TimestampServer = $TimestampServer
        SignTool = $signTool
    }
    $old = Join-Path $scratch 'old'
    $new = Join-Path $scratch 'new'
    $packager = Join-Path $PSScriptRoot '../package-redlight.ps1'
    & $packager @options -OutputDirectory $old -PackageVersion '0.0.1'
    & $packager @options -OutputDirectory $new -PackageVersion $version
    $archive = Join-Path $new $name
    $installTestOptions = @{ Archive = $archive; Headless = $true }
    if ($Iscc) {
        $installer = & (Join-Path $PSScriptRoot '../package-setup.ps1') -Archive $archive -OutputDirectory $new `
            -Iscc $Iscc -SigningCertificateThumbprint $certificate.Thumbprint -TimestampServer $TimestampServer -SignTool $signTool
        $installTestOptions.SetupExe = $installer.FullName
    } else {
        & (Join-Path $PSScriptRoot '../verify-signed-package.ps1') -Archive $archive `
            -SigningCertificateThumbprint $certificate.Thumbprint
    }
    & (Join-Path $PSScriptRoot '../test-install.ps1') @installTestOptions
    $fixtureSetup = Join-Path $old "Redlight-0.0.1-win-$Architecture/Install-Redlight.ps1"
    $fixtureUpdater = Join-Path $install 'Update-Redlight.ps1'
    Invoke-WindowsPowerShell $fixtureSetup @()
    Invoke-WindowsPowerShell $fixtureUpdater @('-Mode', 'Probe')

    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($gate))
    $held = [IO.File]::Open($gate, 'OpenOrCreate', 'ReadWrite', 'None')
    try {
        Invoke-WindowsPowerShell $fixtureUpdater @('-Mode', 'Cleanup') 'Another Redlight update is in progress.'
    } finally { $held.Dispose() }

    $null = New-Item -ItemType Directory -Path $cache -Force
    Copy-Item -LiteralPath (Join-Path $new "$name.psd1") -Destination $cache
    [IO.File]::WriteAllText((Join-Path $cache $name), 'tampered archive')
    Invoke-WindowsPowerShell $fixtureUpdater @('-Mode', 'Stage', '-Version', $version, '-Offline') 'checksum mismatch'

    $null = New-Item -ItemType Directory -Path $cache -Force
    Copy-Item -LiteralPath (Join-Path $new $name), (Join-Path $new "$name.psd1") -Destination $cache -Force
    Invoke-WindowsPowerShell $fixtureUpdater @('-Mode', 'Stage', '-Version', $version, '-Offline')
    Invoke-ManagedHandoff
    if ((Get-Content -LiteralPath (Join-Path $install 'VERSION') -Raw).Trim() -cne $version) {
        $logPath = Join-Path $local 'Redlight/Updates/install.log'
        $details = if (Test-Path -LiteralPath $logPath) { Get-Content -LiteralPath $logPath -Raw }
        throw "The managed updater did not install the expected version. $details"
    }
    Invoke-WindowsPowerShell $fixtureUpdater @('-Mode', 'Probe')
} finally {
    try {
        $setup = Join-Path $install 'Install-Redlight.ps1'
        if (Test-Path -LiteralPath $setup) { Invoke-WindowsPowerShell $setup @('-Uninstall') }
    } finally {
        if (Test-Path -LiteralPath $cache) { Remove-Item -LiteralPath $cache -Recurse -Force }
        Remove-Item -LiteralPath $scratch -Recurse -Force
        if ($publicCertificate) {
            if ($publisherStore) { $publisherStore.Remove($publicCertificate); $publisherStore.Dispose() }
            $trust.Remove($publicCertificate)
            $publicCertificate.Dispose()
        }
        if ($certificate) {
            Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($certificate.Thumbprint)" -DeleteKey
            $certificate.Dispose()
        }
        $trust.Dispose()
    }
}
