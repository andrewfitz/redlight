using System.Diagnostics;
using System.Text.Json;

namespace Redlight.Output;

internal sealed record DesktopMatrixLease(string Session, string[] OutputKeys, float[] VerifiedMatrix);

internal interface IDesktopMatrixRecovery
{
    DesktopMatrixLease? Read();
    void Save(DesktopMatrixLease lease);
    void Clear();
}

internal sealed class DesktopMatrixRecovery(string path) : IDesktopMatrixRecovery
{
    internal static DesktopMatrixRecovery ForCurrentSession()
    {
        using var process = Process.GetCurrentProcess();
        return new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Redlight", "State", $"desktop-color-owner-v1-{process.SessionId}.bin"));
    }

    public DesktopMatrixLease? Read()
    {
        RequireAbsolutePath();
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length is <= 0 or > 64 * 1024)
                throw new InvalidDataException("The saved desktop color state is too large.");
            var protectedData = new byte[stream.Length];
            stream.ReadExactly(protectedData);
            var data = GammaOwnershipJournal.Unprotect(protectedData) ??
                throw new InvalidDataException("Windows could not decrypt the saved desktop color state.");
            var lease = JsonSerializer.Deserialize<DesktopMatrixLease>(data);
            if (lease is null || lease.Session is not { Length: 64 } ||
                lease.OutputKeys is not { Length: > 0 and <= 32 } ||
                lease.OutputKeys.Any(string.IsNullOrWhiteSpace) ||
                lease.VerifiedMatrix is not { Length: 25 } || lease.VerifiedMatrix.Any(value => !float.IsFinite(value)))
                throw new InvalidDataException("The saved desktop color state is invalid.");
            return lease;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public void Save(DesktopMatrixLease lease)
    {
        RequireAbsolutePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".next";
        var data = GammaOwnershipJournal.Protect(JsonSerializer.SerializeToUtf8Bytes(lease)) ??
            throw new IOException("Windows could not protect the saved desktop color state.");
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            stream.Write(data);
        File.Move(temporary, path, overwrite: true);
    }

    public void Clear()
    {
        RequireAbsolutePath();
        File.Delete(path);
        File.Delete(path + ".next");
    }

    private void RequireAbsolutePath()
    {
        if (!Path.IsPathFullyQualified(path))
            throw new IOException("The desktop color recovery directory is unavailable.");
    }
}
