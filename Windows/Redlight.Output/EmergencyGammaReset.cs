using System.Runtime.InteropServices;
using System.Text.Json;

namespace Redlight.Output;

public sealed record EmergencyGammaDisplay(string Source, string Status, string? Baseline, string Detail);
public sealed record EmergencyGammaResult(string? Error, string? Warning, IReadOnlyList<EmergencyGammaDisplay> Displays)
{
    public bool Ok => Error is null;
}

/// <summary>Gamma emergency recovery. The caller must hold the desktop owner mutex.</summary>
public sealed class EmergencyGammaReset
{
    private readonly GammaOwnershipJournal journal;
    private readonly IReadOnlyDictionary<string, GammaLease>? beforeShutdown;

    private EmergencyGammaReset(GammaOwnershipJournal journal, IReadOnlyDictionary<string, GammaLease>? beforeShutdown)
    {
        this.journal = journal;
        this.beforeShutdown = beforeShutdown;
    }

    /// <summary>Read the atomic journal before the owner restores and retires its calibration.</summary>
    public static EmergencyGammaReset Prepare()
    {
        var journal = GammaOwnershipJournal.ForCurrentUser();
        return new(journal, journal.Read());
    }

    public static bool IsLocalDesktopAvailable() => GammaWindowsEndpoint.ActiveSources() is { Count: > 0 };

    public EmergencyGammaResult Run()
    {
        using var gamma = GammaWindowsEndpoint.AcquireExclusive();
        if (gamma is null)
            return new("Another display tool owns the SDR gamma writer for this session.", null, []);
        using var guard = journal.Acquire();
        if (guard is null)
            return new("The SDR gamma recovery journal is busy or inaccessible.", null, []);

        var current = journal.Read();
        return Reset(GammaWindowsEndpoint.ActiveSources, GammaWindowsEndpoint.Open,
            () => RecordIntent(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                GammaWindowsEndpoint.SessionIdentity()),
            current, beforeShutdown, journal.Write, journal.Quarantine);
    }

    internal static EmergencyGammaResult Reset(Func<IReadOnlyList<string>?> activeSources, Func<string, IGammaEndpoint?> open,
        Func<bool> mark, IReadOnlyDictionary<string, GammaLease>? current, IReadOnlyDictionary<string, GammaLease>? beforeShutdown,
        Func<IReadOnlyDictionary<string, GammaLease>, bool> writeJournal, Func<bool>? quarantineJournal = null)
    {
        if (activeSources() is not { Count: > 0 } sources)
            return new("Active displays are unavailable. Run this command from the unlocked local Windows desktop.", null, []);
        if (!mark())
            return new("The emergency reset marker could not be saved. No emergency ramps were written.", null, []);

        var remaining = current is null ? null : new Dictionary<string, GammaLease>(current, StringComparer.OrdinalIgnoreCase);
        var displays = new List<EmergencyGammaDisplay>(sources.Count);
        bool retired = false;
        foreach (var source in sources)
        {
            using var endpoint = open(source);
            if (endpoint is null)
            {
                displays.Add(new(source, "unavailable", null, "Could not open or identify the SDR display context."));
                continue;
            }
            if (!endpoint.Eligible)
            {
                displays.Add(new(source, "ineligible", null, "The display path is ineligible for SDR gamma."));
                continue;
            }

            var activeRamp = endpoint.Read();
            var owned = Match(current, source, endpoint, activeRamp);
            var saved = owned ?? Match(beforeShutdown, source, endpoint, activeRamp);
            var baseline = saved is null ? "linear" : "capturedCalibration";
            var ramp = saved?.Baseline ?? GammaRamp.Compose(null, 1, 1, false);

            if (!Matches(activeRamp, ramp))
            {
                using var confirmed = open(source);
                if (confirmed is null || !confirmed.Eligible || confirmed.Context != endpoint.Context)
                {
                    displays.Add(new(source, "unavailable", baseline, "The display context changed before the reset."));
                    continue;
                }
                if (saved is not null && saved.Context != endpoint.Context && !Matches(confirmed.Read(), activeRamp))
                {
                    displays.Add(new(source, "unavailable", baseline, "The owned ramp changed before the reset."));
                    continue;
                }
                confirmed.Write(ramp);
            }

            using var after = open(source);
            if (after is null || !after.Eligible || after.Context != endpoint.Context || !Matches(after.Read(), ramp))
            {
                displays.Add(new(source, "unverified", baseline, "The driver did not confirm the requested ramp."));
                continue;
            }

            displays.Add(new(source, "verified", baseline, saved is null
                ? "A linear ramp was confirmed. It may replace custom calibration."
                : "The captured calibration was confirmed."));
            if (owned is not null)
                retired |= remaining!.Remove(source);
        }

        string? warning = current is null ? "The ownership journal could not be read." : null;
        if (retired && !writeJournal(remaining!))
            warning = "The verified reset succeeded, but the previous ownership data could not be retired.";

        string? error = null;
        if (!displays.Any(display => display.Status == "verified"))
            error = "No display ramp reset was verified.";
        else if (displays.Any(display => display.Status is "unverified" or "unavailable"))
            error = "The reset could not be verified on every eligible display.";
        if (current is null && error is null && quarantineJournal is not null)
            warning = quarantineJournal()
                ? "The verified reset quarantined the unreadable SDR gamma ownership journal."
                : "The verified reset succeeded, but the unreadable SDR gamma ownership journal could not be quarantined.";
        return new(error, warning, displays);
    }

    private static GammaLease? Match(IReadOnlyDictionary<string, GammaLease>? entries, string source,
        IGammaEndpoint endpoint, ushort[]? activeRamp)
    {
        if (entries is null || !entries.TryGetValue(source, out var lease))
            return null;
        if (lease.Context == endpoint.Context)
            return lease;
        return lease.CalibrationContext is not null && lease.CalibrationContext == endpoint.CalibrationContext &&
            (Matches(activeRamp, lease.Owned) || Matches(activeRamp, lease.Previous)) ? lease : null;
    }

    private static bool Matches(ushort[]? current, ushort[]? requested) =>
        current is not null && requested is not null && current.AsSpan().SequenceEqual(requested);

    private static bool RecordIntent(string userData, string? session)
    {
        if (!Path.IsPathFullyQualified(userData) || session is null)
            return false;
        string directory = Path.Combine(userData, "Redlight", "State");
        string path = Path.Combine(directory, "sdr-gamma-user-reset.json");
        string pending = path + ".tmp";
        try
        {
            using (var file = new FileStream(pending, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.WriteThrough))
            {
                JsonSerializer.Serialize(file, new { version = 1, session, requestedAt = DateTimeOffset.UtcNow });
                file.Flush(flushToDisk: true);
            }
            return MoveFileEx(pending, path, 0x1 | 0x8); // Replace existing, write through.
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);
}
