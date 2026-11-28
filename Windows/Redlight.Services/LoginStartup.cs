using Microsoft.Win32;
using System.Runtime.Versioning;

namespace Redlight.Services;

[SupportedOSPlatform("windows")]
public static class LoginStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovalKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string Entry = "Redlight";

    public static bool IsEnabled => GetStatus().Enabled;

    public static (bool Enabled, bool RequiresApproval) GetStatus()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        if (run?.GetValue(Entry) is not string { Length: > 0 })
            return (false, false);

        using var approval = Registry.CurrentUser.OpenSubKey(ApprovalKey);
        bool disabled = IsDisabled(approval?.GetValue(Entry));
        return (!disabled, disabled);
    }

    public static void SetEnabled(bool enabled, string executablePath)
    {
        if (!enabled)
        {
            using var existingRun = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            existingRun?.DeleteValue(Entry, throwOnMissingValue: false);
            return;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        var path = Path.GetFullPath(executablePath);
        if (path.Contains('"') || !File.Exists(path))
            throw new FileNotFoundException("The Redlight startup executable is unavailable.", path);
        if (path.Length + 2 > 260)
            throw new ArgumentException("Windows startup commands are limited to 260 characters.", nameof(executablePath));

        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        run.SetValue(Entry, $"\"{path}\"", RegistryValueKind.String);

        // Clear an existing Explorer disable override after registering the intended executable.
        using var approval = Registry.CurrentUser.OpenSubKey(ApprovalKey);
        if (IsDisabled(approval?.GetValue(Entry)))
        {
            using var writableApproval = Registry.CurrentUser.OpenSubKey(ApprovalKey, writable: true);
            writableApproval?.DeleteValue(Entry, throwOnMissingValue: false);
        }
    }

    private static bool IsDisabled(object? approval) =>
        approval is byte[] { Length: > 0 } state && state[0] is 3 or 7;
}
