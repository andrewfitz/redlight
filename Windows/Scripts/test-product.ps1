#Requires -Version 5.1
#Requires -PSEdition Desktop

# Run with Windows PowerShell in an unlocked interactive desktop session.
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

    [string]$EvidencePath,

    [string]$TrayScreenshotDirectory,

    [switch]$RequireTrayToggle,

    [switch]$TrayFilterOnly,

    [switch]$RequireAutomaticCompositor,

    [switch]$RequireDesktopColorTransform,

    [ValidateSet('Layered', 'DirectComposition')]
    [string]$ExpectedTintBackend,

    [switch]$ExerciseSystemAppearance,

    [switch]$ExerciseDisplayIsolation,

    [switch]$CollectDiagnostics,

    [switch]$ObserveWindowsSurfaces,

    [switch]$ExerciseSleepWake
)

$ErrorActionPreference = 'Stop'
if ($ExerciseSleepWake -and $TrayFilterOnly) { throw '-ExerciseSleepWake requires the full product fixture.' }
if ($CollectDiagnostics) { . (Join-Path $PSScriptRoot 'GpuEngineCounters.ps1') }
if ($ObserveWindowsSurfaces -or $RequireDesktopColorTransform) {
    $physicalScripts = if (Test-Path -LiteralPath (Join-Path $PSScriptRoot 'ShellSurfaceObservation.ps1')) {
        $PSScriptRoot
    } else { Join-Path $PSScriptRoot 'physical' }
    . (Join-Path $physicalScripts 'ShellSurfaceObservation.ps1')
    if (-not ('RedlightAcceptance.HdrProfileProbe' -as [type])) {
        Add-Type -Path (Join-Path $physicalScripts 'HdrProfileProbe.cs')
    }
}
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
if (-not ('RedlightAcceptance.Native' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'ProductSwatch.cs')
}

function Assert-True([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw $Message }
}

function Assert-DefaultDesktopColorTransformMode {
    Assert-True ($Architecture -eq $HostArchitecture) '-RequireDesktopColorTransform requires a native package.'
    Assert-True (!$ExpectedTintBackend -and !$RequireAutomaticCompositor -and !$TrayFilterOnly -and !$ExerciseDisplayIsolation) `
        '-RequireDesktopColorTransform cannot be combined with a forced backend, focused tray tint or display isolation.'
    foreach ($variable in 'REDLIGHT_WINDOWS_SDR_GAMMA', 'REDLIGHT_WINDOWS_DESKTOP_TRANSFORM',
        'REDLIGHT_WINDOWS_MONITOR_COMPOSITOR', 'REDLIGHT_WINDOWS_FORCE_LAYERED_OVERLAY', 'REDLIGHT_WINDOWS_GPU_TINT') {
        Assert-True ([string]::IsNullOrEmpty([Environment]::GetEnvironmentVariable($variable, 'Process'))) `
            "Clear $variable before testing the default desktop-wide color transform."
    }
}

function Assert-DefaultDesktopColorTransformOutput([object[]]$Inventory, $Status, [string]$Source, [string]$DisplayKey) {
    Assert-True ($Inventory.Count -eq 1 -and
        (Get-RedlightSurfaceDisplay $Inventory $Source 'sdr' $DisplayKey)) `
        '-RequireDesktopColorTransform requires exactly one unmirrored SDR target matching the primary display.'
    $active = @($Status.outputReports | Where-Object { $_.state -in @('active', 'partial') })
    Assert-True ($active.Count -eq 1 -and $active[0].key -eq $DisplayKey -and $active[0].state -eq 'active' -and
        $active[0].backend -eq 'Windows desktop-wide color transform') `
        "The default warm state did not use the desktop-wide transform on the primary SDR target. Active backends: $($active.backend -join ', ')."
}

if ($RequireDesktopColorTransform) { Assert-DefaultDesktopColorTransformMode }

function Assert-Equal($Actual, $Expected, [string]$Label) {
    Assert-True ($Actual -eq $Expected) "$Label expected '$Expected', got '$Actual'."
}

function Wait-For([string]$Label, [scriptblock]$Read, [scriptblock]$Accept) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $value = & $Read
        if (& $Accept $value) { return ,$value }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt $TimeoutSeconds)
    $description = ConvertTo-Json -InputObject $value -Depth 8 -Compress
    throw "$Label failed within $TimeoutSeconds seconds. Last observation: $description"
}

function Get-ImageMachine([string]$Path) {
    $image = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        Assert-Equal ($image.ReadUInt16()) 0x5A4D "$Path DOS signature"
        $image.BaseStream.Position = 0x3C
        $image.BaseStream.Position = $image.ReadUInt32()
        Assert-Equal ($image.ReadUInt32()) 0x00004550 "$Path PE signature"
        return $image.ReadUInt16()
    } finally {
        $image.Dispose()
    }
}

function Invoke-Redlight([string[]]$Arguments, [int]$ExpectedExit = 0) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $info = [Diagnostics.ProcessStartInfo]::new($cli)
    $info.Arguments = ($Arguments + '--json' | ForEach-Object {
        if ($_ -match '\s') { '"{0}"' -f $_ } else { $_ }
    }) -join ' '
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(1000 * $TimeoutSeconds)) {
            $process.Kill()
            throw "Timed out running redlight $($Arguments -join ' ')."
        }
        if (![Threading.Tasks.Task]::WaitAll([Threading.Tasks.Task[]]@($stdout, $stderr), 1000 * $TimeoutSeconds)) {
            throw "redlight $($Arguments -join ' ') exited but its output streams did not close."
        }
        $results.commands.Add([ordered]@{
            command = $Arguments -join ' '
            elapsedMs = [Math]::Round($timer.Elapsed.TotalMilliseconds, 2)
            exitCode = $process.ExitCode
        })
        Assert-Equal $process.ExitCode $ExpectedExit "redlight $($Arguments -join ' '), stderr: $($stderr.Result)"
        $body = if ($ExpectedExit -eq 0) { $stdout.Result } else { $stderr.Result }
        if ($body.Trim().Length -gt 0) { return ConvertFrom-Json -InputObject $body }
    } finally {
        $process.Dispose()
    }
}

function Start-Redlight {
    Start-Process -FilePath $exe -WorkingDirectory $package -PassThru
}

function Get-ShellWindow($Process) {
    $Process.Refresh()
    if ($Process.HasExited) { throw "RedlightShell exited with code $($Process.ExitCode)." }
    $handle = [RedlightAcceptance.Native]::VisibleWindow($Process.Id, 'Redlight')
    if ($handle -ne [IntPtr]::Zero) {
        [Windows.Automation.AutomationElement]::FromHandle($handle)
    }
}

function Find-TrayButton([string]$Pattern, [switch]$DescribeCandidates) {
    foreach ($explorer in @(Get-Process -Name explorer | Where-Object SessionId -eq $session)) {
        $condition = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ProcessIdProperty, $explorer.Id)
        $surfaces = [Windows.Automation.AutomationElement]::RootElement.FindAll(
            [Windows.Automation.TreeScope]::Children, $condition)
        $buttons = [Windows.Automation.PropertyCondition]::new(
            [Windows.Automation.AutomationElement]::ControlTypeProperty, [Windows.Automation.ControlType]::Button)
        foreach ($surface in $surfaces) {
            try {
                $surfaceInfo = $surface.Current
                if ($surfaceInfo.IsOffscreen -and !$DescribeCandidates) { continue }
                $surfaceWindow = [IntPtr]::new($surfaceInfo.NativeWindowHandle)
                foreach ($button in $surface.FindAll([Windows.Automation.TreeScope]::Descendants, $buttons)) {
                    $info = $button.Current
                    if ("$($info.AutomationId)|$($info.Name)" -notmatch $Pattern) { continue }
                    if ($info.IsOffscreen -and !$DescribeCandidates) { continue }
                    $bounds = $info.BoundingRectangle
                    if ($DescribeCandidates) {
                        $hit = if (!$bounds.IsEmpty) {
                            [RedlightAcceptance.Native]::DescribeWindow([RedlightAcceptance.Native]::HitWindow(
                                [int]($bounds.Left + $bounds.Width / 2), [int]($bounds.Top + $bounds.Height / 2)))
                        }
                        [pscustomobject]@{
                            Name = $info.Name; Id = $info.AutomationId; Bounds = $bounds.ToString()
                            Offscreen = $info.IsOffscreen -or $surfaceInfo.IsOffscreen
                            Surface = [RedlightAcceptance.Native]::DescribeWindow($surfaceWindow)
                            Hit = $hit
                        }
                        continue
                    }
                    if (!$bounds.IsEmpty -and $bounds.Width -gt 0 -and $bounds.Height -gt 0) {
                        $x = [int]($bounds.Left + $bounds.Width / 2)
                        $y = [int]($bounds.Top + $bounds.Height / 2)
                        # Explorer can still expose the overflow icon through UIA after closing the flyout.
                        if ([RedlightAcceptance.Native]::IsProcessAtPoint($explorer.Id, $x, $y) -and
                            ($surfaceWindow -eq [IntPtr]::Zero -or [RedlightAcceptance.Native]::IsSameRootAtPoint($surfaceWindow, $x, $y))) {
                            return [pscustomobject]@{ pid = $explorer.Id; name = $info.Name; id = $info.AutomationId;
                                bounds = $bounds; docked = [RedlightAcceptance.Native]::IsTaskbarAtPoint($x, $y) }
                        }
                    }
                }
            } catch [Windows.Automation.ElementNotAvailableException] {
                # Explorer can replace taskbar elements when its overflow changes.
            }
        }
    }
}

function Click-TrayButton($Button) {
    $x = [int]($Button.bounds.Left + $Button.bounds.Width / 2)
    $y = [int]($Button.bounds.Top + $Button.bounds.Height / 2)
    if (![RedlightAcceptance.Native]::ClickProcess($Button.pid, $x, $y)) {
        $hit = [RedlightAcceptance.Native]::DescribeWindow([RedlightAcceptance.Native]::HitWindow($x, $y))
        throw "Explorer does not own the click point ($x, $y) for '$($Button.name)'. Observed $hit."
    }
}

function Get-RedlightIcon {
    Find-TrayButton '\|Redlight(?:\b|$)'
}

function Show-RedlightIcon {
    $icon = Get-RedlightIcon
    if (!$icon) {
        $overflowPattern = '^SystemTray(?:\.Overflow|Overflow)|HiddenIcons|\|Show hidden icons$'
        try {
            $overflow = Wait-For 'Explorer notification overflow button' {
                Find-TrayButton $overflowPattern
            } { param($button) $null -ne $button }
        } catch {
            $candidates = @(Find-TrayButton "($overflowPattern)|\|Redlight(?:\b|$)" -DescribeCandidates)
            $description = ConvertTo-Json -InputObject $candidates -Depth 3 -Compress
            $foreground = [RedlightAcceptance.Native]::DescribeWindow([RedlightAcceptance.Native]::GetForegroundWindow())
            throw "$($_.Exception.Message) Candidates: $description Foreground: $foreground."
        }
        Click-TrayButton $overflow
        $icon = Wait-For 'Redlight notification icon in Explorer overflow' {
            Get-RedlightIcon
        } { param($button) $null -ne $button }
    }
    return $icon
}

# Exercise the same persistent CLI transport as a held Stream Deck key. The renewal
# loop must keep running while Explorer, UIA, or a one-shot CLI process is busy.
function Start-PeekHold {
    $signal = [hashtable]::Synchronized(@{ Ready = $false; Stop = $false; Error = $null })
    $worker = [PowerShell]::Create()
    $null = $worker.AddScript({
        param($cliPath, $state, $timeout)
        $ErrorActionPreference = 'Stop'
        function Send-Peek($action) {
            $process.StandardInput.WriteLine('["peek","' + $action + '"]')
            $reply = $process.StandardOutput.ReadLineAsync()
            if (!$reply.Wait(1000 * $timeout)) { throw "Persistent CLI timed out on peek $action." }
            $value = ConvertFrom-Json -InputObject $reply.Result
            if (!$value.status.running -or [bool]$value.status.peeking -ne ($action -ne 'off')) {
                throw "Peek $action lost the lease or disconnected."
            }
        }
        $process = $null
        try {
            $info = [Diagnostics.ProcessStartInfo]::new($cliPath, '--stdio')
            $info.UseShellExecute = $false
            $info.CreateNoWindow = $true
            $info.RedirectStandardInput = $true
            $info.RedirectStandardOutput = $true
            $process = [Diagnostics.Process]::Start($info)
            $process.StandardInput.AutoFlush = $true
            Send-Peek 'on'
            $state.Ready = $true
            while (!$state.Stop) {
                Start-Sleep -Milliseconds 250
                if (!$state.Stop) { Send-Peek 'renew' }
            }
            Send-Peek 'off'
        } catch {
            $state.Error = $_.Exception.Message
        } finally {
            if ($process) {
                $process.StandardInput.Close()
                if (!$process.WaitForExit(2000)) { $process.Kill() }
                $process.Dispose()
            }
        }
    }).AddArgument($cli).AddArgument($signal).AddArgument($TimeoutSeconds)
    $hold = @{ Worker = $worker; State = $signal; Run = $worker.BeginInvoke() }
    try {
        $null = Wait-For 'Persistent CLI acquired Peek' {
            if ($signal.Error) { throw $signal.Error }
            $signal.Ready
        } { param($ready) $ready }
        return $hold
    } catch {
        Stop-PeekHold $hold
        throw
    }
}

function Stop-PeekHold($Hold) {
    $Hold.State.Stop = $true
    try {
        $null = $Hold.Worker.EndInvoke($Hold.Run)
        if ($Hold.State.Error) { throw $Hold.State.Error }
    } finally {
        $Hold.Worker.Dispose()
    }
}

function Wait-PeekCaption($Hold, [ValidateSet('Active','TimedPause','AppPause')]$Mode) {
    $prefix = '^(?:Redlight )?Redlight \u2014 '
    $pattern = switch ($Mode) {
        Active { $prefix + 'Peeking$' }
        TimedPause { $prefix + 'Inactive$' }
        AppPause { $prefix + 'Inactive \u00b7 .+: pause$' }
    }
    $observed = Wait-For "Explorer Peek caption during $Mode" {
        if ($Hold.State.Error) { throw $Hold.State.Error }
        $status = Invoke-Redlight @('status')
        $icon = Get-RedlightIcon
        [pscustomobject]@{ Held = $status.peeking; Timed = [bool]$status.pausedUntil; Caption = $icon.name }
    } {
        param($observed)
        $observed.Held -and $observed.Timed -eq ($Mode -eq 'TimedPause') -and $observed.Caption -match $pattern
    }
    return $observed.Caption
}

function Open-FromTray {
    $icon = Show-RedlightIcon
    $script:trayOpenedFromOverflow = !$icon.docked
    Click-TrayButton $icon
    $script:trayAnchor = $icon.bounds
    $script:trayIcon = $icon.name
    Wait-For 'Redlight popup opens from the Explorer notification icon' {
        Get-ShellWindow $shell
    } { param($w) $null -ne $w }
}

function Wait-TrayHidden([string]$Label) {
    $null = Wait-For $Label { Get-ShellWindow $shell } { param($w) $null -eq $w }
}

function Wait-PopupForeground($Window, [string]$Label = 'Redlight popup has keyboard focus') {
    $handle = [IntPtr]::new($Window.Current.NativeWindowHandle)
    try {
        $null = Wait-For $Label { [RedlightAcceptance.Native]::GetForegroundWindow() } {
            param($foreground) [RedlightAcceptance.Native]::IsPopupForeground($handle, $foreground)
        }
    } catch {
        $actual = [RedlightAcceptance.Native]::DescribeWindow([RedlightAcceptance.Native]::GetForegroundWindow())
        throw "$($_.Exception.Message) Foreground window: $actual."
    }
}

function Press-TrayEscape($Window) {
    Wait-PopupForeground $Window
    [RedlightAcceptance.Native]::PressEscape()
    Wait-TrayHidden 'Escape dismisses the Redlight popup without exiting'
}

function Test-TrayGeometry($Window, $Anchor, [bool]$FromOverflow) {
    $handle = [IntPtr]::new($Window.Current.NativeWindowHandle)
    $style = [RedlightAcceptance.Native]::WindowStyle($handle, -16)
    $extendedStyle = [RedlightAcceptance.Native]::WindowStyle($handle, -20)
    $bounds = $Window.Current.BoundingRectangle
    $nativeDetails = 'Popup {0}, style 0x{1:X8}, extended style 0x{2:X8}.' -f $bounds, $style, $extendedStyle
    Assert-True (($style -band 0x00C00000) -eq 0) "The tray popup has a native caption or frame. $nativeDetails"
    Assert-True (($extendedStyle -band 0x00040080) -eq 0x80) "The tray popup must be a tool window without a taskbar button. $nativeDetails"
    $center = [Drawing.Point]::new([int]($Anchor.Left + $Anchor.Width / 2), [int]($Anchor.Top + $Anchor.Height / 2))
    $work = [Windows.Forms.Screen]::FromPoint($center).WorkingArea
    $scale = [RedlightAcceptance.Native]::GetDpiForWindow($handle) / 96.0
    $gapX = [Math]::Max(0, [Math]::Max($Anchor.Left - $bounds.Right, $bounds.Left - $Anchor.Right))
    $gapY = [Math]::Max(0, [Math]::Max($Anchor.Top - $bounds.Bottom, $bounds.Top - $Anchor.Bottom))
    Assert-True ($bounds.Left -ge $work.Left -and $bounds.Top -ge $work.Top -and
        $bounds.Right -le $work.Right -and $bounds.Bottom -le $work.Bottom) "Popup is outside the icon's monitor work area $work. $nativeDetails"
    if ($FromOverflow) {
        $workGapX = [Math]::Min($bounds.Left - $work.Left, $work.Right - $bounds.Right)
        $workGapY = [Math]::Min($bounds.Top - $work.Top, $work.Bottom - $bounds.Bottom)
        Assert-True ($workGapX -le 12 * $scale -and $workGapY -le 12 * $scale) "The overflow popup is away from the work-area corner. $nativeDetails"
    } else {
        Assert-True ($gapX -le 32 * $scale -and $gapY -le 32 * $scale) "Popup is too far from the clicked icon $Anchor. $nativeDetails"
    }
    Assert-True ($bounds.Width / $scale -ge 280 -and $bounds.Width / $scale -le 330) "Unexpected tray popup width $($bounds.Width) at scale $scale. $nativeDetails"
    $settings = Wait-Control $Window 'OpenSettings'
    $settingsBounds = $settings.Current.BoundingRectangle
    Assert-True (!$settings.Current.IsOffscreen -and $bounds.Contains($settingsBounds)) "The tray popup clips the Settings control at $settingsBounds. $nativeDetails"
    return [ordered]@{
        icon = "$Anchor"
        fromOverflow = $FromOverflow
        popup = "$bounds"
        workArea = "$work"
        widthDip = [Math]::Round($bounds.Width / $scale, 2)
        heightDip = [Math]::Round($bounds.Height / $scale, 2)
        windowStyle = '0x{0:X8}' -f $style
        extendedStyle = '0x{0:X8}' -f $extendedStyle
    }
}

function Save-TrayScreenshot($Window, [string]$Path) {
    $bounds = $Window.Current.BoundingRectangle
    $bitmap = [Drawing.Bitmap]::new([int]$bounds.Width, [int]$bounds.Height)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.CopyFromScreen([int]$bounds.X, [int]$bounds.Y, 0, 0, $bitmap.Size)
        $bitmap.Save($Path, [Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $graphics.Dispose()
        $bitmap.Dispose()
    }
}

function Wait-Control($Window, [string]$AutomationId, [switch]$AllowDisabled) {
    $condition = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try {
            $element = $Window.FindFirst([Windows.Automation.TreeScope]::Descendants, $condition)
            if ($null -ne $element -and ($AllowDisabled -or $element.Current.IsEnabled)) { return $element }
        } catch [Windows.Automation.ElementNotAvailableException] {
            # The window just rebuilt part of the tree after new status arrived.
        }
        Start-Sleep -Milliseconds 100
    } while ($timer.Elapsed.TotalSeconds -lt $TimeoutSeconds)
    $names = $Window.FindAll([Windows.Automation.TreeScope]::Descendants,
        [Windows.Automation.Condition]::TrueCondition) | ForEach-Object {
        "$($_.Current.AutomationId)=$($_.Current.Name)"
    }
    throw "Could not find UI Automation control '$AutomationId'. Observed $($names -join ' | ')"
}

function Test-VisibleRectangle($Rect) {
    if (!$Rect -or $Rect.IsEmpty -or $Rect.Width -le 0 -or $Rect.Height -le 0) { return $false }
    foreach ($edge in @($Rect.Left, $Rect.Top, $Rect.Right, $Rect.Bottom)) {
        if ([double]::IsNaN($edge) -or [double]::IsInfinity($edge)) { return $false }
    }
    return $true
}

function Get-TextRectangle($Element) {
    if (!$Element -or $Element.Current.IsOffscreen) { return }
    $bounds = $Element.Current.BoundingRectangle
    if (Test-VisibleRectangle $bounds) { return $bounds }
    $pattern = $null
    if ($Element.TryGetCurrentPattern([Windows.Automation.TextPattern]::Pattern, [ref]$pattern)) {
        $lines = @($pattern.DocumentRange.GetBoundingRectangles())
        if ($lines.Count -eq 1 -and (Test-VisibleRectangle $lines[0])) { return $lines[0] }
    }
}

function Test-PresetRowPadding($Process) {
    $handle = [RedlightAcceptance.Native]::VisibleWindow($Process.Id, 'Redlight')
    Assert-True ($handle -ne [IntPtr]::Zero) 'Could not find the visible native Redlight popup.'
    $dpi = [RedlightAcceptance.Native]::GetDpiForWindow($handle)
    Assert-True ($dpi -gt 0) "Windows returned no DPI for popup HWND $handle."
    $scale = $dpi / 96.0
    $popup = [Windows.Automation.AutomationElement]::FromHandle($handle)
    $monitor = [Windows.Forms.Screen]::FromHandle($handle).Bounds
    $row = Wait-Control $popup 'Settings-presets'
    $row.SetFocus()
    $ancestor = $row
    $scroll = $null
    while ($ancestor -and !$ancestor.TryGetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern, [ref]$scroll)) {
        $ancestor = [Windows.Automation.TreeWalker]::RawViewWalker.GetParent($ancestor)
    }
    Assert-True ($null -ne $ancestor) 'Could not find the Presets row scroll viewport.'
    if ($scroll.Current.VerticallyScrollable) {
        # Presets is in the last settings group. Show that group before reading its geometry.
        $scroll.SetScrollPercent([Windows.Automation.ScrollPattern]::NoScroll, 100)
    }
    Wait-For 'Presets is visible with measurable padding on all four sides' {
        try {
            $row = Wait-Control $popup 'Settings-presets'
            $bounds = $row.Current.BoundingRectangle
            $viewport = $ancestor.Current.BoundingRectangle
            $windowBounds = $popup.Current.BoundingRectangle
            if ($row.Current.IsOffscreen -or !(Test-VisibleRectangle $bounds) -or
                !(Test-VisibleRectangle $viewport) -or !(Test-VisibleRectangle $windowBounds)) { return }
            if (!$viewport.Contains($bounds) -or !$windowBounds.Contains($bounds) -or
                $bounds.Left -lt $monitor.Left -or $bounds.Right -gt $monitor.Right -or
                $bounds.Top -lt $monitor.Top -or $bounds.Bottom -gt $monitor.Bottom) { return }
            $x = [int]($bounds.Left + $bounds.Width / 2)
            $y = [int]($bounds.Top + $bounds.Height / 2)
            if (![RedlightAcceptance.Native]::IsSameRootAtPoint($handle, $x, $y)) { return }

            $text = $row.FindAll([Windows.Automation.TreeScope]::Descendants,
                [Windows.Automation.Condition]::TrueCondition)
            $label = $text | Where-Object { $_.Current.ControlType -eq [Windows.Automation.ControlType]::Text -and $_.Current.Name -eq 'Presets' } | Select-Object -First 1
            $arrow = $text | Where-Object { $_.Current.Name -eq [string][char]0x203a } | Select-Object -First 1
            $labelBox = Get-TextRectangle $label
            $arrowBox = Get-TextRectangle $arrow
            if (!$labelBox -or !$arrowBox -or !$bounds.Contains($labelBox) -or !$bounds.Contains($arrowBox) -or
                $labelBox.Left -ge $arrowBox.Left) { return }

            [pscustomobject]@{
                dpi = $dpi
                left = ($labelBox.Left - $bounds.Left) / $scale
                right = ($bounds.Right - $arrowBox.Right) / $scale
                top = ($labelBox.Top - $bounds.Top) / $scale
                bottom = ($bounds.Bottom - $labelBox.Bottom) / $scale
            }
        } catch [Windows.Automation.ElementNotAvailableException] { }
    } {
        param($g)
        $g -and $g.left -ge 6 -and $g.left -le 24 -and $g.right -ge 6 -and $g.right -le 24 -and
            $g.top -ge 4 -and $g.top -le 24 -and $g.bottom -ge 4 -and $g.bottom -le 24
    }
}

function Get-DisclosureState($Element) {
    $Element.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Current.ExpandCollapseState
}

function Wait-InlinePauseLengths($Window, $Disclosure) {
    Wait-For 'All pause lengths are visible inside the expanded tray panel' {
        $panelBounds = $Window.Current.BoundingRectangle
        $chips = foreach ($duration in @(30, 60, 120, 0)) {
            $id = [Windows.Automation.PropertyCondition]::new(
                [Windows.Automation.AutomationElement]::AutomationIdProperty, "PauseFor-$duration")
            try {
                $chip = $Window.FindFirst([Windows.Automation.TreeScope]::Descendants, $id)
                if ($null -ne $chip) {
                    $info = $chip.Current
                    $bounds = $info.BoundingRectangle
                    [pscustomobject]@{
                        Duration = $duration
                        Bounds = "$bounds"
                        Visible = !$info.IsOffscreen -and !$bounds.IsEmpty -and $panelBounds.Contains($bounds)
                        Enabled = $info.IsEnabled
                    }
                }
            } catch [Windows.Automation.ElementNotAvailableException] {
                # The disclosure and its children may be between layout passes.
            }
        }
        [pscustomobject]@{
            Disclosure = Get-DisclosureState $Disclosure
            PanelBounds = "$panelBounds"
            Chips = @($chips)
        }
    } {
        param($layout)
        $layout.Disclosure -eq 'Expanded' -and $layout.Chips.Count -eq 4 -and
            @($layout.Chips | Where-Object { !$_.Visible }).Count -eq 0
    }
}

function Invoke-Control($Element) {
    $pattern = $null
    if ($Element.TryGetCurrentPattern([Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) {
        $pattern.Invoke()
    } elseif ($Element.TryGetCurrentPattern([Windows.Automation.TogglePattern]::Pattern, [ref]$pattern)) {
        $pattern.Toggle()
    } elseif ($Element.TryGetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) {
        $pattern.Select()
    } else {
        throw "No Invoke, Toggle, or SelectionItem pattern for '$($Element.Current.AutomationId)'."
    }
}

function Set-Slider($Window, [string]$Id, [double]$Value) {
    $element = Wait-Control $Window $Id
    $pattern = $element.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    $pattern.SetValue($Value)
}

function Set-Text($Window, [string]$Id, [string]$Value) {
    $element = Wait-Control $Window $Id
    $pattern = $element.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $pattern.SetValue($Value)
}

function Get-Text($Window, [string]$Id) {
    try { return (Wait-Control $Window $Id).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
    catch [Windows.Automation.ElementNotAvailableException] {}
}

function Assert-ManualLocation($Window, [double]$Latitude, [double]$Longitude) {
    Invoke-Control (Wait-Control $Window 'OpenSettings')
    $culture = [Globalization.CultureInfo]::CurrentCulture
    $null = Wait-For 'Settings show the saved manual coordinates' {
        [pscustomobject]@{ Latitude = Get-Text $Window 'Latitude'; Longitude = Get-Text $Window 'Longitude' }
    } {
        param($location)
        $actualLatitude = [double]0
        $actualLongitude = [double]0
        $style = [Globalization.NumberStyles]::Float
        [double]::TryParse($location.Latitude, $style, $culture, [ref]$actualLatitude) -and
            [double]::TryParse($location.Longitude, $style, $culture, [ref]$actualLongitude) -and
            $actualLatitude -eq $Latitude -and $actualLongitude -eq $Longitude
    }
    Invoke-Control (Wait-Control $Window 'SettingsBack')
}

function Assert-PrivateStatusRedacted($Status) {
    foreach ($field in @('latitude', 'longitude', 'effectiveLocation', 'foregroundAppId', 'foregroundProcessId',
        'hostProcessId', 'activeApp', 'currentApp', 'appRules')) {
        Assert-True (!$Status.PSObject.Properties[$field]) "Default JSON status exposed '$field'."
    }
}

function Read-Swatch($Form, [int]$X = 48) {
    [Windows.Forms.Application]::DoEvents()
    $center = $Form.PointToScreen([Drawing.Point]::new($X, 48))
    return ,([RedlightAcceptance.Native]::ScreenPixel($center.X, $center.Y))
}

function New-Swatch($Screen, [string]$Title) {
    $area = $Screen.WorkingArea
    $form = [Windows.Forms.Form]::new()
    $form.Text = $Title
    $form.ShowInTaskbar = $false
    $form.FormBorderStyle = [Windows.Forms.FormBorderStyle]::None
    $form.AutoScaleMode = [Windows.Forms.AutoScaleMode]::None
    $form.BackColor = [Drawing.Color]::White
    $form.StartPosition = [Windows.Forms.FormStartPosition]::Manual
    $form.Bounds = [Drawing.Rectangle]::new($area.Left + 44, $area.Top + 44, 96, 96)
    return $form
}

function Open-PrimarySwatch($Form, $Screen, $Evidence) {
    $area = $Screen.WorkingArea
    $right = [Math]::Max($area.Left, $area.Right - $Form.Width - 44)
    $bottom = [Math]::Max($area.Top, $area.Bottom - $Form.Height - 44)
    $locations = @(
        $Form.Location
        [Drawing.Point]::new($Form.Left, $bottom)
        [Drawing.Point]::new([int]($area.Left + ($area.Width - $Form.Width) / 2), $Form.Top)
        [Drawing.Point]::new($right, $Form.Top)
    )
    $Form.Show()
    $Form.Activate()
    $Evidence.attempts = [Collections.Generic.List[object]]::new()
    foreach ($location in $locations) {
        $Form.Location = $location
        [Windows.Forms.Application]::DoEvents()
        $point = $Form.PointToScreen([Drawing.Point]::new(48, 48))
        Assert-Equal ([Windows.Forms.Screen]::FromPoint($point).DeviceName) $Screen.DeviceName 'Primary swatch click display'
        $hit = [RedlightAcceptance.Native]::HitWindow($point.X, $point.Y)
        $observation = [ordered]@{
            point = "$point"
            fixture = [RedlightAcceptance.Native]::DescribeWindow($Form.Handle)
            hit = [RedlightAcceptance.Native]::DescribeWindow($hit)
            foreground = [RedlightAcceptance.Native]::DescribeWindow([RedlightAcceptance.Native]::GetForegroundWindow())
        }
        $Evidence.attempts.Add($observation)
        if ([RedlightAcceptance.Native]::ClickSwatch($Form.Handle, $point.X, $point.Y)) { return $point }
    }
    $null = Wait-For 'The primary desktop swatch becomes exposed for input' {
        [Windows.Forms.Application]::DoEvents()
        $observation.hit = [RedlightAcceptance.Native]::DescribeWindow([RedlightAcceptance.Native]::HitWindow($point.X, $point.Y))
        $observation.foreground = [RedlightAcceptance.Native]::DescribeWindow([RedlightAcceptance.Native]::GetForegroundWindow())
        $observation.clicked = [RedlightAcceptance.Native]::ClickSwatch($Form.Handle, $point.X, $point.Y)
        $observation
    } { param($sample) $sample.clicked }
    return $point
}

function Read-IsolationSwatches {
    foreach ($fixture in @($swatch, $secondarySwatch)) {
        $source = if ($fixture -eq $swatch) { $primaryScreen.DeviceName } else { $secondaryScreen.DeviceName }
        foreach ($x in @(48, 84)) {
            $point = $fixture.PointToScreen([Drawing.Point]::new($x, 48))
            Assert-Equal ([Windows.Forms.Screen]::FromPoint($point).DeviceName) $source 'Swatch sample display'
        }
    }
    return [ordered]@{
        primaryWhite = Read-Swatch $swatch
        primaryColor = Read-Swatch $swatch 84
        secondaryWhite = Read-Swatch $secondarySwatch
        secondaryColor = Read-Swatch $secondarySwatch 84
        primaryGamma = [RedlightAcceptance.Native]::DisplayGamma($primaryScreen.DeviceName)
        secondaryGamma = [RedlightAcceptance.Native]::DisplayGamma($secondaryScreen.DeviceName)
    }
}

function Test-IsolationSwatches($Sample, [string]$PrimaryBackend) {
    $baseline = $results.displayIsolation.baseline
    if (($Sample.secondaryWhite -join ',') -ne ($baseline.secondaryWhite -join ',') -or
        ($Sample.secondaryColor -join ',') -ne ($baseline.secondaryColor -join ',') -or
        ($baseline.secondaryGamma.Count -eq 768 -and
            ($Sample.secondaryGamma -join ',') -ne ($baseline.secondaryGamma -join ','))) { return $false }
    $gammaMatches = ($Sample.primaryGamma -join ',') -eq ($baseline.primaryGamma -join ',')
    if ($PrimaryBackend -eq 'Windows SDR gamma ramp') {
        return $baseline.primaryGamma.Count -eq 768 -and $Sample.primaryGamma.Count -eq 768 -and !$gammaMatches
    }
    if ($baseline.primaryGamma.Count -eq 768 -and !$gammaMatches) { return $false }
    if ($PrimaryBackend) {
        $pixel = $Sample.primaryWhite
        return $pixel[0] -gt ($pixel[1] + 40) -and $pixel[1] -gt ($pixel[2] + 40)
    }
    return ($Sample.primaryWhite -join ',') -eq ($baseline.primaryWhite -join ',') -and
        ($Sample.primaryColor -join ',') -eq ($baseline.primaryColor -join ',')
}

function Wait-PrimaryOnly {
    return Wait-For 'Only the primary output reaches a settled tint' { Invoke-Redlight @('status') } {
        param($s) $s.on -and !$s.fading -and !$s.outputError -and
            @($s.displays | Where-Object enabled).Count -eq 1 -and
            @($s.outputReports | Where-Object { $_.key -eq $display.key -and $_.state -eq 'active' }).Count -eq 1 -and
            @($s.outputReports | Where-Object { $_.key -ne $display.key -and $_.state -in @('active', 'partial', 'error') }).Count -eq 0
    }
}

function Test-MainSliderDrag($Popup,[string]$Channel,[int[]]$Stops,[int]$Ceiling=100) {
    $slider = Wait-Control $Popup "Slider-$Channel"
    $range = $slider.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    function Read-DragGeometry {
        [ordered]@{ slider=$slider.Current.BoundingRectangle; popup=$Popup.Current.BoundingRectangle }
    }
    # UI Automation exposes the new mode before the 320 ms slide and native
    # popup resize finish. Wait for both bounds to stay still through a slide.
    $geometry = Read-DragGeometry
    $settling = [Diagnostics.Stopwatch]::StartNew()
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 100
        $current = Read-DragGeometry
        if ($current.slider -ne $geometry.slider -or $current.popup -ne $geometry.popup) {
            $geometry = $current
            $settling.Restart()
        }
        if ($timer.Elapsed.TotalSeconds -ge $TimeoutSeconds) {
            throw "Slider-$Channel bounds did not settle. Slider $($geometry.slider), popup $($geometry.popup)."
        }
    } while ($settling.ElapsedMilliseconds -lt 400)
    function TrackX([double]$Percent,$Geometry) {
        $inset = 7 * [RedlightAcceptance.Native]::GetDpiForWindow([IntPtr]::new($Popup.Current.NativeWindowHandle)) / 96
        $box = $Geometry.slider
        [int]($box.Left + $inset + $Percent / 100 * ($box.Width - 2 * $inset))
    }
    $y = [int]($geometry.slider.Top + $geometry.slider.Height/2)
    $initialValue = $range.Current.Value
    $x = TrackX $initialValue $geometry
    $samples = [Collections.Generic.List[object]]::new()
    $inkContrast = $center = $sampleY = $null
    try {
        Assert-True ([RedlightAcceptance.Native]::BeginDrag($slider.Current.ProcessId,$x,$y)) 'The slider must own the pointer at its current handle.'
        foreach ($stop in $Stops) {
            $end = TrackX $stop $geometry
            for ($step = 1; $step -le 8; $step++) {
                $next = [int]($x + ($end-$x) * $step/8)
                Assert-True ([RedlightAcceptance.Native]::DragTo($next,$y)) 'The live pointer move failed.'
                Start-Sleep -Milliseconds 15
                if ($Ceiling -lt 100) {
                    Assert-True ($range.Current.Value -le $Ceiling) 'The app Shift readout exceeded its Auto ceiling during a drag.'
                }
            }
            $x = $end
            $expected = [Math]::Min($stop,$Ceiling)
            $value = Wait-For 'Handle tracks the held pointer' { $range.Current.Value } {
                param($observed) [Math]::Abs($observed-$expected) -le 2
            }
            $samples.Add([ordered]@{ requested=$stop; shown=$value })
        }
        for ($tick = 0; $tick -lt 24; $tick++) {
            Start-Sleep -Milliseconds 100
            Assert-True ([Math]::Abs($range.Current.Value-$expected) -le 2) 'A refresh pulled the held slider away from the pointer.'
        }
        # The held grabber is drawn separately from the native RangeValue peer.
        # Its contrasting ink must be present over the fill at the reported value.
        $capture = Read-DragGeometry
        $center = TrackX $range.Current.Value $capture
        $sampleY = [int]($capture.slider.Top + $capture.slider.Height/2)
        $unit = $capture.popup.Width/300
        $fill = [RedlightAcceptance.Native]::ScreenPixel([int]($center-10*$unit),$sampleY)
        $inkContrast = 0
        for ($offset = -3; $offset -le 3; $offset++) {
            $ink = [RedlightAcceptance.Native]::ScreenPixel([int]($center+$offset*$unit),$sampleY)
            $delta = [Math]::Abs($ink[0]-$fill[0]) + [Math]::Abs($ink[1]-$fill[1]) + [Math]::Abs($ink[2]-$fill[2])
            $inkContrast = [Math]::Max($inkContrast,$delta)
        }
        Assert-True ($inkContrast -gt 40) 'The visible held grabber must move to the reported slider value.'
        if ($TrayScreenshotDirectory) {
            $directory = [IO.Directory]::CreateDirectory($TrayScreenshotDirectory).FullName
            Save-TrayScreenshot $Popup (Join-Path $directory "drag-$Channel-$expected.png")
        }
    } catch {
        $results.sliderDragFailure = [ordered]@{
            channel=$Channel; stops=$Stops; initialValue=$initialValue; shown=$range.Current.Value
            initialSlider=[string]$geometry.slider; initialPopup=[string]$geometry.popup
            currentSlider=[string]$slider.Current.BoundingRectangle; currentPopup=[string]$Popup.Current.BoundingRectangle
            contrast=$inkContrast; center=$center; sampleY=$sampleY; samples=$samples
        }
        if ($TrayScreenshotDirectory) {
            try {
                $directory = [IO.Directory]::CreateDirectory($TrayScreenshotDirectory).FullName
                Save-TrayScreenshot $Popup (Join-Path $directory "drag-$Channel-failure.png")
            } catch { $results.sliderDragFailure.screenshotError = $_.Exception.Message }
        }
        throw
    } finally { [RedlightAcceptance.Native]::EndDrag() }
    $settled = Wait-For 'Released host value matches the last physical drag point' { Invoke-Redlight @('status') } {
        param($s) [Math]::Abs($s.$Channel.target-$expected) -le 2
    }
    [ordered]@{ channel=$Channel; stops=$samples; grabberContrast=$inkContrast; released=$range.Current.Value; hostTarget=$settled.$Channel.target }
}

function Test-LimitEditorValues($Popup) {
    $prior = (Invoke-Redlight @('status')).limits.whitepoint
    try {
        $null = Invoke-Redlight @('limits','whitepoint','36','79')
        foreach ($side in 'high','low') {
            $upper = $side -eq 'high'
            $before = if ($upper) { 79 } else { 36 }
            $flag = Wait-Control $Popup "Limit-whitepoint-$side"
            $null = Wait-For 'The main control shows the expected limit' {
                $flag.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern).Current.Value
            } { param($value) $value -eq $before }
            $flag.SetFocus()
            Wait-PopupForeground $Popup
            [RedlightAcceptance.Native]::PressKey(0x0D)
            $editor = Wait-For "The $side limit editor takes focus" {
                [Windows.Automation.AutomationElement]::FocusedElement
            } { param($element) $element -and $element.Current.AutomationId -eq "EditLimit-whitepoint-$side" }
            $range = $editor.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
            $text = $editor.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
            Assert-Equal $range.Current.Minimum $(if ($upper) { 36 } else { 0 }) 'Edit limit numeric minimum'
            Assert-Equal $range.Current.Maximum $(if ($upper) { 100 } else { 80 }) 'Edit limit numeric maximum'
            Assert-True (!$range.Current.IsReadOnly) 'The numeric limit must remain writable.'
            Assert-Equal $text.Current.Value "$before%" 'Absolute limit value at focus'
            [RedlightAcceptance.Native]::PressKey(0x27)
            $next = $before + 1
            $null = Wait-For 'One arrow advances both numeric and formatted limit values' {
                $range.Current.Value -eq $next -and $text.Current.Value -eq "$next%"
            } { param($matchesValue) $matchesValue }
            [RedlightAcceptance.Native]::PressKey(0x09)
            $null = Wait-For 'Apply receives keyboard focus' {
                [Windows.Automation.AutomationElement]::FocusedElement.Current.AutomationId
            } { param($id) $id -eq "ApplyLimit-whitepoint-$side" }
            [RedlightAcceptance.Native]::PressKey(0x0D)
            $null = Wait-For 'Apply commits the edited bound' { (Invoke-Redlight @('status')).limits.whitepoint } {
                param($bounds) $bounds.max -eq 80 -and $bounds.min -eq $(if ($upper) { 36 } else { 37 })
            }
        }
    } finally {
        $null = Invoke-Redlight @('limits','whitepoint',[string]$prior.min,[string]$prior.max)
    }
}

function Test-SolarTint($Popup) {
    $prior = Invoke-Redlight @('status')
    $warm = $null
    $cool = $null
    function Capture-Plot {
        $chart = Wait-Control $Popup 'SolarArc'
        $rect = $chart.Current.BoundingRectangle
        Assert-True (!$chart.Current.IsOffscreen -and $rect.Width -gt 100 -and $rect.Height -gt 40) 'Solar plot must occupy visible screen space.'
        $bitmap = [Drawing.Bitmap]::new([int]$rect.Width,[int]$rect.Height)
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        try { $graphics.CopyFromScreen([int]$rect.Left,[int]$rect.Top,0,0,$bitmap.Size) }
        finally { $graphics.Dispose() }
        return $bitmap
    }
    function RgbDistance($a,$b) {
        [Math]::Abs([int]$a.R-$b.R)+[Math]::Abs([int]$a.G-$b.G)+[Math]::Abs([int]$a.B-$b.B)
    }
    try {
        $null = Invoke-Redlight @('off')
        $null = Wait-For 'Neutral desktop isolates the chart from the display filter' { Invoke-Redlight @('status') } {
            param($s) !$s.enabled -and !$s.fading
        }
        $null = Invoke-Redlight @('limits','color','20','20')
        $null = Wait-For 'Chart uses the warm fixed range' {
            (Wait-Control $Popup 'Limit-color-low').Current.ItemStatus
        } { param($text) $text -match '20%' }
        Start-Sleep -Milliseconds 450
        $warm = Capture-Plot
        $null = Invoke-Redlight @('limits','color','85','85')
        $null = Wait-For 'Chart uses the cool fixed range' {
            (Wait-Control $Popup 'Limit-color-low').Current.ItemStatus
        } { param($text) $text -match '85%' }
        Start-Sleep -Milliseconds 450
        $cool = Capture-Plot
        Assert-True ($warm.Size -eq $cool.Size) 'Changing a fixed color band preserves chart dimensions.'
        $found = 0
        # A curve segment contrasts with its local background in each frame and
        # changes color at the same coordinate. Ignore the clock-label region.
        $dy = [Math]::Max(3,[int]($warm.Height*0.06))
        foreach ($column in 1..16) {
            $x = [int]($warm.Width*$column/17)
            for ($y=$dy+1; $y -lt [int]($warm.Height*0.79); $y++) {
                $a = $warm.GetPixel($x,$y)
                $b = $cool.GetPixel($x,$y)
                if ((RgbDistance $a $b) -gt 24 -and
                    (RgbDistance $a ($warm.GetPixel($x,$y-$dy))) -gt 50 -and
                    (RgbDistance $b ($cool.GetPixel($x,$y-$dy))) -gt 50) {
                    $found++
                    break
                }
            }
        }
        if ($TrayScreenshotDirectory) {
            $dir = [IO.Directory]::CreateDirectory($TrayScreenshotDirectory).FullName
            $warm.Save((Join-Path $dir 'solar-fixed-20.png'),[Drawing.Imaging.ImageFormat]::Png)
            $cool.Save((Join-Path $dir 'solar-fixed-85.png'),[Drawing.Imaging.ImageFormat]::Png)
        }
        Assert-True ($found -ge 8) "The solar curve must stay visible and change tint across its width ($found of 16 columns)."
        [ordered]@{ changedVisibleColumns=$found; sampledColumns=16; capture='neutral desktop' }
    } finally {
        if ($warm) { $warm.Dispose() }
        if ($cool) { $cool.Dispose() }
        $null = Invoke-Redlight @('limits','color',[string]$prior.limits.color.min,[string]$prior.limits.color.max)
        if ($prior.enabled) { $null = Invoke-Redlight @('on') }
    }
}

function Test-DesktopMatrixBackend($Status) {
    @($Status.outputReports | Where-Object {
        $_.key -eq $display.key -and $_.state -eq 'active' -and $_.backend -eq 'Windows desktop-wide color transform'
    }).Count -eq 1
}

function Wait-DesktopMatrix([double]$Color, [double]$Whitepoint, [double]$Saturation = 100, [bool]$Inverted = $false) {
    $expected = [double[]]::new(25)
    $white = .25 + .75 * $Whitepoint / 100
    $gains = @($white, ($white * $Color / 100), ($white * [Math]::Max(0.0, 2 * $Color / 100 - 1)))
    $luma = @(.2126, .7152, .0722)
    foreach ($channel in 0..2) {
        foreach ($source in 0..2) {
            $value = $luma[$source] * (1 - $Saturation / 100)
            if ($source -eq $channel) { $value += $Saturation / 100 }
            if ($Inverted) { $value = -$value }
            $expected[5 * $source + $channel] = $value * $gains[$channel]
        }
        if ($Inverted) { $expected[20 + $channel] = $gains[$channel] }
    }
    $expected[18] = $expected[24] = 1
    Wait-For 'Independent Windows fullscreen color readback' { ,([RedlightAcceptance.Native]::DesktopColorMatrix()) } {
        param($matrix)
        if ($matrix.Count -ne 25) { return $false }
        foreach ($index in 0..24) {
            if ([Math]::Abs($matrix[$index] - $expected[$index]) -gt .0001) { return $false }
        }
        return $true
    }
}

function Get-WindowsSleepWakeEvents([long]$AfterRecord) {
    $query = "*[System[Provider[@Name='Microsoft-Windows-Kernel-Power'] and (EventID=42 or EventID=107 or EventID=506 or EventID=507) and EventRecordID>$AfterRecord]]"
    try { $events = @(Get-WinEvent -LogName System -FilterXPath $query -Oldest -ErrorAction Stop) }
    catch {
        if ($_.FullyQualifiedErrorId -like 'NoMatchingEventsFound,*') { return }
        throw
    }
    foreach ($event in $events) {
        $xml = [xml]$event.ToXml()
        $data = @{}
        foreach ($field in $xml.Event.EventData.Data) { $data[$field.Name] = $field.'#text' }
        [pscustomobject]@{
            recordId = $event.RecordId
            eventId = $event.Id
            utc = $event.TimeCreated.ToUniversalTime()
            effectiveState = $data.EffectiveState
            wakeFromState = $data.WakeFromState
            scenario = $data.ScenarioInstanceId
            scenarioV2 = $data.ScenarioInstanceIdV2
            boot = $data.BootId
        }
    }
}

function Find-WindowsSleepWake {
    param($Events)
    $entry = $null
    foreach ($event in $Events) {
        if ($event.eventId -in 42, 506) {
            $entry = $event
            continue
        }
        if (!$entry -or $event.recordId -le $entry.recordId -or $event.utc -lt $entry.utc) { continue }
        # SYSTEM_POWER_STATE values 2 through 4 are S1 through S3.
        if ($entry.eventId -eq 42 -and $event.eventId -eq 107 -and
            $entry.effectiveState -in '2', '3', '4' -and $event.wakeFromState -eq $entry.effectiveState) {
            return [ordered]@{ kind = 'S1-S3'; sleep = $entry; wake = $event }
        }
        if ($entry.eventId -eq 506 -and $event.eventId -eq 507 -and
            (!$entry.scenario -or !$event.scenario -or $entry.scenario -eq $event.scenario) -and
            (!$entry.scenarioV2 -or !$event.scenarioV2 -or $entry.scenarioV2 -eq $event.scenarioV2) -and
            (!$entry.boot -or !$event.boot -or $entry.boot -eq $event.boot)) {
            return [ordered]@{ kind = 'ModernStandby'; sleep = $entry; wake = $event }
        }
        $entry = $null
    }
}

function Get-SleepWakeOutputState($Status) {
    $output = @($Status.outputReports | Where-Object {
        $_.key -eq $display.key -and $_.state -eq 'active'
    })
    if (!$Status.running -or !$Status.enabled -or !$Status.on -or $Status.fading -or $Status.outputError -or
        $Status.color.target -ne 55 -or $Status.whitepoint.target -ne 85 -or $output.Count -ne 1) { return }
    $primaryDisplay = $Status.displays | Where-Object key -eq $display.key
    [ordered]@{
        displayKey = $output[0].key
        backend = $output[0].backend
        adaptive = $Status.adaptive
        preset = $Status.activePreset
        color = $Status.color.set
        whitepoint = $Status.whitepoint.set
        inverted = $primaryDisplay.inverted
        saturationEnabled = $Status.saturationEnabled
        saturation = $Status.saturation.target
        outputPreferences = $Status.outputPreferences
    }
}

function Test-SleepWakeHost([int]$ExpectedPid, [datetime]$ExpectedStart) {
    $hosts = @(Get-Process -Name Redlight.Host -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session)
    $hosts.Count -eq 1 -and $hosts[0].Id -eq $ExpectedPid -and $hosts[0].StartTime -eq $ExpectedStart -and
        [RedlightAcceptance.Native]::ProcessImage($hosts[0].Handle) -eq $hostExe
}

function Test-PhysicalSleepWake($Report) {
    $Report.state = 'unverified'
    try {
        $Report.systemLogWatermark = (Get-WinEvent -LogName System -MaxEvents 1 -ErrorAction Stop).RecordId
        Assert-True ($Report.systemLogWatermark -gt 0) 'The Windows System log did not provide a record watermark.'
    } catch {
        $Report.reason = "Windows System log unavailable: $($_.Exception.Message)"
        return
    }

    $Report.before = [ordered]@{
        hostPid = $runtime.Id
        hostStartUtc = $runtime.StartTime.ToUniversalTime()
        source = $primaryScreen.DeviceName
    }
    Assert-True (Test-SleepWakeHost $Report.before.hostPid $runtime.StartTime) 'The test host changed before Sleep.'
    $Report.before.settings = Wait-For 'Active settings before Sleep' {
        Get-SleepWakeOutputState (Invoke-Redlight @('status'))
    } { param($settings) $null -ne $settings }
    $backend = $Report.before.settings.backend
    if ($backend -eq 'Windows desktop-wide color transform') {
        $Report.measurement = 'Windows fullscreen color matrix'
        $Report.before.output = Wait-DesktopMatrix 55 85
    } elseif ($backend -eq 'Windows SDR gamma ramp') {
        $Report.measurement = 'Windows primary gamma ramp'
        $Report.before.output = Wait-For 'Active primary gamma ramp before Sleep' { ,([RedlightAcceptance.Native]::PrimaryGamma()) } {
            param($gamma) $gamma.Count -eq 768 -and ($gamma -join ',') -ne ($gammaBaseline -join ',')
        }
    } else {
        $Report.measurement = 'GDI CAPTUREBLT swatches'
        $Report.before.fixture = [ordered]@{}
        $null = Open-PrimarySwatch $swatch $primaryScreen $Report.before.fixture
        $Report.before.output = Wait-For 'Tinted desktop swatches before Sleep' { Read-TintSwatches } {
            param($sample)
            $sample.white[0] -gt ($sample.white[1] + 40) -and $sample.white[1] -gt ($sample.white[2] + 40) -and
                !(Test-Rgb $sample.white $results.capture.baseline 2)
        }
    }

    $Report.promptUtc = [datetime]::UtcNow
    $answer = Read-Host 'Use Start > Power > Sleep. Wake and unlock this PC, then return here and press Enter. Enter S to skip if Sleep is unavailable'
    $Report.returnUtc = [datetime]::UtcNow
    $Report.returnFixture = [ordered]@{}
    $null = Open-PrimarySwatch $swatch $primaryScreen $Report.returnFixture
    if ($answer -eq 's') {
        $Report.reason = 'The operator skipped Windows Sleep.'
        return
    }

    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        try {
            $Report.events = @(Get-WindowsSleepWakeEvents $Report.systemLogWatermark | Where-Object { $_.utc -ge $Report.promptUtc })
            $Report.transition = Find-WindowsSleepWake $Report.events
        } catch {
            $Report.reason = "Windows sleep/wake evidence could not be read: $($_.Exception.Message)"
            return
        }
        if ($Report.transition) { break }
        Start-Sleep -Milliseconds 500
    } while ($timer.Elapsed.TotalSeconds -lt 5)
    if (!$Report.transition) {
        $Report.reason = 'Windows System log did not confirm an S1-S3 or Modern Standby entry and exit after the prompt.'
        return
    }

    Assert-True (Test-SleepWakeHost $Report.before.hostPid $runtime.StartTime) 'The test host changed across Sleep.'
    Assert-Equal ([Windows.Forms.Screen]::PrimaryScreen.DeviceName) $Report.before.source 'Primary Windows source after Sleep'
    $Report.after = [ordered]@{
        hostPid = $runtime.Id
        hostStartUtc = $runtime.StartTime.ToUniversalTime()
        source = [Windows.Forms.Screen]::PrimaryScreen.DeviceName
    }
    $expectedSettings = ConvertTo-Json -InputObject $Report.before.settings -Depth 8 -Compress
    $Report.after.settings = Wait-For 'Same active settings after Sleep' {
        Get-SleepWakeOutputState (Invoke-Redlight @('status'))
    } {
        param($settings) $settings -and (ConvertTo-Json -InputObject $settings -Depth 8 -Compress) -ceq $expectedSettings
    }
    if ($backend -eq 'Windows desktop-wide color transform') {
        $Report.after.output = Wait-DesktopMatrix 55 85
    } elseif ($backend -eq 'Windows SDR gamma ramp') {
        $Report.after.output = Wait-For 'Same active primary gamma ramp after Sleep' { ,([RedlightAcceptance.Native]::PrimaryGamma()) } {
            param($gamma) ($gamma -join ',') -eq ($Report.before.output -join ',')
        }
    } else {
        $Report.after.output = Wait-For 'Same tinted desktop swatches after Sleep' { Read-TintSwatches } {
            param($sample) (Test-Rgb $sample.white $Report.before.output.white 2) -and
                (Test-Rgb $sample.color $Report.before.output.color 2) -and (Test-Rgb $sample.black $Report.before.output.black 2)
        }
    }
    Assert-True (Test-SleepWakeHost $Report.before.hostPid $runtime.StartTime) 'The test host changed during post-Sleep measurements.'
    if ($secondarySwatch) {
        $Report.after.isolation = Wait-For 'Primary tint leaves secondary swatch unchanged after Sleep' { Read-IsolationSwatches } {
            param($sample) Test-IsolationSwatches $sample $backend
        }
    }
    $Report.state = 'passed'
}

function Test-TrayFilteredPixels($Form, $Report) {
    # Compare the same input color on either side of the popup. This works for
    # both renderer transfer functions and both Ember themes without a golden PNG.
    function Read-Pair($Popup) {
        $bounds = $Popup.Current.BoundingRectangle
        $header = (Wait-Control $Popup 'Master').Current.BoundingRectangle
        $x = [int]($bounds.Left + $bounds.Width / 2)
        $y = [int]($header.Top + $header.Height / 2)
        [ordered]@{
            menu = [RedlightAcceptance.Native]::ScreenPixel($x,$y)
            adjacent = Read-Swatch $Form
            menuPoint = @($x,$y)
        }
    }

    function Difference($First,$Second) {
        [Math]::Max([Math]::Abs($First[0]-$Second[0]),
            [Math]::Max([Math]::Abs($First[1]-$Second[1]),[Math]::Abs($First[2]-$Second[2])))
    }

    function Wait-Matched($Popup,[bool]$Filtered) {
        Wait-For "Popup and adjacent fixture both show the expected filter state ($Filtered)" {
            Read-Pair $Popup
        } {
            param($pair)
            $change = Difference $pair.adjacent $baseline
            (Difference $pair.menu $pair.adjacent) -le 4 -and
                (($Filtered -and $change -ge 8) -or (!$Filtered -and $change -le 2))
        }
    }

    function Click-Outside {
        $prior = [int]$Form.Tag
        $outside = $Form.PointToScreen([Drawing.Point]::new(48,48))
        Assert-True ([RedlightAcceptance.Native]::ClickSwatch($Form.Handle,$outside.X,$outside.Y)) 'The adjacent swatch must receive the physical click.'
        Wait-TrayHidden 'Outside click dismisses the filtered popup'
        $null = Wait-For 'Adjacent swatch received the click and owns foreground' {
            [Windows.Forms.Application]::DoEvents()
            [int]$Form.Tag -gt $prior -and [RedlightAcceptance.Native]::GetForegroundWindow() -eq $Form.Handle
        } { param($received) $received }
    }

    function Click-Master($Popup) {
        $button = (Wait-Control $Popup 'Master').Current.BoundingRectangle
        $clickX = [int]($button.Left+$button.Width/2)
        $clickY = [int]($button.Top+$button.Height/2)
        Assert-True ($overlap.Bounds.Contains($clickX,$clickY)) 'The tested switch must overlap the topmost fixture.'
        Assert-True ([RedlightAcceptance.Native]::ClickProcess($Popup.Current.ProcessId,$clickX,$clickY)) 'The popup must receive the physical master-switch click over the topmost fixture.'
    }

    $state = Invoke-Redlight @('off')
    Assert-True (!$state.outputPreferences.excludeCompositorFromCapture) 'Filtered pixel measurement requires capture inclusion.'
    $oldBounds = $Form.Bounds
    $oldColor = $Form.BackColor
    $overlap = $null
    try {
        $null = Wait-For 'Tint settles off for the popup baseline' { Invoke-Redlight @('status') } { param($s) !$s.on -and !$s.fading }
        $popup = Open-FromTray
        $bounds = $popup.Current.BoundingRectangle
        $screen = [Windows.Forms.Screen]::FromHandle([IntPtr]::new($popup.Current.NativeWindowHandle))
        $area = $screen.WorkingArea
        $x = [Math]::Max($area.Left,[Math]::Min([int]$bounds.Left,$area.Right-$Form.Width))
        $y = [Math]::Max($area.Top,[Math]::Min([int]$bounds.Top,$area.Bottom-$Form.Height))
        $candidates = @(
            [Drawing.Point]::new([int]$bounds.Left-$Form.Width-12,$y)
            [Drawing.Point]::new([int]$bounds.Right+12,$y)
            [Drawing.Point]::new($x,[int]$bounds.Top-$Form.Height-12)
            [Drawing.Point]::new($x,[int]$bounds.Bottom+12)
        )
        $location = $candidates | Where-Object { $area.Contains([Drawing.Rectangle]::new($_,$Form.Size)) } | Select-Object -First 1
        Assert-True ($null -ne $location) 'Adjacent sample must fit on the display that owns the popup.'
        $Form.Location = $location
        $Report.display = $screen.DeviceName
        $baseline = (Read-Pair $popup).menu
        $Form.BackColor = [Drawing.Color]::FromArgb($baseline[0],$baseline[1],$baseline[2])
        $Form.Refresh()
        $Report.baseline = Wait-Matched $popup $false
        Press-TrayEscape $popup

        # Cover the observed header, including both the sample pixel and the
        # master switch, while leaving the notification icon and adjacent form free.
        $overlap = New-Swatch $screen 'Redlight topmost overlap fixture'
        $overlap.BackColor = [Drawing.Color]::Magenta
        $overlap.Bounds = [Drawing.Rectangle]::new([int]$bounds.Left,[int]$bounds.Top,[int]$bounds.Width,
            [Math]::Min([int]$bounds.Height,[Math]::Max(80,2*($Report.baseline.menuPoint[1]-[int]$bounds.Top))))
        $overlap.TopMost = $true
        $overlap.Tag = 0
        $overlap.Add_Click({ param($sender,$eventArgs) $sender.Tag = [int]$sender.Tag + 1 })
        $overlap.Show()
        $overlap.Activate()
        [Windows.Forms.Application]::DoEvents()
        $sampleX,$sampleY = $Report.baseline.menuPoint
        Assert-True ([RedlightAcceptance.Native]::ClickSwatch($overlap.Handle,$sampleX,$sampleY)) 'The topmost fixture must own the future popup sample point.'
        $null = Wait-For 'Topmost fixture receives a real click before opening the popup' {
            [Windows.Forms.Application]::DoEvents()
            [int]$overlap.Tag
        } { param($count) $count -gt 0 }
        $Report.overlapBaseline = [RedlightAcceptance.Native]::ScreenPixel($sampleX,$sampleY)
        Assert-True ((Difference $Report.overlapBaseline @(255,0,255)) -le 2) 'The overlapping magenta window must be visible before opening.'
        $popup = Open-FromTray
        $Report.openOverTopmostOff = Wait-Matched $popup $false
        Click-Master $popup
        $null = Wait-For 'Physical click reaches the neutral popup above a topmost window' { Invoke-Redlight @('status') } {
            param($s) $s.enabled -and $s.on -and !$s.fading
        }
        $Report.enabledOverTopmost = Wait-Matched $popup $true
        Click-Outside
        $null = Wait-For 'Adjacent fixture shows the active tint before opening the tray' { Read-Swatch $Form } {
            param($rgb) (Difference $rgb $baseline) -ge 8
        }
        foreach ($opening in 'firstOpen','reopened') {
            $popup = Open-FromTray
            $Report[$opening] = Wait-Matched $popup $true
            Start-Sleep -Milliseconds 450
            $settled = Read-Pair $popup
            $Report[$opening + 'Settled'] = $settled
            Assert-True ((Difference $settled.menu $settled.adjacent) -le 4 -and
                (Difference $settled.adjacent $baseline) -ge 8) 'The filter must remain above the activated popup.'
            Wait-PopupForeground $popup 'Filtered popup foreground'
            if ($opening -eq 'firstOpen') { Click-Outside }
        }
        Click-Master $popup
        $null = Wait-For 'Physical master click switches off output' { Invoke-Redlight @('status') } { param($s) !$s.enabled -and !$s.fading }
        $Report.afterOff = Wait-Matched $popup $false
        Click-Outside
        $Report.passed = $true
    } finally {
        if ($overlap) { $overlap.Dispose() }
        $Form.BackColor = $oldColor
        $Form.Bounds = $oldBounds
        $Form.Refresh()
        $null = Invoke-Redlight @('on')
    }
}

function Wait-TintBackend([string]$Backend, [bool]$ExcludeFromCapture) {
    Wait-For "Active '$Backend' with capture exclusion $ExcludeFromCapture" { Invoke-Redlight @('status') } {
        param($state)
        $state.on -and !$state.fading -and !$state.outputError -and
            $state.outputPreferences.excludeCompositorFromCapture -eq $ExcludeFromCapture -and
            @($state.outputReports | Where-Object {
                $_.key -eq $display.key -and $_.backend -eq $Backend -and $_.state -eq 'active'
            }).Count -eq 1
    }
}

function Read-TintSwatches {
    [ordered]@{
        white = Read-Swatch $swatch
        color = Read-Swatch $swatch 84
        black = Read-Swatch $swatch 12
    }
}

function Test-Rgb($Actual, $Expected, [int]$Tolerance) {
    for ($channel = 0; $channel -lt 3; $channel++) {
        if ([Math]::Abs($Actual[$channel] - $Expected[$channel]) -gt $Tolerance) { return $false }
    }
    return $true
}

function Wait-RetainedSwatches {
    # 55% color, 85% white point and the retained tint's 217/255 opacity limit.
    Wait-For 'Retained tint blends over white, colored and black swatches' { Read-TintSwatches } {
        param($samples)
        (Test-Rgb $samples.white @(226,125,38) 4) -and
            (Test-Rgb $samples.color @(221,94,14) 4) -and
            (Test-Rgb $samples.black @(188,87,0) 4)
    }
}

function Test-RetainedTint([string]$Backend, [bool]$SupportsCompositor, $Report) {
    $Report.included = Wait-RetainedSwatches
    $popup = Open-FromTray
    Invoke-Control (Wait-Control $popup 'OpenSettings')
    Invoke-Control (Wait-Control $popup 'Settings-diagnostics')

    Invoke-Control (Wait-Control $popup 'ExcludeCompositorFromCapture')
    $Report.excludedOutput = (Wait-TintBackend $Backend $true).outputReports
    $Report.excluded = Wait-For 'Capture exclusion shows the original swatches' { Read-TintSwatches } {
        param($samples)
        (Test-Rgb $samples.white $results.capture.baseline 2) -and
            (Test-Rgb $samples.color $results.capture.colorPatch 2) -and
            (Test-Rgb $samples.black @(0,0,0) 2)
    }
    Invoke-Control (Wait-Control $popup 'ExcludeCompositorFromCapture')
    $null = Wait-TintBackend $Backend $false
    $Report.includedAgain = Wait-RetainedSwatches

    if ($SupportsCompositor) {
        Invoke-Control (Wait-Control $popup 'UseMonitorCompositor')
        $Report.explicitCompositor = (Wait-TintBackend 'Windows per-display compositor' $false).outputReports
        $Report.explicitCompositorBlack = Wait-For 'The per-display compositor preserves black' { Read-Swatch $swatch 12 } {
            param($pixel) Test-Rgb $pixel @(0,0,0) 8
        }
        Invoke-Control (Wait-Control $popup 'UseMonitorCompositor')
        $restored = Wait-TintBackend $Backend $false
        Assert-True ($null -eq $restored.outputPreferences.useMonitorCompositor) 'Expected automatic output after releasing the compositor preference.'
        $Report.restoredAutomaticOutput = $restored.outputReports
        $Report.restoredAutomatic = Wait-RetainedSwatches
    } else {
        $Report.explicitCompositorSkipped = 'The primary display did not expose per-display compositor capabilities.'
    }
    if ($Backend -eq $gpuTintBackend) {
        Invoke-Control (Wait-Control $popup 'UseLayeredTintOnly')
        $layered = Wait-TintBackend $layeredBackend $false
        Assert-Equal $layered.outputPreferences.useMonitorCompositor $false 'Layered-only preference'
        $Report.layeredOnlyOutput = $layered.outputReports
        $Report.layeredOnly = Wait-RetainedSwatches
        Invoke-Control (Wait-Control $popup 'UseAutomaticCompositor')
        $Report.restoredAfterLayeredOnly = (Wait-TintBackend $Backend $false).outputReports
        $null = Wait-RetainedSwatches
    }
    Press-TrayEscape $popup
}

function Measure-Idle($HostProcess, $ShellProcess) {
    if ($CollectDiagnostics) { $gpuBefore = Get-GpuEngineSample $HostProcess $ShellProcess }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $before = @($HostProcess, $ShellProcess) | ForEach-Object {
        $_.Refresh()
        $_.TotalProcessorTime.TotalMilliseconds
    }
    Start-Sleep -Seconds 5
    $after = @($HostProcess, $ShellProcess) | ForEach-Object {
        $_.Refresh()
        $_.TotalProcessorTime.TotalMilliseconds
    }
    $idle = [ordered]@{
        sampleMs = [Math]::Round($watch.Elapsed.TotalMilliseconds, 2)
        hostCpuMs = [Math]::Round($after[0] - $before[0], 2)
        shellCpuMs = [Math]::Round($after[1] - $before[1], 2)
        hostWorkingSetBytes = $HostProcess.WorkingSet64
        shellWorkingSetBytes = $ShellProcess.WorkingSet64
        hostPrivateBytes = $HostProcess.PrivateMemorySize64
        shellPrivateBytes = $ShellProcess.PrivateMemorySize64
    }
    if ($CollectDiagnostics) {
        $idle.gpu = Compare-GpuEngineSamples $gpuBefore (Get-GpuEngineSample $HostProcess $ShellProcess)
    }
    return $idle
}

function Restore-Appearance {
    try { $null = Invoke-Redlight @('appearance', $restoreAppearance) }
    finally {
        foreach ($name in $themeNames) {
            if ($originalTheme.ContainsKey($name)) {
                Set-ItemProperty -LiteralPath $themePath -Name $name -Value $originalTheme[$name]
            } else {
                Remove-ItemProperty -LiteralPath $themePath -Name $name -ErrorAction SilentlyContinue
            }
        }
        [RedlightAcceptance.Native]::RefreshTheme()
    }
}

function Remember-Appearance($Status) {
    $script:restoreAppearance = $Status.appearance
    $originalTheme.Clear()
    if (-not (Test-Path -LiteralPath $themePath)) { return }
    $themeKey = Get-Item -LiteralPath $themePath
    try {
        foreach ($name in $themeNames) {
            $value = $themeKey.GetValue($name, $null)
            if ($null -ne $value) { $originalTheme[$name] = $value }
        }
    }
    finally { $themeKey.Dispose() }
}

$exe = (Resolve-Path -LiteralPath $Executable).ProviderPath
$package = Split-Path $exe
$cli = Join-Path $package 'redlight.exe'
$hostExe = Join-Path $package 'Redlight.Host.exe'
$machines = @{ ARM64 = 0xAA64; x64 = 0x8664 }
$processorTypes = @{ ARM64 = 12; x64 = 9 }
$hostProcessor = Get-CimInstance Win32_Processor | Select-Object -First 1
Assert-Equal $hostProcessor.Architecture $processorTypes[$HostArchitecture] 'Win32_Processor.Architecture'
foreach ($binary in @($exe, $cli, $hostExe)) {
    Assert-Equal (Get-ImageMachine $binary) $machines[$Architecture] "$binary architecture"
}
$session = [Diagnostics.Process]::GetCurrentProcess().SessionId
Assert-True ($session -ne 0 -and [Environment]::UserInteractive) 'Run in an interactive Windows desktop session.'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    $principal = [Security.Principal.WindowsPrincipal]::new($identity)
    if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Run this test from an unelevated Windows PowerShell window. The Redlight host rejects administrator tokens.'
    }
} finally { $identity.Dispose() }
$competing = @(Get-Process -Name Redlight.Host, RedlightShell -ErrorAction SilentlyContinue |
    Where-Object { $_.SessionId -eq $session })
Assert-True ($competing.Count -eq 0) 'Exit any existing Redlight host and shell in this session before testing.'

$windows = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$layeredBackend = 'Win32 layered overlay'
$gpuTintBackend = 'DirectComposition tint overlay'
$automaticTintBackend = switch ($ExpectedTintBackend) {
    'DirectComposition' { $gpuTintBackend }
    'Layered' { $layeredBackend }
}
$results = [ordered]@{
    passed = $false
    windows = $windows.DisplayVersion
    osBuild = "$($windows.CurrentBuildNumber).$($windows.UBR)"
    architecture = $Architecture
    hostArchitecture = $HostArchitecture
    imagePath = $exe
    commands = [Collections.Generic.List[object]]::new()
}
$previousProfile = $env:REDLIGHT_PROFILE_DIR
$previousGammaPreference = $env:REDLIGHT_WINDOWS_SDR_GAMMA
$previousMatrixPreference = $env:REDLIGHT_WINDOWS_DESKTOP_TRANSFORM
if ($ExpectedTintBackend -or $RequireAutomaticCompositor -or $TrayFilterOnly -or $ExerciseDisplayIsolation) {
    # These scenarios measure software tint in screenshots or exercise a specific presenter.
    $env:REDLIGHT_WINDOWS_SDR_GAMMA = '0'
    if ($ExpectedTintBackend -or $RequireAutomaticCompositor -or $TrayFilterOnly) {
        $env:REDLIGHT_WINDOWS_DESKTOP_TRANSFORM = '0'
    }
}
$profileRoot = Join-Path ([IO.Path]::GetTempPath()) ("Redlight.Acceptance." + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($profileRoot)
$env:REDLIGHT_PROFILE_DIR = $profileRoot
$shell = $null
$runtime = $null
$swatch = $null
$secondarySwatch = $null
$previousDpiContext = [IntPtr]::Zero
$previousExecutionState = 0
$restoreAppearance = $null
$themePath = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize'
$themeNames = @('AppsUseLightTheme', 'SystemUsesLightTheme')
$originalTheme = @{}
try {
    # Keep the interactive fixture awake even when the VM runner is otherwise idle.
    $previousExecutionState = [RedlightAcceptance.Native]::KeepDisplayAwake()
    Assert-True ($previousExecutionState -ne 0) 'Windows refused the interactive display wake request.'
    $previousDpiContext = [RedlightAcceptance.Native]::SetThreadDpiAwarenessContext([IntPtr]::new(-4))
    Assert-True ($previousDpiContext -ne [IntPtr]::Zero) 'The test could not enter Per-Monitor V2 DPI awareness.'
    $cold = [Diagnostics.Stopwatch]::StartNew()
    $shell = Start-Redlight
    $masterId = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::AutomationIdProperty, 'Master')
    $engineStatusId = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::AutomationIdProperty, 'EngineStatus')
    $shellPid = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::ProcessIdProperty, $shell.Id)
    $ready = Wait-For 'Visible Redlight popup with enabled Master control' {
        # WinUI can replace the first top-level window before its controls are ready.
        $windowsForProcess = [Windows.Automation.AutomationElement]::RootElement.FindAll(
            [Windows.Automation.TreeScope]::Children, $shellPid)
        $candidates = @((Get-ShellWindow $shell)) + @($windowsForProcess | ForEach-Object { $_ })
        $unready = [Collections.Generic.List[object]]::new()
        foreach ($candidate in $candidates) {
            if (!$candidate) { continue }
            try {
                $info = $candidate.Current
                $master = $candidate.FindFirst([Windows.Automation.TreeScope]::Descendants, $masterId)
                if ($info.Name -eq 'Redlight' -and !$info.IsOffscreen -and $master -and $master.Current.IsEnabled) {
                    return [pscustomobject]@{ Window = $candidate }
                }
                $engine = $candidate.FindFirst([Windows.Automation.TreeScope]::Descendants, $engineStatusId)
                $unready.Add([pscustomobject]@{
                    Title = $info.Name
                    Offscreen = $info.IsOffscreen
                    Bounds = $info.BoundingRectangle.ToString()
                    MasterFound = $null -ne $master
                    MasterEnabled = $(if ($master) { $master.Current.IsEnabled })
                    EngineStatus = $(if ($engine) { $engine.Current.Name })
                })
            } catch [Windows.Automation.ElementNotAvailableException] {
                # Query the replacement window on the next poll.
            }
        }
        [pscustomobject]@{ ProcessId = $shell.Id; Windows = $unready.ToArray() }
    } { param($state) $null -ne $state.Window }
    $window = $ready.Window
    $results.windowObservedMs = $cold.ElapsedMilliseconds
    Assert-Equal $window.Current.Name 'Redlight' 'Window title'
    Assert-Equal $window.Current.ProcessId $shell.Id 'Window PID'
    $null = Wait-Control $window 'Master'
    $initial = Invoke-Redlight @('status')
    Assert-True ($initial.running -and @($initial.displays).Count -ge 1) 'Expected a running host with a display.'
    # WindowsDisplayOutput sorts the primary descriptor first.
    $display = @($initial.displays)[0]
    $results.responsiveMs = $cold.ElapsedMilliseconds
    $results.initial = $initial
    if ($RequireDesktopColorTransform) {
        Assert-True ($initial.outputPreferences.preferSdrGamma -and $initial.outputPreferences.allowDesktopColorTransform -and
            $null -ne $initial.outputPreferences.PSObject.Properties['useMonitorCompositor'] -and
            $null -eq $initial.outputPreferences.useMonitorCompositor) 'The strict matrix test requires the stock renderer preferences.'
    }
    if ($ExpectedTintBackend) {
        Assert-True ($null -eq $initial.outputPreferences.useMonitorCompositor) 'Retained tint checks require automatic output.'
    }
    if ($RequireAutomaticCompositor) {
        Assert-True ($null -ne $initial.outputPreferences.PSObject.Properties['useMonitorCompositor'] -and
            $null -eq $initial.outputPreferences.useMonitorCompositor) 'Expected a fresh profile with automatic output.'
        $primaryInitialOutput = $initial.outputReports | Where-Object { $_.key -eq $display.key }
        Assert-True ($initial.capabilities.saturation -and $initial.capabilities.perDisplayInvert -and
            $primaryInitialOutput.supportsSaturation -and $primaryInitialOutput.supportsInvert) 'Native automatic output did not expose saturation and inversion.'
    }
    $supportsCaptureExclusion = [int]$windows.CurrentBuildNumber -ge 19041
    if ($ExpectedTintBackend) {
        Assert-True $supportsCaptureExclusion 'Retained tint checks require Windows capture exclusion support.'
    }
    Assert-Equal $initial.outputPreferences.preferSdrGamma ($env:REDLIGHT_WINDOWS_SDR_GAMMA -ne '0') 'New profile SDR gamma preference'
    Assert-Equal $initial.outputPreferences.excludeCompositorFromCapture $supportsCaptureExclusion 'New profile capture preference'
    if ($supportsCaptureExclusion) {
        # The remaining baseline measurements intentionally sample the filtered desktop.
        Invoke-Control (Wait-Control $window 'OpenSettings')
        Invoke-Control (Wait-Control $window 'Settings-diagnostics')
        Invoke-Control (Wait-Control $window 'ExcludeCompositorFromCapture')
        $null = Wait-For 'Enable capture inclusion for color measurements' { Invoke-Redlight @('status') } {
            param($s) !$s.outputPreferences.excludeCompositorFromCapture
        }
        Invoke-Control (Wait-Control $window 'SettingsBack')
        Invoke-Control (Wait-Control $window 'SettingsBack')
    }
    $runtime = Get-Process -Name Redlight.Host | Where-Object { $_.SessionId -eq $session }
    Assert-True (@($runtime).Count -eq 1) 'Expected one host after shell launch.'
    Assert-Equal ([RedlightAcceptance.Native]::ProcessImage($shell.Handle)) $exe 'Running shell executable'
    Assert-Equal ([RedlightAcceptance.Native]::ProcessImage($runtime.Handle)) $hostExe 'Running host executable'
    $results.processes = [ordered]@{}
    foreach ($process in @($shell, $runtime)) {
        $machine, $native, $queriedMachine, $queryError = [RedlightAcceptance.Native]::ProcessMachines($process.Handle)
        $actualImageMachine = Get-ImageMachine ([RedlightAcceptance.Native]::ProcessImage($process.Handle))
        $effectiveMachine = if ($queriedMachine) { $queriedMachine } elseif ($machine) { $machine } else { $actualImageMachine }
        $results.processes[$process.ProcessName] = [ordered]@{
            pid = $process.Id
            imageMachine = '0x{0:X4}' -f $actualImageMachine
            wow64ProcessMachine = '0x{0:X4}' -f $machine
            processMachineTypeInfo = '0x{0:X4}' -f $queriedMachine
            processMachineTypeInfoError = $queryError
            effectiveMachine = '0x{0:X4}' -f $effectiveMachine
            nativeMachine = '0x{0:X4}' -f $native
        }
        Assert-Equal $native $machines[$HostArchitecture] 'Running process host architecture'
        Assert-Equal $effectiveMachine $machines[$Architecture] 'Running process effective architecture'
    }

    $null = Invoke-Redlight @('adaptive', 'off')
    $null = Invoke-Redlight @('off')
    $null = Invoke-Redlight @('display', 'all', 'on')

    $primaryScreen = [Windows.Forms.Screen]::PrimaryScreen
    $surfaceDisplay = $null
    if ($ObserveWindowsSurfaces) {
        # Enabling the display also enables the global effect. Return to explicit Off for the visual baseline.
        $null = Invoke-Redlight @('off')
        $results.windowsSurfaces = New-RedlightSurfaceObservation
        $surfaceDisplay = Get-RedlightSurfaceDisplay @([RedlightAcceptance.HdrProfileProbe]::Read()) `
            $primaryScreen.DeviceName 'sdr' $display.key
        if (!$surfaceDisplay) {
            $results.windowsSurfaces.reason = 'Windows did not confirm the primary SDR swatch and output on a stable monitor or duplicate group.'
            Write-Warning $results.windowsSurfaces.reason
        } elseif (Select-RedlightSurfaceWitnesses $results.windowsSurfaces $surfaceDisplay $display.key) {
            Read-RedlightSurfaceObservation $results.windowsSurfaces 'neutral' -SettleSeconds $TimeoutSeconds -Verify {
                $status = Invoke-Redlight @('status')
                $status.running -and !$status.on -and !$status.fading -and !$status.outputError -and
                    @($status.outputReports | Where-Object { $_.state -in @('active', 'partial') }).Count -eq 0 -and
                    (Test-RedlightSurfaceDisplay @([RedlightAcceptance.HdrProfileProbe]::Read()) $surfaceDisplay $display.key)
            }
        } else {
            $surfaceDisplay = $null
        }
    }
    $swatch = New-Swatch $primaryScreen 'Redlight output test swatch'
    $swatch.Tag = 0
    $swatch.Add_Click({ param($sender, $eventArgs) $sender.Tag = [int]$sender.Tag + 1 })
    $colored = [Windows.Forms.Panel]::new()
    $colored.BackColor = [Drawing.Color]::FromArgb(224, 48, 96)
    $colored.Bounds = [Drawing.Rectangle]::new(70, 0, 26, 96)
    $swatch.Controls.Add($colored)
    $black = [Windows.Forms.Panel]::new()
    $black.BackColor = [Drawing.Color]::Black
    $black.Bounds = [Drawing.Rectangle]::new(0, 0, 26, 96)
    $swatch.Controls.Add($black)
    $results.capture = [ordered]@{ fixture = [ordered]@{} }
    $point = Open-PrimarySwatch $swatch $primaryScreen $results.capture.fixture
    $null = Wait-For 'Swatch gains focus' {
        [Windows.Forms.Application]::DoEvents()
        [RedlightAcceptance.Native]::GetForegroundWindow()
    } {
        param($hwnd) $hwnd -eq $swatch.Handle
    }
    $null = Wait-For 'Awake desktop sends input to the controlled swatch' {
        [Windows.Forms.Application]::DoEvents()
        [int]$swatch.Tag
    } { param($count) $count -gt 0 }
    $results.capture.baseline = Wait-For 'Untinted white CAPTUREBLT pixel' { Read-Swatch $swatch } {
        param($pixel) $pixel[0] -ge 248 -and $pixel[1] -ge 248 -and $pixel[2] -ge 248
    }
    $results.capture.colorPatch = Wait-For 'Untinted colored CAPTUREBLT pixel' { Read-Swatch $swatch 84 } {
        param($pixel) $pixel[0] -gt 175 -and $pixel[1] -lt 75 -and $pixel[2] -gt 75
    }
    $gammaBaseline = [RedlightAcceptance.Native]::PrimaryGamma()

    if ($ExerciseDisplayIsolation) {
        $results.displayIsolation = [ordered]@{ state = 'failed'; measurement = 'GDI CAPTUREBLT desktop pixels' }
        $secondaryScreen = $null
        $screens = [Windows.Forms.Screen]::AllScreens
        if ($screens.Count -lt 2) {
            $results.displayIsolation.reason = 'Fewer than two extended desktop sources are visible.'
        } else {
            try {
                $sdrSources = [RedlightAcceptance.Native]::ExtendedSdrSources()
                if ($primaryScreen.DeviceName -in $sdrSources) {
                    $secondaryScreen = $screens | Where-Object {
                        !$_.Primary -and $_.DeviceName -in $sdrSources -and
                            !($_.Bounds.IntersectsWith($primaryScreen.Bounds))
                    } | Sort-Object DeviceName | Select-Object -First 1
                }
                if (!$secondaryScreen) {
                    $results.displayIsolation.reason = 'Windows did not confirm a primary and a separate secondary SDR source.'
                }
            } catch {
                $results.displayIsolation.reason = "Active SDR sources could not be determined. $($_.Exception.Message)"
            }
        }
        if (!$secondaryScreen) {
            $results.displayIsolation.state = 'skipped'
        } else {
            $results.displayIsolation.primary = $primaryScreen.DeviceName
            $results.displayIsolation.primaryKey = $display.key
            $results.displayIsolation.secondary = $secondaryScreen.DeviceName
            $secondarySwatch = New-Swatch $secondaryScreen 'Redlight secondary output test swatch'
            $secondaryPatch = [Windows.Forms.Panel]::new()
            $secondaryPatch.BackColor = $colored.BackColor
            $secondaryPatch.Bounds = $colored.Bounds
            $secondarySwatch.Controls.Add($secondaryPatch)
            $secondarySwatch.Show()
            $swatch.Activate()
            $results.displayIsolation.baseline = Wait-For 'Both untinted swatches are visible' { Read-IsolationSwatches } {
                param($sample)
                ($sample.primaryWhite -join ',') -eq ($results.capture.baseline -join ',') -and
                    ($sample.primaryColor -join ',') -eq ($results.capture.colorPatch -join ',') -and
                    @($sample.secondaryWhite | Where-Object { $_ -lt 248 }).Count -eq 0 -and
                    $sample.secondaryColor[0] -gt 175 -and $sample.secondaryColor[1] -lt 75 -and $sample.secondaryColor[2] -gt 75
            }
            $null = Invoke-Redlight @('display', 'all', 'off')
            $null = Invoke-Redlight @('color', '55')
            $null = Invoke-Redlight @('whitepoint', '85')
            $null = Invoke-Redlight @('display', [string]$display.number, 'on')
            $isolation = Wait-PrimaryOnly
            $results.displayIsolation.activeOutput = $isolation.outputReports
            $isolationBackend = ($isolation.outputReports | Where-Object key -eq $display.key).backend
            if ($isolationBackend -eq 'Windows SDR gamma ramp') {
                $results.displayIsolation.measurement = 'Per-source gamma readback and GDI CAPTUREBLT desktop pixels'
                Assert-True ($results.displayIsolation.baseline.primaryGamma.Count -eq 768) 'Primary gamma baseline was unreadable.'
            }
            $results.displayIsolation.primaryTinted = Wait-For 'Primary tint leaves secondary swatch unchanged' { Read-IsolationSwatches } {
                param($sample) Test-IsolationSwatches $sample $isolationBackend
            }
            $clicks = [int]$swatch.Tag
            $point = $swatch.PointToScreen([Drawing.Point]::new(48, 48))
            Assert-True ([RedlightAcceptance.Native]::ClickSwatch($swatch.Handle, $point.X, $point.Y)) 'The isolated tint changed the primary hit-test target.'
            $null = Wait-For 'Click reaches the primary swatch through the isolated tint' {
                [Windows.Forms.Application]::DoEvents()
                [int]$swatch.Tag
            } { param($count) $count -gt $clicks }
            $null = Invoke-Redlight @('display', [string]$display.number, 'off')
            $null = Wait-For 'Primary display disable settles' { Invoke-Redlight @('status') } {
                param($s) !$s.on -and !$s.fading -and !$s.outputError -and
                    @($s.displays | Where-Object enabled).Count -eq 0 -and
                    @($s.outputReports | Where-Object { $_.key -eq $display.key -and $_.state -eq 'inactive' }).Count -eq 1
            }
            $results.displayIsolation.afterDisable = Wait-For 'Disabling the primary restores both swatches to baseline' { Read-IsolationSwatches } {
                param($sample) Test-IsolationSwatches $sample
            }
            $null = Invoke-Redlight @('off')
            $null = Invoke-Redlight @('display', 'all', 'on')
            $secondarySwatch.Hide()
            $swatch.Activate()
        }
    }

    $null = Invoke-Redlight @('color', '55')
    $null = Invoke-Redlight @('whitepoint', '85')
    $null = Invoke-Redlight @('on')
    $tinted = Wait-For 'Manual output reaches the active desktop source' {
        $results.activeStatus = Invoke-Redlight @('status')
        $results.activeStatus
    } {
        param($s) $s.on -and !$s.fading -and $s.color.target -eq 55 -and $s.whitepoint.target -eq 85 -and
            @($s.outputReports | Where-Object { $_.key -eq $display.key -and $_.state -eq 'active' }).Count -eq 1
    }
    Assert-True (!$tinted.outputError) "Output returned an error: $($tinted.outputError)"
    $results.activeOutput = $tinted.outputReports
    if ($CollectDiagnostics) {
        $results.diagnostics = Invoke-Redlight @('diagnostics')
        $results.selfTest = Invoke-Redlight @('self-test')
    }
    $primaryOutput = $tinted.outputReports | Where-Object { $_.key -eq $display.key }
    if ($ExpectedTintBackend) {
        Assert-Equal $primaryOutput.backend $automaticTintBackend 'Requested retained tint backend'
    }
    if ($RequireAutomaticCompositor) {
        if (!$automaticTintBackend) {
            Assert-True ($primaryOutput.backend -in @($layeredBackend, $gpuTintBackend)) 'Expected an automatic retained tint backend.'
            $automaticTintBackend = $primaryOutput.backend
        }
        Assert-Equal $primaryOutput.backend $automaticTintBackend 'Automatic tint backend'
        Assert-True ($primaryOutput.supportsSaturation -and $primaryOutput.supportsInvert) 'Automatic tint lost the on-demand controls.'
    }
    $gammaActive = [RedlightAcceptance.Native]::PrimaryGamma()
    $results.capture.gammaReadable = $null -ne $gammaBaseline -and $null -ne $gammaActive
    $results.capture.gammaChanged = $results.capture.gammaReadable -and
        (($gammaBaseline -join ',') -ne ($gammaActive -join ','))
    if ($primaryOutput.backend -eq 'Windows SDR gamma ramp') {
        Assert-True $results.capture.gammaChanged 'Hardware gamma reported active without changing the readback.'
        foreach ($channelStart in @(0, 256, 512)) {
            Assert-True ($gammaActive[$channelStart] -le $gammaBaseline[$channelStart]) 'Hardware gamma raised the black point.'
        }
    }
    $usesMatrix = Test-DesktopMatrixBackend $tinted
    if ($RequireDesktopColorTransform) {
        $inventory = @([RedlightAcceptance.HdrProfileProbe]::Read())
        $results.requiredDesktopColorTransform = [ordered]@{
            source = $primaryScreen.DeviceName; displayKey = $display.key
            observedBackend = $primaryOutput.backend; independentMatrixVerified = $false
        }
        Assert-DefaultDesktopColorTransformOutput $inventory $tinted $primaryScreen.DeviceName $display.key
    }
    if ($usesMatrix) {
        $results.capture.activeDesktopMatrix = Wait-DesktopMatrix 55 85
        if ($RequireDesktopColorTransform) { $results.requiredDesktopColorTransform.independentMatrixVerified = $true }
    } elseif (!$results.capture.gammaChanged) {
        $results.capture.active = Wait-For 'Warm, dimmed desktop pixel' { Read-Swatch $swatch } {
            param($pixel) $pixel[0] -ge 170 -and $pixel[0] -lt 250 -and
                $pixel[0] -gt ($pixel[1] + 40) -and $pixel[1] -gt ($pixel[2] + 40)
        }
    } else {
        $results.capture.active = Read-Swatch $swatch
    }
    if ($env:REDLIGHT_WINDOWS_MONITOR_COMPOSITOR -eq '1') {
        Assert-Equal $primaryOutput.backend 'Windows per-display compositor' 'Requested compositor backend'
    }
    if ($primaryOutput.backend -eq 'Windows per-display compositor') {
        $results.capture.blackWhileActive = Wait-For 'Compositor preserves the black swatch' { Read-Swatch $swatch 12 } {
            param($pixel) $pixel[0] -le 8 -and $pixel[1] -le 8 -and $pixel[2] -le 8
        }
        $coloredBefore = Read-Swatch $swatch 84
        $originalColor = $colored.BackColor
        $colored.BackColor = [Drawing.Color]::FromArgb(72, 224, 200)
        $results.capture.repaintWhileActive = Wait-For 'Compositor follows a swatch repaint without a new Redlight command' {
            Read-Swatch $swatch 84
        } {
            param($pixel) $pixel[0] -lt ($coloredBefore[0] - 70) -and $pixel[1] -gt ($coloredBefore[1] + 40)
        }
        $colored.BackColor = $originalColor
    }
    Assert-Equal ([RedlightAcceptance.Native]::GetForegroundWindow()) $swatch.Handle 'Tint preserved foreground'
    $clicks = [int]$swatch.Tag
    $point = $swatch.PointToScreen([Drawing.Point]::new(48, 48))
    Assert-True ([RedlightAcceptance.Native]::ClickSwatch($swatch.Handle, $point.X, $point.Y)) 'The tint changed the swatch hit-test target.'
    $null = Wait-For 'Click reaches the swatch through the active effect' {
        [Windows.Forms.Application]::DoEvents()
        [int]$swatch.Tag
    } { param($count) $count -gt $clicks }
    $results.capture.clickThrough = $true
    if ($surfaceDisplay) {
        $results.windowsSurfaces.backend = $primaryOutput.backend
        Read-RedlightSurfaceObservation $results.windowsSurfaces 'warm' -SettleSeconds $TimeoutSeconds -Verify {
            $status = Invoke-Redlight @('status')
            $status.running -and $status.on -and !$status.fading -and !$status.outputError -and
                $status.color.target -eq 55 -and $status.whitepoint.target -eq 85 -and
                @($status.outputReports | Where-Object {
                    $_.key -eq $display.key -and $_.state -eq 'active' -and $_.backend -eq $primaryOutput.backend
                }).Count -eq 1 -and
                (Test-RedlightSurfaceDisplay @([RedlightAcceptance.HdrProfileProbe]::Read()) $surfaceDisplay $display.key)
        }
        $point = Open-PrimarySwatch $swatch $primaryScreen ([ordered]@{})
    }
    if (!$usesMatrix -and !$results.capture.gammaChanged) {
        $results.capture.trayFilter = [ordered]@{ backend=$primaryOutput.backend; capture='GDI CAPTUREBLT with inclusion enabled' }
        Test-TrayFilteredPixels $swatch $results.capture.trayFilter
    }
    if ($ExpectedTintBackend) {
        $results.capture.retainedTint = [ordered]@{
            expectedBackend = $automaticTintBackend
            presenterOverride = $env:REDLIGHT_WINDOWS_GPU_TINT
            forcedLayered = $env:REDLIGHT_WINDOWS_FORCE_LAYERED_OVERLAY -eq '1'
        }
        Assert-True (!$results.capture.gammaChanged) 'The retained tint must leave the system gamma ramp unchanged.'
        $null = Wait-TintBackend $automaticTintBackend $false
        Test-RetainedTint $automaticTintBackend ($primaryOutput.supportsSaturation -and $primaryOutput.supportsInvert) $results.capture.retainedTint
    }
    if ($TrayFilterOnly) {
        Assert-True $results.capture.trayFilter.passed 'Expected a composited output path visible to CAPTUREBLT.'
        if ($ExpectedTintBackend) {
            $runtime.Kill()
            Assert-True ($runtime.WaitForExit(1000 * $TimeoutSeconds)) 'The scoped tint host did not exit.'
            $results.capture.retainedTint.afterHostTermination = Wait-For 'Terminating the active tint host restores desktop pixels' { Read-TintSwatches } {
                param($samples)
                (Test-Rgb $samples.white $results.capture.baseline 2) -and
                    (Test-Rgb $samples.color $results.capture.colorPatch 2) -and
                    (Test-Rgb $samples.black @(0,0,0) 2)
            }
            $runtime.Dispose()
            $runtime = $null
            $null = Invoke-Redlight @('display', 'list')
            $runtime = Get-Process -Name Redlight.Host | Where-Object SessionId -eq $session
            Assert-True (@($runtime).Count -eq 1) 'Expected one tint host after restarting.'
            $null = Invoke-Redlight @('on')
            $results.capture.retainedTint.restartedOutput = (Wait-TintBackend $automaticTintBackend $false).outputReports
            $results.capture.retainedTint.afterRestart = Wait-RetainedSwatches
        }
        $null = Invoke-Redlight @('quit')
        Assert-True ($runtime.WaitForExit(1000 * $TimeoutSeconds)) 'Focused tray test host did not exit.'
        Assert-True ($shell.WaitForExit(1000 * $TimeoutSeconds)) 'Focused tray test shell did not exit.'
        if ($ExpectedTintBackend) {
            $results.capture.retainedTint.afterQuit = Wait-For 'Quitting with an active tint restores the white swatch' { Read-Swatch $swatch } {
                param($pixel) Test-Rgb $pixel $results.capture.baseline 2
            }
        }
        $results.passed = $true
        return
    }
    $results.activeIdle = Measure-Idle $runtime $shell

    $paused = Invoke-Redlight @('pause', '1')
    Assert-True ($paused.enabled -and !$paused.on -and $paused.pausedUntil) 'Timed pause should preserve enablement and suspend tint.'
    $null = Wait-For 'Paused output settles' { Invoke-Redlight @('status') } { param($s) !$s.fading }
    if ($results.capture.gammaChanged) {
        Assert-Equal (([RedlightAcceptance.Native]::PrimaryGamma()) -join ',') ($gammaBaseline -join ',') 'Paused gamma restoration'
    } else {
        if ($usesMatrix) { $results.capture.pausedMatrix = Wait-DesktopMatrix 100 100 }
        $results.capture.paused = Wait-For 'Pause restores white desktop pixel' { Read-Swatch $swatch } {
            param($pixel) ($pixel -join ',') -eq ($results.capture.baseline -join ',')
        }
    }
    $null = Invoke-Redlight @('resume')
    $resumed = Wait-For 'Output resumes after timed pause' { Invoke-Redlight @('status') } { param($s) $s.on -and !$s.fading }
    Assert-True (!$resumed.pausedUntil) 'Resume should clear the pause deadline.'
    $null = Invoke-Redlight @('peek', 'on')
    $null = Wait-For 'Peek becomes active' { Invoke-Redlight @('status') } { param($s) $s.peeking -and !$s.fading }
    if ($results.capture.gammaChanged) {
        Assert-Equal (([RedlightAcceptance.Native]::PrimaryGamma()) -join ',') ($gammaBaseline -join ',') 'Peek gamma restoration'
    } else {
        if ($usesMatrix) { $results.capture.peekMatrix = Wait-DesktopMatrix 100 100 }
        $results.capture.peek = Wait-For 'Peek restores white desktop pixel' { Read-Swatch $swatch } {
            param($pixel) ($pixel -join ',') -eq ($results.capture.baseline -join ',')
        }
    }
    $null = Invoke-Redlight @('peek', 'off')
    $null = Wait-For 'Releasing Peek restores output' { Invoke-Redlight @('status') } { param($s) !$s.peeking -and $s.on }

    $swatch.Activate()
    Assert-True ([RedlightAcceptance.Native]::ClickSwatch($swatch.Handle, $point.X, $point.Y)) 'The foreground app fixture is not exposed for input after Peek.'
    $null = Wait-For 'The swatch regains foreground before applying per-app rules' {
        [Windows.Forms.Application]::DoEvents()
        [RedlightAcceptance.Native]::GetForegroundWindow().ToInt64()
    } { param($foreground) $foreground -eq $swatch.Handle.ToInt64() }
    $runnerPath = [Diagnostics.Process]::GetCurrentProcess().MainModule.FileName
    $null = Invoke-Redlight @('apps', 'set', $runnerPath, 'hold', '42', '82')
    $hold = Wait-For 'Foreground Hold applies distinct target levels' { Invoke-Redlight @('status') } {
        param($s) $s.color.set -eq 55 -and $s.color.target -eq 42 -and $s.whitepoint.target -eq 82
    }
    Assert-PrivateStatusRedacted $hold
    Assert-True (!$hold.PSObject.Properties['statusLine']) 'Default JSON exposed the active app through its status line.'
    $rules = (Invoke-Redlight @('apps', 'list')).appRules
    Assert-True (@($rules | Where-Object {
        $_.bundleID -eq $runnerPath -and $_.rule.hold.color -eq 42 -and $_.rule.hold.whitepoint -eq 82
    }).Count -eq 1) 'Explicit apps list did not report the selected executable and Hold levels.'
    $results.appRuleTarget = [ordered]@{ color = $hold.color.target; whitepoint = $hold.whitepoint.target }
    if ($usesMatrix) {
        $results.capture.holdMatrix = Wait-DesktopMatrix 42 82
    } elseif (!$results.capture.gammaChanged) {
        $results.capture.hold = Wait-For 'Foreground Hold changes desktop output' { Read-Swatch $swatch } {
            param($pixel) $pixel[0] -gt ($pixel[1] + 40) -and $pixel[1] -lt ($results.capture.active[1] - 12)
        }
    }
    Wait-TrayHidden 'The foreground swatch has dismissed the popup'
    $window = Open-FromTray
    $switchTarget = Wait-Control $window 'SwitchRuleSliderTarget'
    Assert-Equal $switchTarget.Current.Name 'Edit Manual instead' 'Foreground rule initially owns the main sliders'
    $appColor = Wait-Control $window 'Slider-color'
    $range = $appColor.GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern)
    Assert-Equal $range.Current.Value 42 'Hold main slider shows its own color level'
    Invoke-Control $switchTarget
    $null = Wait-For 'Switching to Manual shows the global slider value' {
        (Wait-Control $window 'Slider-color').GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern).Current.Value
    } { param($value) $value -eq 55 }
    Invoke-Control (Wait-Control $window 'SwitchRuleSliderTarget')
    Set-Slider $window 'Slider-color' 47
    $adjusted = Wait-For 'Main slider edits only the foreground Hold' { Invoke-Redlight @('status') } {
        param($s) $s.color.set -eq 55 -and $s.color.target -eq 47 -and $s.whitepoint.target -eq 82
    }
    $results.appRuleSlider = [ordered]@{ global = $adjusted.color.set; app = $adjusted.color.target }
    Press-TrayEscape $window
    Assert-True ([RedlightAcceptance.Native]::ClickSwatch($swatch.Handle, $point.X, $point.Y)) 'The rule fixture can regain focus after the popup closes.'
    $null = Invoke-Redlight @('apps', 'set', $runnerPath, 'shift', '7', '-4')
    $shift = Wait-For 'Foreground Shift offsets the configured levels' { Invoke-Redlight @('status') } {
        param($s) $s.color.set -eq 55 -and $s.color.target -eq 62 -and $s.whitepoint.target -eq 81
    }
    $results.appShiftTarget = [ordered]@{ color = $shift.color.target; whitepoint = $shift.whitepoint.target }
    $null = Invoke-Redlight @('adaptive','on')
    $null = Invoke-Redlight @('limits','color','35','65')
    $window = Open-FromTray
    $null = Wait-For 'Auto Shift owns the main sliders' {
        (Wait-Control $window 'SwitchRuleSliderTarget').Current.Name
    } { param($name) $name -eq 'Edit Auto instead' }
    $results.shiftBoundedDrag = Test-MainSliderDrag $window 'color' @(40,58,95) 65
    Press-TrayEscape $window
    Assert-True ([RedlightAcceptance.Native]::ClickSwatch($swatch.Handle,$point.X,$point.Y)) 'The Shift fixture regains focus after dragging.'
    $null = Invoke-Redlight @('limits','color','0','100')
    $null = Invoke-Redlight @('adaptive','off')
    $null = Invoke-Redlight @('apps', 'set', $runnerPath, 'pause')
    $window = Open-FromTray
    $null = Wait-For 'Popup announces that the foreground application pauses Redlight' {
        (Wait-Control $window 'EngineStatus' -AllowDisabled).Current.Name
    } { param($name) $name -like 'Paused while * is in front' }
    Press-TrayEscape $window
    $null = Wait-For 'Foreground Pause output settles' { Invoke-Redlight @('status') } {
        param($s) $s.enabled -and $s.on -and !$s.pausedUntil -and !$s.fading
    }
    if ($results.capture.gammaChanged) {
        $null = Wait-For 'Foreground Pause restores baseline gamma' { ,([RedlightAcceptance.Native]::PrimaryGamma()) } {
            param($gamma) ($gamma -join ',') -eq ($gammaBaseline -join ',')
        }
    } else {
        if ($usesMatrix) { $results.capture.appPauseMatrix = Wait-DesktopMatrix 100 100 }
        $results.capture.appPause = Wait-For 'Foreground Pause restores white desktop pixel' { Read-Swatch $swatch } {
            param($pixel) ($pixel -join ',') -eq ($results.capture.baseline -join ',')
        }
    }
    $null = Show-RedlightIcon
    $results.peekCaptions = [ordered]@{}
    $hold = Start-PeekHold
    try {
        $results.peekCaptions.appPaused = Wait-PeekCaption $hold AppPause
        $null = Invoke-Redlight @('apps', 'remove', $runnerPath)
        $results.peekCaptions.appResumed = Wait-PeekCaption $hold Active
    } finally { Stop-PeekHold $hold }
    $null = Invoke-Redlight @('pause', '5')
    $hold = Start-PeekHold
    try {
        $results.peekCaptions.timedPaused = Wait-PeekCaption $hold TimedPause
        $window = Open-FromTray
        $resume = Wait-Control $window 'Pause'
        $null = Wait-For 'Timed pause retains its accessible countdown during Peek' { $resume.Current } {
            param($info) $info.Name -eq 'Resume Redlight' -and $info.ItemStatus -match '^Paused, .+ left$'
        }
        Press-TrayEscape $window
        $null = Show-RedlightIcon
        $null = Invoke-Redlight @('resume')
        $results.peekCaptions.timedResumed = Wait-PeekCaption $hold Active
    } finally { Stop-PeekHold $hold }
    $window = Open-FromTray
    Press-TrayEscape $window
    $results.peekTrayPausePrecedence = $true

    $null = Invoke-Redlight @('display', [string]$display.number, 'off')
    $disabled = Invoke-Redlight @('display', 'list')
    Assert-True (!(($disabled.displays | Where-Object { $_.key -eq $display.key }).enabled)) 'Per-display state did not disable the selected display.'
    Assert-True (@($disabled.displays | Where-Object { $_.key -ne $display.key -and !$_.enabled }).Count -eq 0) 'Disabling one display also disabled another.'
    $null = Invoke-Redlight @('display', [string]$display.number, 'on')
    $null = Invoke-Redlight @('off')
    $null = Wait-For 'Disabling output settles' { Invoke-Redlight @('status') } { param($s) !$s.on -and !$s.fading }
    $results.capture.disabled = Wait-For 'Disabling output restores white desktop pixel' { Read-Swatch $swatch } {
        param($pixel) ($pixel -join ',') -eq ($results.capture.baseline -join ',')
    }
    if ($results.capture.gammaChanged) {
        Assert-Equal (([RedlightAcceptance.Native]::PrimaryGamma()) -join ',') ($gammaBaseline -join ',') 'Gamma restoration after off'
    }
    if ($RequireAutomaticCompositor) {
        $window = Open-FromTray
        $invertId = "DisplayInvert-$($display.number)"
    }
    if ($initial.capabilities.perDisplayInvert -and $primaryOutput.supportsInvert) {
        if ($RequireAutomaticCompositor) {
            Invoke-Control (Wait-Control $window $invertId)
            $inverted = Wait-For 'Automatic inversion activates the primary compositor' { Invoke-Redlight @('status') } {
                param($s) !$s.outputError -and @($s.outputReports | Where-Object {
                    $_.key -eq $display.key -and $_.backend -eq 'Windows per-display compositor' -and $_.state -eq 'active'
                }).Count -eq 1 -and @($s.displays | Where-Object { $_.key -eq $display.key -and $_.inverted }).Count -eq 1
            }
            $results.capture.automaticInvertOutput = $inverted.outputReports
        } else {
            $inverted = Invoke-Redlight @('display', [string]$display.number, 'invert', 'on')
        }
        if (Test-DesktopMatrixBackend (Invoke-Redlight @('status'))) {
            $results.capture.invertedMatrix = Wait-DesktopMatrix 100 100 100 $true
        } else {
            $results.capture.inverted = Wait-For 'Inversion changes white to black even with tint disabled' { Read-Swatch $swatch } {
                param($pixel) $pixel[0] -lt 16 -and $pixel[1] -lt 16 -and $pixel[2] -lt 16
            }
        }
        if ($RequireAutomaticCompositor) {
            Invoke-Control (Wait-Control $window $invertId)
        } else {
            $null = Invoke-Redlight @('display', [string]$display.number, 'invert', 'off')
        }
        $null = Wait-For 'Removing inversion restores white' { Read-Swatch $swatch } {
            param($pixel) ($pixel -join ',') -eq ($results.capture.baseline -join ',')
        }
    }
    if ($initial.capabilities.saturation -and $primaryOutput.supportsSaturation) {
        $null = Invoke-Redlight @('color', '100')
        $null = Invoke-Redlight @('whitepoint', '100')
        if ($RequireAutomaticCompositor) {
            $null = Invoke-Redlight @('on')
            Invoke-Control (Wait-Control $window 'SaturationEnabled')
            $saturated = Wait-For 'Automatic saturation activates the primary compositor' { Invoke-Redlight @('status') } {
                param($s) $s.saturationEnabled -and !$s.fading -and !$s.outputError -and @($s.outputReports | Where-Object {
                    $_.key -eq $display.key -and $_.backend -eq 'Windows per-display compositor' -and $_.state -eq 'active'
                }).Count -eq 1
            }
            $results.capture.automaticSaturationOutput = $saturated.outputReports
        } else {
            $null = Invoke-Redlight @('saturation', '0')
            $null = Invoke-Redlight @('saturation', 'on')
            $null = Invoke-Redlight @('on')
        }
        $satStatus = Wait-For 'Saturation settles' { Invoke-Redlight @('status') } { param($s) !$s.fading -and $s.on }
        if (Test-DesktopMatrixBackend $satStatus) {
            $results.capture.desaturatedMatrix = Wait-DesktopMatrix 100 100 0
        } else {
            $results.capture.desaturated = Wait-For 'Saturation 0 produces a gray pixel' { Read-Swatch $swatch 84 } {
                param($pixel) [Math]::Abs($pixel[0] - $pixel[1]) -le 6 -and
                    [Math]::Abs($pixel[1] - $pixel[2]) -le 6 -and $pixel[0] -gt 25 -and $pixel[0] -lt 230
            }
        }
        if ($RequireAutomaticCompositor) {
            Set-Slider $window 'Slider-saturation' 100
            $returned = Wait-For 'Automatic output releases the compositor at neutral saturation' { Invoke-Redlight @('status') } {
                param($s) $s.saturationEnabled -and $s.saturation.target -eq 100 -and !$s.fading -and !$s.outputError -and
                    @($s.outputReports | Where-Object {
                        $_.key -eq $display.key -and $_.backend -eq $layeredBackend -and $_.state -eq 'inactive'
                    }).Count -eq 1
            }
            $results.capture.automaticNeutralOutput = $returned.outputReports
            Invoke-Control (Wait-Control $window 'SaturationEnabled')
            Press-TrayEscape $window
        } else {
            $null = Invoke-Redlight @('saturation', 'off')
        }
        $null = Invoke-Redlight @('off')
        $null = Wait-For 'Disabling saturation restores the colored patch' { Read-Swatch $swatch 84 } {
            param($pixel) ($pixel -join ',') -eq ($results.capture.colorPatch -join ',')
        }
    }
    $swatch.Hide()

    Wait-TrayHidden 'The popup remains dismissed after testing display output'
    $swatch.Show()
    $window = Open-FromTray
    $results.tray = [ordered]@{ icon = $trayIcon }
    $icon = Get-RedlightIcon
    if ($icon) {
        Click-TrayButton $icon
        Wait-TrayHidden 'Clicking the notification icon again dismisses the popup'
        $results.tray.repeatIconClick = 'passed'
    } else {
        Assert-True $trayOpenedFromOverflow 'The pinned Redlight icon is no longer exposed for a physical repeat click.'
        Assert-True (!$RequireTrayToggle) 'Explorer closed its notification overflow after activation. Pin Redlight to the notification area for repeat-click coverage.'
        $results.tray.repeatIconClick = 'Explorer hid the overflow after activation'
        Press-TrayEscape $window
    }
    $window = Open-FromTray
    $null = Wait-Control $window 'Master'
    $results.tray.geometry = Test-TrayGeometry $window $trayAnchor $trayOpenedFromOverflow
    $swatchClicks = [int]$swatch.Tag
    Assert-True ([RedlightAcceptance.Native]::ClickSwatch($swatch.Handle, $point.X, $point.Y)) 'The popup covers the outside-click fixture.'
    Wait-TrayHidden 'Clicking the desktop swatch dismisses the popup'
    $null = Wait-For 'Outside click reaches the swatch' {
        [Windows.Forms.Application]::DoEvents()
        [int]$swatch.Tag
    } { param($count) $count -gt $swatchClicks }
    $results.tray.outsideClick = $true
    $swatch.Hide()

    $null = Invoke-Redlight @('color', '55')
    $null = Invoke-Redlight @('whitepoint', '85')
    $null = Invoke-Redlight @('on')
    $beforeDismiss = Wait-For 'The filter settles while the popup is hidden' { Invoke-Redlight @('status') } {
        param($s) $s.on -and !$s.fading -and !$s.outputError
    }
    $window = Open-FromTray
    Press-TrayEscape $window
    $results.tray.escape = $true
    $window = Open-FromTray
    Wait-PopupForeground $window 'Redlight popup has keyboard focus before Alt+F4'
    [Windows.Forms.SendKeys]::SendWait('%{F4}')
    Wait-TrayHidden 'Alt+F4 dismisses the Redlight popup without exiting'
    $results.tray.altF4 = $true
    $window = Open-FromTray
    $null = Wait-For 'The reopened popup reflects its live filter' {
        $power = Wait-Control $window 'Master'
        $power.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern).Current.ToggleState -eq
            [Windows.Automation.ToggleState]::On
    } { param($checked) $checked }
    $afterReopen = Invoke-Redlight @('status')
    Assert-True ($afterReopen.on -and !$runtime.HasExited) 'Dismissing and reopening the popup interrupted the live filter.'
    Assert-Equal $afterReopen.color.set $beforeDismiss.color.set 'Color retained on popup reopen'
    Assert-Equal $afterReopen.whitepoint.set $beforeDismiss.whitepoint.set 'White point retained on popup reopen'
    $results.tray.filterSurvivesDismissal = $true

    $pauseOptions = Wait-Control $window 'PauseOptions'
    Assert-Equal (Get-DisclosureState $pauseOptions) 'Collapsed' 'Pause lengths on open'
    Invoke-Control $pauseOptions
    $pauseLayout = Wait-InlinePauseLengths $window $pauseOptions
    $sunrise = $pauseLayout.Chips | Where-Object Duration -eq 0
    Assert-Equal $sunrise.Enabled ([bool]$afterReopen.nextSunrise) 'Until sunrise availability'
    Press-TrayEscape $window
    $window = Open-FromTray
    $pauseOptions = Wait-Control $window 'PauseOptions'
    Assert-Equal (Get-DisclosureState $pauseOptions) 'Collapsed' 'Pause lengths on reopen'
    Invoke-Control $pauseOptions
    $null = Wait-InlinePauseLengths $window $pauseOptions
    Invoke-Control (Wait-Control $window 'PauseFor-60')
    $null = Wait-For 'The tray applies the selected pause duration' { Invoke-Redlight @('status') } {
        param($s)
        if (!$s.pausedUntil) { return $false }
        $minutes = ([DateTimeOffset]$s.pausedUntil - [DateTimeOffset]::Now).TotalMinutes
        $minutes -gt 59 -and $minutes -le 60
    }
    $resume = Wait-Control $window 'Pause'
    $null = Wait-For 'Focus moves to Resume as the duration options close' { $resume.Current } {
        param($info) $info.Name -like 'Resume Redlight*' -and $info.HasKeyboardFocus
    }
    Invoke-Control $resume
    $null = Wait-For 'Resume clears the tray pause' { Invoke-Redlight @('status') } {
        param($s) $s.on -and !$s.pausedUntil
    }
    Assert-Equal (Get-DisclosureState (Wait-Control $window 'PauseOptions')) 'Collapsed' 'Pause lengths after resuming'
    $null = Wait-For 'The same focused Resume button returns to Pause' { $resume.Current } {
        param($info) $info.Name -eq 'Pause Redlight for 30 minutes' -and $info.HasKeyboardFocus
    }
    $hold = Start-PeekHold
    try {
        $null = Wait-For 'The focused Pause button keeps its ordinary status during Peek' {
            if ($hold.State.Error) { throw $hold.State.Error }
            $resume.Current
        } { param($info) $info.Name -eq 'Pause Redlight for 30 minutes' -and !$info.ItemStatus -and $info.HasKeyboardFocus }
    } finally { Stop-PeekHold $hold }
    $null = Wait-For 'Releasing Peek preserves Pause keyboard focus' { $resume.Current } {
        param($info) !$info.ItemStatus -and $info.HasKeyboardFocus
    }
    $results.tray.pauseDisclosure = $true
    $results.tray.peekRetainsFocus = $true

    Invoke-Control (Wait-Control $window 'OpenSettings')
    $null = Wait-Control $window 'Settings-diagnostics'
    $results.tray.settingsRowPadding = Test-PresetRowPadding $shell
    Invoke-Control (Wait-Control $window 'SettingsBack')
    $null = Wait-Control $window 'OpenSettings'
    $results.tray.settingsNavigation = $true
    $null = Invoke-Redlight @('off')

    if ($TrayScreenshotDirectory) {
        $directory = [IO.Directory]::CreateDirectory($TrayScreenshotDirectory).FullName
        Remember-Appearance $initial
        $results.tray.screenshots = [ordered]@{}
        foreach ($theme in @('light', 'dark')) {
            $null = Invoke-Redlight @('appearance', $theme)
            $opposite = if ($theme -eq 'light') { 'dark' } else { 'light' }
            $null = Wait-For "The popup renders $theme appearance with neutral output" {
                $state = Invoke-Redlight @('status')
                $appearance = Wait-Control $window 'Appearance'
                $state.appearance -eq $theme -and !$state.on -and !$state.fading -and
                    $appearance.Current.Name -eq "Switch Windows to $opposite mode"
            } { param($ready) $ready }
            $path = Join-Path $directory "tray-$theme.png"
            Save-TrayScreenshot $window $path
            $results.tray.screenshots[$theme] = $path
        }
        Restore-Appearance
        $restoreAppearance = $null
    }

    $invalid = Invoke-Redlight @('color', '101') 1
    Assert-Equal $invalid.v 9 'CLI error protocol'
    Assert-True (!$invalid.ok -and $invalid.error.code) 'CLI should return a structured error.'
    $results.ui = [ordered]@{}
    $state = Invoke-Redlight @('status')
    $power = Wait-Control $window 'Master'
    $powerToggle = $power.GetCurrentPattern([Windows.Automation.TogglePattern]::Pattern)
    $null = Wait-For 'Window power reflects CLI state' {
        $powerToggle.Current.ToggleState -eq [Windows.Automation.ToggleState]::On
    } { param($isChecked) $isChecked -eq $state.enabled }
    Invoke-Control $power
    $results.ui.power = Wait-For 'Window Power changes the host state' { Invoke-Redlight @('status') } {
        param($s) $s.enabled -ne $state.enabled
    }
    if ($initial.capabilities.perDisplayFilter) {
        Invoke-Control (Wait-Control $window "DisplayDetails-$($display.number)")
        Set-Text $window 'Display-color-value' '46'
        Invoke-Control (Wait-Control $window 'Display-color-set')
        $null = Wait-For 'Display settings write the selected display override' { Invoke-Redlight @('status') } {
            param($s) ($s.displays | Where-Object { $_.key -eq $display.key }).colorOverride -eq 46
        }
        Invoke-Control (Wait-Control $window 'Display-color-clear')
        $null = Wait-For 'Display settings restore the global level' { Invoke-Redlight @('status') } {
            param($s) $null -eq ($s.displays | Where-Object { $_.key -eq $display.key }).colorOverride
        }
        Invoke-Control (Wait-Control $window 'SettingsBack')
        $results.ui.perDisplayOverride = $true
    }

    $null = Invoke-Redlight @('location', '41.88', '-87.63')
    $null = Invoke-Redlight @('adaptive', 'bedtime', '23:15')
    # WinUI and Windows PowerShell can use different Unicode spaces before AM/PM.
    function Test-LocalClock([string]$Actual, [string]$Expected) {
        ($Actual -replace '\s', ' ') -eq ($Expected -replace '\s', ' ')
    }
    $localBedtime = ([datetime]::Today.AddHours(23).AddMinutes(15)).ToString('t')
    $localWake = ([datetime]::Today.AddHours(6).AddMinutes(44)).ToString('t')
    $editedBedtime = ([datetime]::Today.AddHours(22).AddMinutes(47)).ToString('t')
    Invoke-Control (Wait-Control $window 'OpenSettings')
    $null = Wait-For 'Settings show the saved bedtime' {
        try { (Wait-Control $window 'bedtime-time').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value }
        catch [Windows.Automation.ElementNotAvailableException] {}
    } { param($time) Test-LocalClock $time $localBedtime }
    $updatePreference = Wait-Control $window 'AutomaticUpdates' -AllowDisabled
    $updateReason = Wait-Control $window 'AutomaticUpdatesUnavailable'
    Assert-True ($updatePreference.Current.Name -eq 'Update automatically' -and $updatePreference.Current.HelpText -eq $updateReason.Current.Name) 'The automatic update switch must expose its name and eligibility reason to accessibility tools.'
    Assert-True ((-not $updatePreference.Current.IsEnabled) -and -not [string]::IsNullOrWhiteSpace($updateReason.Current.Name)) 'Portable Settings must explain why automatic installation is unavailable.'
    Assert-True ((Wait-Control $window 'CheckForUpdates').Current.IsEnabled) 'Portable Settings must still offer a manual release check.'
    $results.ui.portableUpdateSettings = $true
    (Wait-Control $window 'bedtime-time').SetFocus()
    Set-Text $window 'bedtime-time' $editedBedtime
    $null = Invoke-Redlight @('adaptive', 'wake', '06:44')
    $null = Wait-For 'External refresh preserves the bedtime draft and focus' {
        try {
            $wake = (Wait-Control $window 'wake-time').GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
            $draft = Wait-Control $window 'bedtime-time'
            [pscustomobject]@{
                Wake = $wake
                Bedtime = $draft.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value
                Focused = $draft.Current.HasKeyboardFocus
            }
        } catch [Windows.Automation.ElementNotAvailableException] {}
    } { param($form) (Test-LocalClock $form.Wake $localWake) -and $form.Bedtime -eq $editedBedtime -and $form.Focused }
    Set-Text $window 'wake-time' '06:46'
    Invoke-Control (Wait-Control $window 'bedtime-set')
    $null = Wait-For 'Settings Back remains operable during a save-driven layout refresh' {
        try {
            $back = Wait-Control $window 'SettingsBack'
            if ($back.Current.IsOffscreen) { return $false }
            Invoke-Control $back
            return $true
        } catch {
            if ($_.Exception -isnot [Windows.Automation.ElementNotAvailableException] -and
                $_.Exception.InnerException -isnot [Windows.Automation.ElementNotAvailableException]) { throw }
            return $false
        }
    } { param($navigated) $navigated }
    $null = Wait-For 'Settings save the preserved draft' { Invoke-Redlight @('status') } { param($s) $s.bedtime -eq '22:47' }
    Invoke-Control (Wait-Control $window 'OpenSettings')
    $null = Wait-For 'Successful save and navigation preserve the unrelated wake draft' {
        Get-Text $window 'wake-time'
    } { param($time) $time -eq '06:46' }
    $null = Invoke-Redlight @('adaptive', 'bedtime', '23:15')
    $null = Wait-For 'A saved field follows subsequent engine changes' {
        Get-Text $window 'bedtime-time'
    } { param($time) Test-LocalClock $time $localBedtime }
    Invoke-Control (Wait-Control $window 'wake-set')
    $null = Wait-For 'Settings save the unrelated draft' { Invoke-Redlight @('status') } { param($s) $s.wake -eq '06:46' }
    $results.ui.settingsRetainsDraftAndFocus = $true
    Invoke-Control (Wait-Control $window 'Settings-rules')
    Set-Text $window 'RuleAppId' 'redlight-invalid-rule.exe'
    Set-Text $window 'RuleAppName' ('x' * 1025)
    Invoke-Control (Wait-Control $window 'SaveRule')
    $errorMessage = 'An app name must be 1024 characters or fewer and contain no control characters.'
    $errorLabel = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::NameProperty, $errorMessage)
    $null = Wait-For 'Settings shows the exact engine error' {
        $banner = Wait-Control $window 'SettingsError'
        $banner.Current.Name -eq $errorMessage -or
            $null -ne $banner.FindFirst([Windows.Automation.TreeScope]::Descendants, $errorLabel)
    } { param($shown) $shown }
    $results.ui.settingsShowsEngineError = $true
    Invoke-Control (Wait-Control $window 'SettingsBack')
    Invoke-Control (Wait-Control $window 'SettingsBack')
    $null = Invoke-Redlight @('adaptive', 'bedtime', '23:15')
    $null = Invoke-Redlight @('adaptive', 'wake', '06:45')
    $manualMode = Wait-Control $window 'ModeManual'
    $manualMode.SetFocus()
    $null = Wait-For 'Manual mode receives keyboard focus' { $manualMode.Current.HasKeyboardFocus } { param($focused) $focused }
    Wait-PopupForeground $window 'The mode selector receives keyboard input'
    [RedlightAcceptance.Native]::PressKey(0x25) # VK_LEFT
    $automatic = Wait-For 'Auto mode calculates solar elevation' { Invoke-Redlight @('status') } {
        param($s) $s.adaptive -and $null -ne $s.elevation
    }
    $null = Wait-For 'Left arrow moves keyboard focus to Auto' {
        (Wait-Control $window 'ModeAuto').Current.HasKeyboardFocus
    } { param($focused) $focused }
    Assert-Equal $automatic.locationSource 'manual' 'Auto location source'
    Assert-PrivateStatusRedacted $automatic
    Assert-ManualLocation $window 41.88 -87.63
    Assert-Equal $automatic.bedtime '23:15' 'Auto bedtime'
    Assert-Equal $automatic.wake '06:45' 'Auto wake time'
    $results.ui.autoElevation = $automatic.elevation
    $learning = Invoke-Redlight @('learn', 'off')
    Assert-True (!$learning.learning.enabled) 'The learned Auto switch did not turn off.'
    $learning = Invoke-Redlight @('learn', 'on')
    Assert-True $learning.learning.enabled 'The learned Auto switch did not turn on.'
    $colorNudge = if ($learning.color.set -gt 50) { '25' } else { '75' }
    $whiteNudge = if ($learning.whitepoint.set -gt 75) { '60' } else { '90' }
    $null = Invoke-Redlight @('color', $colorNudge)
    $null = Invoke-Redlight @('whitepoint', $whiteNudge)
    $null = Wait-For 'Auto learned both channel adjustments' { (Invoke-Redlight @('status')).learning } {
        param($model) $model.colorAnchors -gt 0 -and $model.whitepointAnchors -gt 0
    }
    Invoke-Control (Wait-Control $window 'OpenSettings')
    $chartIds = [ordered]@{'Color temp'='LearningChart-colorShape'; 'White point'='LearningChart-whitepointShape'}
    foreach ($channelName in $chartIds.Keys) {
        $chart = Wait-Control $window $chartIds[$channelName]
        Assert-Equal $chart.Current.ControlType.ProgrammaticName 'ControlType.Image' "$channelName learned chart role"
        Assert-True ($chart.Current.Name -like "$channelName through the day. ?*") "$channelName learned chart summary"
    }
    $results.ui.learnedChartsAccessible = $true
    Invoke-Control (Wait-Control $window 'SettingsBack')
    Test-LimitEditorValues $window
    $results.ui.limitEditorsExposeAbsoluteValues = $true
    $results.ui.solarTint = Test-SolarTint $window
    $previousLimits = (Invoke-Redlight @('status')).limits.color
    $null = Invoke-Redlight @('limits','color','50','50')
    $null = Wait-For 'Pinned Auto band appears at 50' {
        (Wait-Control $window 'Slider-color').GetCurrentPattern([Windows.Automation.RangeValuePattern]::Pattern).Current.Value
    } { param($v) $v -eq 50 }
    $results.ui.pinnedDrag = Test-MainSliderDrag $window 'color' @(72,48)
    $null = Wait-For 'Both pinned Auto bounds followed the drag' { (Invoke-Redlight @('status')).limits.color } {
        param($limits) $limits.min -eq $limits.max -and [Math]::Abs($limits.min-48) -le 2
    }
    $null = Invoke-Redlight @('limits','color',[string]$previousLimits.min,[string]$previousLimits.max)
    Invoke-Control (Wait-Control $window 'ModeManual')
    $null = Wait-For 'Window selects Manual mode' { Invoke-Redlight @('status') } { param($s) !$s.adaptive }
    if ($CollectDiagnostics) { $gpuBefore = Get-GpuEngineSample $runtime $shell }
    $results.ui.manualColorDrag = Test-MainSliderDrag $window 'color' @(20,80,31,63)
    $results.ui.manualWhiteDrag = Test-MainSliderDrag $window 'whitepoint' @(85,25,79)
    if ($CollectDiagnostics) {
        $results.ui.manualDragGpu = Compare-GpuEngineSamples $gpuBefore (Get-GpuEngineSample $runtime $shell)
    }
    Set-Slider $window 'Slider-color' 63
    $null = Wait-For 'Window Color sets the host level' { Invoke-Redlight @('status') } { param($s) $s.color.set -eq 63 }
    Set-Slider $window 'Slider-whitepoint' 79
    $null = Wait-For 'Window White Point sets the host level' { Invoke-Redlight @('status') } { param($s) $s.whitepoint.set -eq 79 }
    Invoke-Control (Wait-Control $window 'SavePreset')
    $overwrite = Wait-Control $window 'Preset-warm'
    Assert-Equal $overwrite.Current.Name 'Overwrite Warm preset' 'Manual preset save target'
    Invoke-Control $overwrite
    $null = Wait-For 'Window saves current levels into Warm' { Invoke-Redlight @('status') } {
        param($s) $s.activePreset -eq 'warm' -and $s.color.set -eq 63 -and $s.whitepoint.set -eq 79
    }
    $day = Wait-Control $window 'Preset-day'
    $null = Wait-For 'The preset chooser returns to applying presets' { $day.Current.Name } { param($name) $name -eq 'Day' }
    $warmPreset = Wait-Control $window 'Preset-warm'
    $null = Wait-For 'Warm is the selected radio stop' { $warmPreset.Current.Name } { param($name) $name -eq 'Warm, selected preset' }
    $warmPreset.SetFocus()
    $null = Wait-For 'The selected preset receives keyboard focus' { $warmPreset.Current.HasKeyboardFocus } { param($focused) $focused }
    Wait-PopupForeground $window 'The preset chooser receives keyboard input'
    [RedlightAcceptance.Native]::PressKey(0x25) # VK_LEFT
    $null = Wait-For 'Left arrow selects and focuses Day' { $day.Current } {
        param($info) $info.Name -eq 'Day, selected preset' -and $info.HasKeyboardFocus
    }
    Invoke-Control (Wait-Control $window 'SavePreset')
    Assert-Equal $day.Current.Name 'Overwrite Day preset' 'The active preset also becomes an overwrite target'
    Invoke-Control (Wait-Control $window 'SavePreset')
    $null = Wait-For 'Window selects Day preset' { Invoke-Redlight @('status') } { param($s) $s.activePreset -eq 'day' }
    Invoke-Control (Wait-Control $window 'Preset-warm')
    $warm = Wait-For 'Window selects Warm preset' { Invoke-Redlight @('status') } { param($s) $s.activePreset -eq 'warm' }
    Assert-Equal $warm.color.set 63 'Saved Warm preset color'
    Assert-Equal $warm.whitepoint.set 79 'Saved Warm preset whitepoint'
    $null = Invoke-Redlight @('apps', 'set', 'redlight-acceptance.exe', 'hold', '42', '82')
    if ($ExerciseSystemAppearance) {
        Remember-Appearance $initial
        $newAppearance = if ($restoreAppearance -eq 'dark') { 'light' } else { 'dark' }
        Invoke-Control (Wait-Control $window 'Appearance')
        $null = Wait-For 'Appearance button changes system appearance' { Invoke-Redlight @('status') } {
            param($s) $s.appearance -eq $newAppearance
        }
        $results.ui.appearance = $newAppearance
    }
    $prefs = Invoke-Redlight @('status')
    $savedRules = (Invoke-Redlight @('apps', 'list')).appRules
    Assert-True (@($savedRules | Where-Object {
        $_.bundleID -eq 'redlight-acceptance.exe' -and $_.rule.hold.color -eq 42 -and $_.rule.hold.whitepoint -eq 82
    }).Count -eq 1) 'Explicit apps list did not report the saved rule.'
    Invoke-Control (Wait-Control $window 'OpenSettings')
    Invoke-Control (Wait-Control $window 'Settings-diagnostics')
    $runtimeArch = if ($Architecture -eq 'ARM64') { 'Arm64' } else { 'X64' }
    $archLabel = [Windows.Automation.PropertyCondition]::new(
        [Windows.Automation.AutomationElement]::NameProperty, "Process architecture $runtimeArch")
    $null = Wait-For 'WinUI process reports its running .NET architecture' {
        $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $archLabel)
    } { param($element) $null -ne $element }
    $results.ui.runtimeArchitecture = $runtimeArch
    Invoke-Control (Wait-Control $window 'SettingsBack')
    Invoke-Control (Wait-Control $window 'SettingsBack')
    $null = Invoke-Redlight @('off')

    $results.disabledIdle = Measure-Idle $runtime $shell
    $latency = for ($sample = 0; $sample -lt 11; $sample++) {
        $null = Invoke-Redlight @('status')
        $results.commands[$results.commands.Count - 1].elapsedMs
    }
    $latency = @($latency | Sort-Object)
    $results.warmStatusMs = [ordered]@{ min = $latency[0]; median = $latency[5]; max = $latency[10] }

    Invoke-Control (Wait-Control $window 'SavePreset')
    $null = Wait-For 'Preset overwrite selection is active in this popup' {
        (Wait-Control $window 'SavePreset').Current.Name
    } { param($name) $name -eq 'Cancel saving to a preset' }
    Invoke-Control (Wait-Control $window 'OpenAppRules')
    $null = Wait-For 'Per-App disclosure is expanded in this popup' {
        Get-DisclosureState (Wait-Control $window 'OpenAppRules')
    } { param($state) $state -eq 'Expanded' }

    $secondary = Start-Process -FilePath $exe -ArgumentList '--settings' -WorkingDirectory $package -PassThru
    try {
        Assert-True ($secondary.WaitForExit(1000 * $TimeoutSeconds)) 'A second shell launch did not forward its Settings activation.'
        Assert-Equal $secondary.ExitCode 0 'Secondary shell activation exit'
        $null = Wait-Control $window 'SettingsBack'
        Assert-True (!$shell.HasExited) 'The original shell must own the Settings activation.'
        $results.ui.secondActivation = $true
    } finally {
        $secondary.Dispose()
    }

    Set-Text $window 'wake-time' '06:48'
    $runtime.Kill()
    Assert-True ($runtime.WaitForExit(1000 * $TimeoutSeconds)) 'The scoped host did not stop for reconnect coverage.'
    Invoke-Control (Wait-Control $window 'SettingsReconnect')
    $null = Wait-For 'Settings restore a pending draft after reconnect' {
        Get-Text $window 'wake-time'
    } { param($time) $time -eq '06:48' }
    $runtime.Dispose()
    $runtime = Get-Process -Name Redlight.Host | Where-Object { $_.SessionId -eq $session }
    Assert-True (@($runtime).Count -eq 1) 'Expected one host after Settings reconnect.'
    Assert-Equal ((Invoke-Redlight @('status')).wake) '06:45' 'Reconnect did not commit the wake draft'
    $results.ui.settingsRetainsDraftOnReconnect = $true

    Press-TrayEscape $window
    $resident = Invoke-Redlight @('status')
    Assert-True ($resident.running -and !$runtime.HasExited -and !$shell.HasExited) 'Dismissing the popup stopped a resident process.'
    $window = Open-FromTray
    $null = Wait-Control $window 'Master'
    $results.ui.hostSurvivesPopupDismissal = !$runtime.HasExited
    Assert-True $results.ui.hostSurvivesPopupDismissal 'Reopening the popup replaced the running display host.'
    Assert-Equal (Wait-Control $window 'SavePreset').Current.Name 'Save to a preset' 'Reopening clears preset overwrite selection'
    Assert-Equal (Get-DisclosureState (Wait-Control $window 'OpenAppRules')) 'Collapsed' 'Reopening collapses Per-App'
    Invoke-Control (Wait-Control $window 'OpenSettings')
    $null = Wait-For 'A fresh popup shows the saved wake time' {
        Get-Text $window 'wake-time'
    } { param($time) Test-LocalClock $time (([datetime]::Today.AddHours(6).AddMinutes(45)).ToString('t')) }
    $results.ui.popupResetsTransientState = $true

    $null = Invoke-Redlight @('quit')
    Assert-True ($runtime.WaitForExit(1000 * $TimeoutSeconds)) 'CLI quit did not terminate the scoped host.'
    Assert-True ($shell.WaitForExit(1000 * $TimeoutSeconds)) 'CLI quit did not terminate the scoped shell.'
    $shell.Dispose()
    $shell = $null
    $runtime.Dispose()
    $runtime = $null

    $shell = Start-Redlight
    $window = Wait-For 'Redlight window after restart' { Get-ShellWindow $shell } { param($w) $null -ne $w }
    $null = Wait-Control $window 'Master'
    $persisted = Invoke-Redlight @('status')
    $runtime = Get-Process -Name Redlight.Host | Where-Object { $_.SessionId -eq $session }
    Assert-True (@($runtime).Count -eq 1) 'Expected one host after restarting the product.'
    Assert-True (!$persisted.enabled -and !$persisted.adaptive) 'Manual and disabled states did not survive restart.'
    Assert-Equal $persisted.color.set $prefs.color.set 'Persisted color'
    Assert-Equal $persisted.whitepoint.set $prefs.whitepoint.set 'Persisted whitepoint'
    Assert-Equal $persisted.appearance $prefs.appearance 'Persisted appearance'
    Assert-Equal $persisted.locationSource $prefs.locationSource 'Persisted location source'
    Assert-ManualLocation $window 41.88 -87.63
    Assert-Equal $persisted.bedtime $prefs.bedtime 'Persisted bedtime'
    Assert-Equal $persisted.wake $prefs.wake 'Persisted wake time'
    $persistedRules = (Invoke-Redlight @('apps', 'list')).appRules
    Assert-True (@($persistedRules | Where-Object {
        $_.bundleID -eq 'redlight-acceptance.exe' -and $_.rule.hold.color -eq 42 -and $_.rule.hold.whitepoint -eq 82
    }).Count -eq 1) 'App rule did not survive launch.'
    $results.persisted = $persisted
    if ($restoreAppearance) {
        Restore-Appearance
        $restoreAppearance = $null
    }
    $swatch.Show()
    $null = Wait-For 'Restart retained neutral output' { Read-Swatch $swatch } {
        param($pixel) ($pixel -join ',') -eq ($results.capture.baseline -join ',')
    }
    $null = Invoke-Redlight @('color', '55')
    $null = Invoke-Redlight @('whitepoint', '85')
    $null = Invoke-Redlight @('on')
    $null = Wait-For 'Effect settles before checking Quit restoration' { Invoke-Redlight @('status') } {
        param($s) $s.on -and !$s.fading
    }
    if ($usesMatrix) {
        $results.capture.beforeQuitMatrix = Wait-DesktopMatrix 55 85
    } elseif ($results.capture.gammaChanged) {
        Assert-True ((([RedlightAcceptance.Native]::PrimaryGamma()) -join ',') -ne ($gammaBaseline -join ',')) 'Expected a live effect before Quit.'
    } else {
        $null = Wait-For 'Tinted swatch before Quit' { Read-Swatch $swatch } {
            param($pixel) $pixel[0] -gt ($pixel[1] + 40) -and $pixel[1] -gt ($pixel[2] + 40)
        }
    }
    if ($RequireAutomaticCompositor -or $env:REDLIGHT_WINDOWS_MONITOR_COMPOSITOR -eq '1') {
        Assert-True ([RedlightAcceptance.Native]::ClickSwatch($swatch.Handle, $point.X, $point.Y)) 'The compositor capture swatch is not exposed for input.'
        Wait-TrayHidden 'Popup dismisses when the capture swatch is clicked'
        $window = Open-FromTray
        Invoke-Control (Wait-Control $window 'OpenSettings')
        Invoke-Control (Wait-Control $window 'Settings-diagnostics')
        $compositorSwitch = Wait-Control $window 'UseMonitorCompositor'
        if ($RequireAutomaticCompositor) {
            Invoke-Control $compositorSwitch
            $results.capture.explicitCompositor = Wait-For 'Changing output preferences switches the active layered tint to the compositor' {
                Invoke-Redlight @('status')
            } {
                param($s) $s.outputPreferences.useMonitorCompositor -and $s.on -and !$s.outputError -and
                    @($s.outputReports | Where-Object {
                        $_.key -eq $display.key -and $_.backend -eq 'Windows per-display compositor' -and $_.state -eq 'active'
                    }).Count -eq 1
            }
        }
        Invoke-Control (Wait-Control $window 'ExcludeCompositorFromCapture')
        $excluded = Wait-For 'Capture exclusion applies with the compositor active' {
            Invoke-Redlight @('status')
        } {
            param($s) $s.outputPreferences.excludeCompositorFromCapture -and $s.on -and !$s.outputError -and
                @($s.outputReports | Where-Object {
                    $_.key -eq $display.key -and $_.backend -eq 'Windows per-display compositor' -and $_.state -eq 'active'
                }).Count -eq 1
        }
        $results.capture.excludedOutput = $excluded.outputReports
        $results.capture.excludedWhite = Wait-For 'Capture exclusion leaves white unchanged in GDI' { Read-Swatch $swatch } {
            param($pixel) ($pixel -join ',') -eq ($results.capture.baseline -join ',')
        }
        $results.capture.excludedColor = Wait-For 'Capture exclusion leaves color unchanged in GDI' { Read-Swatch $swatch 84 } {
            param($pixel) ($pixel -join ',') -eq ($results.capture.colorPatch -join ',')
        }
        $results.capture.excludedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
        $hold = [Diagnostics.Stopwatch]::StartNew()
        while ($hold.Elapsed.TotalSeconds -lt 2) {
            [Windows.Forms.Application]::DoEvents()
            Start-Sleep -Milliseconds 25
        }
        Invoke-Control (Wait-Control $window 'ExcludeCompositorFromCapture')
        $null = Wait-For 'Capture exclusion turns off' { Invoke-Redlight @('status') } {
            param($s) !$s.outputPreferences.excludeCompositorFromCapture -and !$s.outputError
        }
        $null = Wait-For 'Capture includes the tint again' { Read-Swatch $swatch } {
            param($pixel) $pixel[0] -gt ($pixel[1] + 40) -and $pixel[1] -gt ($pixel[2] + 40)
        }
        $results.capture.includedAgainAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
        if ($RequireAutomaticCompositor) {
            Invoke-Control (Wait-Control $window 'UseMonitorCompositor')
            $results.capture.restoredAutomatic = Wait-For 'Restoring automatic output rebuilds the active retained tint' {
                Invoke-Redlight @('status')
            } {
                param($s) $null -eq $s.outputPreferences.useMonitorCompositor -and $s.on -and !$s.outputError -and
                    @($s.outputReports | Where-Object {
                        $_.key -eq $display.key -and $_.backend -eq $automaticTintBackend -and $_.state -eq 'active'
                    }).Count -eq 1
            }
            $null = Wait-For 'Restoring automatic output preserves the warm swatch' { Read-Swatch $swatch } {
                param($pixel) $pixel[0] -gt ($pixel[1] + 40) -and $pixel[1] -gt ($pixel[2] + 40)
            }
        }
    }
    if ($secondarySwatch) {
        $secondarySwatch.Show()
        $null = Invoke-Redlight @('display', 'all', 'off')
        $null = Invoke-Redlight @('display', [string]$display.number, 'on')
        $isolationBeforeQuit = Wait-PrimaryOnly
        $isolationBackendBeforeQuit = ($isolationBeforeQuit.outputReports | Where-Object key -eq $display.key).backend
        $results.displayIsolation.backendBeforeQuit = $isolationBackendBeforeQuit
        $results.displayIsolation.beforeQuit = Wait-For 'Primary tint and untouched secondary before Quit' { Read-IsolationSwatches } {
            param($sample) Test-IsolationSwatches $sample $isolationBackendBeforeQuit
        }
    }
    if ($ExerciseSleepWake) {
        $results.sleepWake = [ordered]@{}
        try { Test-PhysicalSleepWake $results.sleepWake }
        catch {
            $results.sleepWake.state = 'failed'
            $results.sleepWake.reason = $_.ToString()
        }
    }
    $null = Invoke-Redlight @('quit')
    Assert-True ($shell.WaitForExit(1000 * $TimeoutSeconds)) 'The shell stayed running after Quit with a live tint.'
    Assert-True ($runtime.WaitForExit(1000 * $TimeoutSeconds)) 'The host stayed running after Quit with a live tint.'
    $offline = Invoke-Redlight @('status')
    Assert-True (!$offline.running) 'The host stayed available after Quit with a live tint.'
    if ($usesMatrix) { $results.capture.afterQuitMatrix = Wait-DesktopMatrix 100 100 }
    $results.capture.afterQuit = Wait-For 'Quit restores the desktop pixel' { Read-Swatch $swatch } {
        param($pixel) ($pixel -join ',') -eq ($results.capture.baseline -join ',')
    }
    if ($secondarySwatch) {
        $results.displayIsolation.afterQuit = Wait-For 'Quit restores both swatches to baseline' { Read-IsolationSwatches } {
            param($sample) Test-IsolationSwatches $sample
        }
        if ('Windows SDR gamma ramp' -in @($isolationBackend, $isolationBackendBeforeQuit) -and
            $results.displayIsolation.baseline.secondaryGamma.Count -ne 768) {
            $results.displayIsolation.state = 'unverified'
            $results.displayIsolation.reason = 'The secondary driver did not provide a baseline gamma ramp for comparison.'
        } else { $results.displayIsolation.state = 'passed' }
        $secondarySwatch.Hide()
    }
    if ($results.capture.gammaChanged) {
        Assert-Equal (([RedlightAcceptance.Native]::PrimaryGamma()) -join ',') ($gammaBaseline -join ',') 'Gamma restoration after Quit'
    }
    $runtime.Dispose()
    $runtime = $null
    $shell.Dispose()
    $shell = $null
    $coldCli = [Diagnostics.Stopwatch]::StartNew()
    $cliStarted = Invoke-Redlight @('display', 'list')
    Assert-True ($cliStarted.running -and @($cliStarted.displays).Count -ge 1) 'The CLI did not start a fresh host.'
    $results.coldCliMs = $coldCli.ElapsedMilliseconds
    $runtime = Get-Process -Name Redlight.Host | Where-Object { $_.SessionId -eq $session }
    Assert-True (@($runtime).Count -eq 1) 'Expected one host after a cold CLI command.'
    $env:REDLIGHT_PROFILE_DIR = Join-Path $profileRoot 'other-profile'
    try {
        $conflict = Invoke-Redlight @('display', 'list') 2
        Assert-Equal $conflict.v 9 'Conflicting profile protocol version'
        Assert-Equal $conflict.error.code 'unreachable' 'Conflicting profile error code'
        Assert-True ($conflict.error.message -match '^Another Redlight profile already owns') 'The conflicting desktop owner was not reported.'
        $results.profileConflict = $conflict.error
    } finally {
        $env:REDLIGHT_PROFILE_DIR = $profileRoot
    }
    $null = Invoke-Redlight @('quit')
    Assert-True ($runtime.WaitForExit(1000 * $TimeoutSeconds)) 'The host started by the CLI did not shut down.'
    if ($results.sleepWake.state -eq 'failed') { throw $results.sleepWake.reason }
    $results.passed = $true
} catch {
    $results.failure = $_.ToString()
    $results.scriptStackTrace = $_.ScriptStackTrace
    $hostErrorLog = Join-Path $profileRoot 'host-error.log'
    if (Test-Path -LiteralPath $hostErrorLog) { $results.hostError = [IO.File]::ReadAllText($hostErrorLog) }
    $shellErrorLog = Join-Path $profileRoot 'shell-error.log'
    if (Test-Path -LiteralPath $shellErrorLog) { $results.shellError = [IO.File]::ReadAllText($shellErrorLog) }
    throw
} finally {
    if ($secondarySwatch) { $secondarySwatch.Dispose() }
    if ($swatch) { $swatch.Dispose() }
    if ($previousDpiContext -ne [IntPtr]::Zero) {
        [void][RedlightAcceptance.Native]::SetThreadDpiAwarenessContext($previousDpiContext)
    }
    if ($previousExecutionState -ne 0) {
        [void][RedlightAcceptance.Native]::SetThreadExecutionState($previousExecutionState)
    }
    if (!$results.passed) {
        try {
            if ($restoreAppearance) { Restore-Appearance }
            $child = Get-Process -Name Redlight.Host -ErrorAction SilentlyContinue |
                Where-Object {
                    $_.SessionId -eq $session -and
                        [RedlightAcceptance.Native]::ProcessImage($_.Handle) -eq $hostExe
                }
            try {
                if (!$results.passed -and $child) {
                    $null = Invoke-Redlight @('display', 'all', 'invert', 'off')
                    $null = Invoke-Redlight @('off')
                }
            } finally {
                $null = Invoke-Redlight @('quit')
                if (!$child -and $shell -and !$shell.HasExited) { $shell.Kill() }
            }
            if ($shell) { Assert-True ($shell.WaitForExit(1000 * $TimeoutSeconds)) 'Scoped shell did not exit.' }
            if ($child) { Assert-True ($child.WaitForExit(1000 * $TimeoutSeconds)) 'Scoped host did not exit.' }
        } catch { $results.cleanupFailure = $_.ToString(); $results.passed = $false }
    }
    if ($shell) { $shell.Dispose() }
    if ($runtime) { $runtime.Dispose() }
    $env:REDLIGHT_PROFILE_DIR = $previousProfile
    $env:REDLIGHT_WINDOWS_SDR_GAMMA = $previousGammaPreference
    $env:REDLIGHT_WINDOWS_DESKTOP_TRANSFORM = $previousMatrixPreference
    if (!$results.cleanupFailure) {
        try { [IO.Directory]::Delete($profileRoot, $true) }
        catch { $results.cleanupFailure = $_.ToString(); $results.passed = $false }
    }
    if ($ObserveWindowsSurfaces -and $results.windowsSurfaces) {
        $verdict = Get-RedlightSurfaceVerdict $results.windowsSurfaces $results.passed
        $results.windowsSurfaces.outcome = $verdict.outcome
        $results.windowsSurfaces.summary = $verdict.summary
        $results.qualificationStatus = $verdict.qualificationStatus
    }
    if ($EvidencePath) {
        $results | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath $EvidencePath -Encoding UTF8
    }
    if ($TrayFilterOnly -and $results.cleanupFailure) { throw $results.cleanupFailure }
}
Assert-True $results.passed "Product verification failed. Cleanup: $($results.cleanupFailure)"
[pscustomobject]$results
