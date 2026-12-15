using System.Collections.Generic;

namespace SdlVulkan.Renderer;

/// <summary>
/// Who may move the pointer while a button is held (issue #236): the pure decisions, with no SDL call, no window and no clock.
/// </summary>
/// <remarks>
/// <para>
/// SDL reports a mouse, a pen and a touchscreen as separate mouse ids, but all three drive ONE cursor with one shared position.
/// A pen stroke with the real mouse parked (or a resting palm that SDL turns into touch-mouse events) used to get stray points,
/// and sometimes the stroke's own release, from the other source. The source of an event is
/// <see cref="InputTrace.MouseSource"/>; every real mouse is one source. <see cref="SdlWindowView"/> owns one hold per window
/// and the loop reaches it through the view's pointer entry points, which apply the <see cref="Step"/>s this type answers with.
/// </para>
/// <para>The rule:</para>
/// <list type="bullet">
/// <item>A press belongs to the source that made it. While it is held, that source's presses, motion and releases go out as
/// before (a second button of the same source included) and the hold ends with its last button. Motion of another source is
/// dropped and never touches MouseX/MouseY. With nothing held nothing changes: mouse, pen and touch all hover, and a release
/// whose press the view never saw still goes out.</item>
/// <item>The owner's release goes out at the owner's own last position (its press, or its last motion) when another source's
/// motion was held back since the owner's last event, else at the event's. Why: SDL has one position for all mice, and on
/// Windows it sends the pen's lift before the pen's motion (SDL 3.4.0 SDL_windowsevents.c, WM_POINTERUP), so the pen's
/// button-up can carry the parked cursor's x and y.</item>
/// <item>A press by another source while one is held takes the hold over: each button the owner holds is released at the owner's
/// last position, then a move to the new position, then the press. So a hold whose release was lost is always cleared by the
/// next press. The one exception is a touch press while a pen holds, which is the palm and is ignored. A source whose press was
/// ignored, or whose buttons were released for another, stays silent (its motion is dropped, and the release of each button
/// it owed is dropped once) until its buttons are up or it presses again, so the host never sees a release twice. A mouse or
/// touch source's button-up is seen in a motion whose state lacks the button; a pen's state is not trusted, so a pen's silence
/// ends with its release, its press, its lift or its leaving range (its owed release of the left button still goes with the
/// mouse-up that follows its lift).</item>
/// <item>A press by the owner while another source's motion was held back goes out at the owner's own last position, as the
/// owner's release does: SDL's one shared position is the other source's then, and a second button's press carries it. A
/// release stamped with another window (SDL gives the coordinates relative to that window) is sent the same way.</item>
/// <item>The pen's missing release: SDL pushes a pen-up just before the mouse-up it makes, and a pen leaving range sends none.
/// The hold ends on <see cref="PenUp"/> (the left button) and <see cref="PenOut"/> (every button); the mouse-up that follows a
/// pen-up is dropped as already sent. A release from the mouse source while a pen holds is dropped: on Windows a mouse resync
/// (WIN_CheckAsyncMouseRelease) can post a button-up with the mouse's id that clears the pen's button inside SDL in the middle
/// of a stroke, after which the pen's own mouse-up never comes. The stroke survives that and ends at the pen-up.</item>
/// <item>The mouse and touch missing release: an owner's motion whose state lacks a held button releases that button first,
/// then goes out as a hover. A press of a button the source already holds releases it first.</item>
/// <item>Focus loss does not end the hold by itself, because SDL's capture still delivers the release and a drag that opens a
/// window (a tab torn off) loses focus in the middle. It puts the hold in doubt: the owner's next motion with its button still
/// down (for a pen, any motion) clears the doubt; before that, the first motion or press of another source, touch against a pen
/// included, ends the hold with its releases and then goes out.</item>
/// <item>Every <see cref="Step"/> carries the source it is dispatched for, which the host reads as
/// <see cref="SdlWindowView.CurrentPointerSource"/>: a release belongs to the owner whose button it ends (a takeover's, a lost
/// release's, a pen-up's and a pen leaving range's included), and the move and press that follow a takeover belong to the
/// source that took over. The decisions above do not depend on it.</item>
/// </list>
/// </remarks>
internal sealed class PointerHold
{
    /// <summary>What a decision asks the view to dispatch, in order.</summary>
    internal enum StepKind
    {
        /// <summary>A pointer move (hover or drag) to the position.</summary>
        Move,
        /// <summary>A button press.</summary>
        Down,
        /// <summary>A button release.</summary>
        Up,
    }

    /// <summary>One pointer event to dispatch, with the SDL button byte (0 for a move), the position in pixels and the source it is
    /// dispatched for (see the last rule in the type's remarks).</summary>
    internal readonly record struct Step(StepKind Kind, byte Button, float X, float Y, InputTrace.Source Source);

    private const int SourceCount = 3;

    private InputTrace.Source _owner;
    private uint _held;
    private float _ownerX, _ownerY;
    private bool _heldBack;
    private bool _doubt;
    private readonly bool[] _silent = new bool[SourceCount];
    // The buttons whose release the host was already given (a takeover, a palm): the source's own release of each is dropped
    // once. One bit a button, like _held.
    private readonly uint[] _owed = new uint[SourceCount];
    private bool _penUpSent;

    /// <summary>The events dropped because another source held a button, since <see cref="TakeHeldBack"/>.</summary>
    private int _dropped;

    /// <summary>Whether any button is held.</summary>
    internal bool IsHeld => _held != 0;

    /// <summary>The source that holds the button(s), or null with nothing held.</summary>
    internal InputTrace.Source? Owner => _held != 0 ? _owner : null;

    /// <summary>Whether the hold is in doubt after focus was lost.</summary>
    internal bool InDoubt => _held != 0 && _doubt;

    /// <summary>Whether <paramref name="source"/> is a pointer a hold can belong to (a mouse, touch mouse or pen mouse).</summary>
    internal static bool IsPointerSource(InputTrace.Source source) => (int)source < SourceCount;

    /// <summary>The number of events dropped since the last call, and resets it.</summary>
    internal int TakeHeldBack()
    {
        var n = _dropped;
        _dropped = 0;
        return n;
    }

    private static uint Bit(byte button) => 1u << (button & 31);

    private void Drop() => _dropped++;

    private void ReleaseAll(List<Step> steps)
    {
        for (byte b = 1; b < 32 && _held != 0; b++)
        {
            if ((_held & Bit(b)) != 0)
            {
                _held &= ~Bit(b);
                steps.Add(new Step(StepKind.Up, b, _ownerX, _ownerY, _owner));
            }
        }
        _heldBack = false;
        _doubt = false;
    }

    /// <summary>The hold's owner loses it: its buttons go out as releases at its last position and it stays silent.</summary>
    private void EndHold(List<Step> steps)
    {
        var old = _owner;
        var mask = _held;
        ReleaseAll(steps);
        // The old owner stays silent until each button it held has been released (a pen also ends it by its lift, its leaving
        // range or a new press), and each of those releases is dropped once.
        _silent[(int)old] = true;
        _owed[(int)old] |= mask;
    }

    /// <summary>A press of <paramref name="button"/> by <paramref name="source"/> at a position in pixels.</summary>
    internal void Down(InputTrace.Source source, byte button, float x, float y, List<Step> steps)
    {
        if (!IsPointerSource(source))
        {
            return;
        }
        if (_held != 0 && _owner != source)
        {
            if (source == InputTrace.Source.TouchMouse && _owner == InputTrace.Source.PenMouse && !_doubt)
            {
                // A palm on the glass while the pen draws: not a press.
                _silent[(int)source] = true;
                _owed[(int)source] |= Bit(button);
                Drop();
                return;
            }
            // The next press takes the hold over: the old owner's buttons end where the old owner last was.
            EndHold(steps);
            steps.Add(new Step(StepKind.Move, 0, x, y, source));
        }
        _silent[(int)source] = false;
        _owed[(int)source] &= ~Bit(button);
        if (source == InputTrace.Source.PenMouse)
        {
            _penUpSent = false;
        }
        var stillForeign = _held != 0 && _heldBack;
        if (stillForeign)
        {
            // SDL has one shared position and a second button's press carries it (another source's, after a stray move):
            // the owner's press goes out where the owner last was.
            x = _ownerX;
            y = _ownerY;
        }
        if (_held != 0 && (_held & Bit(button)) != 0)
        {
            // A press of a button already held: its release was lost.
            steps.Add(new Step(StepKind.Up, button, _ownerX, _ownerY, source));
            _held &= ~Bit(button);
        }
        if (_held == 0)
        {
            _owner = source;
            _doubt = false;
        }
        _held |= Bit(button);
        _ownerX = x;
        _ownerY = y;
        // SDL's position stays the other source's until the owner moves, so the releases that follow use the owner's too.
        _heldBack = stillForeign;
        steps.Add(new Step(StepKind.Down, button, x, y, source));
    }

    /// <summary>A release of <paramref name="button"/> by <paramref name="source"/> at a position in pixels.</summary>
    internal void Up(InputTrace.Source source, byte button, float x, float y, List<Step> steps, bool foreignWindow = false)
    {
        if (!IsPointerSource(source))
        {
            return;
        }
        if (source == InputTrace.Source.PenMouse && _penUpSent && button == 1)
        {
            // The pen-up already ended this stroke (its left button; a barrel button's release is its own).
            _penUpSent = false;
            Drop();
            return;
        }
        if ((_owed[(int)source] & Bit(button)) != 0)
        {
            _owed[(int)source] &= ~Bit(button);
            if (_owed[(int)source] == 0)
            {
                _silent[(int)source] = false;
            }
            Drop();
            return;
        }
        if (_held == 0)
        {
            // A release whose press the view never saw: it goes out as it always did.
            steps.Add(new Step(StepKind.Up, button, x, y, source));
            return;
        }
        if (_owner != source || (_held & Bit(button)) == 0)
        {
            // Another source's release (a mouse resync, a palm), or a button nobody here holds.
            Drop();
            return;
        }
        // A release stamped with another window carries that window's coordinates: the owner's own position is the one.
        var (rx, ry) = _heldBack || foreignWindow ? (_ownerX, _ownerY) : (x, y);
        _held &= ~Bit(button);
        _ownerX = rx;
        _ownerY = ry;
        // Another button still held: SDL's position is still the stray one, so the next release goes out at the owner's too.
        _heldBack = _heldBack && _held != 0;
        if (_held == 0)
        {
            _doubt = false;
        }
        steps.Add(new Step(StepKind.Up, button, rx, ry, source));
    }

    /// <summary>
    /// A motion of <paramref name="source"/> to a position in pixels. <paramref name="buttons"/> is SDL's button state for the
    /// motion (bit 0 the left button, bit 1 the middle, and so on), which is read for the mouse and for touch, not for a pen.
    /// </summary>
    internal void Move(InputTrace.Source source, float x, float y, uint buttons, List<Step> steps)
    {
        if (!IsPointerSource(source))
        {
            return;
        }
        var pen = source == InputTrace.Source.PenMouse;
        if (pen)
        {
            _penUpSent = false;
        }
        if (_silent[(int)source])
        {
            if (!pen && buttons == 0)
            {
                _silent[(int)source] = false;
            }
            else
            {
                Drop();
                return;
            }
        }

        if (_held == 0)
        {
            steps.Add(new Step(StepKind.Move, 0, x, y, source));
            return;
        }

        if (_owner != source)
        {
            if (_doubt)
            {
                // The release was never seen and someone else moves: the hold is over.
                EndHold(steps);
                steps.Add(new Step(StepKind.Move, 0, x, y, source));
                return;
            }
            _heldBack = true;
            Drop();
            return;
        }

        if (!pen)
        {
            for (byte b = 1; b < 32; b++)
            {
                if ((_held & Bit(b)) != 0 && (buttons & (1u << (b - 1))) == 0)
                {
                    _held &= ~Bit(b);
                    steps.Add(new Step(StepKind.Up, b, _ownerX, _ownerY, source));
                }
            }
        }
        _doubt = false;
        _ownerX = x;
        _ownerY = y;
        _heldBack = false;
        steps.Add(new Step(StepKind.Move, 0, x, y, source));
    }

    /// <summary>SDL's pen-up: the pen's left button ends, wherever SDL's position is, and the mouse-up that follows is dropped.</summary>
    internal void PenUp(List<Step> steps)
    {
        var penHolds = _held != 0 && _owner == InputTrace.Source.PenMouse;
        if (penHolds && (_held & Bit(1)) != 0)
        {
            _held &= ~Bit(1);
            steps.Add(new Step(StepKind.Up, 1, _ownerX, _ownerY, InputTrace.Source.PenMouse));
            if (_held == 0)
            {
                _heldBack = false;
                _doubt = false;
            }
            _penUpSent = true;
        }
        // A pen silenced by a takeover keeps its owed left release: the mouse-up that follows is the one it drops.
        _silent[(int)InputTrace.Source.PenMouse] = false;
    }

    /// <summary>SDL's pen leaving range: every button the pen holds ends, and nothing more is owed.</summary>
    internal void PenOut(List<Step> steps)
    {
        if (_held != 0 && _owner == InputTrace.Source.PenMouse)
        {
            ReleaseAll(steps);
            _penUpSent = true;
        }
        _silent[(int)InputTrace.Source.PenMouse] = false;
    }

    /// <summary>The window lost focus: the hold is not ended (SDL's capture still delivers the release), only put in doubt.</summary>
    internal void FocusLost()
    {
        if (_held != 0)
        {
            _doubt = true;
        }
    }
}
