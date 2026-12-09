using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;

namespace Kindtools.Common.Interop;

/// <summary>Checks who is on the other end of a connected pipe (Windows: the server's exe); false refuses the server.</summary>
public delegate bool PipeServerCheck(NamedPipeClientStream stream);

/// <summary>
/// Client side of the Kindtools protocol. Connects with <see cref="PipeOptions.CurrentUserOnly"/> (the server must
/// belong to the current user), optionally checks the server process, exchanges hello, then sends commands and
/// receives events. Data from the server is only shown, never opened or run.
/// </summary>
public sealed class PipeClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _stream;
    private readonly ConcurrentDictionary<int, TaskCompletionSource<PipeMessage>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private Task? _readLoop;
    private int _nextId;
    private int _disconnected;

    private PipeClient(NamedPipeClientStream stream, HelloData server, CapabilitiesData capabilities)
    {
        _stream = stream;
        Server = server;
        Capabilities = capabilities;
    }

    public HelloData Server { get; }

    public CapabilitiesData Capabilities { get; }

    public bool IsConnected => Volatile.Read(ref _disconnected) == 0;

    /// <summary>Raised on a pool thread for every event.</summary>
    public event Action<PipeMessage>? EventReceived;

    /// <summary>Raised once when the connection ends.</summary>
    public event Action? Disconnected;

    /// <summary>Connects, or returns null when the server is not running, does not answer or fails the check.</summary>
    public static async Task<PipeClient?> TryConnectAsync(
        string pipeName, HelloData hello, TimeSpan timeout, PipeServerCheck? checkServer = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hello);
        var stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(timeout);
            await stream.ConnectAsync(limit.Token).ConfigureAwait(false);
            if (checkServer is not null && !checkServer(stream))
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            await PipeFraming.WriteAsync(stream, PipeMessage.WithData(PipeMessage.Hello, hello.App, hello), limit.Token).ConfigureAwait(false);
            var serverHello = (await PipeFraming.ReadAsync(stream, limit.Token).ConfigureAwait(false))?.DataAs<HelloData>();
            var capabilities = (await PipeFraming.ReadAsync(stream, limit.Token).ConfigureAwait(false))?.DataAs<CapabilitiesData>();
            if (serverHello is null || capabilities is null)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            var client = new PipeClient(stream, serverHello, capabilities);
            client._readLoop = Task.Run(client.ReadLoopAsync, CancellationToken.None);
            return client;
        }
        catch (Exception e) when (e is IOException or TimeoutException or OperationCanceledException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>Sends a command and waits for its response data; throws <see cref="IOException"/> when it fails.</summary>
    public async Task<JsonElement?> SendCommandAsync(string name, object? data = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (!IsConnected) throw new IOException("Not connected.");
        int id = Interlocked.Increment(ref _nextId);
        var reply = new TaskCompletionSource<PipeMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = reply;
        try
        {
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await PipeFraming.WriteAsync(_stream, PipeMessage.WithData(PipeMessage.Command, name, data, id), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }

            var message = await reply.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
            if (message.Type == PipeMessage.Error) throw new IOException("Command failed: " + message.Name);
            return message.Data;
        }
        catch (TimeoutException e)
        {
            throw new IOException("No answer.", e);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _stream.DisposeAsync().ConfigureAwait(false);
        if (_readLoop is not null)
        {
            try { await _readLoop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }

        _writeLock.Dispose();
        _stop.Dispose();
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var message = await PipeFraming.ReadAsync(_stream, _stop.Token).ConfigureAwait(false);
                if (message is null) return;
                if (message.Type is PipeMessage.Response or PipeMessage.Error)
                {
                    if (_pending.TryRemove(message.Id, out var waiter)) waiter.TrySetResult(message);
                }
                else if (message.Type == PipeMessage.Event)
                {
                    EventReceived?.Invoke(message);
                }
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            if (Interlocked.Exchange(ref _disconnected, 1) == 0)
            {
                foreach (var waiter in _pending.Values) waiter.TrySetException(new IOException("Disconnected."));
                Disconnected?.Invoke();
            }
        }
    }
}
