using Shouldly;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// <see cref="SdlWindowView.RedrawPending"/> is what an app reads to learn that the frame about to be drawn has a cause it
/// did not raise itself, so it must not narrow that frame's damage to a cause of its own (a clock's tick). The flag behind
/// it was internal: an app could ask for a frame and could not see that one was already owed.
/// </summary>
public class RedrawPendingTests
{
    // The primary constructor stores the window and renderer without touching them, so a view needs no live window here.
    private static SdlWindowView NewView() => new SdlWindowView(null!, null!);

    [Fact]
    public void ANewWindowIsOwedItsFirstFrame() => NewView().RedrawPending.ShouldBeTrue();

    [Fact]
    public void ARequestIsSeenUntilTheLoopDrawsIt()
    {
        var view = NewView();

        // What the loop does as it commits to a frame.
        view.NeedsRedraw = false;
        view.RedrawPending.ShouldBeFalse("a drawn window owes nothing");

        view.RequestRedraw();
        view.RedrawPending.ShouldBeTrue();
    }

    [Fact]
    public void AFrameOwedToAMoveAloneIsKnownAsSuch()
    {
        var view = NewView();
        view.NeedsRedraw = false;

        view.ArmForPointerMove();
        view.RedrawPending.ShouldBeTrue();
        view.RedrawPendingForPointerMoveAlone.ShouldBeTrue();

        // More moves change nothing.
        view.ArmForPointerMove();
        view.RedrawPendingForPointerMoveAlone.ShouldBeTrue();
    }

    // Either order: the frame is owed to more than a move, so it is not one an app may narrow to what the move changed.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnyOtherCauseTakesTheMoveAloneAway(bool moveFirst)
    {
        var view = NewView();
        view.NeedsRedraw = false;

        if (moveFirst)
        {
            view.ArmForPointerMove();
            view.RequestRedraw();
        }
        else
        {
            view.RequestRedraw();
            view.ArmForPointerMove();
        }

        view.RedrawPending.ShouldBeTrue();
        view.RedrawPendingForPointerMoveAlone.ShouldBeFalse();
    }

    // A frame the app's own check asked for, held by pacing past the next check, is still the check's own: the app
    // knows what it asked it for. It used to read as a cause of the loop's, which an app that narrows draws in full.
    [Fact]
    public void AFrameTheCheckAskedForIsKnownAsTheAppsOwn()
    {
        var view = NewView();
        view.NeedsRedraw = false;

        view.ArmForCheck();
        view.RedrawPending.ShouldBeTrue();
        view.RedrawPendingForCheckAndPointerMovesAlone.ShouldBeTrue();
        view.RedrawPendingForPointerMoveAlone.ShouldBeFalse("the check asked, not a move");

        // A move a handler took changes neither answer, in either order.
        view.ArmForPointerMove();
        view.RedrawPendingForCheckAndPointerMovesAlone.ShouldBeTrue();

        view.NeedsRedraw = false;
        view.ArmForPointerMove();
        view.ArmForCheck();
        view.RedrawPendingForCheckAndPointerMovesAlone.ShouldBeTrue();
        view.RedrawPendingForPointerMoveAlone.ShouldBeTrue("a check that agrees to a move's frame leaves it a move's");
    }

    // Anything the loop raises itself is a cause the app cannot name, before or after its own.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACauseOfTheLoopsTakesTheAppsOwnAway(bool checkFirst)
    {
        var view = NewView();
        view.NeedsRedraw = false;

        if (checkFirst)
        {
            view.ArmForCheck();
            view.RequestRedraw();
        }
        else
        {
            view.RequestRedraw();
            view.ArmForCheck();
        }

        view.RedrawPendingForCheckAndPointerMovesAlone.ShouldBeFalse();

        // And a drawn frame starts over.
        view.NeedsRedraw = false;
        view.RedrawPendingForCheckAndPointerMovesAlone.ShouldBeFalse("nothing is owed");
        view.ArmForCheck();
        view.RedrawPendingForCheckAndPointerMovesAlone.ShouldBeTrue();
    }

    [Fact]
    public void ANewWindowsFirstFrameIsNotTheAppsOwn() => NewView().RedrawPendingForCheckAndPointerMovesAlone.ShouldBeFalse();

    [Fact]
    public void ADrawnFrameStartsOver()
    {
        var view = NewView();
        view.NeedsRedraw = false;
        view.ArmForPointerMove();

        view.NeedsRedraw = false;
        view.RedrawPendingForPointerMoveAlone.ShouldBeFalse();
        view.RedrawPending.ShouldBeFalse();
    }

    private static SdlWindowView CaretFrame()
    {
        var view = NewView();
        view.NeedsRedraw = false;
        view.ArmForCaret();
        return view;
    }

    private static void ShouldBeACaretFrame(SdlWindowView view)
    {
        view.RedrawPendingForCaret.ShouldBeTrue();
        view.RedrawPendingForCheckPointerMovesAndCaretAlone.ShouldBeTrue();
        view.RedrawPendingForCheckAndPointerMovesAlone.ShouldBeFalse();
        view.RedrawPendingForPointerMoveAlone.ShouldBeFalse();
    }

    [Fact]
    public void ACaretFrameIsACauseOfItsOwn() => ShouldBeACaretFrame(CaretFrame());

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ACheckOrAMoveBesideACaretFrameChangesNothing(bool caretFirst)
    {
        var view = NewView();
        view.NeedsRedraw = false;

        if (caretFirst)
        {
            view.ArmForCaret();
            view.ArmForCheck();
            view.ArmForPointerMove();
        }
        else
        {
            view.ArmForPointerMove();
            view.ArmForCheck();
            view.ArmForCaret();
        }

        ShouldBeACaretFrame(view);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ARequestBesideACaretFrameMakesItMoreThanTheChecksAndTheCaret(bool caretFirst)
    {
        var view = NewView();
        view.NeedsRedraw = false;

        if (caretFirst)
        {
            view.ArmForCaret();
            view.RequestRedraw();
        }
        else
        {
            view.RequestRedraw();
            view.ArmForCaret();
        }

        view.RedrawPendingForCheckPointerMovesAndCaretAlone.ShouldBeFalse();
        view.RedrawPendingForCheckAndPointerMovesAlone.ShouldBeFalse();
    }

    [Fact]
    public void ADrawnFrameForgetsTheCaret()
    {
        var view = CaretFrame();

        view.NeedsRedraw = false;
        view.RedrawPendingForCaret.ShouldBeFalse();
        view.RedrawPending.ShouldBeFalse();

        view.ArmForCheck();
        view.RedrawPendingForCaret.ShouldBeFalse();
        view.RedrawPendingForCheckAndPointerMovesAlone.ShouldBeTrue();
    }

    [Fact]
    public void ANewWindowsFirstFrameIsNotACaretFrame() => NewView().RedrawPendingForCaret.ShouldBeFalse();

    [Fact]
    public void AFrameArmedForAnotherCauseGetsTheCaretCauseWhenThePhaseMovedBeforeCommit()
    {
        var ui = new DIR.Lib.WindowUiSettings();
        ui.Focus.Focus(new DIR.Lib.TextInputState());
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var view = NewView();
        view.Ui = ui;
        view.PaintedCaretPhase = CaretBlinkPacing.PhaseAt(clock);
        view.NeedsRedraw = false;
        view.ArmForCheck();
        view.CheckedThisPass = true;
        view.RedrawPendingForCaret.ShouldBeFalse();

        clock.Advance(System.TimeSpan.FromMilliseconds(DIR.Lib.CaretBlink.PhaseMilliseconds));
        var phase = view.SettleCaretAtCommit(clock, 0, null);

        phase.ShouldBe(CaretBlinkPacing.PhaseAt(clock));
        view.RedrawPendingForCaret.ShouldBeTrue();
        view.CheckedThisPass.ShouldBeFalse("the host's check is asked again so it sees the caret");
    }

    [Fact]
    public void AnUnchangedPhaseOrNoFieldLeavesTheFrameAndTheCheckAlone()
    {
        var ui = new DIR.Lib.WindowUiSettings();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var view = NewView();
        view.NeedsRedraw = false;
        view.ArmForCheck();
        view.CheckedThisPass = true;

        view.SettleCaretAtCommit(clock, 0, null).ShouldBe(CaretBlinkPacing.NeverPainted, "no Ui");
        view.Ui = ui;
        view.SettleCaretAtCommit(clock, 0, null);
        view.RedrawPendingForCaret.ShouldBeFalse("no field has the keyboard");

        ui.Focus.Focus(new DIR.Lib.TextInputState());
        view.PaintedCaretPhase = CaretBlinkPacing.PhaseAt(clock);
        view.SettleCaretAtCommit(clock, 0, null);
        view.RedrawPendingForCaret.ShouldBeFalse();
        view.CheckedThisPass.ShouldBeTrue();
    }
}
