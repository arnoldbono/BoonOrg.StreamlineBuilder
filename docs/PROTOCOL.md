# Streamline wire protocol (versions 3 and 4)

Plugin = TCP client (inside Blender), Builder = TCP server. Localhost only
(Builder binds `127.0.0.1`, default port `48750`). One persistent connection,
strict request/response. Everything is **little-endian**, no padding.

> This document is duplicated in the plugin and builder projects. Keep the copies in sync.

## Request (68-byte header followed by name)

| Offset | Type    | Field    | Notes                                  |
|-------:|---------|----------|----------------------------------------|
| 0      | u32     | magic    | `0x51524C53` (bytes `SLRQ`)            |
| 4      | u32     | version  | `3`                                    |
| 8      | u32     | type     | `1` = Geometry, `2` = Bounds           |
| 12     | u32     | reserved | `0`                                    |
| 16     | f64     | time     | seconds                                |
| 24     | u32     | nameBytes | length of UTF-8 object name, 1–1024 bytes |
| 28     | u32     | flags    | `1` = register seed, `0` = name only |
| 32     | f64[3]  | seed     | world-space seed for registration, otherwise zero |
| 56     | f64     | stepSize | finite, nonzero signed integration step size |
| 64     | u32     | steps    | maximum integration steps, 1–2147483647 |

The header is immediately followed by `nameBytes` bytes of UTF-8 (no NUL).
The client sends the seed on the first request for a name on each connection;
subsequent requests on that connection use the name alone. The server records
the first seed for a name for its lifetime and ignores subsequent registrations
for that name. Reconnecting registers the original seed again, including after
a server restart. Renaming creates a new name and seed. Time and seed must be
finite. Integration parameters apply to every request, including bounds. Versions
1 and 2 are not compatible.

## Response header (48 bytes)

| Offset | Type    | Field         | Notes                                            |
|-------:|---------|---------------|--------------------------------------------------|
| 0      | u32     | magic         | `0x53524C53` (bytes `SLRS`)                      |
| 4      | u32     | version       | `3`                                              |
| 8      | u32     | status        | `0` OK, `1` bad request, `2` unsupported, `3` internal error |
| 12     | u32     | type          | echo of the request type                         |
| 16     | u32     | vertexCount   | `0` for Bounds                                   |
| 20     | u32     | triangleCount | `0` for Bounds                                   |
| 24     | f32[3]  | boundsMin     | x, y, z                                          |
| 36     | f32[3]  | boundsMax     | x, y, z                                          |

If `status != 0` no payload follows.

## Geometry payload (type 1, status 0)

Directly after the header, without padding:

1. `f32[3 * vertexCount]` positions
2. `f32[3 * vertexCount]` normals (one per vertex, unit length)
3. `u32[3 * triangleCount]` triangle indices, counter-clockwise seen from outside

Coordinates are world-space, right-handed, Z up (Blender's convention). The
plugin converts positions and normals into object-local space. Indices must be
`< vertexCount`. The Plugin rejects anything out of range and limits meshes to
50 M vertices / 100 M triangles.

## Bounds (type 2)

Header only. The Builder returns the bounds of a sphere centered on the registered
seed with radius `TubeRadius`, without integrating. The Plugin builds the
design-mode sphere from `boundsMin`/`boundsMax`.

# Version 4: incremental geometry

> Status: implemented by the Builder and the plugin. The plugin sends version 4.
> Everything not listed below is unchanged from version 3. The Builder accepts both
> versions on one connection and answers in the version of the request. Type 3 is
> not part of version 3 and gets status `2`.

Version 4 lets the plugin ask for **only what is new** when the integration time
(and with it the step count) grows, instead of receiving the whole mesh again.

## Append-only meshes

For a streamline whose script does not reference `t`, the mesh is append-only:
extending the trajectory never changes an existing vertex, normal or triangle. It
adds whole tube rings after the last ring, plus the triangles that connect the
old last ring to the first new ring. Those connecting triangles reference the 12
vertices of the old last ring, so the delta carries **absolute** indices into the
full mesh and the last ring is not sent again. The Builder numbers vertices and
triangles in order of creation and never reorders them. Applying every delta in
order gives exactly the mesh a full request returns.

A **mesh lineage** is a sequence of meshes of one object name in which each mesh
extends the previous one. The Builder identifies a lineage by a 64-bit `meshId`
(never `0`). Ids start at a random value, so a restarted Builder does not reuse
an id a plugin still holds. The Builder starts a new lineage whenever the
append-only property cannot be guaranteed: the script references `t` and the time
changed, the seed, step size, tube settings or input file changed, the time moved
backwards so the step count shrank, the streamline became a fallback cube, a
request failed, or the Builder was restarted.

## Request (84-byte header followed by name)

Same as version 3, with three additional fields after `steps`:

| Offset | Type | Field         | Notes |
|-------:|------|---------------|-------|
| 0–67   |      |               | as in version 3, `version` = `4` |
| 8      | u32  | type          | `1` = Geometry, `2` = Bounds, `3` = GeometryDelta, `4` = Collection |
| 68     | u32  | knownVertices | vertices the plugin already holds for `meshId`; `0` for types 1 and 2 |
| 72     | u32  | knownTriangles| triangles the plugin already holds for `meshId`; `0` for types 1 and 2 |
| 76     | u64  | meshId        | lineage the plugin holds; `0` = none (types 1 and 2 must send `0`) |

The 84-byte header is immediately followed by `nameBytes` bytes of UTF-8. The
seed registration and the animated step scaling (`steps * time / 20`) behave as
in version 3. A request with type 1 or 2 must send `knownVertices`,
`knownTriangles` and `meshId` as `0`, and a type 3 request with `meshId = 0` must
send both counts as `0`. Otherwise the status is `1`.

## Response header (72 bytes)

Same first 48 bytes as version 3, followed by:

| Offset | Type | Field             | Notes |
|-------:|------|-------------------|-------|
| 48     | u64  | meshId            | lineage of the returned mesh; `0` for Bounds |
| 56     | u32  | flags             | bit 0 = `replace`; other bits are `0` |
| 60     | u32  | baseVertexCount   | vertices the plugin already holds and keeps |
| 64     | u32  | baseTriangleCount | triangles the plugin already holds and keeps |
| 68     | u32  | reserved          | `0` |

For types 1 and 2 the extension fields are `0`. If `status != 0` no payload
follows and the extension fields are `0`.

## GeometryDelta payload (type 3, status 0)

`vertexCount` and `triangleCount` in the header are the numbers of **new**
vertices and triangles. The payload has the layout of the Geometry payload:

1. `f32[3 * vertexCount]` positions of vertices `baseVertexCount ..`
2. `f32[3 * vertexCount]` normals of those vertices
3. `u32[3 * triangleCount]` triangles `baseTriangleCount ..`

Indices are absolute and must be `< baseVertexCount + vertexCount`. `boundsMin`
and `boundsMax` always describe the **complete** mesh after applying the delta.
An empty delta (`vertexCount == triangleCount == 0`) is valid and means nothing
changed, for example when the same time is requested twice or the trajectory has
left the integration bounding box.

The Builder answers with an extension of the client's mesh when `meshId`
equals its current lineage and `knownVertices` and `knownTriangles` are counts it
reported before for that lineage (the totals after any earlier response). Then
`replace` is `0`, `baseVertexCount = knownVertices`,
`baseTriangleCount = knownTriangles`, and `meshId` is echoed. In every other
case (`meshId` is `0` or unknown, counts the Builder never reported, new lineage)
it answers with the complete mesh: `replace` is `1`, both base counts are `0`, and
`meshId` is the current lineage. A type 3 request with `meshId = 0` is therefore a
full geometry request that also starts a lineage. For scripts that reference `t`
every time change starts a new lineage, so the answer is always the complete mesh.

## Plugin behavior

- Remember `meshId`, vertex count and triangle count per object. Send them with
  every type 3 request.
- On `replace = 0` verify `baseVertexCount`/`baseTriangleCount` equal the held
  counts and `meshId` equals the held id, append the new data and update the
  counts. Anything else is a protocol error: drop the mesh and request again with
  `meshId = 0`.
- On `replace = 1` clear the mesh and apply the payload as a full mesh.
- New triangles may use vertices the plugin already holds (the old last ring), so
  validate their indices against the *total* vertex count.
- Apply the existing mesh limits to the *total* counts, not only to the delta.
- Version 3 types stay available, so a plugin may always fall back to type 1.

## Static collection request (version 4, type 4)

The name is a UTF-8 collection name. Use the version 4 request header with
type `4`; time, flags, seed bytes, step size, steps and all extension fields
must be zero. No seed is registered. Status `4` means the collection was not
found; other error statuses have their existing meanings. The connection remains
usable after an error.

A successful response uses the 72-byte version 4 header with type `4` and
all counts, bounds, and extension fields zero. The payload is:

1. `u32` mesh count, between 1 and 1024.
2. For each mesh, a 44-byte header:
   `u32 nameBytes`, `u32 materialNameBytes`, `u32 vertexCount`,
   `u32 triangleCount`, `u32 materialPresent`, and `f32[6]` containing
   red, green, blue, alpha, metallic and roughness.
3. Immediately after each mesh header: the UTF-8 mesh name, the UTF-8 material
   name, `f32[3 * vertexCount]` positions, `f32[3 * vertexCount]` normals,
   and `u32[3 * triangleCount]` indices. Coordinates are world-space.

Names have 1–1024 bytes and no NUL. For a mesh without a material,
`materialPresent`, `materialNameBytes`, and all six material values are zero.
Otherwise `materialPresent` is 1, the material name is nonempty, and its values
are finite in the range [0, 1]. Each mesh has at least one vertex and triangle.
Mesh names are unique within the collection.
The total collection is limited to 50 million vertices and 100 million triangles.
Clients must validate counts, finite values and indices before creating Blender data.
