#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Probe','Stage','Install','Cleanup')][string]$Mode,
    [ValidatePattern('\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z')][string]$Version,
    [int]$ParentProcessId,
    [switch]$Offline,
    [switch]$Relaunch
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# Keep the file outside the install, state and download directories so replacing
# those directories cannot create a second lock. Never unlink a lock file.
function Enter-OperationLock([string]$LocalData, [string]$Operation) {
    $directory = Join-Path $LocalData 'Redlight.OperationLocks'
    [void][IO.Directory]::CreateDirectory($directory)
    if ([IO.File]::GetAttributes($directory) -band [IO.FileAttributes]::ReparsePoint) {
        throw "The operation lock directory is redirected: $directory"
    }
    $path = Join-Path $directory "$Operation.lock"
    try {
        if ([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) {
            throw "The operation lock is redirected: $path"
        }
    }
    catch [IO.FileNotFoundException] {}
    try { $file = [IO.File]::Open($path, 'OpenOrCreate', 'ReadWrite', 'None') }
    catch [IO.IOException] {
        if (($_.Exception.GetBaseException().HResult -band 0xffff) -in 32, 33) { return }
        throw
    }

    $legacy = $null
    $keep = $false
    try {
        # Older scripts use the global mutex. Ignore objects owned by another
        # account, including objects whose permissions prevent opening them.
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        try { $sid = $identity.User }
        finally { $identity.Dispose() }
        try {
            $legacy = [Threading.Mutex]::new($false, "Global\Redlight.$Operation.$sid")
            $security = if ($PSVersionTable.PSEdition -eq 'Desktop') { $legacy.GetAccessControl() }
                else { [Threading.ThreadingAclExtensions]::GetAccessControl($legacy) }
            $owner = $security.GetOwner([Security.Principal.SecurityIdentifier])
            if ($owner.Value -notin $sid.Value, 'S-1-5-32-544') {
                $legacy.Dispose()
                $legacy = $null
            }
        }
        catch [UnauthorizedAccessException], [Threading.WaitHandleCannotBeOpenedException], [IO.IOException] {
            if ($legacy) { $legacy.Dispose(); $legacy = $null }
        }
        if ($legacy) {
            try { if (-not $legacy.WaitOne(0)) { return } }
            catch [Threading.AbandonedMutexException] {}
        }
        $keep = $true
        return @{ File = $file; Legacy = $legacy }
    }
    finally {
        if (-not $keep) {
            if ($legacy) { $legacy.Dispose() }
            $file.Dispose()
        }
    }
}

function Exit-OperationLock($Lock) {
    if (-not $Lock) { return }
    try {
        if ($Lock.Legacy) {
            try { $Lock.Legacy.ReleaseMutex() }
            finally { $Lock.Legacy.Dispose() }
        }
    }
    finally { $Lock.File.Dispose() }
}

function Get-VerifiedSigner([string]$Path) {
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
        !$signature.SignerCertificate -or !$signature.TimeStamperCertificate) {
        throw "Missing trusted timestamped publisher signature on $Path."
    }
    return $signature.SignerCertificate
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

function Get-PublisherIdentity($Certificate) {
    $authority = $Certificate.Extensions['2.5.29.35']
    if (!$authority) { throw 'Update publisher mismatch: authority key identifier is missing.' }
    return ([Convert]::ToBase64String($Certificate.SubjectName.RawData) + ':' +
        [Convert]::ToBase64String($Certificate.IssuerName.RawData) + ':' + [Convert]::ToBase64String($authority.RawData))
}

function Get-IssuerPublicKey($Certificate) {
    $chain = [Security.Cryptography.X509Certificates.X509Chain]::new()
    try {
        # Authenticode already validates timestamped trust. This chain resolves the
        # actual issuer, including for a correctly timestamped but now expired leaf.
        $chain.ChainPolicy.RevocationMode = 'NoCheck'
        $chain.ChainPolicy.VerificationFlags = 'IgnoreNotTimeValid'
        $chain.ChainPolicy.UrlRetrievalTimeout = [TimeSpan]::FromSeconds(5)
        if (!$chain.Build($Certificate) -or $chain.ChainElements.Count -lt 2) {
            throw 'Update publisher mismatch: could not verify the issuing certificate.'
        }
        $issuer = $chain.ChainElements[1].Certificate.PublicKey
        return ($issuer.Oid.Value + ':' + [Convert]::ToBase64String($issuer.EncodedParameters.RawData) + ':' +
            [Convert]::ToBase64String($issuer.EncodedKeyValue.RawData))
    } finally { $chain.Dispose() }
}

function Get-VerifiedManifest([string]$Path) {
    if ([IO.FileInfo]::new($Path).Length -gt 128KB) { throw 'Update manifest exceeds the size limit.' }
    $signer = Get-VerifiedSigner $Path
    if ($signer.Thumbprint -ne $publisher.Thumbprint -and (
        (Get-PublisherIdentity $signer) -cne (Get-PublisherIdentity $publisher) -or
        (Get-IssuerPublicKey $signer) -cne (Get-IssuerPublicKey $publisher))) {
        throw 'Update publisher mismatch.'
    }
    $data = Import-PowerShellDataFile -LiteralPath $Path
    if ($data.Version -cne $Version -or $data.Architecture -cne $architecture -or
        $data.FileName -cne $fileName -or $data.SHA256 -isnot [string] -or $data.SHA256 -notmatch '\A[0-9a-f]{64}\z') {
        throw 'Unexpected update manifest metadata.'
    }
    return @{ SHA256 = $data.SHA256; Thumbprint = $signer.Thumbprint }
}

function Assert-VerifiedArchive([string]$Path, [string]$Hash) {
    if ([IO.FileInfo]::new($Path).Length -gt 1GB) { throw 'Update archive exceeds the size limit.' }
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ne $Hash) {
        throw 'Update archive checksum mismatch.'
    }
}

function Assert-RegularPath([string]$Path) {
    $item = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if ($item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected link in the update cache: $Path."
    }
}

function Remove-UpdateDirectory([string]$Path) {
    if (!(Test-Path -LiteralPath $Path)) { return }
    Assert-RegularPath $Path
    foreach ($child in Get-ChildItem -LiteralPath $Path -Force) {
        Assert-RegularPath $child.FullName
        if ($child.PSIsContainer) { Remove-UpdateDirectory $child.FullName }
        else { Remove-Item -LiteralPath $child.FullName -Force }
    }
    Remove-Item -LiteralPath $Path -Force
}

function Remove-StalePackages([string]$Except) {
    foreach ($child in Get-ChildItem -LiteralPath $cacheRoot -Directory -Force) {
        if ($child.Name -cne $Except -and $child.Name -cmatch '^Redlight-[0-9]+\.[0-9]+\.[0-9]+-win-(arm64|x64)$') {
            Remove-UpdateDirectory $child.FullName
        }
    }
}

function Write-InstallLog([string]$Message) {
    [IO.File]::AppendAllText($logPath, "[$([DateTime]::UtcNow.ToString('o'))] $Message`r`n")
}

function Receive-Asset([uri]$Uri, [string]$Destination, [long]$Limit, [switch]$Resume) {
    Assert-RegularPath $Destination
    $offset = if ($Resume -and [IO.File]::Exists($Destination)) { [IO.FileInfo]::new($Destination).Length } else { 0L }
    if ($offset -ge $Limit) { $offset = 0L }
    for ($attempt = 0; $attempt -lt 6; $attempt++) {
        if ($Uri.Scheme -ne 'https' -or $Uri.UserInfo) { throw 'Update assets require HTTPS.' }
        $request = [Net.HttpWebRequest]::Create($Uri)
        $request.AllowAutoRedirect = $false
        $request.Timeout = 30000
        $request.ReadWriteTimeout = 30000
        if ($offset -gt 0) { $request.AddRange($offset) }
        try { $response = $request.GetResponse() }
        catch [Net.WebException] {
            $errorDetails = $_.Exception
            if ($errorDetails -isnot [Net.WebException]) { $errorDetails = $errorDetails.InnerException }
            $failure = $errorDetails.Response
            if (!$failure) { throw }
            try {
                if ([int]$failure.StatusCode -ne 416 -or $offset -eq 0) { throw }
            } finally { $failure.Dispose() }
            $offset = 0L
            continue
        }
        try {
            $status = [int]$response.StatusCode
            if ($status -in 301, 302, 303, 307, 308) {
                $Uri = [uri]::new($Uri, $response.Headers['Location'])
                continue
            }
            $expectedBytes = $response.ContentLength
            if ($status -eq 200) { $offset = 0L }
            elseif ($status -eq 206 -and $offset -gt 0) {
                if ($response.Headers['Content-Range'] -notmatch '^bytes ([0-9]+)-([0-9]+)/([0-9]+)$' -or
                    [long]$Matches[1] -ne $offset -or [long]$Matches[2] -lt $offset -or
                    [long]$Matches[2] -ne [long]$Matches[3] - 1 -or [long]$Matches[3] -gt $Limit) {
                    throw 'Unexpected update download range.'
                }
                $expectedBytes = [long]$Matches[3] - $offset
            } else { throw "Unexpected update download status $status." }
            if ($expectedBytes -gt ($Limit - $offset)) { throw 'Update asset exceeds the size limit.' }
            $fileMode = if ($offset -gt 0) { [IO.FileMode]::Append } else { [IO.FileMode]::Create }
            $file = [IO.File]::Open($Destination, $fileMode, 'Write', 'None')
            try {
                if ($file.Position -ne $offset) { throw 'Update download has changed.' }
                $stream = $response.GetResponseStream()
                try {
                    $buffer = [byte[]]::new(128KB)
                    $received = 0L
                    while (($count = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                        $received += $count
                        if ($received -gt ($Limit - $offset)) { throw 'Update asset exceeds the size limit.' }
                        $file.Write($buffer, 0, $count)
                    }
                    if ($expectedBytes -ge 0 -and $received -ne $expectedBytes) { throw 'Update download was interrupted.' }
                } finally { $stream.Dispose() }
            } finally { $file.Dispose() }
            return
        } finally { $response.Dispose() }
    }
    throw 'Too many attempts to resolve the update asset URL.'
}

function Get-VerifiedInstalledVersion($Signer) {
    $shell = Join-Path $PSScriptRoot 'RedlightShell.exe'
    $assembly = Join-Path $PSScriptRoot 'RedlightShell.dll'
    foreach ($component in @($shell, $assembly, $hostPath)) {
        if ((Get-VerifiedSigner $component).Thumbprint -ne $Signer.Thumbprint) {
            throw "Installed component publisher mismatch: $component."
        }
    }
    $installed = [Diagnostics.FileVersionInfo]::GetVersionInfo($assembly).ProductVersion.Split('+')[0]
    if ((Get-ShellArchitecture $shell) -cne $architecture -or
        [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'ARCHITECTURE')).Trim() -cne $architecture -or
        [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'VERSION')).Trim() -cne $installed) {
        throw 'Installed version or architecture mismatch.'
    }
    return [version]$installed
}

$local = [Environment]::GetFolderPath('LocalApplicationData')
if ($PSScriptRoot -ne (Join-Path $local 'Programs\Redlight')) { throw 'Updates require a per-user installation.' }
$hostPath = Join-Path $PSScriptRoot 'Redlight.Host.exe'
$architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
if ($architecture -notin 'arm64', 'x64') { throw 'Unsupported update architecture.' }
if ($Mode -in 'Stage', 'Install' -and !$Version) { throw 'Updates require a newer version.' }
if ($Mode -ne 'Install') {
    $publisher = Get-VerifiedSigner $PSCommandPath
    $installed = Get-VerifiedInstalledVersion $publisher
    if ($Mode -eq 'Probe') { return }
    if ($Mode -eq 'Stage' -and [version]$Version -le $installed) { throw 'Updates require a newer version.' }
}
if ($Offline -and $Mode -ne 'Stage') { throw 'Offline mode requires Stage.' }
if ($Relaunch -and $Mode -ne 'Install') { throw 'Relaunch requires Install.' }

$package = "Redlight-$Version-win-$architecture"
$fileName = "$package.zip"
$dataDirectory = Join-Path $local 'Redlight'
$cacheRoot = Join-Path $dataDirectory 'Updates'
$cache = Join-Path $cacheRoot $package
$logPath = Join-Path $cacheRoot 'install.log'
$failureMarker = Join-Path $cache 'install.failed'
$updateLock = $null
$locks = @()
$work = $null
$mayRelaunch = $false
$restartThumbprint = $null
$installSucceeded = $false
$exitCode = 0
try {
    $updateLock = Enter-OperationLock $local 'Update'
    if (!$updateLock) { throw 'Another Redlight update is in progress.' }
    Assert-RegularPath $dataDirectory
    Assert-RegularPath $cacheRoot
    [void][IO.Directory]::CreateDirectory($cacheRoot)
    if ($Mode -eq 'Cleanup') { Remove-StalePackages ''; return }

    Assert-RegularPath $cache
    Assert-RegularPath $failureMarker
    $manifestPath = Join-Path $cache "$fileName.psd1"
    $zipPath = Join-Path $cache $fileName
    Assert-RegularPath $manifestPath
    Assert-RegularPath $zipPath
    if ([IO.File]::Exists($failureMarker) -and [IO.File]::GetLastWriteTimeUtc($failureMarker) -gt [DateTime]::UtcNow.AddHours(-1)) {
        throw "Update installation recently failed. See $logPath."
    }
    if ($Mode -eq 'Stage') {
        Remove-StalePackages $package
        [void][IO.Directory]::CreateDirectory($cache)
        $origin = "https://github.com/andrewfitz/redlight/releases/download/v$Version"
        try { $manifest = Get-VerifiedManifest $manifestPath }
        catch {
            if ($Offline) { throw }
            $partialManifest = "$manifestPath.partial.psd1"
            Assert-RegularPath $partialManifest
            try {
                Receive-Asset "$origin/$fileName.psd1" $partialManifest 128KB
                $manifest = Get-VerifiedManifest $partialManifest
                [IO.File]::Delete($manifestPath)
                [IO.File]::Move($partialManifest, $manifestPath)
            } finally { [IO.File]::Delete($partialManifest) }
        }
        try { Assert-VerifiedArchive $zipPath $manifest.SHA256; return }
        catch {
            if ($Offline) { throw }
            [IO.File]::Delete($zipPath)
        }
        $partialZip = "$zipPath.$($manifest.SHA256).partial"
        Assert-RegularPath $partialZip
        if ([IO.File]::Exists($partialZip)) {
            try { Assert-VerifiedArchive $partialZip $manifest.SHA256; [IO.File]::Move($partialZip, $zipPath); return }
            catch { Write-Verbose 'Resuming an incomplete download.' }
        }
        Receive-Asset "$origin/$fileName" $partialZip 1GB -Resume
        try { Assert-VerifiedArchive $partialZip $manifest.SHA256 }
        catch { [IO.File]::Delete($partialZip); throw }
        [IO.File]::Move($partialZip, $zipPath)
        return
    }

    Assert-RegularPath $logPath
    if ($ParentProcessId -le 0) { throw 'Install requires the exiting host process ID.' }
    $parent = Get-Process -Id $ParentProcessId -ErrorAction SilentlyContinue
    $loadedScript = $null
    try {
        if (!$parent) { throw 'Install requires a running Redlight host.' }
        $null = $parent.Handle
        if ($parent.HasExited -or $parent.Path -ne $hostPath) { throw 'Unexpected update parent process.' }
        $loadedScript = [IO.File]::OpenRead($PSCommandPath)
        [IO.File]::WriteAllText($logPath, '')
        Write-InstallLog "Installing Redlight $Version."
        # The managed launcher authenticates and locks the host and this script
        # through loading. Acknowledge loading before cold Authenticode checks.
        [Console]::WriteLine('Redlight updater ready')
        if (!$parent.WaitForExit(30000)) {
            Write-InstallLog 'The installed host did not quit before the installation deadline.'
            exit 1
        }
        $mayRelaunch = $true
        $publisher = Get-VerifiedSigner $PSCommandPath
        $restartThumbprint = $publisher.Thumbprint
        if ($parent.ExitCode -ne 0) { throw 'The installed host exited with an error.' }
    } finally {
        if ($loadedScript) { $loadedScript.Dispose() }
        if ($parent) { $parent.Dispose() }
    }
    if ([version]$Version -le (Get-VerifiedInstalledVersion $publisher)) { throw 'Updates require a newer version.' }

    foreach ($asset in @($manifestPath, $zipPath)) { $locks += [IO.File]::OpenRead($asset) }
    $manifest = Get-VerifiedManifest $manifestPath
    Assert-VerifiedArchive $zipPath $manifest.SHA256
    $work = Join-Path $cache 'work'
    Remove-UpdateDirectory $work
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($zipPath, $work)
    $payload = Join-Path $work $package
    # Keep the installer and inventory pinned to the authenticated archive while setup copies files.
    $archive = [IO.Compression.ZipFile]::OpenRead($zipPath)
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
    if ((Get-VerifiedSigner (Join-Path $payload 'Install-Redlight.ps1')).Thumbprint -ne $manifest.Thumbprint -or
        [IO.File]::ReadAllText((Join-Path $payload 'VERSION')).Trim() -cne $Version -or
        [IO.File]::ReadAllText((Join-Path $payload 'ARCHITECTURE')).Trim() -cne $architecture) {
        throw 'Unexpected update payload.'
    }
    & (Join-Path $payload 'Install-Redlight.ps1') -AutomaticUpdate *>&1 |
        ForEach-Object { Write-InstallLog ([string]$_) }
    $installSucceeded = $true
    $restartThumbprint = $manifest.Thumbprint
    Write-InstallLog "Redlight $Version installed."
} catch {
    if ($Mode -ne 'Install' -or !$mayRelaunch) { throw }
    $exitCode = 1
    Write-InstallLog ($_ | Out-String)
    if ([IO.Directory]::Exists($cache)) { [IO.File]::WriteAllText($failureMarker, '') }
} finally {
    try {
        foreach ($held in $locks) { $held.Dispose() }
        if ($installSucceeded) { Remove-UpdateDirectory $cache }
        elseif ($work) { Remove-UpdateDirectory $work }
    } catch {
        Write-InstallLog ("Update cleanup failed: " + $_.Exception.Message)
    } finally {
        Exit-OperationLock $updateLock
        if ($Relaunch -and $mayRelaunch) {
            try {
                Assert-RegularPath $PSScriptRoot
                Assert-RegularPath $hostPath
                $restartHost = [IO.File]::OpenRead($hostPath)
                try {
                    if (!$restartThumbprint -or (Get-VerifiedSigner $hostPath).Thumbprint -ne $restartThumbprint) {
                        throw 'The installed host does not match the verified signer.'
                    }
                    Start-Process -FilePath $hostPath -WorkingDirectory $PSScriptRoot
                } finally { $restartHost.Dispose() }
            }
            catch { Write-InstallLog ("Could not restart Redlight: " + $_.Exception.Message); $exitCode = 1 }
        }
    }
}
if ($exitCode) { exit $exitCode }
