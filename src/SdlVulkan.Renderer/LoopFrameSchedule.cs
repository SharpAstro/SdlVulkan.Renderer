using DIR.Lib;

namespace SdlVulkan.Renderer;

/// <summary>
/// One window's share of the event loop's frame schedule, as pure code beside <see cref="MotionPacing"/> and
/// <see cref="LoopTrimDecision"/>: no SDL, no window, no device. It holds the window's <see cref="FrameSchedule"/> and the
/// loop's rules around it: which cause each arming of a frame is, when the loop owns the window's damage, the caret's
/// padding, and how the schedule's next timed need folds into the idle wait. <see cref="SdlWindowView"/> forwards to it.
/// <para>
/// <b>Ownership.</b> The loop narrows a window's frames only once a host has STATED a rectangle on it
/// (<see cref="StateRectangle"/>, or a declared tick). Until then it makes no damage call, so a host that narrows in
/// <see cref="SdlWindowView.OnBeforeFrame"/> keeps working as before. The first frame the loop owns is drawn full: the frames
/// before it were not marked, so the regions kept for the other swapchain images cannot be trusted. From then on every full
/// frame is marked full, which <c>SwapchainDamage</c> needs.
/// </para>
/// </summary>
internal sealed class LoopFrameSchedule
{
    /// <summary>What the loop does to the renderer's damage for the frame it commits to.</summary>
    internal enum DamageAction
    {
        /// <summary>No damage call: the loop does not own this window's damage (a host narrows in OnBeforeFrame, or not at all).</summary>
        None,

        /// <summary>Mark the frame full (<see cref="VkRenderer.MarkFullFrameDamage"/>).</summary>
        Full,

        /// <summary>Add each rectangle (<see cref="VkRenderer.AddFrameDamage"/>).</summary>
        Narrow,
    }

    // Whether a pointer move is being handed to the host's handlers (BeginPointerMove to EndPointerMove), and whether a
    // handler stated a rectangle while it was. Only a statement made inside the dispatch is the move's own: one made before it
    // (a check, another handler, a move no handler took) must not narrow a move whose handler stated nothing.
    private bool _inPointerDispatch;
    private bool _statedInDispatch;
    private bool _firstOwnedFrameDone;
    private long _drawnFull;
    private long _drawnNarrowed;

    internal LoopFrameSchedule(TimeProvider clock, Func<TimeSpan>? processorTime = null)
    {
        Schedule = new FrameSchedule(clock, processorTime);
    }

    /// <summary>The schedule itself, for the declarations a host makes (interval, due time, tick) and its counts.</summary>
    internal FrameSchedule Schedule { get; }

    /// <summary>Whether the loop owns this window's damage: a host stated a rectangle, or declared a tick.</summary>
    internal bool Owned { get; private set; }

    /// <summary>Whether the host declared anything the clock alone owes a frame for (an interval, a due time, a tick).</summary>
    internal bool HasTimedWork => Schedule.TimeDrivenInterval is not null || Schedule.TimeDrivenDue is not null || Schedule.TickPeriod is not null;

    /// <summary>A cause that cannot say what it changed: input, an expose, a resize, a restore, a request, a dropped frame, a check that answered true.</summary>
    internal void ArmFull() => Schedule.Full();

    /// <summary>The painted motion of a widget (<see cref="MotionPacing"/>): it can be anywhere, so the frame is full.</summary>
    internal void ArmMoving() => Schedule.Moving();

    /// <summary>
    /// A cause that stated the whole rectangle it changed (<see cref="SdlWindowView.RequestRedraw(RectF32)"/>). An empty
    /// rectangle says nothing, so it is the safe answer, full.
    /// </summary>
    internal void StateRectangle(RectF32 changed)
    {
        if (!(changed.Width > 0f && changed.Height > 0f))
        {
            Schedule.Full();
            return;
        }

        Owned = true;
        if (_inPointerDispatch)
        {
            _statedInDispatch = true;
        }

        Schedule.Narrow(changed);
    }

    /// <summary>A tick was declared: its rectangle is the host's to state, so the host has opted into narrowed frames.</summary>
    internal void DeclareTick(TimeSpan? period)
    {
        Owned = true;
        Schedule.DeclareTick(period);
    }

    /// <summary>A pointer move is about to be handed to the host's handlers: what they state until <see cref="EndPointerMove"/> is the move's own.</summary>
    internal void BeginPointerMove()
    {
        _inPointerDispatch = true;
        _statedInDispatch = false;
    }

    /// <summary>
    /// The handlers have answered the move, and the dispatch is closed. A move a handler took is stated only when a handler
    /// called <see cref="StateRectangle"/> during the dispatch; otherwise it could have changed anything, and the frame is
    /// full. A move no handler took tells nothing.
    /// </summary>
    internal void EndPointerMove(bool consumed)
    {
        if (consumed && !_statedInDispatch)
        {
            Schedule.Full();
        }

        _inPointerDispatch = false;
        _statedInDispatch = false;
    }

    /// <summary>
    /// The caret changed phase or came to rest. The rectangle is the field's, padded a pixel each side for its anti-aliased
    /// ink; an empty rectangle, or no <see cref="WindowUiSettings"/>, cannot be narrowed to, so the frame is full. It does
    /// not make the loop own the window: only a host's own statement does.
    /// </summary>
    internal void ArmCaret(RectInt? caret)
    {
        if (PaddedCaret(caret) is { } padded)
        {
            Schedule.Narrow(padded);
            return;
        }

        Schedule.Full();
    }

    /// <summary>The caret rectangle padded <see cref="FrameSchedule.CaretPadding"/> a pixel each side, or null when it is empty or absent.</summary>
    internal static RectF32? PaddedCaret(RectInt? caret)
    {
        if (caret is not { } c)
        {
            return null;
        }

        var n = c.Normalized();
        if (n.Width <= 0 || n.Height <= 0)
        {
            return null;
        }

        const float p = FrameSchedule.CaretPadding;
        return new RectF32(n.UpperLeft.X - p, n.UpperLeft.Y - p, n.Width + 2f * p, n.Height + 2f * p);
    }

    /// <summary>Whether the schedule owes a frame for the clock alone (the tick, the time-driven content); asked each pass for a window that declared some.</summary>
    internal bool IsFrameOwedByClock() => HasTimedWork && Schedule.IsFrameOwed();

    /// <summary>
    /// The idle wait after folding the schedule's next timed need in: never longer than <paramref name="waitMs"/> (which the
    /// host's idle interval and <see cref="RedrawCheckPacing"/> bound already), never longer than the need, and at least a
    /// millisecond so a need due now is a wake and not a spin. A window that declared nothing leaves the wait as it was.
    /// </summary>
    internal int FoldIdleWait(int waitMs)
    {
        if (!HasTimedWork || Schedule.NextTimedNeed() is not { } need)
        {
            return waitMs;
        }

        var needMs = (int)Math.Min(int.MaxValue, Math.Ceiling(need.TotalMilliseconds));
        return Math.Max(1, Math.Min(waitMs, needMs));
    }

    /// <summary>
    /// Asked as the loop commits to a frame: what it does to the damage. Takes the schedule's answer and applies the
    /// ownership rule. The rectangles are valid until the next call.
    /// </summary>
    internal DamageAction Commit(RectF32? tickRect, bool shuttingDown, out IReadOnlyList<RectF32> rectangles)
    {
        var answer = Schedule.BeginFrame(tickRect, caret: null, shuttingDown);
        rectangles = answer;
        if (!Owned)
        {
            return DamageAction.None;
        }

        if (!_firstOwnedFrameDone)
        {
            _firstOwnedFrameDone = true;
            return DamageAction.Full;
        }

        return answer.Count == 0 ? DamageAction.Full : DamageAction.Narrow;
    }

    /// <summary>The outcome of a drawn frame (<see cref="VkRenderer.LastFrameWasPartial"/>): an MSAA pass has no load pass and an HDR frame composites whole, so the decision is not the outcome.</summary>
    internal void NoteDrawn(bool partial)
    {
        if (partial)
        {
            _drawnNarrowed++;
        }
        else
        {
            _drawnFull++;
        }
    }

    /// <summary>The schedule's counts since last taken, with the frames drawn full and narrowed counted from what the renderer did.</summary>
    internal FrameScheduleCounts TakeCounts()
    {
        var counts = Schedule.TakeCounts();
        counts.FullFrames = (int)_drawnFull;
        counts.NarrowedFrames = (int)_drawnNarrowed;
        _drawnFull = 0;
        _drawnNarrowed = 0;
        return counts;
    }
}
