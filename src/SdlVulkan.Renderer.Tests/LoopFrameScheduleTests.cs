using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using DIR.Lib;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;
using Src = SdlVulkan.Renderer.InputTrace.Source;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// The loop's frame-schedule rules (<see cref="LoopFrameSchedule"/>) on a fake clock and a fake processor-time reading: which
/// cause each arming is, when the loop owns a window's damage, the caret's padding and the idle-wait fold. Then the same
/// rules through <see cref="SdlWindowView"/>'s own arming (a view with no window and no renderer, as the pointer tests build
/// it), committed as the loop commits (<see cref="SdlWindowView.CommitFrame"/>), so a wiring call dropped from the view fails
/// here. No window, no device, no waiting.
/// </summary>
public class LoopFrameScheduleTests
{
    private static RectInt Box(int lowerRightX, int lowerRightY, int upperLeftX, int upperLeftY) =>
        new(new PointInt(lowerRightX, lowerRightY), new PointInt(upperLeftX, upperLeftY));

    private static readonly RectF32 Crosshair = new(10f, 20f, 30f, 40f);
    private static readonly RectF32 Clock = new(500f, 0f, 100f, 20f);

    private sealed class Rig
    {
        public FakeTimeProvider Time { get; } = new();
        public TimeSpan Cpu { get; set; } = TimeSpan.FromSeconds(10);
        public LoopFrameSchedule Frames { get; }

        public Rig() => Frames = new LoopFrameSchedule(Time, () => Cpu);

        // A host that has stated a rectangle once and whose first owned frame (drawn full) is behind it.
        public static Rig Owned()
        {
            var rig = new Rig();
            rig.Frames.StateRectangle(Crosshair);
            rig.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
            return rig;
        }

        public (LoopFrameSchedule.DamageAction Action, RectF32[] Rectangles) Commit(RectF32? tick = null)
        {
            var action = Frames.Commit(tick, shuttingDown: false, out var rectangles);
            return (action, [.. rectangles]);
        }
    }

    [Fact]
    public void ARectangleNarrowsTheFrameToIt()
    {
        var rig = Rig.Owned();

        rig.Frames.StateRectangle(Crosshair);
        var (action, rectangles) = rig.Commit();

        action.ShouldBe(LoopFrameSchedule.DamageAction.Narrow);
        rectangles.ShouldBe([Crosshair]);
    }

    [Fact]
    public void TheRectanglesOfEveryCauseAreInTheFrame()
    {
        var rig = Rig.Owned();

        rig.Frames.StateRectangle(Crosshair);
        rig.Frames.StateRectangle(Clock);
        var (action, rectangles) = rig.Commit();

        action.ShouldBe(LoopFrameSchedule.DamageAction.Narrow);
        rectangles.ShouldBe([Crosshair, Clock], ignoreOrder: true);
    }

    [Fact]
    public void AnEmptyRectangleSaysNothingSoTheFrameIsFull()
    {
        var rig = Rig.Owned();

        rig.Frames.StateRectangle(new RectF32(5f, 5f, 0f, 10f));

        rig.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
    }

    // RequestRedraw(), a check that answered true, a key, a press, an expose, a resize, a restore, a pen seen, a vertex ring
    // overflow and a dropped frame are all the NeedsRedraw setter or ArmForCheck, which tell the schedule ArmFull.
    [Fact]
    public void ACauseThatCannotSayWhatItChangedMakesTheFrameFull()
    {
        var rig = Rig.Owned();

        rig.Frames.StateRectangle(Crosshair);
        rig.Frames.ArmFull();
        var (action, rectangles) = rig.Commit();

        action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
        rectangles.ShouldBeEmpty();
    }

    [Fact]
    public void MotionMakesTheFrameFull()
    {
        var rig = Rig.Owned();

        rig.Frames.StateRectangle(Crosshair);
        rig.Frames.ArmMoving();

        rig.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
        rig.Frames.Schedule.Counts.AskedMoving.ShouldBe(1);
    }

    [Fact]
    public void TheFirstFrameIsFull()
    {
        var rig = new Rig();
        rig.Frames.StateRectangle(Crosshair);

        var (action, rectangles) = rig.Commit();

        action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
        rectangles.ShouldBeEmpty();
    }

    [Fact]
    public void ThePointerMoveIsNarrowedOnlyWhenItsHandlerStatedItsRectangle()
    {
        var rig = Rig.Owned();

        rig.Frames.BeginPointerMove();
        rig.Frames.StateRectangle(Crosshair);
        rig.Frames.EndPointerMove(consumed: true);
        var stated = rig.Commit();

        rig.Frames.BeginPointerMove();
        rig.Frames.EndPointerMove(consumed: true);
        var unstated = rig.Commit();

        stated.Action.ShouldBe(LoopFrameSchedule.DamageAction.Narrow);
        stated.Rectangles.ShouldBe([Crosshair]);
        unstated.Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
    }

    [Fact]
    public void AMoveNoHandlerTookTellsNothing()
    {
        var rig = Rig.Owned();

        rig.Frames.BeginPointerMove();
        rig.Frames.EndPointerMove(consumed: false);

        rig.Frames.Schedule.IsFrameOwed().ShouldBeFalse();
    }

    [Fact]
    public void ARectangleStatedInOneMoveDoesNotNarrowTheNextOnesUnstatedMove()
    {
        var rig = Rig.Owned();

        rig.Frames.BeginPointerMove();
        rig.Frames.StateRectangle(Crosshair);
        rig.Frames.EndPointerMove(consumed: true);
        rig.Frames.BeginPointerMove();
        rig.Frames.EndPointerMove(consumed: true);

        rig.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
    }

    [Fact]
    public void ARectangleStatedOutsideAMoveDoesNotNarrowAMoveWhoseHandlerStatedNone()
    {
        // A check, or a move no handler took, stated a rectangle; then a move a handler took and stated nothing. The
        // rectangle is not the move's (the debug inspector's move used to be narrowed to it).
        var rig = Rig.Owned();

        rig.Frames.StateRectangle(Crosshair);
        rig.Frames.BeginPointerMove();
        rig.Frames.EndPointerMove(consumed: true);

        rig.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
    }

    [Fact]
    public void ACaretFrameCarriesTheCaretRectanglePaddedAPixel()
    {
        var rig = Rig.Owned();

        rig.Frames.ArmCaret(Box(30, 14, 20, 10));
        var (action, rectangles) = rig.Commit();

        action.ShouldBe(LoopFrameSchedule.DamageAction.Narrow);
        rectangles.ShouldBe([new RectF32(19f, 9f, 12f, 6f)]);
    }

    [Fact]
    public void ACaretFrameAlongsideACauseCarriesBoth()
    {
        var rig = Rig.Owned();

        rig.Frames.StateRectangle(Crosshair);
        rig.Frames.ArmCaret(Box(30, 14, 20, 10));
        var (_, rectangles) = rig.Commit();

        rectangles.ShouldBe([Crosshair, new RectF32(19f, 9f, 12f, 6f)], ignoreOrder: true);
    }

    [Fact]
    public void ACaretWithNoRectangleIsFull()
    {
        var empty = Rig.Owned();
        empty.Frames.ArmCaret(Box(20, 10, 20, 10));
        var absent = Rig.Owned();
        absent.Frames.ArmCaret(null);

        empty.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
        absent.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
    }

    [Fact]
    public void TheCaretPaddingIsAPixelEachSide()
    {
        LoopFrameSchedule.PaddedCaret(Box(30, 14, 20, 10)).ShouldBe(new RectF32(19f, 9f, 12f, 6f));
        LoopFrameSchedule.PaddedCaret(Box(20, 10, 30, 14)).ShouldBe(new RectF32(19f, 9f, 12f, 6f));
        LoopFrameSchedule.PaddedCaret(null).ShouldBeNull();
    }

    [Fact]
    public void TheFirstFrameTheLoopOwnsIsFullAndEveryFullFrameAfterIsMarkedFull()
    {
        var rig = new Rig();
        rig.Frames.Commit(null, false, out _).ShouldBe(LoopFrameSchedule.DamageAction.None);

        // The frames before it were not marked: the first owned frame is full though its cause stated a rectangle.
        rig.Frames.StateRectangle(Crosshair);
        var first = rig.Commit();
        rig.Frames.ArmFull();
        var full = rig.Commit();
        rig.Frames.StateRectangle(Crosshair);
        var narrow = rig.Commit();

        first.Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
        full.Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
        narrow.Action.ShouldBe(LoopFrameSchedule.DamageAction.Narrow);
    }

    [Fact]
    public void AViewNothingEverStatedARectangleOnGetsNoDamageCall()
    {
        var rig = new Rig();

        var actions = new List<LoopFrameSchedule.DamageAction>();
        actions.Add(rig.Commit().Action);
        rig.Frames.ArmFull();
        actions.Add(rig.Commit().Action);
        rig.Frames.ArmCaret(Box(30, 14, 20, 10));
        actions.Add(rig.Commit().Action);
        rig.Frames.ArmMoving();
        actions.Add(rig.Commit().Action);

        actions.ShouldAllBe(a => a == LoopFrameSchedule.DamageAction.None);
        rig.Frames.Owned.ShouldBeFalse();
    }

    [Fact]
    public void ACaretAloneDoesNotMakeTheLoopOwnTheWindow()
    {
        var rig = new Rig();

        rig.Frames.ArmCaret(Box(30, 14, 20, 10));
        rig.Commit();

        rig.Frames.Owned.ShouldBeFalse();
    }

    [Fact]
    public void ATickFrameIsNarrowedToItsRectangleAndIsTickAlone()
    {
        var rig = Rig.Owned();
        rig.Frames.DeclareTick(TimeSpan.FromSeconds(1));

        rig.Time.Advance(TimeSpan.FromSeconds(1));
        rig.Frames.IsFrameOwedByClock().ShouldBeTrue();
        var (action, rectangles) = rig.Commit(Clock);

        action.ShouldBe(LoopFrameSchedule.DamageAction.Narrow);
        rectangles.ShouldBe([Clock]);
        rig.Frames.Schedule.FrameIsTickAlone.ShouldBeTrue();
    }

    [Fact]
    public void ATickWithNoKnownRectangleIsFull()
    {
        var rig = Rig.Owned();
        rig.Frames.DeclareTick(TimeSpan.FromSeconds(1));

        rig.Time.Advance(TimeSpan.FromSeconds(1));
        rig.Frames.IsFrameOwedByClock().ShouldBeTrue();

        rig.Commit(null).Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
    }

    [Fact]
    public void ADeclaredTimeDrivenIntervalIsArmedWhenDue()
    {
        var rig = Rig.Owned();
        rig.Frames.Schedule.TimeDrivenInterval = TimeSpan.FromSeconds(2);

        rig.Time.Advance(TimeSpan.FromMilliseconds(1999));
        rig.Frames.IsFrameOwedByClock().ShouldBeFalse();
        rig.Time.Advance(TimeSpan.FromMilliseconds(1));
        rig.Frames.IsFrameOwedByClock().ShouldBeTrue();

        rig.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
        rig.Frames.Schedule.Counts.TimeDrivenFrames.ShouldBe(1);
    }

    [Fact]
    public void ADeclaredTimeDrivenIntervalIsStretchedForCost()
    {
        var rig = Rig.Owned();
        rig.Frames.Schedule.TimeDrivenInterval = TimeSpan.FromSeconds(1);

        // A full frame that cost half a second of processor: 5 percent of a core is a frame every ten seconds.
        rig.Frames.Schedule.Full();
        rig.Commit();
        rig.Cpu += TimeSpan.FromMilliseconds(500);
        rig.Time.Advance(FrameSchedule.CostWindow);
        rig.Frames.IsFrameOwedByClock().ShouldBeFalse();

        rig.Time.Advance(TimeSpan.FromSeconds(5));
        rig.Frames.IsFrameOwedByClock().ShouldBeFalse();
        rig.Time.Advance(TimeSpan.FromSeconds(5));
        rig.Frames.IsFrameOwedByClock().ShouldBeTrue();
    }

    [Fact]
    public void TheIdleWaitIsCutToTheSchedulesNextTimedNeed()
    {
        var rig = Rig.Owned();
        rig.Frames.Schedule.TimeDrivenInterval = TimeSpan.FromSeconds(1);
        rig.Time.Advance(FrameSchedule.CostWindow);
        rig.Frames.IsFrameOwedByClock().ShouldBeFalse();

        // 750 ms to the interval: a longer wait is cut to it, a shorter one is left.
        rig.Frames.FoldIdleWait(1000).ShouldBe(750);
        rig.Frames.FoldIdleWait(16).ShouldBe(16);
    }

    [Fact]
    public void AWaitNeverCollapsesToZeroWhenAFrameIsDueNow()
    {
        var rig = Rig.Owned();
        rig.Frames.Schedule.TimeDrivenInterval = TimeSpan.FromSeconds(1);
        rig.Time.Advance(TimeSpan.FromSeconds(1));

        rig.Frames.FoldIdleWait(1000).ShouldBe(1);
    }

    [Fact]
    public void AViewThatDeclaredNothingWaitsAsBefore()
    {
        var rig = Rig.Owned();
        rig.Time.Advance(FrameSchedule.CostWindow);

        rig.Frames.HasTimedWork.ShouldBeFalse();
        rig.Frames.IsFrameOwedByClock().ShouldBeFalse();
        rig.Frames.FoldIdleWait(1000).ShouldBe(1000);
        rig.Frames.FoldIdleWait(16).ShouldBe(16);
    }

    [Fact]
    public void FramesAreCountedFromWhatTheRendererDid()
    {
        var rig = Rig.Owned();

        rig.Frames.NoteDrawn(partial: true);
        rig.Frames.NoteDrawn(partial: true);
        rig.Frames.NoteDrawn(partial: false);
        var counts = rig.Frames.TakeCounts();

        counts.NarrowedFrames.ShouldBe(2);
        counts.FullFrames.ShouldBe(1);
        rig.Frames.TakeCounts().NarrowedFrames.ShouldBe(0);
    }
    // The same rules through the view's own arming, committed as the loop commits.

    private sealed class ViewRig
    {
        public SdlWindowView View { get; } = new(
            (SdlVulkanWindow)RuntimeHelpers.GetUninitializedObject(typeof(SdlVulkanWindow)),
            (VkRenderer)RuntimeHelpers.GetUninitializedObject(typeof(VkRenderer)));

        // Whether the move handler states its rectangle (RequestRedraw(RectF32)) as it takes a move.
        public bool HandlerStates { get; set; }

        public ViewRig()
        {
            View.OnPointerInput = evt =>
            {
                if (evt is InputEvent.MouseMove && HandlerStates)
                {
                    View.RequestRedraw(Crosshair);
                }

                return true;
            };
        }

        // A host that has stated a rectangle once and whose first owned frame (drawn full) is behind it.
        public static ViewRig Owned()
        {
            var rig = new ViewRig();
            rig.View.RequestRedraw(Crosshair);
            rig.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
            return rig;
        }

        // As the loop commits: the frame owed is taken, then the schedule answers.
        public (LoopFrameSchedule.DamageAction Action, RectF32[] Rectangles) Commit()
        {
            View.NeedsRedraw = false;
            var action = View.CommitFrame(shuttingDown: false, out var rectangles);
            return (action, [.. rectangles]);
        }
    }

    [Fact]
    public void View_AStatedRectangleNarrowsTheFrame()
    {
        var rig = ViewRig.Owned();

        rig.View.RequestRedraw(Crosshair);
        rig.View.NeedsRedraw.ShouldBeTrue("a stated rectangle arms the frame");
        var (action, rectangles) = rig.Commit();

        action.ShouldBe(LoopFrameSchedule.DamageAction.Narrow);
        rectangles.ShouldBe([Crosshair]);
    }

    [Fact]
    public void View_RequestRedrawAfterAStatedRectangleIsFull()
    {
        var rig = ViewRig.Owned();

        rig.View.RequestRedraw(Crosshair);
        rig.View.RequestRedraw();

        rig.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
    }

    [Fact]
    public void View_RequestRedrawIsTakenOnceByTheFrameItArms()
    {
        // The full request is a flag the commit takes, so a request from another thread never writes the schedule: it is
        // the frame's that takes it, and the next frame is its own again.
        var rig = ViewRig.Owned();

        rig.View.RequestRedraw();
        var requested = rig.Commit();
        rig.View.RequestRedraw(Crosshair);
        var after = rig.Commit();

        requested.Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
        after.Action.ShouldBe(LoopFrameSchedule.DamageAction.Narrow);
        after.Rectangles.ShouldBe([Crosshair]);
    }

    [Fact]
    public void View_ACheckThatAnsweredTrueAfterAStatedRectangleIsFull()
    {
        var rig = ViewRig.Owned();

        rig.View.RequestRedraw(Crosshair);
        rig.View.ArmForCheck();

        rig.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
    }

    [Fact]
    public void View_AnArmingOfTheLoopsOwnAfterAStatedRectangleIsFull()
    {
        // A key the host took, an expose, a resize, a restore: the loop arms them through the NeedsRedraw setter.
        var rig = ViewRig.Owned();

        rig.View.RequestRedraw(Crosshair);
        rig.View.NeedsRedraw = true;

        rig.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
    }

    [Fact]
    public void View_APressAfterAStatedRectangleIsFull()
    {
        var rig = ViewRig.Owned();

        rig.View.RequestRedraw(Crosshair);
        rig.View.PointerDown(Src.Mouse, 1, 50f, 50f, 1, InputModifier.None);

        rig.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
    }

    [Fact]
    public void View_AMoveWhoseHandlerStatedItsRectangleIsNarrowed()
    {
        var rig = ViewRig.Owned();
        rig.HandlerStates = true;

        rig.View.PointerMotion(Src.Mouse, 50f, 50f, 0, InputModifier.None);
        rig.View.NeedsRedraw.ShouldBeTrue("the handler took the move");
        var (action, rectangles) = rig.Commit();

        action.ShouldBe(LoopFrameSchedule.DamageAction.Narrow);
        rectangles.ShouldBe([Crosshair]);
    }

    [Fact]
    public void View_AMoveWhoseHandlerStatedNothingIsFull()
    {
        var rig = ViewRig.Owned();
        rig.HandlerStates = false;

        rig.View.PointerMotion(Src.Mouse, 50f, 50f, 0, InputModifier.None);

        rig.View.NeedsRedraw.ShouldBeTrue("the handler took the move");
        rig.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
    }

    [Fact]
    public void View_ARectangleStatedBeforeAMoveDoesNotNarrowAMoveWhoseHandlerStatedNothing()
    {
        var rig = ViewRig.Owned();
        rig.HandlerStates = false;

        rig.View.RequestRedraw(Crosshair);
        rig.View.PointerMotion(Src.Mouse, 50f, 50f, 0, InputModifier.None);

        rig.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
    }

    [Fact]
    public void View_ACaretFrameIsNarrowedToTheFieldsCaretPaddedAPixel()
    {
        var rig = ViewRig.Owned();
        rig.View.Ui = new WindowUiSettings { CaretRect = Box(30, 14, 20, 10) };

        rig.View.ArmForCaret();
        var (action, rectangles) = rig.Commit();

        action.ShouldBe(LoopFrameSchedule.DamageAction.Narrow);
        rectangles.ShouldBe([new RectF32(19f, 9f, 12f, 6f)]);
    }

    [Fact]
    public void View_MotionIsFull()
    {
        var rig = ViewRig.Owned();

        rig.View.RequestRedraw(Crosshair);
        rig.View.ArmForMotion();

        rig.Commit().Action.ShouldBe(LoopFrameSchedule.DamageAction.Full);
    }
}
