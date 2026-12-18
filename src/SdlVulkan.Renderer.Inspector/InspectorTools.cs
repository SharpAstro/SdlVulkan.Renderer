using System.ComponentModel;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

using SdlVulkan.Renderer.Inspector.Client;

namespace SdlVulkan.Renderer.Inspector;

/// <summary>
/// MCP tools that bridge an AI agent to a running SDL3+Vulkan app. Discovery resolves
/// which instance to talk to; action tools take an optional <c>instance</c> pid (defaulting to the
/// sole running instance, erroring if ambiguous).
/// </summary>
[McpServerToolType]
public sealed class InspectorTools
{
    [McpServerTool, Description("Discover running Debug-build SDL/Vulkan app instances on the local machine and LAN. Returns one line per instance: pid, app, title, address:port.")]
    public static async Task<string> list_instances(InspectorDiscoveryClient discovery, CancellationToken ct = default)
    {
        const string none = "No debuggable instances found. Is an app running with DebugInspector.Attach, DIR_INSPECTOR=1 and DIR_INSPECTOR_TOKEN set? A trimmed or NativeAOT publish has no inspector unless it was published with -p:DirInspectorSupport=true.";
        var (all, notes) = await discovery.DiscoverWithNotesAsync(ct);
        if (all.Count == 0 && notes.Count == 0) return none;
        var sb = new StringBuilder();
        if (all.Count == 0) sb.AppendLine(none);
        foreach (var i in all)
            sb.AppendLine($"pid={i.Pid}  app={i.App}  title={i.Title ?? "<none>"}  {i.Address}:{i.TcpPort}  proto={i.Proto}");
        // A registry descriptor skipped although its pid runs: most often a reused pid, but on Linux it can be a
        // live app after the wall clock was stepped, so the listing says so rather than hiding it.
        foreach (var note in notes)
            sb.AppendLine($"note: {note}");
        return sb.ToString();
    }

    [McpServerTool, Description("Confirm the inspector is alive and report the app name and protocol version.")]
    public static async Task<string> ping(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        var result = await socket.SendAsync(target, "ping", null, ct);
        // GetRawText, never GetString: since the move onto DebugInspectorCore the reply is an OBJECT, and
        // GetString THROWS on one rather than returning null — so the old `GetString() ?? "pong"` would have
        // turned a healthy ping into an exception. Raw text also renders an older app's bare "pong" fine.
        return result.GetRawText();
    }

    [McpServerTool, Description("Returns the live clickable-region tree (each region's bounds + role + label) plus the app's optional state JSON. The 'label' of a button is the action string used by click_label.")]
    public static async Task<string> describe_ui(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        return (await new InspectorClient(target).DescribeUiAsync(ct)).GetRawText();
    }

    [McpServerTool, Description(
        "Returns the live ARRANGED LAYOUT tree: the FULL DIR.Lib.Layout node tree the app painted this "
        + "frame, not just the clickable subset describe_ui shows. Each node has depth (root=0, pre-order "
        + "so a parent precedes its children), kind (Stack/Dock/Grid/Overlay/Split/Leaf), rect (x/y/w/h), "
        + "axis (Stack/Split), columns (Grid), text+fontSize (Text leaves), fillKey (custom-widget Fill "
        + "leaves), bg (#RRGGBBAA), and hitRole/hitLabel when the node is clickable. Use this to debug "
        + "layout/placement -- clipping, gaps, why a panel is the size it is, nesting -- which describe_ui "
        + "cannot show. Empty if the app draws without the layout DSL.")]
    public static async Task<string> describe_layout(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        return (await new InspectorClient(target).DescribeLayoutAsync(ct)).GetRawText();
    }

    [McpServerTool, Description("Capture a PNG screenshot of the instance's current window frame. With width and height (window pixels) the window is resized first, captured at that size and then put back as it was (maximised, its floating size and position, or minimised with reminimize). A minimized window is restored first, the capture waits for its first presented frame, and the window stays restored unless reminimize is true (the wire reply carries unminimised:true then). If the window presents no frame within a few seconds the call fails at once with 'the window presented no frame: is the display off?'.")]
    public static async Task<ImageContentBlock> screenshot(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        [Description("When the window was minimized and the screenshot restored it, minimize it again after the capture. Default false. No effect on a window that was not minimized.")] bool reminimize = false,
        [Description("Optional client width in WINDOW PIXELS to capture at (give height too). The window is resized, captured, then put back as it was: maximised again, or its old floating size and position. Clamped to the display work area.")] int captureWidth = 0,
        [Description("Optional client height in window pixels; see captureWidth.")] int captureHeight = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        var shot = await new InspectorClient(target).ScreenshotAsync(reminimize, captureWidth, captureHeight, ct);
        var png = shot.Png;
        return ImageContentBlock.FromBytes(png, "image/png");
    }

    [McpServerTool, Description("Synthesize a left mouse click at pixel coordinates (routes through the same input path as a real SDL click). Pass mods to hold a keyboard modifier during the click, e.g. Ctrl for a Ctrl+click, and clicks:2 for a double click. Pass source touch or pen to press as that pointer instead of the mouse.")]
    public static async Task<string> click(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("X pixel coordinate.")] float x,
        [Description("Y pixel coordinate.")] float y,
        [Description("InputModifier name held during the click (None, Ctrl, Shift, Alt, or combos like CtrlShift). Default None. Unrecognised text (Cmd, Super, a typo) is REFUSED rather than treated as None, because a dropped modifier delivers a bare key or click - often a different binding rather than a no-op.")] string mods = "None",
        [Description("Clicks in the run: 1 a single click, 2 a double, 3 a triple. The whole run is delivered the way SDL delivers it -- a double click arrives as a press counted 1 then a press counted 2 -- so a control that does one thing on the single click and another on the double sees both.")] int clicks = 1,
        [Description("Pointer to press as: mouse (default), touch (also finger) or pen, in any case. The app reads it as SdlWindowView.CurrentPointerSource, and a pen also sets PenSeen and fires OnPenSeen as a real one does. Unknown text is REFUSED, nothing is dispatched. An app built on SharpAstro.SdlVulkan before 8.2 ignores it and gets mouse input.")] string source = "mouse",
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        var client = new InspectorClient(target);
        if (IsMouse(source)) await client.ClickAsync(x, y, mods, clicks, ct);
        else await client.ClickAsync(x, y, mods, clicks, source, ct);
        return "ok";
    }

    [McpServerTool, Description("Click the button whose label (ButtonHit action, e.g. 'Tab:Planner') matches. Use describe_ui to see labels. Pass source touch or pen to click as that pointer.")]
    public static async Task<string> click_label(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("The button label / action string to click. This parameter is named 'label'.")] string label = "",
        [Description("Clicks in the run: 1 a single click, 2 a double, 3 a triple. The whole run is delivered the way SDL delivers it -- a double click arrives as a press counted 1 then a press counted 2 -- so a control that does one thing on the single click and another on the double sees both.")] int clicks = 1,
        [Description("Pointer to press as: mouse (default), touch (also finger) or pen, in any case. The app reads it as SdlWindowView.CurrentPointerSource, and a pen also sets PenSeen and fires OnPenSeen as a real one does. Unknown text is REFUSED, nothing is dispatched. An app built on SharpAstro.SdlVulkan before 8.2 ignores it and gets mouse input.")] string source = "mouse",
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(label)) return MissingArg("click_label", "label",
            "A ButtonHit action string as describe_ui reports it, e.g. 'Tab:Planner'.");

        var target = await ResolveAsync(discovery, instance, ct);
        var result = await socket.SendAsync(target, "clickLabel", Json.Obj(WithSource(source, ("label", label), ("clicks", clicks))), ct);
        return result.GetString() ?? "ok";
    }

    [McpServerTool, Description("Inject a key press through the SAME path as a real SDL keypress, so it reaches a focused text field / search box (e.g. Enter commits an open search). Key is a DIR.Lib InputKey name (see the key param). Mods is None/Ctrl/Shift/Alt or a combo like CtrlShift / 'Ctrl+Alt'.")]
    public static async Task<string> press_key(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("InputKey name: Enter, Escape, Tab, Space, Backspace, Delete, Up/Down/Left/Right, Home/End, F1-F12, A-Z, D0-D9, Plus/Minus/Period/Comma/etc. Aliases accepted: Return=Enter, Esc=Escape, ArrowUp/Down/Left/Right, Spacebar=Space, 0-9=D0-D9. This parameter is named 'key'.")] string key = "",
        [Description("Modifier(s) held: None, Ctrl, Shift, Alt, or a combo like CtrlShift / 'Ctrl+Alt'. Default None. Unrecognised text (Cmd, Super, a typo) is REFUSED rather than treated as None, because a dropped modifier delivers a bare key or click - often a different binding rather than a no-op.")] string mods = "None",
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(key)) return MissingArg("press_key", "key",
            "A DIR.Lib InputKey name such as Enter, Escape, Tab, Up, F9 or A. Modifiers belong in 'mods'.");

        var target = await ResolveAsync(discovery, instance, ct);
        await new InspectorClient(target).PressKeyAsync(key, mods, ct);
        return "ok";
    }

    [McpServerTool, Description("Inject a text-input string (as if typed). Goes to the focused text field, if any.")]
    public static async Task<string> type_text(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Text to inject. This parameter is named 'text'.")] string text = "",
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        if (text.Length == 0) return MissingArg("type_text", "text",
            "The string to inject, as if typed. A key that is not a character (Enter, Escape, an arrow) goes through press_key.");

        var target = await ResolveAsync(discovery, instance, ct);
        await new InspectorClient(target).TypeTextAsync(text, ct);
        return "ok";
    }

    [McpServerTool, Description("Synthesize a mouse-wheel scroll at pixel (x, y), routed through the same path as a real SDL wheel event. scrollY > 0 is wheel-up (zoom IN in most views, e.g. the sky map / FITS viewer); negative zooms out. The view zooms around (x, y). Magnitude ~1 per notch. Pass mods to hold a modifier during the tick -- a wheel gesture usually means something ELSE with one held (Ctrl zooms, Shift scrolls sideways), and those readings are unreachable any other way.")]
    public static async Task<string> scroll(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("X pixel coordinate (the view zooms around this point).")] float x,
        [Description("Y pixel coordinate.")] float y,
        [Description("Wheel delta: positive = up / zoom-in, negative = down / zoom-out. ~1 per notch.")] float scrollY,
        [Description("InputModifier held during the tick (None, Ctrl, Shift, Alt, or combos like CtrlShift). Default None. Unrecognised text (Cmd, Super, a typo) is REFUSED rather than treated as None, because a dropped modifier delivers the unmodified gesture - often a different action rather than a no-op.")] string mods = "None",
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        var result = await socket.SendAsync(target, "scroll", Json.Obj(("x", x), ("y", y), ("scrollY", scrollY), ("mods", mods)), ct);
        return result.GetString() ?? "ok";
    }

    [McpServerTool, Description("Synthesize a left-button press-drag-release from (x1,y1) to (x2,y2) -- e.g. to pan the sky map or FITS viewer. Emits interpolated motion events between the endpoints so integrate-per-move pan handlers see a smooth path, not a teleport. Pass mods to hold a modifier during the drag. Pass source touch or pen to drag as that pointer.")]
    public static async Task<string> drag(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Start X pixel.")] float x1,
        [Description("Start Y pixel.")] float y1,
        [Description("End X pixel.")] float x2,
        [Description("End Y pixel.")] float y2,
        [Description("InputModifier held during the drag (None, Ctrl, Shift, Alt, or combos like CtrlShift). Default None. Unrecognised text (Cmd, Super, a typo) is REFUSED rather than treated as None, because a dropped modifier delivers a bare key or click - often a different binding rather than a no-op.")] string mods = "None",
        [Description("Interpolated motion events between start and end (1-64). Default 8.")] int steps = 8,
        [Description("Pointer to press as: mouse (default), touch (also finger) or pen, in any case. The app reads it as SdlWindowView.CurrentPointerSource, and a pen also sets PenSeen and fires OnPenSeen as a real one does. Unknown text is REFUSED, nothing is dispatched. An app built on SharpAstro.SdlVulkan before 8.2 ignores it and gets mouse input.")] string source = "mouse",
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        var client = new InspectorClient(target);
        if (IsMouse(source)) await client.DragAsync(x1, y1, x2, y2, mods, steps, ct);
        else await client.DragAsync(x1, y1, x2, y2, mods, steps, source, ct);
        return "ok";
    }

    [McpServerTool, Description("Move the pointer from (x1,y1) to (x2,y2) with NO button held -- HOVER, not a drag. Emits interpolated motion events between the endpoints. This is the only verb that can reach hover-driven behaviour: a hover highlight, a tooltip, a cursor change, a readout that tracks the pointer. click / drag / press_hold all arrive with a button DOWN, so none of them can drive it. Pass source touch or pen to hover as that pointer.")]
    public static async Task<string> move(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Start X pixel.")] float x1,
        [Description("Start Y pixel.")] float y1,
        [Description("End X pixel.")] float x2,
        [Description("End Y pixel.")] float y2,
        [Description("Interpolated motion events between start and end (1-64). Default 8. More steps matter for anything that integrates per event rather than reading the latest position.")] int steps = 8,
        [Description("Modifier(s) held while moving (None, Ctrl, Shift, Alt, or combos like CtrlShift), carried on every motion event as a held key is -- for a hover that answers to a key. Default None.")] string mods = "None",
        [Description("Pointer to press as: mouse (default), touch (also finger) or pen, in any case. The app reads it as SdlWindowView.CurrentPointerSource, and a pen also sets PenSeen and fires OnPenSeen as a real one does. Unknown text is REFUSED, nothing is dispatched. An app built on SharpAstro.SdlVulkan before 8.2 ignores it and gets mouse input.")] string source = "mouse",
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        var client = new InspectorClient(target);
        if (IsMouse(source)) await client.MoveAsync(x1, y1, x2, y2, steps, mods, ct);
        else await client.MoveAsync(x1, y1, x2, y2, steps, mods, source, ct);
        return "ok";
    }

    [McpServerTool, Description("Synthesize a left-button PRESS-AND-HOLD at (x, y): mouse-down, hold the button for `seconds` while the app KEEPS RENDERING (so hold-duration logic -- long-press, hold-to-repeat, charge-up -- ticks through the hold), then mouse-up. The hold runs on the app's per-frame command pump; it does NOT block the render thread. Returns after the hold completes. Use this instead of drag for a stationary timed press; use drag for movement. Pass source touch or pen to hold as that pointer (the release carries it too).")]
    public static async Task<string> press_hold(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("X pixel.")] float x,
        [Description("Y pixel.")] float y,
        [Description("Hold duration in seconds (0.05-300). Note: very long holds may hit the MCP client's own tool-call timeout.")] double seconds = 1.0,
        [Description("InputModifier held during the press (None, Ctrl, Shift, Alt, or combos like CtrlShift). Default None. Unrecognised text (Cmd, Super, a typo) is REFUSED rather than treated as None, because a dropped modifier delivers a bare key or click - often a different binding rather than a no-op.")] string mods = "None",
        [Description("Pointer to press as: mouse (default), touch (also finger) or pen, in any case. The app reads it as SdlWindowView.CurrentPointerSource, and a pen also sets PenSeen and fires OnPenSeen as a real one does. Unknown text is REFUSED, nothing is dispatched. An app built on SharpAstro.SdlVulkan before 8.2 ignores it and gets mouse input.")] string source = "mouse",
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        var result = await socket.SendAsync(target, "pressHold", Json.Obj(WithSource(source, ("x", x), ("y", y), ("mods", mods), ("seconds", seconds))), ct);
        return result.GetString() ?? "ok";
    }

    [McpServerTool, Description("Minimize (iconify) the instance's window. While minimized the app idles its render loop (~0% CPU/GPU, no frames), so this is the way to verify idle-on-minimize behaviour unattended. Other inspector commands (ping, describe, restore) still work while minimized, and screenshot restores the window itself to capture (pass reminimize:true to put it back). Use restore to bring it back.")]
    public static async Task<string> minimize(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        var result = await socket.SendAsync(target, "minimize", null, ct);
        return result.GetString() ?? "ok";
    }

    [McpServerTool, Description("Resize the instance's window so its client area is width x height in WINDOW PIXELS (the pixels the app renders, converted to window coordinates through the display's pixel density). A maximized window is un-maximized first, the size is clamped to the display work area, and the call answers once a frame at that size has been presented: {width,height,clamped}. The window stays at the new size (use restore or maximize to change it back); screenshot with width/height puts the window back by itself.")]
    public static async Task<string> resize(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Client width in window pixels.")] int width,
        [Description("Client height in window pixels.")] int height,
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        var r = await new InspectorClient(target).ResizeAsync(width, height, ct);
        return $"{{\"width\":{r.Width},\"height\":{r.Height},\"clamped\":{(r.Clamped ? "true" : "false")}}}";
    }

    [McpServerTool, Description("Maximize the instance's window to fill the screen (work area).")]
    public static async Task<string> maximize(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        var result = await socket.SendAsync(target, "maximize", null, ct);
        return result.GetString() ?? "ok";
    }

    [McpServerTool, Description("Restore the instance's window to its floating (un-minimized / un-maximized) size and position. Un-minimizes a window that minimize iconified, and rendering resumes immediately.")]
    public static async Task<string> restore(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        await new InspectorClient(target).RestoreAsync(ct);
        return "ok";
    }

    [McpServerTool, Description("Read the app's rolling-average frame time in milliseconds (the EWMA that drives the frame.slow diagnostic) plus the slow-frame floor. Measure jank numerically: sample this, drive a pan/zoom (ideally via batch so frames render between steps), sample again. Returns {avgFrameMs, slowFrameFloorMs}.")]
    public static async Task<string> frame_stats(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        var r = await new InspectorClient(target).FrameStatsAsync(ct);
        return Json.Obj(("avgFrameMs", r.AvgFrameMs), ("slowFrameFloorMs", r.SlowFrameFloorMs));
    }

    [McpServerTool, Description(
        "Read the Vulkan validation-layer report: whether validation and synchronization validation are "
        + "enabled, running counts of total validation messages and SYNC-HAZARD messages, and the most "
        + "recent messages (capped). Use it to check for GPU correctness / synchronization hazards -- the "
        + "class of bug behind GPU wedges -- after driving the app (open a document, pan/zoom). syncHazards "
        + "> 0 means a read/write ordering hazard was recorded. Returns {enabled, syncValidation, "
        + "totalMessages, syncHazards, recent[]}. Everything is zero/false unless the app runs with the "
        + "validation layer installed AND enabled (SDLVK_VALIDATION=1, in any build; sync validation also "
        + "needs SDLVK_SYNC_VALIDATION=1).")]
    public static async Task<string> validation_report(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        return (await new InspectorClient(target).ValidationReportAsync(ct)).GetRawText();
    }

    [McpServerTool, Description(
        "FAKE a GPU wedge in a DEBUG app, to drive its recovery paths on a healthy GPU. Nothing is sent to "
        + "the GPU: while a fault is armed each vkQueueSubmit on the window's device is answered with the "
        + "fault INSTEAD of submitting, which is what a rejected submit does on the real driver too. Modes: "
        + "'reject' returns VK_ERROR_INITIALIZATION_FAILED (the Qualcomm Adreno's answer after an engine "
        + "reset) for the next 'count' submits, or every submit until cleared when count is 0 -- three in a "
        + "row escalate to the event loop's mid-frame recovery, and repeated recoveries raise the host's "
        + "OnRenderDegraded; 'lost' returns VK_ERROR_DEVICE_LOST from every submit, which the loop treats as "
        + "terminal: the host's OnGpuWedged runs and the event loop STOPS, as it would on a real loss. A host "
        + "that runs the loop again keeps the window inert but closable (no frame, so no screenshot), and this "
        + "inspector answers again once it does; 'clear' disarms; 'status' (default) only reads. The renderer's log lines in "
        + "reply are the real ones, preceded by a Warning that the fault was injected. Returns {armed, "
        + "deviceLost, rejectsRemaining (null = until cleared), fakedResults, contextDeviceLost, "
        + "lastFrameSubmitted, ledger}.")]
    public static async Task<string> gpu_fault(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("reject | lost | clear | status (default).")] string mode = "status",
        [Description("For reject: how many submits to reject; 0 = every submit until cleared.")] int count = 0,
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        var result = await socket.SendAsync(target, "gpuFault",
            Json.Obj(("mode", mode), ("count", count > 0 ? count : null)), ct);
        return result.GetRawText();
    }

    [McpServerTool, Description(
        "Render-thread watchdog: is the app's RENDER THREAD pumping or wedged? The inspector executes "
        + "EVERY command (including ping) ON the render thread, so a ping that round-trips proves the "
        + "render loop completed a frame and drained its queue; a ping that does NOT return within the "
        + "short budget means the render thread is blocked (a hang / Not-Responding) even though the "
        + "process is still alive. Returns ALIVE (with round-trip ms) / BLOCKED / DEAD -- and on BLOCKED "
        + "the exact dotnet-stack command to capture the frozen frame. Set watchSeconds>0 to poll until "
        + "it wedges (or the window elapses still-alive) in a single call -- the lightweight watchdog. "
        + "Use this, not screenshot/describe, to decide IF the render thread is stuck (those also block "
        + "when it is).")]
    public static async Task<string> render_liveness(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Per-ping budget in milliseconds before declaring the render thread blocked (default 1500).")] int timeoutMs = 1500,
        [Description("If > 0, poll repeatedly for up to this many seconds, returning as soon as the render thread blocks (or the window elapses still-alive). 0 = a single probe.")] double watchSeconds = 0,
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        var budget = TimeSpan.FromMilliseconds(Math.Clamp(timeoutMs, 100, 10_000));

        if (watchSeconds <= 0)
            return FormatLiveness(await socket.ProbeRenderAsync(target, budget, ct), target);

        // Watch mode: poll until it wedges/dies or the window elapses. One round-trip per budget, so the
        // poll cadence naturally backs off to the budget length; the call returns the moment it flips.
        var end = DateTime.UtcNow.AddSeconds(Math.Clamp(watchSeconds, 1, 600));
        var probes = 0;
        while (DateTime.UtcNow < end)
        {
            var r = await socket.ProbeRenderAsync(target, budget, ct);
            probes++;
            if (r.Status != RenderLiveness.Alive)
                return $"{FormatLiveness(r, target)} (after {probes} probe(s))";
            await Task.Delay(budget, ct);
        }
        return $"ALIVE: render thread stayed responsive for ~{watchSeconds:F0}s ({probes} probes, pid {target.Pid})";
    }

    private static string FormatLiveness(RenderProbeResult r, InspectorInstance target) => r.Status switch
    {
        RenderLiveness.Alive => $"ALIVE: {r.Detail} in {r.RttMs:F0} ms (pid {target.Pid})",
        RenderLiveness.Blocked => $"BLOCKED: {r.Detail} (pid {target.Pid}). Capture the frozen frame: dotnet-stack report -p {target.Pid}",
        RenderLiveness.Dead => $"DEAD: {r.Detail} (pid {target.Pid})",
        _ => $"{r.Status}: {r.Detail} (pid {target.Pid})",
    };

    [McpServerTool, Description(
        "Run a SEQUENCE of inspector actions in ONE round-trip, one per rendered frame -- a real "
        + "frame renders between steps, so e.g. a zoom takes effect before the next step reads "
        + "state. Returns a JSON array of per-step result fragments (same shape each tool returns "
        + "individually). Prefer this over many separate calls: it avoids per-call latency and "
        + "drives deterministic measurement sequences. Each step is {\"method\":\"...\",\"params\":{...}} "
        + "where method is one of key, click, clickLabel, text, scroll, drag, move, frameStats, describe, "
        + "screenshot, postSignal, signals, ping, or 'wait' with params {\"frames\":N} to idle N rendered "
        + "frames (e.g. to let async work settle). click, clickLabel, drag and move take an optional params.source: "
        + "mouse, touch or pen; unknown text is refused. Nested batch is not allowed. NOTE: a 'screenshot' step returns raw "
        + "rgba+gzip JSON, not an image -- use the standalone screenshot tool when you want the picture.")]
    public static async Task<string> batch(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("JSON array of steps. Example: [{\"method\":\"key\",\"params\":{\"key\":\"Minus\"}},{\"method\":\"wait\",\"params\":{\"frames\":3}},{\"method\":\"describe\"}] -- this parameter is named 'stepsJson', and it takes that array as a STRING.")] string stepsJson = "",
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(stepsJson)) return MissingArg("batch", "stepsJson",
            "The step array as a JSON STRING, each element {\"method\":\"...\",\"params\":{...}}. It is not called "
            + "'steps', and a step is keyed 'method', not 'op'. Example: "
            + "[{\"method\":\"click\",\"params\":{\"x\":10,\"y\":20}},{\"method\":\"describe\"}].");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(stepsJson);
        }
        catch (JsonException ex)
        {
            return $"error: 'stepsJson' is not valid JSON ({ex.Message}). Pass the step array as a JSON string.";
        }

        // Returned rather than thrown, for the reason MissingArg gives: a throw from here reaches the caller
        // as the same detail-free invocation error a binder failure does, so a malformed array and an absent
        // one would be indistinguishable from the tool simply not working.
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return "error: 'stepsJson' must be a JSON ARRAY of {method, params} steps, not a "
                    + $"{doc.RootElement.ValueKind}. A single step still goes in an array.";
            }

            var target = await ResolveAsync(discovery, instance, ct);
            var result = await socket.SendAsync(target, "batch", Json.Obj(("steps", doc.RootElement)), ct);
            return result.GetRawText();
        }
    }

    [McpServerTool, Description("List the named signals this instance accepts via post_signal.")]
    public static async Task<string> list_signals(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        var target = await ResolveAsync(discovery, instance, ct);
        return (await new InspectorClient(target).SignalsAsync(ct)).GetRawText();
    }

    [McpServerTool, Description("Post a named signal to the instance's app bus. Name must be one of list_signals. Args is a JSON object passed to the signal factory.")]
    public static async Task<string> post_signal(InspectorDiscoveryClient discovery, InspectorSocketClient socket,
        [Description("Signal name (see list_signals). This parameter is named 'name'.")] string name = "",
        [Description("Signal arguments as a JSON object, e.g. {\"includeFake\":true}. Default {}.")] string argsJson = "{}",
        [Description("Target instance pid (0 = the only running instance).")] int instance = 0,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return MissingArg("post_signal", "name",
            "One of the signals list_signals reports. The only other parameter is the optional 'argsJson' -- "
            + "neither of them is called 'signal' or 'json'.");

        JsonDocument argsDoc;
        try
        {
            argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
        }
        catch (JsonException ex)
        {
            return $"error: 'argsJson' is not valid JSON ({ex.Message}). Pass a JSON object, e.g. {{\"includeFake\":true}}.";
        }

        using (argsDoc)
        {
            var result = await socket.SendAsync(target: await ResolveAsync(discovery, instance, ct),
                "postSignal", Json.Obj(("name", name), ("args", argsDoc.RootElement)), ct);
            return result.GetString() ?? "queued";
        }
    }

    // ---------------- helpers ----------------

    // Mouse is the default and is sent as no source at all, so a call without the argument keeps its wire shape.
    private static bool IsMouse(string? source)
        => string.IsNullOrWhiteSpace(source) || source.Trim().Equals("mouse", StringComparison.OrdinalIgnoreCase);

    // The fields, plus the source only when it is not mouse: the field is left out, never sent as null.
    private static (string Name, object? Value)[] WithSource(string? source, params (string Name, object? Value)[] fields)
        => IsMouse(source) ? fields : [.. fields, ("source", source)];

    /// <summary>
    /// The reply for an argument a tool cannot work without.
    /// <para>
    /// <b>Why these are checked here rather than declared as required parameters.</b> A required MCP
    /// parameter that is not supplied -- or, far more often, is supplied under a NEIGHBOURING key -- fails
    /// inside the SDK argument binder before any of this file runs. All that comes back is
    /// "An error occurred invoking &lt;tool&gt;", which carries no detail because by then there is nothing
    /// left that could supply any. It reads exactly like a broken tool, and it has been taken for one: a
    /// batch call that spelled the parameter `steps` instead of `stepsJson` was written off as the tool
    /// being unavailable, and the app behaviour it would have driven was reported as unreachable.
    /// </para>
    /// <para>
    /// So every such parameter is DEFAULTED and checked here instead. That gives up a schema-level
    /// guarantee in exchange for an error the caller can act on, which is the better trade for tools driven
    /// by an agent that never sees a stack trace. The message names the expected key, because guessing the
    /// key wrong -- not omitting it -- is the failure that actually happens.
    /// </para>
    /// </summary>
    private static string MissingArg(string tool, string parameter, string expected)
        => $"error: {tool} requires a '{parameter}' argument. {expected}";

    // One resolution for the client and the sidecar: InspectorClient.Resolve. Its InspectorException (none,
    // unknown pid, several with pid 0) reaches the caller as the server's own text through InspectorErrorFilter.
    private static async Task<InspectorInstance> ResolveAsync(InspectorDiscoveryClient discovery, int pid, CancellationToken ct)
        => InspectorClient.Resolve(await discovery.DiscoverAsync(ct), pid);
}

/// <summary>
/// The SDK replaces an ordinary exception from a tool with "An error occurred invoking '&lt;tool&gt;'." and keeps
/// the text only for an <see cref="ModelContextProtocol.McpException"/>. This ONE call-tool filter (registered once in Program) turns
/// the failures a tool can meet into an error result carrying the real message, so no tool needs its own
/// try/catch and the agent sees why (e.g. "'screenshot' is already in progress", "pass a pid").
/// </summary>
public static class InspectorErrorFilter
{
    public static McpRequestFilter<CallToolRequestParams, CallToolResult> Create()
        => next => async (context, ct) =>
        {
            try
            {
                return await next(context, ct);
            }
            catch (Exception ex) when (ex is InspectorException or System.IO.IOException
                or System.Net.Sockets.SocketException or TimeoutException)
            {
                return Failure(ex);
            }
        };

    /// <summary>The error result for <paramref name="ex"/>: the server's own message, flagged as an error.</summary>
    public static CallToolResult Failure(Exception ex) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = ex.Message }],
    };
}
