using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text.Json;

namespace Kindtools.Common.Interop;

/// <summary>Answers one command; returns the response data (serialized as JSON) or null.</summary>
public delegate Task<object?> PipeCommandHandler(JsonElement? data, CancellationToken cancellationToken);

/// <summary>Creates one server instance of the pipe. <c>isFirst</c>: the very first instance (may claim the name exclusively).</summary>
public delegate NamedPipeServerStream PipeServerStreamFactory(string pipeName, bool isFirst, int maxInstances);

/// <summary>
/// Local server of the Kindtools protocol. Safety rules (see the review of 9 Dec 2026):
/// <list type="bullet">
/// <item>only the current user can connect (the stream factory sets that; on Windows also an explicit ACL and
/// FIRST_PIPE_INSTANCE, so another program cannot take the name first);</item>
/// <item>at most <see cref="MaxClients"/> clients, a hello within <see cref="HelloTimeout"/>, at most
/// <see cref="MaxMessagesPerSecond"/> messages per second and <see cref="PipeFraming.MaxMessageBytes"/> per message;
/// anything else ends that connection;</item>
/// <item>only the commands the app registers are run; nothing received is ever opened, started or used as a path.</item>
/// </list>
/// </summary>
public sealed class PipeServer : IAsyncDisposable
{
    public const int MaxClients = 4;
    public const int MaxMessagesPerSecond = 20;
    public static readonly TimeSpan HelloTimeout = TimeSpan.FromSeconds(5);

    private readonly string _pipeName;
    private readonly HelloData _hello;
    private readonly IReadOnlyDictionary<string, PipeCommandHandler> _commands;
    private readonly CapabilitiesData _capabilities;
    private readonly PipeServerStreamFactory _createStream;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<Connection, byte> _connections = new();
    private readonly CancellationTokenSource _stop = new();
    private Task? _acceptLoop;

    public PipeServer(
        string pipeName,
        HelloData hello,
        IReadOnlyDictionary<string, PipeCommandHandler> commands,
        IReadOnlyList<string> events,
        PipeServerStreamFactory? createStream = null,
        Action<string>? log = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(pipeName);
        ArgumentNullException.ThrowIfNull(hello);
        ArgumentNullException.ThrowIfNull(commands);
        ArgumentNullException.ThrowIfNull(events);
        _pipeName = pipeName;
        _hello = hello;
        _commands = commands;
        _capabilities = new CapabilitiesData([.. commands.Keys.Order(StringComparer.Ordinal)], [.. events]);
        _createStream = createStream ?? DefaultStream;
        _log = log;
    }

    /// <summary>Clients that completed the hello.</summary>
    public int ClientCount => _connections.Keys.Count(c => c.Ready);

    /// <summary>Raised (on a pool thread) after a client said hello.</summary>
    public event Action<HelloData>? ClientConnected;

    /// <summary>Cross-platform default: current user only. Windows apps pass a stricter factory from Kindtools.Common.Windows.</summary>
    public static NamedPipeServerStream DefaultStream(string pipeName, bool isFirst, int maxInstances) =>
        new(pipeName, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | (isFirst && OperatingSystem.IsWindows() ? PipeOptions.FirstPipeInstance : PipeOptions.None));

    public void Start() => _acceptLoop ??= Task.Run(AcceptLoopAsync);

    /// <summary>Sends an event to every client that said hello. Failing clients are dropped.</summary>
    public async Task BroadcastAsync(string eventName, object? data)
    {
        var message = PipeMessage.WithData(PipeMessage.Event, eventName, data);
        foreach (var connection in _connections.Keys.Where(c => c.Ready).ToList())
        {
            if (!await connection.TrySendAsync(message, _stop.Token).ConfigureAwait(false)) Drop(connection);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        foreach (var c in _connections.Keys.ToList()) Drop(c);
        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        }

        _stop.Dispose();
    }

    private async Task AcceptLoopAsync()
    {
        bool first = true;
        while (!_stop.IsCancellationRequested)
        {
            NamedPipeServerStream stream;
            try
            {
                stream = _createStream(_pipeName, first, MaxClients + 1);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // First instance: someone else holds the name (another copy of the app, or a squatter). Don't serve.
                _log?.Invoke($"Pipe {_pipeName} not started: {e.Message}");
                if (first) return;
                await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token).ConfigureAwait(false);
                continue;
            }

            first = false;
            try
            {
                await stream.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or IOException or ObjectDisposedException)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                if (_stop.IsCancellationRequested) return;
                continue;
            }

            if (_connections.Count >= MaxClients)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            var connection = new Connection(stream);
            _connections[connection] = 0;
            _ = Task.Run(() => ServeAsync(connection));
        }
    }

    private async Task ServeAsync(Connection connection)
    {
        try
        {
            using (var helloTimeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
            {
                helloTimeout.CancelAfter(HelloTimeout);
                var first = await PipeFraming.ReadAsync(connection.Stream, helloTimeout.Token).ConfigureAwait(false);
                if (first?.Type != PipeMessage.Hello || first.DataAs<HelloData>() is not { } clientHello) return;
                if (!await connection.TrySendAsync(PipeMessage.WithData(PipeMessage.Hello, _hello.App, _hello), _stop.Token).ConfigureAwait(false)) return;
                if (!await connection.TrySendAsync(PipeMessage.WithData(PipeMessage.Capabilities, null, _capabilities), _stop.Token).ConfigureAwait(false)) return;
                connection.Ready = true;
                ClientConnected?.Invoke(clientHello);
            }

            var window = DateTime.UtcNow;
            int count = 0;
            while (!_stop.IsCancellationRequested)
            {
                var message = await PipeFraming.ReadAsync(connection.Stream, _stop.Token).ConfigureAwait(false);
                if (message is null) return;
                var now = DateTime.UtcNow;
                if (now - window >= TimeSpan.FromSeconds(1)) { window = now; count = 0; }
                if (++count > MaxMessagesPerSecond)
                {
                    _log?.Invoke("Pipe client sent too many messages; disconnected.");
                    return;
                }

                if (message.Type != PipeMessage.Command) continue; // unknown or one-way: ignored
                var reply = await RunCommandAsync(message).ConfigureAwait(false);
                if (!await connection.TrySendAsync(reply, _stop.Token).ConfigureAwait(false)) return;
            }
        }
        catch (Exception e) when (e is IOException or InvalidDataException or OperationCanceledException or ObjectDisposedException or JsonException)
        {
            // Broken, slow or misbehaving client: just drop it.
        }
        finally
        {
            Drop(connection);
        }
    }

    private async Task<PipeMessage> RunCommandAsync(PipeMessage command)
    {
        if (command.Name is null || !_commands.TryGetValue(command.Name, out var handler))
            return new PipeMessage { Type = PipeMessage.Error, Id = command.Id, Name = "unknown command" };
        try
        {
            var result = await handler(command.Data, _stop.Token).ConfigureAwait(false);
            return PipeMessage.WithData(PipeMessage.Response, command.Name, result, command.Id);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or JsonException or FormatException)
        {
            return new PipeMessage { Type = PipeMessage.Error, Id = command.Id, Name = "invalid request" };
        }
    }

    private void Drop(Connection connection)
    {
        if (_connections.TryRemove(connection, out _)) connection.Dispose();
    }

    private sealed class Connection(NamedPipeServerStream stream) : IDisposable
    {
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public NamedPipeServerStream Stream { get; } = stream;

        public volatile bool Ready;

        public async Task<bool> TrySendAsync(PipeMessage message, CancellationToken cancellationToken)
        {
            try
            {
                await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
            {
                return false;
            }

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(2)); // a client that stops reading must not block the app
                await PipeFraming.WriteAsync(Stream, message, timeout.Token).ConfigureAwait(false);
                return true;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or InvalidDataException)
            {
                return false;
            }
            finally
            {
                try { _writeLock.Release(); } catch (ObjectDisposedException) { }
            }
        }

        public void Dispose()
        {
            Stream.Dispose();
            _writeLock.Dispose();
        }
    }
}
