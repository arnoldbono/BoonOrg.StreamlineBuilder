# BoonOrg API extension for incremental streamline meshes

Plan, and status, for sending only the new part of a streamline to Blender. It
combines protocol version 4 ([docs/PROTOCOL.md](docs/PROTOCOL.md)) with one new
overload of `ITrajectoryToTrimeshConverter.TrajectoryToTubularTrimesh` in
BoonOrg.Bfcs 1.7.0. The Builder implements both. The Blender plugin still sends
protocol version 3, which the Builder keeps accepting.

## Problem

For a time-independent field, the Builder already extends the cached trajectory
when the step count grows, but it re-tubes the whole trajectory, converts the whole
mesh with LINQ and sends it all. The cost grows with the total length (0.8 s at
t=1 s, about 22 s at t=60 s) although only 1-5 k vertices are new per frame.

## What was verified

- **Append-only mesh.** I ran `examples\lorenz.i` and compared the meshes at t=2
  and t=8, with the same seed and 2000 base steps. The first 34,908 vertices, their
  normals and the first 69,792 triangles are bit-identical. The mesh is built from
  rings of 12 vertices, with no end caps. The only old vertices the new triangles
  use are the last ring. So a delta is whole new rings plus one strip joining them
  to the old last ring.
- **Step markers are reliable.** In `Integrator.cs`, `StartIntegration` marks the
  start point with `Marker.Step`, and each integration step marks exactly one point.
  The adaptive sub-points in between are unmarked. The tube loop in
  `TrajectoryToTrimeshConverter.cs` only builds sections between `Step` points, so
  it can restart at any `Step` point.
- **The tube has state across sections.** Two values flow from one section to the
  next:
  - `lastUp` is the frame that is parallel-transported along the whole tube and
    updated at every ring.
  - `tubeTrajectory2` is the last ring (12 points plus the closing point), which
    becomes the first ring of the next section.

  Restarting from a point index alone would re-seed `lastUp` from the tangents of
  the slice. The new rings would be rotated against the old last ring, giving a
  twisted seam.

## Recommendation: a continuation overload on the converter

Add one overload to `Bfcs.MathOperations.ITrajectoryToTrimeshConverter`. The
existing method stays, so `OperationTrajectoryToTrimesh` and
`OperationWavefrontsToTrimesh` keep working.

```csharp
ITrimesh TrajectoryToTubularTrimesh(ITrajectory3D trajectory, double radius, int lengthMultiple,
    string name, ref TubeContinuation? continuation);

public sealed record TubeContinuation(int ResumePointIndex, IVector LastUp, IPoint[] LastRing,
    double Radius, int LengthMultiple);
```

Behavior:

- `continuation == null` tubes the whole trajectory, as today, and returns a
  continuation for the next call.
- Otherwise the converter starts at `ResumePointIndex`, which is the index of the
  last `Step` point that was tubed. It seeds `lastUp` and the first ring from the
  continuation and tubes only the sections after that point. The index stays valid
  because trajectory points are only appended. Counting `Step` markers also works,
  but costs a scan.
- The returned `ITrimesh` contains only the new quads, with local indices starting
  at 0.
- The continuation is updated only after the call succeeds, since `lastUp.Set`
  mutates in place. The converter works on a clone.
- If the radius or `lengthMultiple` differs from the continuation, the converter
  throws or ignores it. The Builder discards the continuation when the seed, step
  size or script changes.
- If there are no new `Step` points, the result is empty or `null`, and the
  continuation is unchanged.

This replaces the earlier `ITubularTrimeshBuilder` proposal. The state lives in the
continuation instead of a stateful builder object. The ranged readers in
`BoonOrg.Core` (`GetNormals(mesh, firstVertex)`, `GetVertices(start, count)`) are
no longer needed. The returned mesh holds only the delta, so the LINQ conversion,
`GetNormals`, validation and min/max run on the delta alone.

## Things to handle (outcome)

- **Duplicate ring.** The first strip of a new section is built from the old last
  ring, so the delta mesh re-emits those 12 vertices with local indices. The Builder
  welds them to the old ring by position, which is better than keeping duplicates:
  the extended mesh is then bit-identical to a freshly tubed one (positions,
  normals, indices and bounds), and the protocol keeps its "no vertex is sent twice"
  rule.
- **Box exit.** The Builder trims a trajectory that leaves the integration box back
  to its last `Step` point. That point is never before the resume point, so the
  worst case is an empty delta. This is handled.
- **`ITrimeshCreator` reset.** Not an issue in 1.7.0: the converter creates a new
  `ITrimeshCreator` for every call.
- **Fallbacks.** The cube fallbacks (field zero at the seed, invalid mesh) start a
  new lineage and drop the continuation. An empty delta is accepted when extending,
  and still throws for a new lineage.

## Protocol v4 summary

The wire format is unchanged by the API choice above. See
[docs/PROTOCOL.md](docs/PROTOCOL.md) for the specification.

- **New request type 3, `GeometryDelta`.** The request header grows from 68 to 84
  bytes with `knownVertices`, `knownTriangles` and `meshId`.
- **`meshId`.** The Builder issues a non-zero `meshId` for each lineage of meshes
  that extend one another. It starts a new lineage whenever the mesh can no longer
  be extended: the script uses `t`, the seed or settings change, time moves
  backwards, or the server restarts. This stops a client from appending to a stale
  mesh.
- **Response.** The header grows to 72 bytes with `meshId`, a `replace` flag,
  `baseVertexCount` and `baseTriangleCount`.
- **Delta payload.** It has the same layout as a full geometry payload. It contains
  only the new vertices and triangles, with absolute indices into the full mesh and
  bounds of the whole mesh. An empty delta is valid.
- **Fallback.** If the Builder cannot extend, it returns the full mesh with
  `replace=1`. A type 3 request with `meshId=0` acts as a normal full request that
  also starts a lineage. Time-dependent fields keep today's behavior.

## Builder changes (done)

- `BoonGeometrySource` keeps one lineage per object name: the trajectory, the
  `TubeContinuation`, growing vertex, normal and index buffers, the bounds of the
  whole mesh, and the counts it has reported to clients. A lineage is dropped
  while it is modified, so a failure never leaves a half-extended mesh.
- Only the delta mesh is converted to arrays. The delta's local indices are
  remapped to the lineage's indices.
- `StreamlineServer` accepts versions 3 and 4, and answers type 3 with a delta or,
  when the client's mesh cannot be extended, the complete mesh with `replace=1`.
- Mesh ids start at a random value, so a restarted Builder never matches an id a
  client still holds.
- Not done, and not needed: caching the loaded script. Re-reading it per request
  is now a small part of a frame.

## Result

Lorenz (`examples\lorenz.i`), 5000 base steps, step size 0.01, 1440 frames at
24 fps, one delta request per frame:

| Frame (time) | Delta size | Request time |
|---|---:|---:|
| 240 (10 s) | 1,500 vertices | 0.04 s |
| 720 (30 s) | 1,512 vertices | 0.08 s |
| 1440 (60 s) | 1,080 vertices | 0.03 s |

The whole animation takes 97 s of Builder time and 157 MB of traffic, and ends with
3,267,804 vertices. A full-mesh request took 9.7 s at t=30 s and 11 s at t=60 s
(it also had to rewind the lineage).

## Tests

- `tests\cache.ps1` applies deltas for a series of times, including repeats and a
  rewind, and checks that the client mesh equals a fresh mesh after every frame.
- `tests\delta.ps1` checks version 4 on the wire, including replace conditions,
  rejected requests and version 3 compatibility.
