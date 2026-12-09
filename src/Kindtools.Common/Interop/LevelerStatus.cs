namespace Kindtools.Common.Interop;

/// <summary>Volume Leveler's side of the protocol (v1, read-only): pipe name, commands, events and their data.</summary>
public static class LevelerPipe
{
    public const string App = "VolumeLeveler";

    /// <summary>Answers with <see cref="LevelerStatus"/>.</summary>
    public const string GetStatus = "status.get";

    /// <summary>Carries <see cref="LevelerStatus"/>; sent when something visible changed, at most a few times a second.</summary>
    public const string StatusChanged = "status.changed";

    /// <summary>Brings the Leveler's window to the front (no data; changes nothing).</summary>
    public const string ShowWindow = "window.show";

    /// <summary>Per Windows session, so users on one PC never meet: "Kindtools.VolumeLeveler.v1.&lt;session&gt;".</summary>
    public static string PipeName(int sessionId) => KindtoolsPipeNames.For(App, sessionId);
}

/// <summary>Pipe names of the Kindtools apps.</summary>
public static class KindtoolsPipeNames
{
    public static string For(string app, int sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(app);
        return $"Kindtools.{app}.v{PipeFraming.ProtocolVersion}.{sessionId}";
    }
}

/// <param name="LevelingEnabled">The master switch.</param>
/// <param name="Device">Output device name, if known.</param>
/// <param name="Apps">Apps with audio on that device, in the Leveler's order.</param>
public sealed record LevelerStatus(bool LevelingEnabled, string? Device, IReadOnlyList<LevelerApp> Apps);

/// <param name="Key">Stable id of the app (for later commands).</param>
/// <param name="Name">Display name, already cleaned by the Leveler; still treat it as text only.</param>
/// <param name="Active">Playing right now.</param>
/// <param name="Leveling">The Leveler adjusts this app.</param>
/// <param name="VoiceChat">Voice chat mode.</param>
/// <param name="Volume">The user's volume for the app (0..1).</param>
/// <param name="GainDb">What the Leveler currently adds to the user's volume, in whole dB (negative turns it down; 0 when not leveling).</param>
public sealed record LevelerApp(string Key, string Name, bool Active, bool Leveling, bool VoiceChat, bool Muted, double Volume, int GainDb);

/// <summary>Makes a status received from another process safe to show: bounded sizes, plain text, values in range.</summary>
public static class LevelerStatusSanitizer
{
    public const int MaxApps = 100;
    public const int MaxText = 64;
    public const int MaxKey = 512;

    public static LevelerStatus Sanitize(LevelerStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        var apps = (status.Apps ?? [])
            .Where(a => a is not null && !string.IsNullOrWhiteSpace(a.Key) && a.Key.Length <= MaxKey)
            .Take(MaxApps)
            .Select(a => a with
            {
                Name = Text(a.Name) ?? Text(FileStem(a.Key)) ?? "?",
                Volume = double.IsFinite(a.Volume) ? Math.Clamp(a.Volume, 0, 1) : 0,
                GainDb = Math.Clamp(a.GainDb, -60, 40),
            })
            .ToList();
        return new LevelerStatus(status.LevelingEnabled, Text(status.Device), apps);
    }

    // Keys are Windows paths; split them the same way on every OS.
    private static string FileStem(string key)
    {
        var name = key[(key.LastIndexOfAny(['\\', '/']) + 1)..];
        int dot = name.LastIndexOf('.');
        return dot > 0 ? name[..dot] : name;
    }

    /// <summary>Removes control, format (incl. bidi override) and unassigned characters, trims, caps the length.</summary>
    public static string? Text(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var builder = new System.Text.StringBuilder(Math.Min(value.Length, MaxText));
        foreach (var c in value)
        {
            var category = char.GetUnicodeCategory(c);
            if (category is System.Globalization.UnicodeCategory.Control or System.Globalization.UnicodeCategory.Format
                or System.Globalization.UnicodeCategory.OtherNotAssigned or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator) continue;
            builder.Append(c);
            if (builder.Length >= MaxText) break;
        }

        var text = builder.ToString().Trim();
        if (text.Length > 0 && char.IsHighSurrogate(text[^1])) text = text[..^1];
        return text.Length == 0 ? null : text;
    }
}
