using DIR.Lib;

namespace SdlVulkan.Renderer;

/// <summary>
/// WHETHER a window owes a frame, and WHAT that frame repaints, decided from causes the host TELLS it as they happen.
/// Pure: no SDL, no window, no Vulkan device. The clock and the processor-time reading are injected, so a test drives it
/// in memory and the event loop and a window that drives <see cref="VkRenderer.BeginFrame"/> itself (a companion
/// window's host) use one decision. It is the generic part of tianwen's GuiFrameReasons and GuiFrameScheduler
/// (tianwen #2130, #2187 and #2188), which keep what names their own tabs.
/// <para>
/// <b>Causes.</b> The host tells each one when it happens: <see cref="Full"/> (a cause that cannot say what it changed),
/// <see cref="Moving"/> (a painted control moves with the motion clock, and can be anywhere), <see cref="Narrow"/> (a cause
/// that knows the whole rectangle it changed), and a periodic tick the host declares with <see cref="DeclareTick"/> (a
/// clock on screen: it repaints its own rectangle). Time-driven content is declared apart from causes, as an interval or a
/// due time (<see cref="TimeDrivenInterval"/>, <see cref="TimeDrivenDue"/>).
/// </para>
/// <para>
/// <b>Safe by construction (tianwen #2130).</b> A frame is narrowed only when EVERY cause since the last frame stated its
/// rectangle; a frame with no stated cause at all, a window's first one included, is full. Narrowing wrongly is the one
/// failure that shows (stale pixels), and failing to narrow only costs what a frame always cost. A cause that is merely
/// unknown must therefore be told as <see cref="Full"/>, never left out.
/// </para>
/// <para>
/// <b>Time-driven frames are paced by what they cost (tianwen #2187 and #2188).</b> A full frame is a few milliseconds of
/// processor on a GPU and a tenth of a second or more on a software renderer, where a frame a second is the whole of the
/// app's idle load. The schedule reads what its full frames cost, as the processor time the process used over the
/// 250 ms after one begins (long enough for a software renderer's worker threads to have finished it, short enough that
/// the next frame has not begun), and only for FULL frames: a narrowed frame inside that window would be counted into the
/// reading, so it drops the reading. It stretches the time-driven interval until those frames take no more than
/// <see cref="MaxTimeDrivenShare"/> of one core, up to <see cref="SlowestForCost"/>; it asks nothing about which renderer
/// runs, so a fast one never reaches the bound. A change and the tick are never held back. The reading is the whole
/// process's (by default <c>Environment.CpuUsage.TotalTime</c>), not this window's: in an app with several windows, another
/// window's frames inside the window are counted too, and a narrowed frame of another window does not drop the reading, so
/// a window's pace may be slower than its own frames need, never faster. A host that can read its own frames' processor
/// time passes that reading instead. A time-driven frame of a tick's
/// period or slower is drawn ON the tick's frame when a tick is declared, so the two are one frame where they would be two.
/// </para>
/// <para>
/// <b>A host that drives its own frames MUST mark EVERY full frame full.</b> <c>SwapchainDamage</c> keeps a region per
/// swapchain image, and a full frame that records nothing leaves the other images' regions stale: the next frame to
/// acquire one of them repaints only a corner of a picture that is out of date. <see cref="Declare(VkRenderer, IReadOnlyList{RectF32})"/> applies the
/// answer of <see cref="BeginFrame"/> to a <see cref="VkRenderer"/> and does exactly that.
/// </para>
/// <para>
/// <b>A settling frame</b> (tianwen draws one a second after a full frame whose own draw raised a flag that the host's
/// clear dropped) is not a part of this type: a host that needs one sets <see cref="TimeDrivenDue"/> a second out
/// (<see cref="SetTimeDrivenDueIn"/>) when the loss is found. The due time is drawn at the later of itself and the cost
/// pace, and is cleared by the full frame that reaches it.
/// </para>
/// <para>Not thread-safe: the host tells it from the thread that runs its frames.</para>
/// </summary>
public sealed class FrameSchedule
{
    private readonly TimeProvider _clock;
    private readonly Func<TimeSpan> _processorTime;
    private readonly List<RectF32> _narrowed = [];
    private readonly List<RectF32> _answer = [];

    // A window's first frame has no previous frame to keep.
    private bool _full = true;
    private bool _tickPending;
    private bool _timeDrivenPending;
    private long _lastFullFrame;
    private long _lastTick;
    private bool _tickDeclared;

    // The full frame whose cost is being read: whether one is, when it began and the processor time then. A flag of its own,
    // since a timestamp of 0 is a time like any other to a TimeProvider.
    private bool _readingCost;
    private long _costFrameAt;
    private TimeSpan _costFrameCpu;
    // What a full frame costs, in seconds of processor; 0 until one was read.
    private double _fullFrameCost;

    private FrameScheduleCounts _counts;

    /// <summary>The share of one core the time-driven frames may take before their interval is stretched.</summary>
    public const double MaxTimeDrivenShare = 0.05;

    /// <summary>The slowest a time-driven interval is made for cost alone; one already slower is left as it is.</summary>
    public static readonly TimeSpan SlowestForCost = TimeSpan.FromSeconds(10);

    /// <summary>The tick's period when the host declares one without naming it.</summary>
    public static readonly TimeSpan DefaultTickPeriod = TimeSpan.FromSeconds(1);

    /// <summary>How long after a full frame begins its cost is read.</summary>
    public static readonly TimeSpan CostWindow = TimeSpan.FromMilliseconds(250);

    /// <summary>The pixels a narrowed frame adds around a caret rectangle, on each side, for its anti-aliased ink.</summary>
    public const float CaretPadding = 1f;

    /// <param name="clock">The clock (<see cref="TimeProvider.GetTimestamp"/>, <see cref="TimeProvider.TimestampFrequency"/>);
    /// <see cref="TimeProvider.System"/> when null. A test passes a fake.</param>
    /// <param name="processorTime">The processor time the process has used so far, on every core; the process's own
    /// (<c>Environment.CpuUsage.TotalTime</c>) when null. A reading of zero says nothing and stretches nothing.</param>
    public FrameSchedule(TimeProvider? clock = null, Func<TimeSpan>? processorTime = null)
    {
        _clock = clock ?? TimeProvider.System;
        _processorTime = processorTime ?? (static () => Environment.CpuUsage.TotalTime);
        _lastFullFrame = _clock.GetTimestamp();
        _lastTick = _lastFullFrame;
    }

    /// <summary>The period of the tick the host declared, or null when none is.</summary>
    public TimeSpan? TickPeriod { get; private set; }

    /// <summary>
    /// How often the time-driven content needs a full frame for time's passing alone, before it is stretched for cost;
    /// null for none. Set by the host from what is on show: a spinner's progress is half a second, a minute label a minute.
    /// </summary>
    public TimeSpan? TimeDrivenInterval { get; set; }

    /// <summary>
    /// The timestamp of this schedule's clock at which time-driven content falls due; null for none. Drawn at the later of
    /// itself and the last full frame plus the cost-paced minimum, and cleared by the full frame that reaches it.
    /// </summary>
    public long? TimeDrivenDue { get; set; }

    /// <summary>Declares the time-driven content due <paramref name="delay"/> from now (see <see cref="TimeDrivenDue"/>).</summary>
    public void SetTimeDrivenDueIn(TimeSpan delay) => TimeDrivenDue = Plus(_clock.GetTimestamp(), delay);

    /// <summary>Whether the frame in flight, or the last one begun, repainted less than the whole window.</summary>
    public bool FrameIsNarrow { get; private set; }

    /// <summary>
    /// Whether the frame in flight, or the last one begun, was owed to the tick alone: its whole damage is the tick's
    /// rectangle, so a host may paint its clock alone rather than the window (tianwen's TryRenderClockAlone). A narrowed
    /// frame with another cause's rectangle, or a caret's, in it is not one.
    /// </summary>
    public bool FrameIsTickAlone { get; private set; }

    /// <summary>What a full frame was last read to cost in processor time; zero until one was read.</summary>
    public TimeSpan FullFrameCost => TimeSpan.FromSeconds(_fullFrameCost);

    /// <summary>
    /// Declares a periodic tick: a clock on screen that repaints its own rectangle every <paramref name="period"/>. The
    /// rectangle is given at <see cref="BeginFrame"/>, where the last frame painted it; none known makes the tick's frame full.
    /// </summary>
    /// <param name="period">The period; <see cref="DefaultTickPeriod"/> (a second) when null.</param>
    public void DeclareTick(TimeSpan? period = null)
    {
        var p = period is { } given && given > TimeSpan.Zero ? given : DefaultTickPeriod;
        if (!_tickDeclared)
        {
            _lastTick = _clock.GetTimestamp();
        }

        TickPeriod = p;
        _tickDeclared = true;
    }

    /// <summary>Removes the tick; a tick already pending still makes its frame.</summary>
    public void RemoveTick()
    {
        TickPeriod = null;
        _tickDeclared = false;
    }

    /// <summary>Something asked for the pending frame that cannot say what it changed, or nobody can say what did.</summary>
    public void Full()
    {
        _full = true;
        _counts.AskedFull++;
    }

    /// <summary>
    /// A painted control moves with the motion clock (a spinner, a sliding switch knob). It can be anywhere in the window,
    /// so the frame is full. Tell it for as long as it holds, and none once it falls, so an idle window costs no frames.
    /// </summary>
    public void Moving()
    {
        _full = true;
        _counts.AskedMoving++;
    }

    /// <summary>
    /// A cause that knows the whole extent of what it changed, in the surface's pixels: a chart's crosshair moving under
    /// the pointer. The WHOLE extent, what the cause left as well as what it reached, since a narrowed frame keeps every
    /// pixel outside it. Call ONLY where that extent is known; an empty rectangle is no change and is dropped.
    /// </summary>
    public void Narrow(RectF32 changed)
    {
        if (changed.Width > 0f && changed.Height > 0f)
        {
            _narrowed.Add(changed);
            _counts.AskedNarrow++;
        }
    }

    /// <summary>
    /// Whether a frame is owed now: a cause was told since the last frame, the tick fell due, or the time-driven content
    /// did. Asked whenever the loop asks whether to draw (right before every frame, and between frames). Reads the cost
    /// of the last full frame once its window has run out.
    /// </summary>
    public bool IsFrameOwed()
    {
        Latch(_clock.GetTimestamp());
        return _full || _tickPending || _timeDrivenPending || _narrowed.Count > 0;
    }

    /// <summary>
    /// The time until the next thing the clock alone could owe a frame for, for the loop's idle wait: the tick, a
    /// time-driven frame that no tick covers, a due time, and a full frame's cost falling due to be read. Zero when a
    /// frame is owed already; null when the clock owes nothing (a cause the host tells reaches it another way).
    /// </summary>
    public TimeSpan? NextTimedNeed()
    {
        if (_full || _tickPending || _timeDrivenPending || _narrowed.Count > 0)
        {
            return TimeSpan.Zero;
        }

        var now = _clock.GetTimestamp();
        long? next = null;
        void Consider(long at) => next = next is { } n && n <= at ? n : at;

        if (_tickDeclared && TickPeriod is { } period)
        {
            Consider(Plus(_lastTick, period));
        }

        if (TimeDrivenInterval is { } interval)
        {
            var stretched = PacedForCost(interval);
            // An interval of the tick's period or slower is drawn on a tick, which is already in the list.
            if (!(_tickDeclared && TickPeriod is { } p && stretched >= p))
            {
                Consider(Plus(_lastFullFrame, stretched));
            }
        }

        if (TimeDrivenDue is { } due)
        {
            Consider(Math.Max(due, Plus(_lastFullFrame, PacedForCost(TimeSpan.Zero))));
        }

        if (_readingCost)
        {
            Consider(Plus(_costFrameAt, CostWindow));
        }

        return next is { } at ? _clock.GetElapsedTime(now, Math.Max(now, at)) : null;
    }

    /// <summary>
    /// The interval a time-driven frame is drawn at: <paramref name="interval"/>, stretched until the frames it asks for
    /// take no more than <see cref="MaxTimeDrivenShare"/> of a core, and by no more than up to
    /// <see cref="SlowestForCost"/>. An interval already slower is left as it is.
    /// </summary>
    public TimeSpan PacedForCost(TimeSpan interval)
    {
        var forCost = TimeSpan.FromSeconds(Math.Min(_fullFrameCost / MaxTimeDrivenShare, SlowestForCost.TotalSeconds));
        return forCost > interval ? forCost : interval;
    }

    /// <summary>
    /// Asked as a frame is committed to: what it repaints. An empty answer is the whole window (mark it full, see
    /// <see cref="Declare(VkRenderer, IReadOnlyList{RectF32})"/>); otherwise the rectangles to declare as the frame's damage. The answer is valid until the
    /// next call. Starts the next frame's causes over.
    /// </summary>
    /// <param name="tickRect">Where the last frame painted the tick's content, or null when it painted none: a tick
    /// pending with none known makes the frame full.</param>
    /// <param name="caret">The focused field's caret rectangle from the last paint, or null when no field has the keyboard.
    /// A narrowed frame that left the caret out would keep its pixels in the phase before, so a narrowed frame carries it,
    /// padded <see cref="CaretPadding"/> a pixel each side, and is then no tick-alone frame. A full frame is unchanged.</param>
    /// <param name="shuttingDown">The window is closing: its frames are full.</param>
    public IReadOnlyList<RectF32> BeginFrame(RectF32? tickRect = null, RectF32? caret = null, bool shuttingDown = false)
    {
        var now = _clock.GetTimestamp();
        Latch(now);

        _answer.Clear();
        var narrow = !_full && !shuttingDown && (_tickPending || _narrowed.Count > 0);
        var tickInIt = false;
        if (narrow && _tickPending)
        {
            if (tickRect is { Width: > 0f, Height: > 0f } rect)
            {
                _answer.Add(rect);
                tickInIt = true;
            }
            else
            {
                // The tick fell due and nobody knows where it is drawn.
                narrow = false;
            }
        }

        var othersInIt = narrow && _narrowed.Count > 0;
        var timeDriven = _timeDrivenPending;
        if (narrow)
        {
            _answer.AddRange(_narrowed);
        }

        var withCaret = false;
        if (narrow && caret is { Width: > 0f, Height: > 0f } c)
        {
            _answer.Add(new RectF32(c.X - CaretPadding, c.Y - CaretPadding, c.Width + 2f * CaretPadding, c.Height + 2f * CaretPadding));
            withCaret = true;
        }

        _narrowed.Clear();
        _full = false;
        _tickPending = false;
        _timeDrivenPending = false;

        if (!narrow)
        {
            _answer.Clear();
            FrameIsNarrow = false;
            FrameIsTickAlone = false;
            _counts.FullFrames++;
            if (timeDriven)
            {
                _counts.TimeDrivenFrames++;
                _counts.TimeDrivenIntervalUsed = TimeDrivenInterval is { } iv ? PacedForCost(iv) : PacedForCost(TimeSpan.Zero);
            }

            // A full frame draws everything time-driven, whatever asked for it; a due time it reached is spent.
            _lastFullFrame = now;
            if (TimeDrivenDue is { } due && due <= now)
            {
                TimeDrivenDue = null;
            }

            // Its cost is read over the window after it; from nothing when the host does not say what the process used.
            var cpu = _processorTime();
            _readingCost = cpu > TimeSpan.Zero;
            _costFrameAt = now;
            _costFrameCpu = cpu;
            return _answer;
        }

        FrameIsNarrow = true;
        FrameIsTickAlone = tickInIt && !othersInIt && !withCaret;
        _counts.NarrowedFrames++;
        foreach (var r in _answer)
        {
            _counts.NarrowedAreaPixels += (double)r.Width * r.Height;
        }

        // A narrowed frame inside a full one's window would be counted into it: that reading is dropped.
        _readingCost = false;
        return _answer;
    }

    /// <summary>
    /// Applies the answer of <see cref="BeginFrame"/> to a renderer, for a window that drives
    /// <see cref="VkRenderer.BeginFrame"/> itself: <see cref="VkRenderer.AddFrameDamage"/> per rectangle, else
    /// <see cref="VkRenderer.MarkFullFrameDamage"/>. Call it for EVERY frame, so every full frame is marked full (see the
    /// type's remarks).
    /// </summary>
    public static void Declare(VkRenderer renderer, IReadOnlyList<RectF32> rectangles)
        => Declare(rectangles, renderer.AddFrameDamage, renderer.MarkFullFrameDamage);

    internal static void Declare(IReadOnlyList<RectF32> rectangles, Action<float, float, float, float> add, Action markFull)
    {
        if (rectangles.Count == 0)
        {
            markFull();
            return;
        }

        foreach (var r in rectangles)
        {
            add(r.X, r.Y, r.Width, r.Height);
        }
    }

    /// <summary>The counts since they were last taken (see <see cref="TakeCounts"/>), without resetting them.</summary>
    public FrameScheduleCounts Counts => WithState(_counts);

    /// <summary>
    /// The counts since they were last taken, then starts them over: for a log line every few seconds. The measured
    /// full-frame cost and the interval last used are states, and stay.
    /// </summary>
    public FrameScheduleCounts TakeCounts()
    {
        var taken = WithState(_counts);
        _counts = new FrameScheduleCounts { TimeDrivenIntervalUsed = _counts.TimeDrivenIntervalUsed };
        return taken;
    }

    private FrameScheduleCounts WithState(FrameScheduleCounts counts)
    {
        counts.FullFrameCost = FullFrameCost;
        return counts;
    }

    // Brings the time-based latches up to date at `now`: the cost reading, the tick, the time-driven content.
    private void Latch(long now)
    {
        ReadFrameCost(now);

        var tickFired = false;
        if (_tickDeclared && TickPeriod is { } period && _clock.GetElapsedTime(_lastTick, now) >= period)
        {
            _lastTick = now;
            _tickPending = true;
            tickFired = true;
            _counts.AskedTick++;
        }

        if (_timeDrivenPending || !TimeDrivenIsDue(now, tickFired))
        {
            return;
        }

        // A full frame draws it: nothing narrower can.
        _timeDrivenPending = true;
        _full = true;
        _counts.AskedTimeDriven++;
    }

    private bool TimeDrivenIsDue(long now, bool tickFired)
    {
        var sinceFull = _clock.GetElapsedTime(_lastFullFrame, now);
        if (TimeDrivenDue is { } due && now >= Math.Max(due, Plus(_lastFullFrame, PacedForCost(TimeSpan.Zero))))
        {
            return true;
        }

        if (TimeDrivenInterval is not { } interval)
        {
            return false;
        }

        var stretched = PacedForCost(interval);
        if (_tickDeclared && TickPeriod is { } p && stretched >= p)
        {
            // Drawn on the tick, the nearest one to when it falls due: the tick is a frame anyway, and a full frame beside
            // it rather than in it is a frame for nothing.
            return tickFired && sinceFull + p / 2 >= stretched;
        }

        return sinceFull >= stretched;
    }

    // Reads what the last full frame cost once its window has run out with no other frame in it. A reading below the
    // running figure replaces it and one above moves it a quarter of the way: work on another thread (a catalogue
    // loading as the window opens) lands in a window too, and may slow the pace only if it keeps happening.
    private void ReadFrameCost(long now)
    {
        if (!_readingCost || _clock.GetElapsedTime(_costFrameAt, now) < CostWindow)
        {
            return;
        }

        var cpu = _processorTime();
        _readingCost = false;
        if (cpu <= TimeSpan.Zero)
        {
            return;
        }

        var cost = Math.Max(0.0, (cpu - _costFrameCpu).TotalSeconds);
        _fullFrameCost = _fullFrameCost == 0.0 || cost < _fullFrameCost
            ? cost
            : _fullFrameCost + (cost - _fullFrameCost) / 4.0;
    }

    private long Plus(long timestamp, TimeSpan span)
        => timestamp + (long)(span.TotalSeconds * _clock.TimestampFrequency);
}
