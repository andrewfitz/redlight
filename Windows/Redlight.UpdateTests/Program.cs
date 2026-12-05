using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Redlight.Updates;

if (args is ["--signed-handoff", var fixtureVersion])
{
    // This executable is signed and placed at the installed host path by test-signed-update.ps1.
    var installedVersionPath = Path.Combine(AppContext.BaseDirectory, "VERSION");
    var installedVersion = File.ReadAllText(installedVersionPath);
    Assert(await InstalledUpdater.RunAsync("Probe", null, CancellationToken.None), "Managed updater probe failed.");
    Assert(InstalledUpdater.Install(fixtureVersion, relaunch: false), "Managed updater did not acknowledge the handoff.");
    Assert(File.ReadAllText(installedVersionPath) == installedVersion, "The updater must wait for the managed host to exit.");
    return;
}

const string releases = "https://github.com/andrewfitz/redlight/releases";
const string releaseApi = "https://api.github.com/repos/andrewfitz/redlight/releases?per_page=100&page=";
var installed = new Version(2, 9, 9);
object Release(string version, string architecture = "x64", bool draft = false, bool prerelease = false,
    string? page = null, string? download = null, string state = "uploaded", long size = 1024, object? body = null)
{
    string name = $"Redlight-{version}-win-{architecture}.zip";
    return new
    {
        tag_name = $"v{version}",
        html_url = page ?? $"{releases}/tag/v{version}",
        draft,
        prerelease,
        body,
        assets = new[] { new
        {
            name,
            state,
            size,
            browser_download_url = download ?? $"{releases}/download/v{version}/{name}"
        } }
    };
}

async Task<UpdateResult> Check(Architecture architecture, params object[] items)
{
    using var checker = new ReleaseChecker(new FakeReleases(request =>
    {
        Assert(request.Method == HttpMethod.Get && request.RequestUri?.AbsoluteUri == releaseApi + "1",
            "Only release metadata is requested.");
        return Json(items);
    }), installed, architecture);
    return await checker.CheckAsync();
}

static HttpResponseMessage Json(object[] items) => new(HttpStatusCode.OK)
{
    Content = new StringContent(JsonSerializer.Serialize(items), Encoding.UTF8, "application/json")
};

static void Assert(bool condition, string test)
{
    if (!condition)
        throw new Exception(test);
}

var x64 = await Check(Architecture.X64, Release("2.9.10", body: "Older update"),
    Release("2.10.0", body: " \r\n## What's changed\r\n- Fixed display switching.\0 "),
    Release("2.11.0", "arm64", body: "Other platform"));
Assert(x64.Status == UpdateStatus.Available && x64.AvailableVersion == "2.10.0" &&
    x64.CurrentVersion == "2.9.9" && x64.ReleasePage?.AbsoluteUri == releases + "/tag/v2.10.0",
    "x64 selects the numerically newest matching release.");
Assert(x64.ReleaseNotes == "## What's changed\r\n- Fixed display switching.",
    "Keep literal text from the selected release and remove control characters.");

var oversized = await Check(Architecture.X64, Release("2.10.0", body: new string('x', 1598) + "🎨 more"));
Assert(oversized.ReleaseNotes == new string('x', 1598) + "…", "Bound notes without breaking surrogate pairs.");
var malformedNotes = await Check(Architecture.X64, Release("2.9.10", body: "Older notes"),
    Release("2.10.0", body: new { unexpected = "shape" }));
Assert(malformedNotes.Status == UpdateStatus.Available && malformedNotes.ReleaseNotes is null,
    "Unexpected optional notes data should not affect update discovery or show older notes.");

var arm64 = await Check(Architecture.Arm64, Release("3.0.0"), Release("2.10.1", "arm64"),
    Release("2.10.2", "arm64", draft: true), Release("2.11.0", "arm64", prerelease: true));
Assert(arm64.Status == UpdateStatus.Available && arm64.AvailableVersion == "2.10.1",
    "ARM64 ignores x64, drafts and prereleases.");

var noRelease = await Check(Architecture.X64, Release("4.0.0", "arm64"),
    Release("4.0.1", "mac"),
    Release("4.0.2", page: "http://github.com/andrewfitz/redlight/releases/tag/v4.0.2"),
    Release("4.0.3", page: "https://github.com/another/redlight/releases/tag/v4.0.3"),
    Release("4.0.4", download: "https://example.com/Redlight-4.0.4-win-x64.zip"),
    Release("4.0.5", state: "starter"), Release("4.0.6", size: 0),
    Release("4.0"), Release("04.0.0"), Release("4.0.0-preview"));
Assert(noRelease.Status == UpdateStatus.NoCompatibleRelease && noRelease.ReleasePage is null,
    "Ignore nonmatching platforms, versions, unpublished assets and foreign origins.");

var macOnly = await Check(Architecture.X64, new
{
    tag_name = "v4.0.0", html_url = releases + "/tag/v4.0.0", draft = false, prerelease = false,
    assets = new[] { new
    {
        name = "Redlight-4.0.0.dmg", state = "uploaded", size = 1024,
        browser_download_url = releases + "/download/v4.0.0/Redlight-4.0.0.dmg"
    } }
});
Assert(macOnly.Status == UpdateStatus.NoCompatibleRelease && macOnly.Message.Contains("no published release", StringComparison.Ordinal),
    "A successful Mac-only release list must explain why the Windows build has nothing to install.");

int transientAttempts = 0;
using (var checker = new ReleaseChecker(new FakeReleases(_ => ++transientAttempts == 1
    ? throw new HttpRequestException(HttpRequestError.ConnectionError, "Temporary connection error.")
    : Json(new[] { Release("2.10.0") })), installed, Architecture.X64))
    Assert((await checker.CheckAsync()).Status == UpdateStatus.Available && transientAttempts == 2,
        "Retry a transient connection failure once within the same check.");

int secureAttempts = 0;
using (var checker = new ReleaseChecker(new FakeReleases(_ =>
{
    secureAttempts++;
    throw new HttpRequestException(HttpRequestError.SecureConnectionError, "Test certificate error.");
}), installed, Architecture.X64))
{
    var failure = await checker.CheckAsync();
    Assert(failure.Status == UpdateStatus.Failed && secureAttempts == 1 &&
        failure.Message.Contains("secure connection", StringComparison.Ordinal) && failure.ReleasePage is null,
        "A TLS failure must remain a failure with no release URL.");
}

using (var checker = new ReleaseChecker(new FakeReleases(_ =>
{
    var limited = new HttpResponseMessage(HttpStatusCode.Forbidden);
    limited.Headers.Add("X-RateLimit-Remaining", "0");
    return limited;
}), installed, Architecture.X64))
{
    var failure = await checker.CheckAsync();
    Assert(failure.Status == UpdateStatus.Failed && failure.Message.Contains("limiting update requests", StringComparison.Ordinal),
        "Recognize GitHub's rate-limit response without treating it as a missing release.");
}

var current = await Check(Architecture.X64, Release("2.7.99"), Release("2.9.9", body: "Installed version notes"));
Assert(current.Status == UpdateStatus.UpToDate && current.ReleasePage is null && current.ReleaseNotes is null,
    "No downgrade, repeated update, or stale preview.");
Assert((await Check(Architecture.X86)).Status == UpdateStatus.UnsupportedBuild, "Reject unsupported process architecture.");

using (var checker = new ReleaseChecker(new FakeReleases(request => request.RequestUri?.AbsoluteUri switch
{
    var uri when uri == releaseApi + "1" => Json(Enumerable.Repeat(Release("1.0.0"), 100).ToArray()),
    var uri when uri == releaseApi + "2" => Json(new[] { Release("2.10.0") }),
    _ => throw new Exception("Unexpected release page.")
}), installed, Architecture.X64))
    Assert((await checker.CheckAsync()).Status == UpdateStatus.Available, "Release search crosses a full page.");

using (var checker = new ReleaseChecker(new FakeReleases(_ => new HttpResponseMessage(HttpStatusCode.Found)
{
    Headers = { Location = new Uri("https://example.com/releases") }
}), installed, Architecture.Arm64))
    Assert((await checker.CheckAsync()).Status == UpdateStatus.Failed, "Treat a redirect as a failed check.");

using (var checker = new ReleaseChecker(new FakeReleases(_ => new HttpResponseMessage(HttpStatusCode.OK)
{
    Content = new StringContent("<html>not JSON</html>", Encoding.UTF8, "text/html")
}), installed, Architecture.Arm64))
    Assert((await checker.CheckAsync()).Status == UpdateStatus.Failed, "Treat malformed JSON as a failed check.");

try
{
    ReleaseChecker.OpenReleasePage(x64 with { ReleasePage = new Uri("https://example.com/") });
    throw new Exception("Opening a foreign URL should fail verification.");
}
catch (InvalidOperationException exception) when (exception.Message.Contains("verified", StringComparison.Ordinal))
{
}

var assetName = "Redlight-2.10.0-win-x64.zip";
var withManifest = await Check(Architecture.X64, new
{
    tag_name = "v2.10.0", html_url = releases + "/tag/v2.10.0", draft = false, prerelease = false,
    body = "- Fixed automatic update downloads.",
    assets = new[] { assetName, assetName + ".psd1" }.Select(name => new
    {
        name, size = 1024, state = "uploaded", browser_download_url = $"{releases}/download/v2.10.0/{name}"
    })
});
Assert(!x64.HasUpdateManifest && withManifest.HasUpdateManifest, "Only the exact release sidecar allows staging.");
await BackgroundUpdateTests.Run(withManifest);
var lockTestRoot = Directory.CreateTempSubdirectory("Redlight.OperationLockTest.");
try
{
    var lockPath = Path.Combine(lockTestRoot.FullName, "Redlight.OperationLocks", "Setup.lock");
    using (InstalledUpdater.OpenSetupLock(lockTestRoot.FullName))
    {
        Assert(File.Exists(lockPath), "The managed host and setup must use the same lock path.");
        var blocked = false;
        try { using var second = File.Open(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { blocked = true; }
        Assert(blocked, "Another setup opened a held setup lock.");
    }
    Assert(File.Exists(lockPath), "Releasing the setup lock must leave the file in place.");
    using var reopened = InstalledUpdater.OpenSetupLock(lockTestRoot.FullName);
}
finally { lockTestRoot.Delete(recursive: true); }


if (args is ["--live"])
{
    using var checker = new ReleaseChecker();
    var result = await checker.CheckAsync();
    Console.WriteLine($"{result.Status} {result.Message}");
    Environment.ExitCode = result.Status == UpdateStatus.Failed ? 1 : 0;
}
else
    Console.WriteLine("Redlight update checks passed.");

sealed class FakeReleases(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(respond(request));
}
