using System.Runtime.InteropServices;
using System.Text.Json;

namespace Redlight.Output;

internal sealed record GammaLease(string Context, ushort[] Baseline, ushort[] Owned, ushort[]? Previous)
{
    internal string? CalibrationContext { get; init; }
    internal bool Dormant { get; init; }
    internal bool Recovery { get; init; }
}

internal sealed class GammaOwnershipJournal(string directory, Func<string?> boot,
    Func<byte[], byte[]?> protect, Func<byte[], byte[]?> unprotect)
{
    private const int MaxSources = 32;
    private const int MaxBytes = 512 * 1024;
    private const int Version = 2;
    private const string JournalName = "sdr-gamma-ownership";
    private string JournalPath => Path.Combine(directory, JournalName + ".bin");
    private string TempPath => Path.Combine(directory, JournalName + ".tmp");

    internal static GammaOwnershipJournal ForCurrentUser() => ForDirectory(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Redlight", "State"));

    internal static GammaOwnershipJournal ForDirectory(string directory) =>
        new(directory, GammaWindowsEndpoint.BootIdentity, Protect, Unprotect);

    // The file guard serializes concurrent instances across profiles and sessions of this user.
    internal IDisposable? Acquire()
    {
        if (!Path.IsPathFullyQualified(directory))
            return null;

        try
        {
            Directory.CreateDirectory(directory);
            return new FileStream(Path.Combine(directory, JournalName + ".lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }
        catch (Exception error) when (StorageError(error))
        {
            return null;
        }
    }

    internal IReadOnlyDictionary<string, GammaLease>? Read()
    {
        string? identity = boot();
        if (identity is null)
            return null;

        try
        {
            using var file = new FileStream(JournalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is <= 0 or > MaxBytes)
                return null;

            var bytes = new byte[file.Length];
            file.ReadExactly(bytes);
            if (unprotect(bytes) is not { Length: > 0 and <= MaxBytes } data)
                return null;

            var stored = JsonSerializer.Deserialize<Snapshot>(data);
            if (stored is null || stored.Version is not (1 or Version) || !ValidContext(stored.Session) ||
                stored.Items is null || stored.Items.Count > MaxSources)
                return null;

            var entries = new Dictionary<string, GammaLease>(StringComparer.OrdinalIgnoreCase);
            foreach ((string source, Entry entry) in stored.Items)
            {
                if (!ValidSource(source) || entry is null || !ValidContext(entry.Context) ||
                    (entry.CalibrationContext is not null && !ValidContext(entry.CalibrationContext)) ||
                    !ValidRamps(entry.Baseline, entry.Owned, entry.Previous) ||
                    !entries.TryAdd(source, new(entry.Context, entry.Baseline, entry.Owned, entry.Previous)
                    {
                        CalibrationContext = entry.CalibrationContext,
                        Recovery = true
                    }))
                    return null;
            }

            // Version 1 identifies a login, so it cannot distinguish another
            // login from another boot. Recover its authenticated entries only
            // after the usual exact ramp and context checks.
            return stored.Version == 1 || string.Equals(identity, stored.Session, StringComparison.Ordinal)
                ? entries : new Dictionary<string, GammaLease>(StringComparer.OrdinalIgnoreCase);
        }
        catch (FileNotFoundException)
        {
            return new Dictionary<string, GammaLease>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception error) when (StorageError(error) || error is JsonException)
        {
            return null;
        }
    }

    internal bool Write(IReadOnlyDictionary<string, GammaLease> entries)
    {
        string? identity = boot();
        if (!ValidContext(identity) || entries.Count > MaxSources ||
            entries.Any(item => !ValidSource(item.Key) || !ValidContext(item.Value.Context) ||
                (item.Value.CalibrationContext is not null && !ValidContext(item.Value.CalibrationContext)) ||
                !ValidRamps(item.Value.Baseline, item.Value.Owned, item.Value.Previous)))
            return false;

        try
        {
            var stored = new Snapshot(Version, identity!, entries.ToDictionary(
                item => item.Key,
                item => new Entry(item.Value.Context, item.Value.Baseline, item.Value.Owned, item.Value.Previous,
                    item.Value.CalibrationContext)));
            var data = JsonSerializer.SerializeToUtf8Bytes(stored);
            if (protect(data) is not { Length: > 0 and <= MaxBytes } bytes)
                return false;

            // A killed writer either leaves the previous snapshot or installs the new complete snapshot.
            using (var file = new FileStream(TempPath, FileMode.Create, FileAccess.Write, FileShare.None,
                bufferSize: 4096, FileOptions.WriteThrough))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }

            if (OperatingSystem.IsWindows())
                return MoveFileEx(TempPath, JournalPath, 0x1 | 0x8); // Replace existing, write through.

            File.Move(TempPath, JournalPath, overwrite: true);
            return true;
        }
        catch (Exception error) when (StorageError(error))
        {
            return false;
        }
    }

    // The caller holds the journal guard and has verified the explicit reset.
    internal bool Quarantine()
    {
        try
        {
            File.Move(JournalPath, JournalPath + ".unreadable", overwrite: true);
            return true;
        }
        catch (FileNotFoundException)
        {
            return true;
        }
        catch (Exception error) when (StorageError(error))
        {
            return false;
        }
    }

    private static bool ValidSource(string? value) => value is { Length: > 11 and <= 32 } &&
        value.StartsWith(@"\\.\DISPLAY", StringComparison.OrdinalIgnoreCase) &&
        value.AsSpan(11).IndexOfAnyExceptInRange('0', '9') < 0;

    private static bool ValidContext(string? value) => value is { Length: 64 } &&
        value.All(Uri.IsHexDigit);

    private static bool ValidRamps(ushort[]? baseline, ushort[]? owned, ushort[]? previous) =>
        baseline is not null && GammaRamp.IsUsableBaseline(baseline) && owned?.Length == GammaRamp.Words &&
        (previous is null || previous.Length == GammaRamp.Words);

    private static bool StorageError(Exception error) => error is IOException or UnauthorizedAccessException;

    internal static byte[]? Protect(byte[] data) => Transform(data, encrypt: true);
    internal static byte[]? Unprotect(byte[] data) => Transform(data, encrypt: false);

    private static unsafe byte[]? Transform(byte[] data, bool encrypt)
    {
        // DPAPI current-user encryption provides integrity and does not require the caller to manage a key.
        if (!OperatingSystem.IsWindows())
            return null;
        fixed (byte* bytes = data)
        {
            var input = new Blob(data.Length, (nint)bytes);
            bool result = encrypt
                ? CryptProtectData(in input, null, 0, 0, 0, 1, out Blob output)
                : CryptUnprotectData(in input, 0, 0, 0, 0, 1, out output);
            try
            {
                if (!result || output.Length is <= 0 or > MaxBytes || output.Data == 0)
                    return null;
                byte[] transformed = new byte[output.Length];
                Marshal.Copy(output.Data, transformed, 0, transformed.Length);
                return transformed;
            }
            finally
            {
                if (output.Data != 0)
                    LocalFree(output.Data);
            }
        }
    }

    private sealed record Snapshot(int Version, string Session, Dictionary<string, Entry> Items);
    private sealed record Entry(string Context, ushort[] Baseline, ushort[] Owned, ushort[]? Previous,
        string? CalibrationContext);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Blob(int Length, nint Data);

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint handle);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CryptProtectData(in Blob input, string? description, nint entropy, nint reserved,
        nint prompt, uint flags, out Blob output);

    [DllImport("crypt32.dll", ExactSpelling = true)]
    private static extern bool CryptUnprotectData(in Blob input, nint description, nint entropy, nint reserved,
        nint prompt, uint flags, out Blob output);
}
