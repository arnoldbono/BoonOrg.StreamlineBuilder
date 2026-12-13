param([int]$Port = 48750)
# Needs a Builder running a time-independent field, e.g. examples\lorenz.i.
$ErrorActionPreference = 'Stop'
$name = 'Delta-' + [guid]::NewGuid().ToString()

function Request($stream, [uint32]$version, [uint32]$type, [string]$objectName, [uint32]$flags, [double]$time,
                 [uint32]$knownVertices = 0, [uint32]$knownTriangles = 0, [uint64]$meshId = 0, [uint32]$steps = 2000) {
    $nameBytes = [Text.Encoding]::UTF8.GetBytes($objectName)
    $writer = [IO.BinaryWriter]::new($stream, [Text.Encoding]::UTF8, $true)
    $writer.Write([uint32]0x51524C53)
    $writer.Write($version)
    $writer.Write($type)
    $writer.Write([uint32]0)
    $writer.Write($time)
    $writer.Write([uint32]$nameBytes.Length)
    $writer.Write($flags)
    foreach ($value in @(1.0, 1.0, 1.0)) { $writer.Write([double]($value * [int]($flags -eq 1))) }
    $writer.Write([double]0.01)
    $writer.Write($steps)
    if ($version -eq 4) {
        $writer.Write($knownVertices)
        $writer.Write($knownTriangles)
        $writer.Write($meshId)
    }
    $writer.Write($nameBytes)
    $writer.Flush()
    $reader = [IO.BinaryReader]::new($stream, [Text.Encoding]::UTF8, $true)
    $size = if ($version -eq 4) { 72 } else { 48 }
    $header = $reader.ReadBytes($size)
    if ($header.Length -ne $size -or [BitConverter]::ToUInt32($header, 0) -ne 0x53524C53 -or
        [BitConverter]::ToUInt32($header, 4) -ne $version) { throw 'Invalid response header' }
    $response = @{
        Status = [BitConverter]::ToUInt32($header, 8); Vertices = [BitConverter]::ToUInt32($header, 16)
        Triangles = [BitConverter]::ToUInt32($header, 20); Max = [BitConverter]::ToSingle($header, 36)
        MeshId = 0; Replace = $false; BaseVertices = 0; BaseTriangles = 0; Payload = [byte[]]::new(0)
    }
    if ($version -eq 4) {
        $response.MeshId = [BitConverter]::ToUInt64($header, 48)
        $response.Replace = ([BitConverter]::ToUInt32($header, 56) -band 1) -eq 1
        $response.BaseVertices = [BitConverter]::ToUInt32($header, 60)
        $response.BaseTriangles = [BitConverter]::ToUInt32($header, 64)
    }
    if ($type -ne 2 -and $response.Status -eq 0) {
        $length = $response.Vertices * 24 + $response.Triangles * 12
        $response.Payload = $reader.ReadBytes([int]$length)
        if ($response.Payload.Length -ne $length) { throw 'Incomplete geometry payload' }
    }
    return $response
}

function Assert([bool]$condition, [string]$message) { if (-not $condition) { throw $message } }

$client = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
try {
    $stream = $client.GetStream()
    $stream.ReadTimeout = 120000
    $held = Request $stream 4 3 $name 1 2
    Assert ($held.Status -eq 0 -and $held.Replace -and $held.MeshId -ne 0 -and $held.BaseVertices -eq 0 -and $held.Vertices -gt 0) `
        'First delta request must replace and return a lineage'
    $id = $held.MeshId
    $vertices = $held.Vertices; $triangles = $held.Triangles
    foreach ($time in 4, 4, 8) {
        $delta = Request $stream 4 3 $name 0 $time $vertices $triangles $id
        Assert ($delta.Status -eq 0 -and -not $delta.Replace -and $delta.MeshId -eq $id) 'Delta must extend the held mesh'
        Assert ($delta.BaseVertices -eq $vertices -and $delta.BaseTriangles -eq $triangles) 'Delta must report the held counts'
        if ($time -eq 4 -and $delta.Vertices -eq 0) { Assert ($delta.Triangles -eq 0) 'Empty delta must be empty' }
        $vertices += $delta.Vertices; $triangles += $delta.Triangles
        if ($delta.Vertices -gt 0) { Assert ($delta.Max -gt 0) 'Bounds of the complete mesh are missing' }
    }
    $full = Request $stream 4 1 $name 0 8
    Assert ($full.Status -eq 0 -and $full.MeshId -eq 0 -and $full.Vertices -eq $vertices -and $full.Triangles -eq $triangles) `
        'Full mesh must have as many vertices and triangles as the deltas added up'
    $v3 = Request $stream 3 1 $name 0 8
    Assert ($v3.Status -eq 0 -and $v3.Vertices -eq $vertices -and $v3.Payload.Length -eq $full.Payload.Length) `
        'Version 3 must keep returning the full mesh'
    Assert ([Linq.Enumerable]::SequenceEqual([byte[]]$v3.Payload, [byte[]]$full.Payload)) 'Version 3 and 4 meshes differ'

    $unknown = Request $stream 4 3 $name 0 8 $vertices $triangles ($id + 1)
    Assert ($unknown.Status -eq 0 -and $unknown.Replace -and $unknown.Vertices -eq $vertices) 'Unknown mesh id must replace the mesh'
    $rewound = Request $stream 4 3 $name 0 2 $vertices $triangles $unknown.MeshId
    Assert ($rewound.Status -eq 0 -and $rewound.Replace -and $rewound.MeshId -ne $unknown.MeshId) 'Moving back in time must start a new lineage'
    $offBoundary = Request $stream 4 3 $name 0 8 1 1 $rewound.MeshId
    Assert ($offBoundary.Status -eq 0 -and $offBoundary.Replace) 'Counts the Builder never reported must replace the mesh'

    $bad = Request $stream 4 3 $name 0 8 5 5 0
    Assert ($bad.Status -eq 1) 'Counts without a mesh id must be rejected'
    $bad = Request $stream 4 1 $name 0 8 0 0 $id
    Assert ($bad.Status -eq 1) 'A mesh id on a full request must be rejected'
    $unsupported = Request $stream 3 3 $name 0 8
    Assert ($unsupported.Status -eq 2) 'Delta requests are not part of version 3'
}
finally { $client.Close() }
Write-Output 'Delta protocol tests passed'
