using System.ComponentModel;
using System.IO.Pipes;
using System.Security.Principal;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Redlight.Client;

public interface IProductClient
{
    Task<JsonElement> SendAsync(object command, CancellationToken cancellationToken = default);
    Task<JsonElement> SendAsync(object command, bool startIfMissing, CancellationToken cancellationToken = default);
}

public sealed class RedlightClient : IProductClient
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ExchangeTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StatusRetirementTimeout = TimeSpan.FromSeconds(2);

    public const string HostExecutable = "Redlight.Host.exe";
    public static string InstanceScope => ProductProfile.InstanceScope;
    public static string ShellExitEventName => @"Local\" + InstanceScope + ".ShellExit";
    private static string HostPath => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, HostExecutable));

    [SupportedOSPlatform("windows")]
    public static bool CommandEndpointExists() => !WindowsPipeAccess.IsMissing(ProductProfile.PipeName);

    [SupportedOSPlatform("windows")]
    public static bool IsHostProcess(uint processId) => WindowsPipeAccess.HasImagePath(processId, HostPath);

    public Task<JsonElement> SendAsync(object command, CancellationToken cancellationToken = default) =>
        SendAsync(command, startIfMissing: true, cancellationToken);

    public Task<JsonElement> SendAsync(object command, bool startIfMissing, CancellationToken cancellationToken = default) =>
        SendCoreAsync(command, startIfMissing, null, cancellationToken);

    public Task<JsonElement> SendWithStartupCommandAsync(object command, object commandWhenStarting,
        CancellationToken cancellationToken = default) =>
        SendCoreAsync(command, true, commandWhenStarting, cancellationToken);

    public Task<JsonElement> ReadExistingStatusAsync(CancellationToken cancellationToken = default) =>
        SendCoreAsync(new { command = "status" }, false, null, cancellationToken, recoverStatusOnDisconnect: true);

    // The opening popup may start its host once. Its second read waits for an endpoint
    // even if startup hasn't created the owner mutex yet. Neither read restarts a quitting host.
    public Task<JsonElement> ReadOpeningStatusAsync(bool startIfMissing, CancellationToken cancellationToken) =>
        SendCoreAsync(new { command = "status" }, startIfMissing, null, cancellationToken,
            mayRetryAfterQuit: false, openingStatus: true);

    private static async Task<JsonElement> SendCoreAsync(object command, bool startIfMissing,
        object? commandWhenStarting, CancellationToken cancellationToken, bool mayRetryAfterQuit = true,
        bool openingStatus = false, bool recoverStatusOnDisconnect = false)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Redlight's desktop host runs on Windows.");

        var pipeName = ProductProfile.PipeName;
        var payload = Encode(command);

        using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        startup.CancelAfter(StartupTimeout);
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);

        string timeoutMessage = "Timed out connecting to the Redlight engine.";
        try
        {
            if (WindowsPipeAccess.IsMissing(pipeName))
            {
                if (openingStatus && (!startIfMissing || IsOwned(ProductProfile.ProfileOwnerMutex)))
                {
                    if (OtherProfileOwnsDesktop())
                        throw new HostDesktopInUseException();
                    await pipe.ConnectAsync(startup.Token).ConfigureAwait(false);
                }
                else if (!startIfMissing)
                {
                    if (!IsOwned(ProductProfile.ProfileOwnerMutex) && WindowsPipeAccess.IsMissing(pipeName))
                        throw new HostUnavailableException();
                    await ConnectWhileOwnedAsync(pipe, pipeName, startup.Token).ConfigureAwait(false);
                }
                else
                {
                    if (OtherProfileOwnsDesktop())
                        throw new HostDesktopInUseException();
                    if (commandWhenStarting is not null)
                        payload = Encode(commandWhenStarting);
                    using var launched = StartHost();
                    await ConnectAfterLaunchAsync(pipe, launched, startup.Token).ConfigureAwait(false);
                }
            }
            else
            {
                await pipe.ConnectAsync(startup.Token).ConfigureAwait(false);
            }
            if (!WindowsPipeAccess.IsOwnedByCurrentUser(pipe))
                throw new UnauthorizedAccessException("The Redlight command endpoint belongs to a different Windows user.");
            using var hostProcess = WindowsPipeAccess.OpenExpectedServer(pipe, HostPath);
            if (hostProcess is null)
                throw new UnauthorizedAccessException("A different executable owns the Redlight command endpoint. Quit the other Redlight copy.");

            using var exchange = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            exchange.CancelAfter(ExchangeTimeout);
            timeoutMessage = "The Redlight engine did not answer the command in time.";
            byte[] reply;
            try
            {
                await PipeProtocol.WriteAsync(pipe, payload, exchange.Token).ConfigureAwait(false);
                reply = await PipeProtocol.ReadAsync(pipe, exchange.Token).ConfigureAwait(false);
            }
            catch (IOException error) when (recoverStatusOnDisconnect && WindowsPipeAccess.IsDisconnected(error))
            {
                // Quit can close the listeners before an overlapping status read receives its reply.
                // Restrict recovery to passive status. A mutation may already have reached the host.
                pipe.Dispose();
                if (!await WaitForStatusHostExitAsync(hostProcess, cancellationToken).ConfigureAwait(false))
                    throw;
                return await SendCoreAsync(command, startIfMissing, commandWhenStarting, cancellationToken)
                    .ConfigureAwait(false);
            }
            try { await pipe.WriteAsync(new byte[] { 0 }, exchange.Token).ConfigureAwait(false); }
            catch (IOException) { } // The complete reply has already arrived.
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
            using var document = JsonDocument.Parse(reply, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("v", out var version) ||
                version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out var value) || value != PipeProtocol.Version)
                throw new InvalidDataException("Command protocol version mismatch. Update Redlight.");

            if (!root.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Redlight returned an invalid command reply.");

            // This specific rejection comes before the host dispatches the command.
            if (startIfMissing && mayRetryAfterQuit && IsQuittingReply(root, ok))
            {
                pipe.Dispose();
                using var retiring = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                retiring.CancelAfter(StartupTimeout);
                timeoutMessage = "Timed out waiting for the previous Redlight engine to exit.";
                await WindowsPipeAccess.WaitForExitAsync(hostProcess, retiring.Token).ConfigureAwait(false);
                return await SendCoreAsync(command, startIfMissing, commandWhenStarting, cancellationToken,
                    mayRetryAfterQuit: false).ConfigureAwait(false);
            }

            return root.Clone();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(timeoutMessage);
        }
    }

    private static bool IsQuittingReply(JsonElement root, JsonElement ok) =>
        !ok.GetBoolean() && root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
        error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String &&
        code.GetString() == "unreachable" && error.TryGetProperty("message", out var message) &&
        message.ValueKind == JsonValueKind.String && message.GetString() == "Redlight is quitting.";

    [SupportedOSPlatform("windows")]
    private static async Task<bool> WaitForStatusHostExitAsync(SafeProcessHandle hostProcess,
        CancellationToken cancellationToken)
    {
        using var retiring = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        retiring.CancelAfter(StatusRetirementTimeout);
        try
        {
            await WindowsPipeAccess.WaitForExitAsync(hostProcess, retiring.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static byte[] Encode(object command)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { v = PipeProtocol.Version, command }, PipeProtocol.JsonOptions);
        return payload.Length <= PipeProtocol.MaximumFrameBytes ? payload :
            throw new InvalidDataException("Command request exceeds 256 KiB.");
    }

    [SupportedOSPlatform("windows")]
    private static async Task ConnectAfterLaunchAsync(NamedPipeClientStream pipe, DetachedProcess launched, CancellationToken token)
    {
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(token);
        var connecting = pipe.ConnectAsync(watching.Token);
        var childExited = launched.WaitForExitAsync(watching.Token);
        try
        {
            if (await Task.WhenAny(connecting, childExited).ConfigureAwait(false) == childExited &&
                childExited.IsCompletedSuccessfully && !connecting.IsCompletedSuccessfully)
            {
                int exitCode = launched.ExitCode;
                var startupError = StartupError(exitCode);
                if (startupError is not null)
                {
                    watching.Cancel();
                    try { await connecting.ConfigureAwait(false); }
                    catch (Exception error) when (error is OperationCanceledException or IOException) { }
                    throw startupError;
                }
            }
            await connecting.ConfigureAwait(false);
        }
        finally
        {
            watching.Cancel();
            try { await childExited.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    [SupportedOSPlatform("windows")]
    private static async Task ConnectWhileOwnedAsync(NamedPipeClientStream pipe, string pipeName, CancellationToken token)
    {
        while (WindowsPipeAccess.IsMissing(pipeName))
        {
            if (!IsOwned(ProductProfile.ProfileOwnerMutex) && WindowsPipeAccess.IsMissing(pipeName))
                throw new HostUnavailableException();
            await Task.Delay(50, token).ConfigureAwait(false);
        }
        await pipe.ConnectAsync(token).ConfigureAwait(false);
    }

    [SupportedOSPlatform("windows")]
    private static IOException? StartupError(int exitCode)
    {
        if (exitCode == ProductProfile.DesktopAlreadyOwnedExitCode || OtherProfileOwnsDesktop())
            return new HostDesktopInUseException();
        if (exitCode == 0)
            return null;
        if (exitCode == ProductProfile.UnsupportedWindowsExitCode)
            return new IOException("Redlight requires Windows 11 version 24H2 or later.");
        if (exitCode == ProductProfile.NonInteractiveExitCode)
            return new IOException("Redlight requires an interactive Windows desktop.");
        if (exitCode == ProductProfile.ElevatedExitCode)
            return new IOException("Start Redlight from a terminal without administrator privileges.");
        var log = Path.Combine(ProductProfile.SettingsDirectory, "host-error.log");
        return new IOException($"Redlight's command host exited during startup. Check {log} for details.");
    }

    [SupportedOSPlatform("windows")]
    private static bool OtherProfileOwnsDesktop() =>
        DesktopWriterLock.IsOwned() && !IsOwned(ProductProfile.ProfileOwnerMutex);

    private static bool IsOwned(string name)
    {
        if (!Mutex.TryOpenExisting(name, out var mutex))
            return false;
        using (mutex)
        {
            try
            {
                if (!mutex.WaitOne(0))
                    return true;
            }
            catch (AbandonedMutexException) { }
            mutex.ReleaseMutex();
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static DetachedProcess StartHost()
    {
        var path = HostPath;
        if (!File.Exists(path))
            throw new FileNotFoundException("Redlight's command host is missing from its installation.", path);

        using var host = File.OpenRead(path);
        HostAuthenticode.VerifySibling(path, host);

        try
        {
            return DetachedProcess.Start(path, breakAwayFromJob: true);
        }
        catch (Win32Exception error)
        {
            throw new IOException("Unable to start Redlight's command host.", error);
        }
    }
}

public sealed class HostUnavailableException : IOException
{
    public HostUnavailableException() : base("Redlight's command host is not running.") { }
}

public sealed class HostDesktopInUseException : IOException
{
    public HostDesktopInUseException() : base(
        "Another Redlight profile already owns this desktop. Quit Redlight from the owning Windows account and profile, then try again.") { }
}
