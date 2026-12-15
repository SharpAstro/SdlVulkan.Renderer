using System.Linq;
using System.Collections.Generic;
using DIR.Lib;
using Shouldly;
using Xunit;
using Src = SdlVulkan.Renderer.InputTrace.Source;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// Press ownership (issue #236) on a view with no window: while a button is held only the pointer that pressed it moves
/// the pointer. Each helper mirrors what SdlEventLoop does for one event.
/// </summary>
public class PointerOwnerTests
{
    private static SdlWindowView NewView(List<InputEvent> seen)
    {
        var view = new SdlWindowView(null!, null!);
        view.OnPointerInput = evt => { seen.Add(evt); return true; };
        return view;
    }

    private static void Down(SdlWindowView v, Src s, byte b = 1)
    {
        if (v.NoteButtonDown(b, s))
        {
            v.DispatchPointerDown(b, v.MouseX, v.MouseY, 1, InputModifier.None);
        }
    }

    private static void Up(SdlWindowView v, Src s, byte b = 1)
    {
        if (v.NoteButtonUp(b, s))
        {
            v.DispatchPointerUp(b, v.MouseX, v.MouseY);
            v.FlushPendingLeave();
        }
    }

    private static void Move(SdlWindowView v, Src s, float x, float y)
    {
        if (!v.AcceptMotion(s))
        {
            return;
        }
        v.MouseX = x;
        v.MouseY = y;
        v.DispatchPointerMove(x, y, InputModifier.None);
    }

    private static List<(float X, float Y)> Moves(List<InputEvent> seen)
    {
        var l = new List<(float, float)>();
        foreach (var e in seen)
        {
            if (e is InputEvent.MouseMove m) l.Add((m.X, m.Y));
        }
        return l;
    }

    [Fact]
    public void PenStrokeWithMouseMotionMixedInDispatchesOnlyThePensPoints()
    {
        var seen = new List<InputEvent>();
        var v = NewView(seen);
        Move(v, Src.PenMouse, 10, 10);
        Down(v, Src.PenMouse);
        Move(v, Src.PenMouse, 11, 11);
        Move(v, Src.Mouse, 500, 500);
        Move(v, Src.PenMouse, 12, 12);
        Move(v, Src.TouchMouse, 300, 300);
        Move(v, Src.PenMouse, 13, 13);
        Up(v, Src.PenMouse);

        Moves(seen).ShouldBe([(10f, 10f), (11f, 11f), (12f, 12f), (13f, 13f)]);
        v.MouseX.ShouldBe(13f);
        v.PressOwner.ShouldBeNull();
    }

    [Fact]
    public void MouseDragWithPenMotionMixedInDispatchesOnlyTheMouses()
    {
        var seen = new List<InputEvent>();
        var v = NewView(seen);
        Down(v, Src.Mouse);
        Move(v, Src.Mouse, 1, 1);
        Move(v, Src.PenMouse, 90, 90);
        Move(v, Src.Mouse, 2, 2);
        Up(v, Src.Mouse);

        Moves(seen).ShouldBe([(1f, 1f), (2f, 2f)]);
    }

    [Fact]
    public void HoverWithNoButtonHeldTakesEverySource()
    {
        var seen = new List<InputEvent>();
        var v = NewView(seen);
        Move(v, Src.Mouse, 1, 1);
        Move(v, Src.PenMouse, 2, 2);
        Move(v, Src.TouchMouse, 3, 3);

        Moves(seen).Count.ShouldBe(3);
    }

    [Fact]
    public void ASecondSourcesPressAndReleaseAreDroppedAndTheStrokeGoesOn()
    {
        var seen = new List<InputEvent>();
        var v = NewView(seen);
        Down(v, Src.PenMouse);
        Down(v, Src.Mouse);
        Up(v, Src.Mouse);
        v.PressOwner.ShouldBe(Src.PenMouse);
        Move(v, Src.PenMouse, 5, 5);
        Up(v, Src.PenMouse);

        seen.OfType<InputEvent.MouseDown>().Count().ShouldBe(1);
        seen.OfType<InputEvent.MouseUp>().Count().ShouldBe(1);
        v.PressOwner.ShouldBeNull();
    }

    [Fact]
    public void TheOwnersSecondButtonIsHeldAndOwnershipEndsWithTheLast()
    {
        var seen = new List<InputEvent>();
        var v = NewView(seen);
        Down(v, Src.PenMouse, 1);
        Down(v, Src.PenMouse, 3);
        Up(v, Src.PenMouse, 1);
        v.PressOwner.ShouldBe(Src.PenMouse);
        Up(v, Src.PenMouse, 3);
        v.PressOwner.ShouldBeNull();
        Move(v, Src.Mouse, 7, 7);
        Moves(seen).ShouldHaveSingleItem();
    }

    [Fact]
    public void ALostReleaseIsRecoveredByTheOwnersButtonlessMotion()
    {
        var seen = new List<InputEvent>();
        var v = NewView(seen);
        Down(v, Src.PenMouse);
        v.OwnerReleaseLost(Src.Mouse, false).ShouldBeFalse();
        v.OwnerReleaseLost(Src.PenMouse, true).ShouldBeFalse();
        v.OwnerReleaseLost(Src.PenMouse, false).ShouldBeTrue();

        v.ReleaseHeldButtons().ShouldBeTrue();

        seen.OfType<InputEvent.MouseUp>().ShouldHaveSingleItem();
        v.PressOwner.ShouldBeNull();
        Move(v, Src.Mouse, 4, 4);
        Moves(seen).ShouldHaveSingleItem();
    }

    [Fact]
    public void FocusLostOrPenOutOfRangeReleasesEveryHeldButtonAndFlushesTheLeave()
    {
        var seen = new List<InputEvent>();
        var v = NewView(seen);
        Down(v, Src.PenMouse, 1);
        Down(v, Src.PenMouse, 2);
        v.DispatchPointerLeave().ShouldBeFalse();

        v.ReleaseHeldButtons().ShouldBeTrue();

        seen.OfType<InputEvent.MouseUp>().Count().ShouldBe(2);
        seen[^1].ShouldBeOfType<InputEvent.PointerLeft>();
        v.PressOwner.ShouldBeNull();
        v.ReleaseHeldButtons().ShouldBeFalse();
    }
}
