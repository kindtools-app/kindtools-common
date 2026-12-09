namespace Kindtools.Common.Storage;

/// <summary>Where an app's data lives when it is not portable, and how to override it.</summary>
/// <param name="OverrideVariable">Environment variable with a separate data folder (tests, screenshots), e.g. "VOLUMELEVELER_DATA".</param>
/// <param name="ProfileSettingsDirectory">Per-user settings folder, e.g. %LOCALAPPDATA%\VolumeLeveler.</param>
/// <param name="ProfileLogDirectory">Per-user log folder; often the same as the settings folder.</param>
public sealed record DataLocationOptions(string OverrideVariable, string ProfileSettingsDirectory, string ProfileLogDirectory)
{
    /// <summary>Settings and log in one folder under %LOCALAPPDATA%.</summary>
    public static DataLocationOptions InLocalAppData(string folderName, string overrideVariable)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), folderName);
        return new DataLocationOptions(overrideVariable, dir, dir);
    }
}

/// <summary>
/// Where a Kindtools app keeps its settings and log. Order:
/// <list type="number">
/// <item>the override environment variable (a separate profile, e.g. for tests and screenshots);</item>
/// <item>Store (MSIX) build: always the per-user folders (the install folder is read-only);</item>
/// <item>portable: the <c>Data</c> folder next to the exe, when files can be written there;</item>
/// <item>otherwise the per-user folders, e.g. for an exe in Program Files.</item>
/// </list>
/// </summary>
public sealed record DataLocation(string SettingsDirectory, string LogDirectory, bool IsPortable)
{
    public const string PortableFolderName = "Data";

    /// <summary>A file in the settings folder.</summary>
    public string SettingsPath(string fileName) => Path.Combine(SettingsDirectory, fileName);

    /// <summary>A file in the log folder.</summary>
    public string LogPath(string fileName) => Path.Combine(LogDirectory, fileName);

    /// <summary>Resolves the location for this process.</summary>
    public static DataLocation ForCurrentProcess(DataLocationOptions options, bool isPackaged)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Resolve(
            Environment.GetEnvironmentVariable(options.OverrideVariable),
            Path.GetDirectoryName(Environment.ProcessPath), // AppContext.BaseDirectory is unreliable in single-file
            isPackaged,
            options,
            CanWrite);
    }

    public static DataLocation Resolve(string? overrideDirectory, string? exeDirectory, bool isPackaged, DataLocationOptions options, Func<string, bool> canWrite)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(canWrite);
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
        {
            var full = Path.GetFullPath(overrideDirectory);
            return new DataLocation(full, full, IsPortable: false);
        }

        if (!isPackaged && !string.IsNullOrEmpty(exeDirectory))
        {
            var portable = Path.Combine(exeDirectory, PortableFolderName);
            // Portable only when the Data folder is already there (the zip ships it). A plain exe run from Downloads
            // keeps its files in the profile instead of littering that folder (C5).
            if (Directory.Exists(portable) && canWrite(portable))
            {
                return new DataLocation(portable, portable, IsPortable: true);
            }
        }

        return new DataLocation(options.ProfileSettingsDirectory, options.ProfileLogDirectory, IsPortable: false);
    }

    /// <summary>A trial file can be created (and is removed again) in the folder.</summary>
    public static bool CanWrite(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, ".kindtools-write-test-" + Guid.NewGuid().ToString("N")[..8]);
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// First portable start: copies the given files from the old per-user folder, so moving to the portable exe keeps
    /// the user's settings. Runs only while the first file (the settings file) does not exist here yet. Never
    /// overwrites or deletes anything. Returns true when a file was copied.
    /// </summary>
    public bool MigrateFrom(string profileDirectory, params string[] fileNames)
    {
        ArgumentNullException.ThrowIfNull(fileNames);
        if (!IsPortable || fileNames.Length == 0 || File.Exists(SettingsPath(fileNames[0])))
        {
            return false;
        }

        bool copied = false;
        foreach (var name in fileNames)
        {
            var source = Path.Combine(profileDirectory, name);
            var target = SettingsPath(name);
            if (!File.Exists(source) || File.Exists(target))
            {
                continue;
            }

            try
            {
                Directory.CreateDirectory(SettingsDirectory);
                File.Copy(source, target, overwrite: false);
                copied = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return copied;
    }
}
