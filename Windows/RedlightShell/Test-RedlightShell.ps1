# Run in an interactive Windows desktop session using Windows PowerShell.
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
    [int]$TimeoutSeconds = 30
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
if (-not ('RedlightShellSmoke.NativeMethods' -as [type])) {
    Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
namespace RedlightShellSmoke
{
    public static class NativeMethods
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int length);
    }
}
'@
}

$exe = (Resolve-Path -LiteralPath $Executable).ProviderPath
$machines = @{ ARM64 = 0xAA64; x64 = 0x8664 }
$processorTypes = @{ ARM64 = 12; x64 = 9 }
$hostProcessor = Get-CimInstance Win32_Processor | Select-Object -First 1
if ($hostProcessor.Architecture -ne $processorTypes[$HostArchitecture]) {
    throw "Expected a $HostArchitecture Windows host. Win32_Processor.Architecture reported $($hostProcessor.Architecture)."
}
$image = [IO.BinaryReader]::new([IO.File]::OpenRead($exe))
try {
    if ($image.ReadUInt16() -ne 0x5A4D) { throw "Invalid DOS header in $exe." }
    $image.BaseStream.Position = 0x3C
    $image.BaseStream.Position = $image.ReadUInt32()
    if ($image.ReadUInt32() -ne 0x00004550) { throw "Invalid PE signature in $exe." }
    $imageMachine = $image.ReadUInt16()
    if ($imageMachine -ne $machines[$Architecture]) { throw "Expected a $Architecture PE image in $exe." }
} finally {
    $image.Dispose()
}

$clock = [Diagnostics.Stopwatch]::StartNew()
$process = Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -PassThru
try {
    [UInt16]$processMachine = 0
    [UInt16]$nativeMachine = 0
    if (-not [RedlightShellSmoke.NativeMethods]::IsWow64Process2(
        $process.Handle, [ref]$processMachine, [ref]$nativeMachine
    )) {
        throw [ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error())
    }
    if ($nativeMachine -ne $machines[$HostArchitecture] -or
        ($Architecture -eq $HostArchitecture -and $processMachine -ne 0)) {
        throw ('Unexpected IsWow64Process2 values. Host 0x{0:X4}, emulation type 0x{1:X4}.' -f
            $nativeMachine, $processMachine)
    }
    $imagePath = [Text.StringBuilder]::new(32768)
    $imagePathLength = $imagePath.Capacity
    if (-not [RedlightShellSmoke.NativeMethods]::QueryFullProcessImageName(
        $process.Handle, 0, $imagePath, [ref]$imagePathLength
    )) {
        throw [ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error())
    }
    if ($imagePath.ToString() -ne $exe) {
        throw "Expected to launch $exe, but the running process image is $imagePath."
    }

    $windowObservedMs = $null
    $windowTitle = $null
    $titles = @()
    while ($clock.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
        $process.Refresh()
        if ($process.HasExited) {
            throw "RedlightShell exited before the disconnected window appeared. Exit code $($process.ExitCode)."
        }
        if ($process.MainWindowHandle -ne [IntPtr]::Zero) {
            if ($null -eq $windowObservedMs) { $windowObservedMs = $clock.ElapsedMilliseconds }
            $window = [Windows.Automation.AutomationElement]::FromHandle($process.MainWindowHandle)
            $windowTitle = $window.Current.Name
            $titles = @($window.FindAll(
                [Windows.Automation.TreeScope]::Descendants,
                [Windows.Automation.Condition]::TrueCondition
            ) | ForEach-Object { $_.Current.Name } | Where-Object { $_ } | Select-Object -Unique)
            if ($window.Current.ProcessId -eq $process.Id -and
                $windowTitle -eq 'Redlight' -and ($titles -match '\bEngine disconnected\b')) {
                $disconnectedObservedMs = $clock.ElapsedMilliseconds
                $windows = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
                return [pscustomobject]@{
                    windows = $windows.DisplayVersion
                    osBuild = "$($windows.CurrentBuildNumber).$($windows.UBR)"
                    architecture = $Architecture
                    hostArchitecture = $HostArchitecture
                    imagePath = $imagePath.ToString()
                    imageMachine = '0x{0:X4}' -f $imageMachine
                    hostMachine = '0x{0:X4}' -f $nativeMachine
                    processMachine = '0x{0:X4}' -f $processMachine
                    processId = $process.Id
                    windowTitle = $windowTitle
                    windowObservedMs = $windowObservedMs
                    disconnectedObservedMs = $disconnectedObservedMs
                    visibleText = $titles
                }
            }
        }
        Start-Sleep -Milliseconds 100
    }
    throw "RedlightShell did not show its disconnected state within $TimeoutSeconds seconds. Window: '$windowTitle'. Text: $($titles -join ' | ')"
} finally {
    $process.Refresh()
    if (-not $process.HasExited) {
        if (-not $process.CloseMainWindow() -or -not $process.WaitForExit(5000)) {
            $process.Kill()
        }
    }
    $process.Dispose()
}
