# Drives photino-mcp.exe over stdin/stdout the way an MCP client does, so the whole path can be
# checked without an editor in the loop.
#
#   .\smoke-test.ps1 -Executable .\bin\Debug\net11.0\photino-mcp.exe
#   .\smoke-test.ps1 -Executable ... -Port 9333 -Tool selftest
#
# The server writes one JSON object per line and nothing else, so this reads replies one line at a
# time and matches them by id. Its diagnostics are left on stderr so they appear in the console.

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Executable,
    [int]$Port = 0,
    [string]$Tool = 'selftest',
    [string]$Arguments = '{}',
    [string]$Steps = '',
    [int]$TimeoutSeconds = 180
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $Executable)) { throw "not found: $Executable" }

$startInfo = [System.Diagnostics.ProcessStartInfo]::new((Resolve-Path $Executable).Path)
$startInfo.RedirectStandardInput = $true
$startInfo.RedirectStandardOutput = $true
$startInfo.RedirectStandardError = $false   # inherited: the server's own log lines show up here
$startInfo.UseShellExecute = $false
$startInfo.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)

$server = [System.Diagnostics.Process]::Start($startInfo)
$server.StandardInput.NewLine = "`n"
$server.StandardInput.AutoFlush = $true

$nextId = 0
$deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)

function Send-Rpc([string]$Method, $Params) {
    $script:nextId++
    $request = [ordered]@{ jsonrpc = '2.0'; id = $script:nextId; method = $Method }
    if ($null -ne $Params) { $request.params = $Params }
    $server.StandardInput.WriteLine(($request | ConvertTo-Json -Depth 20 -Compress))
    return $script:nextId
}

function Read-Reply([int]$Id) {
    while ([DateTime]::UtcNow -lt $deadline) {
        $read = $server.StandardOutput.ReadLineAsync()
        $remaining = $deadline - [DateTime]::UtcNow
        if ($remaining.TotalMilliseconds -le 0) { break }
        if (-not $read.Wait([int]$remaining.TotalMilliseconds)) { break }
        $line = $read.Result
        if ($null -eq $line) { throw "the server closed its output while waiting for reply $Id" }
        if ($line.Trim().Length -eq 0) { continue }
        $reply = $line | ConvertFrom-Json
        if ($reply.id -eq $Id) { return $reply }
    }
    throw "no reply to request $Id within $TimeoutSeconds s"
}

function Show([string]$Label, $Reply) {
    "--- $Label"
    if ($Reply.error) {
        "  error $($Reply.error.code): $($Reply.error.message)"
        return
    }
    if ($null -ne $Reply.result.content) {
        foreach ($block in $Reply.result.content) {
            if ($block.type -eq 'text') { $block.text -split "`n" | ForEach-Object { "  $_" } }
            elseif ($block.type -eq 'image') { "  [image $($block.mimeType), $([math]::Round($block.data.Length / 1024, 1)) KB base64]" }
        }
        if ($Reply.result.isError) { "  (the server reported this as an error)" }
        return
    }
    $Reply.result | ConvertTo-Json -Depth 8
}

try {
    Show 'initialize' (Read-Reply (Send-Rpc 'initialize' @{
        protocolVersion = '2025-06-18'
        capabilities = @{}
        clientInfo = @{ name = 'smoke-test'; version = '1' }
    }))

    $server.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')

    $list = Read-Reply (Send-Rpc 'tools/list' @{})
    "--- tools/list: $($list.result.tools.Count) tools"
    "  " + ($list.result.tools.name -join ', ')

    if ($Port -gt 0) {
        Show "session_attach port $Port" (Read-Reply (Send-Rpc 'tools/call' @{
            name = 'session_attach'
            arguments = @{ port = $Port }
        }))
    }

    if ($Steps.Length -gt 0) {
        foreach ($step in ($Steps | ConvertFrom-Json)) {
            Show "tools/call $($step.name)" (Read-Reply (Send-Rpc 'tools/call' @{
                name = $step.name
                arguments = $step.arguments
            }))
        }
    }
    else {
        Show "tools/call $Tool" (Read-Reply (Send-Rpc 'tools/call' @{
            name = $Tool
            arguments = ($Arguments | ConvertFrom-Json -AsHashtable)
        }))
    }
}
finally {
    if (-not $server.HasExited) { $server.StandardInput.Close() }
    if (-not $server.WaitForExit(5000)) { $server.Kill() }
}
