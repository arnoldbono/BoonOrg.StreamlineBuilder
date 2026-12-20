using System.Net;
using System.Net.Sockets;
using BlenderWorker;

namespace BlenderWorkDistribution;

internal sealed class RenderServer : IDisposable
{
    private const int BatchSize = 10;
    private const long MaxFileSize = 16L * 1024 * 1024 * 1024;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();
    private readonly Dictionary<Guid, Worker> workers = new();
    private RenderJob? job;

    public event Action? Changed;
    public event Action<string>? Log;

    public RenderServer(int port) => listener = new TcpListener(IPAddress.Any, port);

    public void Start()
    {
        listener.Start();
        _ = AcceptAsync(stopping.Token);
        Log?.Invoke($"Listening on TCP port {((IPEndPoint)listener.LocalEndpoint).Port}.");
    }

    public (string Name, string Status)[] Workers
    {
        get { lock (gate) return workers.Values.Select(w => (w.Name, w.Status)).ToArray(); }
    }

    public string JobStatus
    {
        get
        {
            lock (gate)
            {
                if (job is null) return "No render started.";
                return $"{job.CompletedFrames} / {job.TotalFrames} frames saved to {job.OutputDirectory}";
            }
        }
    }

    public void StartJob(string scenePath, string scriptPath, string outputRoot, int seconds, RenderSettings? settings = null,
        double startTimeSeconds = 0)
    {
        settings ??= RenderSettings.Default;
        settings.Validate();
        WireProtocol.ValidateStartTime(startTimeSeconds);
        if (seconds <= 0 || seconds > 43690)
            throw new ArgumentOutOfRangeException(nameof(seconds), "Duration must be between 1 and 43690 seconds (Blender's frame limit).");
        if (string.IsNullOrWhiteSpace(outputRoot) || !Directory.Exists(outputRoot))
            throw new DirectoryNotFoundException("Choose an existing output folder.");
        ValidateInput(scenePath, ".blend");
        ValidateInput(scriptPath, ".i");
        lock (gate)
        {
            if (job is not null && job.CompletedFrames != job.TotalFrames)
                throw new InvalidOperationException("A render is already running.");

            var id = Guid.NewGuid().ToString("N");
            var directory = Path.Combine(outputRoot, $"render-{id}");
            Directory.CreateDirectory(directory);
            var scene = Path.Combine(directory, "scene.blend");
            var script = Path.Combine(directory, "field.i");
            File.Copy(scenePath, scene);
            File.Copy(scriptPath, script);
            job = new RenderJob(id, directory, scene, script, checked(seconds * 24), settings, startTimeSeconds);
        }
        Notify();
        Log?.Invoke("Render queued. Workers will receive batches of up to 10 frames.");
    }

    private static void ValidateInput(string path, string extension)
    {
        if (!File.Exists(path) || !string.Equals(Path.GetExtension(path), extension, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"Choose an existing {extension} file.");
        var size = new FileInfo(path).Length;
        if (size <= 0 || size > MaxFileSize)
            throw new ArgumentException($"{extension} file must be between 1 byte and {MaxFileSize} bytes.");
    }

    private async Task AcceptAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(token);
                _ = HandleWorkerAsync(client, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (SocketException e) when (token.IsCancellationRequested) { _ = e; }
        catch (Exception e)
        {
            Log?.Invoke($"Listener stopped: {e.Message}");
        }
    }

    private async Task HandleWorkerAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            var id = Guid.NewGuid();
            Worker? worker = null;
            Batch? batch = null;
            RenderJob? assignedJob = null;
            try
            {
                var stream = client.GetStream();
                var hello = await WireProtocol.ReadMessageAsync<WireMessage>(stream, token);
                if (hello.Type != "hello" || string.IsNullOrWhiteSpace(hello.Name) || hello.Name.Length > 128)
                    throw new InvalidDataException("Invalid worker greeting.");
                worker = new Worker(hello.Name);
                lock (gate) workers.Add(id, worker);
                Notify();
                Log?.Invoke($"{worker.Name} connected from {client.Client.RemoteEndPoint}.");

                while (!token.IsCancellationRequested)
                {
                    var changed = false;
                    lock (gate)
                    {
                        assignedJob = job;
                        batch = assignedJob?.TakeBatch();
                        var nextStatus = batch is null ? "Idle" : $"Frames {batch.Start}–{batch.End}";
                        changed = worker.Status != nextStatus;
                        worker.Status = nextStatus;
                    }
                    if (changed) Notify();
                    if (batch is null || assignedJob is null)
                    {
                        if (client.Client.Poll(0, SelectMode.SelectRead) && client.Client.Available == 0)
                            break;
                        await Task.Delay(500, token);
                        continue;
                    }

                    if (!hello.SupportsRenderSettings && assignedJob.Settings != RenderSettings.Default)
                        throw new InvalidOperationException("Worker does not support the selected render settings; update the worker.");
                    if (!hello.SupportsStartTime && assignedJob.StartTimeSeconds != 0)
                        throw new InvalidOperationException("Worker does not support a nonzero start time; update the worker.");
                    await SendBatchAsync(stream, assignedJob, batch, token);
                    await ReceiveBatchAsync(stream, assignedJob, batch, token);
                    lock (gate)
                    {
                        assignedJob.CompletedFrames += batch.End - batch.Start + 1;
                        batch = null;
                    }
                    Notify();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception e)
            {
                Log?.Invoke($"{worker?.Name ?? "Worker"} disconnected: {e.Message}");
            }
            finally
            {
                lock (gate)
                {
                    if (batch is not null && assignedJob is not null) assignedJob.Retry(batch);
                    workers.Remove(id);
                }
                Notify();
            }
        }
    }

    private static async Task SendBatchAsync(Stream stream, RenderJob job, Batch batch, CancellationToken token)
    {
        await using var scene = File.OpenRead(job.ScenePath);
        await using var script = File.OpenRead(job.ScriptPath);
        await WireProtocol.WriteMessageAsync(stream, new WireMessage
        {
            Type = "job", JobId = job.Id, StartFrame = batch.Start, EndFrame = batch.End,
            SceneBytes = scene.Length, ScriptBytes = script.Length,
            Width = job.Settings.Width, Height = job.Settings.Height, Hdr = job.Settings.Hdr,
            StartTimeSeconds = job.StartTimeSeconds
        }, token);
        await scene.CopyToAsync(stream, token);
        await script.CopyToAsync(stream, token);
    }

    private static async Task ReceiveBatchAsync(Stream stream, RenderJob job, Batch batch, CancellationToken token)
    {
        var received = new HashSet<int>();
        while (true)
        {
            var message = await WireProtocol.ReadMessageAsync<WireMessage>(stream, token);
            if (message.Type == "error")
                throw new InvalidOperationException($"Worker failed: {message.Message}");
            if (message.Type == "done")
            {
                if (received.Count != batch.End - batch.Start + 1)
                    throw new InvalidDataException("Worker finished without sending every frame.");
                return;
            }
            if (message.Type != "frame" || message.Frame < batch.Start || message.Frame > batch.End ||
                !received.Add(message.Frame) || message.Size <= 0 || message.Size > MaxFileSize)
                throw new InvalidDataException("Invalid frame received from worker.");

            var path = Path.Combine(job.OutputDirectory, $"frame-{message.Frame:D8}.{job.Settings.Extension}");
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    await WireProtocol.CopyExactlyAsync(stream, file, message.Size, token);
                File.Move(temporary, path, true);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    private void Notify() => Changed?.Invoke();

    public void Dispose()
    {
        stopping.Cancel();
        listener.Stop();
        stopping.Dispose();
    }

    private sealed class Worker(string name)
    {
        public string Name { get; } = name;
        public string Status { get; set; } = "Idle";
    }

    private sealed record Batch(int Start, int End);

    private sealed class RenderJob(string id, string outputDirectory, string scenePath, string scriptPath, int totalFrames,
        RenderSettings settings, double startTimeSeconds)
    {
        private readonly Queue<Batch> retries = new();
        private int nextFrame = 1;
        public string Id { get; } = id;
        public string OutputDirectory { get; } = outputDirectory;
        public string ScenePath { get; } = scenePath;
        public string ScriptPath { get; } = scriptPath;
        public RenderSettings Settings { get; } = settings;
        public double StartTimeSeconds { get; } = startTimeSeconds;
        public int TotalFrames { get; } = totalFrames;
        public int CompletedFrames { get; set; }

        public Batch? TakeBatch()
        {
            if (retries.TryDequeue(out var retry)) return retry;
            if (nextFrame > TotalFrames) return null;
            var result = new Batch(nextFrame, Math.Min(nextFrame + BatchSize - 1, TotalFrames));
            nextFrame = result.End + 1;
            return result;
        }

        public void Retry(Batch batch) => retries.Enqueue(batch);
    }
}
