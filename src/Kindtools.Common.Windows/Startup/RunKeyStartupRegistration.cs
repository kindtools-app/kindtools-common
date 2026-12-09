using Microsoft.Win32;

namespace Kindtools.Common.Windows.Startup;

/// <summary>
/// Exe / portable build: "Start with Windows" via the per-user Run key (no admin rights needed).
/// Error messages come from the app's own texts: key "Error_Startup".
/// </summary>
public sealed class RunKeyStartupRegistration : IStartupRegistration
{
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private readonly string _executablePath;
    private readonly string _valueName;
    private readonly string _runKeyPath;
    private readonly Func<string, string> _text;

    /// <param name="executablePath">This exe.</param>
    /// <param name="valueName">Registry value, e.g. "VolumeLeveler" (keep the one the app has always used).</param>
    /// <param name="backgroundArgument">Argument that starts the app hidden in the tray, e.g. "--minimized".</param>
    /// <param name="text">Looks up a localized text by key.</param>
    public RunKeyStartupRegistration(string executablePath, string valueName, string backgroundArgument, Func<string, string> text, string runKeyPath = RunKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(executablePath);
        ArgumentException.ThrowIfNullOrEmpty(valueName);
        ArgumentNullException.ThrowIfNull(text);
        _executablePath = executablePath;
        _valueName = valueName;
        _runKeyPath = runKeyPath;
        _text = text;
        CommandLine = $"\"{executablePath}\" {backgroundArgument}".TrimEnd();
    }

    /// <summary>Quoted path (spaces / unicode safe) plus the background argument.</summary>
    public string CommandLine { get; }

    /// <summary>True when the Run entry exists and starts this exe.</summary>
    public bool IsEnabled => Read() is { } value && value.Contains(_executablePath, StringComparison.OrdinalIgnoreCase);

    /// <summary>Registered, but for another exe (the app was moved or the exe renamed). Fixed by <see cref="Repair"/>.</summary>
    public bool IsStale => Read() is { } value && !string.Equals(value, CommandLine, StringComparison.OrdinalIgnoreCase);

    public void SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(_runKeyPath, writable: true);
            if (enabled) key.SetValue(_valueName, CommandLine, RegistryValueKind.String);
            else key.DeleteValue(_valueName, throwOnMissingValue: false);
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            throw new InvalidOperationException(_text("Error_Startup"), e);
        }
    }

    /// <summary>If the app was moved, re-points an existing entry at the current exe. Never throws.</summary>
    public void Repair()
    {
        try
        {
            if (IsStale) SetEnabled(true);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private string? Read()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(_runKeyPath, writable: false);
            return key?.GetValue(_valueName) as string is { Length: > 0 } value ? value : null;
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }
}
