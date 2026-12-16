# Photino.MCP

An MCP server that drives a [Photino.NET](https://github.com/TryPhotino/Photino.NET) desktop
application from the outside: move, hover, click, right click, double click, drag, scroll, type,
screenshot — with the user's real mouse and keyboard left alone.

A Photino window is a WebView2 host, so the same server works with both the official Photino.NET and
the maintained [Photino.NET.rs](https://github.com/T2PeNBiX99wcoxKv3A4g/photino.NET.rs) fork
(tested with official 4.0.16 and Photino.NET.rs 4.4.12).

## Why this works

A Photino window is a WebView2 host, so its page is a Chromium target with a DevTools endpoint. The
server speaks the DevTools protocol directly over WebSocket and dispatches input into that one
renderer. The events arrive with `isTrusted` true — the same flag a real mouse produces — while the
operating system cursor never moves and focus is never taken.

The protocol is spoken by hand rather than through an automation library because the Chromium inside
WebView2 is whatever version the machine has. `Input.dispatchMouseEvent` and friends are stable;
version-pinned wrappers are not.

One detail is worth knowing because it is invisible until it matters: while a button is held, the
movement events must **name that button** in their `button` field as well as carrying it in the
`buttons` mask. With `button: "none"` every event still arrives with `e.buttons === 1` and an
application's own drag logic still runs, but Chromium treats the movement as a hover, so a text
selection that a press started is never extended. Measured on WebView2/Chromium 158: the same drag
selects 0 characters one way and 40 the other.

## Requirements

- Windows with the WebView2 runtime (anything that runs a Photino app already has it).
- .NET 11 SDK to build.

## Build

```
dotnet build Photino.MCP.sln -c Release
```

The executable is `bin/Release/net11.0/win-x64/photino-mcp.exe`.

`.\scripts\publish.ps1` produces a single file in `bin\publish`; add `-Standalone` to bundle the
runtime with it, or `-Aot` for a native AOT executable that needs no runtime and starts without JIT.
The AOT build uses no reflection: CDP parameters are serialised through a System.Text.Json
source-generated context and UI Automation is called through raw COM vtables.

## Register with an MCP client

```jsonc
{
  "mcp": {
    "servers": {
      "photino": {
        "type": "local",
        "command": ["G:\\csharp\\Photino.MCP\\bin\\publish\\photino-mcp.exe"]
      }
    }
  }
}
```

`opencode mcp add photino --global -- "<path to photino-mcp.exe>"` writes that entry for you.

## Driving an application

The application only has to be started with a DevTools port. There are two ways:

1. Let the server start it — `session_launch` passes
   `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--remote-debugging-port=<port>` to the child process, so the
   application needs no code changes at all.
2. Start it yourself with the same environment variable and then call `session_attach`.

A Photino application with several windows has one page target per window, so `session_targets` lists
its pickers and dialogs too, and each can be attached separately.

### Example

```
session_launch    { "executablePath": "C:\\app\\app.exe", "port": 0 }
selftest          { }
page_find         { "selector": "[data-file='notes.txt']" }
mouse_click       { "x": 412, "y": 208 }
mouse_click       { "x": 412, "y": 208, "button": "right" }
mouse_drag        { "from": { "x": 412, "y": 208 }, "to": { "x": 760, "y": 430 }, "steps": 12 }
mouse_wheel       { "x": 900, "y": 400, "deltaY": 480 }
page_shot         { }
```

## Tools

| Tool                                | What it does                                                                  |
|-------------------------------------|-------------------------------------------------------------------------------|
| `session_targets`                   | List page targets on a port, one per Photino window                           |
| `session_attach`                    | Attach to one target, by id or window title                                   |
| `session_launch`                    | Start an app with a DevTools port and attach                                  |
| `session_info`                      | What is attached, browser build, page URL, element count                      |
| `session_detach`                    | Close the connection, keep the session usable                                 |
| `mouse_move`                        | Hover                                                                         |
| `mouse_click`                       | Left/middle/right/back/forward, `clickCount` 2 makes a real double click      |
| `mouse_down` / `mouse_up`           | Hold a button across several calls                                            |
| `mouse_drag`                        | Drag with a button held, through intermediate steps                           |
| `mouse_wheel`                       | Scroll horizontally and vertically                                            |
| `click`                             | Click an element by selector, refusing when something covers it               |
| `key_press` / `key_down` / `key_up` | Keyboard, including chords                                                    |
| `type_text`                         | Composed text, as an input method delivers it                                 |
| `page_eval`                         | Evaluate an expression in the page                                            |
| `page_find`                         | Find an element, scroll it into view, report its centre                       |
| `page_text`                         | The visible text of an element, or of the body                                |
| `page_navigate` / `page_reload`     | Go to a URL, or reload and wait for the document                              |
| `wait_for`                          | Poll a selector or an expression until it is true                             |
| `select_text`                       | Select a range of an element's text                                           |
| `page_shot`                         | PNG of the page, even when the window is covered                              |
| `native_windows`                    | Top-level windows of the app, including ones outside the webview              |
| `native_find` / `native_click`      | Find and invoke a native control through UI Automation                        |
| `native_menu`                       | List or choose an item of an open native popup menu                           |
| `abi_probe`                         | Which native Photino build a DLL is, and whether it matches Photino.NET 4.4.x |
| `selftest`                          | Prove the input path works on this machine                                    |

## Self test

`selftest` navigates the attached window to a built-in page and performs hover, click, right click,
double click, drag, wheel, drag-to-select and a word selection by double click. It then checks that
every event arrived with `isTrusted` true, that the drag produced a trajectory and ended in the drop
zone, that the wheel scrolled, that both selection paths selected something, and that the operating
system cursor is exactly where it was before. The page is restored afterwards unless `restore` is
false or `keepTestPage` is true.

This is the tool to run first on a new machine, and the one to quote when someone asks whether a test
can run while they keep using the computer.

## What it cannot do

- **Native chrome.** The title bar, window resizing, message boxes and dialogs sit outside the page. A
  real Win32 popup menu shown with `TrackPopupMenu` is one of them: drive it with `native_menu` rather
  than the pointer. A menu an application builds as an `HMENU` only to read the shell's verbs and then
  draws in the webview is reachable normally — this project's own file manager does exactly that, so
  check before assuming a context menu is native.
- **HTML5 drag and drop.** A `draggable="true"` element needs the browser's drag interception
  (`Input.setInterceptDrags` + `Input.dispatchDragEvent`); `mouse_drag` is a pointer drag.
- **Applications without a debug port.** The port is fixed when the browser environment is created, so
  an already-running instance cannot be retrofitted. Restart it under `session_launch`.
- **Linux and macOS.** WebKitGTK and WKWebView do not speak this protocol. This server is
  Windows/WebView2 only.
- **A debug build whose UI comes from a dev server.** If the application loads its page from Vite and
  the dev server is not running, the target is still there but it is showing the browser's error page.
  `session_attach` reports that as a warning; do not mistake it for a working UI.

## Version note

`abi_probe` exists because of one confusing failure mode: when the managed record size and the native
record size disagree, Photino.NET reports only "the native library refused the window record", which
is the same sentence for a stale library, a wrong record size and a window that failed to create.
`abi_probe` answers which build is loaded and what it expects, without starting the application.
