namespace Kindtools.Common.Updates;

/// <summary>
/// Where an app's releases come from and which addresses it may follow: its own GitHub repository in the Kindtools
/// organization. Release pages and downloads elsewhere are never opened or fetched.
/// </summary>
public sealed class ReleaseSource
{
    /// <summary>GitHub answers a release download with a redirect to one of these hosts.</summary>
    private static readonly string[] GitHubDownloadHosts =
    [
        "github.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
    ];

    private readonly Uri? _testBase;

    private ReleaseSource(string repository, Uri latestReleaseApi, Uri? testBase)
    {
        Repository = repository;
        LatestReleaseApi = latestReleaseApi;
        _testBase = testBase;
    }

    /// <summary>Repository name in the Kindtools organization, e.g. "volume-leveler".</summary>
    public string Repository { get; }

    /// <summary>The GitHub API address of the latest release.</summary>
    public Uri LatestReleaseApi { get; }

    public string ReleasesPage => KindtoolsLinks.Releases(Repository);

    /// <summary>The app's own repository on github.com.</summary>
    public static ReleaseSource GitHub(string repository)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        return new ReleaseSource(
            repository,
            new Uri("https://api.github.com/repos/" + KindtoolsLinks.RepositoryPath(repository) + "/releases/latest"),
            testBase: null);
    }

    /// <summary>
    /// Local end-to-end tests only: a fake release server on this computer (loopback address). The latest release is
    /// read from "&lt;base&gt;latest.json" and only addresses below <paramref name="baseUri"/> are followed. Release
    /// builds of the apps never use it.
    /// </summary>
    public static ReleaseSource LocalTest(string repository, Uri baseUri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repository);
        ArgumentNullException.ThrowIfNull(baseUri);
        if (!baseUri.IsAbsoluteUri || !baseUri.IsLoopback || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("Only a loopback http(s) address is allowed.", nameof(baseUri));
        }

        var root = baseUri.AbsoluteUri.EndsWith('/') ? baseUri : new Uri(baseUri.AbsoluteUri + "/");
        return new ReleaseSource(repository, new Uri(root, "latest.json"), root);
    }

    /// <summary>A release page of this repository on github.com (what the update notice links to).</summary>
    public bool IsReleasePage(Uri uri) =>
        _testBase is not null
            ? IsBelowTestBase(uri)
            : IsGitHub(uri, "github.com", "/" + KindtoolsLinks.RepositoryPath(Repository) + "/releases/");

    /// <summary>A file attached to a release of this repository: the only addresses a download may start from.</summary>
    public bool IsAssetUrl(Uri uri) =>
        _testBase is not null
            ? IsBelowTestBase(uri)
            : IsGitHub(uri, "github.com", "/" + KindtoolsLinks.RepositoryPath(Repository) + "/releases/download/");

    /// <summary>Where a download may be redirected: GitHub's own hosts over https.</summary>
    public bool IsDownloadHop(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (_testBase is not null)
        {
            return IsBelowTestBase(uri);
        }

        return Array.Exists(GitHubDownloadHosts, host => IsGitHub(uri, host, "/"));
    }

    private static bool IsGitHub(Uri uri, string host, string pathPrefix)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.IsAbsoluteUri
            && uri.Scheme == Uri.UriSchemeHttps
            && uri.IsDefaultPort
            && string.IsNullOrEmpty(uri.UserInfo)
            && uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
            && uri.AbsolutePath.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsBelowTestBase(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return uri.IsAbsoluteUri
            && uri.IsLoopback
            && string.IsNullOrEmpty(uri.UserInfo)
            && uri.Scheme == _testBase!.Scheme
            && uri.Port == _testBase.Port
            && uri.AbsolutePath.StartsWith(_testBase.AbsolutePath, StringComparison.Ordinal);
    }
}

/// <summary>A file attached to a release (the exe, SHA256SUMS.txt).</summary>
/// <param name="Sha256">Lower-case hex SHA-256 when GitHub reports the asset's digest, otherwise null.</param>
public sealed record ReleaseAsset(string Name, Uri Url, long Size, string? Sha256);
