using System.Diagnostics;
using System.Globalization;

namespace Kindtools.Common.Updates;

/// <summary>The SHA256SUMS.txt published with every release: "&lt;64 hex digits&gt;  &lt;file name&gt;" per line.</summary>
public static class Sha256Sums
{
    public const string FileName = "SHA256SUMS.txt";

    /// <summary>A few lines; anything larger is not a checksum file.</summary>
    public const long MaxBytes = 64 * 1024;

    /// <summary>
    /// File name → lower-case hex hash. Null when the text is not a checksum file: a line that isn't "hash  name"
    /// (or "hash *name"), or the same name listed with two different hashes. Empty lines and "#" comments are skipped.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var sums = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r', ' ', '\t');
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.Length < 66 || line[64] != ' ' || NormalizeHash(line[..64]) is not { } hash)
            {
                return null;
            }

            var name = line[65..];
            if (name.StartsWith('*') || name.StartsWith(' '))
            {
                name = name[1..];
            }

            if (name.Length == 0)
            {
                return null;
            }

            if (sums.TryGetValue(name, out var existing) && existing != hash)
            {
                return null;
            }

            sums[name] = hash;
        }

        return sums;
    }

    /// <summary>"ABC…" or GitHub's "sha256:abc…" → "abc…" (64 hex digits), otherwise null.</summary>
    public static string? NormalizeHash(string? value)
    {
        if (value is null)
        {
            return null;
        }

        var hex = value.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) ? value[7..] : value;
        return hex.Length == 64 && hex.All(char.IsAsciiHexDigit) ? hex.ToLowerInvariant() : null;
    }
}

/// <summary>What an exe says about itself in its version resource (Properties → Details).</summary>
public sealed record ExeIdentity(Version? FileVersion, Version? ProductVersion, string? ProductName, string? OriginalFilename)
{
    /// <summary>Reads the version resource; null when the file has none or can't be read.</summary>
    public static ExeIdentity? Read(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            if (info.FileVersion is null && info.ProductVersion is null)
            {
                return null;
            }

            Version? fileVersion = info.FileMajorPart + info.FileMinorPart + info.FileBuildPart > 0
                ? new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart)
                : null;
            return new ExeIdentity(fileVersion, ParseProductVersion(info.ProductVersion), info.ProductName, info.OriginalFilename);
        }
        catch (Exception ex) when (ex is FileNotFoundException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>"1.6.0+3c0018f…" (the SDK adds the commit) → 1.6.0.</summary>
    public static Version? ParseProductVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var end = text.IndexOfAny(['+', '-', ' ']);
        return UpdateChecker.TryParseVersion(end >= 0 ? text[..end] : text, out var version) ? version : null;
    }

    public override string ToString() => string.Create(
        CultureInfo.InvariantCulture,
        $"{ProductName} {OriginalFilename} file {FileVersion} product {ProductVersion}");
}
