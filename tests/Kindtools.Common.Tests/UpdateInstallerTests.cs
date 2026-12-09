using System.Net;
using System.Security.Cryptography;
using System.Text;
using Kindtools.Common.Updates;

namespace Kindtools.Common.Tests;

public class ReleaseAssetParsingTests
{
    private const string Repo = "quick-pair";
    private const string Base = "https://github.com/kindtools-app/quick-pair/releases/download/v1.6.0/";
    private static readonly string Hash = new('a', 64);

    private static string Release(string exeUrl = Base + "QuickPair.exe", string? digest = null, bool sums = true, long size = 1000) =>
        "{\"tag_name\":\"v1.6.0\",\"html_url\":\"https://github.com/kindtools-app/quick-pair/releases/tag/v1.6.0\",\"assets\":["
        + $"{{\"name\":\"KindtoolsQuickPair-1.6.0-portable.zip\",\"browser_download_url\":\"{Base}KindtoolsQuickPair-1.6.0-portable.zip\",\"size\":5}},"
        + $"{{\"name\":\"QuickPair.exe\",\"browser_download_url\":\"{exeUrl}\",\"size\":{size}{(digest is null ? string.Empty : $",\"digest\":\"{digest}\"")}}}"
        + (sums ? $",{{\"name\":\"SHA256SUMS.txt\",\"browser_download_url\":\"{Base}SHA256SUMS.txt\",\"size\":186,\"digest\":\"sha256:{Hash}\"}}" : string.Empty)
        + "]}";

    [Fact]
    public void Exe_and_checksums_are_read_with_their_digests()
    {
        var info = UpdateChecker.Parse(Release(digest: "sha256:" + Hash.ToUpperInvariant()), Repo, "QuickPair.exe")!;
        Assert.True(info.CanInstall);
        Assert.Equal("QuickPair.exe", info.Exe!.Name);
        Assert.Equal(new Uri(Base + "QuickPair.exe"), info.Exe.Url);
        Assert.Equal(1000, info.Exe.Size);
        Assert.Equal(Hash, info.Exe.Sha256);
        Assert.Equal(Hash, info.Checksums!.Sha256);
    }

    [Fact]
    public void Without_an_exe_name_or_checksum_file_there_is_nothing_to_install()
    {
        Assert.False(UpdateChecker.Parse(Release(), Repo)!.CanInstall);
        Assert.Null(UpdateChecker.Parse(Release(), Repo)!.Exe);
        Assert.False(UpdateChecker.Parse(Release(sums: false), Repo, "QuickPair.exe")!.CanInstall);
        Assert.Null(UpdateChecker.Parse(Release(), Repo, "VolumeLeveler.exe")!.Exe);
    }

    [Theory]
    [InlineData("http://github.com/kindtools-app/quick-pair/releases/download/v1.6.0/QuickPair.exe")]
    [InlineData("https://github.com/kindtools-app/volume-leveler/releases/download/v1.6.0/QuickPair.exe")]
    [InlineData("https://github.com/someone/quick-pair/releases/download/v1.6.0/QuickPair.exe")]
    [InlineData("https://github.com/kindtools-app/quick-pair/archive/QuickPair.exe")]
    [InlineData("https://github.com:444/kindtools-app/quick-pair/releases/download/v1.6.0/QuickPair.exe")]
    [InlineData("https://x@github.com/kindtools-app/quick-pair/releases/download/v1.6.0/QuickPair.exe")]
    [InlineData("https://objects.githubusercontent.com/kindtools-app/quick-pair/releases/download/v1.6.0/QuickPair.exe")]
    [InlineData("https://evil.example/kindtools-app/quick-pair/releases/download/v1.6.0/QuickPair.exe")]
    public void Assets_outside_the_repository_releases_are_ignored(string url)
    {
        var info = UpdateChecker.Parse(Release(exeUrl: url), Repo, "QuickPair.exe")!;
        Assert.Null(info.Exe);
        Assert.False(info.CanInstall);
    }

    [Fact]
    public void Odd_digests_and_sizes()
    {
        Assert.Null(UpdateChecker.Parse(Release(digest: "sha256:1234"), Repo, "QuickPair.exe")!.Exe);
        Assert.Null(UpdateChecker.Parse(Release(size: 0), Repo, "QuickPair.exe")!.Exe);
        var other = UpdateChecker.Parse(Release(digest: "sha512:abcd"), Repo, "QuickPair.exe")!;
        Assert.NotNull(other.Exe);
        Assert.Null(other.Exe!.Sha256);
    }

    [Fact]
    public void Download_hops_are_limited_to_github_hosts_over_https()
    {
        var source = ReleaseSource.GitHub(Repo);
        Assert.True(source.IsDownloadHop(new Uri("https://release-assets.githubusercontent.com/github-production-release-asset/1/2?x=y")));
        Assert.True(source.IsDownloadHop(new Uri("https://objects.githubusercontent.com/a")));
        Assert.False(source.IsDownloadHop(new Uri("http://objects.githubusercontent.com/a")));
        Assert.False(source.IsDownloadHop(new Uri("https://raw.githubusercontent.com/a")));
        Assert.False(source.IsDownloadHop(new Uri("https://githubusercontent.com.evil.example/a")));
        Assert.Throws<ArgumentException>(() => ReleaseSource.LocalTest(Repo, new Uri("http://example.com/")));
        var local = ReleaseSource.LocalTest(Repo, new Uri("http://127.0.0.1:8123/qp"));
        Assert.Equal("http://127.0.0.1:8123/qp/latest.json", local.LatestReleaseApi.AbsoluteUri);
        Assert.True(local.IsAssetUrl(new Uri("http://127.0.0.1:8123/qp/QuickPair.exe")));
        Assert.False(local.IsAssetUrl(new Uri("http://127.0.0.1:8124/qp/QuickPair.exe")));
    }

    [Fact]
    public void Checksum_file_lines()
    {
        var sums = Sha256Sums.Parse($"{Hash.ToUpperInvariant()}  QuickPair.exe\r\n# comment\r\n\r\n{new string('b', 64)} *KindtoolsQuickPair.zip\n")!;
        Assert.Equal(Hash, sums["quickpair.exe"]);
        Assert.Equal(new string('b', 64), sums["KindtoolsQuickPair.zip"]);
        Assert.Null(Sha256Sums.Parse("not a checksum"));
        Assert.Null(Sha256Sums.Parse($"{Hash}  a.exe\n{new string('b', 64)}  a.exe"));
        Assert.NotNull(Sha256Sums.Parse($"{Hash}  a.exe\n{Hash}  a.exe"));
        Assert.Null(Sha256Sums.Parse($"{Hash}  "));
        Assert.Equal(Hash, Sha256Sums.NormalizeHash("SHA256:" + Hash));
        Assert.Null(Sha256Sums.NormalizeHash(new string('g', 64)));
    }

    [Theory]
    [InlineData("1.6.0+3c0018fabc", "1.6.0")]
    [InlineData("1.6.0.0", "1.6.0")]
    [InlineData("1.6", "1.6.0")]
    [InlineData("", null)]
    [InlineData("abc", null)]
    public void Product_versions_lose_their_commit_suffix(string text, string? expected) =>
        Assert.Equal(expected is null ? null : Version.Parse(expected), ExeIdentity.ParseProductVersion(text));

    [Fact]
    public void Updated_from_argument()
    {
        Assert.True(UpdateInstaller.TryGetUpdatedFrom(["--background", "--updated-from", "1.5.1"], out var v));
        Assert.Equal("1.5.1", v);
        Assert.False(UpdateInstaller.TryGetUpdatedFrom(["--updated-from"], out _));
    }
}

public sealed class UpdateInstallerTests : IDisposable
{
    private const string Repo = "quick-pair";
    private const string Base = "https://github.com/kindtools-app/quick-pair/releases/download/v1.6.0/";
    private static readonly byte[] NewExe = Encoding.UTF8.GetBytes("new exe 1.6.0 " + new string('x', 300_000));
    private static readonly byte[] OldExe = Encoding.UTF8.GetBytes("old exe 1.5.1");
    private static readonly ExeIdentity Current = new(new Version(1, 5, 1), new Version(1, 5, 1), "Kindtools Quick Pair", "QuickPair.dll");
    private static readonly ExeIdentity Released = new(new Version(1, 6, 0), new Version(1, 6, 0), "Kindtools Quick Pair", "QuickPair.dll");

    private readonly string _dir = Directory.CreateTempSubdirectory("kt-update-").FullName;
    private readonly FakeHttp _handler = new();
    private readonly HttpClient _http;
    private readonly List<(string Exe, IReadOnlyList<string> Args)> _started = [];
    private ExeIdentity? _downloadedIdentity = Released;
    private Exception? _startFailure;

    public UpdateInstallerTests()
    {
        _http = new HttpClient(_handler);
        File.WriteAllBytes(ExePath, OldExe);
        Serve(NewExe, SumsFor(NewExe));
    }

    private string ExePath => Path.Combine(_dir, "QuickPair.exe");

    public void Dispose()
    {
        _http.Dispose();
        _handler.Dispose();
        foreach (var file in Directory.GetFiles(_dir, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_dir, recursive: true);
    }

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static byte[] SumsFor(byte[] exe) => Encoding.ASCII.GetBytes($"{new string('c', 64)}  KindtoolsQuickPair-1.6.0-portable.zip\r\n{Sha(exe)}  QuickPair.exe\r\n");

    /// <summary>The release as GitHub lists it: the exe redirects to release-assets like the real thing.</summary>
    private void Serve(byte[] exe, byte[] sums)
    {
        _handler.Routes[Base + "QuickPair.exe"] = FakeHttp.Redirect("https://release-assets.githubusercontent.com/github-production-release-asset/1/exe");
        _handler.Routes["https://release-assets.githubusercontent.com/github-production-release-asset/1/exe"] = FakeHttp.Ok(exe);
        _handler.Routes[Base + "SHA256SUMS.txt"] = FakeHttp.Ok(sums);
    }

    private static UpdateInfo Info(byte[] exe, byte[] sums, string? exeDigest = null, string? sumsDigest = null, string version = "1.6.0") =>
        new(Version.Parse(version), "https://github.com/kindtools-app/quick-pair/releases/tag/v" + version,
            new ReleaseAsset("QuickPair.exe", new Uri(Base + "QuickPair.exe"), exe.Length, exeDigest),
            new ReleaseAsset("SHA256SUMS.txt", new Uri(Base + "SHA256SUMS.txt"), sums.Length, sumsDigest));

    private UpdateInfo DefaultInfo => Info(NewExe, SumsFor(NewExe), Sha(NewExe), Sha(SumsFor(NewExe)));

    private UpdateInstaller Installer(UpdateInfo? info = null, bool packaged = false) => new(
        info ?? DefaultInfo,
        ReleaseSource.GitHub(Repo),
        ExePath,
        new Version(1, 5, 1),
        packaged,
        _http,
        path => path == ExePath ? Current : _downloadedIdentity,
        (exe, args) =>
        {
            if (_startFailure is not null) throw _startFailure;
            _started.Add((exe, args));
        });

    private void AssertUntouched()
    {
        Assert.Equal(OldExe, File.ReadAllBytes(ExePath));
        Assert.False(File.Exists(UpdateInstaller.OldPath(ExePath)));
        Assert.False(Directory.Exists(UpdateInstaller.UpdateFolder(ExePath)));
        Assert.Empty(_started);
    }

    [Fact]
    public async Task Verified_download_replaces_the_exe_and_starts_it()
    {
        var installer = Installer();
        var progress = new List<double>();
        var result = await installer.DownloadAndVerifyAsync(new SyncProgress(progress.Add));
        Assert.True(result.Succeeded, result.ToString());
        Assert.Equal(1.0, progress[^1]);
        Assert.Equal(OldExe, File.ReadAllBytes(ExePath)); // nothing replaced before Apply

        result = installer.ApplyAndRestart(["--background"]);
        Assert.True(result.Succeeded, result.ToString());
        Assert.Equal(NewExe, File.ReadAllBytes(ExePath));
        Assert.Equal(OldExe, File.ReadAllBytes(UpdateInstaller.OldPath(ExePath)));
        var (exe, args) = Assert.Single(_started);
        Assert.Equal(ExePath, exe);
        Assert.Equal(["--updated-from", "1.5.1", "--background"], args);

        await UpdateInstaller.CleanUpAsync(ExePath, attempts: 1);
        Assert.False(File.Exists(UpdateInstaller.OldPath(ExePath)));
        Assert.False(Directory.Exists(UpdateInstaller.UpdateFolder(ExePath)));
        Assert.Equal(["QuickPair.exe"], Directory.GetFileSystemEntries(_dir).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Without_github_digests_the_checksum_file_decides()
    {
        var result = await Installer(Info(NewExe, SumsFor(NewExe))).DownloadAndVerifyAsync();
        Assert.True(result.Succeeded, result.ToString());
    }

    [Fact]
    public async Task Tampered_exe_is_rejected_and_deleted()
    {
        var tampered = (byte[])NewExe.Clone();
        tampered[^1] ^= 1;
        Serve(tampered, SumsFor(NewExe));
        var result = await Installer(Info(NewExe, SumsFor(NewExe))).DownloadAndVerifyAsync();
        Assert.Equal(UpdateInstallError.Verification, result.Error);
        AssertUntouched();
    }

    [Fact]
    public async Task Checksum_file_and_github_digest_must_agree()
    {
        // Someone replaced both the exe and SHA256SUMS.txt, but GitHub's digest still names the original exe.
        var other = Encoding.UTF8.GetBytes("other exe");
        Serve(other, SumsFor(other));
        var result = await Installer(Info(other, SumsFor(other), exeDigest: Sha(NewExe))).DownloadAndVerifyAsync();
        Assert.Equal(UpdateInstallError.Verification, result.Error);

        result = await Installer(Info(other, SumsFor(other), sumsDigest: Sha(SumsFor(NewExe)))).DownloadAndVerifyAsync();
        Assert.Equal(UpdateInstallError.Verification, result.Error);
        AssertUntouched();
    }

    [Fact]
    public async Task Checksum_file_without_the_exe_is_rejected()
    {
        var sums = Encoding.ASCII.GetBytes(new string('c', 64) + "  something-else.zip\n");
        Serve(NewExe, sums);
        var result = await Installer(Info(NewExe, sums)).DownloadAndVerifyAsync();
        Assert.Equal(UpdateInstallError.Verification, result.Error);
        AssertUntouched();
    }

    [Fact]
    public async Task Size_other_than_the_release_says_is_rejected()
    {
        var info = DefaultInfo with { Exe = DefaultInfo.Exe! with { Size = NewExe.Length + 10 } };
        var result = await Installer(info).DownloadAndVerifyAsync();
        Assert.Equal(UpdateInstallError.Verification, result.Error);
        AssertUntouched();
    }

    [Theory]
    [InlineData("https://evil.example/exe")]
    [InlineData("http://release-assets.githubusercontent.com/github-production-release-asset/1/exe")]
    public async Task Redirect_away_from_github_is_rejected(string target)
    {
        _handler.Routes[Base + "QuickPair.exe"] = FakeHttp.Redirect(target);
        _handler.Routes[target] = FakeHttp.Ok(NewExe);
        var result = await Installer().DownloadAndVerifyAsync();
        Assert.Equal(UpdateInstallError.Verification, result.Error);
        Assert.DoesNotContain(_handler.Requested, u => u == target);
        AssertUntouched();
    }

    [Theory]
    [InlineData("1.5.9", "Kindtools Quick Pair", "QuickPair.dll")]
    [InlineData("1.6.0", "Kindtools Volume Leveler", "QuickPair.dll")]
    [InlineData("1.6.0", "Kindtools Quick Pair", "Other.dll")]
    public async Task Exe_must_be_this_app_in_the_release_version(string version, string product, string original)
    {
        _downloadedIdentity = new ExeIdentity(Version.Parse(version), Version.Parse(version), product, original);
        var result = await Installer().DownloadAndVerifyAsync();
        Assert.Equal(UpdateInstallError.Verification, result.Error);
        AssertUntouched();
    }

    [Fact]
    public async Task Exe_without_version_information_is_rejected()
    {
        _downloadedIdentity = null;
        Assert.Equal(UpdateInstallError.Verification, (await Installer().DownloadAndVerifyAsync()).Error);
        AssertUntouched();
    }

    [Fact]
    public async Task Store_build_never_downloads_or_replaces_anything()
    {
        var installer = Installer(packaged: true);
        Assert.Equal(UpdateInstallError.Packaged, (await installer.DownloadAndVerifyAsync()).Error);
        Assert.Equal(UpdateInstallError.Packaged, installer.ApplyAndRestart().Error);
        Assert.Empty(_handler.Requested);
        AssertUntouched();
    }

    [Fact]
    public async Task Release_without_assets_is_not_installable()
    {
        var installer = Installer(new UpdateInfo(new Version(1, 6, 0), "https://github.com/kindtools-app/quick-pair/releases"));
        Assert.Equal(UpdateInstallError.NotAvailable, (await installer.DownloadAndVerifyAsync()).Error);
        Assert.Equal(UpdateInstallError.NotAvailable, installer.ApplyAndRestart().Error);
        AssertUntouched();
    }

    [Fact]
    public async Task Folder_that_cannot_be_written_falls_back()
    {
        // A file where the update folder would go stands in for a read-only folder (the end-to-end test uses an ACL).
        File.WriteAllText(UpdateInstaller.UpdateFolder(ExePath), "in the way");
        File.SetAttributes(UpdateInstaller.UpdateFolder(ExePath), FileAttributes.ReadOnly);
        var result = await Installer().DownloadAndVerifyAsync();
        Assert.Equal(UpdateInstallError.FolderNotWritable, result.Error);
        Assert.Empty(_handler.Requested);
        Assert.Equal(OldExe, File.ReadAllBytes(ExePath));
    }

    [Fact]
    public async Task Network_failure_is_a_download_error()
    {
        _handler.Routes[Base + "SHA256SUMS.txt"] = _ => new HttpResponseMessage(HttpStatusCode.BadGateway);
        Assert.Equal(UpdateInstallError.Download, (await Installer().DownloadAndVerifyAsync()).Error);
        AssertUntouched();
    }

    [Fact]
    public async Task Failed_start_puts_the_old_exe_back()
    {
        var installer = Installer();
        Assert.True((await installer.DownloadAndVerifyAsync()).Succeeded);
        _startFailure = new System.ComponentModel.Win32Exception(5, "Access is denied");
        var result = installer.ApplyAndRestart();
        Assert.Equal(UpdateInstallError.Apply, result.Error);
        Assert.Equal(OldExe, File.ReadAllBytes(ExePath));
        Assert.False(File.Exists(UpdateInstaller.OldPath(ExePath)));
    }

    [Fact]
    public async Task Download_changed_after_verification_is_not_installed()
    {
        var installer = Installer();
        Assert.True((await installer.DownloadAndVerifyAsync()).Succeeded);
        File.WriteAllText(Path.Combine(UpdateInstaller.UpdateFolder(ExePath), "QuickPair.exe"), "swapped");
        Assert.Equal(UpdateInstallError.Verification, installer.ApplyAndRestart().Error);
        AssertUntouched();
    }

    [Fact]
    public async Task Locked_old_exe_from_an_earlier_update_gets_another_name()
    {
        File.WriteAllText(UpdateInstaller.OldPath(ExePath), "older");
        using (File.Open(UpdateInstaller.OldPath(ExePath), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var installer = Installer();
            Assert.True((await installer.DownloadAndVerifyAsync()).Succeeded);
            Assert.True(installer.ApplyAndRestart().Succeeded);
            Assert.Equal(2, Directory.GetFiles(_dir, "QuickPair.exe*.old").Length);
            Assert.False(UpdateInstaller.DeleteOldFiles(ExePath)); // the locked one stays
            Assert.Single(Directory.GetFiles(_dir, "*.old"));
        }

        Assert.Equal(NewExe, File.ReadAllBytes(ExePath));
        Assert.True(UpdateInstaller.DeleteOldFiles(ExePath));
        Assert.Empty(Directory.GetFiles(_dir, "*.old"));
    }

    [Fact]
    public void Download_client_handles_redirects_itself()
    {
        using var http = UpdateInstaller.CreateHttpClient("QuickPair", new Version(1, 5, 1, 0));
        Assert.Equal("QuickPair/1.5.1", http.DefaultRequestHeaders.UserAgent.ToString());
    }

    private sealed class SyncProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private sealed class FakeHttp : HttpMessageHandler
    {
        public Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> Routes { get; } = new(StringComparer.Ordinal);

        public List<string> Requested { get; } = [];

        public static Func<HttpRequestMessage, HttpResponseMessage> Ok(byte[] body) =>
            _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

        public static Func<HttpRequestMessage, HttpResponseMessage> Redirect(string to) =>
            _ => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(to) } };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.AbsoluteUri;
            Requested.Add(url);
            var response = Routes.TryGetValue(url, out var route) ? route(request) : new HttpResponseMessage(HttpStatusCode.NotFound);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
