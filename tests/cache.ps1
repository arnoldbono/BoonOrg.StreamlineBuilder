param([string]$AssemblyPath = "$PSScriptRoot\..\bin\Debug\net10.0\BoonOrg.StreamlineBuilder.dll")
$ErrorActionPreference = 'Stop'
$assembly = (Resolve-Path $AssemblyPath).Path
$output = Split-Path $assembly
$dotnet = (Get-Command dotnet).Source
$dotnetRoot = Split-Path $dotnet
$sdk = (& $dotnet --version).Trim()
$compiler = Join-Path $dotnetRoot "sdk\$sdk\Roslyn\bincore\csc.dll"
$ref = Get-ChildItem (Join-Path $dotnetRoot 'packs\Microsoft.NETCore.App.Ref') -Directory |
    Where-Object { $_.Name -like '10.*' } | Sort-Object Name -Descending | Select-Object -First 1
if (-not $ref) { throw 'The .NET 10 reference pack is required.' }
$references = Get-ChildItem (Join-Path $ref.FullName 'ref\net10.0') -Filter '*.dll' |
    ForEach-Object { '-r:' + $_.FullName }
$name = 'cache-test-' + [guid]::NewGuid().ToString('N')
$testAssembly = Join-Path $output "$name.dll"
$runtimeConfig = Join-Path $output "$name.runtimeconfig.json"
$script = Join-Path ([IO.Path]::GetTempPath()) "$name.i"
try {
    & $dotnet $compiler -nologo -noconfig -nostdlib -nullable:enable -target:exe "-out:$testAssembly" $references "$PSScriptRoot\cache-test.cs"
    if ($LASTEXITCODE -ne 0) { throw 'Cache test compilation failed.' }
    Copy-Item (Join-Path $output 'BoonOrg.StreamlineBuilder.runtimeconfig.json') $runtimeConfig
    & $dotnet $testAssembly $assembly $script "$PSScriptRoot\time-field.i"
    if ($LASTEXITCODE -ne 0) { throw 'Cache test failed.' }
}
finally {
    foreach ($path in @($testAssembly, $runtimeConfig, $script)) {
        if (Test-Path $path) { Remove-Item $path }
    }
}
