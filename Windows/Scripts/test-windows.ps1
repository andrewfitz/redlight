#Requires -Version 7.0
<#
.SYNOPSIS
    Builds and exercises the noninteractive Windows validation for the native host.
.DESCRIPTION
    Install native Swift, the .NET 10 SDK, CMake 3.27 or newer, and Visual Studio
    2022 or newer with the host C++ toolset and the Windows 11 10.0.26100.0 SDK.
    The script runs CPU tests and inspects built binaries. Use the elapsed times
    to compare repeated build and test runs on the same machine.
.EXAMPLE
    ./Windows/Scripts/test-windows.ps1 -Architecture arm64 -BuildDirectory D:/redlight-validation
#>
[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64')]
    [string] $Architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant(),
    [string] $BuildDirectory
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
$featureVersion = Get-ItemPropertyValue 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' DisplayVersion -ErrorAction SilentlyContinue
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
Assert-NativeExecutable (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
$dotnetVersion = (Invoke-Checked dotnet @('--version') | Out-String).Trim()
Write-Host ".NET SDK $dotnetVersion"
if ($dotnetVersion -notmatch '^10\.') { throw 'Select a .NET 10 SDK on PATH.' }

Push-Location $repository
try {
    Invoke-Timed 'Portable Swift tests' {
        Invoke-Checked swift @('test', '--package-path', 'Packages/RedlightCore',
            '--parallel', '--scratch-path', (Join-Path $buildRoot 'Swift'))
    }

    Invoke-Timed 'Swift and C native toolchain probe' {
        $probe = Join-Path $repository 'Windows/ToolchainProbe/Invoke-ToolchainProbe.ps1'
        Invoke-Checked (Join-Path $PSHOME 'pwsh.exe') @(
            '-NoProfile', '-NonInteractive', '-File', $probe, '-Architecture', $Architecture,
            '-BuildDirectory', (Join-Path $buildRoot 'ToolchainProbe'))
    }

    Test-NativeLab 'DisplayLab' @('redlight-display-lab', 'display_lab_probe_tests') '^display_lab_probe_tests$'
    Test-DisplayInventoryArchitecture
    Test-NativeLab 'OverlayLab' @('redlight-overlay-lab', 'overlay-math-tests') '^overlay-(math|prediction)$'
    Test-NativeLab 'MatrixLab' @('redlight-matrix-lab', 'matrix-policy-tests') '^matrix-policy$'

    Invoke-Timed 'WinUI shell publish' {
        $shellBuild = Join-Path $buildRoot 'RedlightShell'
        $publishPath = Join-Path $shellBuild 'publish'
        Invoke-Checked dotnet @('publish', 'Windows/RedlightShell/RedlightShell.csproj', '-c', 'Release',
            "-p:Platform=$platform", '-r', "win-$Architecture", '-o', $publishPath,
            "-p:BaseIntermediateOutputPath=$shellBuild/obj/", "-p:BaseOutputPath=$shellBuild/bin/")
        Assert-NativeExecutable (Join-Path $publishPath 'RedlightShell.exe')
    }
} finally {
    Pop-Location
}
