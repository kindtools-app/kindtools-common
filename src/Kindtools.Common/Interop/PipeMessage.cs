using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kindtools.Common.Interop;

/// <summary>
/// One message of the Kindtools app-to-app protocol (v1). Types: <c>hello</c> (who I am), <c>capabilities</c> (what I
/// can do), <c>command</c> (do X / give me Y; answered by <c>response</c> or <c>error</c> with the same id) and
/// <c>event</c> (Y changed). Unknown types, commands and fields are ignored, so older and newer apps get along.
/// </summary>
public sealed record PipeMessage
{
    public const string Hello = "hello";
    public const string Capabilities = "capabilities";
    public const string Command = "command";
    public const string Response = "response";
    public const string Error = "error";
    public const string Event = "event";

    [JsonPropertyName("type")]
    public string Type { get; init; } = "";

    /// <summary>Pairs a command with its response or error; 0 for messages that need no answer.</summary>
    [JsonPropertyName("id")]
    public int Id { get; init; }

    /// <summary>Command or event name ("status.get", "status.changed"), app name in a hello, error text in an error.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    [JsonPropertyName("data")]
    public JsonElement? Data { get; init; }

    public static PipeMessage WithData<T>(string type, string? name, T data, int id = 0) =>
        new() { Type = type, Name = name, Id = id, Data = JsonSerializer.SerializeToElement(data, PipeJson.Options) };

    public T? DataAs<T>() => Data is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } d ? d.Deserialize<T>(PipeJson.Options) : default;
}

/// <summary>Sent by both sides first.</summary>
/// <param name="App">E.g. "QuickPair", "VolumeLeveler".</param>
/// <param name="Version">App version, "1.0.1".</param>
/// <param name="Protocol">Highest protocol version the app speaks.</param>
public sealed record HelloData(string App, string Version, int Protocol);

/// <summary>What a server offers: command and event names.</summary>
public sealed record CapabilitiesData(IReadOnlyList<string> Commands, IReadOnlyList<string> Events);

public static class PipeJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 16,
    };
}

/// <summary>
/// Framing: 4-byte little-endian length, then that many bytes of UTF-8 JSON. Messages are capped at
/// <see cref="MaxMessageBytes"/>; a bigger or malformed frame ends the connection.
/// </summary>
public static class PipeFraming
{
    public const int ProtocolVersion = 1;
    public const int MaxMessageBytes = 64 * 1024;

    public static async Task WriteAsync(Stream stream, PipeMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message, PipeJson.Options);
        if (body.Length > MaxMessageBytes) throw new InvalidDataException($"Message too large ({body.Length} bytes).");
        byte[] frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        await stream.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The next message, or null when the other side closed the connection.</summary>
    /// <exception cref="InvalidDataException">Oversized, truncated or non-JSON frame.</exception>
    public static async Task<PipeMessage?> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        byte[] header = new byte[4];
        if (!await ReadExactlyOrEndAsync(stream, header, cancellationToken).ConfigureAwait(false)) return null;
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxMessageBytes) throw new InvalidDataException($"Bad frame length {length}.");
        byte[] body = new byte[length];
        if (!await ReadExactlyOrEndAsync(stream, body, cancellationToken).ConfigureAwait(false)) throw new InvalidDataException("Truncated frame.");
        try
        {
            var message = JsonSerializer.Deserialize<PipeMessage>(body, PipeJson.Options);
            if (message is null || string.IsNullOrEmpty(message.Type)) throw new InvalidDataException("Message without a type.");
            return message;
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("Not a JSON message.", e);
        }
    }

    private static async Task<bool> ReadExactlyOrEndAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read), cancellationToken).ConfigureAwait(false);
            if (n == 0)
            {
                if (read == 0) return false;
                throw new InvalidDataException("Truncated frame.");
            }

            read += n;
        }

        return true;
    }
}
