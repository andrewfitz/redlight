#Requires -Version 5.1
param(
    [Parameter(Mandatory)][string]$ScriptPath,
    [string]$Archive,
    [string]$SetupExe,
    [string]$WrongArchive,
    [string]$FixtureRoot = [IO.Path]::GetTempPath()
)
$ErrorActionPreference = 'Stop'
$parserErrors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($ScriptPath,[ref]$null,[ref]$parserErrors)
if ($parserErrors) { throw ($parserErrors -join ', ') }
foreach ($name in 'Assert-True','Get-VerifiedPhysicalFile','Assert-ManualPhysicalState','Assert-PhysicalSetupPayload','Confirm-ManualPhysicalSetup') {
    $fn = $ast.Find({ param($n) $n -is [Management.Automation.Language.FunctionDefinitionAst] -and $n.Name -eq $name },$false)
    . ([scriptblock]::Create($fn.Extent.Text))
}
function Expect-Blocked([string]$Message, [scriptblock]$Action) {
    try { & $Action | Out-Null } catch { if ($_.Exception.Message -like "*$Message*") { return }; throw }
    throw "Expected rejection: $Message"
}
$scratch = Join-Path $FixtureRoot ('Redlight.ManualSetupFixture.' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($scratch) | Out-Null
try {
    $file = Join-Path $scratch 'Redlight-2.0.0-win-x64-setup-unsigned.exe'
    [IO.File]::WriteAllText($file,'synthetic installer fixture')
    $basename = [IO.Path]::GetFileName($file)
    $expected = (Get-FileHash -LiteralPath $file).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$file.sha256","$expected  $basename`r`n")
    Assert-True ((Get-VerifiedPhysicalFile $file) -ceq $expected) 'Matching file was rejected.'
    [IO.File]::WriteAllText("$file.sha256","$expected  $($basename.ToUpperInvariant())`r`n")
    Expect-Blocked 'SHA256 or name' { Get-VerifiedPhysicalFile $file }
    [IO.File]::WriteAllText("$file.sha256","$('f' * 64)  $basename`r`n")
    Expect-Blocked 'SHA256 or name' { Get-VerifiedPhysicalFile $file }
    if ($Archive -and $SetupExe -and $WrongArchive) {
        $zipSha = Get-VerifiedPhysicalFile $Archive
        $setupSha = Get-VerifiedPhysicalFile $SetupExe
        Assert-PhysicalSetupPayload $Archive $SetupExe $zipSha
        $wrongSha = Get-VerifiedPhysicalFile $WrongArchive
        Expect-Blocked 'does not embed the exact kit ZIP' { Assert-PhysicalSetupPayload $WrongArchive $SetupExe $wrongSha }
        "PASS exact real product ZIP $zipSha embedded in Setup $setupSha, rejected verified ZIP from another build"
    }

    $localAppData = $scratch
    $installParent = Join-Path $scratch 'Programs'
    $installed = Join-Path $installParent 'Redlight'
    $launcher = Join-Path $installParent 'Redlight.Uninstall.ps1'
    $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
    $previousProfile = $null
    $existingPath = $null
    $existingUserPath = $null
    function Test-Path { param([string]$LiteralPath) $LiteralPath -eq $existingPath }
    function Get-RawUserPath { if ($existingUserPath) { @{ Value = $existingUserPath } } }
    Assert-ManualPhysicalState
    $existingPath = Join-Path $localAppData 'Redlight'
    Expect-Blocked 'Existing Redlight state' { Assert-ManualPhysicalState }
    $existingPath = $null
    $existingUserPath = $installed
    Expect-Blocked 'user PATH already points' { Assert-ManualPhysicalState }
    $existingUserPath = $null
    $previousProfile = $scratch
    Expect-Blocked 'profile override already exists' { Assert-ManualPhysicalState }
    $response = ''
    function Read-Host { param([string]$Prompt) $response }
    Expect-Blocked 'test declined' { Confirm-ManualPhysicalSetup $basename }
    $response = 'test setup'
    Expect-Blocked 'test declined' { Confirm-ManualPhysicalSetup $basename }
    $response = 'TEST SETUP'
    Confirm-ManualPhysicalSetup $basename
    'PASS blank/lowercase consent decline and exact typed consent accepted'
    'PASS exact SHA256 and case-sensitive file name, wrong SHA256, wrong name, existing settings, existing PATH and profile override'
} finally { [IO.Directory]::Delete($scratch,$true) }
