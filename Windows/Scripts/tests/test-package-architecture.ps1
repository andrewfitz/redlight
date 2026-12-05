#Requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$TestDirectory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$packager = Join-Path $PSScriptRoot '../package-redlight.ps1'
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($packager, [ref]$null, [ref]$errors)
if ($errors) { throw $errors[0] }
foreach ($definition in $ast.FindAll({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and
        $node.Name -in 'Assert-PeMachine', 'Test-Arm64HybridRuntime'
}, $false)) {
    . ([scriptblock]::Create($definition.Extent.Text))
}

function New-PeFixture([string]$Path, [uint16]$Machine, [uint64]$HybridPointer) {
    $image = [byte[]]::new(1024)
    [BitConverter]::GetBytes([uint16]0x5a4d).CopyTo($image, 0)
    [BitConverter]::GetBytes([uint32]64).CopyTo($image, 60)
    [BitConverter]::GetBytes([uint32]0x4550).CopyTo($image, 64)
    [BitConverter]::GetBytes($Machine).CopyTo($image, 68)
    [BitConverter]::GetBytes([uint16]1).CopyTo($image, 70)
    [BitConverter]::GetBytes([uint16]240).CopyTo($image, 84)
    [BitConverter]::GetBytes([uint16]0x20b).CopyTo($image, 88)
    [BitConverter]::GetBytes([uint64]0x180000000).CopyTo($image, 112)
    [BitConverter]::GetBytes([uint32]0x2000).CopyTo($image, 144)
    [BitConverter]::GetBytes([uint32]0x200).CopyTo($image, 148)
    [BitConverter]::GetBytes([uint32]16).CopyTo($image, 196)
    [BitConverter]::GetBytes([uint32]0x1000).CopyTo($image, 280)
    [BitConverter]::GetBytes([uint32]208).CopyTo($image, 284)
    [Text.Encoding]::ASCII.GetBytes('.rdata').CopyTo($image, 328)
    [BitConverter]::GetBytes([uint32]0x200).CopyTo($image, 336)
    [BitConverter]::GetBytes([uint32]0x1000).CopyTo($image, 340)
    [BitConverter]::GetBytes([uint32]0x200).CopyTo($image, 344)
    [BitConverter]::GetBytes([uint32]0x200).CopyTo($image, 348)
    [BitConverter]::GetBytes([uint32]208).CopyTo($image, 512)
    [BitConverter]::GetBytes($HybridPointer).CopyTo($image, 712)
    [IO.File]::WriteAllBytes($Path, $image)
}

function Assert-Rejected([string]$Path, [switch]$SwiftRuntime) {
    try { Assert-PeMachine $Path -SwiftRuntime:$SwiftRuntime }
    catch {
        if ($_.Exception.Message -notlike 'Unexpected PE machine*') { throw }
        return
    }
    throw "Accepted an incompatible PE image: $Path"
}

$scratch = Join-Path $TestDirectory ('redlight-pe-architecture-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($scratch)
try {
    $runtime = Join-Path $scratch 'vcruntime140_1.dll'
    $app = Join-Path $scratch 'RedlightShell.exe'
    $Architecture = 'arm64'
    New-PeFixture $app 0xaa64 0
    Assert-PeMachine $app
    foreach ($machine in 0x8664, 0xa641) {
        New-PeFixture $runtime $machine 0x180001100
        Assert-PeMachine $runtime -SwiftRuntime
        Assert-Rejected $runtime
        Copy-Item -LiteralPath $runtime -Destination $app -Force
        Assert-Rejected $app -SwiftRuntime
    }
    foreach ($pointer in 0, 0x180001400, 0x180002000) {
        New-PeFixture $runtime 0x8664 $pointer
        Assert-Rejected $runtime -SwiftRuntime
    }
    $Architecture = 'x64'
    Assert-PeMachine $runtime -SwiftRuntime
    New-PeFixture $runtime 0xaa64 0
    Assert-Rejected $runtime -SwiftRuntime
    New-PeFixture $runtime 0xa641 0x180001100
    Assert-Rejected $runtime -SwiftRuntime
    Write-Host 'Package PE architecture checks passed.'
} finally {
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
