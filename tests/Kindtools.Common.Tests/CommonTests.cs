using Kindtools.Common.Logging;
using Kindtools.Common.Storage;
using Kindtools.Common.Updates;

namespace Kindtools.Common.Tests;

public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Kindtools-tests", "Łucja ąęś 音 " + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public class DataLocationTests : IDisposable
{
    private static readonly DataLocationOptions Profile = new("KT_TEST_DATA", "/profile/settings", "/profile/log");
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Override_wins_over_everything()
    {
        var location = DataLocation.Resolve(_dir.File("custom"), _dir.Path, isPackaged: true, Profile, _ => true);
        Assert.Equal(Path.GetFullPath(_dir.File("custom")), location.SettingsDirectory);
        Assert.Equal(location.SettingsDirectory, location.LogDirectory);
        Assert.False(location.IsPortable);
    }

    [Fact]
    public void Writable_exe_folder_without_data_folder_uses_the_profile()
    {
        var location = DataLocation.Resolve(null, _dir.Path, isPackaged: false, Profile, _ => true);
        Assert.Equal("/profile/settings", location.SettingsDirectory);
        Assert.False(location.IsPortable);
        Assert.False(Directory.Exists(Path.Combine(_dir.Path, "Data")));
    }

    [Fact]
    public void Writable_data_folder_next_to_the_exe_is_portable()
    {
        Directory.CreateDirectory(Path.Combine(_dir.Path, "Data"));
        var location = DataLocation.Resolve(null, _dir.Path, isPackaged: false, Profile, _ => true);
        Assert.Equal(Path.Combine(_dir.Path, "Data"), location.SettingsDirectory);
        Assert.Equal(Path.Combine(_dir.Path, "Data"), location.LogDirectory);
        Assert.True(location.IsPortable);
        Assert.Equal(Path.Combine(_dir.Path, "Data", "settings.json"), location.SettingsPath("settings.json"));
    }

    [Fact]
    public void Read_only_exe_folder_falls_back_to_profile_folders()
    {
        Directory.CreateDirectory(Path.Combine(_dir.Path, "Data"));
        var location = DataLocation.Resolve(null, _dir.Path, isPackaged: false, Profile, _ => false);
        Assert.Equal("/profile/settings", location.SettingsDirectory);
        Assert.Equal("/profile/log", location.LogDirectory);
        Assert.False(location.IsPortable);
    }

    [Fact]
    public void Existing_data_folder_is_the_one_probed()
    {
        Directory.CreateDirectory(_dir.File("Data"));
        var probed = new List<string>();
        DataLocation.Resolve(null, _dir.Path, isPackaged: false, Profile, d => { probed.Add(d); return true; });
        Assert.Equal([_dir.File("Data")], probed);
    }

    [Fact]
    public void Packaged_build_always_uses_profile()
    {
        var location = DataLocation.Resolve("  ", _dir.Path, isPackaged: true, Profile, _ => true);
        Assert.Equal("/profile/settings", location.SettingsDirectory);
    }

    [Fact]
    public void CanWrite_detects_a_writable_folder_and_leaves_nothing_behind()
    {
        Assert.True(DataLocation.CanWrite(_dir.Path));
        Assert.Empty(Directory.GetFiles(_dir.Path));
        Assert.False(DataLocation.CanWrite(_dir.File("missing")));
    }

    [Fact]
    public void Migration_copies_files_once_without_overwriting()
    {
        var profile = _dir.File("profile");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "settings.json"), "old-settings");
        File.WriteAllText(Path.Combine(profile, "journal.json"), "old-journal");
        var data = _dir.File("Data");
        var portable = new DataLocation(data, data, IsPortable: true);

        Assert.True(portable.MigrateFrom(profile, "settings.json", "journal.json"));
        Assert.Equal("old-settings", File.ReadAllText(portable.SettingsPath("settings.json")));
        Assert.Equal("old-journal", File.ReadAllText(portable.SettingsPath("journal.json")));

        File.WriteAllText(portable.SettingsPath("settings.json"), "new");
        Assert.False(portable.MigrateFrom(profile, "settings.json", "journal.json"));
        Assert.Equal("new", File.ReadAllText(portable.SettingsPath("settings.json")));
        Assert.True(File.Exists(Path.Combine(profile, "settings.json")));
    }

    [Fact]
    public void Non_portable_location_never_migrates()
    {
        var profile = _dir.File("profile");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "settings.json"), "x");
        var other = _dir.File("other");
        Assert.False(new DataLocation(other, other, IsPortable: false).MigrateFrom(profile, "settings.json"));
        Assert.False(Directory.Exists(other));
    }
}

public class AtomicFileAndLogTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Atomic_write_creates_folders_and_leaves_no_temp_files()
    {
        var path = Path.Combine(_dir.Path, "a", "b", "file.json");
        AtomicFile.WriteAllText(path, "ł ü 音");
        AtomicFile.WriteAllText(path, "second");
        Assert.Equal("second", AtomicFile.ReadAllTextOrNull(path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
        Assert.Null(AtomicFile.ReadAllTextOrNull(_dir.File("missing/x.json")));
    }

    [Fact]
    public void Log_rotates_and_keeps_one_old_file()
    {
        var log = new FileLog(_dir.File("log.txt"), maxBytes: 100);
        for (int i = 0; i < 20; i++) log.Write("line " + i);
        Assert.True(File.Exists(_dir.File("log.old.txt")));
        Assert.Contains("line 19", File.ReadAllText(log.FilePath), StringComparison.Ordinal);
        Assert.Equal(2, Directory.GetFiles(_dir.Path).Length);
    }
}

public class UpdateCheckerTests
{
    private const string Repo = "volume-leveler";
    private static readonly DateTimeOffset Noon = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private readonly State _state = new();

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class State : IUpdateCheckState
    {
        public bool CheckForUpdates { get; set; } = true;

        public DateTimeOffset? LastUpdateCheck { get; set; }

        public string? SkippedVersion { get; set; }

        public void MarkChecked(DateTimeOffset checkedAt) => LastUpdateCheck = checkedAt;

        public void Skip(string version) => SkippedVersion = version;
    }

    private UpdateChecker Checker(Func<CancellationToken, Task<string?>> fetch, FakeTime? time = null) =>
        new(Repo, fetch, _state, new Version(1, 0, 0), time ?? new FakeTime(Noon));

    private static Func<CancellationToken, Task<string?>> Release(string tag, bool prerelease = false) =>
        _ => Task.FromResult<string?>($$"""{"tag_name":"{{tag}}","html_url":"https://github.com/kindtools-app/volume-leveler/releases/tag/{{tag}}","draft":false,"prerelease":{{(prerelease ? "true" : "false")}}}""");

    [Fact]
    public void Addresses_follow_the_repository()
    {
        var checker = Checker(Release("v1"));
        Assert.Equal("https://api.github.com/repos/kindtools-app/volume-leveler/releases/latest", checker.LatestReleaseApi);
        Assert.Equal("https://github.com/kindtools-app/volume-leveler/releases", checker.ReleasesPage);
        Assert.Equal("https://github.com/kindtools-app/quick-pair/issues", KindtoolsLinks.Issues("quick-pair"));
    }

    [Fact]
    public async Task Newer_release_is_reported_and_the_check_is_recorded()
    {
        var result = await Checker(Release("v1.2.0")).CheckAsync();
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, result.Status);
        Assert.Equal(new Version(1, 2, 0), result.Update!.Version);
        Assert.Equal("https://github.com/kindtools-app/volume-leveler/releases/tag/v1.2.0", result.Update.PageUrl);
        Assert.Equal(Noon, _state.LastUpdateCheck);
    }

    [Theory]
    [InlineData("v1.0.0")]
    [InlineData("0.9")]
    [InlineData("nonsense")]
    public async Task Same_older_or_odd_release_is_up_to_date(string tag)
    {
        Assert.Equal(UpdateCheckStatus.UpToDate, (await Checker(Release(tag)).CheckAsync()).Status);
    }

    [Fact]
    public async Task Prerelease_and_missing_release_are_ignored()
    {
        Assert.Equal(UpdateCheckStatus.UpToDate, (await Checker(Release("v2.0.0", prerelease: true)).CheckAsync()).Status);
        Assert.Equal(UpdateCheckStatus.UpToDate, (await Checker(_ => Task.FromResult<string?>(null)).CheckAsync()).Status);
    }

    [Fact]
    public async Task Network_failure_is_reported_and_still_recorded()
    {
        var result = await Checker(_ => throw new HttpRequestException("offline")).CheckAsync();
        Assert.Equal(UpdateCheckStatus.Failed, result.Status);
        Assert.NotNull(_state.LastUpdateCheck);
    }

    [Fact]
    public async Task Skipped_version_is_hidden_from_automatic_but_not_manual_checks()
    {
        var checker = Checker(Release("v1.1"));
        var found = await checker.CheckAsync();
        checker.Skip(found.Update!);
        Assert.Equal("1.1.0", _state.SkippedVersion);
        Assert.Equal(UpdateCheckStatus.UpToDate, (await checker.CheckAsync()).Status);
        Assert.Equal(UpdateCheckStatus.UpdateAvailable, (await checker.CheckAsync(includeSkipped: true)).Status);
    }

    [Fact]
    public void Due_once_a_day_and_never_when_disabled()
    {
        var time = new FakeTime(Noon);
        var checker = Checker(Release("v1.0.0"), time);
        Assert.True(checker.IsDue());

        _state.LastUpdateCheck = Noon;
        time.Now = Noon.AddHours(23);
        Assert.False(checker.IsDue());
        time.Now = Noon.AddHours(24);
        Assert.True(checker.IsDue());
        time.Now = Noon.AddDays(-2); // clock moved back
        Assert.True(checker.IsDue());

        _state.CheckForUpdates = false;
        Assert.False(checker.IsDue());
    }

    [Theory]
    [InlineData("https://gist.github.com/x")]
    [InlineData("https://github.com/someone-else/volume-leveler/releases/tag/v3")]
    [InlineData("https://github.com/kindtools-app/quick-pair/releases/tag/v3")]
    [InlineData("https://github.com/kindtools-app/volume-leveler/issues/1")]
    [InlineData("https://user@github.com/kindtools-app/volume-leveler/releases/tag/v3")]
    [InlineData("https://github.com:8443/kindtools-app/volume-leveler/releases/tag/v3")]
    [InlineData("http://github.com/kindtools-app/volume-leveler/releases/tag/v3")]
    [InlineData("https://evil.example/x")]
    public void Release_page_outside_this_repository_falls_back_to_the_releases_list(string url)
    {
        var info = UpdateChecker.Parse($$"""{"tag_name":"v3","html_url":"{{url}}"}""", Repo);
        Assert.Equal(new Version(3, 0, 0), info!.Version);
        Assert.Equal(KindtoolsLinks.Releases(Repo), info.PageUrl);
    }

    [Fact]
    public void Bad_json_and_drafts_are_ignored()
    {
        Assert.Null(UpdateChecker.Parse("not json", Repo));
        Assert.Null(UpdateChecker.Parse("""{"tag_name":"v3","draft":true}""", Repo));
    }

    [Fact]
    public void Http_client_is_limited_and_identifies_the_app()
    {
        using var http = UpdateChecker.CreateHttpClient("VolumeLeveler", new Version(1, 0, 1, 0));
        Assert.Equal(UpdateChecker.MaxResponseBytes, http.MaxResponseContentBufferSize);
        Assert.Equal("VolumeLeveler/1.0.1", http.DefaultRequestHeaders.UserAgent.ToString());
    }
}
