using Microsoft.Extensions.Logging;
using System.Diagnostics;
using DIR.Lib;
using Vortice.Vulkan;
using static SDL3.SDL;

namespace SdlVulkan.Renderer;

/// <summary>
/// SDL3+Vulkan event loop with idle suppression, swapchain recovery, and font-atlas dirty handling.
/// Drives one or more windows: each window is an <see cref="SdlWindowView"/> (window + renderer +
/// callbacks), and every SDL event is routed to the matching view by <see cref="SdlVulkanWindow.WindowId"/>.
/// <para>
/// For a single window, use the <see cref="SdlEventLoop(SdlVulkanWindow, VkRenderer)"/> constructor and
/// set callbacks on the loop directly — those forward to the one "primary" view. For multiple windows,
/// build the loop with the parameterless constructor and call <see cref="AddWindow"/>, setting callbacks
/// on the returned view.
/// </para>
/// </summary>
public sealed class SdlEventLoop : IShutdownDrainLoop
{
    // windowID -> view, plus a stable iteration list (render order, also survives dict churn).
    private readonly Dictionary<uint, SdlWindowView> _views = new();
    private readonly List<SdlWindowView> _viewList = new();
    private readonly SdlWindowView? _primary; // set by the single-window convenience ctor
    private bool _running;

    // GPU fence-timeout handling (see RenderView's catch). A late fence is retried NON-destructively
    // on this cadence — the context has switched to short fence polls after the first timeout, so each
    // attempt is nearly free and the loop keeps dispatching SDL events in between (the window stays
    // responsive, movable, and closable while the GPU catches up). Only when the fence stays stuck for
    // the full escalation window (the never-signaling-fence case) does the loop fall through to the
    // destructive sync+swapchain rebuild.
    private const int FenceRetryBackoffMs = 50;
    private const long FenceEscalateMs = 2500;

    // Sacrificial-recovery bounds for the stuck-fence path. On a truly hung GPU the driver can block
    // INSIDE the teardown entry points (observed on Adreno, 2026-07-10 dump: RecoverFromGpuError →
    // CleanupSwapchain → vkFreeMemory never returned; the render thread froze permanently). So the
    // stuck-fence recovery runs on a background task the render thread only POLLS: past the deadline
    // the task is abandoned (a leaked thread, which may be blocked on a dead device OR merely slow --
    // see VulkanContext.Abandon, which is what makes the second case safe) and the loop exits cleanly
    // via OnGpuWedged instead of freezing. The escalation limit bounds the stuck→recover→stuck ping-pong:
    // that many stuck escalations without one clean frame in between = the device isn't coming back.
    private const long GpuWedgeRecoveryDeadlineMs = 4000;
    private const int GpuStuckEscalationLimit = 3;

    // After this many swapchain recoveries in quick succession (each within 1s of the previous) the
    // recovery clearly isn't sticking — the workload keeps re-wedging the GPU. Fire OnRenderDegraded
    // so the app can shed load (switch to a cheap view, reset a runaway). 2 => the 3rd quick recovery.
    private const int RenderDegradedStreakThreshold = 2;

    // A device that keeps refusing work is dead, whatever it answers. The mid-frame recovery had no end:
    // with every submit rejected (the Adreno X1-85 after an engine reset, faked with GpuFaultInjection)
    // it rebuilt sync and swapchain about 1.8 times a second, forever, over a frozen window, and the
    // recover streak could not bound it because its own backoff reaches the 1 s gap that resets the
    // streak. So recoveries are counted since the last CLEAN frame, from the first failure after it, and
    // both bounds must be met: enough attempts that it is not one bad moment, over long enough that the
    // load-shed request (fired at the third quick recovery) has had its chance to make the frame cheap.
    // About 5 s at the measured rate; the driver's own transient (two rejections, then work resumes)
    // never reaches a recovery at all. Only a REFUSAL counts (VK_ERROR_INITIALIZATION_FAILED, what the
    // rejected submits and a refused one-shot throw): an error the app causes every frame, an image too
    // large to allocate say, is a bug to report, not a dead device, and must not end the process.
    private const int DeadDeviceRecoveryLimit = 8;
    private const long DeadDeviceWindowMs = 5000;

    // SDLVK_FRAME_LOG=1: one line for every frame drawn, in every build, which is what measures a frame
    // rather than catching a spike (frame.slow below fires only on one). Read once; off, it costs a
    // branch a frame.
    private static readonly bool FrameLog = Environment.GetEnvironmentVariable("SDLVK_FRAME_LOG") is "1" or "true";

    private static void LogFrame(SdlWindowView v, double frameMs, double beginMs, double hooksMs, double renderMs,
        double endMs)
    {
        var ctx = v.Renderer.Context;
        var gpuMs = ctx.LastGpuFrameMs;
        SdlVulkanLog.Logger.FrameTiming(v.Window.WindowId, ctx.FramesBegun, frameMs, beginMs, hooksMs, renderMs, endMs,
            ctx.LastGpuFrameOrdinal, double.IsFinite(gpuMs) ? gpuMs : 0, ctx.DescribeLastGpuSections(),
            // What the present named as changed (VulkanContext.PresentRegion.cs): the rectangle, or the whole image.
            ctx.LastPresentRegion is { } r ? $"{r.offset.x},{r.offset.y} {r.extent.width}x{r.extent.height}" : "whole");
    }

    // A rolling average of real frame time (BeginFrame->EndFrame), kept in every build for the inspector's
    // frameStats (two doubles of arithmetic a frame, no allocation). In DEBUG it also drives the [rdiag]
    // frame.slow line: a threshold on top of it, so ANY stall (atlas evict/grow drain, heavy tessellation, a
    // present hitch) logs. Shared across windows.
    private double _frameAvgMs;
    private const double SlowFrameFloorMs = 40;  // stay quiet below this: normal frames don't log
#if DEBUG
    private const double SlowFrameFactor = 3;    // flag a spike that's >3x the rolling average...
    private const double HardStallMs = 150;      // ...or any outright freeze, regardless of average
#endif

    /// <summary>Rolling average real frame time (ms) — the EWMA that drives the frame.slow log.
    /// Exposed for the DebugInspector's frameStats command so jank can be measured numerically.</summary>
    internal double DebugFrameAvgMs => _frameAvgMs;

    /// <summary>The floor below which frames are considered normal (no slow-frame log).</summary>
    internal static double DebugSlowFrameFloorMs => SlowFrameFloorMs;

    /// <summary>The clock every caret blink decision reads (frame pacing and backoff stay on the Stopwatch). Injectable for tests.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <inheritdoc cref="SdlWindowView.Ui"/>
    public WindowUiSettings? Ui { get => Primary.Ui; set => Primary.Ui = value; }

    /// <summary>
    /// Opt-in, off by default, desktop only: when a window is hidden or minimized the loop calls
    /// <see cref="VkRenderer.Trim"/> for its view (atlas pages, Slug store, vertex ring, swapchain released) and draws
    /// nothing for it; Shown / Restored re-arms a redraw and the next frame begin rebuilds what was released. An Exposed,
    /// a resize or focus gained while the window's flags say it is on screen ends the trim too, so a show event that went
    /// missing never leaves the view dark. The window event itself is the trigger: no timer, no polling. Android keeps
    /// its own surface-loss path.
    /// </summary>
    public bool TrimWhenHidden { get; set; }

    /// <summary>Multi-window constructor. Add windows with <see cref="AddWindow"/>.</summary>
    public SdlEventLoop() { }

    /// <summary>Single-window convenience: registers one window whose callbacks are the loop's own
    /// forwarding properties (<see cref="OnRender"/>, <see cref="OnResize"/>, …).</summary>
    public SdlEventLoop(SdlVulkanWindow window, VkRenderer renderer)
    {
        _primary = AddWindow(window, renderer);
    }

    /// <summary>
    /// Registers a window + renderer as a new <see cref="SdlWindowView"/> and returns it so callbacks
    /// can be set. Safe to call while the loop is running (e.g. when tearing a tab out into a new
    /// window): events for the new window route to it on the next iteration.
    /// </summary>
    public SdlWindowView AddWindow(SdlVulkanWindow window, VkRenderer renderer)
    {
        var view = new SdlWindowView(window, renderer) { ClockSource = () => TimeProvider };
        _views[window.WindowId] = view;
        AddView(view);
        // The facts as they are now, so the first frame's composite is current. Read once here and then only when SDL
        // says they changed (RefreshHdrDisplay): an SDR app's frame loop does no HDR work.
        RefreshHdrDisplay(view);
        return view;
    }

    // The list half of AddWindow, apart so a test can give the loop a view that has no window.
    internal void AddView(SdlWindowView view) => AddToViewList(_viewList, view);

    /// <summary>
    /// Reads the window's HDR display facts (<see cref="SdlVulkanWindow.RefreshHdrDisplay"/>, which raises
    /// <see cref="SdlVulkanWindow.HdrDisplayChanged"/> when they changed) and hands them to its context
    /// (<see cref="VulkanContext.ApplyHdrDisplay"/>), which keeps SDR white and headroom of the composite current. When the
    /// context asked for HDR and the surface now offers scRGB where the swapchain has none, or no longer does, the swapchain
    /// is rebuilt through the same path as a resize: bounded drain, no extra <c>vkDeviceWaitIdle</c>, and the rebuild
    /// re-asks the surface, so scRGB is adopted or dropped. A context that did not ask for HDR only records the facts.
    /// Called on SDL's display-changed and HDR-state-changed events, never per frame.
    /// </summary>
    private void RefreshHdrDisplay(SdlWindowView v)
    {
        v.Window.RefreshHdrDisplay();
        // Applied whether or not the window's facts changed: a move between two displays with the same white level can
        // still change what the surface offers.
        var decision = v.Renderer.Context.ApplyHdrDisplay(v.Window.HdrDisplay);
        if (decision.UpdateComposite)
            v.NeedsRedraw = true;
        if (!decision.RecreateSwapchain || v.IsGpuWedged)
            return;
        v.NeedsRedraw = true;
        // Backgrounded or awaiting a surface rebuild (Android): that rebuild builds a swapchain, which asks the surface
        // again, so there is nothing to do here.
        if (v.Paused || v.NeedsSurfaceRebuild)
            return;
        v.Window.GetSizeInPixels(out var w, out var h);
        if (w <= 0 || h <= 0)
            return;
        v.Renderer.Resize((uint)w, (uint)h);
        v.OnResize?.Invoke(v.Renderer.Width, v.Renderer.Height);
    }

    /// <summary>Unregisters a window's view (e.g. when its window is closed). Does not dispose the
    /// window/renderer — the caller owns that. Safe to call from within a callback.</summary>
    public void RemoveWindow(SdlWindowView view)
    {
        _views.Remove(view.Window.WindowId);
        _viewList.Remove(view);
    }

    /// <summary>Number of windows currently registered.</summary>
    public int WindowCount => _viewList.Count;

    /// <summary>The single-window primary view, for the debug inspector's input
    /// injection + frame capture. Null when built with the multi-window constructor.</summary>
    internal SdlWindowView? DebugPrimaryView => _primary;

    // --- Loop-level callbacks (process-wide, not per-window) ---

    /// <summary>
    /// Called when SDL posts a <c>Quit</c> (app should exit — typically the last window closed, or an
    /// OS quit). Return true to intercept and keep running (e.g. for graceful shutdown); null or false
    /// stops the loop. Per-window close buttons fire <see cref="SdlWindowView.OnCloseRequested"/> instead.
    /// </summary>
    public Func<bool>? OnQuit { get; set; }

    /// <summary>Called after a loop iteration in which at least one window rendered: NOT on an iteration that drew
    /// nothing (an idle or minimized window). Use for process-wide post-frame work (background task completions,
    /// state cleanup); for work that must run while the loop is alive but drawing nothing, use
    /// <see cref="OnLoopIteration"/>.</summary>
    public Action? OnPostFrame { get; set; }

    /// <summary>
    /// When set, asked after every iteration that presented a frame (right after <see cref="OnPostFrame"/>) whether a
    /// generation-0 collection that is nearly due should run now, between frames, rather than at an allocation inside
    /// the next paint. Null (the default) leaves collections where the runtime puts them. See
    /// <see cref="BetweenFramesCollector"/>.
    /// </summary>
    public BetweenFramesCollector? BetweenFrames { get; set; }

    /// <summary>
    /// Invoked once every loop iteration, AFTER the render pass, whether or not a frame was drawn: about every 16 ms
    /// while the loop idles (its event wait is bounded), and never while the loop is stuck. That makes it the loop's
    /// proof of life. A host that tells another process it is still there (a presence beat to a node, so a prompt
    /// waits only for a window that can show it) beats from here; so does the debug inspector's command pump, which
    /// must still serve a minimized window, which never renders. It runs on the render thread, so keep it cheap:
    /// record, do not work. Compose with any hook already set (<c>var prev = loop.OnLoopIteration;</c>).
    /// </summary>
    public Action? OnLoopIteration { get; set; }

    /// <summary>A combination registered with <see cref="SdlVulkanWindow.TryRegisterGlobalHotKey"/> was pressed,
    /// whichever app was active: its id. Runs on the loop's thread, where <see cref="SdlVulkanWindow.Raise"/> brings
    /// the window to the front (the press is what lets it).</summary>
    public Action<int>? OnGlobalHotKey { get; set; }

    /// <summary>A double-click on the primary window's caption (<see cref="SdlVulkanWindow.TryReportCaptionDoubleClicks"/>);
    /// see <see cref="SdlWindowView.OnCaptionDoubleClick"/>.</summary>
    public Action? OnCaptionDoubleClick { get => Primary.OnCaptionDoubleClick; set => Primary.OnCaptionDoubleClick = value; }

    /// <summary>A press of the primary window's media controls (<see cref="SdlVulkanWindow.TryGetMediaControls"/>); see
    /// <see cref="SdlWindowView.OnMediaButton"/>.</summary>
    public Action<MediaButton>? OnMediaButton { get => Primary.OnMediaButton; set => Primary.OnMediaButton = value; }

    // --- Single-window forwarding properties (delegate to the primary view) ---

    private SdlWindowView Primary => _primary
        ?? throw new InvalidOperationException(
            "Loop-level callbacks require the single-window constructor. For multiple windows, set callbacks on the SdlWindowView returned by AddWindow.");

    /// <summary>Background color for the primary window's frame clear.</summary>
    public RGBAColor32 BackgroundColor { get => Primary.BackgroundColor; set => Primary.BackgroundColor = value; }
    public Action? OnRender { get => Primary.OnRender; set => Primary.OnRender = value; }

    /// <inheritdoc cref="SdlWindowView.OnBeforeFrame"/>
    public Action? OnBeforeFrame { get => Primary.OnBeforeFrame; set => Primary.OnBeforeFrame = value; }
    public Action<uint, uint>? OnResize { get => Primary.OnResize; set => Primary.OnResize = value; }
    public Func<InputEvent.KeyDown, bool>? OnKeyDown { get => Primary.OnKeyDown; set => Primary.OnKeyDown = value; }
    /// <inheritdoc cref="SdlWindowView.OnKeyUp"/>
    public Func<InputEvent.KeyUp, bool>? OnKeyUp { get => Primary.OnKeyUp; set => Primary.OnKeyUp = value; }
    public Func<byte, float, float, byte, InputModifier, bool>? OnMouseDown { get => Primary.OnMouseDown; set => Primary.OnMouseDown = value; }
    public Func<float, float, bool>? OnMouseMove { get => Primary.OnMouseMove; set => Primary.OnMouseMove = value; }
    public Action<byte>? OnMouseUp { get => Primary.OnMouseUp; set => Primary.OnMouseUp = value; }
    public Func<float, float, float, bool>? OnMouseWheel { get => Primary.OnMouseWheel; set => Primary.OnMouseWheel = value; }
    /// <summary>Primary window's unified pointer callback. See <see cref="SdlWindowView.OnPointerInput"/>.</summary>
    public Func<InputEvent, bool>? OnPointerInput { get => Primary.OnPointerInput; set => Primary.OnPointerInput = value; }
    public Action<float, float, float, PinchSource>? OnPinch { get => Primary.OnPinch; set => Primary.OnPinch = value; }
    public Action? OnPinchEnd { get => Primary.OnPinchEnd; set => Primary.OnPinchEnd = value; }
    public Action<string>? OnTextInput { get => Primary.OnTextInput; set => Primary.OnTextInput = value; }

    /// <inheritdoc cref="SdlWindowView.OnTextEditing"/>
    public Action<string, int, int>? OnTextEditing { get => Primary.OnTextEditing; set => Primary.OnTextEditing = value; }
    public Action<string>? OnDropFile { get => Primary.OnDropFile; set => Primary.OnDropFile = value; }
    public Func<bool>? CheckNeedsRedraw { get => Primary.CheckNeedsRedraw; set => Primary.CheckNeedsRedraw = value; }
    /// <inheritdoc cref="SdlWindowView.RedrawPending"/>
    public bool RedrawPending => Primary.RedrawPending;
    /// <inheritdoc cref="SdlWindowView.RedrawPendingForPointerMoveAlone"/>
    public bool RedrawPendingForPointerMoveAlone => Primary.RedrawPendingForPointerMoveAlone;
    /// <inheritdoc cref="SdlWindowView.RedrawPendingForCheckAndPointerMovesAlone"/>
    public bool RedrawPendingForCheckAndPointerMovesAlone => Primary.RedrawPendingForCheckAndPointerMovesAlone;
    /// <inheritdoc cref="SdlWindowView.RedrawPendingForCaret"/>
    public bool RedrawPendingForCaret => Primary.RedrawPendingForCaret;
    /// <inheritdoc cref="SdlWindowView.RedrawPendingForCheckPointerMovesAndCaretAlone"/>
    public bool RedrawPendingForCheckPointerMovesAndCaretAlone => Primary.RedrawPendingForCheckPointerMovesAndCaretAlone;
    /// <inheritdoc cref="SdlWindowView.RequestRedraw(RectF32)"/>
    /// <remarks>Of the primary window; the rectangle is in its pixels. <see cref="RequestRedraw()"/> asks every window, in full.</remarks>
    public void RequestRedraw(RectF32 changed) => Primary.RequestRedraw(changed);
    /// <inheritdoc cref="SdlWindowView.TimeDrivenInterval"/>
    public TimeSpan? TimeDrivenInterval { get => Primary.TimeDrivenInterval; set => Primary.TimeDrivenInterval = value; }
    /// <inheritdoc cref="SdlWindowView.SetTimeDrivenDueIn"/>
    public void SetTimeDrivenDueIn(TimeSpan? delay) => Primary.SetTimeDrivenDueIn(delay);
    /// <inheritdoc cref="SdlWindowView.DeclareTick"/>
    public void DeclareTick(TimeSpan? period = null) => Primary.DeclareTick(period);
    /// <inheritdoc cref="SdlWindowView.RemoveTick"/>
    public void RemoveTick() => Primary.RemoveTick();
    /// <inheritdoc cref="SdlWindowView.TickRect"/>
    public RectF32? TickRect { get => Primary.TickRect; set => Primary.TickRect = value; }
    /// <inheritdoc cref="SdlWindowView.FrameIsTickAlone"/>
    public bool FrameIsTickAlone => Primary.FrameIsTickAlone;
    /// <inheritdoc cref="SdlWindowView.TakeFrameScheduleCounts"/>
    public FrameScheduleCounts TakeFrameScheduleCounts() => Primary.TakeFrameScheduleCounts();
    /// <inheritdoc cref="SdlWindowView.IdleCheckInterval"/>
    public TimeSpan IdleCheckInterval
    {
        get => Primary.IdleCheckInterval;
        set => Primary.IdleCheckInterval = value;
    }

    // The event Wake pushes, registered by the first loop to run; and whether one is in the queue, so a burst of wakes
    // from a busy thread is one event.
    private static uint s_wakeEventType;
    private int _wakePending;

    // When the loop last dispatched an event of the system's (anything but an event an app registered): input, in the
    // main, and what the idle pacing's settle time is measured from. 0 for never.
    private long _lastSystemEventTimestamp;

    // When the loop last dispatched an event of the system's, on TimeProvider's clock: the caret rests CaretRestsAfter
    // later. Its blink stays on the clock's own epoch (CaretBlink.PhaseAt), not anchored to this: a wake may land in a hidden phase. Set when the loop starts too, so a field focused from the start comes to rest.
    private long _lastCaretInput;

    /// <summary>
    /// How long after the last event of the system's (input, a window event) a focused field's caret stops blinking and rests,
    /// drawn, owing no more frames: 5 s by default, Windows' default caret timeout. <see cref="Timeout.InfiniteTimeSpan"/> keeps
    /// it blinking for as long as the field has the keyboard, as before 7.123.
    /// </summary>
    public TimeSpan CaretRestsAfter { get; set; } = CaretBlinkPacing.DefaultRestsAfter;

    /// <summary>
    /// Wakes the loop from any thread and has it ask its windows' <see cref="SdlWindowView.CheckNeedsRedraw"/>: something
    /// changed outside the loop (a background task finished, a reading arrived). For a host that stated an
    /// <see cref="SdlWindowView.IdleCheckInterval"/>, since its check is otherwise not asked until that runs out; harmless
    /// for one that did not. Any number of calls before the loop gets to them are one wake. Before <see cref="Run"/> it
    /// does nothing: the loop asks every check on its first pass.
    /// </summary>
    public void Wake()
    {
        var type = Volatile.Read(ref s_wakeEventType);
        if (type == 0 || Interlocked.Exchange(ref _wakePending, 1) != 0)
            return;

        var evt = default(Event);
        evt.User.Type = type;
        PushEvent(ref evt);
    }

    /// <summary>Primary window's render-degraded (load-shed) callback. See <see cref="SdlWindowView.OnRenderDegraded"/>.</summary>
    public Action? OnRenderDegraded { get => Primary.OnRenderDegraded; set => Primary.OnRenderDegraded = value; }

    /// <summary>Primary window's GPU-wedged (terminal) callback. See <see cref="SdlWindowView.OnGpuWedged"/>.</summary>
    public Action? OnGpuWedged { get => Primary.OnGpuWedged; set => Primary.OnGpuWedged = value; }

    /// <summary>Whether the primary window's GPU has been declared wedged. See <see cref="SdlWindowView.IsGpuWedged"/>.</summary>
    public bool IsGpuWedged => Primary.IsGpuWedged;

    /// <summary>Active touch fingers on the primary window.</summary>
    public int ActiveFingerCount => Primary.ActiveFingerCount;

    /// <summary>The pointer of the event being dispatched on the primary window, see <see cref="SdlWindowView.CurrentPointerSource"/>.</summary>
    public PointerSource? CurrentPointerSource => Primary.CurrentPointerSource;

    /// <summary>Whether a pen has been seen, see <see cref="SdlWindowView.PenSeen"/>.</summary>
    public bool PenSeen => Primary.PenSeen;

    /// <summary>Called once when a pen is first seen, see <see cref="SdlWindowView.OnPenSeen"/>. Set on the primary window.</summary>
    public Action? OnPenSeen
    {
        get => Primary.OnPenSeen;
        set => Primary.OnPenSeen = value;
    }

    /// <summary>Requests a redraw on the next iteration for all windows, each in full (<see cref="SdlWindowView.RequestRedraw()"/>).</summary>
    public void RequestRedraw()
    {
        foreach (var v in _viewList) v.RequestRedraw();
    }

    /// <summary>Stops the event loop. Safe to call from any callback.</summary>
    public void Stop() => _running = false;

    // Explicit so ShutdownDrain can be tested against a fake loop; these only forward.
    void IShutdownDrainLoop.Run(CancellationToken ct) => Run(ct);
    Action? IShutdownDrainLoop.OnRender { get => OnRender; set => OnRender = value; }
    Func<bool>? IShutdownDrainLoop.CheckNeedsRedraw { get => CheckNeedsRedraw; set => CheckNeedsRedraw = value; }
    Func<bool>? IShutdownDrainLoop.OnQuit { get => OnQuit; set => OnQuit = value; }
    TimeSpan IShutdownDrainLoop.IdleCheckInterval { set => IdleCheckInterval = value; }

    /// <summary>
    /// Optional diagnostic sink. Android apps have no console (Console.Error is not routed to logcat),
    /// so the host can point this at <c>Android.Util.Log</c> to see loop-internal lifecycle traces
    /// (surface loss / rebuild). Null (default) = no diagnostics, so it costs nothing when unset.
    /// Static so it can be set before any loop exists.
    /// </summary>
    public static Action<string>? DiagnosticLog;

    // DebugLog calls are kept when DEBUG OR ANDROID is defined (multiple [Conditional] attributes are
    // OR-ed). ANDROID is defined for the net10.0-android TFM, so the traces survive the Release device
    // build — where they're actually needed — yet compile out of desktop Release entirely (the whole
    // call, args included). Routed through DiagnosticLog so there's still no cost when no sink is set.
    [Conditional("DEBUG"), Conditional("ANDROID")]
    private static void DebugLog(string message) => DiagnosticLog?.Invoke(message);

    // Refresh rate assumed when the display does not report one (SDL answers 0 for "unspecified").
    private const float FallbackRefreshHz = 60f;

    /// <summary>
    /// One refresh of the display the window is on, in Stopwatch ticks: the pacing interval. Read from
    /// SDL, cached on the view and re-read once a second, so a window dragged to a display with a
    /// different rate is paced at that display's rate within a second of arriving.
    /// </summary>
    private static long FrameIntervalTicks(SdlWindowView v)
    {
        var now = Stopwatch.GetTimestamp();
        if (v.FrameIntervalTicks != 0 && now - v.FrameIntervalReadTimestamp < Stopwatch.Frequency)
            return v.FrameIntervalTicks;

        var hz = FallbackRefreshHz;
        var display = GetDisplayForWindow(v.Window.Handle);
        if (display != 0 && GetCurrentDisplayMode(display) is { RefreshRate: > 0 } mode)
            hz = mode.RefreshRate;
        v.FrameIntervalTicks = (long)(Stopwatch.Frequency / hz);
        v.FrameIntervalReadTimestamp = now;
        return v.FrameIntervalTicks;
    }

    /// <summary>
    /// The share of the machine's processors a window's drawing may take on a software rasteriser
    /// (<see cref="FrameCostPacing"/>); zero for no limit. A GPU's frames are paced by the display alone.
    /// </summary>
    public double FrameProcessorShare { get; set; } = FrameCostPacing.DefaultShare;

    /// <summary>The longest a window rests after a frame for cost alone, so the limit can never stall it.</summary>
    public TimeSpan MaxFrameHold { get; set; } = FrameCostPacing.DefaultMaxHold;

    // Moves a window's next frame out to where its cost allows it, on a software rasteriser. Asked on every pass,
    // since the processor time of a frame goes on growing while the rasteriser's threads finish it.
    private void PaceForCost(SdlWindowView v)
    {
        if (v.LastFrameStartTimestamp == 0 || !(FrameProcessorShare > 0.0) || !v.Renderer.Context.GraphicsDevice.IsSoftwareRasterizer)
            return;
        var costDue = FrameCostPacing.DueTimestamp(v.LastFrameStartTimestamp, v.LastFrameEndTimestamp,
            Environment.CpuUsage.TotalTime - v.ProcessorAtLastFrameStart, Environment.ProcessorCount, FrameProcessorShare,
            (long)(MaxFrameHold.TotalSeconds * Stopwatch.Frequency), Stopwatch.Frequency);
        v.NextFrameDueTimestamp = Math.Max(v.DisplayFrameDueTimestamp, costDue);
    }

    /// <summary>
    /// Runs the event loop until <see cref="Stop"/> is called or the cancellation token is triggered.
    /// Blocks the calling thread. It may be called again after it returned, including after it stopped
    /// because a window's GPU was declared wedged: such a window stays inert
    /// (<see cref="SdlWindowView.IsGpuWedged"/>) while its events go on being dispatched.
    /// </summary>
    public void Run(CancellationToken ct = default)
    {
        _running = true;
        _lastCaretInput = TimeProvider.GetTimestamp();
        if (Volatile.Read(ref s_wakeEventType) == 0)
            Volatile.Write(ref s_wakeEventType, RegisterEvents(1));

        // This thread draws every frame: full speed whenever it runs, never an efficiency core for a window that is not
        // in the foreground (RenderThreadQos).
        RenderThreadQos.RequestForCurrentThread();

        // Every check is asked on the first pass: a due time stored by an earlier run came from the idle interval its host
        // stated then, and may be up to a second away (a ShutdownDrain looks for its end in that check).
        foreach (var v in _viewList)
            v.NextCheckDueTimestamp = 0;

        while (_running && !ct.IsCancellationRequested)
        {
            // A view inside a retry/recovery backoff window keeps NeedsRedraw armed but must not
            // force the non-blocking PollEvent path (that would busy-spin until the backoff expires).
            // Falling through to WaitEventTimeout(16) wakes the loop every ~16ms to re-check, which
            // both bounds the backoff granularity and keeps event dispatch prompt.
            var nowTick = Environment.TickCount64;
            var nowStamp = Stopwatch.GetTimestamp();
            var anyNeedsRedraw = false;
            // A window with a redraw pending but not yet due (frame pacing) must not force PollEvent
            // either, or the loop busy-spins until it is due; it waits for exactly that long instead.
            // With nothing owed the wait runs until the earliest redraw check falls due: 16 ms for a host that states no
            // idle interval, as it always was, and as long as its host said for one that does (RedrawCheckPacing).
            var ticksUntilCheck = long.MaxValue;
            foreach (var v in _viewList)
                ticksUntilCheck = Math.Min(ticksUntilCheck, v.NextCheckDueTimestamp - nowStamp);
            var waitMs = _viewList.Count == 0 ? 16 : RedrawCheckPacing.IdleWaitMilliseconds(ticksUntilCheck, Stopwatch.Frequency);
            // A minimized (or hidden) window is excluded here (and skipped in the render pass below) so it never
            // forces the non-blocking PollEvent path: its surface is 0x0, so rendering it would just
            // busy-spin through failed acquire/present + swapchain recreation for frames nobody sees.
            // Falling through to WaitEventTimeout lets the loop idle until a restore/expose event. A
            // window whose GPU is wedged never renders again, so it never forces the poll path either.
            // The frame schedule: a window that declared time-driven content or a tick is armed when the schedule says a frame is
            // owed, and otherwise the wait is cut to the schedule's next timed need (never longer than the wait above, which the
            // host's idle interval and RedrawCheckPacing bound). A window that declared nothing is not touched.
            foreach (var v in _viewList)
            {
                v.EnsureFrames();
                if (v.IsGpuWedged || v.Paused || v.TrimmedByLoop || v.Window.IsMinimizedOrHidden) continue;
                if (v.Frames.IsFrameOwedByClock()) v.ArmForSchedule();
                else waitMs = v.Frames.FoldIdleWait(waitMs);
            }
            foreach (var v in _viewList)
            {
                // The caret: only a window whose field has the keyboard asks for anything. The wait is capped at the loop's
                // base 16 ms, so the loop wakes at that rate while a field is focused; a frame is drawn only at a phase change.
                // A caret at rest (no input for CaretRestsAfter) owes nothing more and wakes nothing (CaretBlinkPacing.Decide).
                if (!v.IsGpuWedged && v.Ui is { } caretUi && !v.Window.IsMinimizedOrHidden)
                {
                    (var caretOwed, waitMs) = CaretBlinkPacing.Decide(caretUi, v.PaintedCaretPhase, TimeProvider, _lastCaretInput, CaretRestsAfter, waitMs);
                    if (caretOwed)
                    {
                        // A cause of its own, not ArmForCheck: a host that narrows its frames must be able to tell a caret
                        // frame from one its own check asked for (issue 228).
                        v.ArmForCaret();
                    }
                }
                if (v.IsGpuWedged || !v.NeedsRedraw || nowTick < v.NextRenderAttemptTick || v.Window.IsMinimizedOrHidden) continue;
                PaceForCost(v);
                if (nowStamp >= v.NextFrameDueTimestamp) { anyNeedsRedraw = true; break; }
                var dueMs = (int)Math.Ceiling((v.NextFrameDueTimestamp - nowStamp) * 1000.0 / Stopwatch.Frequency);
                waitMs = Math.Clamp(Math.Min(waitMs, dueMs), 1, 16);
            }

            Event evt;
            var hadEvent = anyNeedsRedraw
                ? PollEvent(out evt)
                : WaitEventTimeout(out evt, waitMs);

            if (hadEvent)
            {
                do
                {
                    Dispatch(ref evt);
                } while (_running && PollEvent(out evt));

                // An event or a wake: something may have changed, so every check is due a paced spacing after it was
                // last asked, however long its host had said it could go unasked.
                foreach (var v in _viewList)
                    v.NextCheckDueTimestamp = RedrawCheckPacing.PulledIn(
                        v.NextCheckDueTimestamp, v.LastCheckTimestamp, FrameIntervalTicks(v), Stopwatch.Frequency);
            }

            // Per-window external redraw checks (background task completions, a mirror's reading, ...), FRAME-RATE
            // LIMITED (RedrawCheckPacing): here at most once a refresh, so an external change arms a frame within a refresh
            // but a burst of input does not ask the check on every wake it makes; and in the render pass below, right before
            // a frame is drawn, of a window this pass has not asked yet, so every frame folds in what changed outside the
            // loop. Still asked of a wedged window, whose redraw is then never drawn: a host may use the check as its
            // periodic hook, as a shutdown drain does to stop the loop when its work completes.
            var checkStamp = Stopwatch.GetTimestamp();
            foreach (var v in _viewList)
            {
                v.CheckedThisPass = false;
                if (RedrawCheckPacing.Due(checkStamp, v.NextCheckDueTimestamp))
                    AskRedrawCheck(v, checkStamp);
            }

            if (!_running)
                break;

            var renderedAny = false;
            // Snapshot the view list — a render callback could add/remove a window (tab tear-out).
            for (var i = 0; i < _viewList.Count; i++)
            {
                var v = _viewList[i];
                if (v.IsGpuWedged || !v.NeedsRedraw) continue;
                // Minimized: skip render + swapchain recreation entirely (see the IsMinimizedOrHidden guard
                // above). Leave NeedsRedraw armed so the window repaints the instant it is restored,
                // without waiting for a fresh expose/resize event to re-arm it. Hidden, likewise: there is
                // nothing on screen to draw into until it is shown.
                if (v.Window.IsMinimizedOrHidden) continue;
                // Inside a retry/recovery backoff: keep NeedsRedraw armed and skip this iteration —
                // events were already dispatched above, so the window stays responsive while waiting.
                if (Environment.TickCount64 < v.NextRenderAttemptTick) continue;
                // Frame pacing: rendered less than a display refresh ago. Stay armed; every request
                // until the due time folds into the one frame that renders at it. Without this the
                // loop drew a frame per request, and the swapchain's Mailbox present mode never waits
                // for vblank, so a pointer moving over a redraw-on-move surface drew at the mouse's
                // report rate, hundreds of frames a second, on the GPU the 2 s OS timeout watches.
                var frameStart = Stopwatch.GetTimestamp();
                PaceForCost(v);
                if (frameStart < v.NextFrameDueTimestamp) continue;
                // Every frame folds in what changed outside the loop: a window the paced check above passed over is asked
                // now, in the pass that draws it. Its answer can only arm the frame already committed to; what it is asked
                // for is its side effects, the host's view of the world brought up to date for this frame. A check that
                // stops the loop (a shutdown drain) stops it before the frame.
                // The caret is read once, here, and that phase is the one the frame paints. Decide read the clock at the top of
                // the pass, and the wait since (frame pacing, the loop's sleep) can cross a phase change or the caret's coming
                // to rest: a frame armed for something else would then paint a new phase while RedrawPendingForCaret is false,
                // and a host that narrows its frame would leave the caret's pixels in the phase before. So a phase owed now arms
                // the caret's frame, and the check is asked again if this pass already asked it, so it sees the flag.
                var caretPhase = v.SettleCaretAtCommit(TimeProvider, _lastCaretInput, CaretRestsAfter);
                if (!v.CheckedThisPass)
                {
                    AskRedrawCheck(v, frameStart);
                    if (!_running) break;
                }
                var processorAtStart = Environment.CpuUsage.TotalTime;
                v.NeedsRedraw = false;
                // What the frame repaints, from the causes told since the last one: narrowed to their rectangles, or marked
                // full once the loop owns this window's damage (LoopFrameSchedule). Before the host's OnBeforeFrame, whose own
                // damage then joins it.
                ApplyFrameSchedule(v);
                // Committed to a frame: let the app configure it before the pass opens. Exactly the phase read above.
                // Ui is read once, after the host's check ran: the check may have replaced or cleared it.
                var frameUi = v.Ui;
                if (frameUi is not null) CaretBlinkPacing.Apply(frameUi, caretPhase);
                // The motion clock, once per committed frame; an app's OnBeforeFrame may still override it.
                if (frameUi is not null) MotionPacing.Step(frameUi, TimeProvider);
                v.OnBeforeFrame?.Invoke();
                var drawn = RenderView(v);
                // Owed only after a frame that painted motion (IsMoving is raised while painting and read here); a
                // failed frame keeps the redraw RenderView armed, and a paused or trimmed window owes none, so it cannot
                // spin. NextFrameDueTimestamp paces it at the display interval.
                // Motion is told as Moving, itself full, whether or not something already armed the next frame: a frame the
                // paint armed with a stated rectangle alone (RequestRedraw(RectF32)) would otherwise be narrowed while a
                // spinner moves, and its step would show a frame late. A frame RenderView left armed keeps its own full cause.
                if (MotionPacing.NeedsRedrawAfter(drawn, false, frameUi)) v.ArmForMotion();
                if (drawn)
                {
                    renderedAny = true;
                    // What the renderer did, not what was decided: an MSAA pass has no load pass and an HDR frame composites whole.
                    v.Frames.NoteDrawn(v.Renderer.LastFrameWasPartial);
                    // Painted only once the frame was drawn: a failed or dropped frame leaves the phase owed, so the caret frame is retried.
                    if (frameUi is not null) v.PaintedCaretPhase = caretPhase;
                    // The caret this frame painted is where text is typed: the input method's candidates open beside it.
                    v.TellInputMethod();
                    // Paced from the frame's START, so the rate is the display's and not the display's
                    // less the time a frame takes; 95 percent of the interval, so a frame that is due
                    // on the vblank is not pushed to the next one by a tick of scheduling jitter.
                    v.NextFrameDueTimestamp = frameStart + FrameIntervalTicks(v) * 95 / 100;
                    // And no sooner than its cost allows, on a software rasteriser (PaceForCost, asked each pass).
                    v.DisplayFrameDueTimestamp = v.NextFrameDueTimestamp;
                    v.LastFrameStartTimestamp = frameStart;
                    v.LastFrameEndTimestamp = Stopwatch.GetTimestamp();
                    v.ProcessorAtLastFrameStart = processorAtStart;
                    // A frame that ran out of vertex ring dropped some of its draws. The ring grows at
                    // the next BeginFrame, so one more frame paints what this one could not; without
                    // this the hole stays until something else happens to ask for a redraw.
                    if (v.Renderer.Context.VertexRingOverflowed) v.NeedsRedraw = true;
                }
            }

            if (renderedAny)
            {
                OnPostFrame?.Invoke();
                // The frame is on its way to the screen and the next is most of an interval off: where a collection
                // that is nearly due costs no frame anything.
                BetweenFrames?.AfterFrame();
            }

            if (FrameLog && _inputTrace.TryTakeSummary(Stopwatch.GetTimestamp(), Stopwatch.Frequency, out var input))
                SdlVulkanLog.Logger.InputTraced(input.Seconds, input.Mouse, input.TouchMouse, input.PenMouse, input.Finger,
                    input.Wheel, input.Key, input.HeldBack, input.AgeAvgMs, input.AgeMaxMs);

            // Every iteration, incl. when nothing rendered (idle, or every window minimized): a host's proof of life,
            // and the debug inspector's pump.
            OnLoopIteration?.Invoke();
        }
    }

    // Applies the schedule's answer for the frame being committed to the renderer's damage. No call at all for a window whose
    // host never stated a rectangle, so a host that narrows in OnBeforeFrame keeps working.
    private void ApplyFrameSchedule(SdlWindowView v)
    {
        switch (v.CommitFrame(shuttingDown: !_running, out var rectangles))
        {
            case LoopFrameSchedule.DamageAction.Full:
                v.Renderer.MarkFullFrameDamage();
                break;
            case LoopFrameSchedule.DamageAction.Narrow:
                FrameSchedule.Declare(v.Renderer, rectangles);
                break;
        }
    }

    // Asks a window's CheckNeedsRedraw once in this pass and arms its frame on a yes. The next paced ask falls due a
    // refresh later, whichever of the two places in Run asked it; for a window that owes no frame and whose host stated
    // an idle interval, that long later (RedrawCheckPacing.NextDue). The interval is read AFTER the check: the host sets
    // it there, from what the check has just learned.
    private void AskRedrawCheck(SdlWindowView v, long now)
    {
        v.CheckedThisPass = true;
        v.LastCheckTimestamp = now;
        if (v.CheckNeedsRedraw?.Invoke() == true)
            v.ArmForCheck();

        var idleTicks = v.NeedsRedraw ? 0 : (long)(v.IdleCheckInterval.TotalSeconds * Stopwatch.Frequency);
        var sinceInput = _lastSystemEventTimestamp == 0 ? long.MaxValue : now - _lastSystemEventTimestamp;
        v.NextCheckDueTimestamp = RedrawCheckPacing.NextDue(now, FrameIntervalTicks(v), Stopwatch.Frequency, idleTicks, sinceInput);
    }

    // Renders one window. Returns true if a frame was actually drawn (false if the swapchain needed
    // recreation or recovery ran). Mirrors the original single-window frame body, scoped to a view.
    private bool RenderView(SdlWindowView v)
    {
        var renderer = v.Renderer;

        // Inert once wedged (SdlWindowView.IsGpuWedged). Run's render pass already skips such a window;
        // this is the backstop, so nothing can reach a device that has been given up on.
        if (v.IsGpuWedged)
            return false;

        // Android app lifecycle: on the first frame after returning to the foreground, rebuild the
        // swapchain against a fresh surface (the native surface was destroyed while backgrounded).
        // Never while a sacrificial recovery task exists — its thread may still be mutating this
        // renderer's Vulkan state, and the poll block below owns that path (including the wedge
        // deadline, which must stay live while the rebuild waits its turn).
        if (v.NeedsSurfaceRebuild && v.GpuRecoveryTask is null)
        {
            v.Window.GetSizeInPixels(out var fw, out var fh);
            if (fw <= 0 || fh <= 0)
            {
                // Android delivers the new surface a beat after the foreground event — settle and retry.
                DebugLog($"[resume] surface not sized yet ({fw}x{fh}); retry");
                v.NeedsRedraw = true;
                v.NextRenderAttemptTick = Environment.TickCount64 + FenceRetryBackoffMs;
                return false;
            }
            try
            {
                renderer.RecreateForNewSurface(
                    () => { v.Window.RecreateSurface(); return v.Window.Surface; }, (uint)fw, (uint)fh);
                DebugLog($"[resume] swapchain rebuilt at {renderer.Width}x{renderer.Height} (window {fw}x{fh})");
                // The size the swapchain was built at, not the window's: the surface chooses the
                // extent, and a host laid out to the window's would run past its frame.
                v.OnResize?.Invoke(renderer.Width, renderer.Height);
                v.NeedsSurfaceRebuild = false;
                v.Paused = false;
                v.NeedsRedraw = true; // paint the restored frame now that the swapchain is live
            }
            catch (VkException ex)
            {
                // Surface not ready to build a swapchain yet (still settling) — retry next tick.
                DebugLog($"[resume] rebuild threw ({ex.Message}); retry");
                v.NeedsRedraw = true;
                v.NextRenderAttemptTick = Environment.TickCount64 + FenceRetryBackoffMs;
            }
            return false;
        }

        // Backgrounded: the native surface is gone. Skip all rendering until DidEnterForeground —
        // except polling a pending recovery task: its fault/deadline handling must not stall just
        // because the app was backgrounded (or is awaiting a rebuild) mid-recovery.
        if (v.Paused && v.GpuRecoveryTask is null)
            return false;

        // Trimmed by TrimWhenHidden: hidden, nothing to present to. Shown / Restored clears this and re-arms.
        if (v.TrimmedByLoop && v.GpuRecoveryTask is null)
            return false;

        // A sacrificial recovery task owns this window's renderer while in flight (see the
        // stuck-fence escalation in the catch below). Poll it here — the render thread itself never
        // enters the possibly-blocking teardown: success resumes rendering, failure or a blown
        // deadline ends the loop cleanly.
        if (v.GpuRecoveryTask is { } recovery)
        {
            if (recovery.IsCompletedSuccessfully)
            {
                v.GpuRecoveryTask = null;
                SdlVulkanLog.Logger.GpuRecoveryCompleted(v.Window.WindowId);
                // A surface rebuild queued up while recovery ran (Android backgrounded mid-recovery):
                // recovery rebuilt against the OLD surface, which is dead — don't present to it. Hand
                // control back to the rebuild branch next frame, now that the task is cleared.
                if (v.NeedsSurfaceRebuild || v.Paused)
                {
                    v.NeedsRedraw = true;
                    return false;
                }
                // Recovery rebuilt the swapchain at whatever extent the surface states now; re-run layout
                // only if that differs from what was last reported here (a resize while recovery was in
                // flight). The swapchain's size, not the window's, as on every path that reports one.
                var (rw, rh) = (renderer.Width, renderer.Height);
                if (rw > 0 && rh > 0 && (rw != v.LastRecoverW || rh != v.LastRecoverH))
                {
                    v.OnResize?.Invoke(rw, rh);
                    v.LastRecoverW = rw;
                    v.LastRecoverH = rh;
                }
                // fall through and render this frame
            }
            else if (recovery.IsFaulted)
            {
                // The rebuild itself threw, so the device is not coming back as far as this loop can
                // tell: the same terminal hand-off as every other path. This used to stop the loop
                // without telling the host, which then read the stop as a user's quit.
                SdlVulkanLog.Logger.GpuRecoveryFailed(recovery.Exception?.GetBaseException().Message);
                DeclareGpuWedged(v);
                return false;
            }
            else if (Environment.TickCount64 >= v.GpuRecoveryDeadlineTick)
            {
                // The recovery task has overrun its deadline: either the driver is blocking inside a
                // teardown entry point on a hung device, or the recovery is merely slower than the
                // deadline. Abandon it either way — the alternative is freezing THIS thread — and hand
                // the terminal decision to the host.
                //
                // Tell the renderer first. This used to just drop the task on the assumption that its
                // thread stays blocked forever, which is not true and cost a crash: TryDrainDevice is
                // BOUNDED, so a slow recovery reliably wakes up and carries on rebuilding the swapchain
                // against a surface the host has since destroyed. Abandon() is what stops it at its next
                // checkpoint, and what tells Dispose to leak rather than free — because a thread nobody
                // can join is still entitled to read those handles.
                renderer.AbandonDevice();
                SdlVulkanLog.Logger.GpuWedgedRecoveryDeadline(GpuWedgeRecoveryDeadlineMs, v.Window.WindowId);
                DeclareGpuWedged(v);
                return false;
            }
            else
            {
                // Still recovering: skip rendering this window; the loop keeps pumping SDL events so
                // the window stays movable/closable while the task works (or blocks).
                v.NeedsRedraw = true;
                v.NextRenderAttemptTick = Environment.TickCount64 + FenceRetryBackoffMs;
                return false;
            }
        }

        try
        {
            var frameStart = Stopwatch.GetTimestamp();
            if (!renderer.BeginFrame(v.BackgroundColor))
            {
                v.Window.GetSizeInPixels(out var sw, out var sh);
                if (sw > 0 && sh > 0)
                {
                    renderer.Resize((uint)sw, (uint)sh);
                    v.OnResize?.Invoke(renderer.Width, renderer.Height);
                }
                v.NeedsRedraw = true;
                return false;
            }

            var beginDone = Stopwatch.GetTimestamp();
            v.OnRender?.Invoke();
            var renderDone = Stopwatch.GetTimestamp();

            renderer.EndFrame();

            // Whole-frame time, split so a slow frame is attributable at a glance: 'begin' is
            // BeginFrame's own work (in-flight fence wait + acquire + atlas evict/grow drain) - a high
            // value here means the GPU is the bottleneck (the fence from MaxFramesInFlight ago hadn't
            // signaled yet), not the app. 'hooks' is the consumer's work inside BeginFrame
            // (OnPreFlush + OnPreRenderPass: glyph pre-warm, uploads, a cached layer's draw), which
            // used to be counted as 'begin' and read as the GPU. 'render' is the consumer's OnRender
            // (app-side CPU work: tessellation, overlay math, text). 'end' is EndFrame (submit +
            // present).
            var frameDone = Stopwatch.GetTimestamp();
            var frameMs = Stopwatch.GetElapsedTime(frameStart, frameDone).TotalMilliseconds;
            var hooksMs = renderer.LastPreFlushMs + renderer.LastPreRenderPassMs;
            if (FrameLog)
                LogFrame(v, frameMs, Stopwatch.GetElapsedTime(frameStart, beginDone).TotalMilliseconds - hooksMs,
                    hooksMs, Stopwatch.GetElapsedTime(beginDone, renderDone).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(renderDone, frameDone).TotalMilliseconds);

            var prevAvg = _frameAvgMs;
            _frameAvgMs = prevAvg <= 0 ? frameMs : prevAvg * 0.9 + frameMs * 0.1;
#if DEBUG
            // Flag a frame that's over the floor AND a big spike over the rolling average, or any hard
            // freeze. A steady slow frame never spikes, so it never shows here: SDLVK_FRAME_LOG is
            // what measures one.
            if (frameMs > SlowFrameFloorMs && (prevAvg <= 0 || frameMs > prevAvg * SlowFrameFactor || frameMs > HardStallMs))
            {
                var beginMs = Stopwatch.GetElapsedTime(frameStart, beginDone).TotalMilliseconds - hooksMs;
                var renderMs = Stopwatch.GetElapsedTime(beginDone, renderDone).TotalMilliseconds;
                var endMs = Stopwatch.GetElapsedTime(renderDone, frameDone).TotalMilliseconds;
                RenderDiag.Log("frame.slow",
                    $"{frameMs:F0}ms (begin={beginMs:F0} hooks={hooksMs:F0} render={renderMs:F0} end={endMs:F0}) avg={prevAvg:F0}ms");
            }
#endif

            // A frame the driver rejected was DROPPED, not drawn: nothing reached the GPU and nothing
            // was presented. It must not count as the clean frame that ends a recovery storm, or a
            // device rejecting every submit reads as perfectly healthy -- which is what a window frozen
            // on its last frame over a live process was on 2026-09-22. Ask for another frame and leave the storm
            // accounting alone; the context turns a streak of these into the throw the catch below
            // handles (VulkanContext.RejectedSubmitStreakLimit).
            if (!renderer.LastFrameSubmitted)
            {
                v.NeedsRedraw = true;
                return false;
            }

            if (renderer.FontAtlasDirty)
                v.NeedsRedraw = true;
            // A mesh region was refused for want of a depth image, which the target now has coming: one more
            // frame draws what this one could not.
            if (renderer.TakeMeshDepthRedraw())
                v.NeedsRedraw = true;

            if (v.FenceStuckSinceTick != 0)
            {
                // The fence signaled after one or more late polls — the GPU was busy, not broken.
                // Log the one-line resume so a "late" episode is visible end-to-end in the log.
                SdlVulkanLog.Logger.GpuFenceRecovered(Environment.TickCount64 - v.FenceStuckSinceTick, v.Window.WindowId);
                v.FenceStuckSinceTick = 0;
            }
            v.NextRenderAttemptTick = 0;
            v.FramesPresented++;
            v.LastCleanFrameTick = Environment.TickCount64;
            v.RecoverStreak = 0; // a clean frame ends any recovery storm accounting
            v.RecoveriesSinceCleanFrame = 0; // ... and proves the device is taking work
            v.FailingSinceTick = 0;
            v.StuckEscalations = 0; // ... and any stuck-fence escalation streak
            v.RenderDegradedNotified = false; // re-arm the load-shed request for the next storm

            return true;
        }
        catch (VkException vk)
        {
            var now = Environment.TickCount64;

            // A fence-wait Timeout means the GPU is LATE, not (yet) broken: BeginFrame throws before
            // any frame state is mutated, so re-entering it just waits on the same fence again. Retry
            // non-destructively on a short backoff — the context has switched to ~10ms fence polls, so
            // each attempt is nearly free and the loop keeps dispatching events in between. A merely
            // busy GPU (heavy frame, TDR recovery, a compute job sharing the hardware) signals on a
            // later poll and rendering resumes with ZERO teardown. Only a fence stuck past the
            // escalation window (the never-signaling case the timeout was originally added for, e.g.
            // the Adreno atlas-swap bug) falls through to the destructive sync+swapchain rebuild —
            // tearing the swapchain down on the FIRST timeout is what used to sustain recovery storms.
            if (vk.Result == VkResult.Timeout)
            {
                // A timeout from INSIDE a frame (a one-shot upload that gave up, see
                // VulkanDevice.ExecuteOneShot) leaves the frame begun, with an image acquired: resolve it
                // first, as the non-Vulkan catch below does, or the retry acquires again over a signalled
                // semaphore. A no-op in the usual case, BeginFrame's own fence wait, which throws before it
                // begins anything.
                try { renderer.AbortFrame(); }
                catch (Exception abort)
                {
                    SdlVulkanLog.Logger.AbortFrameThrew(abort.GetType().Name, abort.Message);
                }

                if (v.FenceStuckSinceTick == 0)
                {
                    v.FenceStuckSinceTick = now;
                    var idle = v.LastCleanFrameTick > 0 ? $"{now - v.LastCleanFrameTick}ms since last clean frame" : "no clean frame yet";
                    SdlVulkanLog.Logger.GpuFenceLate(v.Window.WindowId, idle, renderer.SubmissionLedger);
                }
                if (now - v.FenceStuckSinceTick < FenceEscalateMs)
                {
                    v.NextRenderAttemptTick = now + FenceRetryBackoffMs;
                    v.NeedsRedraw = true;
                    return false;
                }
                SdlVulkanLog.Logger.GpuFenceStuckEscalating(now - v.FenceStuckSinceTick, v.Window.WindowId);
                v.FenceStuckSinceTick = 0;

                // Breadcrumb: what the frames leading into the hang were doing. A field wedge report
                // with this line attached tells us whether a glyph-upload storm / page append was in
                // flight without needing a repro (the hang itself lives GPU-side and leaves no dump).
                SdlVulkanLog.Logger.WedgeBreadcrumb(v.Window.WindowId,
                    renderer.GlyphAtlasBreadcrumb, renderer.DeviceChurnBreadcrumb, renderer.SubmissionLedger,
                    v.LastCleanFrameTick > 0 ? $"last clean frame {now - v.LastCleanFrameTick}ms ago" : "no clean frame yet");

                // A stuck fence means the GPU may be truly hung — and on a hung device the driver can
                // block INSIDE the teardown entry points themselves (observed on Adreno:
                // RecoverFromGpuError → CleanupSwapchain → vkFreeMemory never returned, freezing the
                // render thread permanently). Run the whole recovery on a sacrificial task the render
                // thread only polls (see RenderView's entry gate). Repeated stuck escalations without
                // a clean frame in between mean the device isn't coming back — hand the terminal
                // decision to the host instead of ping-ponging stuck→recover→stuck forever.
                if (++v.StuckEscalations >= GpuStuckEscalationLimit)
                {
                    SdlVulkanLog.Logger.GpuWedgedEscalationLimit(v.StuckEscalations, v.Window.WindowId);
                    DeclareGpuWedged(v);
                    return false;
                }
                v.GpuRecoveryTask = Task.Run(renderer.RecoverFromGpuError);
                v.GpuRecoveryDeadlineTick = now + GpuWedgeRecoveryDeadlineMs;
                v.NeedsRedraw = true;
                return false;
            }

            // Device loss is terminal by specification, so it must not reach the recovery path below.
            // The VkDevice and every object owned by it are gone, and each subsequent call on that
            // device returns DEVICE_LOST again, so rebuilding sync + swapchain cannot bring it back.
            // Only destroying and recreating the device can, which is what the OnGpuWedged hand-off
            // does. Letting it fall through instead burned three futile submit attempts inside 34ms
            // and then reached the right outcome only because the recover-streak detector happened to
            // trip, i.e. it reported a "recovery storm" (a load problem, with a load-shed request) for
            // what is actually a dead device. Seen in the field as a driver-level GPU error, with no
            // OS-level "display driver stopped responding and has recovered" event to go with it.
            if (vk.Result == VkResult.ErrorDeviceLost)
            {
                SdlVulkanLog.Logger.DeviceLostTerminal(v.Window.WindowId);
                DeclareGpuWedged(v);
                return false;
            }

            // A Vulkan call threw mid-frame — most commonly vkQueueSubmit/Present in EndFrame
            // returning a non-success status that CheckResult turns into a throw (ErrorOutOfDateKHR
            // after a window resize during submit, or driver bugs that surface
            // ErrorInitializationFailed). Killing the process on every recoverable hiccup is too
            // aggressive — try to rebuild sync + swapchain for this window and continue. Device loss
            // is handled above, so "recovering" is now always something this path can actually do.
            SdlVulkanLog.Logger.VulkanErrorMidFrame(v.Window.WindowId, vk.Result);

            // Declared dead, not recovered again: see DeadDeviceRecoveryLimit. The same terminal hand-off
            // as a device loss, which is what a device refusing all work is in every way that matters.
            if (vk.Result == VkResult.ErrorInitializationFailed)
            {
                if (v.FailingSinceTick == 0) v.FailingSinceTick = now;
                v.RecoveriesSinceCleanFrame++;
            }
            if (v.RecoveriesSinceCleanFrame >= DeadDeviceRecoveryLimit && now - v.FailingSinceTick >= DeadDeviceWindowMs)
            {
                SdlVulkanLog.Logger.DeviceNotTakingWork(v.RecoveriesSinceCleanFrame, now - v.FailingSinceTick, vk.Result, v.Window.WindowId);
                DeclareGpuWedged(v);
                return false;
            }

            try
            {
                // Track consecutive recoveries (errors within 1s of each other) so we can back off
                // a runaway recover->fail->recover loop instead of spinning at frame rate.
                v.RecoverStreak = (now - v.LastRecoverTick < 1000) ? v.RecoverStreak + 1 : 0;
                v.LastRecoverTick = now;

                // Recovery isn't sticking (repeated wedge+recover within 1s) — ask the app to shed load
                // (switch to a cheap/safe view, reset the runaway that's re-wedging the GPU). Fire once
                // per storm; the clean-frame path above clears RenderDegradedNotified to re-arm it.
                if (v.RecoverStreak >= RenderDegradedStreakThreshold && !v.RenderDegradedNotified)
                {
                    v.RenderDegradedNotified = true;
                    SdlVulkanLog.Logger.RenderDegraded(v.RecoverStreak, v.Window.WindowId);
                    try { v.OnRenderDegraded?.Invoke(); }
                    catch (Exception ex) { SdlVulkanLog.Logger.OnRenderDegradedHandlerThrew(ex.GetType().Name, ex.Message); }
                }

                v.Window.GetSizeInPixels(out var sw, out var sh);
                if (sw > 0 && sh > 0)
                {
                    // On the sacrificial task, never this thread, exactly as the stuck-fence escalation
                    // does: the rebuild tears down sync objects and the swapchain, and on a device that is
                    // truly hung the driver can block INSIDE those calls (the 2026-07-10 dump). Run here, that
                    // froze the window with no deadline; there, the poll at the top of this method bounds it
                    // (GpuWedgeRecoveryDeadlineMs, then abandon and OnGpuWedged) and, on completion, re-runs
                    // layout only if the size changed while it ran, as this used to.
                    v.GpuRecoveryTask = Task.Run(renderer.RecoverFromGpuError);
                    v.GpuRecoveryDeadlineTick = now + GpuWedgeRecoveryDeadlineMs;
                }
                v.NeedsRedraw = true;

                // If recovery keeps failing, throttle the retry rate with an increasing delay (capped
                // at 1s) so we don't hammer the GPU. Timestamp backoff, NOT Thread.Sleep: the loop
                // keeps dispatching SDL events between attempts, so the window stays responsive and
                // closable the whole time.
                if (v.RecoverStreak >= 4)
                    v.NextRenderAttemptTick = Environment.TickCount64 + Math.Min(1000, 100 * (v.RecoverStreak - 3));
            }
            catch (Exception inner)
            {
                // Starting the recovery itself failed (likely a true device-lost): there is no sensible
                // way to go on drawing, so hand the terminal decision to the host like every other path,
                // rather than stopping the loop as though the user had quit.
                SdlVulkanLog.Logger.VulkanRecoveryFailed(inner.GetType().Name, inner.Message);
                DeclareGpuWedged(v);
            }
            return false;
        }
        catch (Exception)
        {
            // A NON-Vulkan exception escaped OnRender (or an atlas flush) with a frame already begun:
            // an app-side bug, not a GPU fault. Resolve the frame before letting it propagate. An
            // abandoned frame keeps its acquired image and leaves its acquire semaphore signaled with
            // no waiter, and the next acquire on that index would then signal an already-signaled
            // binary semaphore — illegal, and a plausible route to a submit that waits forever. The
            // fence itself is safe (it is only reset at submit time), so this is about the semaphore
            // and the image.
            //
            // Rethrown deliberately: an app bug must still surface as that bug. This only ensures it
            // does not ALSO leave the device in a state that looks like a driver wedge.
            try { renderer.AbortFrame(); }
            catch (Exception abort)
            {
                SdlVulkanLog.Logger.AbortFrameThrew(abort.GetType().Name, abort.Message);
            }
            throw;
        }
    }

    // The one terminal hand-off for a window whose GPU is not coming back. Every path that gives up on
    // the device ends here, so the host hears about it the same way whichever path it was (two of them
    // used to stop the loop without a word, which a host could only read as a quit), and the window is
    // left inert for a host that goes on pumping its events without a GPU. The recovery task is dropped
    // too: a re-entered Run would otherwise poll it again, find it still overdue and declare the wedge a
    // second time, stopping the loop the moment it started.
    private void DeclareGpuWedged(SdlWindowView v)
    {
        v.IsGpuWedged = true;
        v.GpuRecoveryTask = null;
        v.NeedsRedraw = false;
        try { v.OnGpuWedged?.Invoke(); }
        catch (Exception ex) { SdlVulkanLog.Logger.OnGpuWedgedHandlerThrew(ex.GetType().Name, ex.Message); }
        _running = false;
    }

    private bool TryView(uint windowId, out SdlWindowView view) => _views.TryGetValue(windowId, out view!);

    // SDL's mouse events are in WINDOW coordinates; everything a consumer hit-tests against (the renderer, the layout,
    // the content transform) is in PIXELS. The two are the same wherever the pixel density is 1 (Windows, X11, Android,
    // a desktop window without HighPixelDensity), so this changes nothing there. On iOS the window is HighPixelDensity
    // and its coordinates are POINTS, half the pixels on a Retina iPad: every tap landed at half its position, so the
    // first iPad run took 17 taps and hit nothing (7.94). Finger events need no scale: they are normalised and the loop
    // multiplies them by the renderer's pixel size. Synthesized input (DebugInspector) is already in pixels and does not
    // come through here.
    private static float PointerScale(SdlWindowView view) => view.Window.PixelDensity;

    private static InputTrace.Source SourceOf(uint which)
        => InputTrace.MouseSource(which, TouchMouseID, unchecked((uint)PenMouseID));

    // What a hold dropped goes into SDLVK_FRAME_LOG's input line, so a person with a pen can see that the stray mouse
    // events are the ones held back.
    private void CountHeldBack(SdlWindowView view) => _inputTrace.CountHeldBack(view.TakeHeldBack());

    // The view a release belongs to: the one whose hold is this source's, else the window the event names.
    private SdlWindowView? ViewForRelease(uint windowId, InputTrace.Source source)
    {
        TryView(windowId, out var named);
        return ChooseReleaseView(named, _viewList, v => v.HoldsFor(source));
    }

    /// <summary>
    /// A pen belongs to the machine, not to a window (SDL's event names window 0 when none has pen focus): tell every view.
    /// Pure, so a test reaches it with made-up views.
    /// </summary>
    internal static void NotePenSeenOn(List<SdlWindowView> views)
    {
        // A handler may open or close a window, which changes the list: tell a snapshot, taken only when some view
        // has not seen the pen yet (pen motion allocates nothing). A view a handler removed is not told; one it added is not either.
        if (!views.Exists(static v => !v.PenSeen))
        {
            return;
        }

        foreach (var v in views.ToArray())
        {
            if (views.Contains(v))
            {
                v.NotePenSeen();
            }
        }
    }

    /// <summary>
    /// Adds a view to the loop's list. A pen belongs to the machine: a window opened after one was seen knows it, with no
    /// callback (<see cref="SdlWindowView.OnPenSeen"/>). Pure, so a test reaches it with made-up views.
    /// </summary>
    internal static void AddToViewList(List<SdlWindowView> views, SdlWindowView view)
    {
        if (views.Exists(static v => v.PenSeen))
        {
            view.MarkPenSeenQuietly();
        }

        views.Add(view);
    }

    /// <summary>Tells every open view a pen exists (the inspector's pen source does, as a real pen does).</summary>
    internal void NotePenSeen() => NotePenSeenOn(_viewList);

    /// <summary>
    /// The view a release goes to: the named one when it holds, else the first that holds, else the named one. Pure, so a test
    /// reaches it with made-up views; a result that is not <paramref name="named"/> is a release stamped with another window.
    /// </summary>
    internal static T? ChooseReleaseView<T>(T? named, IEnumerable<T> views, Func<T, bool> holds) where T : class
    {
        if (named is not null && holds(named))
        {
            return named;
        }
        foreach (var holder in views)
        {
            if (holds(holder))
            {
                return holder;
            }
        }
        return named;
    }

    // SDLVK_FRAME_LOG's input line (InputTrace): what was dispatched, by source, and how long it had queued.
    private readonly InputTrace _inputTrace = new();

    private void TraceInput(ref Event evt)
    {
        InputTrace.Source source;
        switch ((EventType)evt.Type)
        {
            case EventType.MouseMotion:
                source = InputTrace.MouseSource(evt.Motion.Which, TouchMouseID, unchecked((uint)PenMouseID));
                break;
            case EventType.MouseButtonDown:
            case EventType.MouseButtonUp:
                source = InputTrace.MouseSource(evt.Button.Which, TouchMouseID, unchecked((uint)PenMouseID));
                break;
            case EventType.FingerDown:
            case EventType.FingerMotion:
            case EventType.FingerUp:
            case EventType.FingerCanceled:
                source = InputTrace.Source.Finger;
                break;
            case EventType.MouseWheel:
                source = InputTrace.Source.Wheel;
                break;
            case EventType.KeyDown:
            case EventType.KeyUp:
                source = InputTrace.Source.Key;
                break;
            default:
                return;
        }

        // SDL stamps an event with its own nanosecond clock as it queues it; the difference is the time it waited for us.
        var stamp = evt.Common.Timestamp;
        var now = GetTicksNS();
        _inputTrace.Count(source, stamp > 0 && now >= stamp ? (now - stamp) / 1e6 : -1);
    }

    private void Dispatch(ref Event evt)
    {
        // A wake (Wake): nothing to dispatch, its arrival is the whole of it. Run pulls the checks in after the batch.
        if (evt.Type == Volatile.Read(ref s_wakeEventType) && evt.Type != 0)
        {
            Volatile.Write(ref _wakePending, 0);
            return;
        }

        // An event of the system's rather than one an app registered: input, in the main. The idle pacing settles
        // from the last of these.
        if (evt.Type < (uint)EventType.User)
        {
            _lastSystemEventTimestamp = Stopwatch.GetTimestamp();
            // On the clock the caret reads, which a test may fake: a resting caret blinks again (on the clock's own phase, not anchored here) and rests CaretRestsAfter later.
            _lastCaretInput = TimeProvider.GetTimestamp();
        }

        if (FrameLog)
            TraceInput(ref evt);

        switch ((EventType)evt.Type)
        {
            case EventType.Quit:
                if (OnQuit?.Invoke() != true)
                    _running = false;
                break;

            case EventType.WindowCloseRequested:
                if (TryView(evt.Window.WindowID, out var vc))
                {
                    // Per-window close. When unhandled, ignore it here and let an eventual SDL Quit
                    // drive shutdown (preserves single-window behavior, which relies on OnQuit).
                    vc.OnCloseRequested?.Invoke();
                }
                break;

            case EventType.WindowResized:
            case EventType.WindowPixelSizeChanged:
                if (TryView(evt.Window.WindowID, out var vr))
                {
                    // A wedged window's swapchain is never rebuilt: its device has been given up on, and
                    // a resize against it would throw out of Dispatch, which runs uncaught.
                    if (vr.IsGpuWedged)
                        break;
                    // Trimmed while hidden: no swapchain to resize. The rebuild on show reads the surface's
                    // current extent through the usual out-of-date path.
                    // A resize the window's flags say is on screen also ends the trim (a Shown / Restored that went
                    // missing must not leave the view dark): the next frame begin rebuilds it, and the out-of-date
                    // path takes the new size.
                    if (vr.TrimmedByLoop)
                    {
                        if (LoopTrimDecision.Decide(LoopTrimDecision.Kind.VisibleSign, false, TrimWhenHidden,
                                true, !vr.Window.IsMinimizedOrHidden) == LoopTrimAction.Resume)
                            vr.TrimmedByLoop = false;
                        vr.NeedsRedraw = true;
                        break;
                    }
                    // Backgrounded or awaiting a surface rebuild (Android): the current surface is
                    // dead, so resizing the swapchain against it would throw SURFACE_LOST — and
                    // Dispatch runs uncaught. SDL can deliver Restored + Resized in one poll batch
                    // (rotation does), both ahead of RenderView's rebuild. Fold the resize into the
                    // rebuild instead: it re-reads the pixel size when it runs. Never true on desktop.
                    if (vr.Paused || vr.NeedsSurfaceRebuild)
                    {
                        DebugLog($"[resume] resize while surface dead -> folded into rebuild");
                        vr.NeedsSurfaceRebuild = true;
                        vr.NeedsRedraw = true;
                        break;
                    }
                    vr.Window.GetSizeInPixels(out var rw, out var rh);
                    if (rw > 0 && rh > 0)
                    {
                        vr.Renderer.Resize((uint)rw, (uint)rh);
                        vr.OnResize?.Invoke(vr.Renderer.Width, vr.Renderer.Height);
                    }
                    vr.NeedsRedraw = true;
                }
                break;

            case EventType.WindowDisplayChanged:
            case EventType.WindowHDRStateChanged:
                // The window moved to another display, or HDR was switched on or off (or SDR white moved) in the OS.
                if (TryView(evt.Window.WindowID, out var vdc))
                    RefreshHdrDisplay(vdc);
                break;

            case EventType.WindowRestored:
            case EventType.WindowExposed:
#if !ANDROID
            // Shown after a Hide: the same re-arm, for a window that was idle when it went.
            case EventType.WindowShown:
#endif
                // Un-minimize / re-expose: re-arm a repaint. Covers the case where the window was idle
                // (NeedsRedraw already false) when it got minimized, so the render pass's "keep
                // NeedsRedraw armed" has nothing to resume from.
                if (TryView(evt.Window.WindowID, out var ve))
                {
                    // On Android this is the return-to-foreground signal (SDL delivers Minimized/Restored
                    // window events, not the app-lifecycle ones): the native surface was destroyed while
                    // backgrounded, so rebuild the swapchain against a fresh one before the next frame.
                    // Desktop restore doesn't lose the surface, so it just re-arms a repaint (no churn).
#if ANDROID
                    DebugLog($"[resume] window event ({(EventType)evt.Type}) -> rebuild flagged");
                    ve.NeedsSurfaceRebuild = true;
#endif
                    ve.NeedsRedraw = true;
#if !ANDROID
                    // An Exposed is a sign, not a show: it ends a trim only when the flags say the window is on screen.
                    var trimKind = evt.Type == (uint)EventType.WindowShown ? LoopTrimDecision.Kind.Shown
                        : evt.Type == (uint)EventType.WindowRestored ? LoopTrimDecision.Kind.Restored
                        : LoopTrimDecision.Kind.VisibleSign;
                    if (LoopTrimDecision.Decide(trimKind, false, TrimWhenHidden, ve.TrimmedByLoop,
                            !ve.Window.IsMinimizedOrHidden) == LoopTrimAction.Resume)
                        ve.TrimmedByLoop = false; // the next frame begin rebuilds what Trim released
#endif
                    // Restoring a minimized window, SDL rebuilt its style, maximize box included: put back a
                    // SetMaximizable(false). Shown, too, as a show can rebuild it (a window shown into fullscreen).
                    if (evt.Type != (uint)EventType.WindowExposed)
                        ve.Window.ApplyMaximizable();
                }
                break;

            case EventType.WindowLeaveFullscreen:
                // Leaving fullscreen, SDL rebuilt the window's style: put back a SetMaximizable(false).
                if (TryView(evt.Window.WindowID, out var vlf))
                    vlf.Window.ApplyMaximizable();
                break;

            case EventType.PenUp:
                // SDL pushes the pen-up just before the mouse-up it makes, and a mouse resync can swallow that one (#236).
                if (ViewForRelease(evt.PTouch.WindowID, InputTrace.Source.PenMouse) is { } vpu)
                {
                    vpu.PointerPenUp();
                    CountHeldBack(vpu);
                }
                break;

            case EventType.PenProximityIn:
                // Not inside any #if: a pen is seen on every platform. WindowID is 0 when no window has pen focus.
                NotePenSeenOn(_viewList);
                break;

            case EventType.PenProximityOut:
                // A pen leaving range sends no release when it was mid-stroke on some drivers: end its stroke (#236).
                if (ViewForRelease(evt.PProximity.WindowID, InputTrace.Source.PenMouse) is { } vpp)
                {
                    vpp.PointerPenOut();
                    CountHeldBack(vpp);
                }
                break;

            case EventType.WindowFocusLost:
                // Not an end of the hold: SDL's capture still delivers the release, and a drag that opens a window loses
                // focus in the middle. It puts the hold in doubt (#236).
                if (TryView(evt.Window.WindowID, out var vfl))
                {
                    vfl.PointerFocusLost();
                }
                break;

#if !ANDROID
            case EventType.WindowFocusGained:
                // Focus can come only to a window on screen: a sign that ends a trim whose show event went missing.
                if (TryView(evt.Window.WindowID, out var vfg)
                    && LoopTrimDecision.Decide(LoopTrimDecision.Kind.VisibleSign, false, TrimWhenHidden,
                        vfg.TrimmedByLoop, !vfg.Window.IsMinimizedOrHidden) == LoopTrimAction.Resume)
                {
                    vfg.TrimmedByLoop = false;
                    vfg.NeedsRedraw = true;
                }
                break;

            case EventType.WindowHidden:
            case EventType.WindowMinimized:
                if (TryView(evt.Window.WindowID, out var vtr)
                    && LoopTrimDecision.Decide(evt.Type == (uint)EventType.WindowHidden
                        ? LoopTrimDecision.Kind.Hidden : LoopTrimDecision.Kind.Minimized,
                        false, TrimWhenHidden, vtr.TrimmedByLoop) == LoopTrimAction.Trim
                    && !vtr.IsGpuWedged && vtr.GpuRecoveryTask is null)
                {
                    // Trim returns false (releasing nothing) when its bounded drain times out: stay live then.
                    // Dispatch runs between frames, so it is never inside one.
                    if (vtr.Renderer.Trim())
                        vtr.TrimmedByLoop = true;
                }
                break;
#endif

#if ANDROID
            case EventType.WindowHidden:
            case EventType.WindowMinimized:
                // Android background: the native surface is torn down. Stop presenting to it (a present
                // on the dead surface fails with "No such device") until we're restored and have rebuilt.
                DebugLog($"[resume] window event ({(EventType)evt.Type}) -> paused");
                if (TryView(evt.Window.WindowID, out var vh))
                    vh.Paused = true;
                break;

            // App-lifecycle events (app-level, not per-window): belt-and-suspenders alongside the
            // window Minimized/Restored events above — SDL delivers window events on the tested device,
            // but other devices/SDL versions may deliver these instead.
            case EventType.WillEnterBackground:
            case EventType.DidEnterBackground:
                DebugLog($"[resume] background ({(EventType)evt.Type})");
                foreach (var bg in _viewList)
                    bg.Paused = true;
                break;

            case EventType.WillEnterForeground:
            case EventType.DidEnterForeground:
                DebugLog($"[resume] foreground ({(EventType)evt.Type}) -> rebuild flagged");
                foreach (var fg in _viewList)
                {
                    fg.NeedsSurfaceRebuild = true;
                    fg.NeedsRedraw = true;
                }
                break;
#endif

            case EventType.KeyDown:
                if (TryView(evt.Key.WindowID, out var vk))
                {
                    // Repeat rides along because only the platform knows it: SDL sends a held key as a
                    // stream of KeyDown events, and a consumer that treats them all as presses toggles at
                    // the repeat rate. Carried, never filtered here, since a step action wants them.
                    vk.OnKeyDown?.Invoke(new InputEvent.KeyDown(evt.Key.Scancode.ToInputKey, evt.Key.Mod.ToInputModifier)
                    {
                        Repeat = evt.Key.Repeat,
                    });
                    vk.NeedsRedraw = true;
                }
                break;

            case EventType.KeyUp:
                // No Repeat here by construction: the OS repeats a HELD key, and a released one is not
                // held. Dispatched only when someone is listening, since the vast majority of bindings
                // are press-triggered and a redraw per release would be work for nothing.
                if (TryView(evt.Key.WindowID, out var vku) && vku.OnKeyUp is not null)
                {
                    vku.OnKeyUp.Invoke(new InputEvent.KeyUp(evt.Key.Scancode.ToInputKey, evt.Key.Mod.ToInputModifier));
                    vku.NeedsRedraw = true;
                }
                break;

            case EventType.MouseButtonDown:
                if (TryView(evt.Button.WindowID, out var vmd))
                {
                    var dScale = PointerScale(vmd);
                    var dSource = SourceOf(evt.Button.Which);
                    if (dSource == InputTrace.Source.PenMouse)
                    {
                        NotePenSeenOn(_viewList);
                    }
                    vmd.PointerDown(dSource, evt.Button.Button, evt.Button.X * dScale, evt.Button.Y * dScale,
                        evt.Button.Clicks, GetModState().ToInputModifier);
                    CountHeldBack(vmd);
                }
                break;

            case EventType.MouseButtonUp:
            {
                // SDL's button-up event DOES carry the release coordinates, only the legacy Action<byte> signature drops them.
                // SDL stamps the window under the pointer (or 0) on it, so the view that holds this source takes it (#236).
                var uSource = SourceOf(evt.Button.Which);
                if (ViewForRelease(evt.Button.WindowID, uSource) is { } vmu)
                {
                    var uScale = PointerScale(vmu);
                    // The event's x and y are relative to the window it names: when another window holds, they are not its.
                    var foreign = !TryView(evt.Button.WindowID, out var namedView) || !ReferenceEquals(namedView, vmu);
                    vmu.PointerUp(uSource, evt.Button.Button, evt.Button.X * uScale, evt.Button.Y * uScale, foreign);
                    CountHeldBack(vmu);
                }
                break;
            }

            case EventType.WindowMouseLeave:
                if (TryView(evt.Window.WindowID, out var vml) && vml.DispatchPointerLeave())
                {
                    vml.NeedsRedraw = true;
                }
                break;

            case EventType.WindowMouseEnter:
                if (TryView(evt.Window.WindowID, out var vme))
                {
                    vme.NoteMouseEnter();
                }
                break;

            case EventType.MouseMotion:
                if (TryView(evt.Motion.WindowID, out var vmm))
                {
                    var mScale = PointerScale(vmm);
                    var mSource = SourceOf(evt.Motion.Which);
                    if (mSource == InputTrace.Source.PenMouse)
                    {
                        NotePenSeenOn(_viewList);
                    }
                    vmm.PointerMotion(mSource, evt.Motion.X * mScale, evt.Motion.Y * mScale,
                        (uint)evt.Motion.State, GetModState().ToInputModifier);
                    CountHeldBack(vmm);
                }
                break;

            case EventType.MouseWheel:
                if (TryView(evt.Wheel.WindowID, out var vw))
                {
                    vw.DispatchPointerWheel(evt.Wheel.Y, vw.MouseX, vw.MouseY, GetModState().ToInputModifier,
                        PointerSourceMap.Of(SourceOf(evt.Wheel.Which)));
                    vw.NeedsRedraw = true;
                }
                break;

            case EventType.FingerDown:
            case EventType.FingerUp:
            case EventType.FingerMotion:
            case EventType.FingerCanceled:
            {
                // SDL3-CS Event union doesn't expose a TouchFingerEvent field directly.
                // Reinterpret the raw event as TouchFingerEvent via Unsafe.As.
                ref var tfe = ref System.Runtime.CompilerServices.Unsafe.As<Event, TouchFingerEvent>(ref evt);
                if (!TryView(tfe.WindowID, out var vf))
                    break;
                var fid = (long)tfe.FingerID;
                var touchId = (ulong)tfe.TouchID;

                // The finger rules (a pen or a mouse is no finger, a pen's hold silences a palm, pinch maths) are on
                // SdlWindowView so the tests run what the loop runs; the loop only reads the event.
                switch ((EventType)evt.Type)
                {
                    case EventType.FingerUp:
                    case EventType.FingerCanceled:
                        vf.FingerUp(touchId, fid);
                        break;
                    case EventType.FingerDown:
                        vf.FingerDown(touchId, fid, tfe.X * vf.Renderer.Width, tfe.Y * vf.Renderer.Height);
                        break;
                    default:
                        vf.FingerMotion(touchId, fid, tfe.X * vf.Renderer.Width, tfe.Y * vf.Renderer.Height,
                            GetTouchDeviceType(tfe.TouchID) == TouchDeviceType.Direct);
                        break;
                }
                break;
            }

            case EventType.TextInput:
                if (TryView(evt.Text.WindowID, out var vt) && vt.OnTextInput is not null)
                {
                    var text = System.Runtime.InteropServices.Marshal.PtrToStringUTF8(evt.Text.Text);
                    if (text is not null)
                    {
                        vt.OnTextInput(text);
                        vt.NeedsRedraw = true;
                    }
                }
                break;

            // The input method's in-progress composition. Dropping this is what makes an app
            // Latin-only: with a CJK IME every keystroke before the commit arrives HERE, and
            // TextInput fires only once the user picks a candidate, so a handler for TextInput alone
            // sees nothing at all while the user types.
            case EventType.TextEditing:
                if (TryView(evt.Edit.WindowID, out var vte))
                {
                    // A null preedit pointer is the normal end-of-composition signal, so it maps to an
                    // empty string rather than being skipped -- the app has to be told the preedit is
                    // gone or it keeps drawing the last one forever.
                    var editing = System.Runtime.InteropServices.Marshal.PtrToStringUTF8(evt.Edit.Text) ?? "";
                    // Into the field that has the keyboard, and to the host's handler if it has one.
                    vte.TextEdited(editing, evt.Edit.Start, evt.Edit.Length);
                }
                break;

            case EventType.DropFile:
                if (TryView(evt.Drop.WindowID, out var vd) && vd.OnDropFile is not null)
                {
                    var path = System.Runtime.InteropServices.Marshal.PtrToStringUTF8(evt.Drop.Data);
                    if (path is not null)
                    {
                        vd.OnDropFile(path);
                        vd.NeedsRedraw = true;
                    }
                }
                break;

            default:
                if (SdlVulkanWindow.IsGlobalHotKey(evt, out var hotKey))
                    OnGlobalHotKey?.Invoke(hotKey);
                else if (WindowsMessageHook.CaptionDoubleClickEvent != 0 && evt.Type == WindowsMessageHook.CaptionDoubleClickEvent
                         && TryView(evt.User.WindowID, out var vcap) && vcap.OnCaptionDoubleClick is not null)
                {
                    vcap.OnCaptionDoubleClick();
                    vcap.NeedsRedraw = true;
                }
                // A media key or a button of the system's media controls, pushed from the thread they called on.
                else if (MediaControls.IsPress(evt, out var mediaWindow, out var mediaButton))
                {
                    if (TryView(mediaWindow, out var vmedia) && vmedia.OnMediaButton is not null)
                    {
                        vmedia.OnMediaButton(mediaButton);
                        vmedia.NeedsRedraw = true;
                    }
                }
                // A file dialog's answer: completes its task here, on the loop's thread.
                else
                    SdlFileDialogs.TryDeliver(evt);
                break;
        }
    }
}
