using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Kindtools.Common.Updates;

public enum UpdateInstallError
{
    None,

    /// <summary>The Store (MSIX) build: the Store updates it, it never replaces its own files.</summary>
    Packaged,

    /// <summary>The release has no exe / SHA256SUMS.txt for this app, or <see cref="UpdateInstaller.ApplyAndRestart"/> came before a verified download.</summary>
    NotAvailable,

    /// <summary>The app's folder can't be written to (e.g. Program Files): the user installs from the release page.</summary>
    FolderNotWritable,

    /// <summary>Network or disk problem while downloading.</summary>
    Download,

    /// <summary>The download is not exactly the published exe (hash, size, version or product differ). It was deleted.</summary>
    Verification,

    /// <summary>Replacing the exe or starting the new one failed; the old exe was put back.</summary>
    Apply,

    Canceled,
}

public sealed record UpdateInstallResult(UpdateInstallError Error, string? Detail = null)
{
    public static readonly UpdateInstallResult Ok = new(UpdateInstallError.None);

    public bool Succeeded => Error == UpdateInstallError.None;

    public override string ToString() => Succeeded ? "OK" : Detail is null ? Error.ToString() : Error + ": " + Detail;
}

/// <summary>
/// Installs a newer release of the exe / portable build in place:
/// <list type="number">
/// <item><see cref="DownloadAndVerifyAsync"/> downloads SHA256SUMS.txt and the exe of the release into
/// "&lt;exe&gt;.update" next to the running exe, following only GitHub addresses over https, and accepts the exe only if
/// its size and SHA-256 match the release (SHA256SUMS.txt and the digest GitHub reports) and its version resource names
/// the same product and the release's version. Anything else deletes the download: unverified code is never run.</item>
/// <item><see cref="ApplyAndRestart"/> renames the running exe to "&lt;exe&gt;.old" (Windows allows that), moves the new
/// one into its place and starts it with <see cref="UpdatedFromArgument"/>; any error puts the old exe back. The app
/// then exits normally (saving its settings); the new instance waits for it (single-instance mutex) and calls
/// <see cref="CleanUpAsync"/>, which deletes the ".old" file and the update folder.</item>
/// </list>
/// The Store build never gets here (<see cref="UpdateInstallError.Packaged"/>). Every request is an anonymous GET.
/// </summary>
public sealed class UpdateInstaller
{
    /// <summary>The new instance is started with "--updated-from &lt;old version&gt;".</summary>
    public const string UpdatedFromArgument = "--updated-from";

    /// <summary>The apps are ~80 MB single-file exes; a much larger download is not one of them.</summary>
    public const long MaxExeBytes = 200L * 1024 * 1024;

    private const int MaxRedirects = 5;

    private readonly UpdateInfo _update;
    private readonly ReleaseSource _source;
    private readonly string _exePath;
    private readonly bool _isPackaged;
    private readonly HttpClient _http;
    private readonly Version _currentVersion;
    private readonly Func<string, ExeIdentity?> _readIdentity;
    private readonly Action<string, IReadOnlyList<string>> _startProcess;
    private string? _verifiedPath;
    private string? _verifiedHash;

    /// <param name="currentExePath">The running exe (<see cref="Environment.ProcessPath"/>).</param>
    /// <param name="isPackaged">True in the Store build: every call then refuses with <see cref="UpdateInstallError.Packaged"/>.</param>
    /// <param name="http">See <see cref="CreateHttpClient"/>; redirects are followed here, only to GitHub's hosts.</param>
    /// <param name="readIdentity">Reads an exe's version resource; tests replace it.</param>
    /// <param name="startProcess">Starts the new exe with arguments; tests replace it.</param>
    public UpdateInstaller(
        UpdateInfo update,
        ReleaseSource source,
        string currentExePath,
        Version currentVersion,
        bool isPackaged,
        HttpClient http,
        Func<string, ExeIdentity?>? readIdentity = null,
        Action<string, IReadOnlyList<string>>? startProcess = null)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentExePath);
        ArgumentNullException.ThrowIfNull(currentVersion);
        ArgumentNullException.ThrowIfNull(http);
        _update = update;
        _source = source;
        _exePath = Path.GetFullPath(currentExePath);
        _currentVersion = currentVersion;
        _isPackaged = isPackaged;
        _http = http;
        _readIdentity = readIdentity ?? ExeIdentity.Read;
        _startProcess = startProcess ?? StartProcess;
    }

    /// <summary>"&lt;dir&gt;\QuickPair.exe.update": the download folder next to the exe.</summary>
    public static string UpdateFolder(string exePath) => Path.GetFullPath(exePath) + ".update";

    /// <summary>"&lt;dir&gt;\QuickPair.exe.old": the replaced exe until the next start.</summary>
    public static string OldPath(string exePath) => Path.GetFullPath(exePath) + ".old";

    /// <summary>The version after <see cref="UpdatedFromArgument"/>, if the app was started by an update.</summary>
    public static bool TryGetUpdatedFrom(IReadOnlyList<string> args, out string version)
    {
        ArgumentNullException.ThrowIfNull(args);
        version = string.Empty;
        for (int i = 0; i < args.Count - 1; i++)
        {
            if (string.Equals(args[i], UpdatedFromArgument, StringComparison.OrdinalIgnoreCase))
            {
                version = args[i + 1];
                return true;
            }
        }

        return false;
    }

    /// <summary>An HttpClient for downloads: redirects handled by the installer, generous timeout, "product/version" User-Agent.</summary>
    public static HttpClient CreateHttpClient(string product, Version version)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(product);
        ArgumentNullException.ThrowIfNull(version);
#pragma warning disable CA2000 // the client owns the handler
        var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }, disposeHandler: true)
#pragma warning restore CA2000
        {
            Timeout = TimeSpan.FromMinutes(10),
        };
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(product, UpdateChecker.Format(version)));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        return http;
    }

    /// <summary>
    /// Downloads and verifies the release exe (see the class summary). <paramref name="progress"/> gets 0…1 of the exe.
    /// On anything but success the update folder is deleted.
    /// </summary>
    public async Task<UpdateInstallResult> DownloadAndVerifyAsync(IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        _verifiedPath = null;
        _verifiedHash = null;
        if (_isPackaged)
        {
            return new UpdateInstallResult(UpdateInstallError.Packaged);
        }

        if (_update.Exe is not { } exe || _update.Checksums is not { } checksums
            || !_source.IsAssetUrl(exe.Url) || !_source.IsAssetUrl(checksums.Url)
            || exe.Size <= 0 || exe.Size > MaxExeBytes || checksums.Size > Sha256Sums.MaxBytes)
        {
            return new UpdateInstallResult(UpdateInstallError.NotAvailable, "The release has no usable exe or SHA256SUMS.txt.");
        }

        string folder = UpdateFolder(_exePath);
        string target = Path.Combine(folder, Path.GetFileName(_exePath));
        try
        {
            DeleteDirectory(folder);
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return new UpdateInstallResult(UpdateInstallError.FolderNotWritable, ex.Message);
        }

        var result = await DownloadAndVerifyCoreAsync(exe, checksums, target, progress, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            TryDeleteDirectory(folder);
        }

        return result;
    }

    /// <summary>
    /// Swaps the verified download in and starts it (see the class summary). On success the caller exits at once,
    /// saving its settings as usual. <paramref name="arguments"/> are passed on after "--updated-from &lt;version&gt;"
    /// (e.g. the app's "start in the background" argument).
    /// </summary>
    public UpdateInstallResult ApplyAndRestart(IReadOnlyList<string>? arguments = null)
    {
        if (_isPackaged)
        {
            return new UpdateInstallResult(UpdateInstallError.Packaged);
        }

        if (_verifiedPath is null || _verifiedHash is null)
        {
            return new UpdateInstallResult(UpdateInstallError.NotAvailable, "Nothing verified to install.");
        }

        string download = _verifiedPath;
        _verifiedPath = null;
        try
        {
            // The file sat in a folder between verification and now: hash it once more.
            if (!string.Equals(HashFile(download), _verifiedHash, StringComparison.Ordinal))
            {
                TryDeleteDirectory(UpdateFolder(_exePath));
                return new UpdateInstallResult(UpdateInstallError.Verification, "The download changed after it was verified.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new UpdateInstallResult(UpdateInstallError.Apply, ex.Message);
        }

        string old = OldPath(_exePath);
        try
        {
            if (File.Exists(old))
            {
                try
                {
                    File.Delete(old);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // An older update's exe still in use: park this one under another ".old" name.
                    old = _exePath + "." + Guid.NewGuid().ToString("N")[..8] + ".old";
                }
            }

            File.Move(_exePath, old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new UpdateInstallResult(UpdateInstallError.Apply, "Renaming the running exe failed: " + ex.Message);
        }

        try
        {
            File.Move(download, _exePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var rollback = TryMove(old, _exePath);
            return new UpdateInstallResult(UpdateInstallError.Apply, "Moving the new exe in failed: " + ex.Message + rollback);
        }

        var args = new List<string> { UpdatedFromArgument, UpdateChecker.Format(_currentVersion) };
        args.AddRange(arguments ?? []);
        try
        {
            _startProcess(_exePath, args);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            var back = TryMove(_exePath, download);
            var rollback = back.Length == 0 ? TryMove(old, _exePath) : back;
            return new UpdateInstallResult(UpdateInstallError.Apply, "Starting the new exe failed: " + ex.Message + rollback);
        }

        return UpdateInstallResult.Ok;
    }

    /// <summary>
    /// After an update (or a failed one): deletes "&lt;exe&gt;*.old" and the update folder. The old process may still be
    /// closing, so locked files are retried a few times; whatever stays is tried again at the next start.
    /// </summary>
    public static async Task CleanUpAsync(string exePath, int attempts = 10, TimeSpan? delay = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(exePath);
        TryDeleteDirectory(UpdateFolder(exePath));
        for (int attempt = 0; attempt < Math.Max(attempts, 1); attempt++)
        {
            if (DeleteOldFiles(exePath))
            {
                return;
            }

            await Task.Delay(delay ?? TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Deletes "&lt;exe&gt;*.old" files; true when none is left.</summary>
    public static bool DeleteOldFiles(string exePath)
    {
        string full = Path.GetFullPath(exePath);
        string? dir = Path.GetDirectoryName(full);
        if (dir is null || !Directory.Exists(dir))
        {
            return true;
        }

        bool all = true;
        string[] files;
        try
        {
            files = Directory.GetFiles(dir, Path.GetFileName(full) + "*.old");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        foreach (var file in files)
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                all = false;
            }
        }

        return all;
    }

    private async Task<UpdateInstallResult> DownloadAndVerifyCoreAsync(
        ReleaseAsset exe, ReleaseAsset checksums, string target, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        try
        {
            // 1. SHA256SUMS.txt (and its own digest, when GitHub gives one).
            using var sumsBuffer = new MemoryStream();
            var sumsHash = await DownloadAsync(checksums.Url, Sha256Sums.MaxBytes, checksums.Size, sumsBuffer, null, cancellationToken).ConfigureAwait(false);
            if (checksums.Sha256 is { } sumsDigest && sumsDigest != sumsHash)
            {
                return Rejected("SHA256SUMS.txt doesn't match GitHub's digest.");
            }

            var sums = Sha256Sums.Parse(Encoding.UTF8.GetString(sumsBuffer.ToArray()));
            if (sums is null || !sums.TryGetValue(exe.Name, out var expected))
            {
                return Rejected("SHA256SUMS.txt doesn't list " + exe.Name + ".");
            }

            if (exe.Sha256 is { } digest && digest != expected)
            {
                return Rejected("SHA256SUMS.txt and GitHub's digest disagree.");
            }

            // 2. The exe.
            string actual;
            var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
            await using (file.ConfigureAwait(false))
            {
                actual = await DownloadAsync(exe.Url, MaxExeBytes, exe.Size, file, progress, cancellationToken).ConfigureAwait(false);
            }

            if (actual != expected)
            {
                return Rejected("The exe's SHA-256 doesn't match SHA256SUMS.txt.");
            }

            // 3. It says it is this app, in the release's version.
            var current = _readIdentity(_exePath);
            var downloaded = _readIdentity(target);
            if (downloaded is null || current is null)
            {
                return Rejected("The exe has no version information.");
            }

            if (downloaded.FileVersion != _update.Version || downloaded.ProductVersion != _update.Version)
            {
                return Rejected(string.Create(CultureInfo.InvariantCulture, $"Version mismatch: release {_update.Version}, exe {downloaded}."));
            }

            if (string.IsNullOrEmpty(downloaded.ProductName)
                || !string.Equals(downloaded.ProductName, current.ProductName, StringComparison.Ordinal)
                || !string.Equals(downloaded.OriginalFilename, current.OriginalFilename, StringComparison.OrdinalIgnoreCase))
            {
                return Rejected("Another product: " + downloaded + " (this app: " + current + ").");
            }

            _verifiedPath = target;
            _verifiedHash = actual;
            return UpdateInstallResult.Ok;
        }
        catch (UpdateRejectedException ex)
        {
            return Rejected(ex.Message);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new UpdateInstallResult(UpdateInstallError.Canceled);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new UpdateInstallResult(UpdateInstallError.FolderNotWritable, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            return new UpdateInstallResult(UpdateInstallError.Download, ex.Message);
        }

        static UpdateInstallResult Rejected(string why) => new(UpdateInstallError.Verification, why);
    }

    /// <summary>GETs <paramref name="url"/> into <paramref name="destination"/>, following GitHub redirects; returns the SHA-256.</summary>
    private async Task<string> DownloadAsync(
        Uri url, long maxBytes, long expectedSize, Stream destination, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var current = url;
        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            // A client that follows redirects itself must still have ended up on an allowed host.
            if (response.RequestMessage?.RequestUri is { } final && final != current && !_source.IsDownloadHop(final))
            {
                throw new UpdateRejectedException("Redirected outside GitHub: " + final.Host);
            }

            if (IsRedirect(response.StatusCode))
            {
                var location = response.Headers.Location ?? throw new HttpRequestException("Redirect without a location.");
                var next = location.IsAbsoluteUri ? location : new Uri(current, location);
                if (!_source.IsDownloadHop(next))
                {
                    throw new UpdateRejectedException("Redirected outside GitHub: " + next.Scheme + "://" + next.Host);
                }

                current = next;
                continue;
            }

            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length != expectedSize)
            {
                throw new UpdateRejectedException(string.Create(CultureInfo.InvariantCulture, $"Size {length} instead of {expectedSize}."));
            }

            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > maxBytes || total > expectedSize)
                    {
                        throw new UpdateRejectedException("The download is larger than the release says.");
                    }

                    hash.AppendData(buffer, 0, read);
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    progress?.Report((double)total / expectedSize);
                }

                if (total != expectedSize)
                {
                    throw new UpdateRejectedException(string.Create(CultureInfo.InvariantCulture, $"Got {total} bytes instead of {expectedSize}."));
                }
            }

            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }

        throw new HttpRequestException("Too many redirects.");
    }

    private static bool IsRedirect(HttpStatusCode status) => status is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
        or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static void StartProcess(string exe, IReadOnlyList<string> args)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe) ?? string.Empty };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info) ?? throw new InvalidOperationException("The new exe didn't start.");
    }

    /// <summary>Empty on success, otherwise a note for the log.</summary>
    private static string TryMove(string from, string to)
    {
        try
        {
            File.Move(from, to);
            return string.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return " Rollback failed: " + ex.Message;
        }
    }

    private static void DeleteDirectory(string folder)
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    private static void TryDeleteDirectory(string folder)
    {
        try
        {
            DeleteDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Locked or read-only: the next start tries again.
        }
    }

    private sealed class UpdateRejectedException(string message) : Exception(message);
}
