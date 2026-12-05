# Kept as the shell smoke entry point for existing invocations.
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$Executable,

    [Parameter(Mandatory)]
    [ValidateSet('ARM64', 'x64')]
    [string]$Architecture,

    [ValidateSet('ARM64', 'x64')]
    [string]$HostArchitecture = $Architecture,

    [ValidateRange(5, 120)]
    [int]$TimeoutSeconds = 30,

    [string]$EvidencePath
)

$productTest = Join-Path (Split-Path $PSScriptRoot) 'Scripts\test-product.ps1'
& $productTest -Executable $Executable -Architecture $Architecture -HostArchitecture $HostArchitecture `
    -TimeoutSeconds $TimeoutSeconds -EvidencePath $EvidencePath
