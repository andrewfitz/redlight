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
    [string]$NuGetSource
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$version = (Get-Content -LiteralPath (Join-Path $source 'VERSION') -Raw).Trim()
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "Invalid product version: $version" }

$output = [IO.Path]::GetFullPath($OutputDirectory)
$package = "Redlight-$version-win-$Architecture"
$zipPath = Join-Path $output "$package.zip"
$rootPath = Join-Path $output $package
foreach ($destination in @($zipPath, $rootPath, "$zipPath.sha256")) {
    if (Test-Path -LiteralPath $destination) { throw "Output already exists: $destination" }
}
$automation = Get-Item -LiteralPath $AutomationLibrary
$swiftRuntime = (Resolve-Path -LiteralPath $SwiftRuntimeDirectory).Path
[void][IO.Directory]::CreateDirectory($output)
$work = Join-Path $output ('.build-' + [Guid]::NewGuid().ToString('N'))
$stage = Join-Path $work 'stage'
[void][IO.Directory]::CreateDirectory($stage)
$stagedPaths = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::OrdinalIgnoreCase)

function Assert-PeMachine([string]$Path) {
    $file = [IO.File]::OpenRead($Path)
    $reader = [IO.BinaryReader]::new($file)
    try {
        if ($reader.ReadUInt16() -ne 0x5a4d) { throw "Missing PE header: $Path" }
        $file.Position = 0x3c
        $file.Position = $reader.ReadInt32()
        if ($reader.ReadUInt32() -ne 0x4550) { throw "Invalid PE signature: $Path" }
        $machine = $reader.ReadUInt16()
        $expected = if ($Architecture -eq 'arm64') { 0xaa64 } else { 0x8664 }
        if ($machine -ne $expected) { throw ('Unexpected PE machine 0x{0:x4}: {1}' -f $machine, $Path) }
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

function Add-PackageNotices([string]$PackageRoot, [string]$PackagePath) {
    $directory = Join-Path $PackageRoot $PackagePath
    foreach ($file in Get-ChildItem -LiteralPath $directory -File) {
        if ($file.Name -match '^(licen[cs]e|notice|third[-_ ]?party[-_ ]?notices)(\.txt|\.md)?$') {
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
        foreach ($folder in $assets.packageFolders.Keys) {
            if (Test-Path -LiteralPath (Join-Path $folder $packagePath)) {
                Add-PackageNotices $folder $packagePath
                break
            }
        }
    }
}

try {
    $rid = "win-$Architecture"
    $platform = if ($Architecture -eq 'arm64') { 'ARM64' } else { 'x64' }
    $artifacts = Join-Path $work 'dotnet'
    $projects = @('RedlightShell', 'Redlight.Host', 'Redlight.Cli')
    foreach ($project in $projects) {
        $projectDirectory = Join-Path $source "Windows/$project"
        $projectPath = Join-Path $projectDirectory "$project.csproj"
        $projectOutput = Join-Path $work $project
        $options = @('publish', $projectPath, '-c', 'Release', '-r', $rid, '--self-contained', 'true',
            '--artifacts-path', $artifacts, '-o', $projectOutput,
            "-p:Version=$version", "-p:Platform=$platform", '-p:DebugType=None')
        if ($NuGetSource) { $options += @('--source', $NuGetSource, '-p:NuGetAudit=false') }
        & $Dotnet @options
        if ($LASTEXITCODE -ne 0) { throw "Publish failed for $project (exit $LASTEXITCODE)." }
        foreach ($file in (Get-RelativeFiles $projectOutput)) {
            Add-PayloadFile (Join-Path $projectOutput $file) $file
        }
        Add-RuntimeNotices (Join-Path $artifacts "obj/$project/project.assets.json") $rid
    }

    Assert-PeMachine $automation.FullName
    Add-PayloadFile $automation.FullName 'RedlightAutomation.dll'
    Assert-PeMachine (Join-Path $swiftRuntime 'swiftCore.dll')
    foreach ($file in (Get-RelativeFiles $swiftRuntime)) {
        if ([IO.Path]::GetExtension($file) -notin @('.exe', '.pdb', '.lib', '.exp', '.obj')) {
            Add-PayloadFile (Join-Path $swiftRuntime $file) $file
        }
    }
    foreach ($exe in @('RedlightShell.exe', 'Redlight.Host.exe', 'redlight.exe')) {
        Assert-PeMachine (Join-Path $stage $exe)
    }
    foreach ($file in @('Install-Redlight.ps1', 'Install-Redlight.cmd', 'Redlight.ico', 'LICENSE.txt', 'README.txt', 'PACKAGE-ID')) {
        Add-PayloadFile (Join-Path $source "Windows/Packaging/$file") $file
    }
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $source 'Windows/Packaging/SwiftRuntimeLicenses') -File) {
        Add-PayloadFile $file.FullName "ThirdParty/Swift/$($file.Name)"
    }
    Add-PayloadFile (Join-Path $source 'VERSION') 'VERSION'
    [IO.File]::WriteAllText((Join-Path $stage 'ARCHITECTURE'), "$Architecture`n")

    $inventory = foreach ($file in (Get-RelativeFiles $stage)) {
        $hash = (Get-FileHash -LiteralPath (Join-Path $stage $file)).Hash.ToLowerInvariant()
        "$hash  $file"
    }
    [IO.File]::WriteAllText((Join-Path $stage 'SHA256SUMS.txt'), (($inventory -join "`n") + "`n"))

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
    [IO.File]::WriteAllText((Join-Path $work 'archive.sha256'), "$zipHash  $package.zip`n")
    [IO.Directory]::Move($stage, $rootPath)
    [IO.File]::Move($tempZip, $zipPath)
    [IO.File]::Move((Join-Path $work 'archive.sha256'), "$zipPath.sha256")
    Write-Host "Published $zipPath"
}
finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
