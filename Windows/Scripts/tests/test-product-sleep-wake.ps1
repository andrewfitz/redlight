#Requires -Version 5.1
[CmdletBinding()]
param([string]$ScriptPath = (Join-Path (Split-Path $PSScriptRoot) 'test-product.ps1'))

$ErrorActionPreference = 'Stop'
$tokens = $null
$errors = $null
$fixture = [Management.Automation.Language.Parser]::ParseFile($ScriptPath, [ref]$tokens, [ref]$errors)
if ($errors) { throw ($errors -join [Environment]::NewLine) }
$pairing = $fixture.Find({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Find-WindowsSleepWake'
}, $true).Body.GetScriptBlock()

$now = [datetime]::UtcNow
$sleep = [pscustomobject]@{ eventId = 42; effectiveState = '4'; recordId = 1; utc = $now }
$hibernate = [pscustomobject]@{ eventId = 42; effectiveState = '5'; recordId = 2; utc = $now.AddSeconds(1) }
$wake = [pscustomobject]@{ eventId = 107; wakeFromState = '4'; recordId = 3; utc = $now.AddSeconds(2) }
$pair = & $pairing @($sleep, $wake)
if (!$pair -or $pair.sleep.recordId -ne 1 -or $pair.wake.recordId -ne 3) { throw 'Valid S3 transition rejected.' }
if ((& $pairing @($wake, $sleep)) -or (& $pairing @($sleep, $hibernate, $wake)) -or (& $pairing @($sleep))) {
    throw 'A wake-only, sleep-only or hibernation sequence qualified.'
}
$standby = [pscustomobject]@{ eventId = 506; scenario = '1'; scenarioV2 = '65'; boot = '3'; recordId = 4; utc = $now.AddSeconds(3) }
$exitStandby = [pscustomobject]@{ eventId = 507; scenario = '1'; scenarioV2 = '65'; boot = '3'; recordId = 5; utc = $now.AddSeconds(4) }
$pair = & $pairing @($standby, $exitStandby)
if ($pair.kind -ne 'ModernStandby') { throw 'Valid Modern Standby transition rejected.' }
if (& $pairing @($sleep, $exitStandby)) { throw 'A mixed S3 and Modern Standby sequence qualified.' }
$exitStandby.scenarioV2 = '66'
if (& $pairing @($standby, $exitStandby)) { throw 'Different Modern Standby instances qualified.' }
Write-Host 'Product fixture parsed and Windows power event pairing passed.'
