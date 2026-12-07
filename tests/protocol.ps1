param([int]$Port = 48750)
$ErrorActionPreference = 'Stop'
$name = 'Test-' + [guid]::NewGuid().ToString()

function Request($stream, [string]$objectName, [uint32]$flags, [double[]]$seed,
                 [double]$time = 0, [double]$stepSize = 0.01, [uint32]$steps = 100) {
    $nameBytes = [Text.Encoding]::UTF8.GetBytes($objectName)
    $writer = [IO.BinaryWriter]::new($stream, [Text.Encoding]::UTF8, $true)
    $writer.Write([uint32]0x51524C53)
    $writer.Write([uint32]3)
    $writer.Write([uint32]2)
    $writer.Write([uint32]0)
    $writer.Write($time)
    $writer.Write([uint32]$nameBytes.Length)
    $writer.Write($flags)
    foreach ($value in $seed) { $writer.Write([double]$value) }
    $writer.Write($stepSize)
    $writer.Write($steps)
    $writer.Write($nameBytes)
    $reader = [IO.BinaryReader]::new($stream, [Text.Encoding]::UTF8, $true)
    $response = $reader.ReadBytes(48)
    if ($response.Length -ne 48 -or [BitConverter]::ToUInt32($response, 0) -ne 0x53524C53 -or
        [BitConverter]::ToUInt32($response, 4) -ne 3) { throw 'Invalid response header' }
    return ,$response
}

$client = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
try {
    $stream = $client.GetStream()
    $stream.ReadTimeout = 30000
    $first = Request $stream $name 1 @(1, 0, 0)
    if ([BitConverter]::ToUInt32($first, 8) -ne 0) { throw 'Seed registration failed' }
    $next = Request $stream $name 0 @(0, 0, 0)
    if (-not [Linq.Enumerable]::SequenceEqual([byte[]]$first, [byte[]]$next)) {
        throw 'Name-only request changed the seed or bounds'
    }
    $short = Request $stream $name 0 @(0, 0, 0) 0 0.01 40
    $large = Request $stream $name 0 @(0, 0, 0) 0 0.05 40
    if ([BitConverter]::ToSingle($first, 44) -le [BitConverter]::ToSingle($short, 44) + 0.4) {
        throw 'Changing integration steps did not change bounds'
    }
    if ([BitConverter]::ToSingle($large, 44) -le [BitConverter]::ToSingle($short, 44) + 1.0) {
        throw 'Changing step size did not change bounds'
    }
    $backward = Request $stream $name 0 @(0, 0, 0) 0 -0.05 40
    if ([BitConverter]::ToSingle($backward, 32) -ge -1.0) { throw 'Negative step size did not integrate backwards' }
    foreach ($bad in @(@(0.0, 100), @([double]::NaN, 100), @(0.01, 0), @(0.01, 2147483648))) {
        $invalid = Request $stream $name 0 @(0, 0, 0) 0 $bad[0] $bad[1]
        if ([BitConverter]::ToUInt32($invalid, 8) -ne 1) { throw 'Invalid integration parameters were not rejected' }
    }
    $afterInvalid = Request $stream $name 0 @(0, 0, 0)
    if (-not [Linq.Enumerable]::SequenceEqual([byte[]]$first, [byte[]]$afterInvalid)) {
        throw 'Connection did not recover after invalid integration parameters'
    }
    $unknown = Request $stream ($name + '-unknown') 0 @(0, 0, 0)
    if ([BitConverter]::ToUInt32($unknown, 8) -ne 1) { throw 'Unknown name was not rejected' }
}
finally { $client.Close() }

$client = [Net.Sockets.TcpClient]::new('127.0.0.1', $Port)
try {
    $stream = $client.GetStream()
    $stream.ReadTimeout = 30000
    $again = Request $stream $name 1 @(5, 0, 0)
    if (-not [Linq.Enumerable]::SequenceEqual([byte[]]$first, [byte[]]$again)) {
        throw 'Re-registration replaced the original seed'
    }
}
finally { $client.Close() }
Write-Output 'Protocol integration, seed and reconnect tests passed'
