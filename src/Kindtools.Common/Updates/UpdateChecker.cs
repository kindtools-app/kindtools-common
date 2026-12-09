using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Kindtools.Common.Updates;

/// <summary>A newer release published on GitHub.</summary>
/// <param name="Exe">The app's exe attached to the release, when the app asked for one by name.</param>
/// <param name="Checksums">The release's SHA256SUMS.txt.</param>
public sealed record UpdateInfo(Version Version, string PageUrl, ReleaseAsset? Exe = null, ReleaseAsset? Checksums = null)
{
    /// <summary>The release carries what <see cref="UpdateInstaller"/> needs: the exe and its checksum file.</summary>
    public bool CanInstall => Exe is not null && Checksums is not null;
}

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
/// GitHub sees the IP address and the User-Agent "&lt;App&gt;/&lt;version&gt;". The check itself downloads nothing: the
/// user gets a notice, only pages of the app's own releases are linked, and only when the user clicks "Install and
/// restart" does <see cref="UpdateInstaller"/> download the release's exe (more anonymous GETs to GitHub, verified
/// before it replaces anything). Apps disable the check in the Store build (the Store updates the app) and when the
/// user turns it off.
/// </summary>
public sealed class UpdateChecker
{
    public static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    /// <summary>A release description is a few KB; anything much larger is not read.</summary>
    public const long MaxResponseBytes = 1024 * 1024;

    private readonly Func<CancellationToken, Task<string?>> _fetchLatestJson;
    private readonly string? _exeAssetName;
    private readonly IUpdateCheckState _state;
    private readonly TimeProvider _time;

    /// <param name="repository">Repository name in the Kindtools organization, e.g. "volume-leveler".</param>
    /// <param name="fetchLatestJson">Returns the body of <see cref="LatestReleaseApi"/>, or null when there is no release yet (404). See <see cref="FetchLatestAsync"/>.</param>
    /// <param name="exeAssetName">The app's exe as attached to releases ("QuickPair.exe"), so <see cref="UpdateInfo.Exe"/> is filled in; null: link only.</param>
    public UpdateChecker(
        string repository,
        Func<CancellationToken, Task<string?>> fetchLatestJson,
        IUpdateCheckState state,
        Version currentVersion,
        TimeProvider? time = null,
        string? exeAssetName = null)
        : this(ReleaseSource.GitHub(repository), fetchLatestJson, state, currentVersion, exeAssetName, time)
    {
    }

    /// <param name="source">The app's repository (<see cref="ReleaseSource.GitHub"/>).</param>
    /// <param name="fetchLatestJson">Returns the body of <see cref="ReleaseSource.LatestReleaseApi"/>, or null when there is no release yet (404).</param>
    /// <param name="exeAssetName">The app's exe as attached to releases ("QuickPair.exe"); null: link only.</param>
    public UpdateChecker(
        ReleaseSource source,
        Func<CancellationToken, Task<string?>> fetchLatestJson,
        IUpdateCheckState state,
        Version currentVersion,
        string? exeAssetName,
        TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(fetchLatestJson);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(currentVersion);
        Source = source;
        _fetchLatestJson = fetchLatestJson;
        _state = state;
        _exeAssetName = exeAssetName;
        CurrentVersion = Normalize(currentVersion);
        _time = time ?? TimeProvider.System;
    }

    public ReleaseSource Source { get; }

    /// <summary>Repository name in the Kindtools organization.</summary>
    public string Repository => Source.Repository;

    public string LatestReleaseApi => Source.LatestReleaseApi.AbsoluteUri;

    public string ReleasesPage => Source.ReleasesPage;

    public Version CurrentVersion { get; }

    public static string LatestReleaseApiFor(string repository) => ReleaseSource.GitHub(repository).LatestReleaseApi.AbsoluteUri;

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
    public static Task<string?> FetchLatestAsync(HttpClient http, string repository, CancellationToken cancellationToken) =>
        FetchLatestAsync(http, ReleaseSource.GitHub(repository), cancellationToken);

    /// <summary>GETs the latest release JSON; null when there is no release yet (404).</summary>
    public static async Task<string?> FetchLatestAsync(HttpClient http, ReleaseSource source, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(source);
        using var response = await http.GetAsync(source.LatestReleaseApi, cancellationToken).ConfigureAwait(false);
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
        var latest = json is null ? null : Parse(json, Source, _exeAssetName);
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
    public static UpdateInfo? Parse(string json, string repository, string? exeAssetName = null) =>
        Parse(json, ReleaseSource.GitHub(repository), exeAssetName);

    /// <summary>
    /// Reads tag_name / html_url / assets of a release; drafts, pre-releases and odd tags are ignored. The page link
    /// is kept only when it is a release page of the source's repository, otherwise the releases list is used.
    /// Assets (<paramref name="exeAssetName"/> and SHA256SUMS.txt) are taken only from the repository's own release
    /// downloads; an asset with an address elsewhere, no size or a malformed digest is left out.
    /// </summary>
    public static UpdateInfo? Parse(string json, ReleaseSource source, string? exeAssetName)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(source);
        var releases = source.ReleasesPage;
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
                && Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri) && source.IsReleasePage(uri)
                    ? uri.AbsoluteUri
                    : releases;
            var exe = exeAssetName is null ? null : FindAsset(root, exeAssetName, source);
            var sums = exe is null ? null : FindAsset(root, Sha256Sums.FileName, source);
            return new UpdateInfo(version, page, exe, sums);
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

    private static ReleaseAsset? FindAsset(JsonElement root, string name, ReleaseSource source)
    {
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object
                || !asset.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String
                || !string.Equals(n.GetString(), name, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!asset.TryGetProperty("browser_download_url", out var u) || u.ValueKind != JsonValueKind.String
                || !Uri.TryCreate(u.GetString(), UriKind.Absolute, out var download) || !source.IsAssetUrl(download)
                || !asset.TryGetProperty("size", out var s) || !s.TryGetInt64(out var size) || size <= 0)
            {
                return null;
            }

            string? digest = null;
            if (asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String)
            {
                // Another algorithm leaves no digest to compare; SHA256SUMS.txt still decides.
                var text = d.GetString()!;
                if (text.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                {
                    digest = Sha256Sums.NormalizeHash(text);
                    if (digest is null)
                    {
                        return null;
                    }
                }
            }

            return new ReleaseAsset(n.GetString()!, download, size, digest);
        }

        return null;
    }

    private static bool IsTrue(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
