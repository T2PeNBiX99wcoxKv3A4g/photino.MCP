using Photino.Mcp.Mcp;
using Photino.Mcp.Tools;

// The server speaks the protocol on stdout and nothing else. Anything a person needs to read about a
// failure is carried in the tool result, or written to stderr when there is no caller to answer.
await using var host = new PhotinoToolHost();

// A diagnostic that does not need a client: it is the fastest way to see what this build advertises.
if (args.Contains("--tools"))
{
    foreach (var tool in host.GetTools())
        Console.WriteLine($"{tool.Name,-16} {tool.Description}");

    return 0;
}

using var cancellation = new CancellationTokenSource();

Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

await McpServer.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), host, cancellation.Token);

return 0;
