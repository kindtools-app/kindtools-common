using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Kindtools.Common.Updates;

/// <summary>A newer release published on GitHub.</summary>
public sealed record UpdateInfo(Version Version, string PageUrl);

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Failed,
}

public sealed record UpdateCheckResult(UpdateCheckStatus Status, UpdateInfo? Update = null);

/// <summary>The few settings the update check reads and writes; each app maps them onto its own settings.</summary>
public interface IUpdateCheckState
{
    /// <summary>The user's "check for updates" switch.</summary>
    bool CheckForUpdates { get; }

    DateTimeOffset? LastUpdateCheck { get; }

    /// <summary>A release the user chose to skip ("1.2.0"); newer ones are announced again.</summary>
    string? SkippedVersion { get; }

    /// <summary>Saves the time of the last check.</summary>
    void MarkChecked(DateTimeOffset checkedAt);

    /// <summary>Saves the version the user skipped.</summary>
    void Skip(string version);
}

/// <summary>
/// Looks for a newer release of the exe / portable build, at most once per <see cref="Interval"/>.
/// The only request is an anonymous GET of the latest release from the GitHub API: no identifiers, no analytics;
/// GitHub sees the IP address and the User-Agent "&lt;App&gt;/&lt;version&gt;". Nothing is downloaded or installed: the user
/// gets a notice with a link to the release page, and only pages of the app's own releases are linked. Apps disable
/// it in the Store build (the Store updates the app) and when the user turns it off.
/// </summary>
public sealed class UpdateChecker
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    /// <summary>A release description is a few KB; anything much larger is not read.</summary>
    public const long MaxResponseBytes = 1024 * 1024;

    private readonly Func<CancellationToken, Task<string?>> _fetchLatestJson;
    private readonly IUpdateCheckState _state;
    private readonly TimeProvider _time;

    /// <param name="repository">Repository name in the Kindtools organization, e.g. "volume-leveler".</param>
    /// <param name="fetchLatestJson">Returns the body of <see cref="LatestReleaseApi"/>, or null when there is no release yet (404). See <see cref="FetchLatestAsync"/>.</param>
    public UpdateChecker(
        string repository,
        Func<CancellationToken, Task<string?>> fetchLatestJson,
        IUpdateCheckState state,
        Version currentVersion,
        TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        ArgumentNullException.ThrowIfNull(fetchLatestJson);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(currentVersion);
        Repository = repository;
        _fetchLatestJson = fetchLatestJson;
        _state = state;
        CurrentVersion = Normalize(currentVersion);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Repository name in the Kindtools organization.</summary>
    public string Repository { get; }

    public string LatestReleaseApi => LatestReleaseApiFor(Repository);

    public string ReleasesPage => KindtoolsLinks.Releases(Repository);

    public Version CurrentVersion { get; }

    public static string LatestReleaseApiFor(string repository) =>
        "https://api.github.com/repos/" + KindtoolsLinks.RepositoryPath(repository) + "/releases/latest";

    /// <summary>An HttpClient for the check: short timeout, response size cap, GitHub JSON, "product/version" User-Agent.</summary>
    public static HttpClient CreateHttpClient(string product, Version version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(product);
        ArgumentNullException.ThrowIfNull(version);
#pragma warning disable CA2000 // the client owns the handler
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 3 }, disposeHandler: true)
#pragma warning restore CA2000
        {
            Timeout = TimeSpan.FromSeconds(20),
            MaxResponseContentBufferSize = MaxResponseBytes,
        };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(product, Format(version)));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }

    /// <summary>GETs the latest release JSON; null when there is no release yet (404).</summary>
    public static async Task<string?> FetchLatestAsync(HttpClient http, string repository, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        using var response = await http.GetAsync(new Uri(LatestReleaseApiFor(repository)), cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The automatic check is due: enabled and the last one was long enough ago (or in the future: clock change).</summary>
    public bool IsDue()
    {
        if (!_state.CheckForUpdates)
        {
            return false;
        }

        var last = _state.LastUpdateCheck;
        var now = _time.GetUtcNow();
        return last is null || now - last.Value >= Interval || last.Value > now + TimeSpan.FromMinutes(5);
    }

    /// <summary>
    /// Asks GitHub for the latest release. <see cref="UpdateCheckStatus.UpdateAvailable"/> when it is newer than this
    /// build and, unless <paramref name="includeSkipped"/> (a manual check), not the version the user skipped.
    /// Network problems give <see cref="UpdateCheckStatus.Failed"/>; the automatic check doesn't bother the user with them.
    /// Call it from the UI thread: the state is updated on its behalf.
    /// </summary>
    public async Task<UpdateCheckResult> CheckAsync(bool includeSkipped = false, CancellationToken cancellationToken = default)
    {
        string? json;
        try
        {
            json = await _fetchLatestJson(cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException)
        {
            _state.MarkChecked(_time.GetUtcNow());
            return new UpdateCheckResult(UpdateCheckStatus.Failed);
        }

        _state.MarkChecked(_time.GetUtcNow());
        var latest = json is null ? null : Parse(json, Repository);
        if (latest is null || latest.Version <= CurrentVersion)
        {
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate);
        }

        if (!includeSkipped && string.Equals(_state.SkippedVersion, Format(latest.Version), StringComparison.Ordinal))
        {
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate);
        }

        return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, latest);
    }

    public void Skip(UpdateInfo update)
    {
        ArgumentNullException.ThrowIfNull(update);
        _state.Skip(Format(update.Version));
    }

    /// <summary>
    /// Reads tag_name / html_url of a GitHub release; drafts, pre-releases and odd tags are ignored. The page link is
    /// kept only when it is a release page of <paramref name="repository"/> on github.com, otherwise the releases list
    /// is used.
    /// </summary>
    public static UpdateInfo? Parse(string json, string repository)
    {
        ArgumentNullException.ThrowIfNull(json);
        var releases = KindtoolsLinks.Releases(repository);
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || IsTrue(root, "draft")
                || IsTrue(root, "prerelease")
                || !root.TryGetProperty("tag_name", out var tag)
                || tag.ValueKind != JsonValueKind.String
                || !TryParseVersion(tag.GetString(), out var version))
            {
                return null;
            }

            string page = root.TryGetProperty("html_url", out var url) && url.ValueKind == JsonValueKind.String
                && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
                && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo)
                && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
                && uri.AbsolutePath.StartsWith("/" + KindtoolsLinks.RepositoryPath(repository) + "/releases/", StringComparison.OrdinalIgnoreCase)
                    ? uri.AbsoluteUri
                    : releases;
            return new UpdateInfo(version, page);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>"v1.2", "1.2.3", "V1.2.3.0" → 1.2.3 (missing parts are 0, a 4th part is ignored).</summary>
    public static bool TryParseVersion(string? text, out Version version)
    {
        version = new Version(0, 0, 0);
        var trimmed = text?.Trim().TrimStart('v', 'V');
        if (string.IsNullOrEmpty(trimmed) || !Version.TryParse(trimmed.Contains('.', StringComparison.Ordinal) ? trimmed : trimmed + ".0", out var parsed))
        {
            return false;
        }

        version = Normalize(parsed);
        return true;
    }

    public static string Format(Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return Normalize(version).ToString(3);
    }

    private static Version Normalize(Version v) => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));

    private static bool IsTrue(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
