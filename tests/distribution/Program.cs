using System.Net;
using System.Net.Sockets;
using System.Text;
using BlenderWorker;
using BlenderWorkDistribution;

if (args.Length != 0)
{
    await RealRenderSmoke.RunAsync(args);
    return;
}

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = timeout.Token;
var root = Path.Combine(Path.GetTempPath(), "streamline-distribution-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var scene = Path.Combine(root, "scene.blend");
    var script = Path.Combine(root, "field.i");
    await File.WriteAllTextAsync(scene, "scene bytes", token);
    await File.WriteAllTextAsync(script, "script bytes", token);

    var reservation = new TcpListener(IPAddress.Loopback, 0);
    reservation.Start();
    var port = ((IPEndPoint)reservation.LocalEndpoint).Port;
    reservation.Stop();
    using var server = new RenderServer(port);
    server.Log += Console.WriteLine;
    server.Start();

    try
    {
        server.StartJob(scene, script, root, 0);
        throw new Exception("FAIL: zero duration was accepted");
    }
    catch (ArgumentOutOfRangeException) { }
    foreach (var invalid in new[] { -1d, double.NaN, double.PositiveInfinity, (double)float.MaxValue * 2 })
    {
        try
        {
            server.StartJob(scene, script, root, 1, startTimeSeconds: invalid);
            throw new Exception("FAIL: invalid start time was accepted");
        }
        catch (InvalidDataException) { }
    }

    using var first = new TcpClient();
    using var second = new TcpClient();
    await first.ConnectAsync(IPAddress.Loopback, port, token);
    await second.ConnectAsync(IPAddress.Loopback, port, token);
    await WireProtocol.WriteMessageAsync(first.GetStream(), new WireMessage { Type = "hello", Name = "first" }, token);
    await WireProtocol.WriteMessageAsync(second.GetStream(), new WireMessage { Type = "hello", Name = "second" }, token);
    await WaitUntilAsync(() => server.Workers.Length == 2, token);
    server.StartJob(scene, script, root, 1);

    var batch1 = await ReadJobAsync(first.GetStream(), token);
    var batch2 = await ReadJobAsync(second.GetStream(), token);
    Check(batch1.GetRenderSettings() == RenderSettings.Default && batch2.GetRenderSettings() == RenderSettings.Default,
        "default job sends 4K HDR settings");
    Check(batch1.StartTimeSeconds == 0 && batch2.StartTimeSeconds == 0, "default start time is zero");
    var starts = new[] { batch1.StartFrame, batch2.StartFrame }.Order().ToArray();
    Check(starts.SequenceEqual([1, 11]), "first two workers receive distinct consecutive 10-frame batches");
    Check(batch1.EndFrame - batch1.StartFrame == 9 && batch2.EndFrame - batch2.StartFrame == 9, "first batches contain 10 frames");
    Check(server.Workers.All(w => w.Status.StartsWith("Frames ")), "active frames are displayed");

    await SendFrameAsync(first.GetStream(), batch1.StartFrame, token);
    first.Close();
    await FinishAsync(second.GetStream(), batch2, token);

    var other1 = await ReadJobAsync(second.GetStream(), token);
    await FinishAsync(second.GetStream(), other1, token);
    var other2 = await ReadJobAsync(second.GetStream(), token);
    await FinishAsync(second.GetStream(), other2, token);
    Check(new[] { other1.StartFrame, other2.StartFrame }.Contains(batch1.StartFrame), "disconnected worker's batch is retried");
    Check(new[] { other1, other2 }.Any(b => b.StartFrame == 21 && b.EndFrame == 24), "last batch contains remaining four frames");
    await WaitUntilAsync(() => server.JobStatus.StartsWith("24 / 24 "), token);
    var directory = Directory.GetDirectories(root, "render-*").Single();
    for (var frame = 1; frame <= 24; frame++)
    {
        var contents = await File.ReadAllTextAsync(Path.Combine(directory, $"frame-{frame:D8}.exr"), token);
        Check(contents == $"frame {frame}", $"frame {frame} saved correctly");
    }

    var settingsToTest = new[]
    {
        new RenderSettings(1920, 1080, false),
        new RenderSettings(1920, 1080, true),
        new RenderSettings(3840, 2160, false)
    };
    server.StartJob(scene, script, root, 1, settingsToTest[0], 55.25);
    await WaitUntilAsync(() => server.Workers.Length == 0, token);
    using var settingsOnly = new TcpClient();
    await settingsOnly.ConnectAsync(IPAddress.Loopback, port, token);
    await WireProtocol.WriteMessageAsync(settingsOnly.GetStream(),
        new WireMessage { Type = "hello", Name = "settings-only", SupportsRenderSettings = true }, token);
    Check(await settingsOnly.GetStream().ReadAsync(new byte[1], token) == 0,
        "worker without start-time support is disconnected");
    await WaitUntilAsync(() => server.Workers.Length == 0, token);
    using var updated = new TcpClient();
    await updated.ConnectAsync(IPAddress.Loopback, port, token);
    await WireProtocol.WriteMessageAsync(updated.GetStream(),
        new WireMessage { Type = "hello", Name = "updated", SupportsRenderSettings = true, SupportsStartTime = true }, token);
    await WaitUntilAsync(() => server.Workers.Length == 1, token);
    for (var i = 0; i < settingsToTest.Length; i++)
    {
        var settings = settingsToTest[i];
        if (i > 0) server.StartJob(scene, script, root, 1, settings);
        for (var batchNumber = 0; batchNumber < 3; batchNumber++)
        {
            var batch = await ReadJobAsync(updated.GetStream(), token);
            Check(batch.GetRenderSettings() == settings, "selected settings transferred with every batch");
            Check(batch.StartTimeSeconds == (i == 0 ? 55.25 : 0), "start time transferred with every batch");
            await FinishAsync(updated.GetStream(), batch, token);
        }
        await WaitUntilAsync(() => server.JobStatus.StartsWith("24 / 24 "), token);
        var currentDirectory = server.JobStatus["24 / 24 frames saved to ".Length..];
        for (var frame = 1; frame <= 24; frame++)
        {
            var contents = await File.ReadAllTextAsync(Path.Combine(currentDirectory, $"frame-{frame:D8}.{settings.Extension}"), token);
            Check(contents == $"frame {frame}", "selected output extension and frame contents");
        }
    }
    Console.WriteLine("Distribution tests passed.");
}
finally
{
    Directory.Delete(root, true);
}

static async Task<WireMessage> ReadJobAsync(Stream stream, CancellationToken token)
{
    var job = await WireProtocol.ReadMessageAsync<WireMessage>(stream, token);
    Check(job.Type == "job", "job message received");
    using var scene = new MemoryStream();
    using var script = new MemoryStream();
    await WireProtocol.CopyExactlyAsync(stream, scene, job.SceneBytes, token);
    await WireProtocol.CopyExactlyAsync(stream, script, job.ScriptBytes, token);
    Check(Encoding.UTF8.GetString(scene.ToArray()) == "scene bytes", "scene transferred");
    Check(Encoding.UTF8.GetString(script.ToArray()) == "script bytes", "script transferred");
    return job;
}

static async Task SendFrameAsync(Stream stream, int frame, CancellationToken token)
{
    var bytes = Encoding.UTF8.GetBytes($"frame {frame}");
    await WireProtocol.WriteMessageAsync(stream, new WireMessage { Type = "frame", Frame = frame, Size = bytes.Length }, token);
    await stream.WriteAsync(bytes, token);
}

static async Task FinishAsync(Stream stream, WireMessage job, CancellationToken token)
{
    for (var frame = job.StartFrame; frame <= job.EndFrame; frame++)
        await SendFrameAsync(stream, frame, token);
    await WireProtocol.WriteMessageAsync(stream, new WireMessage { Type = "done" }, token);
}

static async Task WaitUntilAsync(Func<bool> condition, CancellationToken token)
{
    while (!condition()) await Task.Delay(20, token);
}

static void Check(bool condition, string message)
{
    if (!condition) throw new Exception("FAIL: " + message);
}
