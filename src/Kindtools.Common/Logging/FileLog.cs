using System.Globalization;
using System.Text;

namespace Kindtools.Common.Logging;

/// <summary>
/// Tiny thread-safe append-only log with size-based rotation (one older file is kept as "name.old.ext"). Never throws:
/// logging must not take the app down.
/// </summary>
public sealed class FileLog
{
    public const long DefaultMaxBytes = 1024 * 1024;

    private readonly object _gate = new();
    private readonly long _maxBytes;

    public FileLog(string path, long maxBytes = DefaultMaxBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        FilePath = path;
        _maxBytes = maxBytes;
    }

    public string FilePath { get; }

    /// <summary>The rotated file: "log.txt" → "log.old.txt".</summary>
    public string OldFilePath => Path.ChangeExtension(FilePath, ".old" + Path.GetExtension(FilePath));

    public void Write(string message)
    {
        string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)
                      + " [" + Environment.CurrentManagedThreadId.ToString(CultureInfo.InvariantCulture) + "] " + message + Environment.NewLine;
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(FilePath))!);
                var info = new FileInfo(FilePath);
                if (info.Exists && info.Length > _maxBytes)
                {
                    File.Move(FilePath, OldFilePath, overwrite: true);
                }

                File.AppendAllText(FilePath, line, Encoding.UTF8);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }
}
