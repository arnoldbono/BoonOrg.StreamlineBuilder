using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace BoonOrg.StreamlineBuilder;

internal sealed class StreamlineServer(BoonGeometrySource source, int port)
{
    private readonly Dictionary<string, double[]> _seeds = new(StringComparer.Ordinal);
    private readonly object _seedLock = new();
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public async Task RunAsync(CancellationToken cancellation)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Console.WriteLine($"Listening on 127.0.0.1:{port}");
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cancellation);
                _ = HandleClient(client, cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally { listener.Stop(); }
    }

    private async Task HandleClient(TcpClient client, CancellationToken cancellation)
    {
        using (client)
        {
            try
            {
                using var stream = client.GetStream();
                var header = new byte[56];
                while (await ReadExactly(stream, header, cancellation))
                {
                    var type = BitConverter.ToUInt32(header, 8);
                    var nameLength = BitConverter.ToUInt32(header, 24);
                    var flags = BitConverter.ToUInt32(header, 28);
                    var time = BitConverter.ToDouble(header, 16);
                    if (BitConverter.ToUInt32(header, 0) != 0x51524C53 ||
                        BitConverter.ToUInt32(header, 4) != 3 || BitConverter.ToUInt32(header, 12) != 0 ||
                        nameLength is 0 or > 1024 || flags > 1 || !double.IsFinite(time))
                    {
                        WriteHeader(stream, 1, type, null);
                        return;
                    }
                    var integration = new byte[12];
                    if (!await ReadExactly(stream, integration, cancellation)) return;
                    var stepSize = BitConverter.ToDouble(integration, 0);
                    var steps = BitConverter.ToUInt32(integration, 8);
                    var nameBytes = new byte[nameLength];
                    if (!await ReadExactly(stream, nameBytes, cancellation)) return;
                    if (!double.IsFinite(stepSize) || stepSize == 0 || steps is 0 or > int.MaxValue)
                    {
                        WriteHeader(stream, 1, type, null);
                        continue;
                    }
                    var name = Utf8.GetString(nameBytes);
                    if (name.Contains('\0')) { WriteHeader(stream, 1, type, null); return; }
                    var proposedSeed = new[] { BitConverter.ToDouble(header, 32), BitConverter.ToDouble(header, 40), BitConverter.ToDouble(header, 48) };
                    if (flags == 1 && !proposedSeed.All(double.IsFinite))
                    {
                        WriteHeader(stream, 1, type, null);
                        continue;
                    }
                    double[]? seed;
                    lock (_seedLock)
                    {
                        if (!_seeds.TryGetValue(name, out seed) && flags == 1)
                        {
                            seed = proposedSeed;
                            _seeds.Add(name, seed);
                        }
                    }
                    if (seed == null) { WriteHeader(stream, 1, type, null); continue; }
                    if (type is not (1 or 2)) { WriteHeader(stream, 2, type, null); continue; }
                    MeshData mesh;
                    try
                    {
                        mesh = type == 2
                            ? source.GetBounds(time, seed)
                            : source.GetMesh(name, time, seed, stepSize, (int)steps);
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine($"Streamline '{name}': {e}");
                        WriteHeader(stream, 3, type, null);
                        continue;
                    }
                    WriteHeader(stream, 0, type, mesh);
                    if (type == 1)
                    {
                        stream.Write(MemoryMarshal.AsBytes(mesh.Positions.AsSpan()));
                        stream.Write(MemoryMarshal.AsBytes(mesh.Normals.AsSpan()));
                        stream.Write(MemoryMarshal.AsBytes(mesh.Indices.AsSpan()));
                    }
                }
            }
            catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or DecoderFallbackException)
            {
                if (!cancellation.IsCancellationRequested) Console.Error.WriteLine($"Client disconnected: {e.Message}");
            }
        }
    }

    private static async Task<bool> ReadExactly(Stream stream, byte[] buffer, CancellationToken cancellation)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), cancellation);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private static void WriteHeader(Stream stream, uint status, uint type, MeshData? mesh)
    {
        Span<byte> header = stackalloc byte[48];
        header.Clear();
        BitConverter.TryWriteBytes(header[..4], 0x53524C53u);
        BitConverter.TryWriteBytes(header.Slice(4, 4), 3u);
        BitConverter.TryWriteBytes(header.Slice(8, 4), status);
        BitConverter.TryWriteBytes(header.Slice(12, 4), type);
        if (mesh != null)
        {
            if (type == 1)
            {
                BitConverter.TryWriteBytes(header.Slice(16, 4), (uint)(mesh.Positions.Length / 3));
                BitConverter.TryWriteBytes(header.Slice(20, 4), (uint)(mesh.Indices.Length / 3));
            }
            for (var i = 0; i < 3; i++)
            {
                BitConverter.TryWriteBytes(header.Slice(24 + i * 4, 4), mesh.Min[i]);
                BitConverter.TryWriteBytes(header.Slice(36 + i * 4, 4), mesh.Max[i]);
            }
        }
        stream.Write(header);
    }
}
