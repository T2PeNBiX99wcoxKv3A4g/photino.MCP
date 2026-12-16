using System.Text.Json;

namespace Photino.Mcp.Tools;

/// <summary>One tool and the schema a caller reads before using it.</summary>
internal sealed record ToolSpec(string Name, string Description, JsonElement Schema);

/// <summary>
///     The advertised tool list.
/// </summary>
/// <remarks>
///     Descriptions are written for a caller that has not read this repository: they name the port,
///     the coordinate space and the fact that no operating system input is synthesised, because those
///     are the three things a model gets wrong otherwise.
/// </remarks>
internal static class ToolCatalog
{
    // Fragments, not whole objects: they are spliced into a properties block, so they carry no
    // braces of their own.
    private const string Position = """
                                    "x": { "type": "number", "description": "X in CSS pixels, relative to the page viewport." },
                                    "y": { "type": "number", "description": "Y in CSS pixels, relative to the page viewport." }
                                    """;

    private const string Modifiers = """
                                     "modifiers": {
                                         "description": "Held keys: a bitmask (1 alt, 2 ctrl, 4 meta, 8 shift) or names such as [\"ctrl\", \"shift\"].",
                                         "oneOf": [ { "type": "number" }, { "type": "array", "items": { "type": "string" } } ] }
                                     """;

    private static readonly JsonElement ObjectSchema = Parse("""{ "type": "object", "properties": {} }""");

    /// <summary>Every tool, in the order a session is normally driven.</summary>
    public static readonly ToolSpec[] Tools =
    [
        new("session_targets",
            "List the DevTools targets on a port. A Photino application has one page target per window, "
            + "so this also lists its pickers and dialogs.",
            Parse("""
                  { "type": "object",
                    "properties": { "port": { "type": "integer", "description": "The DevTools port." } },
                    "required": ["port"] }
                  """)),

        new("session_attach",
            "Attach to one page target of a running Photino application. The application must have been "
            + "started with a DevTools port; session_launch does that for you. Reports the page URL and a "
            + "warning when the target is showing a browser error page instead of the app's UI.",
            Parse("""
                  { "type": "object",
                    "properties": {
                      "port": { "type": "integer" },
                      "targetId": { "type": "string", "description": "From session_targets." },
                      "titleContains": { "type": "string", "description": "Case-insensitive window title substring, used when the id is unknown." } },
                    "required": ["port"] }
                  """)),

        new("session_launch",
            "Start a Photino application with a DevTools port and attach to its first window. The port is "
            + "passed through WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS, so the application needs no changes. "
            + "Use port 0 to let the browser pick one and have it discovered.",
            Parse("""
                  { "type": "object",
                    "properties": {
                      "executablePath": { "type": "string" },
                      "arguments": { "type": "array", "items": { "type": "string" } },
                      "workingDirectory": { "type": "string" },
                      "port": { "type": "integer", "description": "0 lets the browser choose." },
                      "titleContains": { "type": "string" },
                      "timeoutSeconds": { "type": "integer", "description": "How long to wait for the port. Default 30." } },
                    "required": ["executablePath"] }
                  """)),

        new("session_info",
            "What is attached right now: target, browser build, page URL and element count.",
            ObjectSchema),

        new("session_detach",
            "Close the connection and forget the target. The session stays usable for a new attach.",
            ObjectSchema),

        new("mouse_move",
            "Hover: move the pointer inside the page without pressing anything. The real cursor does not move.",
            Parse($$"""
                    { "type": "object", "properties": { {{Position}}, {{Modifiers}} }, "required": ["x", "y"] }
                    """)),

        new("mouse_click",
            "Press and release a button at a position. clickCount 2 produces a real double click "
            + "(dblclick), 3 a triple click. Right click produces contextmenu.",
            Parse($$"""
                    { "type": "object",
                      "properties": {
                        {{Position}},
                        "button": { "type": "string", "enum": ["left", "middle", "right", "back", "forward"], "default": "left" },
                        "clickCount": { "type": "integer", "default": 1 },
                        {{Modifiers}} },
                      "required": ["x", "y"] }
                    """)),

        new("mouse_down",
            "Press a button and keep it held; pair it with mouse_up. This is how a drag or a text "
            + "selection starts when the movement has to be interleaved with other calls.",
            Parse($$"""
                    { "type": "object",
                      "properties": {
                        {{Position}},
                        "button": { "type": "string", "enum": ["left", "middle", "right", "back", "forward"], "default": "left" },
                        {{Modifiers}} },
                      "required": ["x", "y"] }
                    """)),

        new("mouse_up",
            "Release a held button at a position.",
            Parse($$"""
                    { "type": "object",
                      "properties": {
                        {{Position}},
                        "button": { "type": "string", "enum": ["left", "middle", "right", "back", "forward"], "default": "left" },
                        {{Modifiers}} },
                      "required": ["x", "y"] }
                    """)),

        new("mouse_drag",
            "Drag with a button held, from one position to another, through intermediate steps so the "
            + "page sees a trajectory instead of a jump. This is a pointer drag; an HTML5 draggable "
            + "element needs the browser's drag interception and is not covered here.",
            Parse($$"""
                    { "type": "object",
                      "properties": {
                        "from": { "type": "object", "properties": { "x": { "type": "number" }, "y": { "type": "number" } }, "required": ["x", "y"] },
                        "to":   { "type": "object", "properties": { "x": { "type": "number" }, "y": { "type": "number" } }, "required": ["x", "y"] },
                        "button": { "type": "string", "enum": ["left", "middle", "right", "back", "forward"], "default": "left" },
                        "steps": { "type": "integer", "description": "Intermediate movements. Default 8.", "default": 8 },
                        "stepDelayMs": { "type": "integer", "default": 16 } },
                      "required": ["from", "to"] }
                    """)),

        new("mouse_wheel",
            "Scroll at a position. Positive deltaY scrolls down, positive deltaX scrolls right.",
            Parse($$"""
                    { "type": "object",
                      "properties": {
                        {{Position}},
                        "deltaX": { "type": "number", "default": 0 },
                        "deltaY": { "type": "number" },
                        {{Modifiers}} },
                      "required": ["x", "y", "deltaY"] }
                    """)),

        new("key_press",
            "Press and release one key, such as Escape, Enter, Tab, a letter or F5.",
            Parse($$"""
                    { "type": "object",
                      "properties": { "key": { "type": "string" }, {{Modifiers}} },
                      "required": ["key"] }
                    """)),

        new("key_down",
            "Hold a key down, for a chord that has to stay held across other calls.",
            Parse($$"""
                    { "type": "object",
                      "properties": { "key": { "type": "string" }, {{Modifiers}} },
                      "required": ["key"] }
                    """)),

        new("key_up",
            "Release a held key.",
            Parse($$"""
                    { "type": "object",
                      "properties": { "key": { "type": "string" }, {{Modifiers}} },
                      "required": ["key"] }
                    """)),

        new("type_text",
            "Insert text as composed characters, the way an input method does. Does not raise individual "
            + "key events, so shortcuts do not fire.",
            Parse("""
                  { "type": "object",
                    "properties": { "text": { "type": "string" } },
                    "required": ["text"] }
                  """)),

        new("click",
            "Click an element by selector: scrolls it into view, refuses when something else covers it, "
            + "and clicks its centre with the same pointer path as mouse_click. Faster and less brittle "
            + "than measuring a point yourself.",
            Parse($$"""
                    { "type": "object",
                      "properties": {
                        "selector": { "type": "string" },
                        "button": { "type": "string", "enum": ["left", "middle", "right", "back", "forward"], "default": "left" },
                        "clickCount": { "type": "integer", "default": 1 },
                        {{Modifiers}} },
                      "required": ["selector"] }
                    """)),

        new("page_eval",
            "Evaluate an expression in the page and return its value. This is the escape hatch for "
            + "reading application state without touching the UI.",
            Parse("""
                  { "type": "object",
                    "properties": { "expression": { "type": "string" } },
                    "required": ["expression"] }
                  """)),

        new("page_shot",
            "Capture the page as a PNG. Works while the window is covered by other windows, because the "
            + "capture comes from the renderer rather than the screen.",
            ObjectSchema),

        new("page_find",
            "Find an element by CSS selector, scroll it into view and report its box and centre, so a "
            + "later click can use coordinates the caller did not have to guess.",
            Parse("""
                  { "type": "object",
                    "properties": { "selector": { "type": "string" } },
                    "required": ["selector"] }
                  """)),

        new("page_navigate",
            "Navigate the attached window to a URL and wait for the new document to finish loading.",
            Parse("""
                  { "type": "object",
                    "properties": {
                      "url": { "type": "string" },
                      "timeoutMs": { "type": "integer", "description": "Default 15000." } },
                    "required": ["url"] }
                  """)),

        new("page_reload",
            "Reload the page, optionally bypassing the cache, and wait for it to finish loading.",
            Parse("""
                  { "type": "object",
                    "properties": {
                      "ignoreCache": { "type": "boolean", "default": false },
                      "timeoutMs": { "type": "integer" } },
                    "required": [] }
                  """)),

        new("page_text",
            "The visible text of an element, or of the whole body when no selector is given. Use this "
            + "instead of page_eval when the assertion is about what a person would read.",
            Parse("""
                  { "type": "object",
                    "properties": {
                      "selector": { "type": "string" },
                      "trim": { "type": "boolean", "default": true },
                      "maxLength": { "type": "integer", "description": "Default 4000." } },
                    "required": [] }
                  """)),

        new("wait_for",
            "Poll until a selector exists, or an expression returns something truthy, then answer. The "
            + "tool to use after an action that starts an asynchronous update.",
            Parse("""
                  { "type": "object",
                    "properties": {
                      "selector": { "type": "string" },
                      "expression": { "type": "string" },
                      "timeoutMs": { "type": "integer", "description": "Default 5000." },
                      "pollMs": { "type": "integer", "description": "Default 100." } },
                    "required": [] }
                  """)),

        new("select_text",
            "Select a range of an element's text without the pointer. Use it when a test needs a "
            + "specific range; a pointer drag over text also selects, but only reaches as far as the "
            + "coordinates tell it.",
            Parse("""
                  { "type": "object",
                    "properties": {
                      "selector": { "type": "string" },
                      "startOffset": { "type": "integer", "default": 0 },
                      "endOffset": { "type": "integer", "description": "-1 selects to the end." } },
                    "required": ["selector"] }
                  """)),

        new("native_windows",
            "List the top-level windows of the attached application process tree, including windows "
            + "that are not part of the webview (a native dialog, a popup menu, a helper window).",
            Parse("""
                  { "type": "object",
                    "properties": { "processId": { "type": "integer", "description": "Defaults to the attached application." } },
                    "required": [] }
                  """)),

        new("native_find",
            "Find a native control by name and control type through UI Automation. This reaches what "
            + "the webview cannot: a shell context menu, a native dialog, a message box.",
            Parse("""
                  { "type": "object",
                    "properties": {
                      "name": { "type": "string", "description": "Substring of the accessible name." },
                      "controlType": { "type": "string", "description": "For example MenuItem, Button, Window." },
                      "processId": { "type": "integer" },
                      "timeoutMs": { "type": "integer" } },
                    "required": [] }
                  """)),

        new("native_click",
            "Invoke a native control found by name, without moving the cursor. Pair it with native_find "
            + "when more than one match is possible.",
            Parse("""
                  { "type": "object",
                    "properties": {
                      "name": { "type": "string" },
                      "controlType": { "type": "string" },
                      "index": { "type": "integer", "description": "Which match to invoke. Default 0." },
                      "processId": { "type": "integer" },
                      "timeoutMs": { "type": "integer" } },
                    "required": ["name"] }
                  """)),

        new("native_menu",
            "List or choose an item of a native popup menu that is currently open (#32768). The "
            + "application's shell context menus are native, so they are outside the webview and this "
            + "is the only way to drive them.",
            Parse("""
                  { "type": "object",
                    "properties": {
                      "action": { "type": "string", "enum": ["list", "click"], "default": "list" },
                      "index": { "type": "integer", "description": "Menu item index for action=click." },
                      "text": { "type": "string", "description": "Menu item text for action=click; wins over index." },
                      "processId": { "type": "integer", "description": "Process owning the menu, when it cannot be guessed." } },
                    "required": [] }
                  """)),

        new("abi_probe",
            "Inspect a Photino.Native library and report its ABI version and record size. Use this when "
            + "'the native library refused the window record' appears: it tells you which build is loaded "
            + "and whether it matches Photino.NET 4.4.x, instead of leaving you to guess.",
            Parse("""
                  { "type": "object",
                    "properties": { "path": { "type": "string", "description": "Path to Photino.Native.dll." } },
                    "required": ["path"] }
                  """)),

        new("selftest",
            "Prove the input path works on this machine: navigates the attached target to a built-in test "
            + "page, performs hover, click, right click, double click, drag, wheel, drag-to-select and a "
            + "word selection by double click, checks that every event arrived with isTrusted true, and "
            + "reports whether the operating system cursor moved. Restores the original page afterwards "
            + "unless restore is false or keepTestPage is true.",
            Parse("""
                  { "type": "object",
                    "properties": {
                      "restore": { "type": "boolean", "description": "Navigate back to the original URL. Default true.", "default": true },
                      "keepTestPage": { "type": "boolean", "description": "Leave the target on the test page. Default false.", "default": false } },
                    "required": [] }
                  """))
    ];

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();
}