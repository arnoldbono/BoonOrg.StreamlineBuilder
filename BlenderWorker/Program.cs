using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using BlenderWorker;

return await Worker.RunAsync(args);

internal sealed record Options(string Server, int Port, string Blender, string Builder, int BuilderPort, string Name)
{
    public static Options Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var allowed = new HashSet<string>(["--server", "--port", "--blender", "--builder", "--builder-port", "--name"]);
        for (int i = 0; i < args.Length; i++)
        {
            if (!allowed.Contains(args[i]) || i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Unknown or incomplete option: {args[i]}");
            string key = args[i];
            if (!values.TryAdd(key, args[++i])) throw new ArgumentException($"Duplicate option: {key}");
        }
        string Required(string key) => values.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value)
            ? value : throw new ArgumentException($"Missing {key}.");
        int PortValue(string value, string key) => int.TryParse(value, out int port) && port is >= 1 and <= 65535
            ? port : throw new ArgumentException($"{key} must be between 1 and 65535.");
        string blender = Path.GetFullPath(Required("--blender"));
        string builder = Path.GetFullPath(Required("--builder"));
        if (!File.Exists(blender)) throw new FileNotFoundException("Blender not found.", blender);
        if (!File.Exists(builder)) throw new FileNotFoundException("Builder not found.", builder);
        string name = values.GetValueOrDefault("--name", Environment.MachineName);
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128)
            throw new ArgumentException("Name must contain 1 to 128 characters.");
        return new Options(Required("--server"), PortValue(Required("--port"), "--port"), blender, builder,
            PortValue(values.GetValueOrDefault("--builder-port", "48750"), "--builder-port"), name);
    }
}

internal static class Worker
{
    private const int MaxFrame = 1048574;

    public static async Task<int> RunAsync(string[] args)
    {
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            Options options = Options.Parse(args);
            await RunConnectedAsync(options, cancellation.Token);
            return 0;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            Console.Error.WriteLine("Worker cancelled.");
            return 130;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Worker failed: {error.Message}");
            return 1;
        }
        finally { Console.CancelKeyPress -= handler; }
    }

    private static async Task RunConnectedAsync(Options options, CancellationToken cancellation)
    {
        string script = Path.Combine(AppContext.BaseDirectory, "render_worker.py");
        if (!File.Exists(script)) throw new FileNotFoundException("Worker render script not found.", script);
        string workspace = Path.Combine(Path.GetTempPath(), ".blender-worker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        Process? builder = null;
        string? currentJob = null;
        string? jobScript = null;
        bool sendingOutput = false;
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(options.Server, options.Port, cancellation);
            using NetworkStream network = client.GetStream();
            try
            {
                sendingOutput = true;
                await WireProtocol.WriteMessageAsync(network, new WireMessage
                    { Type = "hello", Name = options.Name, SupportsRenderSettings = true, SupportsStartTime = true }, cancellation);
                sendingOutput = false;
                while (true)
                {
                    WireMessage job = await WireProtocol.ReadMessageAsync<WireMessage>(network, cancellation);
                    RenderSettings settings = ValidateJob(job);
                    string batch = Path.Combine(workspace, Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(batch);
                    string scenePath = Path.Combine(batch, "scene.blend");
                    string inputPath = Path.Combine(batch, "input.i");
                    await ReceiveFileAsync(network, scenePath, job.SceneBytes, cancellation);
                    await ReceiveFileAsync(network, inputPath, job.ScriptBytes, cancellation);

                    if (!StringComparer.Ordinal.Equals(currentJob, job.JobId))
                    {
                        await StopAsync(builder);
                        builder = null;
                        if (jobScript != null) File.Delete(jobScript);
                        jobScript = Path.Combine(workspace, Guid.NewGuid().ToString("N") + ".i");
                        File.Move(inputPath, jobScript);
                        builder = await StartBuilderAsync(options, jobScript, cancellation);
                        currentJob = job.JobId;
                    }
                    else
                    {
                        if (builder == null || builder.HasExited) throw new InvalidOperationException("Builder exited unexpectedly.");
                        if (!await FilesEqualAsync(jobScript!, inputPath, cancellation))
                            throw new InvalidDataException("A repeated job ID supplied a different builder script.");
                    }
                    await RenderAsync(options, builder!, scenePath, batch, script, job, settings, cancellation);

                    for (int frame = job.StartFrame; frame <= job.EndFrame; frame++)
                    {
                        if (builder!.HasExited) throw new InvalidOperationException("Builder exited unexpectedly.");
                        string path = Path.Combine(batch, $"frame-{frame:D8}.{settings.Extension}");
                        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
                        if (file.Length == 0) throw new InvalidDataException($"Rendered frame {frame} is empty.");
                        sendingOutput = true;
                        await WireProtocol.WriteMessageAsync(network, new WireMessage { Type = "frame", Frame = frame, Size = file.Length }, cancellation);
                        await WireProtocol.CopyExactlyAsync(file, network, file.Length, cancellation);
                        sendingOutput = false;
                    }
                    Directory.Delete(batch, true);
                    if (builder!.HasExited) throw new InvalidOperationException("Builder exited unexpectedly.");
                    sendingOutput = true;
                    await WireProtocol.WriteMessageAsync(network, new WireMessage { Type = "done" }, cancellation);
                    sendingOutput = false;
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                if (!sendingOutput)
                {
                    try
                    {
                        string message = error.Message;
                        if (message.Length > 4000) message = message[..4000];
                        await WireProtocol.WriteMessageAsync(network, new WireMessage { Type = "error", Message = message }, cancellation);
                    }
                    catch (Exception sendError) { Console.Error.WriteLine($"Could not send error: {sendError.Message}"); }
                }
                throw;
            }
        }
        finally
        {
            await StopAsync(builder);
            if (Directory.Exists(workspace)) Directory.Delete(workspace, true);
        }
    }

    private static RenderSettings ValidateJob(WireMessage job)
    {
        if (job.Type != "job" || string.IsNullOrWhiteSpace(job.JobId))
            throw new InvalidDataException("Expected a job with a nonempty jobId.");
        if (job.StartFrame < 1 || job.EndFrame < job.StartFrame || job.EndFrame > MaxFrame)
            throw new InvalidDataException($"Frame range must be within 1..{MaxFrame}.");
        if (job.SceneBytes <= 0 || job.ScriptBytes <= 0)
            throw new InvalidDataException("Scene and script lengths must be positive.");
        WireProtocol.ValidateStartTime(job.StartTimeSeconds);
        return job.GetRenderSettings();
    }

    private static async Task ReceiveFileAsync(Stream source, string path, long length, CancellationToken cancellation)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true);
        await WireProtocol.CopyExactlyAsync(source, file, length, cancellation);
    }

    private static async Task<bool> FilesEqualAsync(string first, string second, CancellationToken cancellation)
    {
        await using var a = File.OpenRead(first);
        await using var b = File.OpenRead(second);
        if (a.Length != b.Length) return false;
        byte[] x = new byte[65536], y = new byte[65536];
        long remaining = a.Length;
        while (remaining > 0)
        {
            int count = (int)Math.Min(remaining, x.Length);
            await a.ReadExactlyAsync(x.AsMemory(0, count), cancellation);
            await b.ReadExactlyAsync(y.AsMemory(0, count), cancellation);
            if (!x.AsSpan(0, count).SequenceEqual(y.AsSpan(0, count))) return false;
            remaining -= count;
        }
        return true;
    }

    private static ProcessStartInfo StartInfo(string executable)
        => new(executable) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };

    private static async Task<Process> StartBuilderAsync(Options options, string input, CancellationToken cancellation)
    {
        // The builder's own listening message confirms that it, not another process,
        // acquired the port after this preliminary availability check.
        using (var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            probe.ExclusiveAddressUse = true;
            try { probe.Bind(new IPEndPoint(IPAddress.Loopback, options.BuilderPort)); }
            catch (SocketException error)
            {
                throw new InvalidOperationException($"Builder port {options.BuilderPort} is unavailable.", error);
            }
        }
        bool dll = Path.GetExtension(options.Builder).Equals(".dll", StringComparison.OrdinalIgnoreCase);
        var info = StartInfo(dll ? "dotnet" : options.Builder);
        if (dll) info.ArgumentList.Add(options.Builder);
        info.ArgumentList.Add("--file");
        info.ArgumentList.Add(input);
        info.ArgumentList.Add("--port");
        info.ArgumentList.Add(options.BuilderPort.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                Console.Error.WriteLine($"Builder: {e.Data}");
                if (e.Data == $"Listening on 127.0.0.1:{options.BuilderPort}") ready.TrySetResult();
            };
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) Console.Error.WriteLine($"Builder: {e.Data}"); };
            if (!process.Start()) throw new InvalidOperationException("Could not start builder.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            Task exited = process.WaitForExitAsync(timeout.Token);
            Task completed = await Task.WhenAny(ready.Task, exited);
            if (completed == exited)
            {
                try { await exited; }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                {
                    throw new TimeoutException("Builder did not start listening within two minutes.");
                }
                throw new InvalidOperationException($"Builder exited before listening (exit code {process.ExitCode}).");
            }
            await ready.Task;
            if (process.HasExited) throw new InvalidOperationException("Builder exited after starting.");
            return process;
        }
        catch
        {
            await StopAsync(process);
            throw;
        }
    }

    private static async Task RenderAsync(Options options, Process builder, string scene, string output,
        string script, WireMessage job, RenderSettings settings, CancellationToken cancellation)
    {
        var info = StartInfo(options.Blender);
        foreach (string arg in new[] { "--background", "--python-exit-code", "1", "--python", script, "--",
                     scene, output, options.BuilderPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     job.StartFrame.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     job.EndFrame.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     settings.Width.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     settings.Height.ToString(System.Globalization.CultureInfo.InvariantCulture),
                     settings.Extension,
                     job.StartTimeSeconds.ToString("R", System.Globalization.CultureInfo.InvariantCulture) })
            info.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = info };
        string? renderError = null;
        const string errorPrefix = "WORKER_RENDER_ERROR: ";
        process.OutputDataReceived += (_, e) => { if (e.Data != null) Console.Error.WriteLine($"Blender: {e.Data}"); };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            Console.Error.WriteLine($"Blender: {e.Data}");
            if (e.Data.StartsWith(errorPrefix, StringComparison.Ordinal)) renderError = e.Data[errorPrefix.Length..];
        };
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Could not start Blender.");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            Task renderExit = process.WaitForExitAsync(wait.Token);
            Task builderExit = builder.WaitForExitAsync(wait.Token);
            Task finished = await Task.WhenAny(renderExit, builderExit);
            await finished;
            if (builder.HasExited) throw new InvalidOperationException("Builder exited during rendering.");
            await renderExit;
            wait.Cancel();
            process.WaitForExit();
            if (process.ExitCode != 0)
                throw new InvalidOperationException(renderError == null
                    ? $"Blender failed (exit code {process.ExitCode})."
                    : $"Blender failed: {renderError} (exit code {process.ExitCode}).");
        }
        finally { await StopAsync(process); }
    }

    private static async Task StopAsync(Process? process)
    {
        if (process == null) return;
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
        }
        catch (InvalidOperationException) { }
        finally { process.Dispose(); }
    }
}
