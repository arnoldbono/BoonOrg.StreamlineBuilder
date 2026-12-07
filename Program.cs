using BoonOrg.StreamlineBuilder;

var port = 48750;
string? file = null;
try
{
    for (var i = 0; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--port" when i + 1 < args.Length:
                port = int.Parse(args[++i]);
                break;
            case "--file" or "-f" when i + 1 < args.Length:
                file = args[++i];
                break;
            default:
                throw new ArgumentException($"Unknown or incomplete option: {args[i]}");
        }
    }
    if (port is < 1 or > 65535) throw new ArgumentException("Port must be between 1 and 65535.");
    if (string.IsNullOrWhiteSpace(file)) throw new ArgumentException("An input file is required.");
    if (!File.Exists(file)) throw new FileNotFoundException("Input file not found.", file);

    var source = new BoonGeometrySource(Path.GetFullPath(file));
    source.Validate();
    using var cancellation = new CancellationTokenSource();
    // The first Ctrl+C requests a graceful stop; a second one (e.g. while a mesh is still being computed) kills the process.
    var interrupted = false;
    Console.CancelKeyPress += (_, e) =>
    {
        if (interrupted) Environment.Exit(130);
        interrupted = true;
        e.Cancel = true;
        cancellation.Cancel();
    };
    await new StreamlineServer(source, port).RunAsync(cancellation.Token);
    // Exit explicitly: BoonOrg may leave foreground threads or in-flight mesh computations that would keep the process alive.
    Environment.Exit(0);
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(e.Message);
    Console.Error.WriteLine("Usage: BoonOrg.StreamlineBuilder --file <input.i> [--port 48750]");
    return 1;
}
