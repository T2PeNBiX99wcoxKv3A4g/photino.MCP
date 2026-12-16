# Publishes photino-mcp as one executable.
#
#   .\publish.ps1              -> bin\publish\photino-mcp.exe, needs the .NET 11 runtime
#   .\publish.ps1 -Standalone  -> the same, with the runtime bundled (ReadyToRun)
#   .\publish.ps1 -Aot         -> native AOT executable, no runtime needed (~6 MB)
#
# A single file matters here because the MCP client stores one path in its configuration, and a
# folder of loose assemblies would make that path depend on the build layout.

[CmdletBinding()]
param(
    [switch]$Standalone,
    [switch]$Aot,
    [string]$Runtime = 'win-x64',
    [string]$Output = ''
)

$ErrorActionPreference = 'Stop'
if ($Aot -and $Standalone) { throw '-Aot already includes the runtime; use -Aot or -Standalone, not both.' }

$root = Split-Path -Parent $PSScriptRoot
$out = if ($Output) { $Output } else { Join-Path $root 'bin\publish' }
$selfContained = $Standalone -or $Aot

$arguments = @(
    'publish', (Join-Path $root 'Photino.MCP.csproj'),
    '-c', 'Release',
    '-r', $Runtime,
    '-o', $out,
    "-p:SelfContained=$($selfContained.ToString().ToLowerInvariant())",
    '--nologo'
)

if ($Aot) {
    $arguments += '-p:PublishAot=true'
}
else {
    $arguments += '-p:PublishSingleFile=true'
    $arguments += '-p:IncludeNativeLibrariesForSelfExtract=true'
    if ($Standalone) { $arguments += '-p:PublishTrimmed=false' }
}

& dotnet @arguments

if ($LASTEXITCODE -ne 0) { throw "publish failed with exit code $LASTEXITCODE" }

$exe = Join-Path $out 'photino-mcp.exe'
if (-not (Test-Path $exe)) { throw "no executable at $exe" }

"{0}  ({1:N1} MB)" -f $exe, ((Get-Item $exe).Length / 1MB)

# The executable is a WinExe, so PowerShell does not wait for it and a plain pipe would race. Redirect
# and wait explicitly, which also proves stdout still carries the tool list.
$probe = Join-Path $out 'tools.txt'
Start-Process -FilePath $exe -ArgumentList '--tools' -Wait -NoNewWindow `
    -RedirectStandardOutput $probe | Out-Null

$count = (Get-Content $probe | Measure-Object -Line).Lines
Remove-Item $probe -ErrorAction SilentlyContinue
"tools advertised: $count"

if ($count -lt 1) { throw 'the published executable advertised no tools' }
