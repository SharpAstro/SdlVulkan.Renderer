using DIR.Lib;

namespace SdlVulkan.Renderer;

/// <summary>
/// One window's slice of an <see cref="SdlEventLoop"/>: the window, its renderer, the input
/// callbacks for events routed to this window (by <see cref="SdlVulkanWindow.WindowId"/>), and the
/// per-window frame/input state. The loop owns a set of these and dispatches each SDL event to the
/// matching view. For a single window the loop's own callback properties forward here, so simple
/// consumers never touch this type directly.
/// </summary>
public sealed class SdlWindowView(SdlVulkanWindow window, VkRenderer renderer)
{
    public SdlVulkanWindow Window => window;
    public VkRenderer Renderer => renderer;

    /// <summary>The settings every widget of this window shares, which the host sets once. When set, the loop owns the
    /// caret blink for this window: it sets <see cref="WindowUiSettings.CaretPhase"/> before each frame and wakes at each
    /// phase change while a text field has the keyboard (and only then), until <see cref="SdlEventLoop.CaretRestsAfter"/>
    /// has passed since the last event of the system's: the caret then rests, drawn, and owes no more frames. The loop then
    /// serves an input method too (Chinese, Japanese, Korean): what is typed and not yet committed shows in the field that has the
    /// keyboard, and the platform is told where that field's caret is, so the candidates open beside it. The host starts and
    /// stops text input as the focus changes, and needs no more. Null (the default) means none of this.</summary>
    public WindowUiSettings? Ui { get; set; }

    // The caret phase last painted in this window; see CaretBlinkPacing.
    internal long PaintedCaretPhase = CaretBlinkPacing.NeverPainted;

    private readonly InputMethodPlacement _inputMethod = new();

    /// <summary>
    /// What an input method has typed and not yet committed changed (SDL's <c>TEXT_EDITING</c>): the field with the keyboard
    /// shows it, then the host's own handler is told, and a frame is owed. A window with neither owes none.
    /// </summary>
    internal void TextEdited(string text, int start, int length)
    {
        if (Ui is null && OnTextEditing is null)
        {
            return;
        }
        _inputMethod.Edited(Ui, text, start, length);
        OnTextEditing?.Invoke(text, start, length);
        NeedsRedraw = true;
    }

    /// <summary>After a drawn frame: tells the platform where text is typed now, and to drop a composition whose field no longer
    /// has the keyboard (<see cref="InputMethodPlacement"/>; SDL drops it on Windows only,
    /// <see cref="SdlVulkanWindow.ClearComposition"/>). SDL is asked for nothing while no field has the keyboard.</summary>
    internal void TellInputMethod()
    {
        var (place, endComposition) = _inputMethod.AfterFrame(Ui, Ui?.Focus.Current is null ? 1f : window.PixelDensity);
        if (endComposition)
        {
            window.ClearComposition();
        }
        if (place is { } at)
        {
            window.SetTextInputArea(at.X, at.Y, at.Width, at.Height, 0);
        }
    }

    /// <summary>Background clear color used for this window's <see cref="VkRenderer.BeginFrame"/>.</summary>
    public RGBAColor32 BackgroundColor { get; set; } = new(0x1a, 0x1a, 0x2e, 0xff);

    /// <summary>Called each frame between BeginFrame and EndFrame for this window.</summary>
    public Action? OnRender { get; set; }

    /// <summary>Called after this window's renderer is resized. Parameters are the new pixel dimensions: the size the
    /// swapchain was built at (<see cref="VkRenderer.Width"/>/<see cref="VkRenderer.Height"/>), which the surface
    /// chooses and which need not be the window's pixel size as SDL reports it.</summary>
    public Action<uint, uint>? OnResize { get; set; }

    /// <summary>
    /// Called on key down in this window. Returns true if consumed.
    /// <para>
    /// Takes the DIR.Lib event rather than the <c>(key, modifiers)</c> pair it used to, because a key
    /// press carries a third fact no consumer can recover on its own: whether the OS is auto-repeating a
    /// key still held (<see cref="InputEvent.KeyDown.Repeat"/>). Without it a key bound to a TOGGLE flips
    /// at the repeat rate for as long as it is held. Every consumer was already wrapping the two
    /// arguments back into this record before handing it to a widget, so the event shape costs nothing
    /// and is what the pointer side already does (<see cref="OnPointerInput"/>).
    /// </para>
    /// </summary>
    public Func<InputEvent.KeyDown, bool>? OnKeyDown { get; set; }

    /// <summary>
    /// Called when a key is RELEASED. Return true to trigger a redraw.
    /// </summary>
    /// <remarks>
    /// Only for a binding that lasts as long as the key is held; a press-triggered one wants
    /// <see cref="OnKeyDown"/> alone and should leave this null.
    /// <para>
    /// <b>A release is not guaranteed.</b> SDL delivers no key-up when the window loses focus mid-hold,
    /// so a consumer must treat "held" as a state it can be talked out of rather than one it can only
    /// leave through this callback. The safe shape is for the release to RESTORE something, so a lost
    /// release leaves the app in the paused / suppressed state the user can see and undo, never in one
    /// that keeps running invisibly.
    /// </para>
    /// </remarks>
    public Func<InputEvent.KeyUp, bool>? OnKeyUp { get; set; }

    /// <summary>Called on mouse button down. Parameters: button (1=left,2=middle,3=right), pixel X, pixel Y, click count, modifiers.</summary>
    public Func<byte, float, float, byte, InputModifier, bool>? OnMouseDown { get; set; }

    /// <summary>Called on mouse motion (pixel coords). Return true to trigger a redraw.</summary>
    public Func<float, float, bool>? OnMouseMove { get; set; }

    /// <summary>Called on mouse button up. Parameter is button (1=left,2=middle,3=right).</summary>
    public Action<byte>? OnMouseUp { get; set; }

    /// <summary>Called on mouse wheel. Parameters: scrollY, mouseX, mouseY. Return true if consumed.</summary>
    public Func<float, float, float, bool>? OnMouseWheel { get; set; }

    /// <summary>
    /// Unified pointer callback: the loop synthesizes a DIR.Lib <see cref="InputEvent"/> for mouse
    /// down / move / up / wheel and delivers it here, so consumers wire ONE handler instead of four
    /// lambdas. The synthesis owns the per-event details every hand-wired consumer had to rediscover:
    /// <see cref="InputEvent.MouseUp"/> carries the REAL release coordinates (SDL's button-up event has
    /// X/Y; the legacy <see cref="OnMouseUp"/> signature drops them, which is how a consumer once
    /// shipped <c>MouseUp(0, 0)</c> and broke every position-dependent release check), the SDL button
    /// byte is mapped to <see cref="MouseButton"/>, and down/wheel carry the live keyboard modifiers.
    /// Return true if consumed (drives the same redraw semantics as the per-event callbacks). Fires
    /// independently of the legacy per-event callbacks — a consumer wires one style or the other.
    /// Keyboard/text stay on <see cref="OnKeyDown"/>/<see cref="OnTextInput"/> (they carry app-level
    /// chords like quit/fullscreen and have no synthesis pitfalls).
    /// </summary>
    public Func<InputEvent, bool>? OnPointerInput { get; set; }

    // ---------------------------------------------------------------------------------------------
    // Pointer dispatch: the ONE place a pointer event (real SDL or inspector-synthesized) fans out
    // to the legacy per-event callback AND the unified OnPointerInput. SdlEventLoop's pump and
    // DebugInspector both route through these, so synthesized input can never drift from real input.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Fan a button press out to <see cref="OnMouseDown"/> + <see cref="OnPointerInput"/>. Returns consumed.</summary>
    internal bool DispatchPointerDown(byte sdlButton, float x, float y, byte clicks, InputModifier mods,
        PointerSource source = PointerSource.Mouse)
    {
        var previous = CurrentPointerSource;
        CurrentPointerSource = source;
        try
        {
            var consumed = OnMouseDown?.Invoke(sdlButton, x, y, clicks, mods) == true;
            if (OnPointerInput?.Invoke(new InputEvent.MouseDown(x, y, ToMouseButton(sdlButton), mods, clicks)) == true)
            {
                consumed = true;
            }
            return consumed;
        }
        finally
        {
            CurrentPointerSource = previous;
        }
    }

    /// <summary>Fan a pointer move out to <see cref="OnMouseMove"/> + <see cref="OnPointerInput"/>. Returns consumed.</summary>
    /// <param name="mods">The modifiers held while moving (DIR.Lib 11.0's <c>MouseMove.Modifiers</c>), read
    /// from the keyboard state as a press reads them, so a hover can answer to a held key.</param>
    internal bool DispatchPointerMove(float x, float y, InputModifier mods = InputModifier.None,
        PointerSource source = PointerSource.Mouse)
    {
        var previous = CurrentPointerSource;
        CurrentPointerSource = source;
        try
        {
            var consumed = OnMouseMove?.Invoke(x, y) == true;
            if (OnPointerInput?.Invoke(new InputEvent.MouseMove(x, y, MouseButton.None, mods)) == true)
            {
                consumed = true;
            }
            return consumed;
        }
        finally
        {
            CurrentPointerSource = previous;
        }
    }

    /// <summary>
    /// <see cref="DispatchPointerMove"/>, with the frame schedule told what the move changed: the rectangle a handler stated
    /// (<see cref="RequestRedraw(RectF32)"/>) during this dispatch, or the whole window for a move a handler took without
    /// stating one. A rectangle stated outside the dispatch is not the move's. Arms no frame: the caller does that for a
    /// move a handler took (<see cref="ArmForPointerMove"/>). Every move a frame is owed for goes through here, the real
    /// ones and the inspector's <c>move</c>.
    /// </summary>
    internal bool DispatchPointerMoveTellingFrames(float x, float y, InputModifier mods = InputModifier.None,
        PointerSource source = PointerSource.Mouse)
    {
        _frames?.BeginPointerMove();
        var consumed = DispatchPointerMove(x, y, mods, source);
        _frames?.EndPointerMove(consumed);
        return consumed;
    }

    /// <summary>
    /// Fan a button release out to <see cref="OnMouseUp"/> + <see cref="OnPointerInput"/>. The release
    /// coordinates are real (SDL's button-up event carries X/Y; only the legacy <see cref="OnMouseUp"/>
    /// signature drops them). Returns consumed (legacy <see cref="OnMouseUp"/> is void, so only
    /// <see cref="OnPointerInput"/> can consume).
    /// </summary>
    internal bool DispatchPointerUp(byte sdlButton, float x, float y, PointerSource source = PointerSource.Mouse)
    {
        var previous = CurrentPointerSource;
        CurrentPointerSource = source;
        try
        {
            OnMouseUp?.Invoke(sdlButton);
            return OnPointerInput?.Invoke(new InputEvent.MouseUp(x, y, ToMouseButton(sdlButton))) == true;
        }
        finally
        {
            CurrentPointerSource = previous;
        }
    }

    /// <summary>Fan a wheel tick out to <see cref="OnMouseWheel"/> + <see cref="OnPointerInput"/>. Returns consumed.</summary>
    internal bool DispatchPointerWheel(float scrollY, float x, float y, InputModifier mods,
        PointerSource source = PointerSource.Mouse)
    {
        var previous = CurrentPointerSource;
        CurrentPointerSource = source;
        try
        {
            var consumed = OnMouseWheel?.Invoke(scrollY, x, y) == true;
            if (OnPointerInput?.Invoke(new InputEvent.Scroll(scrollY, x, y, mods)) == true)
            {
                consumed = true;
            }
            return consumed;
        }
        finally
        {
            CurrentPointerSource = previous;
        }
    }

    /// <summary>
    /// The pointer the event being dispatched right now came from (issue #238): read it inside <see cref="OnMouseDown"/>,
    /// <see cref="OnMouseMove"/>, <see cref="OnMouseUp"/> and <see cref="OnPointerInput"/>. A release or move the library makes
    /// itself while one source holds a button (a takeover, a lost release, a pen-up) belongs to the source whose button it ends,
    /// and the move and press after a takeover to the source that took over. A wheel tick reads the source of the wheel's mouse
    /// id. Null outside a dispatch (also after a handler threw), and during <see cref="InputEvent.PointerLeft"/> and the pinch
    /// callbacks, where SDL names no such pointer. Read it on the loop's thread, inside the handler.
    /// </summary>
    public PointerSource? CurrentPointerSource { get; private set; }

    // ---------------------------------------------------------------------------------------------
    // Pointer leave. Only the real SDL path calls these (the DebugInspector goes through the
    // DispatchPointer* methods above, which never touch this state), so a synthetic click can
    // neither flush nor create a leave.
    //
    // What SDL does with a button held (release-3.4.0, read as source; no window is reachable here):
    //  - src/events/SDL_mouse.c:1443 SDL_UpdateMouseCapture captures the mouse while any button is
    //    down (hint SDL_HINT_MOUSE_AUTO_CAPTURE, default true, :213), so moves and the release keep
    //    arriving after the pointer leaves the window.
    //  - src/video/windows/SDL_windowsevents.c:1512 WM_MOUSELEAVE is ignored while
    //    SDL_WINDOW_MOUSE_CAPTURE is set, so no leave is sent during a captured drag on Windows;
    //    SDL_SetMouseFocus(NULL) (SDL_mouse.c:571, sends WINDOW_MOUSE_LEAVE at :593) runs at once the
    //    capture ends.
    //  - src/video/x11/SDL_x11events.c:1513 LeaveNotify with NotifyGrab/NotifyUngrab sends no leave,
    //    but a plain LeaveNotify does, and SDL_SetMouseFocus(NULL) is not capture-gated there.
    // So the leave arrives with a button held on X11 (and when auto capture is off or capture is
    // unsupported), but not on Windows. The rule below holds either way: a leave with a button held
    // is withheld until the last button is released; an enter first drops it.
    // ---------------------------------------------------------------------------------------------

    private readonly PointerHold _hold = new();
    private readonly List<PointerHold.Step> _steps = [];
    private bool _leavePending;

    /// <summary>Whether a button is held (by whichever source), which withholds a window leave.</summary>
    private bool AnyButtonHeld => _hold.IsHeld;

    /// <summary>The source that holds the button(s), or null with nothing held.</summary>
    internal InputTrace.Source? PressOwner => _hold.Owner;

    /// <summary>The events dropped since the last call because another source held a button (#236).</summary>
    internal int TakeHeldBack() => _hold.TakeHeldBack();

    // ---------------------------------------------------------------------------------------------
    // Pointer entry points of the real SDL path (issue #236): SdlEventLoop calls these and nothing else for a mouse button,
    // mouse motion, a pen's lift or leaving range, and focus lost. PointerHold decides who may move the pointer while a button
    // is held (the rule is on that type); these apply its steps through the DispatchPointer* methods above and arm the frame as
    // the loop always did. DebugInspector keeps calling the DispatchPointer* methods directly and stays outside the hold.
    // ---------------------------------------------------------------------------------------------

    /// <summary>Whether this view's hold belongs to <paramref name="source"/>.</summary>
    internal bool HoldsFor(InputTrace.Source source) => _hold.Owner == source;

    /// <summary>
    /// Whether a pen has been seen by this app (in range, moving or pressing). A pen belongs to the machine, not to a window, so
    /// a view added after the first pen was seen starts with this true and gets no <see cref="OnPenSeen"/> call (issue #238).
    /// </summary>
    public bool PenSeen { get; private set; }

    /// <summary>
    /// Called once, on the loop's thread, when a pen is first seen: coming into range, moving, or pressing, whichever is first,
    /// and before the first pen press is dispatched. Never for a mouse or touch. Hosts show pen-only UI from it. Not called for
    /// a view that was added after the pen was seen (<see cref="PenSeen"/> is already true there).
    /// </summary>
    public Action? OnPenSeen { get; set; }

    /// <summary>For a view added after a pen was seen: PenSeen is true and no callback follows.</summary>
    internal void MarkPenSeenQuietly() => PenSeen = true;

    /// <summary>Marks the pen as seen and tells the host, once. Arms a frame only when a handler is set, so a host that does not
    /// ask sees the same redraws as before.</summary>
    internal void NotePenSeen()
    {
        if (PenSeen)
        {
            return;
        }
        PenSeen = true;
        if (OnPenSeen is { } handler)
        {
            handler();
            NeedsRedraw = true;
        }
    }

    /// <summary>A real button press. A press arms a frame when it was dispatched; a dropped one arms none.</summary>
    internal void PointerDown(InputTrace.Source source, byte sdlButton, float x, float y, byte clicks, InputModifier mods)
    {
        _steps.Clear();
        if (source == InputTrace.Source.PenMouse)
        {
            NotePenSeen();
            BeginPenGate();
        }
        _hold.Down(source, sdlButton, x, y, _steps);
        FinishRelease(Apply(mods, clicks));
        EndPenGateIfReleased();
    }

    /// <summary>A real button release. Arms a frame when a handler took it, or a withheld leave it flushed.</summary>
    internal void PointerUp(InputTrace.Source source, byte sdlButton, float x, float y, bool foreignWindow = false)
    {
        _steps.Clear();
        _hold.Up(source, sdlButton, x, y, _steps, foreignWindow);
        FinishRelease(Apply(InputModifier.None, 1));
        EndPenGateIfReleased();
    }

    /// <summary>A real motion; <paramref name="buttons"/> is SDL's button state of the event (bit 0 the left button).</summary>
    internal void PointerMotion(InputTrace.Source source, float x, float y, uint buttons, InputModifier mods)
    {
        _steps.Clear();
        if (source == InputTrace.Source.PenMouse)
        {
            NotePenSeen();
        }
        _hold.Move(source, x, y, buttons, _steps);
        FinishRelease(Apply(mods, 1));
        EndPenGateIfReleased();
    }

    /// <summary>SDL's pen-up (the pen's left button).</summary>
    internal void PointerPenUp()
    {
        _steps.Clear();
        _hold.PenUp(_steps);
        FinishRelease(Apply(InputModifier.None, 1));
        EndPenGateIfReleased();
    }

    /// <summary>SDL's pen out of range: every button the pen holds ends.</summary>
    internal void PointerPenOut()
    {
        _steps.Clear();
        _hold.PenOut(_steps);
        FinishRelease(Apply(InputModifier.None, 1));
        EndPenGateIfReleased();
    }

    /// <summary>The window lost focus: the hold is put in doubt, not ended (SDL's capture still delivers the release).</summary>
    internal void PointerFocusLost() => _hold.FocusLost();

    private bool _appliedUp;

    // Dispatches the steps; returns whether a release or a drag move was taken by a handler (the redraw rule), and sets
    // _appliedUp when any release went out so a withheld leave can follow.
    private bool Apply(InputModifier mods, byte clicks)
    {
        var consumed = false;
        _appliedUp = false;
        foreach (var step in _steps)
        {
            switch (step.Kind)
            {
                case PointerHold.StepKind.Down:
                    DispatchPointerDown(step.Button, step.X, step.Y, clicks, mods, PointerSourceMap.Of(step.Source));
                    consumed = true; // a press always arms a frame
                    break;
                case PointerHold.StepKind.Up:
                    _appliedUp = true;
                    if (DispatchPointerUp(step.Button, step.X, step.Y, PointerSourceMap.Of(step.Source)))
                    {
                        consumed = true;
                    }
                    break;
                default:
                    if (step.X != MouseX || step.Y != MouseY)
                    {
                        MouseX = step.X;
                        MouseY = step.Y;
                        if (DispatchPointerMoveTellingFrames(step.X, step.Y, mods, PointerSourceMap.Of(step.Source)))
                        {
                            // Every move a handler took owes a frame, and frame pacing (NextFrameDueTimestamp) is the one
                            // thing that sets its rate: all the moves of a refresh fold into the frame drawn at its end.
                            // A 30 fps limit used to sit here that DROPPED the arm of a move inside its window, from
                            // before pacing existed. A host then had to redraw the dropped move on a timer of its own,
                            // and the two clocks beat against each other: frames 14 ms apart, then a 65 ms hole, 13
                            // updates a second under a moving pointer (the atlas's hover and pan, 2026-11-25).
                            ArmForPointerMove();
                        }
                    }
                    break;
            }
        }
        return consumed;
    }

    // After the steps: a release that cleared the last button sends a withheld leave, and a handled release arms a frame.
    private void FinishRelease(bool consumed)
    {
        var leave = _appliedUp && FlushPendingLeave();
        if (consumed || leave)
        {
            NeedsRedraw = true;
        }
        _steps.Clear();
    }

    /// <summary>SDL's window mouse-leave. With no button held it goes out now as
    /// <see cref="InputEvent.PointerLeft"/> and returns what the handler returned; with one held it is withheld
    /// (see <see cref="FlushPendingLeave"/>) and returns false.</summary>
    internal bool DispatchPointerLeave()
    {
        if (AnyButtonHeld)
        {
            _leavePending = true;
            return false;
        }
        _leavePending = false;
        return OnPointerInput?.Invoke(new InputEvent.PointerLeft()) == true;
    }

    /// <summary>SDL's window mouse-enter: the pointer came back, so a withheld leave is dropped.</summary>
    internal void NoteMouseEnter() => _leavePending = false;

    /// <summary>After a release: sends the withheld leave once the last button is up. Returns what the handler returned.</summary>
    internal bool FlushPendingLeave()
    {
        if (!_leavePending || AnyButtonHeld)
        {
            return false;
        }
        _leavePending = false;
        return OnPointerInput?.Invoke(new InputEvent.PointerLeft()) == true;
    }

    /// <summary>SDL button byte (1=left, 2=middle, 3=right, 4=X1/back, 5=X2/forward) to the DIR.Lib button enum;
    /// a button SDL numbers beyond those maps to Left.</summary>
    internal static MouseButton ToMouseButton(byte sdlButton) => sdlButton switch
    {
        2 => MouseButton.Middle,
        3 => MouseButton.Right,
        4 => MouseButton.Back,
        5 => MouseButton.Forward,
        _ => MouseButton.Left,
    };

    /// <summary>Called on trackpad/touch pinch. Parameters: scale (the factor for THIS callback, not the
    /// cumulative one since the gesture began -- <see cref="PinchRefDist"/> is re-based after every
    /// dispatch, so it multiplies straight onto the consumer's current zoom), anchorX, anchorY
    /// (pixels), source. For a touchscreen (<see cref="PinchSource.Touchscreen"/>) the anchor is the real
    /// finger midpoint; for a touchpad (<see cref="PinchSource.Touchpad"/>) it is the mouse cursor, since
    /// touchpad touch coordinates are touchpad-relative and don't map to a screen location. Only fingers of a real touch
    /// device pinch: SDL also reports a pen, and on Android and iOS a mouse, as a finger, and those are not counted. No
    /// pinch is dispatched while a pen holds a press, so a palm resting beside a drawing pen cannot zoom the page; fingers
    /// resting when the pen lifts do not pinch from their old distance, a finger must land anew (#236).</summary>
    public Action<float, float, float, PinchSource>? OnPinch { get; set; }

    /// <summary>Called when a pinch gesture ends (fingers lifted), and once when a pen press lands during a pinch. Fingers
    /// that lift while a pen holds a press send none, since a host clears its drag on it and that would end the stroke.</summary>
    public Action? OnPinchEnd { get; set; }

    /// <summary>Called on SDL TextInput. Parameter is the UTF-8 text string.</summary>
    public Action<string>? OnTextInput { get; set; }

    /// <summary>
    /// Called on SDL TextEditing: the input method's in-progress composition ("preedit"), which is what
    /// the user has typed but not yet turned into characters. Parameters are the composition text, the
    /// caret position within it in characters, and how many characters the next keystroke replaces.
    /// </summary>
    /// <remarks>
    /// <para><b>A window with its <see cref="Ui"/> set needs no handler</b>: the field that has the keyboard has the
    /// composition already when this is called, and the area is the loop's to say.</para>
    /// <b>An app that handles only <see cref="OnTextInput"/> cannot accept CJK input at all</b>, which is
    /// the bug this exists to close: with an IME every keystroke before the commit arrives here and
    /// nowhere else, so a field that ignores it shows nothing while the user types. An empty text ends
    /// the composition -- that is how both a commit and a cancel are signalled, with committed
    /// characters arriving separately through <see cref="OnTextInput"/>.
    /// <para>
    /// Pair it with <see cref="SdlVulkanWindow.SetTextInputArea"/>, or the platform has no idea where the
    /// caret is and puts its candidate window over the text being typed.
    /// </para>
    /// </remarks>
    public Action<string, int, int>? OnTextEditing { get; set; }

    /// <summary>Called when a file is dropped onto this window. Parameter is the file path.</summary>
    public Action<string>? OnDropFile { get; set; }

    /// <summary>
    /// Called when this window's close button is clicked (SDL <c>WindowCloseRequested</c>). Multi-window
    /// consumers use this to close just this window (and quit when it's the last). When null, the close
    /// request is ignored here and an eventual SDL <c>Quit</c> drives shutdown via
    /// <see cref="SdlEventLoop.OnQuit"/> — preserving the single-window behavior.
    /// </summary>
    public Action? OnCloseRequested { get; set; }

    /// <summary>
    /// Called on a double-click on this window's caption: its OS title bar, or a borderless window's draggable area.
    /// Only for a window that asked, with <see cref="SdlVulkanWindow.TryReportCaptionDoubleClicks"/> (Windows only
    /// for now). A redraw follows.
    /// </summary>
    public Action? OnCaptionDoubleClick { get; set; }

    /// <summary>
    /// Called on a press of this window's media controls: a button of the system's media flyout or lock screen, or a
    /// media key. Only for a window that has them, from <see cref="SdlVulkanWindow.TryGetMediaControls"/> (Windows only
    /// for now). A redraw follows.
    /// </summary>
    public Action<MediaButton>? OnMediaButton { get; set; }

    /// <summary>
    /// Asked by the loop after it dispatched a pass's events: return true to force a redraw (external state changes:
    /// background task completions, etc.). A text caret no longer needs it: set <see cref="Ui"/> and the loop blinks it.
    /// </summary>
    /// <remarks>
    /// Asked right before every frame drawn of this window, and otherwise at most once a display refresh
    /// (<see cref="RedrawCheckPacing"/>): NOT on every pass, since a burst of input wakes the loop far more often than a
    /// frame can be drawn. A host using it as a periodic hook gets it about once a refresh, idle or busy.
    /// </remarks>
    public Func<bool>? CheckNeedsRedraw { get; set; }

    /// <summary>
    /// Runs immediately before a frame begins, after it has been decided that one will be drawn.
    /// </summary>
    /// <remarks>
    /// For anything the frame must be CONFIGURED with rather than drawn by -- damage rects being the
    /// case it exists for, since the render pass is chosen from them and by the time OnRender runs the
    /// pass is already open. Distinct from CheckNeedsRedraw, which decides WHETHER to draw and is a
    /// predicate: giving it side effects would mean a frame that is declined still reconfigures the
    /// next one.
    /// </remarks>
    public Action? OnBeforeFrame { get; set; }

    /// <summary>
    /// Called (on the render thread, once per recovery storm) when this window's GPU work has had to
    /// recover from a fence stall / mid-frame error repeatedly in quick succession — i.e. the swapchain
    /// recovery isn't sticking because the workload keeps re-wedging the GPU. The consumer should SHED
    /// LOAD: switch to a cheap/safe view (e.g. a notifications tab) and reset whatever produced the
    /// runaway (e.g. clamp a runaway zoom) so the next frame is trivial and the GPU drains. Fires again
    /// only after a clean frame has ended the storm.
    /// </summary>
    public Action? OnRenderDegraded { get; set; }

    /// <summary>
    /// Called (on the render thread, at most once) when this window's GPU is wedged beyond recovery,
    /// which is any of: the device reported VK_ERROR_DEVICE_LOST; the in-flight fence stayed stuck past
    /// the escalation window AND the sacrificial recovery attempt did not complete within its deadline
    /// (the driver blocking inside teardown: vkFreeMemory never returns while the GPU spins at 100% on
    /// a hung submission); repeated stuck escalations with no clean frame between; or the device went on
    /// refusing work through repeated mid-frame recoveries (the Adreno after an engine reset, which
    /// rejects every submit with VK_ERROR_INITIALIZATION_FAILED rather than reporting the loss); or a
    /// recovery attempt that itself failed. The event loop stops after this fires. The same device does
    /// not come back, and this library does not yet build a new one, so the consumer either exits or
    /// relaunches, or keeps running WITHOUT drawing: the window is left inert
    /// (<see cref="IsGpuWedged"/>), and calling <see cref="SdlEventLoop.Run"/> again keeps its events
    /// pumping, so it stays movable and closable while the host finishes its work.
    /// </summary>
    public Action? OnGpuWedged { get; set; }

    /// <summary>
    /// True once this window's GPU has been declared wedged (the moment <see cref="OnGpuWedged"/> fires),
    /// and never cleared, since the same device does not come back. From then on the loop treats the
    /// window as INERT: it never renders it, never resizes its swapchain and never polls a recovery for it.
    /// Its events are still dispatched and its <see cref="CheckNeedsRedraw"/> is still asked, about once a
    /// refresh (a redraw it asks for is simply never drawn), so a host that calls
    /// <see cref="SdlEventLoop.Run"/> again gets a window it can still close, keeps its periodic
    /// hook, and can title the window with <see cref="SdlVulkanWindow.SetTitle"/>, which needs no GPU.
    /// </summary>
    public bool IsGpuWedged { get; internal set; }

    // --- per-window loop state (managed by SdlEventLoop) ---

    /// <summary>Frames this window has submitted and presented; a clean-frame counter the debug
    /// inspector's screenshot reads to know a restored window is drawing again.</summary>
    internal long FramesPresented;
    // A property, so that ANY arming of a frame but ArmForPointerMove marks the frame as owed to more than a move:
    // the safe answer is the default, and a new arming site written as "NeedsRedraw = true" gets it without knowing.
    private bool _needsRedraw = true;
    private bool _pendingForPointerMoveAlone;
    // Whether the frame owed has a cause the loop raised itself (an expose, a resize, input, a request): everything
    // but ArmForCheck, ArmForPointerMove and ArmForCaret. A new window's first frame is one.
    private bool _pendingForTheLoopsOwnCause = true;
    // Whether the frame owed includes the focused field's caret changing phase (ArmForCaret). Setting NeedsRedraw true
    // leaves it (a frame owed for a cause of the loop's own is drawn whole anyway); setting it false clears it.
    private bool _pendingForCaret;
    internal bool NeedsRedraw
    {
        get => _needsRedraw;
        set
        {
            _needsRedraw = value;
            _pendingForPointerMoveAlone = false;
            _pendingForTheLoopsOwnCause = value;
            if (!value)
            {
                _pendingForCaret = false;
            }
            else
            {
                // Every arming of the loop's own is a cause that cannot say what it changed: the frame is full.
                _frames?.ArmFull();
            }
        }
    }

    /// <summary>Arms a frame for the caret blink: the focused field's caret changed phase, or came to rest. It is a cause
    /// of its own, so a host that narrows its frames can tell it from one its check asked for (issue 228).</summary>
    internal void ArmForCaret()
    {
        _needsRedraw = true;
        _pendingForCaret = true;
        _pendingForPointerMoveAlone = false;
        _frames?.ArmCaret(Ui?.CaretRect);
    }

    /// <summary>
    /// The caret at the moment the loop commits to a frame: reads the phase once (<see cref="CaretBlinkPacing.AtCommit"/>) and, when a
    /// phase is owed that no cause of the frame names, arms the caret's frame and clears <see cref="CheckedThisPass"/> so the host's
    /// check is asked again and sees <see cref="RedrawPendingForCaret"/>. Returns the phase the frame paints
    /// (<see cref="CaretBlinkPacing.NeverPainted"/> with no <see cref="Ui"/>). <see cref="Ui"/> is read once.
    /// </summary>
    internal long SettleCaretAtCommit(TimeProvider clock, long lastInput, TimeSpan? restsAfter)
    {
        if (Ui is not { } ui)
        {
            return CaretBlinkPacing.NeverPainted;
        }
        var (phase, owed) = CaretBlinkPacing.AtCommit(ui, PaintedCaretPhase, clock, lastInput, restsAfter);
        if (owed && !RedrawPendingForCaret)
        {
            ArmForCaret();
            CheckedThisPass = false;
        }
        return phase;
    }

    /// <summary>Arms a frame for a pointer move a handler took. Its only effect beyond <see cref="NeedsRedraw"/> is that a
    /// frame nothing else is owed for is known as such (<see cref="RedrawPendingForPointerMoveAlone"/>).</summary>
    internal void ArmForPointerMove()
    {
        // What the move changed was told to the schedule as it was dispatched (DispatchPointerMoveTellingFrames).
        if (!_needsRedraw)
        {
            _needsRedraw = true;
            _pendingForPointerMoveAlone = true;
        }
    }

    /// <summary>Arms a frame the host's redraw check asked for. A frame already owed to a pointer move alone stays known
    /// as one: the check that agreed to it saw that, and a frame is often held for pacing past the next check, which
    /// would otherwise find it owed to "more than a move" by nothing but the check's own yes. A frame the check alone
    /// asked for is owed to more than a move, as before.</summary>
    internal void ArmForCheck()
    {
        _needsRedraw = true;
        // A check that answered true cannot say what it changed (a host that knows calls RequestRedraw(rect) and answers false).
        _frames?.ArmFull();
    }

    /// <summary>Arms the frame the schedule owes for the clock alone (a tick, time-driven content); the schedule already knows its cause.</summary>
    internal void ArmForSchedule() => _needsRedraw = true;

    /// <summary>Arms the frame owed after a frame that painted motion (<see cref="MotionPacing"/>): a cause of the loop's own, told as <see cref="FrameSchedule.Moving"/>.</summary>
    internal void ArmForMotion()
    {
        _needsRedraw = true;
        _pendingForPointerMoveAlone = false;
        _pendingForTheLoopsOwnCause = true;
        _frames?.ArmMoving();
    }

    // Android app lifecycle (see SdlEventLoop.Dispatch/RenderView): the native surface is destroyed
    // when the app is backgrounded and handed back fresh on foreground. Paused skips all rendering
    // while backgrounded (never present to a dead surface); NeedsSurfaceRebuild makes the first frame
    // after returning rebuild the swapchain against the new surface, then resume.
    internal bool Paused;
    internal bool NeedsSurfaceRebuild;
    // Desktop only, from SdlEventLoop.TrimWhenHidden: the loop trimmed this view's GPU memory on Hidden/Minimized and
    // draws nothing (no present to a hidden window) until Shown/Restored, when the next frame begin rebuilds it.
    internal bool TrimmedByLoop;
    internal float MouseX, MouseY;
    // Fingers of a real touch device by finger id (never PenTouchID or MouseTouchID, see FingerDown).
    private readonly Dictionary<long, (float X, float Y)> _fingers = new();
    // Whether a pinch has started and not ended; OnPinchEnd goes out once per true.
    private bool _pinchActive;
    // True from a pen press until its release has been dispatched: ActiveFingerCount reads 0 and no pinch goes out.
    private bool _penGate;

    // The finger separation the NEXT pinch scale is measured against. It is the separation at pinch
    // start only for the first dispatch; every dispatch then re-bases it to the current one, which is
    // what makes OnPinch's scale per-event rather than cumulative. Named for what it is throughout
    // rather than for its first value -- as PinchStartDist it read as "the distance at pinch start",
    // and three separate comments had been written to match the name instead of the code.
    internal float PinchRefDist;

    // Swapchain-recovery storm tracking, per window (see SdlEventLoop.Run's catch).
    internal long LastRecoverTick;
    internal int RecoverStreak;
    internal uint LastRecoverW, LastRecoverH;
    // Set when OnRenderDegraded has fired for the current storm; cleared by a clean frame so the
    // load-shed request fires once per storm rather than every recovery iteration.
    internal bool RenderDegradedNotified;

    // GPU fence-timeout pacing, per window (see SdlEventLoop.RenderView's catch). While the
    // in-flight fence is late the loop retries rendering on a timestamp backoff instead of
    // blocking or sleeping, so SDL events keep pumping and the window stays responsive.
    // FenceStuckSinceTick anchors the escalation deadline (0 = not stuck); NextRenderAttemptTick
    // gates the next render attempt for BOTH the gentle retry and the recovery-storm backoff.
    internal long FenceStuckSinceTick;
    internal long NextRenderAttemptTick;
    // Tick of the last frame that completed cleanly (submit + present). The gap between this and a
    // fence-late event is the idle-before-stall figure the wedge forensics need: every field wedge
    // so far followed an idle-burst pattern (parse stalls, atlas grows) and a steady synthetic load
    // could not reproduce one, so HOW LONG the GPU sat idle before the hung submission is the
    // discriminating datum a report must carry.
    internal long LastCleanFrameTick;

    // Frame pacing: the Stopwatch timestamp before which this window does not render again, however
    // many redraws are asked for in between (they fold into the frame that renders at it). Set one
    // display refresh after each clean frame. A Stopwatch timestamp rather than a TickCount64 tick
    // like the fields above, because TickCount64 moves in ~15.6 ms steps on Windows, which is a whole
    // frame of jitter at 60 Hz and would pace some frames to 30.
    internal long NextFrameDueTimestamp;
    // When CheckNeedsRedraw may be asked again on a pass that does not draw this window (RedrawCheckPacing): a refresh
    // after the last ask. 0 until it was first asked, so the first pass asks it.
    internal long NextCheckDueTimestamp;
    // When the check was last asked, by either place in Run: what an event's pull-in is measured from.
    internal long LastCheckTimestamp;
    // Whether this pass of the loop has asked CheckNeedsRedraw yet: the render pass asks it before a frame when the paced
    // ask did not, so no frame is drawn without one.
    internal bool CheckedThisPass;
    // One display refresh in Stopwatch ticks, read from the window's display; 0 until first measured.
    internal long FrameIntervalTicks;
    // Pacing by cost (FrameCostPacing), on a software rasteriser: the timestamp the display's interval alone allows
    // the next frame at, when the last frame began and ended, and the process's processor time as it began. Zero
    // until a frame was drawn.
    internal long DisplayFrameDueTimestamp;
    internal long LastFrameStartTimestamp;
    internal long LastFrameEndTimestamp;
    internal TimeSpan ProcessorAtLastFrameStart;
    // When FrameIntervalTicks was last read, so a window dragged to another display is re-read.
    internal long FrameIntervalReadTimestamp;

    // Sacrificial GPU-error recovery, per window (see SdlEventLoop.RenderView). When the fence is
    // known stuck the recovery teardown runs on a background task instead of the render thread —
    // on a truly hung GPU the driver can block INSIDE vkDestroy*/vkFreeMemory indefinitely, and a
    // blocked background task is abandonable (thread leak) where a blocked render thread is a
    // frozen window. Deadline exceeded => OnGpuWedged + clean loop stop.
    internal Task? GpuRecoveryTask;
    internal long GpuRecoveryDeadlineTick;
    // Stuck-fence escalations since the last clean frame. Bounds the stuck→recover→stuck ping-pong:
    // at SdlEventLoop.GpuStuckEscalationLimit the device is declared wedged (OnGpuWedged + stop).
    internal int StuckEscalations;
    // Mid-frame recoveries since the last clean frame, and when the first of them happened (0 = none).
    // A clean frame resets both. At SdlEventLoop.DeadDeviceRecoveryLimit over DeadDeviceWindowMs the
    // device is declared dead (OnGpuWedged + stop) instead of being rebuilt again.
    internal int RecoveriesSinceCleanFrame;
    internal long FailingSinceTick;

    /// <summary>Number of active touch fingers on this window. Use to suppress mouse drag during pinch. Counts only
    /// fingers of a real touch device (SDL's finger for a pen, <c>PenTouchID</c>, and for a mouse on Android and iOS,
    /// <c>MouseTouchID</c>, are not fingers), and reads 0 while a pen holds a press: a palm resting beside a drawing pen
    /// must not make a host drop the stroke's mouse events at two. It counts again once the pen's release has been
    /// dispatched. A cancelled finger leaves the count as a lifted one does (#236).</summary>
    public int ActiveFingerCount => _penGate ? 0 : _fingers.Count;

    // A pen press begins the gate: the count reads 0 before anything the press sends goes out, and a pinch in progress ends once.
    private void BeginPenGate()
    {
        if (_penGate)
        {
            return;
        }
        _penGate = true;
        EndPinch();
    }

    private void EndPenGateIfReleased()
    {
        if (_penGate && _hold.Owner != InputTrace.Source.PenMouse)
        {
            _penGate = false;
            // Fingers still resting count again but do not pinch from the distance they had: one must land anew.
            PinchRefDist = 0f;
        }
    }

    private void EndPinch()
    {
        if (!_pinchActive)
        {
            return;
        }
        _pinchActive = false;
        PinchRefDist = 0f;
        OnPinchEnd?.Invoke();
    }

    private static bool IsRealTouch(ulong touchId) => touchId != unchecked((ulong)SDL3.SDL.PenTouchID) && touchId != unchecked((ulong)SDL3.SDL.MouseTouchID);

    /// <summary>A finger landed (SDL FingerDown), at <paramref name="x"/>,<paramref name="y"/> in pixels.</summary>
    internal void FingerDown(ulong touchId, long fingerId, float x, float y)
    {
        if (!IsRealTouch(touchId))
        {
            return;
        }
        _fingers[fingerId] = (x, y);
        if (!_penGate && _fingers.Count >= 2 && !_pinchActive)
        {
            PinchRefDist = FingerDistance();
            _pinchActive = true;
        }
    }

    /// <summary>A finger moved (SDL FingerMotion). <paramref name="direct"/> is whether the device is a touchscreen
    /// (its midpoint is a screen point) rather than a touchpad (the mouse cursor anchors the pinch).</summary>
    internal void FingerMotion(ulong touchId, long fingerId, float x, float y, bool direct)
    {
        if (!IsRealTouch(touchId))
        {
            return;
        }
        _fingers[fingerId] = (x, y);
        if (_penGate || !_pinchActive || _fingers.Count < 2 || PinchRefDist <= 1f)
        {
            return;
        }
        var dist = FingerDistance();
        // The factor for THIS dispatch, not the cumulative one since the pinch began: the reference is re-based to
        // `dist` below, so each scale is measured against the previous dispatch and a consumer multiplies it onto its
        // current zoom.
        var scale = dist / PinchRefDist;

        // A DIRECT device (touchscreen) reports coordinates relative to the window, so the finger midpoint is a real
        // on-screen point: anchor zoom there. An INDIRECT device (laptop trackpad) reports touchpad-relative
        // coordinates that don't map to the screen, so report the mouse cursor (what every other app does), tagged
        // Touchpad so consumers can choose to centre.
        float cx, cy;
        PinchSource source;
        if (direct)
        {
            (cx, cy) = FingerCenter();
            source = PinchSource.Touchscreen;
        }
        else
        {
            cx = MouseX;
            cy = MouseY;
            source = PinchSource.Touchpad;
        }
        OnPinch?.Invoke(scale, cx, cy, source);
        PinchRefDist = dist; // re-base: this is what makes the next scale per-event
        NeedsRedraw = true;
    }

    /// <summary>A finger lifted (SDL FingerUp) or was cancelled by the system (SDL FingerCanceled): both leave the count.</summary>
    internal void FingerUp(ulong touchId, long fingerId)
    {
        if (!IsRealTouch(touchId))
        {
            return;
        }
        _fingers.Remove(fingerId);
        // During a pen's hold no pinch is active (it ended at the press), so a lifting palm sends no OnPinchEnd.
        if (_pinchActive && _fingers.Count < 2)
        {
            EndPinch();
        }
    }

    private float FingerDistance()
    {
        if (_fingers.Count < 2) return 0f;
        using var e = _fingers.Values.GetEnumerator();
        e.MoveNext(); var a = e.Current;
        e.MoveNext(); var b = e.Current;
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private (float cx, float cy) FingerCenter()
    {
        if (_fingers.Count < 2) return (MouseX, MouseY);
        using var e = _fingers.Values.GetEnumerator();
        e.MoveNext(); var a = e.Current;
        e.MoveNext(); var b = e.Current;
        return ((a.X + b.X) * 0.5f, (a.Y + b.Y) * 0.5f);
    }

    /// <summary>Requests a redraw of this window on the next loop iteration. The cause cannot say what it changed, so the
    /// frame repaints the whole window.</summary>
    /// <remarks>Any thread may call it (a load that finished on a worker, the debug inspector's <see cref="DebugInspector.Poke"/>),
    /// as before; it does not wake a loop parked in its wait (<see cref="SdlEventLoop.Wake"/> does). The frame schedule is not
    /// thread-safe, so the full cause is not told to it here: it is a flag the loop takes as it commits to a frame
    /// (<see cref="CommitFrame"/>), and a request that comes after that take is the next frame's. Told straight to the schedule
    /// from another thread, a cause lost to the frame being committed would let the next frame be narrowed to a rectangle
    /// stated after it, and the request's change would not be drawn. <see cref="RequestRedraw(RectF32)"/> is for the loop's
    /// thread only.</remarks>
    public void RequestRedraw()
    {
        // The flag first: a loop that sees the frame armed then finds its cause. NeedsRedraw's setter is not used, since it
        // tells the schedule itself.
        Interlocked.Exchange(ref _fullRequested, 1);
        _needsRedraw = true;
        _pendingForPointerMoveAlone = false;
        _pendingForTheLoopsOwnCause = true;
    }

    // A full cause asked for by RequestRedraw(), from any thread, not yet told to the schedule (1) or none (0).
    private int _fullRequested;

    /// <summary>
    /// The loop commits to a frame: a full request since the last one (<see cref="RequestRedraw()"/>) is told to the schedule
    /// first, on the loop's thread, then the schedule answers what the frame repaints (<see cref="LoopFrameSchedule.Commit"/>).
    /// </summary>
    internal LoopFrameSchedule.DamageAction CommitFrame(bool shuttingDown, out IReadOnlyList<RectF32> rectangles)
    {
        var frames = Frames;
        if (Interlocked.Exchange(ref _fullRequested, 0) != 0)
        {
            frames.ArmFull();
        }

        return frames.Commit(TickRect, shuttingDown, out rectangles);
    }

    /// <summary>
    /// Requests a redraw of this window whose cause knows the whole rectangle it changed, in the surface's pixels: what it
    /// left as well as what it reached, since a narrowed frame keeps every pixel outside it. Call it on the loop's thread
    /// (an event handler, <see cref="CheckNeedsRedraw"/>, which then answers false). The loop narrows the frame to the
    /// rectangles of every cause since the last frame, and repaints the whole window when any cause did not state one. The
    /// first statement on a window makes the loop own its damage: that frame is full, and from then every full frame is
    /// marked full. Inside a pointer handler, a rectangle stated during that move narrows the move's frame; a move whose
    /// handler states none is full.
    /// </summary>
    public void RequestRedraw(RectF32 changed)
    {
        var frames = Frames;
        // Armed like any request, but without the full cause: the rectangle is the cause.
        _needsRedraw = true;
        _pendingForPointerMoveAlone = false;
        _pendingForTheLoopsOwnCause = true;
        frames.StateRectangle(changed);
    }

    // The frame schedule, created on first use on the loop's clock (SdlEventLoop sets the source when it adds the window, and
    // the loop's TimeProvider is read when it is first needed, after any initializer ran). Until it exists a window's arming
    // needs no cause: a schedule starts with its first frame owed in full.
    private LoopFrameSchedule? _frames;
    internal Func<TimeProvider>? ClockSource;

    internal LoopFrameSchedule Frames => _frames ??= new LoopFrameSchedule(ClockSource?.Invoke() ?? TimeProvider.System);

    /// <summary>Creates the schedule now when the host declared nothing yet, so the loop's arming is told its cause from the first frame.</summary>
    internal void EnsureFrames() => _ = Frames;

    /// <summary>
    /// How often this window's time-driven content (a spinner, a minute label) needs a full frame for time's passing alone;
    /// null for none, the default. Declared apart from <see cref="RequestRedraw()"/>: the loop arms the frame itself when it
    /// falls due, paces it by what a full frame costs (at most 5 percent of a core, never slower than 10 s) and sleeps until
    /// then, so a host needs no timer of its own. A loop that declares nothing waits as it always did.
    /// </summary>
    public TimeSpan? TimeDrivenInterval
    {
        get => _frames?.Schedule.TimeDrivenInterval;
        set => Frames.Schedule.TimeDrivenInterval = value;
    }

    /// <summary>Declares time-driven content due <paramref name="delay"/> from now, or none when null (a settling frame a second after a loss). Drawn at the later of that time and the cost pace, and spent by the full frame that reaches it.</summary>
    public void SetTimeDrivenDueIn(TimeSpan? delay)
    {
        if (delay is { } d)
        {
            Frames.Schedule.SetTimeDrivenDueIn(d);
        }
        else
        {
            Frames.Schedule.TimeDrivenDue = null;
        }
    }

    /// <summary>
    /// Declares a periodic tick: a clock on screen that repaints its own rectangle every <paramref name="period"/> (a second
    /// when null). Where it was last painted is <see cref="TickRect"/>. The tick's frame is narrowed to that rectangle when
    /// nothing else is owed, and full when its rectangle is not known.
    /// </summary>
    public void DeclareTick(TimeSpan? period = null) => Frames.DeclareTick(period);

    /// <summary>Removes the tick; one already pending still makes its frame.</summary>
    public void RemoveTick() => Frames.Schedule.RemoveTick();

    /// <summary>Where the last frame painted the tick's content, in the surface's pixels; null when it painted none. Set by the host after it paints.</summary>
    public RectF32? TickRect { get; set; }

    /// <summary>Whether the frame in flight, or the last one committed to, was owed to the tick alone: a host may paint its clock rather than the window.</summary>
    public bool FrameIsTickAlone => _frames?.Schedule.FrameIsTickAlone == true;

    /// <summary>What the frame schedule did since the counts were last taken, then starts them over: for a log line every few seconds. Frames drawn full and narrowed are counted from what the renderer did (<see cref="VkRenderer.LastFrameWasPartial"/>), not from what was decided.</summary>
    public FrameScheduleCounts TakeFrameScheduleCounts() => Frames.TakeCounts();

    /// <summary>
    /// How long the loop may leave <see cref="CheckNeedsRedraw"/> unasked while this window owes no frame and nothing
    /// wakes the loop: no event, no <see cref="SdlEventLoop.Wake"/>. Zero, the default, is one display refresh, as it
    /// always was. A host sets it from inside the check, to the time until the next thing it could owe a frame for (its
    /// clock's next tick, a poll's next turn), and raises what changes on another thread with
    /// <see cref="SdlEventLoop.Wake"/>. The loop bounds it: a second at most, and the refresh's pace for a second after
    /// input (<see cref="RedrawCheckPacing"/>).
    /// </summary>
    public TimeSpan IdleCheckInterval { get; set; }

    /// <summary>
    /// Whether a frame is already owed to this window: armed by an event the loop dispatched (input a handler took, an
    /// expose, a resize, a restore), by <see cref="RequestRedraw()"/>, by an earlier <see cref="CheckNeedsRedraw"/> whose
    /// frame has not been drawn yet (paced, minimised, in a recovery backoff), or by the loop itself (a frame that ran
    /// out of vertex ring).
    /// </summary>
    /// <remarks>
    /// Read it from <see cref="CheckNeedsRedraw"/>, which the loop asks AFTER dispatching the iteration's events, to learn
    /// whether the frame about to be drawn has a cause the app did not raise itself. An app that narrows a frame's damage
    /// (<see cref="VkRenderer.AddFrameDamage"/>) for a cause of its own, a clock's tick say, must repaint in full when
    /// this is true: it cannot say what an expose or a restored window needs, and the loop does not tell it otherwise.
    /// </remarks>
    public bool RedrawPending => NeedsRedraw;

    /// <summary>
    /// Whether the frame owed (<see cref="RedrawPending"/>) is owed to nothing but pointer moves a handler took since
    /// the last frame. An app whose move handler says exactly what the move changed (a hover's crosshair, a readout) may
    /// then repaint that alone; a frame owed to anything else as well, a key, a press, an expose, a resize, an earlier
    /// request, the caret's blink, is not one it can narrow, and this is false for it.
    /// </summary>
    public bool RedrawPendingForPointerMoveAlone => _needsRedraw && _pendingForPointerMoveAlone;

    /// <summary>
    /// Whether the frame owed (<see cref="RedrawPending"/>) is owed to nothing but the app's own
    /// <see cref="CheckNeedsRedraw"/> answers and pointer moves a handler took: no expose, resize, key, press or request
    /// is behind it. An app that keeps what its check asked a frame FOR then knows the whole of what that frame owes, and
    /// may narrow it accordingly. Without this a frame the check armed and pacing held past the next check read as owed
    /// to "a cause of the loop's" by nothing but the check's own yes, and an app that narrows had to draw it in full: a
    /// clock's tick under a moving pointer, where a frame is rarely due the moment it is asked for.
    /// A frame the caret blink is behind is not one: a host that narrows its frames and does not know the caret would
    /// leave the caret's pixels in the phase before, so it must draw such a frame whole. A host that does know the caret
    /// reads <see cref="RedrawPendingForCaret"/> and <see cref="RedrawPendingForCheckPointerMovesAndCaretAlone"/> and
    /// adds the caret's rectangle.
    /// </summary>
    public bool RedrawPendingForCheckAndPointerMovesAlone => _needsRedraw && !_pendingForTheLoopsOwnCause && !_pendingForCaret;

    /// <summary>
    /// Whether the frame owed (<see cref="RedrawPending"/>) includes the focused field's caret changing phase: a blink,
    /// or coming to rest. A host that knows the caret's rectangle adds it to the damage of such a frame.
    /// </summary>
    public bool RedrawPendingForCaret => _needsRedraw && _pendingForCaret;

    /// <summary>
    /// Whether the frame owed (<see cref="RedrawPending"/>) is owed to nothing but the app's own
    /// <see cref="CheckNeedsRedraw"/> answers, pointer moves a handler took and the caret's phase changing: no expose,
    /// resize, key, press or request is behind it. For a host that knows the caret; one that does not reads
    /// <see cref="RedrawPendingForCheckAndPointerMovesAlone"/>, which is false for a caret frame.
    /// </summary>
    public bool RedrawPendingForCheckPointerMovesAndCaretAlone => _needsRedraw && !_pendingForTheLoopsOwnCause;
}
