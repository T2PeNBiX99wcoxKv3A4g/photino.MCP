# Publishes photino-mcp as one executable.
#
#   .\publish.ps1              -> bin\publish\photino-mcp.exe, needs the .NET 11 runtime
#   .\publish.ps1 -Standalone  -> the same, with the runtime bundled (~70 MB)
#
# A single file matters here because the MCP client stores one path in its configuration, and a
# folder of loose assemblies would make that path depend on the build layout.

[CmdletBinding()]
param(
    [switch]$Standalone,
    [string]$Runtime = 'win-x64',
    [string]$Output = ''
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$out = if ($Output) { $Output } else { Join-Path $root 'bin\publish' }

$arguments = @(
    'publish', (Join-Path $root 'Photino.MCP.csproj'),
    '-c', 'Release',
    '-r', $Runtime,
    '-o', $out,
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=true',
    "-p:SelfContained=$($Standalone.IsPresent.ToString().ToLowerInvariant())",
    '--nologo'
)

if ($Standalone) { $arguments += '-p:PublishTrimmed=false' }

& dotnet @arguments

if ($LASTEXITCODE -ne 0) { throw "publish failed with exit code $LASTEXITCODE" }

$exe = Join-Path $out 'photino-mcp.exe'
if (-not (Test-Path $exe)) { throw "no executable at $exe" }

"{0}  ({1:N1} MB)" -f $exe, ((Get-Item $exe).Length / 1MB)
& $exe --tools | Measure-Object -Line | ForEach-Object { "tools advertised: $($_.Lines)" }
