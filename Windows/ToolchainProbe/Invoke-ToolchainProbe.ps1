#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64')]
    [string] $Architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant(),
    [ValidateRange(1, 100)]
    [int] $Samples = 5,
    [string] $BuildDirectory = (Join-Path $PSScriptRoot '../../.build/windows-toolchain-probe'),
    [string] $RuntimeDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Invoke-Captured {
    param(
        [string] $Program,
        [string[]] $Arguments,
        [string] $SearchPath,
        [switch] $AuditModules
    )
    $start = [System.Diagnostics.ProcessStartInfo]::new($Program)
    $start.WorkingDirectory = Split-Path -Parent $Program
    $start.UseShellExecute = $false
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.RedirectStandardInput = $AuditModules
    if ($SearchPath) {
        $start.Environment['PATH'] = $SearchPath
    } else {
        $start.WorkingDirectory = $buildPath
    }
    foreach ($argument in $Arguments) {
        $start.ArgumentList.Add($argument)
    }

    $timer = [System.Diagnostics.Stopwatch]::StartNew()
    $process = [System.Diagnostics.Process]::Start($start)
    try {
        $stderr = $process.StandardError.ReadToEndAsync()
        $firstLine = ''
        $modulePaths = @()
        if ($AuditModules) {
            $firstLine = $process.StandardOutput.ReadLineAsync().WaitAsync(
                [TimeSpan]::FromSeconds(60)
            ).GetAwaiter().GetResult()
            if ($firstLine -and !$process.HasExited) {
                $modulePaths = @($process.Modules | ForEach-Object FileName)
            }
            $process.StandardInput.Close()
        }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        if (!$process.WaitForExit(120000)) {
            throw "Process timed out: $Program"
        }
        $timer.Stop()
        [pscustomobject]@{
            ExitCode = $process.ExitCode
            Output = ($firstLine + "`n" + $stdout.GetAwaiter().GetResult()).Trim()
            ErrorOutput = $stderr.GetAwaiter().GetResult().Trim()
            ElapsedMilliseconds = [Math]::Round($timer.Elapsed.TotalMilliseconds, 3)
            ModulePaths = $modulePaths
        }
    } finally {
        if (!$process.HasExited) {
            $process.Kill()
            $process.WaitForExit()
        }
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
        [string] $Stage = 'query',
        [switch] $AuditModules
    )
    $invocation = Invoke-Captured $probePath $Arguments -SearchPath $systemPath -AuditModules:$AuditModules
    try {
        $status = ConvertFrom-Json -InputObject $invocation.Output -AsHashtable
    } catch {
        throw "Probe emitted invalid JSON ($($invocation.ExitCode)): $($invocation.Output)`n$($invocation.ErrorOutput)"
    }
    if ($invocation.ExitCode -ne $ExitCode -or $status.ok -ne ($ExitCode -eq 0) -or $status.stage -ne $Stage -or $invocation.ErrorOutput) {
        throw "Unexpected probe result ($($invocation.ExitCode)): $($invocation.Output)`n$($invocation.ErrorOutput)"
    }
    [pscustomobject]@{
        Status = $status
        ElapsedMilliseconds = $invocation.ElapsedMilliseconds
        ModulePaths = $invocation.ModulePaths
    }
}

function Find-SwiftRuntime {
    param([string] $Compiler, [string] $VersionOutput)
    $version = [regex]::Match($VersionOutput, '(?i)Swift version (\d+\.\d+(?:\.\d+)?)')
    if ($version.Success) {
        $directory = (Get-Item -LiteralPath $Compiler).Directory
        while ($directory) {
            $candidate = Join-Path $directory.FullName "Runtimes/$($version.Groups[1].Value)/usr/bin"
            if (Test-Path -LiteralPath (Join-Path $candidate 'swiftCore.dll') -PathType Leaf) {
                return $candidate
            }
            $directory = $directory.Parent
        }
    }
    throw 'Could not find the matching installed Swift runtime. Pass -RuntimeDirectory with the versioned Runtimes/<version>/usr/bin path.'
}

function Get-FileManifest {
    param([string] $Directory)
    Get-ChildItem -LiteralPath $Directory -Recurse -File -Force | Sort-Object FullName | ForEach-Object {
        [pscustomobject][ordered]@{
            name = [IO.Path]::GetRelativePath($Directory, $_.FullName)
            bytes = $_.Length
            sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
        }
    }
}

if (!$IsWindows) { throw 'The toolchain probe requires Windows.' }
$hostArchitecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString().ToLowerInvariant()
if ($hostArchitecture -ne $Architecture.ToLowerInvariant()) {
    throw "Native verification requires $Architecture Windows. This host reports $hostArchitecture."
}
if ([System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString() -ne $Architecture) {
    throw "Use native $Architecture PowerShell to inspect loaded modules."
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
$compiledProbe = Join-Path $buildPath 'Probe.exe'
$compiledDLL = Join-Path $buildPath 'RedlightProbe.dll'
$moduleCache = Join-Path $buildPath 'module-cache'
$swiftVersion = (Invoke-Compiler $swift @('--version')).Output
$null = Invoke-Compiler $cl @('/nologo', '/W4', '/WX', '/O2', '/MT', '/LD', (Join-Path $PSScriptRoot 'Probe.c'), '/link', "/OUT:$compiledDLL", 'Kernel32.lib')
# Use the Swift toolchain's native linker. The default MSVC discovery may
# select an x86 linker, which redirects SDK paths inside System32.
$null = Invoke-Compiler $swift @('-O', '-target', $swiftTarget, '-use-ld=lld', '-module-cache-path', $moduleCache, (Join-Path $PSScriptRoot 'Probe.swift'), '-lKernel32', '-o', $compiledProbe)

$exeMachine = Get-PeMachine $compiledProbe
$dllMachine = Get-PeMachine $compiledDLL
if ($exeMachine -ne $expectedMachine -or $dllMachine -ne $expectedMachine) {
    throw "PE machine mismatch. Expected $expectedMachine, executable $exeMachine, DLL $dllMachine."
}

$runtimeRoot = if ($RuntimeDirectory) {
    (Resolve-Path -LiteralPath $RuntimeDirectory).ProviderPath
} else {
    Find-SwiftRuntime $swift $swiftVersion
}
$coreMachine = Get-PeMachine (Join-Path $runtimeRoot 'swiftCore.dll')
if ($coreMachine -ne $expectedMachine) {
    throw "Swift runtime PE machine mismatch. Expected $expectedMachine, swiftCore.dll $coreMachine."
}
$installedRuntimeFiles = @(Get-FileManifest $runtimeRoot)
# The installed runtime also ships tools such as plutil.exe. Keep DLLs, data
# and notices in the package, and report the tools and build files separately.
$excludedExtensions = @('.exe', '.pdb', '.lib', '.exp', '.obj')
$runtimeFiles = @($installedRuntimeFiles | Where-Object { [IO.Path]::GetExtension($_.name) -notin $excludedExtensions })
$excludedRuntimeFiles = @($installedRuntimeFiles | Where-Object { [IO.Path]::GetExtension($_.name) -in $excludedExtensions })
$appDirectory = Join-Path $buildPath 'app'
$null = New-Item -ItemType Directory -Path $appDirectory
foreach ($file in $runtimeFiles) {
    $destination = Join-Path $appDirectory $file.name
    $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
    Copy-Item -LiteralPath (Join-Path $runtimeRoot $file.name) -Destination $destination
}
$runtimeZip = Join-Path $buildPath 'swift-runtime.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($appDirectory, $runtimeZip, [IO.Compression.CompressionLevel]::Optimal, $false)
Copy-Item -LiteralPath $compiledProbe, $compiledDLL -Destination $appDirectory
$probePath = Join-Path $appDirectory 'Probe.exe'
$dllPath = Join-Path $appDirectory 'RedlightProbe.dll'
$systemPath = "$env:SystemRoot\System32;$env:SystemRoot"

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

$audit = Assert-Probe -Arguments @('--audit-runtime') -AuditModules
if ($audit.Status.localizedMonth -cne 'janvier' -or !$audit.ModulePaths) {
    throw 'Runtime audit failed to observe French date formatting and the live process modules.'
}
$windowsRoot = [IO.Path]::GetFullPath($env:SystemRoot).TrimEnd('\')
$windowsModuleDirectories = @($windowsRoot, (Join-Path $windowsRoot 'System32'), (Join-Path $windowsRoot 'System32/downlevel'))
$windowsSideBySide = (Join-Path $windowsRoot 'WinSxS') + '\'
$appPrefix = [IO.Path]::GetFullPath($appDirectory).TrimEnd('\') + '\'
$appModules = @($audit.ModulePaths | Where-Object { $_.StartsWith($appPrefix, [StringComparison]::OrdinalIgnoreCase) })
$systemModules = @($audit.ModulePaths | Where-Object {
    (Split-Path -Parent $_) -in $windowsModuleDirectories -or
    $_.StartsWith($windowsSideBySide, [StringComparison]::OrdinalIgnoreCase)
})
$unexpectedModules = @($audit.ModulePaths | Where-Object { $_ -notin $appModules -and $_ -notin $systemModules })
if ($unexpectedModules) {
    throw "Standalone probe loaded modules outside its folder and Windows: $unexpectedModules"
}
$loadedRuntimeNames = @($appModules | ForEach-Object { [IO.Path]::GetRelativePath($appDirectory, $_) })
$loadedRuntimeFiles = @($runtimeFiles | Where-Object { $_.name -in $loadedRuntimeNames })
if ('swiftCore.dll' -notin $loadedRuntimeNames -or !($loadedRuntimeFiles.name -match '^Foundation.*\.dll$')) {
    throw "Missing app-local Swift core or Foundation modules in audit: $loadedRuntimeNames"
}
$internationalizationFiles = @($runtimeFiles | Where-Object { $_.name -match '(?i)icu|FoundationInternationalization' })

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
    timingScope = 'Minimal app-local probe after staging, Process.Start through exit in a fresh process; Windows boot and filesystem cache uncontrolled'
    runtime = [ordered]@{
        sourceDirectory = $runtimeRoot
        appDirectory = $appDirectory
        method = 'App-local Swift runtime libraries and data from installed redistributable; child PATH limited to Windows'
        installedRuntimeBytes = [long](($installedRuntimeFiles | Measure-Object -Property bytes -Sum).Sum ?? 0)
        excludedRuntimeBytes = [long](($excludedRuntimeFiles | Measure-Object -Property bytes -Sum).Sum ?? 0)
        excludedRuntimeFiles = $excludedRuntimeFiles
        uncompressedBytes = [long](($runtimeFiles | Measure-Object -Property bytes -Sum).Sum ?? 0)
        zipBytes = (Get-Item -LiteralPath $runtimeZip).Length
        zipPath = $runtimeZip
        loadedAppLocalBytes = [long](($loadedRuntimeFiles | Measure-Object -Property bytes -Sum).Sum ?? 0)
        internationalizationPayloadBytes = [long](($internationalizationFiles | Measure-Object -Property bytes -Sum).Sum ?? 0)
        internationalizationPayloadFiles = $internationalizationFiles
        localizedMonth = $audit.Status.localizedMonth
        runtimeFiles = $runtimeFiles
        loadedAppLocalRuntimeFiles = $loadedRuntimeFiles
        loadedWindowsModules = @($systemModules | Sort-Object)
    }
} | ConvertTo-Json -Depth 8
