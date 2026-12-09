using System.Text.Json;

namespace Kindtools.Common.Interop;

/// <summary>
/// Keeps a read-only view of Volume Leveler's status for another Kindtools app: connects when the Leveler runs,
/// reconnects after it restarts, and reports null while it is not available. Works fine when it is never installed.
/// </summary>
public sealed class LevelerLink : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task<PipeClient?>> _connect;
    private readonly TimeSpan _retry;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _stop = new();
    private LevelerStatus? _status;
    private PipeClient? _client;
    private Task? _loop;

    /// <param name="connect">Opens the pipe (on Windows with the server check of Kindtools.Common.Windows).</param>
    /// <param name="retry">Pause between attempts while the Leveler is not running.</param>
    public LevelerLink(Func<CancellationToken, Task<PipeClient?>> connect, TimeSpan retry, Action<string>? log = null)
    {
        _connect = connect ?? throw new ArgumentNullException(nameof(connect));
        _retry = retry;
        _log = log;
    }

    /// <summary>Latest status (already sanitized), or null while the Leveler is not connected.</summary>
    public LevelerStatus? Status => Volatile.Read(ref _status);

    /// <summary>Raised on a pool thread with the new status, or null when the Leveler went away.</summary>
    public event Action<LevelerStatus?>? StatusChanged;

    public void Start() => _loop ??= Task.Run(RunAsync, CancellationToken.None);

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }

        _stop.Dispose();
    }

    private async Task RunAsync()
    {
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            PipeClient? client = null;
            try
            {
                client = await _connect(token).ConfigureAwait(false);
                if (client is not null && client.Capabilities.Commands.Contains(LevelerPipe.GetStatus))
                {
                    var gone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    client.Disconnected += () => gone.TrySetResult();
                    client.EventReceived += message =>
                    {
                        if (message.Name == LevelerPipe.StatusChanged) Publish(Read(message.Data));
                    };
                    Volatile.Write(ref _client, client);
                    _log?.Invoke($"Connected to {LevelerStatusSanitizer.Text(client.Server.App)} {LevelerStatusSanitizer.Text(client.Server.Version)}.");
                    Publish(Read(await client.SendCommandAsync(LevelerPipe.GetStatus, cancellationToken: token).ConfigureAwait(false)));
                    if (client.IsConnected) await gone.Task.WaitAsync(token).ConfigureAwait(false);
                    _log?.Invoke("Volume Leveler disconnected.");
                }
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException)
            {
                _log?.Invoke($"Volume Leveler link: {e.Message}");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }
            finally
            {
                Volatile.Write(ref _client, null);
                if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
                if (Status is not null) Publish(null);
            }

            try { await Task.Delay(_retry, token).ConfigureAwait(false); } catch (OperationCanceledException) { }
        }
    }

    /// <summary>Sends a command the Leveler offers; false when it is not connected, does not offer it or fails.</summary>
    public async Task<bool> TrySendAsync(string command)
    {
        var client = Volatile.Read(ref _client);
        if (client is null || !client.Capabilities.Commands.Contains(command)) return false;
        try
        {
            await client.SendCommandAsync(command).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }

    private static LevelerStatus? Read(JsonElement? data)
    {
        if (data is null) return null;
        var status = data.Value.Deserialize<LevelerStatus>(PipeJson.Options);
        return status is null ? null : LevelerStatusSanitizer.Sanitize(status);
    }

    private void Publish(LevelerStatus? status)
    {
        if (status is null && Volatile.Read(ref _status) is null) return;
        Volatile.Write(ref _status, status);
        StatusChanged?.Invoke(status);
    }
}
