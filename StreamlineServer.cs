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
                    var version = BitConverter.ToUInt32(header, 4);
                    if (BitConverter.ToUInt32(header, 0) != 0x51524C53 ||
                        version is not (3 or 4) || BitConverter.ToUInt32(header, 12) != 0 ||
                        nameLength is 0 or > 1024 || flags > 1 || !double.IsFinite(time))
                    {
                        WriteHeader(stream, version is 3 or 4 ? version : 3, 1, type, null);
                        return;
                    }
                    var integration = new byte[12];
                    if (!await ReadExactly(stream, integration, cancellation)) return;
                    var stepSize = BitConverter.ToDouble(integration, 0);
                    var steps = BitConverter.ToUInt32(integration, 8);
                    // Version 4 adds the mesh the client holds: knownVertices, knownTriangles, meshId.
                    var extension = new byte[16];
                    if (version == 4 && !await ReadExactly(stream, extension, cancellation)) return;
                    var knownVertices = BitConverter.ToUInt32(extension, 0);
                    var knownTriangles = BitConverter.ToUInt32(extension, 4);
                    var meshId = BitConverter.ToUInt64(extension, 8);
                    var nameBytes = new byte[nameLength];
                    if (!await ReadExactly(stream, nameBytes, cancellation)) return;
                    var name = Utf8.GetString(nameBytes);
                    if (name.Contains('\0')) { WriteHeader(stream, version, 1, type, null); return; }
                    if (type == 4 && version == 4)
                    {
                        if (flags != 0 || time != 0 || stepSize != 0 || steps != 0 ||
                            knownVertices != 0 || knownTriangles != 0 || meshId != 0 ||
                            header.AsSpan(32, 24).IndexOfAnyExcept((byte)0) >= 0)
                        {
                            WriteHeader(stream, version, 1, type, null);
                            continue;
                        }
                        PreparedCollectionMesh[] collection;
                        try
                        {
                            collection = PrepareCollection(source.GetCollection(name));
                        }
                        catch (CollectionNotFoundException e)
                        {
                            Console.Error.WriteLine(e.Message);
                            WriteHeader(stream, version, 4, type, null);
                            continue;
                        }
                        catch (Exception e)
                        {
                            Console.Error.WriteLine($"Collection '{name}': {e}");
                            WriteHeader(stream, version, 3, type, null);
                            continue;
                        }
                        WriteHeader(stream, version, 0, type, null);
                        WriteCollection(stream, collection);
                        continue;
                    }
                    if (!double.IsFinite(stepSize) || stepSize == 0 || steps is 0 or > int.MaxValue)
                    {
                        WriteHeader(stream, version, 1, type, null);
                        continue;
                    }
                    var proposedSeed = new[] { BitConverter.ToDouble(header, 32), BitConverter.ToDouble(header, 40), BitConverter.ToDouble(header, 48) };
                    if (flags == 1 && !proposedSeed.All(double.IsFinite))
                    {
                        WriteHeader(stream, version, 1, type, null);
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
                    if (seed == null) { WriteHeader(stream, version, 1, type, null); continue; }
                    if (type is not (1 or 2 or 3) || (type == 3 && version == 3))
                    {
                        WriteHeader(stream, version, 2, type, null);
                        continue;
                    }
                    // A delta request without a mesh id cannot claim to hold any vertices; other requests hold none.
                    if (type == 3 ? meshId == 0 && (knownVertices != 0 || knownTriangles != 0)
                                  : meshId != 0 || knownVertices != 0 || knownTriangles != 0)
                    {
                        WriteHeader(stream, version, 1, type, null);
                        continue;
                    }
                    MeshResult result;
                    try
                    {
                        result = type switch
                        {
                            2 => new MeshResult(0, false, 0, 0, source.GetBounds(time, seed)),
                            1 => new MeshResult(0, false, 0, 0, source.GetMesh(name, time, seed, stepSize, (int)steps)),
                            _ => source.GetMeshDelta(name, time, seed, stepSize, (int)steps, meshId, knownVertices, knownTriangles),
                        };
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine($"Streamline '{name}': {e}");
                        WriteHeader(stream, version, 3, type, null);
                        continue;
                    }
                    WriteHeader(stream, version, 0, type, result);
                    if (type != 2)
                    {
                        stream.Write(MemoryMarshal.AsBytes(result.Mesh.Positions.Span));
                        stream.Write(MemoryMarshal.AsBytes(result.Mesh.Normals.Span));
                        stream.Write(MemoryMarshal.AsBytes(result.Mesh.Indices.Span));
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

    private sealed record PreparedCollectionMesh(byte[] Name, byte[] MaterialName, CollectionMesh Item);

    private static PreparedCollectionMesh[] PrepareCollection(CollectionMesh[] items)
    {
        if (items.Length is 0 or > 1024)
            throw new InvalidOperationException("A collection must contain 1 to 1024 meshes.");
        long vertices = 0, triangles = 0;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return items.Select(item =>
        {
            var name = Utf8.GetBytes(item.Name);
            var materialName = item.Material == null ? Array.Empty<byte>() : Utf8.GetBytes(item.Material.Name);
            if (name.Length is 0 or > 1024 || name.Contains((byte)0) ||
                materialName.Length > 1024 || materialName.Contains((byte)0) ||
                (item.Material != null && materialName.Length == 0) || !names.Add(item.Name))
                throw new InvalidOperationException("A collection contains an invalid or duplicate name.");
            if (item.Mesh.Indices.IsEmpty)
                throw new InvalidOperationException($"Collection mesh '{item.Name}' has no triangles.");
            vertices += item.Mesh.Positions.Length / 3;
            triangles += item.Mesh.Indices.Length / 3;
            if (vertices > 50_000_000 || triangles > 100_000_000)
                throw new InvalidOperationException("The collection exceeds the mesh size limit.");
            return new PreparedCollectionMesh(name, materialName, item);
        }).ToArray();
    }

    private static void WriteCollection(Stream stream, PreparedCollectionMesh[] items)
    {
        using var writer = new BinaryWriter(stream, Utf8, leaveOpen: true);
        writer.Write((uint)items.Length);
        foreach (var prepared in items)
        {
            var item = prepared.Item;
            writer.Write((uint)prepared.Name.Length);
            writer.Write((uint)prepared.MaterialName.Length);
            writer.Write((uint)(item.Mesh.Positions.Length / 3));
            writer.Write((uint)(item.Mesh.Indices.Length / 3));
            writer.Write(item.Material == null ? 0u : 1u);
            foreach (var value in item.Material?.Values ?? new float[6]) writer.Write(value);
            writer.Write(prepared.Name);
            writer.Write(prepared.MaterialName);
            stream.Write(MemoryMarshal.AsBytes(item.Mesh.Positions.Span));
            stream.Write(MemoryMarshal.AsBytes(item.Mesh.Normals.Span));
            stream.Write(MemoryMarshal.AsBytes(item.Mesh.Indices.Span));
        }
    }

    // Version 3 responses are 48 bytes; version 4 appends meshId, flags (bit 0 = replace), base counts and a reserved word.
    private static void WriteHeader(Stream stream, uint version, uint status, uint type, MeshResult? result)
    {
        Span<byte> header = stackalloc byte[version == 4 ? 72 : 48];
        header.Clear();
        BitConverter.TryWriteBytes(header[..4], 0x53524C53u);
        BitConverter.TryWriteBytes(header.Slice(4, 4), version);
        BitConverter.TryWriteBytes(header.Slice(8, 4), status);
        BitConverter.TryWriteBytes(header.Slice(12, 4), type);
        if (result != null)
        {
            var mesh = result.Mesh;
            if (type != 2)
            {
                BitConverter.TryWriteBytes(header.Slice(16, 4), (uint)(mesh.Positions.Length / 3));
                BitConverter.TryWriteBytes(header.Slice(20, 4), (uint)(mesh.Indices.Length / 3));
            }
            for (var i = 0; i < 3; i++)
            {
                BitConverter.TryWriteBytes(header.Slice(24 + i * 4, 4), mesh.Min[i]);
                BitConverter.TryWriteBytes(header.Slice(36 + i * 4, 4), mesh.Max[i]);
            }
            if (version == 4)
            {
                BitConverter.TryWriteBytes(header.Slice(48, 8), result.MeshId);
                BitConverter.TryWriteBytes(header.Slice(56, 4), result.Replace ? 1u : 0u);
                BitConverter.TryWriteBytes(header.Slice(60, 4), result.BaseVertexCount);
                BitConverter.TryWriteBytes(header.Slice(64, 4), result.BaseTriangleCount);
            }
        }
        stream.Write(header);
    }
}
