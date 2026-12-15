namespace SdlVulkan.Renderer;

/// <summary>
/// Which pointer an event came from (issue #238). SDL reports a mouse, a touchscreen and a pen as separate mouse ids that all
/// drive one cursor; a host reads this through <see cref="SdlWindowView.CurrentPointerSource"/> inside its pointer callbacks.
/// </summary>
public enum PointerSource
{
    /// <summary>A mouse or a touchpad driving the pointer.</summary>
    Mouse,
    /// <summary>A finger on a touchscreen, as the mouse event SDL synthesises from it.</summary>
    Touch,
    /// <summary>A pen, as the mouse event SDL synthesises from it.</summary>
    Pen,
}

internal static class PointerSourceMap
{
    /// <summary>The public source of an SDL mouse source, or null for a source that is not a pointer (a raw finger, a wheel).</summary>
    internal static PointerSource? From(InputTrace.Source source) => source switch
    {
        InputTrace.Source.Mouse => PointerSource.Mouse,
        InputTrace.Source.TouchMouse => PointerSource.Touch,
        InputTrace.Source.PenMouse => PointerSource.Pen,
        _ => null,
    };

    /// <summary>The source of an event, Mouse for one that is not a pointer.</summary>
    internal static PointerSource Of(InputTrace.Source source) => From(source) ?? PointerSource.Mouse;
}
