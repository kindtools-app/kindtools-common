using Windows.ApplicationModel;

namespace Kindtools.Common.Windows.Startup;

/// <summary>
/// Store (MSIX) build: packaged apps can't use the Run key; they declare a <c>windows.startupTask</c> extension in the
/// manifest and switch it with <see cref="StartupTask"/>. The user can also turn it off in Task Manager → Startup apps;
/// then only the user can turn it back on there. Error messages come from the app's own texts: keys
/// "Startup_TaskMissing", "Startup_ByPolicy" and "Startup_DisabledByUser".
/// </summary>
public sealed class PackagedStartupRegistration : IStartupRegistration
{
    private readonly string _taskId;
    private readonly Func<string, string> _text;
    private readonly Lazy<Task<StartupTask?>> _task;

    /// <param name="taskId">TaskId of the startup task in the app's manifest.</param>
    /// <param name="text">Looks up a localized text by key.</param>
    public PackagedStartupRegistration(string taskId, Func<string, string> text)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskId);
        ArgumentNullException.ThrowIfNull(text);
        _taskId = taskId;
        _text = text;

        // Looked up once, off the UI thread (B4); IsEnabled then only reads the task's State property.
        _task = new Lazy<Task<StartupTask?>>(() => Task.Run(LoadAsync));
    }

    /// <summary>Starts the lookup early so the first IsEnabled does not wait for it.</summary>
    public void Preload() => _ = _task.Value;

    public bool IsEnabled => GetTask()?.State is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;

    public void SetEnabled(bool enabled)
    {
        var task = GetTask() ?? throw new InvalidOperationException(_text("Startup_TaskMissing"));
        if (!enabled)
        {
            if (task.State == StartupTaskState.EnabledByPolicy) throw new InvalidOperationException(_text("Startup_ByPolicy"));
            task.Disable();
            return;
        }

        switch (task.State)
        {
            case StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy:
                return;
            case StartupTaskState.DisabledByUser:
                throw new InvalidOperationException(_text("Startup_DisabledByUser"));
            case StartupTaskState.DisabledByPolicy:
                throw new InvalidOperationException(_text("Startup_ByPolicy"));
        }

        // Desktop (full trust) apps get no consent prompt here, so waiting is short; WinRT completes off the UI thread.
        var state = task.RequestEnableAsync().AsTask().GetAwaiter().GetResult();
        if (state is not (StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy))
            throw new InvalidOperationException(_text("Startup_DisabledByUser"));
    }

    private StartupTask? GetTask()
    {
        var task = _task.Value;
        return task.Wait(TimeSpan.FromSeconds(2)) ? task.Result : null;
    }

    private async Task<StartupTask?> LoadAsync()
    {
        try
        {
            return await StartupTask.GetAsync(_taskId).AsTask().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null; // not packaged, or the manifest lacks the startup task
        }
    }
}
