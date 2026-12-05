using System.Runtime.Versioning;
using Microsoft.Win32;
using Redlight.Services;

[SupportedOSPlatform("windows")]
internal static class LoginStartupTests
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovalKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string Entry = "Redlight";

    internal static void Run()
    {
        string testKey = $@"Software\Redlight.LoginStartupTests.{Guid.NewGuid():N}";
        var directory = Directory.CreateTempSubdirectory("Redlight Startup ");
        try
        {
            using var user = Registry.CurrentUser.CreateSubKey(testKey);
            string host = Path.Combine(directory.FullName, "Redlight.Host.exe");
            File.WriteAllBytes(host, []);
            string command = $"\"{host}\"";
            Require(LoginStartup.GetStatus(user, host) == (false, false, false), "A fresh profile has no startup registration.");
            LoginStartup.SetEnabled(user, true, host);
            using var run = user.OpenSubKey(RunKey, writable: true)!;
            Require(run.GetValue(Entry) as string == command && run.GetValueKind(Entry) == RegistryValueKind.String &&
                LoginStartup.GetStatus(user, host) == (true, false, false), "Enabling writes the quoted startup command.");
            LoginStartup.SetEnabled(user, false, host);
            Require(run.GetValue(Entry) is null && LoginStartup.GetStatus(user, host) == (false, false, false),
                "Disabling removes the startup command.");

            using var approval = user.CreateSubKey(ApprovalKey);
            foreach (byte marker in new byte[] { 3, 7 })
            {
                byte[] disabled = [marker, 0, 0, 0, 0x11, 0x42, 0x53, 0x64, 0x75, 0x86, 0x97, 0xa8];
                approval.SetValue(Entry, disabled, RegistryValueKind.Binary);
                string old = $"\"{Path.Combine(directory.FullName, "old.exe")}\"";
                run.SetValue(Entry, old, RegistryValueKind.String);
                ExpectDenial(user, host);
                Require(run.GetValue(Entry) as string == old && LoginStartup.GetStatus(user, host) == (false, true, true),
                    "A disabled, different startup command must stay untouched.");
                LoginStartup.SetEnabled(user, false, host);
                ExpectDenial(user, host);
                Require(run.GetValue(Entry) as string == command && LoginStartup.GetStatus(user, host) == (true, true, false),
                    "A disabled approval must allow the canonical Run entry to be restored for Windows Settings.");
                ExpectDenial(user, host);
                Require(run.GetValue(Entry) as string == command && approval.GetValue(Entry) is byte[] actual &&
                    actual.SequenceEqual(disabled), "Repeated denied requests preserve the registration and OS approval bytes exactly.");
                LoginStartup.SetEnabled(user, false, host);
                Require(run.GetValue(Entry) is null && approval.GetValue(Entry) is byte[] afterOff && afterOff.SequenceEqual(disabled),
                    "Turning the app setting off preserves the OS approval bytes.");
            }
            Console.WriteLine("Startup registration and approval recovery checks passed.");
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(testKey, throwOnMissingSubKey: false);
            directory.Delete(recursive: true);
        }
    }

    private static void ExpectDenial(RegistryKey user, string host)
    {
        try
        {
            LoginStartup.SetEnabled(user, true, host);
            throw new Exception("Disabled Windows approval was not reported.");
        }
        catch (InvalidOperationException error) when (error.Message == "Allow Redlight in Windows Startup Apps first.") { }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
