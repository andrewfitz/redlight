#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Probe','Stage','Install')][string]$Mode,
    [ValidatePattern('^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$')][string]$Version,
    [int]$ParentProcessId
)
if (Get-Variable -Name RedlightUpdaterTrustLocks -ErrorAction SilentlyContinue) {
    foreach ($held in $RedlightUpdaterTrustLocks) { $held.Dispose() }
}
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-VerifiedSigner([string]$Path) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
        !$signature.SignerCertificate -or !$signature.TimeStamperCertificate) {
        throw "Missing trusted timestamped publisher signature on $Path."
    }
    return $signature.SignerCertificate.Thumbprint
}

function Get-ShellArchitecture([string]$Path) {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        if ($reader.ReadUInt16() -ne 0x5a4d) { throw 'Invalid shell image.' }
        $reader.BaseStream.Position = 0x3c
        $reader.BaseStream.Position = $reader.ReadUInt32()
        if ($reader.ReadUInt32() -ne 0x4550) { throw 'Invalid shell image.' }
        switch ($reader.ReadUInt16()) {
            0xaa64 { return 'arm64' }
            0x8664 { return 'x64' }
            default { throw 'Unsupported shell architecture.' }
        }
    } finally { $reader.Dispose() }
}

function Assert-VerifiedArchive([string]$Directory) {
    $manifest = Join-Path $Directory "$fileName.psd1"
    if ((Get-VerifiedSigner $manifest) -ne $publisher) { throw 'Update publisher mismatch.' }
    $data = Import-PowerShellDataFile -LiteralPath $manifest
    if ($data.Version -cne $Version -or $data.Architecture -cne $architecture -or
        $data.FileName -cne $fileName -or $data.SHA256 -notmatch '^[0-9a-f]{64}$') {
        throw 'Unexpected update manifest metadata.'
    }
    if ((Get-FileHash -LiteralPath (Join-Path $Directory $fileName) -Algorithm SHA256).Hash -ne $data.SHA256) {
        throw 'Update archive checksum mismatch.'
    }
}

$local = [Environment]::GetFolderPath('LocalApplicationData')
if ($PSScriptRoot -ne (Join-Path $local 'Programs\Redlight')) { throw 'Updates require a per-user installation.' }
$publisher = Get-VerifiedSigner (Join-Path $PSScriptRoot 'RedlightShell.exe')
if ((Get-VerifiedSigner $PSCommandPath) -ne $publisher) { throw 'Installed updater publisher mismatch.' }
$assembly = Join-Path $PSScriptRoot 'RedlightShell.dll'
if ((Get-VerifiedSigner $assembly) -ne $publisher) { throw 'Installed shell assembly publisher mismatch.' }
$installed = [Diagnostics.FileVersionInfo]::GetVersionInfo($assembly).ProductVersion.Split('+')[0]
$architecture = Get-ShellArchitecture (Join-Path $PSScriptRoot 'RedlightShell.exe')
if ($architecture -ne [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString() -or
    [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'ARCHITECTURE')).Trim() -cne $architecture -or
    [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'VERSION')).Trim() -cne $installed) {
    throw 'Installed version or architecture mismatch.'
}
if ($Mode -eq 'Probe') { return }
if (!$Version -or [version]$Version -le [version]$installed) { throw 'Updates require a newer version.' }
if ($Mode -eq 'Install') {
    if ($ParentProcessId -le 0) { throw 'Install requires the exiting host process ID.' }
    $parent = Get-Process -Id $ParentProcessId -ErrorAction SilentlyContinue
    if ($parent -and !$parent.HasExited) {
        try {
            $null = $parent.Handle
            if ((!$parent.HasExited -and $parent.Path -ne (Join-Path $PSScriptRoot 'Redlight.Host.exe')) -or !$parent.WaitForExit(30000)) {
                throw 'The installed host must finish quitting before update installation.'
            }
            if ($parent.ExitCode -ne 0) { throw 'The installed host exited with an error.' }
        } finally { $parent.Dispose() }
    }
}

$package = "Redlight-$Version-win-$architecture"
$fileName = "$package.zip"
$cache = Join-Path ([IO.Path]::GetTempPath()) "Redlight-Updates\$package"
$userId = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$mutex = [Threading.Mutex]::new($false, "Global\Redlight.Update.$userId")
$acquired = $false
$locks = @()
$work = $null
try {
    try { $acquired = $mutex.WaitOne(0) }
    catch [Threading.AbandonedMutexException] { $acquired = $true }
    if (!$acquired) { throw 'Another Redlight update is in progress.' }
    if ($Mode -eq 'Stage') {
        if (Test-Path -LiteralPath (Join-Path $cache "$fileName.psd1")) {
            try { Assert-VerifiedArchive $cache; return }
            catch { Write-Verbose 'Refreshing incomplete or invalid staged update.' }
        }
        [void][IO.Directory]::CreateDirectory($cache)
        $origin = "https://github.com/andrewfitz/redlight/releases/download/v$Version"
        foreach ($asset in @("$fileName.psd1", $fileName)) {
            Invoke-WebRequest -UseBasicParsing -Uri "$origin/$asset" -OutFile (Join-Path $cache $asset)
        }
        Assert-VerifiedArchive $cache
        return
    }
    foreach ($asset in @("$fileName.psd1", $fileName)) { $locks += [IO.File]::OpenRead((Join-Path $cache $asset)) }
    Assert-VerifiedArchive $cache
    $work = Join-Path $cache ([guid]::NewGuid().ToString('N'))
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $cache $fileName), $work)
    $payload = Join-Path $work $package
    # Keep the installer and inventory pinned to the authenticated archive while setup copies files.
    $archive = [IO.Compression.ZipFile]::OpenRead((Join-Path $cache $fileName))
    try {
        foreach ($name in @('Install-Redlight.ps1','SHA256SUMS.txt')) {
            $path = Join-Path $payload $name
            $locks += [IO.File]::OpenRead($path)
            $stream = $archive.GetEntry("$package/$name").Open()
            try {
                if ((Get-FileHash -InputStream $stream).Hash -ne (Get-FileHash -LiteralPath $path).Hash) {
                    throw "Extracted update file changed: $name."
                }
            } finally { $stream.Dispose() }
        }
    } finally { $archive.Dispose() }
    if ((Get-VerifiedSigner (Join-Path $payload 'Install-Redlight.ps1')) -ne $publisher -or
        [IO.File]::ReadAllText((Join-Path $payload 'VERSION')).Trim() -cne $Version -or
        [IO.File]::ReadAllText((Join-Path $payload 'ARCHITECTURE')).Trim() -cne $architecture) {
        throw 'Unexpected update payload.'
    }
    Push-Location -LiteralPath $payload
    try { & .\Install-Redlight.ps1 -AutomaticUpdate }
    finally { Pop-Location }
    foreach ($held in $locks) { $held.Dispose() }
    foreach ($asset in @("$fileName.psd1", $fileName)) { Remove-Item -LiteralPath (Join-Path $cache $asset) }
} finally {
    foreach ($held in $locks) { $held.Dispose() }
    try {
        if ($work -and (Test-Path -LiteralPath $work)) {
            Add-Type -AssemblyName Microsoft.VisualBasic
            [Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory($work, 'OnlyErrorDialogs', 'SendToRecycleBin', 'ThrowException')
        }
    } finally {
        if ($acquired) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}
