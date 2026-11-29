#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidateSet('arm64', 'x64')]
    [string]$Architecture,
    [Parameter(Mandatory)]
    [string]$OutputDirectory,
    [Parameter(Mandatory)]
    [string]$AutomationLibrary,
    [Parameter(Mandatory)]
    [string]$SwiftRuntimeDirectory,
    [string]$Dotnet = 'dotnet',
    [string]$NuGetSource,
    [ValidatePattern('\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z')]
    [string]$PackageVersion,
    [switch]$IncludeSymbols,
    [switch]$SignRelease,
    [ValidatePattern('\A[0-9A-Fa-f]{40}\z')]
    [string]$SigningCertificateThumbprint,
    [ValidateSet('CurrentUser', 'LocalMachine')]
    [string]$SigningCertificateStoreLocation = 'CurrentUser',
    [uri]$TimestampServer,
    [string]$SignTool = 'signtool.exe'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($SignRelease) {
    if (!$SigningCertificateThumbprint -or !$TimestampServer -or !$TimestampServer.IsAbsoluteUri -or
        $TimestampServer.Scheme -notin @('http', 'https') -or !$TimestampServer.Host -or
        $TimestampServer.UserInfo -or $TimestampServer.Fragment) {
        throw 'Release signing requires -SigningCertificateThumbprint and an absolute HTTP(S) RFC 3161 -TimestampServer URL without credentials or fragments.'
    }
    if (!$IsWindows) { throw 'Release signing requires Windows and Windows SDK SignTool.' }
    if ([IO.Path]::GetFileName($SignTool) -ne 'signtool.exe') { throw 'Pass Windows SDK signtool.exe to -SignTool.' }
    $signToolPath = if ($SignTool -eq 'signtool.exe') {
        (Get-Command -Name 'signtool.exe' -CommandType Application | Select-Object -First 1).Source
    } else {
        (Get-Item -LiteralPath $SignTool).FullName
    }
    $storePath = "Cert:\$SigningCertificateStoreLocation\My\$SigningCertificateThumbprint"
    $certificate = Get-Item -LiteralPath $storePath -ErrorAction SilentlyContinue
    if (!$certificate -or !$certificate.HasPrivateKey) {
        throw "The signing certificate and its private key must be available in $storePath."
    }
    $now = Get-Date
    if ($now -lt $certificate.NotBefore -or $now -gt $certificate.NotAfter) {
        throw "The signing certificate is outside its validity period: $storePath"
    }
} else {
    foreach ($option in @('SigningCertificateThumbprint', 'SigningCertificateStoreLocation', 'TimestampServer', 'SignTool')) {
        if ($PSBoundParameters.ContainsKey($option)) { throw "-$option requires -SignRelease." }
    }
}

$source = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$version = if ($PackageVersion) { $PackageVersion } else { (Get-Content -LiteralPath (Join-Path $source 'VERSION') -Raw).Trim() }
if ($version -notmatch '\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z') { throw "Invalid product version: $version" }

$output = [IO.Path]::GetFullPath($OutputDirectory)
$package = "Redlight-$version-win-$Architecture"
$zipPath = Join-Path $output "$package.zip"
$rootPath = Join-Path $output $package
$symbolZip = Join-Path $output "$package-symbols.zip"
$reportPath = Join-Path $output "$package-inventory.json"
$destinations = @($zipPath, $rootPath, "$zipPath.sha256", $reportPath)
if ($SignRelease) { $destinations += "$zipPath.psd1" }
if ($IncludeSymbols) { $destinations += $symbolZip }
foreach ($destination in $destinations) {
    if (Test-Path -LiteralPath $destination) { throw "Output already exists: $destination" }
}
$automation = Get-Item -LiteralPath $AutomationLibrary
$swiftRuntime = (Resolve-Path -LiteralPath $SwiftRuntimeDirectory).Path
if ($Dotnet -match '[/\\]' -and ![IO.Path]::IsPathRooted($Dotnet)) {
    $Dotnet = (Resolve-Path -LiteralPath $Dotnet).Path
}
if ($NuGetSource -and ![Uri]::IsWellFormedUriString($NuGetSource, [UriKind]::Absolute) -and
    (Test-Path -LiteralPath $NuGetSource -PathType Container)) {
    $NuGetSource = (Resolve-Path -LiteralPath $NuGetSource).Path
}
[void][IO.Directory]::CreateDirectory($output)
$work = Join-Path $output ('.build-' + [Guid]::NewGuid().ToString('N'))
$stage = Join-Path $work 'stage'
$symbolStage = Join-Path $work 'symbols'
[void][IO.Directory]::CreateDirectory($stage)
$stagedPaths = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::OrdinalIgnoreCase)
$productBinaries = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$managedSymbols = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::OrdinalIgnoreCase)
$runtimeFiles = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)

function Test-Arm64HybridRuntime([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
    try {
        $headers = $pe.PEHeaders
        $header = $headers.PEHeader
        $directory = $header.LoadConfigTableDirectory
        # The CHPEMetadataPointer in IMAGE_LOAD_CONFIG_DIRECTORY64 starts at byte 200.
        $offset = 0
        if ($header.Magic -ne 'PE32Plus' -or $directory.Size -lt 208 -or
            !$headers.TryGetDirectoryOffset($directory, [ref]$offset) -or
            $offset -gt ($stream.Length - 208)) { return $false }
        $configuration = [byte[]]$pe.GetEntireImage().GetContent($offset, 208)
        if ([BitConverter]::ToUInt32($configuration, 0) -lt 208) { return $false }
        $pointer = [BitConverter]::ToUInt64($configuration, 200)
        if ($pointer -le $header.ImageBase -or ($pointer - $header.ImageBase) -ge $header.SizeOfImage) { return $false }
        return $pe.GetSectionData([int]($pointer - $header.ImageBase)).Length -ge 4
    } finally {
        $pe.Dispose()
        $stream.Dispose()
    }
}

function Assert-PeMachine([string]$Path, [switch]$SwiftRuntime) {
    $file = [IO.File]::OpenRead($Path)
    $reader = [IO.BinaryReader]::new($file)
    try {
        if ($reader.ReadUInt16() -ne 0x5a4d) { throw "Missing PE header: $Path" }
        $file.Position = 0x3c
        $file.Position = $reader.ReadInt32()
        if ($reader.ReadUInt32() -ne 0x4550) { throw "Invalid PE signature: $Path" }
        $machine = $reader.ReadUInt16()
        $expected = if ($Architecture -eq 'arm64') { 0xaa64 } else { 0x8664 }
        if ($machine -eq $expected) { return }
        # The ARM64 Swift redistributable uses a hybrid Microsoft CRT with x64 or ARM64EC headers.
        if ($SwiftRuntime -and $Architecture -eq 'arm64' -and [IO.Path]::GetFileName($Path) -eq 'vcruntime140_1.dll' -and
            $machine -in 0x8664, 0xa641 -and (Test-Arm64HybridRuntime $Path)) { return }
        throw ('Unexpected PE machine 0x{0:x4}: {1}' -f $machine, $Path)
    }
    finally { $reader.Dispose() }
}

function Add-PayloadFile([string]$Path, [string]$RelativePath) {
    $previous = $null
    if ($stagedPaths.TryGetValue($RelativePath, [ref]$previous)) {
        if ((Get-FileHash -LiteralPath $Path).Hash -ne (Get-FileHash -LiteralPath $previous).Hash) {
            throw "Conflicting publish outputs for $RelativePath from $Path"
        }
        return
    }
    $destination = Join-Path $stage $RelativePath
    [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
    [IO.File]::Copy($Path, $destination)
    $stagedPaths.Add($RelativePath, $destination)
}

function Get-RelativeFiles([string]$Root) {
    [string[]]$files = @(Get-ChildItem -LiteralPath $Root -File -Recurse -Force | ForEach-Object {
        [IO.Path]::GetRelativePath($Root, $_.FullName).Replace('\', '/')
    })
    [Array]::Sort($files, [StringComparer]::Ordinal)
    $files
}

function New-SymbolBundle([string]$ProductArchiveHash) {
    if (-not ('PackageSymbols' -as [type])) {
        Add-Type -Path (Join-Path $PSScriptRoot 'PackageSymbols.cs')
    }
    $entries = foreach ($module in (Get-RelativeFiles $stage)) {
        if (!$productBinaries.Contains($module) -or [IO.Path]::GetExtension($module) -ne '.dll') { continue }
        $native = $module -eq 'RedlightAutomation.dll'
        $symbol = [IO.Path]::ChangeExtension($module, '.pdb')
        $pdbSource = if ($native) {
            [IO.Path]::ChangeExtension($automation.FullName, '.pdb')
        } elseif ($managedSymbols.ContainsKey($symbol)) {
            $managedSymbols[$symbol]
        } else {
            throw "Missing published portable PDB for $module."
        }
        $pdbPath = Join-Path $symbolStage $symbol
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($pdbPath))
        [IO.File]::Copy($pdbSource, $pdbPath)
        $modulePath = Join-Path $stage $module
        $id = [PackageSymbols]::Match($modulePath, $pdbPath, $native)
        [ordered]@{
            module = $module
            pdb = $symbol
            pdbFormat = if ($native) { 'native' } else { 'portable' }
            pdbId = $id
            moduleSha256 = (Get-FileHash -LiteralPath $modulePath).Hash.ToLowerInvariant()
            pdbSha256 = (Get-FileHash -LiteralPath $pdbPath).Hash.ToLowerInvariant()
        }
    }
    $manifest = [ordered]@{
        schemaVersion = 1
        version = $version
        architecture = $Architecture
        signed = [bool]$SignRelease
        productArchive = "$package.zip"
        productArchiveSha256 = $ProductArchiveHash
        modules = @($entries)
    }
    if ($env:GITHUB_SHA) { $manifest['sourceRevision'] = $env:GITHUB_SHA }
    [IO.File]::WriteAllText((Join-Path $symbolStage 'symbols.json'), (($manifest | ConvertTo-Json -Depth 4) + "`n"))
    [IO.Compression.ZipFile]::CreateFromDirectory($symbolStage, (Join-Path $work "$package-symbols.zip"))
}

function Add-ReleaseSignature([string]$Path) {
    $signingOptions = @('sign', '/s', 'My', '/sha1', $SigningCertificateThumbprint,
        '/fd', 'SHA256', '/tr', $TimestampServer.AbsoluteUri, '/td', 'SHA256')
    if ($SigningCertificateStoreLocation -eq 'LocalMachine') { $signingOptions += '/sm' }

    & $signToolPath @signingOptions $path | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Signing or timestamping failed for $path (exit $LASTEXITCODE)." }
    & $signToolPath verify /pa /all /tw $path | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Signature or timestamp verification failed for $path (exit $LASTEXITCODE)." }
    $signature = Get-AuthenticodeSignature -LiteralPath $path
    if ($signature.Status -ne 'Valid' -or $signature.SignatureType -ne 'Authenticode' -or
        !$signature.SignerCertificate -or $signature.SignerCertificate.Thumbprint -ne $SigningCertificateThumbprint -or
        !$signature.TimeStamperCertificate) {
        throw "Expected a trusted embedded signature from $SigningCertificateThumbprint and a trusted timestamp on $path."
    }
}

function Test-PeImage([string]$Path) {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        if ($reader.BaseStream.Length -lt 64 -or $reader.ReadUInt16() -ne 0x5a4d) { return $false }
        $reader.BaseStream.Position = 0x3c
        $offset = $reader.ReadUInt32()
        if ($offset -lt 64 -or $offset -gt ($reader.BaseStream.Length - 4)) { return $false }
        $reader.BaseStream.Position = $offset
        return $reader.ReadUInt32() -eq 0x4550
    } finally {
        $reader.Dispose()
    }
}

function Add-PackageNotices([string]$PackageRoot, [string]$PackagePath) {
    $directory = Join-Path $PackageRoot $PackagePath
    foreach ($file in Get-ChildItem -LiteralPath $directory -File) {
        if ($file.Name -match '^(licen[cs]es?|notices?|third[-_ ]?party[-_ ]?notices)(\.txt|\.md)?$') {
            Add-PayloadFile $file.FullName "ThirdParty/$PackagePath/$($file.Name)"
        }
    }
}

function Add-RuntimeNotices([string]$AssetsPath, [string]$Rid) {
    $assets = Get-Content -LiteralPath $assetsPath -Raw | ConvertFrom-Json -AsHashtable
    $packagePaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($key in $assets.libraries.Keys) {
        $library = $assets.libraries[$key]
        if ($library.type -eq 'package') { [void]$packagePaths.Add($library.path) }
    }
    foreach ($framework in $assets.project.frameworks.Values) {
        foreach ($package in $framework['downloadDependencies']) {
            if ($package.name -like "*.$Rid" -and $package.version -match '^\[([^,]+), \1\]$') {
                [void]$packagePaths.Add("$($package.name.ToLowerInvariant())/$($Matches[1])")
            }
        }
    }
    foreach ($packagePath in $packagePaths) {
        $found = $false
        foreach ($folder in $assets.packageFolders.Keys) {
            if (Test-Path -LiteralPath (Join-Path $folder $packagePath)) {
                Add-PackageNotices $folder $packagePath
                $found = $true
                break
            }
        }
        if (!$found) { throw "Restored package not found for notice collection: $packagePath" }
    }
}

Push-Location $source
try {
    $rid = "win-$Architecture"
    $platform = if ($Architecture -eq 'arm64') { 'ARM64' } else { 'x64' }
    $artifacts = Join-Path $work 'dotnet'
    $projects = @('RedlightShell', 'Redlight.Host', 'Redlight.Cli')
    foreach ($project in $projects) {
        $projectDirectory = Join-Path $source "Windows/$project"
        $projectPath = Join-Path $projectDirectory "$project.csproj"
        $projectOutput = Join-Path $work $project
        $debugType = if ($IncludeSymbols) { 'portable' } else { 'None' }
        # Preserve both NuGet lock-file RIDs during restore while publishing only the selected RID.
        $options = @('publish', $projectPath, '-c', 'Release', "-p:RuntimeIdentifier=$rid", '--self-contained', 'true',
            '--artifacts-path', $artifacts, '-o', $projectOutput,
            "-p:Version=$version", "-p:Platform=$platform", "-p:DebugType=$debugType")
        if ($IncludeSymbols) { $options += '-p:CopyOutputSymbolsToPublishDirectory=true' }
        if ($NuGetSource) { $options += @('--source', $NuGetSource, '-p:NuGetAudit=false') }
        & $Dotnet @options
        if ($LASTEXITCODE -ne 0) { throw "Publish failed for $project (exit $LASTEXITCODE)." }
        foreach ($file in (Get-RelativeFiles $projectOutput)) {
            if ([IO.Path]::GetExtension($file) -eq '.pdb') {
                if ($IncludeSymbols -and $file -match '(?:^|/)redlight[^/]*\.pdb$') {
                    $pdb = Join-Path $projectOutput $file
                    if ($managedSymbols.ContainsKey($file) -and
                        (Get-FileHash -LiteralPath $managedSymbols[$file]).Hash -ne (Get-FileHash -LiteralPath $pdb).Hash) {
                        throw "Conflicting portable PDB outputs for $file."
                    }
                    $managedSymbols[$file] = $pdb
                }
                continue
            }
            Add-PayloadFile (Join-Path $projectOutput $file) $file
            # Product assemblies and app hosts use Redlight names. Runtime and NuGet files retain vendor signatures.
            if ($file -match '(?:^|/)redlight[^/]*\.(exe|dll)$') { [void]$productBinaries.Add($file) }
        }
        Add-RuntimeNotices (Join-Path $artifacts "obj/$project/project.assets.json") $rid
    }

    Assert-PeMachine $automation.FullName
    Add-PayloadFile $automation.FullName 'RedlightAutomation.dll'
    [void]$productBinaries.Add('RedlightAutomation.dll')
    Assert-PeMachine (Join-Path $swiftRuntime 'swiftCore.dll')
    foreach ($file in (Get-RelativeFiles $swiftRuntime)) {
        if ([IO.Path]::GetExtension($file) -in @('.exe', '.pdb', '.lib', '.exp', '.obj')) { continue }
        # The product imports Foundation for local dates and policy, without FoundationNetworking.
        if ([IO.Path]::GetFileName($file) -match '^(FoundationNetworking|libcurl(?:[-_].*)?|curl)\.dll$') { continue }
        $runtimeFile = Join-Path $swiftRuntime $file
        if (Test-PeImage $runtimeFile) { Assert-PeMachine $runtimeFile -SwiftRuntime }
        Add-PayloadFile $runtimeFile $file
        [void]$runtimeFiles.Add($file)
    }
    foreach ($exe in @('RedlightShell.exe', 'Redlight.Host.exe', 'redlight.exe')) {
        Assert-PeMachine (Join-Path $stage $exe)
    }
    foreach ($file in @('Install-Redlight.ps1', 'Redlight.ico', 'LICENSE.txt', 'README.txt', 'PACKAGE-ID')) {
        Add-PayloadFile (Join-Path $source "Windows/Packaging/$file") $file
    }
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $source 'Windows/Packaging/SwiftRuntimeLicenses') -File) {
        Add-PayloadFile $file.FullName "ThirdParty/Swift/$($file.Name)"
    }
    foreach ($requiredNotice in @('LICENSE-Swift.txt', 'LICENSE-Foundation.txt', 'LICENSE-FoundationICU.txt')) {
        if (!$stagedPaths.ContainsKey("ThirdParty/Swift/$requiredNotice")) {
            throw "Missing Swift runtime notice: $requiredNotice"
        }
    }
    [IO.File]::WriteAllText((Join-Path $stage 'VERSION'), "$version`n")
    [IO.File]::WriteAllText((Join-Path $stage 'ARCHITECTURE'), "$Architecture`n")

    if ($SignRelease) {
        Add-PayloadFile (Join-Path $source 'Windows/Packaging/Update-Redlight.ps1') 'Update-Redlight.ps1'
    }

    $payload = @(foreach ($file in (Get-RelativeFiles $stage)) {
        $path = Join-Path $stage $file
        $isPe = Test-PeImage $path
        $signing = if ($isPe) { 'unchecked' } else { 'not-applicable' }
        if ($SignRelease) {
            if ($productBinaries.Contains($file) -or $file -in 'Install-Redlight.ps1', 'Update-Redlight.ps1') {
                Add-ReleaseSignature $path
                $signing = 'publisher'
            } elseif ($isPe) {
                $signature = Get-AuthenticodeSignature -LiteralPath $path
                if ($signature.Status -eq 'NotSigned') {
                    Add-ReleaseSignature $path
                    $signing = 'publisher-signed-dependency'
                } else {
                    & $signToolPath verify /pa /all $path | Out-Host
                    if ($LASTEXITCODE -ne 0 -or $signature.Status -ne 'Valid' -or
                        $signature.SignatureType -ne 'Authenticode' -or !$signature.SignerCertificate) {
                        throw "Expected a valid embedded vendor signature on $path."
                    }
                    $signing = 'vendor'
                }
            }
        }
        [pscustomobject]@{
            path = $file
            bytes = (Get-Item -LiteralPath $path).Length
            sha256 = (Get-FileHash -LiteralPath $path).Hash.ToLowerInvariant()
            swiftRuntime = $runtimeFiles.Contains($file)
            pe = $isPe
            signature = $signing
        }
    })
    $inventory = foreach ($entry in $payload) { "$($entry.sha256)  $($entry.path)" }
    $inventoryPath = Join-Path $stage 'SHA256SUMS.txt'
    [IO.File]::WriteAllText($inventoryPath, (($inventory -join "`n") + "`n"))
    if ($SignRelease) {
        $packageAuthenticity = Join-Path $stage 'package-authenticity.psd1'
        $inventoryHash = (Get-FileHash -LiteralPath $inventoryPath).Hash.ToLowerInvariant()
        [IO.File]::WriteAllText($packageAuthenticity, "@{ SHA256 = '$inventoryHash' }`r`n", [Text.UTF8Encoding]::new($true))
        Add-ReleaseSignature $packageAuthenticity
    }

    $tempZip = Join-Path $work "$package.zip"
    $archive = [IO.Compression.ZipFile]::Open($tempZip, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in (Get-RelativeFiles $stage)) {
            $entry = $archive.CreateEntry("$package/$file", [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]::new(1980, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $entry.ExternalAttributes = 0
            $inputStream = [IO.File]::OpenRead((Join-Path $stage $file))
            try {
                $entryStream = $entry.Open()
                try { $inputStream.CopyTo($entryStream) }
                finally { $entryStream.Dispose() }
            }
            finally { $inputStream.Dispose() }
        }
    }
    finally { $archive.Dispose() }

    $zipHash = (Get-FileHash -LiteralPath $tempZip).Hash.ToLowerInvariant()
    if ($SignRelease) {
        $manifest = Join-Path $work "$package.zip.psd1"
        $metadata = "@{ Version = '$version'; Architecture = '$Architecture'; FileName = '$package.zip'; SHA256 = '$zipHash' }"
        [IO.File]::WriteAllText($manifest, "$metadata`r`n", [Text.Encoding]::Unicode)
        Add-ReleaseSignature $manifest
    }
    if ($IncludeSymbols) { New-SymbolBundle $zipHash }
    $report = [ordered]@{
        schemaVersion = 1
        version = $version
        architecture = $Architecture
        sourceRevision = $env:GITHUB_SHA
        signed = [bool]$SignRelease
        archiveSha256 = $zipHash
        archiveBytes = (Get-Item -LiteralPath $tempZip).Length
        unpackedBytes = (Get-ChildItem -LiteralPath $stage -File -Recurse -Force | Measure-Object -Property Length -Sum).Sum
        swiftRuntimeBytes = ($payload | Where-Object swiftRuntime | Measure-Object -Property bytes -Sum).Sum
        payload = $payload
    }
    $inventoryReport = Join-Path $work 'inventory.json'
    [IO.File]::WriteAllText($inventoryReport, (($report | ConvertTo-Json -Depth 4) + "`n"))
    [IO.File]::WriteAllText((Join-Path $work 'archive.sha256'), "$zipHash  $package.zip`n")
    [IO.Directory]::Move($stage, $rootPath)
    [IO.File]::Move($tempZip, $zipPath)
    if ($SignRelease) { [IO.File]::Move($manifest, "$zipPath.psd1") }
    [IO.File]::Move((Join-Path $work 'archive.sha256'), "$zipPath.sha256")
    [IO.File]::Move($inventoryReport, $reportPath)
    if ($IncludeSymbols) {
        [IO.File]::Move((Join-Path $work "$package-symbols.zip"), $symbolZip)
        Write-Host "Retained matching crash symbols at $symbolZip"
    }
    $buildType = if ($SignRelease) { 'signed release' } else { 'unsigned development' }
    Write-Host "Packaged $buildType build at $zipPath ($($report.archiveBytes) ZIP bytes, $($report.unpackedBytes) installed bytes, $($report.swiftRuntimeBytes) Swift runtime bytes)."
}
finally {
    Pop-Location
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
