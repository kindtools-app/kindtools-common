namespace Kindtools.Common;

/// <summary>Public addresses every Kindtools app shows (About window, Settings, tray menu, update notice).</summary>
public static class KindtoolsLinks
{
    public const string Publisher = "Kindtools";
    public const string Website = "https://kindtools-app.github.io";
    public const string Support = "https://ko-fi.com/kindtools";
    public const string GitHubOrganization = "kindtools-app";
    public const string LicenseName = "PolyForm Strict 1.0.0";

    /// <summary>"https://github.com/kindtools-app/volume-leveler" for repository name "volume-leveler".</summary>
    public static string Repository(string name) => "https://github.com/" + RepositoryPath(name);

    /// <summary>"kindtools-app/volume-leveler" for repository name "volume-leveler".</summary>
    public static string RepositoryPath(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        return GitHubOrganization + "/" + name;
    }

    public static string Issues(string name) => Repository(name) + "/issues";

    public static string Releases(string name) => Repository(name) + "/releases";
}

/// <summary>How this copy of an app was installed; shown in the About window.</summary>
public enum AppEdition
{
    /// <summary>Microsoft Store (MSIX) package.</summary>
    Store,

    /// <summary>Exe keeping its settings in the Data folder next to it.</summary>
    Portable,

    /// <summary>Exe keeping its settings in the user profile.</summary>
    Standard,
}
