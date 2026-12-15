using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using DIR.Lib;
using Shouldly;
using Xunit;
using Src = SdlVulkan.Renderer.InputTrace.Source;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// The press-ownership rule (issue #236, <see cref="PointerHold"/>) on a view with no window and no device, through the same
/// entry points <see cref="SdlEventLoop"/> calls. What the host saw is recorded as short strings: "M x,y" a move, "D b" a press,
/// "U b x,y" a release, "L" a leave.
/// </summary>
public class PointerHoldTests
{
    private const uint Left = 1;
    private const uint Right = 4;

    private sealed class Rig
    {
        internal readonly List<string> Seen = [];
        internal readonly SdlWindowView View;

        internal Rig()
        {
            View = new SdlWindowView(
                (SdlVulkanWindow)RuntimeHelpers.GetUninitializedObject(typeof(SdlVulkanWindow)),
                (VkRenderer)RuntimeHelpers.GetUninitializedObject(typeof(VkRenderer)));
            View.OnPointerInput = evt =>
            {
                Seen.Add(evt switch
                {
                    InputEvent.MouseMove m => $"M {m.X:0},{m.Y:0}",
                    InputEvent.MouseDown d => $"D {(int)d.Button}",
                    InputEvent.MouseUp u => $"U {(int)u.Button} {u.X:0},{u.Y:0}",
                    InputEvent.PointerLeft => "L",
                    _ => evt.GetType().Name,
                });
                return true;
            };
        }

        internal void Down(Src s, float x, float y, byte b = 1)
            => View.PointerDown(s, b, x, y, 1, InputModifier.None);

        internal void Up(Src s, float x, float y, byte b = 1, bool foreignWindow = false) => View.PointerUp(s, b, x, y, foreignWindow);

        internal void Move(Src s, float x, float y, uint buttons = 0)
            => View.PointerMotion(s, x, y, buttons, InputModifier.None);

        internal List<string> Take()
        {
            var l = Seen.ToList();
            Seen.Clear();
            return l;
        }
    }

    // MouseDown's Button is the DIR.Lib enum: Left is 1 there as in SDL, so "D 0" and "D 1" cannot both be left. Read the
    // enum once, so the assertions below say Left and Right rather than a number.
    private static string D(byte sdlButton) => $"D {(int)SdlWindowView.ToMouseButton(sdlButton)}";
    private static string U(byte sdlButton, string at) => $"U {(int)SdlWindowView.ToMouseButton(sdlButton)} {at}";

    [Fact]
    public void PenStrokeWithMouseMotionMixedInSeesOnlyThePensPoints()
    {
        var r = new Rig();
        r.Move(Src.Mouse, 5, 5);
        r.Take();

        r.Down(Src.PenMouse, 10, 10);
        r.Move(Src.PenMouse, 11, 11, Left);
        r.Move(Src.Mouse, 500, 500);
        r.Move(Src.PenMouse, 12, 12, Left);
        r.Move(Src.Mouse, 501, 501);
        r.Up(Src.PenMouse, 12, 12);

        r.Take().ShouldBe([D(1), "M 11,11", "M 12,12", U(1, "12,12")]);
        r.View.MouseX.ShouldBe(12);
        r.View.MouseY.ShouldBe(12);
        r.View.PressOwner.ShouldBeNull();
    }

    [Fact]
    public void MouseDragWithPenMotionMixedInSeesOnlyTheMouse()
    {
        var r = new Rig();
        r.Down(Src.Mouse, 1, 1);
        r.Move(Src.PenMouse, 90, 90);
        r.Move(Src.Mouse, 2, 2, Left);
        r.Move(Src.TouchMouse, 80, 80, Left);
        r.Up(Src.Mouse, 3, 3);

        // The touch motion was held back after the mouse's last event, so the release is at the mouse's own 2,2.
        r.Take().ShouldBe([D(1), "M 2,2", U(1, "2,2")]);
        r.View.MouseX.ShouldBe(2);
    }

    [Fact]
    public void TheOwnersReleaseGoesOutAtItsOwnLastPositionWhenAStrayMoveWasHeldBack()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Move(Src.PenMouse, 20, 20, Left);
        r.Move(Src.Mouse, 700, 700);
        // Windows sends the pen's lift before the pen's motion: its button-up carries the parked cursor's position.
        r.Up(Src.PenMouse, 700, 700);

        r.Take().ShouldBe([D(1), "M 20,20", U(1, "20,20")]);
    }

    [Fact]
    public void TheOwnersReleaseKeepsTheEventsPositionWhenNothingWasHeldBack()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Move(Src.PenMouse, 20, 20, Left);
        r.Up(Src.PenMouse, 21, 22);

        r.Take().ShouldBe([D(1), "M 20,20", U(1, "21,22")]);
    }

    [Fact]
    public void HoverTakesEverySourceWithNothingHeldAndAnUnseenReleaseStillGoesOut()
    {
        var r = new Rig();
        r.Move(Src.Mouse, 1, 1);
        r.Move(Src.PenMouse, 2, 2);
        r.Move(Src.TouchMouse, 3, 3);
        r.Up(Src.Mouse, 4, 4);

        r.Take().ShouldBe(["M 1,1", "M 2,2", "M 3,3", U(1, "4,4")]);
    }

    [Fact]
    public void TwoButtonsOfTheOwnerAreHeldAndTheHoldEndsWithTheLast()
    {
        var r = new Rig();
        r.Down(Src.Mouse, 1, 1);
        r.Down(Src.Mouse, 1, 1, 3);
        r.Move(Src.PenMouse, 50, 50);
        r.Up(Src.Mouse, 1, 1);
        r.View.PressOwner.ShouldBe(Src.Mouse);
        r.Move(Src.PenMouse, 51, 51);
        r.Up(Src.Mouse, 1, 1, 3);

        r.Take().ShouldBe([D(1), D(3), U(1, "1,1"), U(3, "1,1")]);
        r.View.PressOwner.ShouldBeNull();
        r.Move(Src.PenMouse, 52, 52);
        r.Take().ShouldBe(["M 52,52"]);
    }

    [Fact]
    public void APressByAnotherSourceTakesTheHoldOverReleasingTheOwnerFirst()
    {
        var r = new Rig();
        r.Down(Src.Mouse, 10, 10);
        r.Down(Src.Mouse, 10, 10, 3);
        r.Move(Src.Mouse, 12, 12, Left | Right);
        r.Take();

        r.Down(Src.PenMouse, 60, 60);

        r.Take().ShouldBe([U(1, "12,12"), U(3, "12,12"), "M 60,60", D(1)]);
        r.View.PressOwner.ShouldBe(Src.PenMouse);
        // The mouse is silent now: its motion and its release are dropped, once.
        r.Move(Src.Mouse, 13, 13, Left);
        r.Up(Src.Mouse, 13, 13);
        r.Take().ShouldBeEmpty();
        r.View.PressOwner.ShouldBe(Src.PenMouse);

        // Both of its buttons were released for the pen, so each of its releases is dropped once, after the pen lifted too.
        r.View.PointerPenUp();
        r.Up(Src.PenMouse, 60, 60);
        r.Take().ShouldBe([U(1, "60,60")]);
        r.Up(Src.Mouse, 13, 13, 3);
        r.Take().ShouldBeEmpty();
        // Nothing is owed any more: a release of a press never seen goes out as it always did.
        r.Up(Src.Mouse, 14, 14, 3);
        r.Take().ShouldBe([U(3, "14,14")]);
    }

    [Fact]
    public void APenWhoseHoldWasTakenOverIsSilentUntilItsLiftSoTheHostSeesOneRelease()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Take();
        r.Down(Src.Mouse, 50, 50);
        r.Up(Src.Mouse, 50, 50);
        r.Take().ShouldBe([U(1, "10,10"), "M 50,50", D(1), U(1, "50,50")]);

        // The pen is still on the glass: its motion is dropped, and so are its pen-up and the mouse-up SDL makes after it.
        r.Move(Src.PenMouse, 12, 12);
        r.View.PointerPenUp();
        r.Up(Src.PenMouse, 12, 12);
        r.Take().ShouldBeEmpty();
        // Hover works again.
        r.Move(Src.PenMouse, 13, 13);
        r.Take().ShouldBe(["M 13,13"]);
    }

    [Fact]
    public void APenEndedByAMouseMotionAfterFocusLostIsSilentUntilItsLift()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Take();
        r.View.PointerFocusLost();
        r.Move(Src.Mouse, 70, 70); // the hold is in doubt: this ends it
        r.Take().ShouldBe([U(1, "10,10"), "M 70,70"]);

        r.Move(Src.PenMouse, 12, 12);
        r.View.PointerPenUp();
        r.Up(Src.PenMouse, 12, 12);
        r.Take().ShouldBeEmpty();
    }

    [Fact]
    public void ASecondButtonPressedAfterAStrayMoveGoesOutAtTheOwnersPosition()
    {
        var r = new Rig();
        r.Down(Src.Mouse, 10, 10);
        r.Move(Src.PenMouse, 90, 90); // dropped; SDL's one shared position is now 90,90
        r.Take();

        r.Down(Src.Mouse, 90, 90, 3);
        r.Up(Src.Mouse, 90, 90, 1);
        r.Up(Src.Mouse, 90, 90, 3);

        r.Take().ShouldBe([D(3), U(1, "10,10"), U(3, "10,10")]);
    }

    [Fact]
    public void ABarrelReleaseAfterAPenUpIsNotTakenForTheTrailingLeftRelease()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Down(Src.PenMouse, 10, 10, 2);
        r.Take();

        r.View.PointerPenUp();
        r.Up(Src.PenMouse, 10, 10, 2);

        r.Take().ShouldBe([U(1, "10,10"), U(2, "10,10")]);
    }

    [Fact]
    public void AMissingReleaseIsAlwaysClearedByTheNextPress()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Move(Src.PenMouse, 15, 15, Left);
        r.Take();

        r.Down(Src.Mouse, 200, 200);

        r.Take().ShouldBe([U(1, "15,15"), "M 200,200", D(1)]);
    }

    [Fact]
    public void ATouchPressWhileAPenHoldsIsThePalmAndItsMotionAndReleaseAreSilent()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Take();

        r.Down(Src.TouchMouse, 300, 300);
        r.Move(Src.TouchMouse, 301, 301, Left);
        r.Up(Src.TouchMouse, 301, 301);

        r.Take().ShouldBeEmpty();
        r.View.PressOwner.ShouldBe(Src.PenMouse);
        r.Move(Src.PenMouse, 11, 11, Left);
        r.Up(Src.PenMouse, 11, 11);
        r.Take().ShouldBe(["M 11,11", U(1, "11,11")]);
        // The palm's release has been seen: touch hovers again.
        r.Move(Src.TouchMouse, 5, 5);
        r.Take().ShouldBe(["M 5,5"]);
    }

    [Fact]
    public void ASilentTouchSourceHoversAgainOnAMotionWithNoButton()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Down(Src.TouchMouse, 300, 300);
        r.Up(Src.PenMouse, 10, 10);
        r.Take();

        r.Move(Src.TouchMouse, 301, 301, Left);
        r.Take().ShouldBeEmpty();
        r.Move(Src.TouchMouse, 302, 302);
        r.Take().ShouldBe(["M 302,302"]);
    }

    [Fact]
    public void PenUpEndsThePensStrokeAndTheMouseUpThatFollowsIsDropped()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Move(Src.PenMouse, 20, 20, Left);
        r.Move(Src.Mouse, 900, 900);
        r.Take();

        r.View.PointerPenUp();
        r.Up(Src.PenMouse, 900, 900);

        r.Take().ShouldBe([U(1, "20,20")]);
        r.View.PressOwner.ShouldBeNull();
        r.Move(Src.PenMouse, 21, 21);
        r.Take().ShouldBe(["M 21,21"]);
    }

    [Fact]
    public void AMouseIdReleaseDuringAPenStrokeIsDroppedAndTheStrokeEndsAtPenUp()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Move(Src.PenMouse, 20, 20, Left);
        r.Take();

        // WIN_CheckAsyncMouseRelease: a button-up with the mouse's id clears the pen's button inside SDL.
        r.Up(Src.Mouse, 400, 400);
        r.Move(Src.PenMouse, 25, 25, 0); // SDL's pen state says nothing: not trusted for a pen
        r.View.PressOwner.ShouldBe(Src.PenMouse);
        r.View.PointerPenUp();

        r.Take().ShouldBe(["M 25,25", U(1, "25,25")]);
        r.View.PressOwner.ShouldBeNull();
    }

    [Fact]
    public void PenOutOfRangeReleasesEveryButtonThePenHolds()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Down(Src.PenMouse, 10, 10, 3);
        r.Take();

        r.View.PointerPenOut();

        r.Take().ShouldBe([U(1, "10,10"), U(3, "10,10")]);
        r.View.PressOwner.ShouldBeNull();
    }

    [Fact]
    public void PenOutLeavesAMouseDragAlone()
    {
        var r = new Rig();
        r.Down(Src.Mouse, 10, 10);
        r.Take();

        r.View.PointerPenOut();
        r.View.PointerPenUp();

        r.Take().ShouldBeEmpty();
        r.View.PressOwner.ShouldBe(Src.Mouse);
    }

    [Fact]
    public void AMouseMotionWithoutTheHeldButtonReleasesItThenHovers()
    {
        var r = new Rig();
        r.Down(Src.Mouse, 10, 10);
        r.Move(Src.Mouse, 11, 11, Left);
        r.Take();

        r.Move(Src.Mouse, 30, 30, 0);

        r.Take().ShouldBe([U(1, "11,11"), "M 30,30"]);
        r.View.PressOwner.ShouldBeNull();
    }

    [Fact]
    public void AMotionThatKeepsOneOfTwoButtonsReleasesOnlyTheOther()
    {
        var r = new Rig();
        r.Down(Src.TouchMouse, 10, 10);
        r.Down(Src.TouchMouse, 10, 10, 3);
        r.Take();

        r.Move(Src.TouchMouse, 12, 12, Right);

        r.Take().ShouldBe([U(1, "10,10"), "M 12,12"]);
        r.View.PressOwner.ShouldBe(Src.TouchMouse);
    }

    [Fact]
    public void APressOfAButtonAlreadyHeldReleasesItFirst()
    {
        var r = new Rig();
        r.Down(Src.Mouse, 10, 10);
        r.Move(Src.Mouse, 14, 14, Left);
        r.Take();

        r.Down(Src.Mouse, 20, 20);

        r.Take().ShouldBe([U(1, "14,14"), D(1)]);
    }

    [Fact]
    public void AReleaseStampedWithAnotherWindowGoesToTheViewThatHoldsTheSourceAtItsOwnPosition()
    {
        var holder = new Rig();
        var other = new Rig();
        holder.Down(Src.PenMouse, 10, 10);
        holder.Move(Src.PenMouse, 20, 20, 0);
        holder.Take();

        // The choice the loop makes, on the real function: the event names the other window.
        var views = new[] { other.View, holder.View };
        var chosen = SdlEventLoop.ChooseReleaseView(other.View, views, v => v.HoldsFor(Src.PenMouse));
        chosen.ShouldBeSameAs(holder.View);
        SdlEventLoop.ChooseReleaseView(holder.View, views, v => v.HoldsFor(Src.PenMouse)).ShouldBeSameAs(holder.View);
        SdlEventLoop.ChooseReleaseView(other.View, views, v => v.HoldsFor(Src.Mouse)).ShouldBeSameAs(other.View);

        // The coordinates of that event are the other window's: the release goes out where the pen last was.
        holder.Up(Src.PenMouse, 400, 400, 1, foreignWindow: true);
        holder.Take().ShouldBe([U(1, "20,20")]);
        other.Take().ShouldBeEmpty();
    }

    [Fact]
    public void FocusLostLeavesTheOwnersDragAliveWhileItsButtonIsStillDown()
    {
        var r = new Rig();
        r.Down(Src.Mouse, 10, 10);
        r.Take();

        r.View.PointerFocusLost();
        r.Move(Src.Mouse, 11, 11, Left);
        r.Move(Src.PenMouse, 99, 99);
        r.Up(Src.Mouse, 12, 12);

        // The pen's motion was held back after the mouse's last event: the release is at the mouse's own 11,11.
        r.Take().ShouldBe(["M 11,11", U(1, "11,11")]);
    }

    [Fact]
    public void FocusLostThenAnotherSourcesMotionEndsTheHoldAndGoesOut()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Move(Src.PenMouse, 15, 15, Left);
        r.Take();

        r.View.PointerFocusLost();
        r.Move(Src.Mouse, 300, 300);

        r.Take().ShouldBe([U(1, "15,15"), "M 300,300"]);
        r.View.PressOwner.ShouldBeNull();
    }

    [Fact]
    public void FocusLostThenATouchPressAgainstAPenTakesOverInsteadOfBeingThePalm()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Take();

        r.View.PointerFocusLost();
        r.Down(Src.TouchMouse, 70, 70);

        r.Take().ShouldBe([U(1, "10,10"), "M 70,70", D(1)]);
        r.View.PressOwner.ShouldBe(Src.TouchMouse);
    }

    [Fact]
    public void FocusLostThenAPenMotionClearsTheDoubt()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.View.PointerFocusLost();
        r.Move(Src.PenMouse, 11, 11, 0); // any pen motion
        r.Take();

        r.Move(Src.Mouse, 500, 500);

        r.Take().ShouldBeEmpty();
        r.View.PressOwner.ShouldBe(Src.PenMouse);
    }

    [Fact]
    public void ALeaveWithheldByTheHoldGoesOutAfterAMadeUpRelease()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.View.DispatchPointerLeave().ShouldBeFalse();
        r.Take();

        r.View.PointerPenUp();

        r.Take().ShouldBe([U(1, "10,10"), "L"]);
    }

    [Fact]
    public void WhatWasHeldBackIsCountedAndTakenOnce()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Move(Src.Mouse, 1, 1);
        r.Move(Src.Mouse, 2, 2);
        r.Up(Src.Mouse, 2, 2);

        r.View.TakeHeldBack().ShouldBe(3);
        r.View.TakeHeldBack().ShouldBe(0);
    }
}
