#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64')]
    [string] $Architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant(),
    [ValidateRange(1, 100)]
    [int] $Samples = 5,
    [string] $BuildDirectory = (Join-Path $PSScriptRoot '../../.build/windows-toolchain-probe')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-Captured {
    param([string] $Program, [string[]] $Arguments)
    $start = [System.Diagnostics.ProcessStartInfo]::new($Program)
    $start.WorkingDirectory = $buildPath
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $Arguments) {
        $start.ArgumentList.Add($argument)
    }

    $timer = [System.Diagnostics.Stopwatch]::StartNew()
    $process = [System.Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $timer.Stop()
        [pscustomobject]@{
            ExitCode = $process.ExitCode
            Output = $stdout.GetAwaiter().GetResult().Trim()
            ErrorOutput = $stderr.GetAwaiter().GetResult().Trim()
            ElapsedMilliseconds = [Math]::Round($timer.Elapsed.TotalMilliseconds, 3)
        }
    } finally {
        $process.Dispose()
    }
}

function Invoke-Compiler {
    param([string] $Program, [string[]] $Arguments)
    $result = Invoke-Captured $Program $Arguments
    if ($result.ExitCode -ne 0) {
        throw "Compiler command failed ($($result.ExitCode)): $Program $Arguments`n$($result.Output)`n$($result.ErrorOutput)"
    }
    return $result
}

function Get-PeMachine {
    param([string] $Path)
    $reader = [System.IO.BinaryReader]::new([System.IO.File]::OpenRead($Path))
    try {
        if ($reader.ReadUInt16() -ne 0x5A4D) { throw "Missing MZ header in $Path" }
        $reader.BaseStream.Position = 0x3C
        $peOffset = $reader.ReadUInt32()
        $reader.BaseStream.Position = $peOffset
        if ($reader.ReadUInt32() -ne 0x4550) { throw "Missing PE signature in $Path" }
        return $reader.ReadUInt16()
    } finally {
        $reader.Dispose()
    }
}

function Assert-Probe {
    param(
        [string[]] $Arguments = @(),
        [int] $ExitCode = 0,
        [string] $Stage = 'query'
    )
    $invocation = Invoke-Captured $probePath $Arguments
    try {
        $status = ConvertFrom-Json -InputObject $invocation.Output -AsHashtable
    } catch {
        throw "Probe emitted invalid JSON ($($invocation.ExitCode)): $($invocation.Output)`n$($invocation.ErrorOutput)"
    }
    if ($invocation.ExitCode -ne $ExitCode -or $status.ok -ne ($ExitCode -eq 0) -or $status.stage -ne $Stage -or $invocation.ErrorOutput) {
        throw "Unexpected probe result ($($invocation.ExitCode)): $($invocation.Output)`n$($invocation.ErrorOutput)"
    }
    [pscustomobject]@{ Status = $status; ElapsedMilliseconds = $invocation.ElapsedMilliseconds }
}

if (!$IsWindows) { throw 'The toolchain probe requires Windows.' }
$hostArchitecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
if ($hostArchitecture -ne $Architecture.ToLowerInvariant()) {
    throw "Native verification requires $Architecture Windows. This host reports $hostArchitecture."
}
$developerTarget = $env:VSCMD_ARG_TGT_ARCH
if ($developerTarget -eq 'amd64') { $developerTarget = 'x64' }
if ($developerTarget -and $developerTarget -ne $Architecture) {
    throw "The MSVC developer shell targets $developerTarget. Open a shell targeting $Architecture."
}
if ($Architecture -eq 'x64') {
    $expectedMachine = 0x8664
    $swiftTarget = 'x86_64-unknown-windows-msvc'
} else {
    $expectedMachine = 0xAA64
    $swiftTarget = 'aarch64-unknown-windows-msvc'
}

$cl = (Get-Command cl.exe -CommandType Application | Select-Object -First 1).Source
$swift = (Get-Command swiftc.exe -CommandType Application | Select-Object -First 1).Source
$buildRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($BuildDirectory)
$buildPath = Join-Path $buildRoot "$Architecture-$([Guid]::NewGuid().ToString('N'))"
$null = New-Item -ItemType Directory -Path $buildPath -Force
$probePath = Join-Path $buildPath 'Probe.exe'
$dllPath = Join-Path $buildPath 'RedlightProbe.dll'
$moduleCache = Join-Path $buildPath 'module-cache'
$swiftVersion = (Invoke-Compiler $swift @('--version')).Output
$null = Invoke-Compiler $cl @('/nologo', '/W4', '/WX', '/O2', '/MT', '/LD', (Join-Path $PSScriptRoot 'Probe.c'), '/link', "/OUT:$dllPath", 'Kernel32.lib')
$null = Invoke-Compiler $swift @('-O', '-target', $swiftTarget, '-module-cache-path', $moduleCache, (Join-Path $PSScriptRoot 'Probe.swift'), '-lKernel32', '-o', $probePath)

$exeMachine = Get-PeMachine $probePath
$dllMachine = Get-PeMachine $dllPath
if ($exeMachine -ne $expectedMachine -or $dllMachine -ne $expectedMachine) {
    throw "PE machine mismatch. Expected $expectedMachine, executable $exeMachine, DLL $dllMachine."
}

$measurements = @(
    for ($index = 0; $index -lt $Samples; $index++) {
        $success = Assert-Probe
        $status = $success.Status
        if ($status.abiVersion -ne 1 -or $status.abiStatus -ne 0 -or $status.win32Error -ne 0 -or
            $status.processMachine -ne 0 -or $status.nativeMachine -ne $expectedMachine -or
            $status.effectiveProcessMachine -ne $expectedMachine) {
            throw "Unexpected architecture or ABI result: $(ConvertTo-Json -Compress $status)"
        }
        $success.ElapsedMilliseconds
    }
)

$invalid = (Assert-Probe -Arguments @('--abi-version', 'invalid') -ExitCode 1 -Stage 'arguments').Status
$missing = (Assert-Probe -Arguments @('--dll', (Join-Path $buildPath 'missing.dll')) -ExitCode 2 -Stage 'load').Status
$wrongSymbol = (Assert-Probe -Arguments @('--dll', (Join-Path $env:SystemRoot 'System32/kernel32.dll')) -ExitCode 3 -Stage 'symbol').Status
$wrongAbi = (Assert-Probe -Arguments @('--abi-version', '2', '--dll', $dllPath) -ExitCode 4 -Stage 'query').Status
if ($missing.win32Error -ne 126 -or $wrongSymbol.win32Error -ne 127 -or
    $wrongAbi.abiVersion -ne 2 -or $wrongAbi.abiStatus -ne 2 -or $wrongAbi.win32Error -ne 0 -or
    $wrongAbi.processMachine -ne 0 -or $wrongAbi.nativeMachine -ne 0 -or
    $wrongAbi.effectiveProcessMachine -ne 0) {
    throw 'Unexpected error code or ABI failure outputs.'
}

[ordered]@{
    ok = $true
    hostOS = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
    architecture = $hostArchitecture
    swiftVersion = $swiftVersion
    swiftTarget = $swiftTarget
    buildDirectory = $buildPath
    executablePEMachine = $exeMachine
    dllPEMachine = $dllMachine
    success = $status
    failures = [ordered]@{
        arguments = $invalid
        missingDLL = $missing
        missingExport = $wrongSymbol
        unsupportedABI = $wrongAbi
    }
    freshProcessMilliseconds = $measurements
} | ConvertTo-Json -Depth 6
