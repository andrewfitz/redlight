#Requires -Version 5.1
# Run on a disposable unelevated interactive Windows desktop.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Archive,
    [Parameter(Mandatory)][ValidatePattern('^[0-9A-Fa-f]{64}$')][string]$ExpectedSHA256,
    [Parameter(Mandatory)][string]$EvidenceDirectory
)
$ErrorActionPreference = 'Stop'
$TimeoutSeconds = 20
$stage = [IO.Path]::GetFullPath($EvidenceDirectory)
[void][IO.Directory]::CreateDirectory($stage)
$results = [ordered]@{ passed = $false; input = 'Win32 InjectTouchInput'; cases = [Collections.Generic.List[object]]::new()
    commands = [Collections.Generic.List[object]]::new() }
$priorProfile = $env:REDLIGHT_PROFILE_DIR
$touch = $null
$runtimeStarted = $false
$priorDpiContext = [IntPtr]::Zero
Start-Transcript (Join-Path $stage 'slider-touch.log')
try {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if (![Environment]::UserInteractive -or (Get-Process -Id $PID).SessionId -eq 0 -or
        $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Touch acceptance requires an unelevated interactive Windows desktop.'
    }
    $scripts = Split-Path $PSScriptRoot
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.IO.Compression.FileSystem, System.Windows.Forms, System.Drawing
    Add-Type -Path (Join-Path $scripts 'ProductSwatch.cs')
    Add-Type -Path (Join-Path $PSScriptRoot 'TouchInjection.cs')
    $priorDpiContext = [RedlightAcceptance.Native]::SetThreadDpiAwarenessContext([IntPtr]::new(-4))
    if ($priorDpiContext -eq [IntPtr]::Zero) { throw 'Cannot establish the screen-coordinate DPI context.' }
    $names = 'Assert-True','Assert-Equal','Wait-For','Invoke-Redlight','Start-Redlight','Get-ShellWindow','Wait-Control','Save-TrayScreenshot'
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile((Join-Path $scripts 'test-product.ps1'), [ref]$null, [ref]$errors)
    if ($errors) { throw ($errors | Out-String) }
    $helpers = $ast.FindAll({
        param($item)
        $item -is [Management.Automation.Language.FunctionDefinitionAst] -and $item.Name -in $names
    }, $false)
    if ($helpers.Count -ne $names.Count) { throw 'Missing native acceptance helpers.' }
    foreach ($helper in $helpers) { . ([scriptblock]::Create($helper.Extent.Text)) }

    $results.archiveSha256 = (Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash
    Assert-Equal $results.archiveSha256 $ExpectedSHA256 'Stock archive SHA-256'
    $unpacked = Join-Path $stage 'package'
    [IO.Compression.ZipFile]::ExtractToDirectory((Resolve-Path -LiteralPath $Archive).Path, $unpacked)
    $package = Join-Path $unpacked ([IO.Path]::GetFileNameWithoutExtension($Archive))
    $env:REDLIGHT_PROFILE_DIR = Join-Path $stage 'profile'
    if (Test-Path -LiteralPath $env:REDLIGHT_PROFILE_DIR) { throw 'Use a fresh evidence directory.' }
    $exe = Join-Path $package 'RedlightShell.exe'
    $cli = Join-Path $package 'redlight.exe'
    $results.version = (Get-Content (Join-Path $package 'VERSION') -Raw).Trim()
    $results.architecture = (Get-Content (Join-Path $package 'ARCHITECTURE') -Raw).Trim()
    $results.shellSha256 = (Get-FileHash -LiteralPath $exe).Hash
    $touch = [RedlightAcceptance.TouchInjection]::new()
    $shell = Start-Redlight
    $runtimeStarted = $true
    $popup = Wait-For 'Visible Redlight popup' { Get-ShellWindow $shell } { param($window) $window }
    $null = Wait-Control $popup 'Master'
    $null = Invoke-Redlight @('adaptive','off')

    function Test-TouchDrag([string]$Channel, [int]$Start, [int[]]$Stops, [string]$Bound = '') {
        $slider = Wait-Control $popup "Slider-$Channel"
        $id = if ($Bound) { "Limit-$Channel-$Bound" } else { "Slider-$Channel" }
        $control = Wait-Control $popup $id
        $range = $control.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
        $geometry = (Wait-For 'Stable touch track' {
            $first = $slider.Current.BoundingRectangle
            Start-Sleep -Milliseconds 450
            $second = $slider.Current.BoundingRectangle
            if ($first -eq $second -and $second.Width -gt 30) { $second }
        } { param($g) $g })
        $dpi = [RedlightAcceptance.Native]::GetDpiForWindow([IntPtr]::new($popup.Current.NativeWindowHandle))
        $inset = 7 * $dpi / 96
        $pixelsPerPercent = ($geometry.Width - 2 * $inset) / 100
        $initial = Wait-For "$id starts at $Start" { $range.Current.Value } {
            param($value) [Math]::Abs($value-$Start) -le 1
        }
        $bounds = $control.Current.BoundingRectangle
        $y = [int]($bounds.Top + $bounds.Height / 2)
        $origin = if ($Bound) { [int]($bounds.Left + $bounds.Width / 2) }
                  else { [int]($geometry.Left + $inset + $pixelsPerPercent * $initial + 3 * $dpi / 96) }
        $results.cases.Add([ordered]@{ id=$id; initial=$initial; start=@($origin,$y); dpi=$dpi
            bounds=$bounds.ToString(); trackWidth=$geometry.Width; samples=[Collections.Generic.List[object]]::new() })
        $receipt = $results.cases[$results.cases.Count - 1]
        try {
            $hit = [RedlightAcceptance.Native]::HitWindow($origin,$y)
            $receipt.hit = [RedlightAcceptance.Native]::DescribeWindow($hit)
            if ($receipt.hit -match 'StartMenuExperienceHost\.exe') {
                [RedlightAcceptance.Native]::PressEscape()
            }
            $null = Wait-For "$id is the topmost native touch target" {
                [RedlightAcceptance.Native]::IsProcessAtPoint($control.Current.ProcessId,$origin,$y)
            } { param($owned) $owned }
            $receipt.hit = [RedlightAcceptance.Native]::DescribeWindow([RedlightAcceptance.Native]::HitWindow($origin,$y))
            $touch.Press($origin,$y)
            Start-Sleep -Milliseconds 100
            $receipt.down = $range.Current.Value
            Assert-True ([Math]::Abs($receipt.down-$initial) -le 2) "$id jumps when the finger lands on its grabber."
            $fromX = $origin
            $fromValue = $initial
            foreach ($target in $Stops) {
                $targetX = [int]($origin + ($target-$initial)*$pixelsPerPercent)
                $previous = $range.Current.Value
                $direction = [Math]::Sign($target-$fromValue)
                for ($step = 1; $step -le 12; $step++) {
                    $x = [int]($fromX + ($targetX-$fromX)*$step/12)
                    $touch.Move($x,$y)
                    Start-Sleep -Milliseconds 35
                    $value = $range.Current.Value
                    $expected = $fromValue + ($target-$fromValue)*$step/12
                    $receipt.samples.Add([ordered]@{ x=$x; expected=$expected; shown=$value })
                    Assert-True (($value-$previous)*$direction -ge -2) "$id moved backward during a straight touch drag."
                    Assert-True ([Math]::Abs($value-$expected) -le 9) "$id departed from the finger by more than 9 points."
                    $previous = $value
                }
                $null = Wait-For "$id reaches held touch stop $target" {
                    $touch.Move($targetX,$y)
                    $range.Current.Value
                } { param($value) [Math]::Abs($value-$target) -le 2 }
                $fromX = $targetX
                $fromValue = $target
            }
            foreach ($tick in 1..12) {
                $touch.Move($fromX,$y)
                Start-Sleep -Milliseconds 100
                Assert-True ([Math]::Abs($range.Current.Value-$fromValue) -le 2) "$id drifted while held in place."
            }
            Save-TrayScreenshot $popup (Join-Path $stage "$id-held.png")
            $touch.Release()
        } catch {
            $receipt.error = $_.Exception.Message
            Save-TrayScreenshot $popup (Join-Path $stage "$id-failed.png")
            throw
        } finally {
            try { $touch.Cancel() } catch { $receipt.cancelError = $_.Exception.Message }
        }
        $receipt.released = $range.Current.Value
        $hostValue = Wait-For "$id release persists to host state" {
            $state = Invoke-Redlight @('status')
            if (!$Bound) { $state.$Channel.target }
            elseif ($Bound -eq 'low') { $state.limits.$Channel.min }
            else { $state.limits.$Channel.max }
        } { param($value) [Math]::Abs($value-$fromValue) -le 2 }
        $receipt.host = $hostValue
        $receipt.saved = Wait-For "$id release persists to settings file" {
            $settingsFile = Join-Path $env:REDLIGHT_PROFILE_DIR 'settings.json'
            if (Test-Path -LiteralPath $settingsFile) {
                $settings = Get-Content -LiteralPath $settingsFile -Raw | ConvertFrom-Json
                if (!$Bound) { $settings.$Channel }
                elseif ($Bound -eq 'low') { $settings.limits.$Channel.min }
                else { $settings.limits.$Channel.max }
            }
        } { param($value) $null -ne $value -and [Math]::Abs($value-$fromValue) -le 2 }
        "PASS $id synthetic touch; down=$($receipt.down) released=$($receipt.released) host=$($receipt.host) saved=$($receipt.saved)"
    }

    $null = Invoke-Redlight @('color','55')
    $null = Invoke-Redlight @('whitepoint','65')
    $failures = [Collections.Generic.List[string]]::new()
    try { Test-TouchDrag 'color' 55 @(32,73,41) } catch { $failures.Add($_.Exception.Message) }
    try { Test-TouchDrag 'whitepoint' 65 @(79,36,61) } catch { $failures.Add($_.Exception.Message) }
    $null = Invoke-Redlight @('limits','color','22','82')
    $null = Invoke-Redlight @('adaptive','on')
    try { Test-TouchDrag 'color' 22 @(34,28) 'low' } catch { $failures.Add($_.Exception.Message) }
    try { Test-TouchDrag 'color' 82 @(68,75) 'high' } catch { $failures.Add($_.Exception.Message) }
    if ($failures.Count) {
        $results.failures = $failures
        throw ($failures -join [Environment]::NewLine)
    }
    $results.passed = $true
} catch {
    $_ | Format-List * -Force | Out-String | Write-Host
    throw
} finally {
    if ($touch) {
        try { $touch.Dispose() } catch { Write-Warning "Touch cleanup: $_" }
    }
    if ($runtimeStarted) {
        try { $null = Invoke-Redlight @('quit') } catch { Write-Warning "Test host quit: $_" }
    }
    if ($priorDpiContext -ne [IntPtr]::Zero) {
        $null = [RedlightAcceptance.Native]::SetThreadDpiAwarenessContext($priorDpiContext)
    }
    $env:REDLIGHT_PROFILE_DIR = $priorProfile
    $results | ConvertTo-Json -Depth 9 | Set-Content -LiteralPath (Join-Path $stage 'slider-touch.json') -Encoding UTF8
    Stop-Transcript
}
