using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;

namespace Redlight.Updates;

internal static class InstalledUpdater
{
    // Hold both files read-only through dispatch into the signed script. Derive their paths from
    // the canonical install, never from a release response, profile setting or PATH.
    private const string Bootstrap = """
        $ErrorActionPreference = 'Stop'
        $root = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Programs\Redlight'
        $hostFile = Join-Path $root 'Redlight.Host.exe'
        $helper = Join-Path $root 'Update-Redlight.ps1'
        $RedlightUpdaterTrustLocks = @()
        try {
            foreach ($file in @($hostFile, $helper)) {
                $RedlightUpdaterTrustLocks += [IO.File]::Open($file, 'Open', 'Read', 'Read')
            }
            $hostSignature = Microsoft.PowerShell.Security\Get-AuthenticodeSignature -LiteralPath $hostFile
            $scriptSignature = Microsoft.PowerShell.Security\Get-AuthenticodeSignature -LiteralPath $helper
            if ($hostSignature.Status -ne 'Valid' -or $scriptSignature.Status -ne 'Valid' -or
                $hostSignature.SignatureType -ne 'Authenticode' -or $scriptSignature.SignatureType -ne 'Authenticode' -or
                $hostSignature.SignerCertificate.Thumbprint -ne $scriptSignature.SignerCertificate.Thumbprint) { exit 1 }
            $parameters = @{ Mode = $env:REDLIGHT_UPDATE_MODE }
            if ($parameters.Mode -ne 'Probe') { $parameters.Version = $env:REDLIGHT_UPDATE_VERSION }
            if ($parameters.Mode -eq 'Install') { $parameters.ParentProcessId = [int]$env:REDLIGHT_UPDATE_PARENT }
            & $helper @parameters
            exit $LASTEXITCODE
        } finally { foreach ($held in $RedlightUpdaterTrustLocks) { $held.Dispose() } }
        """;

    private static Process? Launch(string mode, string? version)
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Redlight");
        if (!OperatingSystem.IsWindows() ||
            !string.Equals(Environment.ProcessPath, Path.Combine(root, "Redlight.Host.exe"), StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(root, "Update-Redlight.ps1")))
            return null;
        string system = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0");
        var start = new ProcessStartInfo(Path.Combine(system, "powershell.exe"))
        {
            WorkingDirectory = system, UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", Bootstrap })
            start.ArgumentList.Add(arg);
        start.Environment["PSModulePath"] = Path.Combine(system, "Modules");
        start.Environment["REDLIGHT_UPDATE_MODE"] = mode;
        start.Environment["REDLIGHT_UPDATE_VERSION"] = version;
        start.Environment["REDLIGHT_UPDATE_PARENT"] = Environment.ProcessId.ToString();
        return Process.Start(start);
    }

    internal static async Task<bool> RunAsync(string mode, string? version, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            using var process = Launch(mode, version);
            if (process is null)
                return false;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(mode == "Probe" ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(15));
            try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                token.ThrowIfCancellationRequested();
                return false;
            }
            return process.ExitCode == 0;
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static bool Install(string version)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
                return false;
            using var identity = WindowsIdentity.GetCurrent();
            // Older Redlight installers send ordinary Quit. They hold this mutex before
            // touching the running app and must exclusively own the upgrade or uninstall.
            if (identity.User is null)
                return false;
            if (Mutex.TryOpenExisting(@"Global\Redlight.Setup." + identity.User.Value, out var setup))
            {
                setup.Dispose();
                return false;
            }
            using var process = Launch("Install", version);
            return process is not null;
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return false;
        }
    }
}
