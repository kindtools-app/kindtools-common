using System.IO.Pipes;
using System.Text.Json;
using Kindtools.Common.Interop;

namespace Kindtools.Common.Tests;

public class PipeFramingTests
{
    [Fact]
    public async Task Round_trips_a_message()
    {
        using var buffer = new MemoryStream();
        var sent = PipeMessage.WithData(PipeMessage.Command, "status.get", new { a = 1 }, 7);
        await PipeFraming.WriteAsync(buffer, sent, default);
        buffer.Position = 0;
        var read = await PipeFraming.ReadAsync(buffer, default);
        Assert.NotNull(read);
        Assert.Equal(PipeMessage.Command, read.Type);
        Assert.Equal(7, read.Id);
        Assert.Equal(1, read.Data!.Value.GetProperty("a").GetInt32());
        Assert.Null(await PipeFraming.ReadAsync(buffer, default)); // end of stream
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(PipeFraming.MaxMessageBytes + 1)]
    public async Task Rejects_bad_lengths(int length)
    {
        using var buffer = new MemoryStream(BitConverter.GetBytes(length));
        await Assert.ThrowsAsync<InvalidDataException>(() => PipeFraming.ReadAsync(buffer, default));
    }

    [Fact]
    public async Task Rejects_truncated_and_junk_frames()
    {
        using var truncated = new MemoryStream([.. BitConverter.GetBytes(10), (byte)'{']);
        await Assert.ThrowsAsync<InvalidDataException>(() => PipeFraming.ReadAsync(truncated, default));

        var junk = "not json"u8.ToArray();
        using var notJson = new MemoryStream([.. BitConverter.GetBytes(junk.Length), .. junk]);
        await Assert.ThrowsAsync<InvalidDataException>(() => PipeFraming.ReadAsync(notJson, default));

        var noType = "{\"id\":1}"u8.ToArray();
        using var typeless = new MemoryStream([.. BitConverter.GetBytes(noType.Length), .. noType]);
        await Assert.ThrowsAsync<InvalidDataException>(() => PipeFraming.ReadAsync(typeless, default));
    }

    [Fact]
    public async Task Refuses_to_write_oversized_messages()
    {
        using var buffer = new MemoryStream();
        var big = PipeMessage.WithData(PipeMessage.Event, "x", new string('a', PipeFraming.MaxMessageBytes));
        await Assert.ThrowsAsync<InvalidDataException>(() => PipeFraming.WriteAsync(buffer, big, default));
    }

    [Fact]
    public void Pipe_names_include_version_and_session() =>
        Assert.Equal("Kindtools.VolumeLeveler.v1.3", LevelerPipe.PipeName(3));
}

public sealed class PipeServerTests : IAsyncLifetime
{
    private static readonly HelloData Me = new("Test", "1.0.0", PipeFraming.ProtocolVersion);
    private readonly string _name = "kt-test-" + Guid.NewGuid().ToString("N")[..12];
    private PipeServer _server = null!;

    public Task InitializeAsync()
    {
        var commands = new Dictionary<string, PipeCommandHandler>
        {
            [LevelerPipe.GetStatus] = (_, _) => Task.FromResult<object?>(
                new LevelerStatus(true, "Speakers", [new LevelerApp("spotify.exe", "Spotify", true, true, false, false, 0.8, -3)])),
            ["echo"] = (data, _) => Task.FromResult<object?>(data),
            ["fail"] = (_, _) => throw new InvalidOperationException("secret detail"),
        };
        _server = new PipeServer(_name, new HelloData(LevelerPipe.App, "1.0.1", 1), commands, [LevelerPipe.StatusChanged]);
        _server.Start();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private Task<PipeClient?> Connect() => PipeClient.TryConnectAsync(_name, Me, TimeSpan.FromSeconds(5));

    [Fact]
    public async Task Hello_capabilities_and_a_command()
    {
        await using var client = await Connect();
        Assert.NotNull(client);
        Assert.Equal(LevelerPipe.App, client.Server.App);
        Assert.Contains(LevelerPipe.GetStatus, client.Capabilities.Commands);
        Assert.Contains(LevelerPipe.StatusChanged, client.Capabilities.Events);

        var data = await client.SendCommandAsync(LevelerPipe.GetStatus);
        var status = data!.Value.Deserialize<LevelerStatus>(PipeJson.Options)!;
        Assert.True(status.LevelingEnabled);
        Assert.Equal("Spotify", Assert.Single(status.Apps).Name);
        Assert.Equal(-3, status.Apps[0].GainDb);
    }

    [Fact]
    public async Task Unknown_commands_and_handler_errors_answer_with_a_plain_error()
    {
        await using var client = await Connect();
        var unknown = await Assert.ThrowsAsync<IOException>(() => client!.SendCommandAsync("volume.set"));
        Assert.Contains("unknown command", unknown.Message, StringComparison.Ordinal);
        var failed = await Assert.ThrowsAsync<IOException>(() => client!.SendCommandAsync("fail"));
        Assert.DoesNotContain("secret", failed.Message, StringComparison.Ordinal);
        Assert.NotNull(await client!.SendCommandAsync("echo", new { ok = true })); // still connected
    }

    [Fact]
    public async Task Events_reach_clients()
    {
        await using var client = await Connect();
        var got = new TaskCompletionSource<PipeMessage>();
        client!.EventReceived += m => got.TrySetResult(m);
        await WaitFor(() => _server.ClientCount == 1);
        await _server.BroadcastAsync(LevelerPipe.StatusChanged, new LevelerStatus(false, null, []));
        var message = await got.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LevelerPipe.StatusChanged, message.Name);
        Assert.False(message.DataAs<LevelerStatus>()!.LevelingEnabled);
    }

    [Fact]
    public async Task A_client_that_never_says_hello_gets_nothing()
    {
        await using var raw = new NamedPipeClientStream(".", _name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await raw.ConnectAsync(5000);
        await PipeFraming.WriteAsync(raw, new PipeMessage { Type = PipeMessage.Command, Name = LevelerPipe.GetStatus, Id = 1 }, default);
        // The server drops it instead of answering.
        Assert.Null(await PipeFraming.ReadAsync(raw, new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token));
    }

    [Fact]
    public async Task A_flooding_client_is_disconnected()
    {
        await using var client = await Connect();
        var gone = new TaskCompletionSource();
        client!.Disconnected += () => gone.TrySetResult();
        var sends = Enumerable.Range(0, PipeServer.MaxMessagesPerSecond * 2)
            .Select(_ => client.SendCommandAsync("echo").ContinueWith(_ => { }, TaskScheduler.Default));
        await Task.WhenAll(sends);
        await gone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task No_more_than_max_clients()
    {
        var clients = new List<PipeClient>();
        try
        {
            for (int i = 0; i < PipeServer.MaxClients; i++) clients.Add((await Connect())!);
            Assert.All(clients, Assert.NotNull);
            Assert.Null(await PipeClient.TryConnectAsync(_name, Me, TimeSpan.FromSeconds(2)));
        }
        finally
        {
            foreach (var c in clients) await c.DisposeAsync();
        }
    }

    [Fact]
    public async Task Missing_server_returns_null_quickly() =>
        Assert.Null(await PipeClient.TryConnectAsync(_name + "-none", Me, TimeSpan.FromMilliseconds(300)));

    private static async Task WaitFor(Func<bool> condition)
    {
        for (int i = 0; i < 100 && !condition(); i++) await Task.Delay(20);
        Assert.True(condition());
    }
}

public class LevelerStatusSanitizerTests
{
    [Fact]
    public void Cleans_names_and_clamps_values()
    {
        var raw = new LevelerStatus(true, "Spe\u202Eakers\n", [
            new LevelerApp(@"C:\x\evil.exe", "\u202Egnp.exe" + new string('a', 200), true, true, false, false, 7, -999),
            new LevelerApp("", "no key", true, true, false, false, 0.5, 0),
            new LevelerApp(@"C:\x\quiet.exe", "\u0007", true, true, false, false, double.NaN, 99),
        ]);
        var clean = LevelerStatusSanitizer.Sanitize(raw);
        Assert.Equal("Speakers", clean.Device);
        Assert.Equal(2, clean.Apps.Count);
        Assert.StartsWith("gnp.exe", clean.Apps[0].Name, StringComparison.Ordinal);
        Assert.Equal(LevelerStatusSanitizer.MaxText, clean.Apps[0].Name.Length);
        Assert.Equal(1, clean.Apps[0].Volume);
        Assert.Equal(-60, clean.Apps[0].GainDb);
        Assert.Equal("quiet", clean.Apps[1].Name);
        Assert.Equal(0, clean.Apps[1].Volume);
        Assert.Equal(40, clean.Apps[1].GainDb);
    }

    [Fact]
    public void Caps_the_number_of_apps()
    {
        var many = Enumerable.Range(0, 500).Select(i => new LevelerApp($"k{i}", "n", true, true, false, false, 1, 0)).ToList();
        Assert.Equal(LevelerStatusSanitizer.MaxApps, LevelerStatusSanitizer.Sanitize(new LevelerStatus(true, null, many)).Apps.Count);
    }
}

public class LevelerLinkTests
{
    [Fact]
    public async Task Follows_the_leveler_coming_and_going()
    {
        string name = "kt-link-" + Guid.NewGuid().ToString("N")[..12];
        var hello = new HelloData("QuickPair", "1.6.0", PipeFraming.ProtocolVersion);
        var updates = new System.Collections.Concurrent.BlockingCollection<LevelerStatus?>();
        await using var link = new LevelerLink(
            ct => PipeClient.TryConnectAsync(name, hello, TimeSpan.FromMilliseconds(500), cancellationToken: ct),
            TimeSpan.FromMilliseconds(100));
        link.StatusChanged += updates.Add;
        link.Start();

        int shown = 0;
        Assert.False(await link.TrySendAsync(LevelerPipe.ShowWindow)); // not connected yet
        var status = new LevelerStatus(true, "Speakers", [new LevelerApp("a.exe", "A‮", true, true, false, false, 0.5, -2)]);
        var server = new PipeServer(name, new HelloData(LevelerPipe.App, "1.0.1", 1),
            new Dictionary<string, PipeCommandHandler>
            {
                [LevelerPipe.GetStatus] = (_, _) => Task.FromResult<object?>(status),
                [LevelerPipe.ShowWindow] = (_, _) => { shown++; return Task.FromResult<object?>(null); },
            },
            [LevelerPipe.StatusChanged]);
        server.Start();

        var first = Next(updates);
        Assert.Equal("A", first!.Apps[0].Name); // sanitized

        for (int i = 0; i < 100 && server.ClientCount == 0; i++) await Task.Delay(20);
        await server.BroadcastAsync(LevelerPipe.StatusChanged, status with { LevelingEnabled = false });
        Assert.False(Next(updates)!.LevelingEnabled);
        Assert.True(await link.TrySendAsync(LevelerPipe.ShowWindow));
        Assert.Equal(1, shown);
        Assert.False(await link.TrySendAsync("volume.set")); // not offered

        await server.DisposeAsync();
        Assert.Null(Next(updates));
        Assert.Null(link.Status);
    }

    private static LevelerStatus? Next(System.Collections.Concurrent.BlockingCollection<LevelerStatus?> updates)
    {
        Assert.True(updates.TryTake(out var item, TimeSpan.FromSeconds(10)));
        return item;
    }
}
