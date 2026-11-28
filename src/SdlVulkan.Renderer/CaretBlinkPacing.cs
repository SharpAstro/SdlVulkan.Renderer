using System;
using DIR.Lib;

namespace SdlVulkan.Renderer;

/// <summary>
/// The caret blink's share of the event loop, as pure functions of a window's <see cref="WindowUiSettings"/>, the phase
/// last painted and a <see cref="TimeProvider"/>. The loop owns the blink: before each frame it sets the phase on the
/// window's settings, and while a text field has the keyboard it asks for a frame at each phase change and only then.
/// </summary>
/// <remarks>No wall-clock reads of its own: every decision reads the clock it is given, so a fake clock tests it in memory.</remarks>
internal static class CaretBlinkPacing
{
    /// <summary>The "painted phase" of a view that has not drawn yet, so its first focused frame is owed.</summary>
    internal const long NeverPainted = -1;

    /// <summary>
    /// How long after the last input the caret stops blinking and stays drawn: 5 s, Windows' default caret timeout
    /// (SPI_GETCARETTIMEOUT). A focused field asked for two full frames a second for as long as the window was open: on
    /// pilot-gui's Ideas page, whose search box keeps the keyboard, that was ten of every twelve frames of an idle window, each a
    /// full repaint of the page.
    /// </summary>
    internal static readonly TimeSpan DefaultRestsAfter = TimeSpan.FromSeconds(5);

    /// <summary>The phase a resting caret is painted in: even, so drawn (<see cref="CaretBlink.IsVisible"/>), and never one a blinking caret is in.</summary>
    internal const long RestingPhase = -2;

    /// <summary>Whether a text field of this window has the keyboard.</summary>
    internal static bool HasFocusedField(WindowUiSettings? ui) => ui?.Focus.Current is not null;

    /// <summary>
    /// The phase now: the clock's blink, or <see cref="RestingPhase"/> once <paramref name="restsAfter"/> (the default when null;
    /// <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> never) has passed since the last input at <paramref name="lastInput"/>
    /// (on <paramref name="clock"/>'s timestamp; 0 for none known, which never rests).
    /// </summary>
    internal static long PhaseAt(TimeProvider clock, long lastInput = 0, TimeSpan? restsAfter = null) =>
        Resting(clock, lastInput, restsAfter) ? RestingPhase : CaretBlink.PhaseAt(clock);

    /// <summary>Whether the caret rests: <paramref name="restsAfter"/> has passed since the last input.</summary>
    internal static bool Resting(TimeProvider clock, long lastInput, TimeSpan? restsAfter = null)
    {
        var after = restsAfter ?? DefaultRestsAfter;
        return lastInput != 0 && after >= TimeSpan.Zero && clock.GetTimestamp() - lastInput >= (long)(after.TotalSeconds * clock.TimestampFrequency);
    }

    /// <summary>Whether a frame is owed now: a field has the keyboard and the phase moved since the last paint.</summary>
    internal static bool FrameOwed(WindowUiSettings? ui, long paintedPhase, TimeProvider clock, long lastInput = 0, TimeSpan? restsAfter = null)
        => HasFocusedField(ui) && PhaseAt(clock, lastInput, restsAfter) != paintedPhase;

    /// <summary>
    /// Milliseconds from now to the next phase change, at least 1: the blink's next turn, or the caret coming to rest if that
    /// is sooner (its resting phase may need the frame that draws it on).
    /// </summary>
    internal static int MillisecondsToNextChange(TimeProvider clock, long lastInput = 0, TimeSpan? restsAfter = null)
    {
        var now = (long)(clock.GetTimestamp() * (1000.0 / clock.TimestampFrequency));
        var into = now % CaretBlink.PhaseMilliseconds;
        var next = CaretBlink.PhaseMilliseconds - into;
        var after = restsAfter ?? DefaultRestsAfter;
        if (lastInput != 0 && after >= TimeSpan.Zero)
        {
            var sinceInput = (clock.GetTimestamp() - lastInput) * 1000.0 / clock.TimestampFrequency;
            next = Math.Min(next, (long)Math.Ceiling(after.TotalMilliseconds - sinceInput));
        }
        return (int)Math.Max(1, next);
    }

    /// <summary>
    /// The loop's caret decision for one window on one pass, given the wait it would sleep (<paramref name="waitMs"/>): whether
    /// the caret owes a frame, and the wait to sleep. A focused, blinking caret that owes nothing yet caps the wait at the next
    /// phase change (never above 16 ms, the loop's base); a resting one, or a window with no focused field, leaves it alone.
    /// </summary>
    internal static (bool Owed, int WaitMs) Decide(WindowUiSettings? ui, long paintedPhase, TimeProvider clock, long lastInput, TimeSpan? restsAfter, int waitMs)
    {
        if (!HasFocusedField(ui))
        {
            return (false, waitMs);
        }
        if (FrameOwed(ui, paintedPhase, clock, lastInput, restsAfter))
        {
            return (true, waitMs);
        }
        return Resting(clock, lastInput, restsAfter)
            ? (false, waitMs)
            : (false, Math.Clamp(Math.Min(waitMs, MillisecondsToNextChange(clock, lastInput, restsAfter)), 1, 16));
    }

    /// <summary>The per-frame step: sets the window's phase from the clock and returns it, the phase the frame paints in.</summary>
    internal static long Step(WindowUiSettings ui, TimeProvider clock, long lastInput = 0, TimeSpan? restsAfter = null)
    {
        var phase = PhaseAt(clock, lastInput, restsAfter);
        ui.CaretPhase = phase;
        return phase;
    }
}
