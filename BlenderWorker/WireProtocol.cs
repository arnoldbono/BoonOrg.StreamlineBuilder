using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlenderWorker;

public sealed record WireMessage
{
    public string Type { get; init; } = "";
    public string? Name { get; init; }
    public string? JobId { get; init; }
    public int StartFrame { get; init; }
    public int EndFrame { get; init; }
    public long SceneBytes { get; init; }
    public long ScriptBytes { get; init; }
    public int Frame { get; init; }
    public long Size { get; init; }
    public string? Message { get; init; }
}

public static class WireProtocol
{
    public const int MaxMessageBytes = 65536;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
    };

    public static async Task<T> ReadMessageAsync<T>(Stream stream, CancellationToken cancellationToken)
    {
        byte[] prefix = new byte[4];
        await stream.ReadExactlyAsync(prefix, cancellationToken);
        int length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length is <= 0 or > MaxMessageBytes)
            throw new InvalidDataException($"Invalid message length: {length}.");
        byte[] payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        try
        {
            return JsonSerializer.Deserialize<T>(payload, Options)
                ?? throw new InvalidDataException("JSON message cannot be null.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Invalid JSON message.", error);
        }
    }

    public static async Task WriteMessageAsync<T>(Stream stream, T message, CancellationToken cancellationToken)
    {
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(message, Options);
        if (payload.Length is <= 0 or > MaxMessageBytes)
            throw new InvalidDataException($"Invalid message length: {payload.Length}.");
        byte[] prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, payload.Length);
        await stream.WriteAsync(prefix, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
    }

    public static async Task CopyExactlyAsync(Stream source, Stream destination, long length, CancellationToken cancellationToken)
    {
        if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            while (length > 0)
            {
                int count = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(length, buffer.Length)), cancellationToken);
                if (count == 0) throw new EndOfStreamException("Unexpected end of raw payload.");
                await destination.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                length -= count;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
