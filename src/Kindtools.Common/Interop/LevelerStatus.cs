namespace Kindtools.Common.Interop;

/// <summary>Volume Leveler's side of the protocol (v1, read-only): pipe name, commands, events and their data.</summary>
public static class LevelerPipe
{
    public const string App = "VolumeLeveler";

    /// <summary>Answers with <see cref="LevelerStatus"/>.</summary>
    public const string GetStatus = "status.get";

    /// <summary>Carries <see cref="LevelerStatus"/>; sent when something visible changed, at most a few times a second.</summary>
    public const string StatusChanged = "status.changed";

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
