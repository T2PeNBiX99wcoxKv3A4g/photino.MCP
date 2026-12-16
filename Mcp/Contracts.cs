using System.Text.Json;

namespace Photino.Mcp.Mcp;

/// <summary>One tool as the protocol advertises it.</summary>
public sealed record ToolDescriptor(string Name, string Description, JsonElement InputSchema);

/// <summary>One block of a tool result: text, or an image carried as base64.</summary>
public sealed record ContentBlock
{
    public required string Type { get; init; }
    public string? Text { get; init; }
    public string? Data { get; init; }
    public string? MimeType { get; init; }

    public static ContentBlock FromText(string text) => new()
    {
        Type = "text",
        Text = text
    };

    public static ContentBlock FromImage(byte[] png, string mimeType = "image/png") => new()
    {
        Type = "image",
        Data = Convert.ToBase64String(png),
        MimeType = mimeType
    };
}

/// <summary>What a tool call returns.</summary>
public sealed record ToolCallResult(IReadOnlyList<ContentBlock> Content, bool IsError = false)
{
    public static ToolCallResult Ok(params ContentBlock[] content) => new(content);

    public static ToolCallResult Text(string text) => new([ContentBlock.FromText(text)]);

    public static ToolCallResult Error(string message) => new([ContentBlock.FromText(message)], true);
}

/// <summary>The tools this server offers, and the code that runs them.</summary>
public interface IMcpToolHost
{
    IReadOnlyList<ToolDescriptor> GetTools();

    Task<ToolCallResult> InvokeAsync(string name, JsonElement arguments,
        CancellationToken cancellationToken);
}