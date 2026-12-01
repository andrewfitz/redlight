using Microsoft.Win32;
using System.Runtime.Versioning;

namespace Redlight.Services;

[SupportedOSPlatform("windows")]
public static class LoginStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovalKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string Entry = "Redlight";

    public static (bool Enabled, bool RequiresApproval, bool PathMismatch) GetStatus(string executablePath) =>
        GetStatus(Registry.CurrentUser, executablePath);

    internal static (bool Enabled, bool RequiresApproval, bool PathMismatch) GetStatus(RegistryKey user, string executablePath)
    {
        using var run = user.OpenSubKey(RunKey);
        if (run?.GetValue(Entry) is not string { Length: > 0 } command)
            return (false, false, false);

        var path = Path.GetFullPath(executablePath);
        command = command.Trim();
        bool matches = string.Equals(command, $"\"{path}\"", StringComparison.OrdinalIgnoreCase)
            || !path.Any(char.IsWhiteSpace) && string.Equals(command, path, StringComparison.OrdinalIgnoreCase);
        using var approval = user.OpenSubKey(ApprovalKey);
        bool disabled = IsDisabled(approval?.GetValue(Entry));
        return (matches, disabled, !matches);
    }

    public static void SetEnabled(bool enabled, string executablePath) =>
        SetEnabled(Registry.CurrentUser, enabled, executablePath);

    internal static void SetEnabled(RegistryKey user, bool enabled, string executablePath)
    {
        if (!enabled)
        {
            using var existingRun = user.OpenSubKey(RunKey, writable: true);
            existingRun?.DeleteValue(Entry, throwOnMissingValue: false);
            return;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        var path = Path.GetFullPath(executablePath);
        if (path.Contains('"') || !File.Exists(path))
            throw new FileNotFoundException("The Redlight startup executable is unavailable.", path);
        if (path.Length + 2 > 260)
            throw new ArgumentException("Windows startup commands are limited to 260 characters.", nameof(executablePath));

        using var approval = user.OpenSubKey(ApprovalKey);
        bool disabled = IsDisabled(approval?.GetValue(Entry));
        using var run = user.CreateSubKey(RunKey);
        // Restore a missing registration so Windows Startup Apps can offer approval again.
        if (!disabled || run.GetValue(Entry, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is null)
            run.SetValue(Entry, $"\"{path}\"", RegistryValueKind.String);
        if (disabled)
            throw new InvalidOperationException("Allow Redlight in Windows Startup Apps first.");
    }

    private static bool IsDisabled(object? approval) =>
        approval is byte[] { Length: > 0 } state && state[0] is 3 or 7;
}
