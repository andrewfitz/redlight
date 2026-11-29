using System.Security.Cryptography;
using System.Text;

namespace Redlight.Client;

public static class ProductProfile
{
    public const string DirectoryVariable = "REDLIGHT_PROFILE_DIR";

    private static readonly Lazy<string?> DirectoryOverride = new(ReadOverride);
    private static readonly Lazy<string> PipeSuffix = new(() => DirectoryOverride.Value is { } path ?
        "." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..24] : "");

    public static string SettingsDirectory => DirectoryOverride.Value ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Redlight", "State");

    public static bool IsDefault => DirectoryOverride.Value is null;

    public static string PipeName => PipeProtocol.SessionName() + PipeSuffix.Value;
    public static string InstanceScope => PipeName;
    public static string DesktopOwnerMutex => @"Local\Redlight.DisplayOwner";
    internal static string LegacyDesktopOwnerMutex => @"Local\" + PipeProtocol.SessionName() + ".DisplayOwner";
    public static string EmergencyResetMutex => @"Local\" + PipeProtocol.SessionName() + ".EmergencyReset";
    public static string EmergencyStopEvent => @"Local\" + PipeProtocol.SessionName() + ".EmergencyStop";
    public static string ProfileOwnerMutex => @"Local\" + InstanceScope + ".ProfileOwner";
    public const int DesktopAlreadyOwnedExitCode = 3;
    public const int UnsupportedWindowsExitCode = 4;
    public const int NonInteractiveExitCode = 5;
    public const int ElevatedExitCode = 6;

    private static string? ReadOverride()
    {
        var path = Environment.GetEnvironmentVariable(DirectoryVariable);
        if (string.IsNullOrEmpty(path))
            return null;
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidOperationException(DirectoryVariable + " must be an absolute path.");

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
}
