using System.Text.Json;

namespace Redlight.Updates;

public sealed record WindowsUpdateState(string? Status, string CurrentVersion, string? AvailableVersion,
    Uri? ReleasePage, string Message, bool Checking, bool CanInstallOnQuit, string? EligibilityReason,
    bool Automatic, string? StagedVersion);

/// <summary>One metadata request and at most one authenticated staging operation per host.</summary>
public sealed class BackgroundUpdates : IDisposable
{
    private const string Unavailable = "Automatic installation requires a signed, installed copy of Redlight.";
    private readonly object gate = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Timer timer;
    private readonly string preference;
    private readonly bool defaultProfile;
    private readonly Func<CancellationToken, Task<UpdateResult>> check;
    private readonly Func<string, string?, CancellationToken, Task<bool>> helper;
    private readonly Func<string, bool> install;
    private readonly ReleaseChecker? checker;
    private WindowsUpdateState state;
    private bool automatic, disposed;
    private Task? pending;

    public BackgroundUpdates(string directory, bool defaultProfile)
        : this(directory, defaultProfile, null, InstalledUpdater.RunAsync, InstalledUpdater.Install) { }

    internal BackgroundUpdates(string directory, bool defaultProfile, Func<CancellationToken, Task<UpdateResult>>? check,
        Func<string, string?, CancellationToken, Task<bool>> helper, Func<string, bool> install)
    {
        this.defaultProfile = defaultProfile;
        this.helper = helper;
        this.install = install;
        if (check is null)
        {
            checker = new();
            check = checker.CheckAsync;
        }
        this.check = check;
        preference = Path.Combine(directory, "automatic-updates.txt");
        try
        {
            automatic = File.ReadAllText(preference) == "on";
        }
        catch (FileNotFoundException) { automatic = true; }
        catch (DirectoryNotFoundException) { automatic = true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { automatic = false; }
        state = new(null, typeof(ReleaseChecker).Assembly.GetName().Version!.ToString(3), null, null, "",
            false, false, Unavailable, false, null);
        timer = new Timer(_ => RequestCheck(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public WindowsUpdateState Snapshot { get { lock (gate) return state; } }

    public void Start()
    {
        if (defaultProfile)
            RequestCheck();
    }

    public Task RequestCheck()
    {
        lock (gate)
        {
            if (disposed) return Task.CompletedTask;
            if (pending is { IsCompleted: false }) return pending;
            state = state with { Checking = true };
            return pending = Task.Run(CheckAsync);
        }
    }

    private async Task CheckAsync()
    {
        var token = stop.Token;
        bool failed = true;
        try
        {
            var result = await check(token).ConfigureAwait(false);
            bool eligible = defaultProfile && await helper("Probe", null, token).ConfigureAwait(false);
            bool stage;
            lock (gate)
            {
                if (disposed) return;
                var version = result.AvailableVersion;
                // A temporary discovery failure should not discard an already authenticated update.
                bool preserve = result.Status == UpdateStatus.Failed && state.StagedVersion is not null && eligible;
                var staged = preserve || eligible && version == state.StagedVersion ? state.StagedVersion : null;
                state = state with
                {
                    Status = preserve ? state.Status : JsonNamingPolicy.CamelCase.ConvertName(result.Status.ToString()),
                    CurrentVersion = result.CurrentVersion, Message = result.Message,
                    AvailableVersion = preserve ? state.AvailableVersion : version,
                    ReleasePage = preserve ? state.ReleasePage : result.ReleasePage, CanInstallOnQuit = eligible,
                    EligibilityReason = eligible ? null : Unavailable, Automatic = eligible && automatic, StagedVersion = staged
                };
                stage = eligible && automatic && result.Status == UpdateStatus.Available &&
                    result.HasUpdateManifest && version != null && staged == null;
            }
            failed = result.Status == UpdateStatus.Failed;
            if (stage)
            {
                bool ready = await helper("Stage", result.AvailableVersion, token).ConfigureAwait(false);
                lock (gate)
                {
                    if (disposed || !automatic) return;
                    if (ready)
                        state = state with { StagedVersion = result.AvailableVersion };
                    else
                    {
                        failed = true;
                        state = state with { Message = "The update could not be downloaded and verified." };
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException)
        {
            lock (gate)
                state = state with { Message = "The update check could not finish." };
        }
        finally
        {
            lock (gate)
            {
                state = state with { Checking = false };
                pending = null;
                if (!disposed && defaultProfile)
                    timer.Change(failed ? TimeSpan.FromHours(1) : TimeSpan.FromDays(1), Timeout.InfiniteTimeSpan);
            }
        }
    }

    public void SetAutomatic(bool value)
    {
        lock (gate)
        {
            if (!state.CanInstallOnQuit)
                throw new InvalidOperationException(Unavailable);
            Directory.CreateDirectory(Path.GetDirectoryName(preference)!);
            string temporary = preference + ".new";
            File.WriteAllText(temporary, value ? "on" : "off");
            File.Move(temporary, preference, true);
            automatic = value;
            state = state with { Automatic = value, StagedVersion = value ? state.StagedVersion : null };
            if (value)
                RequestCheck();
        }
    }

    public bool TryInstallOnQuit()
    {
        lock (gate)
            return !disposed && defaultProfile && automatic && state.CanInstallOnQuit &&
                state.StagedVersion is { } version && install(version);
    }

    public void Dispose()
    {
        Task? finishing;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            timer.Dispose();
            finishing = pending;
        }
        stop.Cancel();
        try { finishing?.GetAwaiter().GetResult(); }
        finally { stop.Dispose(); checker?.Dispose(); }
    }
}
