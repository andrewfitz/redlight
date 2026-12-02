#Requires -Version 5.1
#Requires -PSEdition Desktop
[CmdletBinding()]
param([Parameter(Mandatory)][string]$KitDirectory)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $KitDirectory).Path
if (!(Test-Path -LiteralPath (Join-Path $root 'test-install.ps1') -PathType Leaf)) {
    throw 'The physical kit is missing its optional manual Setup lifecycle script.'
}
$scripts = @(Get-ChildItem -LiteralPath $root -Recurse -File -Filter '*.ps1')
if (!$scripts.Count) { throw 'Extract the physical kit before testing its Windows PowerShell scripts.' }
$failures = foreach ($script in $scripts) {
    $tokens = $null
    $errors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile($script.FullName, [ref]$tokens, [ref]$errors)
    foreach ($error in $errors) {
        '{0}:{1}:{2}: {3} [{4}]' -f $script.FullName, $error.Extent.StartLineNumber,
            $error.Extent.StartColumnNumber, $error.Message, $error.ErrorId
    }
}
if ($failures) { throw ($failures -join [Environment]::NewLine) }
Write-Host "Windows PowerShell $($PSVersionTable.PSVersion) parsed all $($scripts.Count) physical kit scripts."
$scripts | Sort-Object FullName | ForEach-Object { Write-Host $_.Name }

$installer = Get-Content -LiteralPath (Join-Path $root 'test-install.ps1') -Raw
$guard = $installer.IndexOf('Assert-ManualPhysicalState', $installer.IndexOf('if ($ManualPhysical) {', $installer.IndexOf('$manualEvidenceApproved = $false')))
$payload = $installer.IndexOf('Assert-PhysicalSetupPayload $archivePath')
$consent = $installer.IndexOf('Confirm-ManualPhysicalSetup $setupName')
$mutation = $installer.IndexOf('[void][IO.Directory]::CreateDirectory($testRoot)')
if ($guard -lt 0 -or $payload -le $guard -or $consent -le $payload -or $mutation -le $consent) {
    throw 'Manual Setup lifecycle must check existing state and require consent before mutation.'
}
& (Join-Path $PSScriptRoot 'test-manual-physical-setup.ps1') -ScriptPath (Join-Path $root 'test-install.ps1')
