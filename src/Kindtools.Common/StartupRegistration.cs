namespace Kindtools.Common;

/// <summary>
/// "Start with Windows". <see cref="SetEnabled"/> throws <see cref="InvalidOperationException"/> with a message that
/// can be shown to the user.
/// </summary>
public interface IStartupRegistration
{
    bool IsEnabled { get; }

    void SetEnabled(bool enabled);
}

/// <summary>Demo mode and tests: never touches the real startup entry.</summary>
public sealed class NoStartupRegistration : IStartupRegistration
{
    public bool IsEnabled { get; private set; }

    public void SetEnabled(bool enabled) => IsEnabled = enabled;
}
