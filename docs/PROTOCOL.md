# Streamline wire protocol (version 3)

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
