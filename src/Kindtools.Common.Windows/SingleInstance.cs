using System.Runtime.InteropServices;

namespace Kindtools.Common.Windows;

/// <summary>
/// One instance per user session. A second launch signals the first one (to show itself, or with an exit argument to
/// quit) and exits. Names are per session ("Local\"), so fast user switching / RDP users each get their own instance.
/// Each app passes the object names it has always used, so a new version still finds an old running one.
/// Any process of the same user can send these signals; that is accepted (it could end the app anyway).
/// </summary>
public sealed partial class SingleInstance : IDisposable
{
    private const int AsfwAny = -1;
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _showEvent;
    private readonly EventWaitHandle? _exitEvent;
    private readonly List<RegisteredWaitHandle> _registrations = [];
    private readonly bool _owned;
    private bool _disposed;

    /// <param name="mutexName">E.g. @"Local\VolumeLeveler-…".</param>
    /// <param name="showEventName">Signalled by a second launch.</param>
    /// <param name="exitEventName">Signalled by a second launch with the exit argument; null when the app has none.</param>
    /// <param name="waitForPrevious">
    /// After a self-update the new exe starts while the old one is still closing: wait up to this long for it to release
    /// the mutex instead of signalling it. Zero (default): don't wait.
    /// </param>
    public SingleInstance(string mutexName, string showEventName, string? exitEventName = null, TimeSpan waitForPrevious = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(mutexName);
        ArgumentException.ThrowIfNullOrEmpty(showEventName);
        _mutex = new Mutex(initiallyOwned: true, mutexName, out _owned);
        if (!_owned && waitForPrevious > TimeSpan.Zero)
        {
            try
            {
                _owned = _mutex.WaitOne(waitForPrevious);
            }
            catch (AbandonedMutexException)
            {
                _owned = true; // the old instance ended without releasing it: ours now
            }
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, showEventName);
        if (exitEventName is not null) _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, exitEventName);
    }

    /// <summary>True if this process is the first instance.</summary>
    public bool IsFirstInstance => _owned;

    /// <summary>Second instance: lets the first one take the foreground, then asks it to show its window.</summary>
    public void SignalShow()
    {
        _ = AllowSetForegroundWindow(AsfwAny);
        _showEvent.Set();
    }

    /// <summary>Second instance: asks the first one to quit (it restores whatever it changed first).</summary>
    public void SignalExit() =>
        (_exitEvent ?? throw new InvalidOperationException("This app has no exit signal.")).Set();

    /// <summary>First instance: callbacks run on a thread-pool thread whenever another launch asks.</summary>
    public void Listen(Action onShowRequested, Action? onExitRequested = null)
    {
        ArgumentNullException.ThrowIfNull(onShowRequested);
        _registrations.Add(ThreadPool.RegisterWaitForSingleObject(_showEvent, (_, _) => onShowRequested(), null, Timeout.Infinite, executeOnlyOnce: false));
        if (_exitEvent is not null && onExitRequested is not null)
            _registrations.Add(ThreadPool.RegisterWaitForSingleObject(_exitEvent, (_, _) => onExitRequested(), null, Timeout.Infinite, executeOnlyOnce: true));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var r in _registrations) r.Unregister(null);
        _registrations.Clear();
        _showEvent.Dispose();
        _exitEvent?.Dispose();
        if (_owned)
        {
            // Only the thread that created the mutex owns it; from another thread there is nothing to release.
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
        }

        _mutex.Dispose();
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int processId);
}
