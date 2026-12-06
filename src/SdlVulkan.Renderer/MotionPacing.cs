using System;
using DIR.Lib;

namespace SdlVulkan.Renderer;

/// <summary>
/// The motion clock's share of the event loop, as pure functions of a window's <see cref="WindowUiSettings"/> and a
/// <see cref="TimeProvider"/>, beside <see cref="CaretBlinkPacing"/>. Before each committed frame the loop sets
/// <see cref="WindowUiSettings.MotionMilliseconds"/>; after a frame whose UI reported <see cref="WindowUiSettings.IsMoving"/>
/// it owes another, and at rest it owes none.
/// </summary>
/// <remarks>No wall-clock reads of its own: the clock is the one it is given, so a fake clock tests it in memory.</remarks>
internal static class MotionPacing
{
    /// <summary>The per-frame step: sets the window's motion time from the clock and returns it. One clock reading.</summary>
    internal static long Step(WindowUiSettings ui, TimeProvider clock)
    {
        var ms = MotionClock.MillisecondsAt(clock);
        ui.MotionMilliseconds = ms;
        return ms;
    }

    /// <summary>Whether a frame is owed: the last painted frame drew something that moves.</summary>
    internal static bool FrameOwed(WindowUiSettings? ui) => ui?.IsMoving == true;
}
