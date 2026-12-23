# BoonOrg.StreamlineBuilder

A .NET 10 localhost TCP server that uses BoonOrg.Bfcs to integrate a vector
field and convert each trajectory to a tubular triangle mesh. It implements
versions 3 and 4 of the [Streamline protocol](docs/PROTOCOL.md); version 4 adds
incremental geometry (see below).

## Run

Requires the .NET 10 SDK or newer.

```powershell
dotnet run --project .\BoonOrg.StreamlineBuilder.csproj -- --file .\examples\lorenz.i --port 48750
```

On macOS, use the same project with Unix paths:

```bash
dotnet run --project ./BoonOrg.StreamlineBuilder.csproj -- \
  --file ./examples/lorenz.i --port 48750
```

Stop with Ctrl+C. ImageSharp 4 is required by the BoonOrg add-ins; Release
builds require a valid Six Labors license. See the package's licensing terms.

## Distributed Blender rendering

`BlenderDistribution.sln` includes the cross-platform BlenderWorkDistribution
desktop server and the BlenderWorker console application. Use them **only on a
trusted, isolated network**: the TCP connection on port 48760 has no
authentication or encryption, and scene files and scripts must be trusted.

![Blender render farm architecture](docs/blender-render-farm.svg)

![Messages between render farm computers](docs/blender-farm-messages.svg)

Build the solution with `dotnet build .\BlenderDistribution.sln`, then start the
desktop server:

```powershell
dotnet run --project .\BlenderWorkDistribution\BlenderWorkDistribution.csproj
```

On macOS, build the solution and start the desktop server with:

```bash
dotnet build ./BlenderDistribution.sln
dotnet run --project ./BlenderWorkDistribution/BlenderWorkDistribution.csproj
```

No `--file` argument is needed for BlenderWorkDistribution. In VS Code, choose
the **C#: BlenderWorkDistribution** launch configuration to start the GUI.
The separate standalone StreamlineBuilder still requires `--file`.

Select a `.blend` scene, the corresponding StreamlineBuilder `.i` script, an
output folder, a streamline start time, a whole-number duration in seconds, a
resolution, and whether to use HDR. Start the render; the
window displays connected workers and their current frame ranges. Each worker
receives the scene and script and renders batches of at most 10 frames. A
disconnected worker's batch is returned to the queue. Results are saved in a
new `render-<id>` subfolder, along with snapshots of the scene and script.

Choose Full HD (1920 × 1080) or 4K (3840 × 2160). HDR saves 16-bit OpenEXR
frames; disabling HDR saves 8-bit PNG frames. The default is 4K HDR. Frames are
rendered with Cycles at 24 fps starting at frame 1 and are not assembled into a video.
Update the workers to use Full HD or PNG; older workers can only render 4K HDR.
The start time defaults to zero and must be a non-negative number of seconds.
It offsets the time sent to StreamlineBuilder: frame 1 uses the chosen time and
each following frame adds 1/24 second. For example, 55 starts with the
streamline at 55 seconds. Blender scene animation and output filenames still
start at frame 1. Update every worker to use a nonzero start time; older
workers are disconnected and their batches requeued.
Each worker requires a Cycles-compatible GPU and drivers; it fails explicitly
if it cannot find one rather than falling back to CPU rendering.
All scene assets must be packed into the `.blend` file or use absolute paths
available on every worker; only the `.blend` and `.i` files are transferred.
Bake simulations and caches needed for independently rendered frames, and make
sure any additional resources used by the script are available on every worker. Render
settings described here override those in the scene. The queue is in memory and
does not survive a server restart.

Every worker needs Blender with the StreamlinePlugin installed and enabled, and
a local build or published copy of StreamlineBuilder. The worker starts the
builder with the transferred `.i` script. Open TCP port 48760 on the server
for workers; each worker also needs its local builder port available.
To render a static collection, save its name in the scene's Streamline
**Collection Name** setting and install the collection-capable plugin on every worker.

For example, on a Windows worker:

```powershell
dotnet .\BlenderWorker\bin\Debug\net11.0\BlenderWorker.dll `
  --server 192.168.1.10 --port 48760 `
  --blender "C:\Program Files\Blender Foundation\Blender 5.3\blender.exe" `
  --builder "C:\path\to\BoonOrg.StreamlineBuilder.dll"
```

Replace the example address and paths with those for your installation.
See [BlenderWorker/README.md](BlenderWorker/README.md) for additional options.

On macOS, build both packages and start a worker with Blender from the standard
application bundle:

```bash
dotnet build ./BlenderDistribution.sln

dotnet ./BlenderWorker/bin/Debug/net11.0/BlenderWorker.dll \
  --server 127.0.0.1 --port 48760 \
  --blender "/Applications/Blender.app/Contents/MacOS/Blender" \
  --builder "$(pwd)/bin/Debug/net11.0/BoonOrg.StreamlineBuilder.dll" \
  --builder-port 48750 --name "$(hostname -s)"
```

Replace `127.0.0.1` with the IP address of the Blender work-distribution server.
If the packages are built in Release configuration, use the matching
`bin/Release/net11.0` output path instead.

## Input

The file is a BoonOrg script. For streamlines, define a vector expression named `VectorField`
in terms of `x`, `y`, `z`, and optionally `t` (the requested frame time in
seconds). `t` is supplied by the application and must not be redefined.
The [Lorenz example](examples/lorenz.i) demonstrates the syntax.

The Horn add-in is also registered. Static-only scripts may define named
triangle mesh collections without a `VectorField`; see [Horns.i](examples/Horns.i).
The plugin can request the collection's meshes and materials by name. Collection
geometry is static and is loaded at time zero. Streamline requests still require
`VectorField`.

Integration step size and maximum step count come from each client request
(the Blender defaults are `0.01` and `100`). They override any `StepSize`
and `Steps` variables in the input file. Step sizes may be negative for
backward integration, but must be finite and nonzero. The requested step
count grows with time over 20 seconds: it is rounded from `steps * t / 20`
and has a minimum of one.

These optional numeric variables configure integration and meshing:

| Variable | Default | Meaning |
|---|---:|---|
| `Adaptive` | 1 | 1 enables adaptive integration; 0 disables it |
| `Accuracy` | 0.000001 | Positive adaptive accuracy |
| `TubeRadius` | 0.05 | Positive tube radius |

Use a suitable step direction and size for the field: backward integration
of Lorenz can diverge. Integration is confined to the bounding box
(-500, -500, -500) to (500, 500, 500): a streamline ends at the last point inside
the box, and a seed outside the box is reported as an error. The file is read
again for each request so frame time can affect the field and its settings.
Scripts should define the field and settings or construct static collections,
rather than integrate or export geometry. `loop`/`end` are not supported.
Lights are not part of the protocol; material properties are transferred for
static collections.

The first request for an object name registers its world-space seed. Moving
the object later does not change the seed; renaming it creates a new one.
The client preserves the seed for reconnects. Design mode shows a sphere at
the seed with the tube radius and does not integrate the streamline. Meshes are
cached by name. When the script does not reference `t`, compatible trajectories
are extended as the step count grows, and only the new part of the trajectory is
converted to a tube (`TubeContinuation`, BoonOrg.Bfcs 1.7.0). A protocol version 4
client can then ask for just the new vertices and triangles (request type 3),
which takes milliseconds per frame instead of seconds. Seeking backward
recomputes the mesh. Scripts referencing `t` are conservatively recomputed when
time changes, so time-dependent fields and settings stay correct. Changes to the
seed, step size, or input file also invalidate the trajectory.

## Tests

Run the server with `tests\time-field.i` and a port, then run
`powershell -ExecutionPolicy Bypass -File tests\protocol.ps1 -Port <port>`. The plugin's `scripts\test_streamline.py`
exercises the same test field in Blender.

Run the server with `examples\lorenz.i` and a port, then run
`powershell -ExecutionPolicy Bypass -File tests\delta.ps1 -Port <port>` to check
the version 4 incremental geometry on the wire.

After building, run `powershell -ExecutionPolicy Bypass -File tests\cache.ps1`
to check cache reuse and invalidation, and that applying deltas gives exactly the
mesh of a fresh integration.

Run `dotnet run --project .\tests\distribution\distribution.csproj` to exercise
batch assignment, input transfer, frame collection and retry after disconnection.
Run `python3 -B -m unittest discover -s tests -p test_collection_protocol.py -v`
after building to exercise static collection requests.
For a real Blender integration check, pass the worker DLL, builder DLL, Blender
executable, a test `.blend` scene, and its `.i` script as five arguments after
`--`. This renders and verifies 24 4K OpenEXR frames in a temporary directory.

On macOS, run the PowerShell test scripts with `pwsh` after starting the
applicable server in another Terminal window:

```bash
dotnet run --project ./BoonOrg.StreamlineBuilder.csproj -- \
  --file ./tests/time-field.i --port 48750

pwsh -File ./tests/protocol.ps1 -Port 48750

dotnet run --project ./tests/distribution/distribution.csproj
python3 -B -m unittest discover -s ./BlenderWorker/tests -v
```

For the incremental geometry and cache tests, start the server with the Lorenz
example, then run:

```bash
dotnet run --project ./BoonOrg.StreamlineBuilder.csproj -- \
  --file ./examples/lorenz.i --port 48750

pwsh -File ./tests/delta.ps1 -Port 48750
pwsh -File ./tests/cache.ps1
```
