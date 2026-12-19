using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using BlenderWorkDistribution;

internal static class RealRenderSmoke
{
    public static async Task RunAsync(string[] args)
    {
        if (args.Length != 5)
            throw new ArgumentException("Expected: <worker.dll> <builder.dll> <blender> <scene.blend> <field.i>.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var root = Path.Combine(Path.GetTempPath(), "streamline-real-render-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var serverPort = FreePort();
        int builderPort;
        do { builderPort = FreePort(); } while (builderPort == serverPort);
        var server = new RenderServer(serverPort);
        Process? worker = null;
        try
        {
            server.Log += message => Console.WriteLine(message);
            server.Start();

            var info = new ProcessStartInfo("dotnet") { UseShellExecute = false };
            foreach (var argument in new[]
            {
                args[0], "--server", "127.0.0.1", "--port", serverPort.ToString(),
                "--builder", args[1], "--blender", args[2], "--builder-port", builderPort.ToString(),
                "--name", "render-smoke"
            })
                info.ArgumentList.Add(argument);
            worker = Process.Start(info) ?? throw new InvalidOperationException("Could not start worker.");
            await WaitUntilAsync(() => server.Workers.Length == 1, worker, timeout.Token);
            server.StartJob(args[3], args[4], root, 1);
            await WaitUntilAsync(() => server.JobStatus.StartsWith("24 / 24 ", StringComparison.Ordinal), worker, timeout.Token);
            var directory = Directory.GetDirectories(root, "render-*").Single();
            var frames = Directory.GetFiles(directory, "frame-*.exr");
            if (frames.Length != 24) throw new InvalidDataException($"Expected 24 frames, got {frames.Length}.");
            foreach (var frame in frames) CheckExr(frame);
            Console.WriteLine("Real render passed: 24 3840x2160 half-float OpenEXR frames.");
        }
        finally
        {
            server.Dispose();
            if (worker is not null)
            {
                try
                {
                    if (!worker.HasExited)
                    {
                        using var exitTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        try { await worker.WaitForExitAsync(exitTimeout.Token); }
                        catch (OperationCanceledException) { worker.Kill(entireProcessTree: true); await worker.WaitForExitAsync(); }
                    }
                }
                finally { worker.Dispose(); }
            }
            Directory.Delete(root, true);
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, Process worker, CancellationToken token)
    {
        while (!condition())
        {
            if (worker.HasExited) throw new InvalidOperationException($"Worker exited with code {worker.ExitCode}.");
            await Task.Delay(100, token);
        }
    }

    private static void CheckExr(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path), Encoding.UTF8);
        if (reader.ReadUInt32() != 20000630) throw new InvalidDataException("Invalid OpenEXR magic.");
        reader.ReadUInt32();
        bool dimensions = false, half = false;
        while (true)
        {
            var name = ReadName(reader);
            if (name.Length == 0) break;
            var type = ReadName(reader);
            var size = reader.ReadInt32();
            if (size < 0 || size > 1_000_000) throw new InvalidDataException("Invalid OpenEXR header.");
            var end = reader.BaseStream.Position + size;
            if (name == "dataWindow" && type == "box2i" && size == 16)
            {
                var minX = reader.ReadInt32();
                var minY = reader.ReadInt32();
                var maxX = reader.ReadInt32();
                var maxY = reader.ReadInt32();
                dimensions = maxX - minX + 1 == 3840 && maxY - minY + 1 == 2160;
            }
            if (name == "channels" && type == "chlist")
            {
                var count = 0;
                var allHalf = true;
                while (reader.BaseStream.Position < end)
                {
                    if (ReadName(reader).Length == 0) break;
                    allHalf &= reader.ReadInt32() == 1;
                    reader.BaseStream.Position += 12;
                    count++;
                }
                half = count >= 3 && allHalf;
            }
            reader.BaseStream.Position = end;
        }
        if (!dimensions || !half) throw new InvalidDataException($"Incorrect 4K half-float OpenEXR: {path}");
    }

    private static string ReadName(BinaryReader reader)
    {
        var bytes = new List<byte>();
        byte value;
        while ((value = reader.ReadByte()) != 0)
        {
            if (bytes.Count == 255) throw new InvalidDataException("OpenEXR header name is too long.");
            bytes.Add(value);
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}
