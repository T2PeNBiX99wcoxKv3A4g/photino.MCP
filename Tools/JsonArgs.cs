using System.Text.Json;

namespace Photino.Mcp.Tools;

/// <summary>
///     Typed reads out of the argument object a tool call carries.
/// </summary>
/// <remarks>
///     Tool arguments arrive as whatever JSON the caller produced; a missing field must produce a
///     message a person can act on, not a <see cref="KeyNotFoundException" /> from three frames down.
/// </remarks>
internal sealed class JsonArgs(JsonElement root)
{
    public JsonElement Root { get; } = root;

    public bool Has(string name) => Root.ValueKind == JsonValueKind.Object && Root.TryGetProperty(name, out _);

    public string? String(string name)
    {
        if (!Root.TryGetProperty(name, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => value.ToString()
        };
    }

    public string RequiredString(string name) =>
        String(name) is { Length: > 0 } text
            ? text
            : throw new ToolException($"'{name}' is required and must not be empty.");

    public double? Number(string name)
    {
        if (!Root.TryGetProperty(name, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetDouble(),
            JsonValueKind.String when double.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    public double RequiredNumber(string name) =>
        Number(name) ?? throw new ToolException($"'{name}' is required and must be a number.");

    public int Integer(string name, int fallback) =>
        Number(name) is { } value ? (int)Math.Round(value) : fallback;

    public bool Flag(string name, bool fallback) =>
        Root.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : fallback;

    /// <summary>Reads a <c>{ "x": 1, "y": 2 }</c> object.</summary>
    public Input.ScreenPoint? Point(string name)
    {
        if (!Root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object)
            return null;

        var x = value.TryGetProperty("x", out var px) && px.ValueKind == JsonValueKind.Number ? px.GetDouble() : double.NaN;
        var y = value.TryGetProperty("y", out var py) && py.ValueKind == JsonValueKind.Number ? py.GetDouble() : double.NaN;

        return double.IsNaN(x) || double.IsNaN(y) ? null : new Input.ScreenPoint(x, y);
    }

    public Input.MouseButton Button(string name, Input.MouseButton fallback = Input.MouseButton.Left)
    {
        var text = String(name);

        return text?.ToLowerInvariant() switch
        {
            null or "" => fallback,
            "left" => Input.MouseButton.Left,
            "middle" => Input.MouseButton.Middle,
            "right" => Input.MouseButton.Right,
            "back" => Input.MouseButton.Back,
            "forward" => Input.MouseButton.Forward,
            _ => throw new ToolException($"'{name}' must be one of left, middle, right, back, forward.")
        };
    }

    public Input.InputModifiers Modifiers() => Modifiers("modifiers");

    /// <summary>Accepts either a bitmask number or a list such as <c>["ctrl", "shift"]</c>.</summary>
    public Input.InputModifiers Modifiers(string name)
    {
        if (!Root.TryGetProperty(name, out var value))
            return Input.InputModifiers.None;

        if (value.ValueKind == JsonValueKind.Number)
            return (Input.InputModifiers)value.GetInt32();

        if (value.ValueKind != JsonValueKind.Array)
            return Input.InputModifiers.None;

        var result = Input.InputModifiers.None;

        foreach (var item in value.EnumerateArray())
        {
            result |= (item.GetString() ?? "").ToLowerInvariant() switch
            {
                "alt" => Input.InputModifiers.Alt,
                "ctrl" or "control" => Input.InputModifiers.Control,
                "meta" or "win" or "cmd" => Input.InputModifiers.Meta,
                "shift" => Input.InputModifiers.Shift,
                _ => Input.InputModifiers.None
            };
        }

        return result;
    }
}

/// <summary>A failure that is the caller's fault and reads as a sentence in the tool result.</summary>
internal sealed class ToolException(string message) : Exception(message);
