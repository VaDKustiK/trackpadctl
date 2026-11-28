$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot 'native'
$native = Join-Path $PSScriptRoot 'out/native-ninja'
$cli = Join-Path $PSScriptRoot 'out/cli'
$project = Join-Path $PSScriptRoot 'cli/trackpadctl.csproj'

if ($env:VSCMD_ARG_TGT_ARCH -ne 'x64' -or -not (Get-Command ninja -ErrorAction SilentlyContinue)) {
    throw 'Run from a Visual Studio x64 developer shell with Ninja on PATH.'
}

cmake -S $source -B $native -G Ninja -DCMAKE_BUILD_TYPE=Release
if ($LASTEXITCODE -ne 0) { throw 'CMake configuration failed.' }
cmake --build $native --config Release
if ($LASTEXITCODE -ne 0) { throw 'Native build failed.' }
dotnet build $project -c Release -o $cli
if ($LASTEXITCODE -ne 0) { throw 'CLI build failed.' }
Copy-Item -LiteralPath (Join-Path $native 'trackpadcore.dll') -Destination $cli -Force
