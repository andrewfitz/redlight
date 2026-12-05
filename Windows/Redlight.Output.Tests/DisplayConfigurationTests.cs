using static Redlight.Output.DisplayConfiguration;

internal static class DisplayConfigurationTests
{
    internal static void Run()
    {
        Check(ClassifyColorMode(0, 0x10) == ColorMode.Sdr);
        Check(ClassifyColorMode(1, AdvancedColorActive) == ColorMode.AdvancedColor);
        Check(ClassifyColorMode(2, AdvancedColorActive | 0x20) == ColorMode.Hdr);
        Check(ClassifyColorMode(2, 0x10) == ColorMode.Unknown);
        Check(ClassifyColorMode(0, AdvancedColorActive) == ColorMode.Unknown);
        Check(ClassifyColorMode(3, AdvancedColorActive) == ColorMode.Unknown);

        var adapter = new Luid(41, 0);
        var hdr = new Output("hdr-monitor", "HDR", ColorMode.Hdr, false, adapter, 4, adapter, 1);
        var sdr = new Output("sdr-monitor", "SDR", ColorMode.Sdr, true, adapter, 6, adapter, 2);
        var outputs = new Dictionary<string, List<Output>>
        {
            ["DISPLAY1"] = [hdr],
            ["DISPLAY2"] = [sdr]
        };

        var previousSources = new HashSet<string>(["display2", "display1"], StringComparer.OrdinalIgnoreCase);
        Check(!InventorySourcesChanged(previousSources, outputs),
            "Source names may differ in order or case without requiring a refresh.");
        Check(InventorySourcesChanged(previousSources, null),
            "The first incomplete poll must refresh previously verified inventory.");
        Check(!InventorySourcesChanged(null, null),
            "An incomplete poll does not change already-unknown inventory.");
        Check(InventorySourcesChanged(null, outputs),
            "A complete poll must restore verified inventory after an incomplete poll.");
        outputs["DISPLAY3"] = [sdr with { SourceId = 7, TargetId = 3 }];
        Check(InventorySourcesChanged(previousSources, outputs),
            "Adding an independent display must refresh the inventory even if every existing target is unchanged.");
        outputs.Remove("DISPLAY2");
        Check(InventorySourcesChanged(previousSources, outputs),
            "Replacing an independent source must refresh the inventory even if the source count stays the same.");
        outputs.Remove("DISPLAY3");
        Check(InventorySourcesChanged(previousSources, outputs), "Removing a source must refresh the inventory.");
        outputs["DISPLAY2"] = [sdr];

        Check(ResolveProfileTarget(outputs, "HDR-MONITOR", requireHdr: true) == ProfileTarget(hdr));
        Check(ResolveProfileTarget(outputs, "sdr-monitor", requireHdr: true) is null);
        outputs["DISPLAY1"] = [hdr with { Mode = ColorMode.Sdr }];
        Check(ResolveProfileTarget(outputs, "hdr-monitor", requireHdr: true) is null);
        Check(ResolveProfileTarget(outputs, "hdr-monitor", requireHdr: false) == ProfileTarget(hdr));

        Check(SourceColorMode(null) == ColorMode.Unknown);
        Check(SourceColorMode([sdr, sdr with { TargetId = 3 }]) == ColorMode.Sdr);
        Check(SourceColorMode([hdr, sdr]) == ColorMode.AdvancedColor);

        outputs["DISPLAY1"] = [hdr, sdr];
        Check(ResolveProfileTarget(outputs, "hdr-monitor", requireHdr: false) is null);
        outputs["DISPLAY1"] = [hdr with { InternalPanel = null }];
        Check(ResolveProfileTarget(outputs, "hdr-monitor", requireHdr: true) is null);
        outputs["DISPLAY1"] = [hdr];
        outputs["DISPLAY2"] = [sdr with { SourceId = hdr.SourceId }];
        Check(ResolveProfileTarget(outputs, "hdr-monitor", requireHdr: false) is null);
        outputs["DISPLAY2"] = [hdr with { SourceId = sdr.SourceId }];
        Check(ResolveProfileTarget(outputs, "hdr-monitor", requireHdr: false) is null);
    }

    private static void Check(bool condition, string message = "Display mode or HDR profile target classification failed.")
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
