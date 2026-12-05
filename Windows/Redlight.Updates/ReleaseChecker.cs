using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Redlight.Updates;

public enum UpdateStatus
{
    Available,
    UpToDate,
    NoCompatibleRelease,
    Failed,
    UnsupportedBuild
}

public sealed record UpdateResult(
    UpdateStatus Status,
    string CurrentVersion,
    string? AvailableVersion,
    Uri? ReleasePage,
    string Message)
{
    public bool HasUpdateManifest { get; init; }
    public string? ReleaseNotes { get; init; }
}

public sealed class ReleaseChecker : IDisposable
{
    private const string Repository = "andrewfitz/redlight";
    private const string Releases = "https://github.com/" + Repository + "/releases";
    private const string ReleaseApi = "https://api.github.com/repos/" + Repository + "/releases";
    private const int PageSize = 100;
    private const int PageLimit = 10;
    private const int ReleaseNotesLimit = 1600;
    private readonly HttpClient client;
    private readonly Version currentVersion;
    private readonly Architecture architecture;

    public ReleaseChecker()
        : this(
            new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false },
            typeof(ReleaseChecker).Assembly.GetName().Version!,
            RuntimeInformation.OSArchitecture)
    {
    }

    internal ReleaseChecker(HttpMessageHandler handler, Version version, Architecture architecture)
    {
        currentVersion = new Version(version.Major, version.Minor, version.Build);
        this.architecture = architecture;
        client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10),
            MaxResponseContentBufferSize = 16 * 1024 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Redlight-Windows/" + currentVersion);
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public async Task<UpdateResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        string? assetArchitecture = architecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => null
        };

        var installedVersion = currentVersion.ToString();
        UpdateResult WithoutUpdate(UpdateStatus status, string message) =>
            new(status, installedVersion, null, null, message);

        if (assetArchitecture is null)
            return WithoutUpdate(UpdateStatus.UnsupportedBuild, "Update checks support the x64 and ARM64 builds of Redlight.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));

        Version? newest = null;
        bool hasManifest = false;
        string? releaseNotes = null;
        try
        {
            // Releases are returned in GitHub's order, which is independent of version.
            for (int page = 1; page <= PageLimit; ++page)
            {
                using var response = await FetchPageAsync(page, timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                    response.StatusCode == HttpStatusCode.Forbidden &&
                    (response.Headers.RetryAfter is not null ||
                        response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0")))
                    return WithoutUpdate(UpdateStatus.Failed, "GitHub is limiting update requests. Try again later.");
                response.EnsureSuccessStatusCode();
                using var content = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                var releases = await JsonSerializer.DeserializeAsync<Release?[]>(content, cancellationToken: timeout.Token)
                    .ConfigureAwait(false)
                    ?? throw new JsonException("Missing release list.");

                foreach (var release in releases)
                {
                    if (release is null || release.Draft != false || release.Prerelease != false ||
                        release.Tag is not { } tag || !tag.StartsWith('v') ||
                        !TryParseVersion(tag[1..], out var version) ||
                        release.Page != ReleasePageFor(version).AbsoluteUri)
                        continue;

                    string assetName = $"Redlight-{version}-win-{assetArchitecture}.zip";
                    string assetUrl = $"{Releases}/download/{tag}/{assetName}";
                    bool HasAsset(string suffix) => release.Assets?.Any(asset =>
                        asset is { State: "uploaded", Size: > 0 } &&
                        asset.Name == assetName + suffix && asset.Download == assetUrl + suffix) == true;
                    if (HasAsset("") && (newest is null || newest < version))
                    {
                        newest = version;
                        hasManifest = HasAsset(".psd1");
                        releaseNotes = version > currentVersion ? ReleaseNotesPreview(release.Body) : null;
                    }
                }

                if (releases.Length < PageSize)
                    return newest switch
                    {
                        null => WithoutUpdate(UpdateStatus.NoCompatibleRelease,
                            $"Redlight for Windows ({assetArchitecture}) has no published release on GitHub."),
                        _ when newest <= currentVersion => WithoutUpdate(UpdateStatus.UpToDate,
                            $"Redlight {installedVersion} is up to date."),
                        _ => new(UpdateStatus.Available, installedVersion, newest.ToString(), ReleasePageFor(newest),
                            $"Redlight {newest} is available for Windows {assetArchitecture}.")
                        {
                            HasUpdateManifest = hasManifest, ReleaseNotes = releaseNotes
                        }
                    };
            }

            return WithoutUpdate(UpdateStatus.Failed, "The Redlight release list exceeded the update check limit.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return WithoutUpdate(UpdateStatus.Failed, "The Redlight update check timed out.");
        }
        catch (HttpRequestException exception)
        {
            return WithoutUpdate(UpdateStatus.Failed, RequestFailure(exception));
        }
        catch (JsonException)
        {
            return WithoutUpdate(UpdateStatus.Failed, "GitHub returned an unreadable Redlight release list.");
        }
    }

    private async Task<HttpResponseMessage> FetchPageAsync(int page, CancellationToken token)
    {
        var url = $"{ReleaseApi}?per_page={PageSize}&page={page}";
        try { return await client.GetAsync(url, token).ConfigureAwait(false); }
        catch (HttpRequestException error) when (error.HttpRequestError is
            HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
            return await client.GetAsync(url, token).ConfigureAwait(false);
        }
    }

    private static string RequestFailure(HttpRequestException error)
    {
        if (error.StatusCode is { } status)
            return $"GitHub returned HTTP {(int)status} while checking for Redlight updates.";

        return error.HttpRequestError switch
        {
            HttpRequestError.NameResolutionError => "Windows could not look up GitHub. Check your internet connection or DNS settings.",
            HttpRequestError.ProxyTunnelError => "Windows could not reach GitHub through the network proxy.",
            HttpRequestError.SecureConnectionError => "Windows could not establish a secure connection to GitHub.",
            _ => "Could not connect to GitHub. Check your internet connection and try again."
        };
    }

    public static void OpenReleaseHistory() => OpenBrowser(Releases);

    public static void OpenReleasePage(UpdateResult result)
    {
        if (result.Status != UpdateStatus.Available ||
            !TryParseVersion(result.AvailableVersion, out var version) ||
            result.ReleasePage?.OriginalString != ReleasePageFor(version).AbsoluteUri)
            throw new InvalidOperationException("There is no verified Redlight release page to open.");

        OpenBrowser(ReleasePageFor(version).AbsoluteUri);
    }

    private static void OpenBrowser(string address)
    {
        using var browser = Process.Start(new ProcessStartInfo(address)
        {
            UseShellExecute = true
        });
    }

    public void Dispose() => client.Dispose();

    private static Uri ReleasePageFor(Version version) => new($"{Releases}/tag/v{version}");

    private static string? ReleaseNotesPreview(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.String || body.GetString() is not { } notes)
            return null;

        var text = notes.AsSpan().Trim();
        bool truncated = text.Length > ReleaseNotesLimit;
        if (truncated)
        {
            // Leave space for the ellipsis and avoid splitting a UTF-16 surrogate pair.
            int length = ReleaseNotesLimit - 1;
            if (char.IsHighSurrogate(text[length - 1]))
                length--;
            text = text[..length];
        }

        var preview = new StringBuilder(text.Length);
        foreach (char character in text)
        {
            if (!char.IsControl(character) || character is '\r' or '\n' or '\t')
                preview.Append(character);
        }

        var result = preview.ToString().TrimEnd();
        return result.Length == 0 ? null : truncated ? result + "…" : result;
    }

    private static bool TryParseVersion(string? value, out Version version)
    {
        if (Version.TryParse(value, out var parsed) && parsed.Build >= 0 && parsed.Revision == -1 &&
            parsed.ToString() == value)
        {
            version = parsed;
            return true;
        }

        version = null!;
        return false;
    }

    private sealed record Release(
        [property: JsonPropertyName("tag_name")] string? Tag,
        [property: JsonPropertyName("html_url")] string? Page,
        [property: JsonPropertyName("draft")] bool? Draft,
        [property: JsonPropertyName("prerelease")] bool? Prerelease,
        [property: JsonPropertyName("assets")] Asset?[]? Assets,
        [property: JsonPropertyName("body")] JsonElement Body);

    private sealed record Asset(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("browser_download_url")] string? Download,
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("size")] long? Size);
}
