using System.Diagnostics;
using Redlight.Engine;
using Redlight.Output;

if (args is ["--swatch-click-target", var filterProcess])
{
    if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
        throw new PlatformNotSupportedException("The click target requires a Windows desktop.");
    DesktopSwatch.RunClickTarget(int.Parse(filterProcess));
    return;
}

if (args is ["--read-desktop-matrix", .. var keys])
{
    if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
        throw new PlatformNotSupportedException("The desktop readback requires Windows 11 24H2.");
    LiveOutputChecks.PrintDesktopMatrix(keys);
    return;
}

DesktopColorTransformTests.Run();
DisplayConfigurationTests.Run();
MonitorColorMatrixTests.Run();
HdrProfileSessionTests.Run();

HdrColorProfileTests.Run();
HdrTintTests.Run();

if (args is ["--live-desktop-wide"])
{
    if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100))
        throw new PlatformNotSupportedException("The desktop-wide live check requires Windows 11 24H2.");
    LiveOutputChecks.VerifyDesktopWide();
    return;
}

if (args is ["--hdr-tint-warp"])
{
    if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
        throw new PlatformNotSupportedException("The FP16 WARP check requires a Windows desktop.");
    HdrTintTests.RunWarp();
    return;
}

Require(!DirectCompositionTint.IsHardwareAdapter("Microsoft Basic Render Driver", 0x1414, 0x008c, 0),
    "An unflagged Basic Render adapter must never select the hardware tint.");
Require(!DirectCompositionTint.IsHardwareAdapter("Unspecified adapter name", 0x1414, 0x008c, 0) &&
    !DirectCompositionTint.IsHardwareAdapter("Microsoft Basic Display Adapter", 0, 0, 0) &&
    !DirectCompositionTint.IsHardwareAdapter("Microsoft Basic Render Driver", 0, 0, 0) &&
    !DirectCompositionTint.IsHardwareAdapter("Software render adapter", 0, 0, 2) &&
    !DirectCompositionTint.IsHardwareAdapter("Remote adapter", 0, 0, 1),
    "Software and remote DXGI adapters must use layered fallback.");
Require(DirectCompositionTint.IsHardwareAdapter("Hardware adapter", 0x1414, 0x008d, 0) &&
    DirectCompositionTint.IsHardwareAdapter("Hardware adapter", 0x10de, 0x008c, 0),
    "Hardware tint must not exclude an entire vendor or a device ID belonging to a different vendor.");

foreach (uint connector in new uint[] { 6, 11, 13, 0x80000000 })
    Require(DisplayConfiguration.InternalPanel(connector) == true, $"Built-in connector {connector} was not recognized.");
foreach (uint connector in new uint[] { 0, 1, 2, 3, 4, 5, 8, 9, 10, 12, 14, 18 })
    Require(DisplayConfiguration.InternalPanel(connector) == false, $"External connector {connector} was not recognized.");
foreach (uint connector in new uint[] { 7, 15, 16, 17, 99, uint.MaxValue })
    Require(DisplayConfiguration.InternalPanel(connector) is null, $"Unknown or indirect connector {connector} was classified as physical.");

var neutral = new DisplayEffect("source", true, 100, 100, 100, false);
Require(OverlayTint.For(neutral) == default, "Neutral settings must remove the tint.");
Require(OverlayTint.For(neutral with { Enabled = false, Color = 0, Whitepoint = 0, Inverted = true }) == default,
    "Disabling a display must remove the tint independently of other settings.");
Require(OverlayTint.For(neutral with { Saturation = 0, Inverted = true }) == default,
    "An unsupported request must never produce an unrelated tint.");
Require(OverlayTint.For(neutral with { Whitepoint = 0 }) == new OverlayTint(191, 0),
    "Minimum neutral whitepoint must use a transparent black surface.");

var clock = Stopwatch.StartNew();
for (int whitepoint = 0; whitepoint <= 100; whitepoint++)
{
    int previousGreen = 0;
    int previousBlue = 0;
    for (int color = 0; color <= 100; color++)
    {
        var tint = OverlayTint.For(neutral with { Color = color, Whitepoint = whitepoint });
        Require(tint.Alpha <= OverlayTint.MaximumOpacity, "No setting may obscure the entire desktop.");
        int red = WhitePatch(tint, 0);
        int green = WhitePatch(tint, 8);
        int blue = WhitePatch(tint, 16);
        double white = 255 * (0.25 + 0.75 * whitepoint / 100.0);
        int darkest = 255 - OverlayTint.MaximumOpacity;
        Require(Math.Abs(red - white) <= 1, "Whitepoint must track the reference red endpoint.");
        Require(Math.Abs(green - Math.Max(darkest, white * color / 100.0)) <= 1,
            "Tint must approximate the reference green endpoint.");
        Require(Math.Abs(blue - Math.Max(darkest, white * Math.Max(0, (color - 50) / 50.0))) <= 1,
            "Tint must approximate the reference blue endpoint.");
        Require(red >= green && green >= blue, "Tint must avoid changing to a cooler channel ordering.");
        Require(green >= previousGreen && blue >= previousBlue, "Increasing color must remove tint monotonically.");
        previousGreen = green;
        previousBlue = blue;
    }
}
Console.WriteLine($"10,201 tint mappings verified in {clock.Elapsed.TotalMilliseconds:F2} ms.");

bool gpuTintWarp = args.Contains("--gpu-tint-warp", StringComparer.Ordinal);
bool gpuTintUnavailable = args.Contains("--gpu-tint-unavailable", StringComparer.Ordinal);
bool gpuTintHardware = args.Contains("--gpu-tint-hardware", StringComparer.Ordinal);
if (args.Contains("--live", StringComparer.Ordinal) || gpuTintWarp || gpuTintUnavailable || gpuTintHardware)
{
    if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 15063))
        throw new PlatformNotSupportedException("The live check requires a Windows desktop.");
    LiveOutputChecks.Run(args.Contains("--compositor", StringComparer.Ordinal),
        args.Contains("--capture-exclusion", StringComparer.Ordinal),
        args.Contains("--multi-monitor", StringComparer.Ordinal), gpuTintWarp, gpuTintUnavailable, gpuTintHardware);
}

static int WhitePatch(OverlayTint tint, int channel)
{
    int component = (int)((tint.ColorRef >> channel) & 255);
    return 255 - tint.Alpha + (component * tint.Alpha + 127) / 255;
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
