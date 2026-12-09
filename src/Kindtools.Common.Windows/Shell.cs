using System.Diagnostics;

namespace Kindtools.Common.Windows;

/// <summary>Opens web pages, settings pages, files and folders with the user's default handler.</summary>
public static class Shell
{
    /// <summary>Receives failures (the app's log).</summary>
    public static Action<string>? Log { get; set; }

    /// <summary>Only use fixed addresses or paths the app itself chose; never text from another program or a pipe.</summary>
    public static bool Open(string target)
    {
        ArgumentException.ThrowIfNullOrEmpty(target);
        try
        {
            using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            Log?.Invoke($"Opening {target} failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Opens a folder in File Explorer (the folder is passed as an argument, never run).</summary>
    public static bool OpenFolder(string directory)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        try
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            {
                UseShellExecute = false,
            };
            info.ArgumentList.Add(Path.GetFullPath(directory));
            using var process = Process.Start(info);
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException or ArgumentException)
        {
            Log?.Invoke($"Opening folder {directory} failed: {ex.Message}");
            return false;
        }
    }
}
