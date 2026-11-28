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
    internal static readonly TimeSpan RestsAfter = TimeSpan.FromSeconds(5);

    /// <summary>The phase a resting caret is painted in: even, so drawn (<see cref="CaretBlink.IsVisible"/>), and never one a blinking caret is in.</summary>
    internal const long RestingPhase = -2;

    /// <summary>Whether a text field of this window has the keyboard.</summary>
    internal static bool HasFocusedField(WindowUiSettings? ui) => ui?.Focus.Current is not null;

    /// <summary>
    /// The phase now: the clock's blink, or <see cref="RestingPhase"/> once <see cref="RestsAfter"/> has passed since the last
    /// input at <paramref name="lastInput"/> (on <paramref name="clock"/>'s timestamp; 0 for none known, which never rests).
    /// </summary>
    internal static long PhaseAt(TimeProvider clock, long lastInput = 0) =>
        Resting(clock, lastInput) ? RestingPhase : CaretBlink.PhaseAt(clock);

    /// <summary>Whether the caret rests: <see cref="RestsAfter"/> has passed since the last input.</summary>
    internal static bool Resting(TimeProvider clock, long lastInput) =>
        lastInput != 0 && clock.GetTimestamp() - lastInput >= (long)(RestsAfter.TotalSeconds * clock.TimestampFrequency);

    /// <summary>Whether a frame is owed now: a field has the keyboard and the phase moved since the last paint.</summary>
    internal static bool FrameOwed(WindowUiSettings? ui, long paintedPhase, TimeProvider clock, long lastInput = 0)
        => HasFocusedField(ui) && PhaseAt(clock, lastInput) != paintedPhase;

    /// <summary>
    /// Milliseconds from now to the next phase change, at least 1: the blink's next turn, or the caret coming to rest if that
    /// is sooner (its resting phase may need the frame that draws it on).
    /// </summary>
    internal static int MillisecondsToNextChange(TimeProvider clock, long lastInput = 0)
    {
        var now = (long)(clock.GetTimestamp() * (1000.0 / clock.TimestampFrequency));
        var into = now % CaretBlink.PhaseMilliseconds;
        var next = CaretBlink.PhaseMilliseconds - into;
        if (lastInput != 0)
        {
            var sinceInput = (clock.GetTimestamp() - lastInput) * 1000.0 / clock.TimestampFrequency;
            next = Math.Min(next, (long)Math.Ceiling(RestsAfter.TotalMilliseconds - sinceInput));
        }
        return (int)Math.Max(1, next);
    }

    /// <summary>The per-frame step: sets the window's phase from the clock and returns it, the phase the frame paints in.</summary>
    internal static long Step(WindowUiSettings ui, TimeProvider clock, long lastInput = 0)
    {
        var phase = PhaseAt(clock, lastInput);
        ui.CaretPhase = phase;
        return phase;
    }
}
