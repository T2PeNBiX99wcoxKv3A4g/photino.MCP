namespace Photino.Mcp.Input;

/// <summary>
///     The page and the scripts the input self-test uses to prove that dispatched events reach a real page.
/// </summary>
/// <remarks>
///     <para>
///         Everything here is a string on purpose. The server is a single executable and the page has to be
///         loadable through <c>Page.navigate</c> with a <c>data:</c> URL as well as through
///         <c>LoadRawString</c>, so a file on disk or an embedded resource would only add a packaging step.
///     </para>
///     <para>
///         The page is ASCII only and every hit target has a stable <c>id</c>, so a test can compute a
///         coordinate from <c>getBoundingClientRect</c> instead of hard coding pixels.
///     </para>
/// </remarks>
public static class TestPage
{
    /// <summary>
    ///     The whole page, valid as a <c>data:</c> URL body and as <c>LoadRawString</c> input.
    /// </summary>
    /// <remarks>
    ///     The recorder is part of the page so the page is usable on its own, and <see cref="RecorderScript" />
    ///     is still safe to inject again: it installs itself only once. As a <c>data:</c> URL the body has to
    ///     be percent or base64 encoded, because the inline CSS contains <c>#</c> and a browser would read
    ///     that as the start of the fragment and cut the page off.
    /// </remarks>
    public const string Html = PageStart + "\n<script>\n" + RecorderScript + "\n</script>\n" + PageEnd;

    /// <summary>
    ///     JS that installs the capture phase recorders into <c>window.__t</c>. Idempotent.
    /// </summary>
    /// <remarks>
    ///     Listeners sit on <c>document</c> with <c>capture: true</c> so an event is recorded even when the
    ///     page cancels it or the target stops propagation, and every entry carries <c>isTrusted</c> so a test
    ///     can separate real input from anything a script synthesized.
    /// </remarks>
    public const string RecorderScript = """
                                         (function () {
                                             'use strict';
                                             if (window.__tInstalled) return 'installed';
                                             window.__tInstalled = true;
                                             if (!Array.isArray(window.__t)) window.__t = [];

                                             var watched = { hover: 1, lclick: 1, rclick: 1, dbl: 1, dragsrc: 1, dragdst: 1, scroll: 1, text: 1 };
                                             var pressId = '';

                                             function idOf(el) {
                                                 if (!el || el.nodeType !== 1) return '';
                                                 return el.id || el.tagName.toLowerCase();
                                             }

                                             function push(entry) {
                                                 if (!Array.isArray(window.__t)) window.__t = [];
                                                 window.__t.push(entry);
                                                 drawHud();
                                             }

                                             function drawHud() {
                                                 var hud = document.getElementById('hud');
                                                 if (!hud) return;
                                                 var log = Array.isArray(window.__t) ? window.__t : [];
                                                 var tail = log.slice(-7).map(function (e) {
                                                     return e.ev + (e.id ? '#' + e.id : '') + (e.trusted ? '' : ' [untrusted]');
                                                 });
                                                 hud.textContent = log.length + ' events\n' + tail.join('\n');
                                             }

                                             document.addEventListener('mouseenter', function (e) {
                                                 var id = idOf(e.target);
                                                 if (!watched[id]) return;
                                                 push({ ev: 'mouseenter', id: id, trusted: e.isTrusted, x: e.clientX, y: e.clientY });
                                             }, true);

                                             document.addEventListener('mousedown', function (e) {
                                                 pressId = idOf(e.target);
                                                 push({ ev: 'mousedown', id: pressId, trusted: e.isTrusted, button: e.button,
                                                        buttons: e.buttons, x: e.clientX, y: e.clientY });
                                             }, true);

                                             document.addEventListener('mousemove', function (e) {
                                                 if ((e.buttons & 1) === 0) return;
                                                 push({ ev: 'mousemove', id: idOf(e.target), trusted: e.isTrusted, buttons: e.buttons,
                                                        from: pressId, x: e.clientX, y: e.clientY });
                                             }, true);

                                             document.addEventListener('mouseup', function (e) {
                                                 var target = e.target;
                                                 var overDst = !!(target && target.closest && target.closest('#dragdst'));
                                                 push({ ev: 'mouseup', id: idOf(target), trusted: e.isTrusted, button: e.button,
                                                        buttons: e.buttons, from: pressId, overDst: overDst,
                                                        x: e.clientX, y: e.clientY });
                                                 pressId = '';
                                             }, true);

                                             document.addEventListener('click', function (e) {
                                                 push({ ev: 'click', id: idOf(e.target), trusted: e.isTrusted, detail: e.detail,
                                                        button: e.button, x: e.clientX, y: e.clientY });
                                             }, true);

                                             document.addEventListener('dblclick', function (e) {
                                                 push({ ev: 'dblclick', id: idOf(e.target), trusted: e.isTrusted, detail: e.detail,
                                                        button: e.button, x: e.clientX, y: e.clientY });
                                             }, true);

                                             document.addEventListener('contextmenu', function (e) {
                                                 push({ ev: 'contextmenu', id: idOf(e.target), trusted: e.isTrusted,
                                                        button: e.button, defaultPrevented: e.defaultPrevented,
                                                        x: e.clientX, y: e.clientY });
                                             }, true);

                                             document.addEventListener('wheel', function (e) {
                                                 push({ ev: 'wheel', id: idOf(e.target), trusted: e.isTrusted, deltaX: e.deltaX,
                                                        deltaY: e.deltaY, x: e.clientX, y: e.clientY });
                                             }, true);

                                             document.addEventListener('scroll', function (e) {
                                                 var target = e.target;
                                                 var box = target && target.nodeType === 1 && target.id === 'scroll';
                                                 push({ ev: 'scroll', id: idOf(target), trusted: e.isTrusted,
                                                        top: box ? Math.round(target.scrollTop) : Math.round(window.scrollY),
                                                        left: box ? Math.round(target.scrollLeft) : Math.round(window.scrollX) });
                                             }, true);

                                             document.addEventListener('selectionchange', function (e) {
                                                 var selection = window.getSelection();
                                                 var text = selection ? String(selection) : '';
                                                 push({ ev: 'selectionchange', id: 'text', trusted: e.isTrusted,
                                                        length: text.length, text: text.slice(0, 60) });
                                             }, true);

                                             drawHud();
                                             return 'installed';
                                         })();
                                         """;

    /// <summary>JS expression returning the whole log as JSON, which is what a test asserts on.</summary>
    public const string ReadLogExpression = "JSON.stringify(window.__t)";

    /// <summary>JS expression that empties the log, so each assertion starts from a known state.</summary>
    public const string ResetExpression = "window.__t = []; 'ok'";

    /// <summary>The page up to the recorder: markup, styling and the behaviour the default action test needs.</summary>
    private const string PageStart = """
                                     <!DOCTYPE html>
                                     <html lang="en">
                                     <head>
                                     <meta charset="utf-8">
                                     <title>Photino MCP input test page</title>
                                     <style>
                                         html, body { margin: 0; min-height: 900px; background: #0f1216; color: #d7e0ea;
                                                      font: 12px/1.45 Consolas, "Courier New", monospace; }
                                         body { position: relative; }
                                         .box { position: absolute; display: flex; align-items: center; justify-content: center;
                                                box-sizing: border-box; border: 1px solid #3b4d61; background: #17202a;
                                                text-align: center; -webkit-user-select: none; user-select: none; }
                                         .box:hover { background: #1d2a37; }
                                         #hover { left: 20px; top: 20px; width: 160px; height: 60px; }
                                         #lclick { left: 20px; top: 100px; width: 160px; height: 60px; }
                                         #rclick { left: 20px; top: 180px; width: 160px; height: 60px; }
                                         #dbl { left: 20px; top: 260px; width: 160px; height: 60px; }
                                         #scroll { left: 220px; top: 20px; width: 300px; height: 200px; display: block;
                                                   overflow-y: scroll; text-align: left; }
                                         #scrollinner { padding: 10px 12px; }
                                         #scrollinner p { margin: 0 0 12px 0; }
                                         #text { position: absolute; left: 220px; top: 260px; width: 340px; min-height: 140px;
                                                 margin: 0; padding: 8px 12px; box-sizing: border-box; border: 1px solid #3b4d61;
                                                 background: #131b24; font-size: 14px; line-height: 1.7; }
                                         #dragsrc { left: 20px; top: 360px; width: 100px; height: 100px;
                                                    background: #1b2a21; border-color: #3f6b4d; }
                                         #dragdst { left: 640px; top: 420px; width: 160px; height: 120px;
                                                    background: #2a1b1b; border-color: #6b3f3f; }
                                         #dragdst.over { background: #2f4a33; }
                                         #menu { position: absolute; display: none; z-index: 30; padding: 6px 12px;
                                                 background: #26313d; border: 1px solid #55697f;
                                                 -webkit-user-select: none; user-select: none; }
                                         #hud { position: fixed; right: 8px; top: 8px; width: 340px; max-height: 170px; margin: 0;
                                                padding: 8px 10px; box-sizing: border-box; overflow: hidden; background: #0a0d10;
                                                border: 1px solid #2d3945; font-size: 11px; line-height: 1.4; white-space: pre-wrap;
                                                pointer-events: none; z-index: 40; }
                                     </style>
                                     </head>
                                     <body>
                                     <div id="hover" class="box">hover #hover</div>
                                     <div id="lclick" class="box">click #lclick</div>
                                     <div id="rclick" class="box">right click #rclick</div>
                                     <div id="dbl" class="box">double click #dbl</div>

                                     <div id="scroll" class="box">
                                         <div id="scrollinner">
                                             <p>scrollable box #scroll</p>
                                             <p>line 1 - the wheel must move this box, not the document.</p>
                                             <p>line 2 - a positive deltaY has to scroll down.</p>
                                             <p>line 3 - the recorder keeps every wheel and scroll event.</p>
                                             <p>line 4 - filler so the content is taller than the box.</p>
                                             <p>line 5 - filler so the content is taller than the box.</p>
                                             <p>line 6 - filler so the content is taller than the box.</p>
                                             <p>line 7 - filler so the content is taller than the box.</p>
                                             <p>line 8 - filler so the content is taller than the box.</p>
                                             <p>line 9 - filler so the content is taller than the box.</p>
                                             <p>line 10 - filler so the content is taller than the box.</p>
                                             <p>line 11 - filler so the content is taller than the box.</p>
                                             <p>line 12 - filler so the content is taller than the box.</p>
                                         </div>
                                     </div>

                                     <p id="text">Select this paragraph by dragging across it from the first word to the last word, then
                                         check that the selection changed and that every recorded selectionchange event was trusted. This
                                         text exists only so that a drag has something to cross; it carries no other meaning and no
                                         behaviour of the page depends on it.</p>

                                     <div id="dragsrc" class="box">drag from #dragsrc</div>
                                     <div id="dragdst" class="box">drop on #dragdst</div>

                                     <div id="menu">context menu</div>
                                     <pre id="hud">0 events</pre>

                                     <script>
                                     (function () {
                                         'use strict';
                                         var menu = document.getElementById('menu');
                                         var rclick = document.getElementById('rclick');
                                         var dst = document.getElementById('dragdst');

                                         rclick.addEventListener('contextmenu', function (e) {
                                             e.preventDefault();
                                             menu.style.display = 'block';
                                             menu.style.left = e.clientX + 'px';
                                             menu.style.top = e.clientY + 'px';
                                         });

                                         document.addEventListener('mousedown', function (e) {
                                             if (!menu.contains(e.target)) menu.style.display = 'none';
                                             dst.classList.remove('over');
                                         }, true);

                                         document.addEventListener('mouseup', function (e) {
                                             if (dst.contains(e.target)) dst.classList.add('over');
                                         }, true);
                                     })();
                                     </script>
                                     """;

    /// <summary>Closes the document after the recorder.</summary>
    private const string PageEnd = """
                                   </body>
                                   </html>
                                   """;
}