using Microsoft.Win32;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Runtime.InteropServices;

namespace Redlight.Updates;

internal static class InstalledUpdater
{
    private const string ReadyMessage = "Redlight updater ready";

    internal static string? FailureLog(string version, bool recentOnly = false)
    {
        if (!OperatingSystem.IsWindows() || !Version.TryParse(version, out var parsed) || parsed.Build < 0 || parsed.Revision != -1 || parsed.ToString() != version)
            return null;
        var architecture = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null
        };
        if (architecture is null)
            return null;
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Redlight", "Updates");
        string failure = Path.Combine(root, $"Redlight-{version}-win-{architecture}", "install.failed");
        return File.Exists(failure) && (!recentOnly || File.GetLastWriteTimeUtc(failure) > DateTime.UtcNow.AddHours(-1))
            ? Path.Combine(root, "install.log") : null;
    }

    private static string? InstalledHost()
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var host = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "Redlight", "Redlight.Host.exe");
        return string.Equals(Environment.ProcessPath, host, StringComparison.OrdinalIgnoreCase) ? host : null;
    }

    internal static bool IsRegisteredInstallation()
    {
        if (!OperatingSystem.IsWindows() || InstalledHost() is not { } host)
            return false;

        const string keyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Redlight";
        const string productId = "Redlight.Windows.PerUser.37f92d88-6913-4915-b902-9dcc504215fa";
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath);
            return key?.GetValue("ProductId") is string id && id == productId &&
                key.GetValue("InstallLocation") is string location &&
                string.Equals(location, Path.GetDirectoryName(host), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static Process? Launch(InstalledUpdateFiles files, string mode, string? version, bool relaunch = false)
    {
        if (!files.IsVerified)
            return null;

        string system = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0");
        var start = new ProcessStartInfo(Path.Combine(system, "powershell.exe"))
        {
            WorkingDirectory = system, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = mode == "Install"
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned",
            "-File", files.ScriptPath, "-Mode", mode })
            start.ArgumentList.Add(arg);
        if (version is not null)
        {
            start.ArgumentList.Add("-Version");
            start.ArgumentList.Add(version);
        }
        if (mode == "Install")
        {
            start.ArgumentList.Add("-ParentProcessId");
            start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            if (relaunch)
                start.ArgumentList.Add("-Relaunch");
        }
        start.Environment["PSModulePath"] = Path.Combine(system, "Modules");
        var process = Process.Start(start);
        if (process is null || mode != "Install")
            return process;

        // Keep the verified files and directories locked through PowerShell script loading.
        // Leave time for the host to return its reply within the client deadline.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        bool ready = false;
        try
        {
            ready = process.StandardOutput.ReadLineAsync(deadline.Token).AsTask().GetAwaiter().GetResult() == ReadyMessage;
            return ready ? process : null;
        }
        catch (OperationCanceledException) { return null; }
        finally
        {
            if (!ready)
            {
                try { Stop(process); }
                finally { process.Dispose(); }
            }
        }
    }

    internal static async Task<bool> RunAsync(string mode, string? version, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (InstalledHost() is not { } host)
            return false;
        try
        {
            using var files = new InstalledUpdateFiles(host);
            using var process = Launch(files, mode, version);
            if (process is null)
                return false;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(mode == "Stage" ? TimeSpan.FromMinutes(15) : TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { Stop(process); }
                finally
                {
                    // The helper owns the update lock until Windows finishes ending it.
                    try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                    catch (TimeoutException) { }
                }
                token.ThrowIfCancellationRequested();
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (Exception error) when (IsLaunchFailure(error))
        {
            return false;
        }
    }

    internal static bool Install(string version, bool relaunch)
    {
        if (!OperatingSystem.IsWindows() || InstalledHost() is not { } host)
            return false;
        try
        {
            using var setup = OpenSetupLock(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
            if (LegacySetupPresent())
                return false;
            using var files = new InstalledUpdateFiles(host);
            using var process = Launch(files, "Install", version, relaunch);
            return process is not null;
        }
        catch (Exception error) when (IsLaunchFailure(error))
        {
            return false;
        }
    }

    // The updater acquires the update lock first and invokes setup only after
    // this host process has exited.
    internal static FileStream OpenSetupLock(string localAppData)
    {
        var directory = Directory.CreateDirectory(Path.Combine(localAppData, "Redlight.OperationLocks"));
        if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException($"The operation lock directory is redirected: {directory.FullName}");

        var path = Path.Combine(directory.FullName, "Setup.lock");
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException($"The operation lock is redirected: {path}");
        }
        catch (FileNotFoundException) { }

        // The file stays in place after release to preserve a single lock across sessions.
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool LegacySetupPresent()
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is not { } sid)
            return false;

        // Older setup programs send an ordinary Quit while holding their setup
        // mutex. A global name belonging to a different account is irrelevant.
        try
        {
            if (!MutexAcl.TryOpenExisting(@"Global\Redlight.Setup." + sid, MutexRights.ReadPermissions, out var legacy))
                return false;
            using (legacy)
            {
                var owner = legacy.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
                return Equals(owner, sid) ||
                    owner is SecurityIdentifier ownerSid && ownerSid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);
            }
        }
        catch (Exception error) when (error is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            return false;
        }
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
    }

    private static bool IsLaunchFailure(Exception error) =>
        error is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException or CryptographicException;
}
