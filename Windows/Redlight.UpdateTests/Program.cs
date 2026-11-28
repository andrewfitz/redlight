using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Redlight.Updates;

const string releases = "https://github.com/andrewfitz/redlight/releases";
const string releaseApi = "https://api.github.com/repos/andrewfitz/redlight/releases?per_page=100&page=";
var installed = new Version(2, 9, 9);
object Release(string version, string architecture = "x64", bool draft = false, bool prerelease = false,
    string? page = null, string? download = null, string state = "uploaded", long size = 1024)
{
    string name = $"Redlight-{version}-win-{architecture}.zip";
    return new
    {
        tag_name = $"v{version}",
        html_url = page ?? $"{releases}/tag/v{version}",
        draft,
        prerelease,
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

var x64 = await Check(Architecture.X64, Release("2.10.0"), Release("2.11.0", "arm64"), Release("2.9.10"));
Assert(x64.Status == UpdateStatus.Available && x64.AvailableVersion == "2.10.0" &&
    x64.CurrentVersion == "2.9.9" && x64.ReleasePage?.AbsoluteUri == releases + "/tag/v2.10.0",
    "x64 selects the numerically newest matching release.");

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

var current = await Check(Architecture.X64, Release("2.7.99"), Release("2.9.9"));
Assert(current.Status == UpdateStatus.UpToDate && current.ReleasePage is null, "No downgrade or repeated update.");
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
    assets = new[] { assetName, assetName + ".psd1" }.Select(name => new
    {
        name, size = 1024, state = "uploaded", browser_download_url = $"{releases}/download/v2.10.0/{name}"
    })
});
Assert(!x64.HasUpdateManifest && withManifest.HasUpdateManifest, "Only the exact release sidecar allows staging.");
await BackgroundUpdateTests.Run(withManifest);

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
