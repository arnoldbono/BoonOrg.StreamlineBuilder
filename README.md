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

Stop with Ctrl+C. ImageSharp 4 is required by the BoonOrg add-ins; Release
builds require a valid Six Labors license. See the package's licensing terms.

## Input

The file is a BoonOrg script. Define a vector expression named `VectorField`
in terms of `x`, `y`, `z`, and optionally `t` (the requested frame time in
seconds). `t` is supplied by the application and must not be redefined.
The [Lorenz example](examples/lorenz.i) demonstrates the syntax.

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
Scripts should define the field and settings, rather than integrate or export
geometry. `loop`/`end` are not supported. Lights and materials are not yet
part of the protocol.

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
