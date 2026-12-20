using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlenderWorker;

public sealed record WireMessage
{
    public string Type { get; init; } = "";
    public string? Name { get; init; }
    public bool SupportsRenderSettings { get; init; }
    public bool SupportsStartTime { get; init; }
    public string? JobId { get; init; }
    public int StartFrame { get; init; }
    public int EndFrame { get; init; }
    public double StartTimeSeconds { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public bool? Hdr { get; init; }
    public long SceneBytes { get; init; }
    public long ScriptBytes { get; init; }
    public int Frame { get; init; }
    public long Size { get; init; }
    public string? Message { get; init; }

    public RenderSettings GetRenderSettings()
    {
        if (Width is null && Height is null && Hdr is null) return RenderSettings.Default;
        if (Width is null || Height is null || Hdr is null)
            throw new InvalidDataException("Render settings must include width, height and HDR.");
        var settings = new RenderSettings(Width.Value, Height.Value, Hdr.Value);
        settings.Validate();
        return settings;
    }
}

public sealed record RenderSettings(int Width, int Height, bool Hdr)
{
    public static RenderSettings Default { get; } = new(3840, 2160, true);
    public string Extension => Hdr ? "exr" : "png";

    public void Validate()
    {
        if ((Width, Height) is not ((1920, 1080) or (3840, 2160)))
            throw new InvalidDataException("Resolution must be 1920x1080 or 3840x2160.");
    }
}

public static class WireProtocol
{
    public const int MaxMessageBytes = 65536;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
    };

    public static void ValidateStartTime(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0 || seconds > float.MaxValue)
            throw new InvalidDataException("Start time must be a non-negative finite number within Blender's float range.");
    }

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
