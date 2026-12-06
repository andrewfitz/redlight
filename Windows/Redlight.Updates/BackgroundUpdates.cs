using System.Text.Json;

namespace Redlight.Updates;

public sealed record WindowsUpdateState(string? Status, string CurrentVersion, string? AvailableVersion,
    Uri? ReleasePage, string Message, bool Checking, bool CanInstallOnQuit, string? EligibilityReason,
    bool Automatic, string? StagedVersion)
{
    public bool CanCheckAutomatically { get; init; }
    public bool CheckAutomatically { get; init; }
    public string? ReleaseNotes { get; init; }
    public bool HasUpdateManifest { get; init; }
    public bool Downloading { get; init; }
    public bool CanDownload => CanInstallOnQuit && !Automatic && !Checking && !Downloading &&
        StagedVersion is null && Status == "available" && HasUpdateManifest && AvailableVersion is not null;
    public bool CanInstallNow => StagedVersion is not null && CanInstallOnQuit;
}

/// <summary>One metadata request and at most one authenticated staging operation per host.</summary>
public sealed class BackgroundUpdates : IDisposable
{
    private const string Portable = "This is a portable copy. You can still check for updates.";
    private const string CustomProfile = "Automatic installation is available only with the default Redlight profile.";
    private const string Unverified = "Automatic installation is unavailable for this copy. Reinstall Redlight with Setup to restore it. You can still check for updates.";
    private const string StageFailed = "The update could not be downloaded and verified. Redlight will wait before retrying.";
    private const string ManualStageFailed = "The update could not be downloaded and verified. You can try again.";
    private readonly object gate = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Timer timer;
    private readonly string automaticPreference;
    private readonly string checkPreference;
    private readonly string retryPath;
    private readonly bool defaultProfile, installedCopy;
    private readonly string unavailable;
    private readonly Func<CancellationToken, Task<UpdateResult>> check;
    private readonly Func<string, string?, CancellationToken, Task<bool>> helper;
    private readonly Func<string, bool, bool> install;
    private readonly TimeProvider clock;
    private readonly ReleaseChecker? checker;
    private WindowsUpdateState state;
    private bool automatic, checkAutomatically, disposed, cleanupPending, recheckPending, installStarted;
    private bool eligible;
    private DateTimeOffset probeExpires;
    private readonly Dictionary<string, StageRetry> stageRetries;
    private Task? pending;
    private CancellationTokenSource? stageCancellation;

    public BackgroundUpdates(string directory, bool defaultProfile)
        : this(directory, defaultProfile, null, InstalledUpdater.RunAsync, InstalledUpdater.Install,
            installedCopy: InstalledUpdater.IsRegisteredInstallation()) { }

    internal BackgroundUpdates(string directory, bool defaultProfile, Func<CancellationToken, Task<UpdateResult>>? check,
        Func<string, string?, CancellationToken, Task<bool>> helper, Func<string, bool, bool> install,
        TimeProvider? clock = null, bool installedCopy = true)
    {
        this.defaultProfile = defaultProfile;
        this.installedCopy = installedCopy;
        unavailable = !installedCopy ? Portable : defaultProfile ? Unverified : CustomProfile;
        this.helper = helper;
        this.install = install;
        this.clock = clock ?? TimeProvider.System;
        if (check is null)
        {
            checker = new();
            check = checker.CheckAsync;
        }
        this.check = check;
        automaticPreference = Path.Combine(directory, "automatic-updates.txt");
        checkPreference = Path.Combine(directory, "check-updates.txt");
        retryPath = Path.Combine(directory, "update-retry.json");
        automatic = ReadPreference(automaticPreference);
        checkAutomatically = defaultProfile && ReadPreference(checkPreference);
        stageRetries = ReadRetries();
        state = new(null, typeof(ReleaseChecker).Assembly.GetName().Version!.ToString(3), null, null, "",
            false, false, unavailable, false, null)
        {
            CanCheckAutomatically = defaultProfile, CheckAutomatically = checkAutomatically
        };
        timer = new Timer(_ => Start(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    public WindowsUpdateState Snapshot { get { lock (gate) return state; } }

    public void Start()
    {
        lock (gate)
        {
            if (checkAutomatically)
                RequestCheck();
            else if (defaultProfile && installedCopy && pending is null && !disposed)
                pending = Task.Run(ProbeOnlyAsync);
        }
    }

    public Task RequestCheck() => RequestCheck(requireAutomatic: false);

    private Task RequestCheck(bool requireAutomatic)
    {
        lock (gate)
        {
            if (disposed || installStarted) return Task.CompletedTask;
            if (state.Checking || state.Downloading) return pending!;
            var previous = pending;
            state = state with { Checking = true };
            return pending = Task.Run(async () =>
            {
                if (previous is not null) await previous.ConfigureAwait(false);
                if (requireAutomatic)
                {
                    lock (gate)
                    {
                        if (disposed || installStarted || !automatic || !checkAutomatically)
                        {
                            state = state with { Checking = false };
                            FinishOperation();
                            return;
                        }
                    }
                }
                await CheckAsync().ConfigureAwait(false);
            });
        }
    }

    public bool RequestDownload(string? version)
    {
        lock (gate)
        {
            if (disposed || installStarted || version is null || !state.CanDownload || version != state.AvailableVersion)
                return false;

            var previous = pending;
            var stage = BeginStage();
            state = state with { Downloading = true };
            pending = Task.Run(async () =>
            {
                try
                {
                    if (previous is not null) await previous.ConfigureAwait(false);
                    await StageAsync(version, stage, manual: true).ConfigureAwait(false);
                }
                finally
                {
                    lock (gate)
                    {
                        state = state with { Downloading = false };
                        FinishOperation();
                        if (!disposed && !installStarted && checkAutomatically)
                            timer.Change(TimeSpan.FromDays(1), Timeout.InfiniteTimeSpan);
                    }
                }
            });
            return true;
        }
    }

    private async Task ProbeOnlyAsync()
    {
        try
        {
            var available = await ProbeAsync(stop.Token).ConfigureAwait(false);
            lock (gate)
                if (!disposed)
                    ApplyEligibility(available);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private async Task<bool> ProbeAsync(CancellationToken token)
    {
        if (!defaultProfile || !installedCopy)
            return false;
        var now = clock.GetUtcNow();
        if (now < probeExpires)
            return eligible;
        eligible = await helper("Probe", null, token).ConfigureAwait(false);
        probeExpires = now + (eligible ? TimeSpan.FromDays(1) : TimeSpan.FromMinutes(10));
        return eligible;
    }

    private void ApplyEligibility(bool available)
    {
        state = state with
        {
            CanInstallOnQuit = available,
            EligibilityReason = available ? null : unavailable,
            Automatic = available && automatic,
            StagedVersion = available ? state.StagedVersion : null
        };
    }

    private async Task CheckAsync()
    {
        var token = stop.Token;
        bool failed = true;
        try
        {
            var result = await check(token).ConfigureAwait(false);
            bool available = await ProbeAsync(token).ConfigureAwait(false);
            var version = result.AvailableVersion;
            CancellationTokenSource stage;
            lock (gate)
            {
                if (disposed || installStarted) return;
                ApplyEligibility(available);
                // A temporary discovery failure should not discard an authenticated update.
                bool preserve = result.Status == UpdateStatus.Failed && state.StagedVersion is not null;
                state = state with
                {
                    Status = preserve ? state.Status : JsonNamingPolicy.CamelCase.ConvertName(result.Status.ToString()),
                    CurrentVersion = result.CurrentVersion, Message = result.Message,
                    AvailableVersion = preserve ? state.AvailableVersion : version,
                    ReleasePage = preserve ? state.ReleasePage : result.ReleasePage,
                    ReleaseNotes = preserve ? state.ReleaseNotes : result.ReleaseNotes,
                    HasUpdateManifest = preserve ? state.HasUpdateManifest : result.HasUpdateManifest,
                    StagedVersion = preserve || result.Status == UpdateStatus.Available &&
                        result.HasUpdateManifest && version == state.StagedVersion ? state.StagedVersion : null
                };
                failed = result.Status == UpdateStatus.Failed;
                if (!available || !automatic || result.Status != UpdateStatus.Available ||
                    !result.HasUpdateManifest || version is null || state.StagedVersion is not null)
                    return;
                if (stageRetries.TryGetValue(version, out var retry) && clock.GetUtcNow() < retry.NextAttempt)
                {
                    state = state with { Message = UpdateFailureMessage(version) };
                    return;
                }
                stage = BeginStage();
            }

            await StageAsync(version, stage, manual: false).ConfigureAwait(false);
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
                FinishOperation();
                if (!disposed && !installStarted && checkAutomatically)
                    timer.Change(failed ? TimeSpan.FromHours(1) : TimeSpan.FromDays(1), Timeout.InfiniteTimeSpan);
            }
        }
    }

    private CancellationTokenSource BeginStage() =>
        stageCancellation = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);

    private async Task StageAsync(string version, CancellationTokenSource stage, bool manual)
    {
        try
        {
            bool ready;
            try
            {
                stage.Token.ThrowIfCancellationRequested();
                ready = await helper("Stage", version, stage.Token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or HttpRequestException or UnauthorizedAccessException)
            {
                ready = false;
            }

            lock (gate)
            {
                if (disposed || stage.IsCancellationRequested) return;
                if (ready)
                {
                    if (stageRetries.Remove(version))
                        SaveRetries();
                    state = state with
                    {
                        StagedVersion = version,
                        Message = manual ? $"Redlight {version} is ready to install." : state.Message
                    };
                }
                else if (manual)
                    state = state with { Message = UpdateFailureMessage(version, manual: true) };
                else
                {
                    int attempts = stageRetries.TryGetValue(version, out var retry) ? Math.Min(retry.Attempts + 1, 4) : 1;
                    // A persistent publisher or download failure must not fetch the archive every hour.
                    stageRetries[version] = new(attempts, clock.GetUtcNow() + TimeSpan.FromDays(1 << (attempts - 1)));
                    if (stageRetries.Count > 16)
                        stageRetries.Remove(stageRetries.MinBy(entry => entry.Value.NextAttempt).Key);
                    SaveRetries();
                    state = state with { Message = UpdateFailureMessage(version) };
                }
            }
        }
        catch (OperationCanceledException) when (stage.IsCancellationRequested) { }
        finally
        {
            lock (gate)
            {
                stageCancellation = null;
                stage.Dispose();
            }
        }
    }

    private void FinishOperation()
    {
        pending = cleanupPending && !disposed ? Task.Run(CleanupAsync) : null;
        bool recheck = recheckPending;
        recheckPending = false;
        if (recheck && automatic && checkAutomatically && !disposed && !installStarted)
            RequestCheck(requireAutomatic: true);
    }

    private async Task CleanupAsync()
    {
        lock (gate)
            cleanupPending = false;
        try { await helper("Cleanup", null, stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    public void SetAutomatic(bool value)
    {
        lock (gate)
        {
            if (!state.CanInstallOnQuit)
                throw new InvalidOperationException(unavailable);
            if (automatic == value)
                return;
            WriteSetting(automaticPreference, value ? "on" : "off");
            automatic = value;
            state = state with { Automatic = value, StagedVersion = value ? state.StagedVersion : null };
            if (value && checkAutomatically)
            {
                if ((state.Checking || state.Downloading) && cleanupPending)
                    recheckPending = true;
                else
                    RequestCheck(requireAutomatic: true);
            }
            if (!value)
            {
                recheckPending = false;
                stageCancellation?.Cancel();
                cleanupPending = true;
                if (!state.Checking && !state.Downloading)
                {
                    var previous = pending;
                    pending = Task.Run(async () =>
                    {
                        if (previous is not null) await previous.ConfigureAwait(false);
                        await CleanupAsync().ConfigureAwait(false);
                    });
                }
            }
        }
    }

    public void SetCheckAutomatically(bool value)
    {
        lock (gate)
        {
            if (!defaultProfile)
                throw new InvalidOperationException("Scheduled update checks require the default Redlight profile.");
            WriteSetting(checkPreference, value ? "on" : "off");
            checkAutomatically = value;
            state = state with { CheckAutomatically = value };
            if (value)
                RequestCheck();
            else
                timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    public bool TryInstallOnQuit() => TryInstall(false);

    public bool TryInstallNow(string? expectedVersion = null) => TryInstall(true, expectedVersion);

    private bool TryInstall(bool relaunch, string? expectedVersion = null)
    {
        lock (gate)
        {
            if (disposed || installStarted || (!relaunch && !automatic) ||
                !state.CanInstallNow || state.StagedVersion is not { } version ||
                (expectedVersion is not null && expectedVersion != version))
                return false;
            if (!install(version, relaunch))
            {
                state = state with { Message = "Redlight could not start the update installer." };
                return false;
            }
            installStarted = true;
            state = state with { StagedVersion = null };
            return true;
        }
    }

    private static string UpdateFailureMessage(string version, bool manual = false)
    {
        if (InstalledUpdater.FailureLog(version, recentOnly: manual) is { } log)
            return manual
                ? $"A recent update installation failed. Redlight waits an hour after the failure before retrying. See {log} for details."
                : $"The previous update installation failed. See {log} for details.";
        return manual ? ManualStageFailed : StageFailed;
    }

    private static bool ReadPreference(string path)
    {
        try { return File.ReadAllText(path) == "on"; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void WriteSetting(string path, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".new";
        File.WriteAllText(temporary, value);
        File.Move(temporary, path, true);
    }

    private Dictionary<string, StageRetry> ReadRetries()
    {
        try
        {
            var retries = JsonSerializer.Deserialize<Dictionary<string, StageRetry>>(File.ReadAllText(retryPath));
            if (retries is { Count: <= 16 } && retries.Values.All(retry => retry is { Attempts: >= 1 and <= 4 }))
                return retries;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    private void SaveRetries()
    {
        try
        {
            if (stageRetries.Count == 0) File.Delete(retryPath);
            else WriteSetting(retryPath, JsonSerializer.Serialize(stageRetries));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private sealed record StageRetry(int Attempts, DateTimeOffset NextAttempt);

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
