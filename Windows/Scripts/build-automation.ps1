#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $OutputDirectory,
    [ValidateSet('arm64', 'x64')][string] $Architecture = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToLowerInvariant(),
    [switch] $Test,
    [switch] $IncludeSymbols
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$source = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).ProviderPath
$automation = Join-Path $source 'Windows/SwiftAutomation'
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$null = [IO.Directory]::CreateDirectory($output)

$sources = @(Get-Content -LiteralPath (Join-Path $automation 'policy-sources.json') -Raw | ConvertFrom-Json)
$policy = @($sources | ForEach-Object { Join-Path $source $_ })
$adapter = Join-Path $automation 'Sources/RedlightAutomation/WindowsAutomation.swift'

# Mac callers import RedlightPortable, while these sources share a module on Windows.
# Apply the same import boundary to the manifest and to portable sources it may not list.
$portable = @(Get-ChildItem -LiteralPath (Join-Path $source 'Packages/RedlightCore/Sources') -Recurse -File -Filter '*.swift' |
    ForEach-Object FullName)
$imports = '(?m)(?:^|;)\s*(?:(?:@\w+(?:\([^\r\n]*?\))?|(?:public|package|internal|fileprivate|private))\s+)*import\s+(?:(?:typealias|struct|class|enum|protocol|let|var|func)\s+)?(?<module>\w+)'
foreach ($file in ($portable + $policy | Sort-Object -Unique)) {
    foreach ($match in [regex]::Matches([IO.File]::ReadAllText($file), $imports)) {
        $module = $match.Groups['module'].Value
        if ($module -cnotin @('Foundation', 'RedlightPortable')) {
            throw "Swift policy source '$file' imports '$module'. Keep platform frameworks in platform adapters."
        }
    }
}

if ($IsWindows) {
    $target = if ($Architecture -eq 'arm64') { 'aarch64-unknown-windows-msvc' } else { 'x86_64-unknown-windows-msvc' }
    $developerTarget = $env:VSCMD_ARG_TGT_ARCH
    if ($developerTarget -eq 'amd64') { $developerTarget = 'x64' }
    if ($developerTarget -and $developerTarget -ne $Architecture) {
        throw "MSVC targets $developerTarget. Configure MSVC for $Architecture."
    }
    $dll = Join-Path $output 'RedlightAutomation.dll'
    $exports = @(
        'redlight_automation_abi_version', 'redlight_automation_create',
        'redlight_automation_destroy', 'redlight_automation_call', 'redlight_automation_free'
    )
    $linkExports = foreach ($entry in $exports) { '-Xlinker'; "/EXPORT:$entry" }
    $moduleCache = Join-Path $output 'module-cache'
    $compilerOptions = @('-swift-version', '6', '-D', 'REDLIGHT_AUTOMATION', '-emit-library',
        '-module-name', 'RedlightAutomation', '-O', '-target', $target, '-use-ld=lld',
        '-module-cache-path', $moduleCache)
    if ($IncludeSymbols) {
        $pdb = Join-Path $output 'RedlightAutomation.pdb'
        $compilerOptions += @('-g', '-debug-info-format=codeview', '-Xlinker', '/DEBUG:FULL',
            '-Xlinker', "/PDB:$pdb", '-Xlinker', '/PDBALTPATH:%_PDB%')
    }
    swiftc @compilerOptions @linkExports @policy $adapter -o $dll
    if ($IncludeSymbols -and !(Test-Path -LiteralPath $pdb -PathType Leaf)) {
        throw "The Swift linker did not produce $pdb."
    }
    $exportTable = dumpbin.exe /exports $dll
    foreach ($entry in $exports) {
        if (!($exportTable | Select-String -SimpleMatch $entry)) {
            throw "Missing $entry in $dll"
        }
    }
    Get-Item -LiteralPath $dll
} else {
    if ($IncludeSymbols) { throw 'Swift automation PDBs require a native Windows build.' }
    $Test = $true
}

if ($Test) {
    $testSource = Join-Path $output 'package'
    $testTarget = Join-Path $testSource 'Sources/RedlightAutomation'
    $testTests = Join-Path $testSource 'Tests/RedlightAutomationTests'
    $null = [IO.Directory]::CreateDirectory($testTarget)
    $null = [IO.Directory]::CreateDirectory($testTests)
    Copy-Item -LiteralPath (Join-Path $automation 'Package.swift') -Destination $testSource
    Copy-Item -LiteralPath ($policy + $adapter) -Destination $testTarget
    Copy-Item -LiteralPath (Join-Path $automation 'Tests/RedlightAutomationTests/WindowsAutomationTests.swift') -Destination $testTests
    $swiftArguments = if ($IsWindows) { @('-Xswiftc', '-use-ld=lld') } else { @() }
    swift test --package-path $testSource --scratch-path (Join-Path $output 'test-build') @swiftArguments
}
