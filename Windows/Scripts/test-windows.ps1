#Requires -Version 7.0
<#
.SYNOPSIS
    Builds and exercises the noninteractive Windows validation for the native host.
.DESCRIPTION
    Install native Swift, the .NET 10 SDK, CMake 3.27 or newer, and Visual Studio
    2022 or newer with the host C++ toolset and the Windows 11 10.0.26100.0 SDK.
    Runs noninteractive tests, publishes a native self-contained Redlight package,
    and exercises the packaged CLI with an isolated profile. Run test-product.ps1
    separately in a desktop session with the published shell.
.EXAMPLE
    ./Windows/Scripts/test-windows.ps1 -Architecture arm64 -BuildDirectory D:/redlight-validation
#>
[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64')]
    [string] $Architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant(),
    [string] $BuildDirectory,
    [string] $SwiftRuntimeDirectory,
    [string] $NuGetSource,
    [switch] $IncludeSymbols
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

function Invoke-Checked {
    param([string] $Program, [string[]] $Arguments)
    & $Program @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Program exited with code $LASTEXITCODE."
    }
}

function Invoke-Timed {
    param([string] $Name, [scriptblock] $Step)
    Write-Host "=== $Name ==="
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $status = 'failed'
    try {
        & $Step
        $status = 'passed'
    } finally {
        $timer.Stop()
        $elapsed = $timer.Elapsed.TotalSeconds.ToString('F3', [Globalization.CultureInfo]::InvariantCulture)
        Write-Host "$Name | $status | ${elapsed}s"
        if ($env:GITHUB_STEP_SUMMARY) {
            Add-Content $env:GITHUB_STEP_SUMMARY "| $Name | $status | $elapsed |"
        }
    }
}

function Assert-NativeExecutable {
    param([string] $Path)
    # The COFF Machine field follows the PE signature at the DOS header's e_lfanew.
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        if ($reader.ReadUInt16() -ne 0x5a4d) { throw "Missing DOS header in $Path." }
        $reader.BaseStream.Position = 0x3c
        $peOffset = $reader.ReadUInt32()
        $reader.BaseStream.Position = $peOffset
        if ($reader.ReadUInt32() -ne 0x4550) { throw "Missing PE signature in $Path." }
        $machine = $reader.ReadUInt16()
        if ($machine -ne $expectedMachine) {
            throw ('{0} has PE machine 0x{1:X4}, expected 0x{2:X4}.' -f $Path, $machine, $expectedMachine)
        }
        Write-Host ('{0} | PE machine 0x{1:X4}' -f $Path, $machine)
    } finally {
        $reader.Dispose()
    }
}

function Test-NativeLab {
    param([string] $Name, [string[]] $Executables, [string] $TestPattern)
    $labSource = Join-Path $repository "Windows/$Name"
    $labBuild = Join-Path $buildRoot $Name
    Invoke-Timed "$Name configure and build" {
        Invoke-Checked cmake @('-S', $labSource, '-B', $labBuild, '-G', $generator,
            '-A', "$platform,version=$sdkVersion", '-T', "host=$platform",
            "-DCMAKE_GENERATOR_INSTANCE=$vsPath", '-DBUILD_TESTING=ON')
        Invoke-Checked cmake @('--build', $labBuild, '--config', 'Release', '--parallel')
        foreach ($executable in $Executables) {
            Assert-NativeExecutable (Join-Path $labBuild "Release/$executable.exe")
        }
    }
    Invoke-Timed "$Name noninteractive tests" {
        Invoke-Checked ctest @('--test-dir', $labBuild, '-C', 'Release', '--output-on-failure',
            '--no-tests=error', '-R', $TestPattern)
    }
}

function Test-ManagedProject {
    param([string] $Name, [string] $Project)
    Invoke-Timed $Name {
        $projectPath = Join-Path $repository "Windows/$Project/$Project.csproj"
        $artifacts = Join-Path $buildRoot $Project
        $options = @($projectPath, '-c', 'Release', '--artifacts-path', $artifacts)
        if ($NuGetSource) {
            Invoke-Checked $dotnetExecutable @('restore', $projectPath, '--artifacts-path', $artifacts,
                '--source', $NuGetSource, '-p:NuGetAudit=false')
            $options += '--no-restore'
        }
        Invoke-Checked $dotnetExecutable (@('run', '--project') + $options)
    }
}

function Test-PackagedCli {
    param([string] $PackageRoot, [string] $Version)
    $cli = Join-Path $PackageRoot 'redlight.exe'
    $previousProfile = $env:REDLIGHT_PROFILE_DIR
    $previousPath = $env:Path
    try {
        $env:REDLIGHT_PROFILE_DIR = Join-Path $buildRoot ("cli-profile-" + [Guid]::NewGuid().ToString('N'))
        $env:Path = "$env:SystemRoot/System32;$env:SystemRoot"
        $actualVersion = (Invoke-Checked $cli @('--version') | Out-String).Trim()
        $assemblyVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $PackageRoot 'redlight.dll')).ProductVersion
        $parts = $assemblyVersion -split '\+', 2
        if ($parts[0] -cne $Version) { throw "Expected package version $Version, got $assemblyVersion." }
        $expectedLabel = $Version
        if ($parts.Count -eq 2 -and $parts[1]) {
            $expectedLabel += ' (' + $parts[1].Substring(0, [Math]::Min(12, $parts[1].Length)) + ')'
        }
        if ($actualVersion -cne $expectedLabel) { throw "Expected CLI version $expectedLabel, got $actualVersion." }
        foreach ($command in @(@('status'), @('peek', 'on'), @('status'))) {
            $status = Invoke-Checked $cli ($command + '--json') | Out-String | ConvertFrom-Json -AsHashtable
            if ($status['running'] -isnot [bool] -or $status['running']) {
                throw "Expected an offline JSON status after '$($command -join ' ')'."
            }
        }
        $errorOutput = & $cli color 101 --json 2>&1
        $exitCode = $LASTEXITCODE
        $diagnostic = $errorOutput | Out-String | ConvertFrom-Json -AsHashtable
        if ($exitCode -ne 1 -or $diagnostic['v'] -ne 9 -or
            $diagnostic['ok'] -isnot [bool] -or $diagnostic['ok'] -or
            $diagnostic['error']['code'] -ne 'invalidInput') {
            throw "Expected a version 9 invalidInput diagnostic and exit code 1, got $exitCode. $errorOutput"
        }
        if (Test-Path -LiteralPath $env:REDLIGHT_PROFILE_DIR) {
            throw 'Passive CLI commands unexpectedly created a profile.'
        }
    } finally {
        $env:REDLIGHT_PROFILE_DIR = $previousProfile
        $env:Path = $previousPath
    }
}

function Test-PackagedAutomation {
    param([string] $PackageRoot, [string[]] $RuntimeFiles)
    $projectName = 'Redlight.Automation.Tests'
    $projectPath = Join-Path $repository "Windows/$projectName/$projectName.csproj"
    $artifacts = Join-Path $buildRoot $projectName
    $testDirectory = Join-Path $artifacts 'app'
    $options = @('publish', $projectPath, '-c', 'Release', '--artifacts-path', $artifacts, '-o', $testDirectory)
    if ($NuGetSource) { $options += @('--source', $NuGetSource, '-p:NuGetAudit=false') }
    Invoke-Checked $dotnetExecutable $options
    foreach ($file in @('RedlightAutomation.dll') + $RuntimeFiles) {
        $destination = Join-Path $testDirectory $file
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
        Copy-Item -LiteralPath (Join-Path $PackageRoot $file) -Destination $destination
    }

    $previousPath = $env:Path
    try {
        $env:Path = "$env:SystemRoot/System32;$env:SystemRoot"
        Invoke-Checked $dotnetExecutable @((Join-Path $testDirectory "$projectName.dll"))
    } finally {
        $env:Path = $previousPath
    }
}

function Test-DisplayInventoryArchitecture {
    $displayLab = Join-Path $buildRoot 'DisplayLab/Release/redlight-display-lab.exe'
    $json = & $displayLab list --json
    $status = $LASTEXITCODE
    $inventory = $json | ConvertFrom-Json -AsHashtable

    # Display configuration queries require a session with access to a WDDM desktop.
    # A successful inventory can have zero outputs and still contain architecture data.
    if ($status -eq 3 -and $inventory['systemCode'] -in @(5, 50) -and
        $inventory['error'] -match '^(GetDisplayConfigBufferSizes|QueryDisplayConfig):') {
        $message = 'Display inventory architecture check skipped because the desktop query is unavailable.'
        Write-Host "$message $($inventory['error'])"
        if ($env:GITHUB_STEP_SUMMARY) {
            Add-Content $env:GITHUB_STEP_SUMMARY '| Display inventory architecture | skipped (desktop unavailable) | — |'
        }
        return
    }
    if ($status -ne 0 -or $inventory['schemaVersion'] -ne 1 -or $inventory['command'] -ne 'list') {
        throw "Display inventory failed with status $status. $json"
    }

    $system = $inventory['system']
    if (-not $system -or $system['processArchitecture'] -ne $Architecture -or
        $system['nativeArchitecture'] -ne $Architecture) {
        throw "Display inventory should report $Architecture for both the process and the host. $json"
    }
    Write-Host "Display inventory reported native $Architecture for the process and the host."
    if ($env:GITHUB_STEP_SUMMARY) {
        Add-Content $env:GITHUB_STEP_SUMMARY '| Display inventory architecture | passed | — |'
    }
}

if (-not $IsWindows) { throw 'Run this script on Windows.' }
if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString() -ne $Architecture -or
    [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString() -ne $Architecture) {
    throw "Use native $Architecture PowerShell on a $Architecture Windows host."
}

$platform = if ($Architecture -eq 'arm64') { 'ARM64' } else { 'x64' }
$expectedMachine = if ($Architecture -eq 'arm64') { 0xaa64 } else { 0x8664 }
$swiftTriple = if ($Architecture -eq 'arm64') { 'aarch64-unknown-windows-msvc' } else { 'x86_64-unknown-windows-msvc' }
$repository = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if (-not $BuildDirectory) {
    $BuildDirectory = Join-Path $repository ".build/windows-validation/$Architecture"
}
$buildRoot = (New-Item -ItemType Directory -Force -Path $BuildDirectory).FullName

$os = Get-CimInstance Win32_OperatingSystem
$windowsVersionKey = Get-Item -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
try { $featureVersion = $windowsVersionKey.GetValue('DisplayVersion', $null) }
finally { $windowsVersionKey.Dispose() }
$hostDescription = "$($os.Caption) $featureVersion (build $($os.BuildNumber), $Architecture)"
Write-Host $hostDescription
if ($env:GITHUB_STEP_SUMMARY) {
    @(
        "### Windows validation on $hostDescription"
        ''
        'Hosted results cover build and noninteractive smoke checks. Physical display behavior and interactive WinUI startup require separate client testing.'
        ''
        '| Check | Result | Wall time (s) |'
        '| --- | --- | ---: |'
    ) | Add-Content $env:GITHUB_STEP_SUMMARY
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$cppComponent = if ($Architecture -eq 'arm64') {
    'Microsoft.VisualStudio.Component.VC.Tools.ARM64'
} else {
    'Microsoft.VisualStudio.Component.VC.Tools.x86.x64'
}
$visualStudio = Invoke-Checked $vswhere @('-latest', '-products', '*', '-requires', $cppComponent, '-format', 'json') |
    Out-String | ConvertFrom-Json | Select-Object -First 1
if (-not $visualStudio) { throw "Visual Studio with $cppComponent is required." }
$vsPath = $visualStudio.installationPath
$vsMajor = ([version] $visualStudio.installationVersion).Major

$sdkVersion = '10.0.26100.0'
$kits = Get-ItemPropertyValue 'HKLM:\SOFTWARE\Microsoft\Windows Kits\Installed Roots' KitsRoot10
foreach ($sdkFile in @("Include/$sdkVersion/um/windows.h", "Lib/$sdkVersion/um/$Architecture/kernel32.lib")) {
    if (-not (Test-Path (Join-Path $kits $sdkFile) -PathType Leaf)) {
        throw "Install the Windows SDK $sdkVersion component for $Architecture. Missing $sdkFile."
    }
}

$vsDevCmd = Join-Path $vsPath 'Common7/Tools/VsDevCmd.bat'
# Some versions of Launch-VsDevShell.ps1 reject ARM64 as a host architecture.
$devEnvironment = Invoke-Checked $env:ComSpec @('/d', '/c',
    ('call "{0}" -no_logo -arch={1} -host_arch={1} -winsdk={2} && set' -f $vsDevCmd, $Architecture, $sdkVersion))
foreach ($line in $devEnvironment) {
    if ($line -match '^([A-Za-z_][A-Za-z0-9_()]*)=(.*)$') {
        [Environment]::SetEnvironmentVariable($Matches[1], $Matches[2])
    }
}
$targetArchitecture = $env:VSCMD_ARG_TGT_ARCH
if ($targetArchitecture -eq 'amd64') { $targetArchitecture = 'x64' }
if ($targetArchitecture -ne $Architecture) {
    throw "Visual Studio did not configure the $Architecture C++ toolset."
}

Invoke-Checked cmake @('--version')
$cmakeCapabilities = Invoke-Checked cmake @('-E', 'capabilities') | Out-String | ConvertFrom-Json
$generator = $cmakeCapabilities.generators.name | Where-Object { $_ -like "Visual Studio $vsMajor *" } | Select-Object -First 1
if (-not $generator) { throw "Install CMake with Visual Studio $vsMajor generator support." }

Assert-NativeExecutable (Get-Command swift -CommandType Application | Select-Object -First 1).Source
$swiftVersion = Invoke-Checked swift @('--version') | Out-String
Write-Host $swiftVersion.Trim()
if ($swiftVersion -notmatch [regex]::Escape($swiftTriple)) {
    throw "Swift must target $swiftTriple."
}
if ($SwiftRuntimeDirectory) {
    $SwiftRuntimeDirectory = (Resolve-Path -LiteralPath $SwiftRuntimeDirectory).Path
    $env:Path = "$SwiftRuntimeDirectory;$env:Path"
}

$dotnetExecutable = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
Assert-NativeExecutable $dotnetExecutable
Push-Location $repository
try {
    $dotnetVersion = (Invoke-Checked $dotnetExecutable @('--version') | Out-String).Trim()
    Write-Host ".NET SDK $dotnetVersion"

    Invoke-Timed 'Portable Swift tests' {
        Invoke-Checked swift @('test', '--package-path', 'Packages/RedlightCore',
            '--parallel', '--scratch-path', (Join-Path $buildRoot 'Swift'))
    }

    $probeResult = Invoke-Timed 'Swift and C native toolchain probe' {
        $probe = Join-Path $repository 'Windows/ToolchainProbe/Invoke-ToolchainProbe.ps1'
        $probeOptions = @(
            '-NoProfile', '-NonInteractive', '-File', $probe, '-Architecture', $Architecture,
            '-BuildDirectory', (Join-Path $buildRoot 'ToolchainProbe'))
        if ($SwiftRuntimeDirectory) { $probeOptions += @('-RuntimeDirectory', $SwiftRuntimeDirectory) }
        $probeJson = Invoke-Checked (Join-Path $PSHOME 'pwsh.exe') $probeOptions | Out-String
        Set-Content -LiteralPath (Join-Path $buildRoot 'toolchain-probe.json') -Value $probeJson
        $probeJson | ConvertFrom-Json -AsHashtable
    }
    $SwiftRuntimeDirectory = $probeResult['runtime']['sourceDirectory']

    Test-NativeLab 'DisplayLab' @('redlight-display-lab', 'display_lab_probe_tests') '^display_lab_probe_tests$'
    Test-DisplayInventoryArchitecture
    Test-NativeLab 'OverlayLab' @('redlight-overlay-lab', 'overlay-math-tests') '^overlay-(math|prediction)$'
    Test-NativeLab 'MatrixLab' @('redlight-matrix-lab', 'matrix-policy-tests') '^matrix-policy$'
    Test-NativeLab 'Redlight.Gpu' @('redlight-gpu-tests', 'redlight-capture-probe') '^shader-warp$'

    Test-ManagedProject 'Colorimetry and shared fixtures' 'Redlight.Colorimetry.Tests'
    Test-ManagedProject 'MHC2 ICC profile fixtures' 'MhcLab.Tests'
    Test-ManagedProject 'Gamma ownership and Mac fixtures' 'Redlight.GammaTests'
    Test-ManagedProject 'Product tint and desktop matrix policy' 'Redlight.Output.Tests'
    Test-ManagedProject 'Engine state, rules and persistence' 'Redlight.Engine.Tests'
    Test-ManagedProject 'CLI and command protocol' 'Redlight.IpcTests'
    Test-ManagedProject 'Ember slider gestures and keyboard limits' 'RedlightShell.Tests'
    Test-ManagedProject 'Shortcut and presentation policy' 'Redlight.Services.Tests'
    Test-ManagedProject 'Update policy' 'Redlight.UpdateTests'

    $automationOutput = Join-Path $buildRoot 'Automation'
    Invoke-Timed 'Crash symbol identity mismatch regression' {
        & (Join-Path $PSScriptRoot 'tests/test-package-symbols.ps1') -TestDirectory $buildRoot -Dotnet $dotnetExecutable
    }
    Invoke-Timed 'Production Swift automation build and policy tests' {
        $automationOptions = @{ Architecture = $Architecture; OutputDirectory = $automationOutput; Test = $true }
        if ($IncludeSymbols) { $automationOptions.IncludeSymbols = $true }
        & (Join-Path $PSScriptRoot 'build-automation.ps1') @automationOptions
        Assert-NativeExecutable (Join-Path $automationOutput 'RedlightAutomation.dll')
    }

    $productOutput = Join-Path $buildRoot "Product/$([Guid]::NewGuid().ToString('N'))"
    $version = (Get-Content -LiteralPath (Join-Path $repository 'VERSION') -Raw).Trim()
    $packageName = "Redlight-$version-win-$Architecture"
    $archive = Join-Path $productOutput "$packageName.zip"
    $symbolArchive = Join-Path $productOutput "$packageName-symbols.zip"
    Invoke-Timed 'Publish native WinUI, host, CLI and runtime package' {
        $packageOptions = @{
            Architecture = $Architecture
            OutputDirectory = $productOutput
            AutomationLibrary = Join-Path $automationOutput 'RedlightAutomation.dll'
            SwiftRuntimeDirectory = $SwiftRuntimeDirectory
            Dotnet = $dotnetExecutable
        }
        if ($NuGetSource) { $packageOptions.NuGetSource = $NuGetSource }
        if ($IncludeSymbols) { $packageOptions.IncludeSymbols = $true }
        & (Join-Path $PSScriptRoot 'package-redlight.ps1') @packageOptions
        $digest = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
        $checksum = (Get-Content -LiteralPath "$archive.sha256" -Raw).Trim()
        if ($checksum -cne "$digest  $(Split-Path -Leaf $archive)") {
            throw "Checksum mismatch for $archive."
        }
    }
    $extracted = Join-Path $buildRoot ("ExtractedProduct-" + [Guid]::NewGuid().ToString('N'))
    try {
        Invoke-Timed 'Extract published ZIP for runtime validation' {
            [IO.Compression.ZipFile]::ExtractToDirectory($archive, $extracted)
        }
        $packageRoot = Join-Path $extracted $packageName
        Invoke-Timed 'Verify package and symbol archive contents' {
            if (Get-ChildItem -LiteralPath $packageRoot -File -Recurse -Filter '*.pdb') {
                throw 'The product ZIP contains a PDB.'
            }
            if ($IncludeSymbols) {
                $symbolRoot = Join-Path $extracted 'symbols'
                [IO.Compression.ZipFile]::ExtractToDirectory($symbolArchive, $symbolRoot)
                $manifest = Get-Content -LiteralPath (Join-Path $symbolRoot 'symbols.json') -Raw | ConvertFrom-Json
                $digest = (Get-FileHash -LiteralPath $archive).Hash.ToLowerInvariant()
                if ($manifest.productArchiveSha256 -cne $digest -or $manifest.architecture -cne $Architecture) {
                    throw 'The symbol manifest names a different product build.'
                }
                $expected = @(Get-ChildItem -LiteralPath $packageRoot -File -Recurse -Filter 'Redlight*.dll')
                if ($manifest.modules.Count -ne $expected.Count) {
                    throw 'The symbol manifest does not cover every product DLL.'
                }
                foreach ($entry in $manifest.modules) {
                    $module = Join-Path $packageRoot $entry.module
                    $pdb = Join-Path $symbolRoot $entry.pdb
                    if ((Get-FileHash -LiteralPath $module).Hash.ToLowerInvariant() -cne $entry.moduleSha256 -or
                        (Get-FileHash -LiteralPath $pdb).Hash.ToLowerInvariant() -cne $entry.pdbSha256 -or
                        [PackageSymbols]::Match($module, $pdb, ($entry.pdbFormat -eq 'native')) -cne $entry.pdbId) {
                        throw "The symbol manifest does not match $($entry.module)."
                    }
                }
            }
        }
        Invoke-Timed 'Packaged CLI offline JSON contract' {
            Test-PackagedCli $packageRoot $version
        }
        Invoke-Timed 'Packaged Swift runtime and managed automation ABI' {
            $report = Get-Content -LiteralPath (Join-Path $productOutput "$packageName-inventory.json") -Raw |
                ConvertFrom-Json
            $runtimeFiles = @($report.payload | Where-Object swiftRuntime | ForEach-Object path)
            $missing = @($probeResult['runtime']['loadedAppLocalRuntimeFiles'] | ForEach-Object { $_['name'] } |
                Where-Object { $_ -notin $runtimeFiles })
            if ($missing.Count) { throw "Missing Swift DLLs used by the toolchain probe: $($missing -join ', ')." }
            Test-PackagedAutomation $packageRoot $runtimeFiles
        }
    } finally {
        if (Test-Path -LiteralPath $extracted) { Remove-Item -LiteralPath $extracted -Recurse -Force }
    }
    $size = (Get-Item -LiteralPath $archive).Length
    Write-Host "Product archive size: $size bytes."
    if ($env:GITHUB_STEP_SUMMARY) {
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY "`nProduct archive size: $size bytes."
    }
    if ($env:GITHUB_OUTPUT) {
        Add-Content -LiteralPath $env:GITHUB_OUTPUT "product-directory=$productOutput"
        Add-Content -LiteralPath $env:GITHUB_OUTPUT "product-archive=$archive"
        Add-Content -LiteralPath $env:GITHUB_OUTPUT "automation-library=$(Join-Path $automationOutput 'RedlightAutomation.dll')"
        Add-Content -LiteralPath $env:GITHUB_OUTPUT "swift-runtime=$SwiftRuntimeDirectory"
        if ($IncludeSymbols) { Add-Content -LiteralPath $env:GITHUB_OUTPUT "symbol-archive=$symbolArchive" }
    }
} finally {
    Pop-Location
}
