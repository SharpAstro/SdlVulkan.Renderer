namespace SdlVulkan.Renderer;

/// <summary>
/// What a <see cref="FrameSchedule"/> did since the host last took the counts: for a log line every few seconds, never
/// for a decision. Read and reset with <see cref="FrameSchedule.TakeCounts"/>.
/// </summary>
public struct FrameScheduleCounts
{
    /// <summary>Frames drawn in full.</summary>
    public int FullFrames;

    /// <summary>Frames narrowed to the rectangles their causes stated.</summary>
    public int NarrowedFrames;

    /// <summary>The sum of the area, in pixels, of the rectangles narrowed frames declared (overlaps counted twice).</summary>
    public double NarrowedAreaPixels;

    /// <summary>Full frames that were owed to the declared time-driven content (its interval or due time).</summary>
    public int TimeDrivenFrames;

    /// <summary>
    /// The interval the last time-driven frame was drawn at once stretched for cost (the declared one when nothing was
    /// stretched); zero until a time-driven frame was drawn. A state, kept across <see cref="FrameSchedule.TakeCounts"/>.
    /// </summary>
    public TimeSpan TimeDrivenIntervalUsed;

    /// <summary>
    /// What a full frame was last read to cost in processor time; zero until one was read. A state, kept across
    /// <see cref="FrameSchedule.TakeCounts"/>.
    /// </summary>
    public TimeSpan FullFrameCost;

    /// <summary>Times <see cref="FrameSchedule.Full"/> was told.</summary>
    public int AskedFull;

    /// <summary>Times <see cref="FrameSchedule.Moving"/> was told.</summary>
    public int AskedMoving;

    /// <summary>Times <see cref="FrameSchedule.Narrow"/> was told with a rectangle that was not empty.</summary>
    public int AskedNarrow;

    /// <summary>Ticks of the clock that fell due.</summary>
    public int AskedTick;

    /// <summary>Times the time-driven content fell due.</summary>
    public int AskedTimeDriven;
}
