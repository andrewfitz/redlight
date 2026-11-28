#Requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$TestDirectory,
    [string]$Dotnet = 'dotnet'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not ('PackageSymbols' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot '../PackageSymbols.cs')
}

$testRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($TestDirectory)
$fixtures = Join-Path $testRoot ('symbol-fixtures-' + [Guid]::NewGuid().ToString('N'))
try {
    $project = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework><DebugType>portable</DebugType></PropertyGroup></Project>'
    foreach ($value in 1, 2) {
        $fixture = Join-Path $fixtures $value
        [void][IO.Directory]::CreateDirectory($fixture)
        $projectPath = Join-Path $fixture 'Redlight.Fixture.csproj'
        [IO.File]::WriteAllText($projectPath, $project)
        [IO.File]::WriteAllText((Join-Path $fixture 'Fixture.cs'), "public static class Fixture { public static int Value() => $value; }")
        & $Dotnet build $projectPath -c Release --nologo -o (Join-Path $fixture 'output')
        if ($LASTEXITCODE -ne 0) { throw "Building symbol fixture $value failed (exit $LASTEXITCODE)." }
    }

    $module = Join-Path $fixtures '1/output/Redlight.Fixture.dll'
    $matching = Join-Path $fixtures '1/output/Redlight.Fixture.pdb'
    $mismatched = Join-Path $fixtures '2/output/Redlight.Fixture.pdb'
    $id = [PackageSymbols]::Match($module, $matching, $false)
    if ($id -cnotmatch '^[0-9A-F]{40}$') { throw "Unexpected portable PDB ID: $id" }

    $rejected = $false
    try {
        [void][PackageSymbols]::Match($module, $mismatched, $false)
    } catch {
        if ($_.Exception.Message -notlike '*Portable PDB does not match*') { throw }
        $rejected = $true
    }
    if (!$rejected) { throw 'Accepted a same-named PDB from another build.' }
    Write-Host 'Accepted the matching portable PDB and rejected a same-named PDB from another build.'
} finally {
    if (Test-Path -LiteralPath $fixtures) { Remove-Item -LiteralPath $fixtures -Recurse -Force }
}
