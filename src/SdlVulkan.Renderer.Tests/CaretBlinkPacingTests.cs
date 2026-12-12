using System;
using DIR.Lib;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

/// <summary>The caret blink's frame rule on a fake clock: no SDL, no GPU, no waiting.</summary>
public class CaretBlinkPacingTests
{
    private static (WindowUiSettings ui, FakeTimeProvider clock) FocusedAtBoundary()
    {
        var ui = new WindowUiSettings();
        ui.Focus.Current.ShouldBeNull();
        FocusField(ui);
        var clock = new FakeTimeProvider();
        // Advance by the time to the next change: that lands exactly on a phase boundary, so offsets below are whole phases.
        clock.Advance(TimeSpan.FromMilliseconds(CaretBlinkPacing.MillisecondsToNextChange(clock)));
        return (ui, clock);
    }

    // What the loop does per frame, from the pure pieces: read the phase once and set it.
    private static long Step(WindowUiSettings ui, TimeProvider clock, long lastInput = 0, TimeSpan? restsAfter = null)
    {
        var phase = CaretBlinkPacing.PhaseAt(clock, lastInput, restsAfter);
        CaretBlinkPacing.Apply(ui, phase);
        return phase;
    }

    private static void FocusField(WindowUiSettings ui) => ui.Focus.Focus(new TextInputState());

    [Fact]
    public void ACaretRestsDrawnOnceNoInputCameForItsTimeoutAndOwesNoMoreFrames()
    {
        // A field that keeps the keyboard in an idle window asked for two full frames a second for good; after RestsAfter it rests.
        var (ui, clock) = FocusedAtBoundary();
        var input = clock.GetTimestamp();
        var painted = Step(ui, clock, input);

        clock.Advance(CaretBlinkPacing.DefaultRestsAfter - TimeSpan.FromMilliseconds(1));
        CaretBlinkPacing.Resting(clock, input).ShouldBeFalse();
        // The wait before the next change never runs past the moment it comes to rest.
        CaretBlinkPacing.MillisecondsToNextChange(clock, input).ShouldBeLessThanOrEqualTo(1);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        CaretBlinkPacing.Resting(clock, input).ShouldBeTrue();
        // At most one frame draws it at rest, and it rests drawn.
        if (CaretBlinkPacing.FrameOwed(ui, painted, clock, input))
        {
            painted = Step(ui, clock, input);
        }
        painted.ShouldBe(CaretBlinkPacing.RestingPhase);
        CaretBlink.IsVisible(ui.CaretPhase).ShouldBeTrue();
        for (var i = 0; i < 20; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds));
            CaretBlinkPacing.FrameOwed(ui, painted, clock, input).ShouldBeFalse();
        }

        // Input wakes it: it blinks again (on the clock's own phase, not anchored to the input).
        var typed = clock.GetTimestamp();
        CaretBlinkPacing.Resting(clock, typed).ShouldBeFalse();
        CaretBlinkPacing.FrameOwed(ui, painted, clock, typed).ShouldBeTrue();
    }

    [Fact]
    public void TheLoopsDecisionCapsTheWaitWhileItBlinksAndLeavesItAloneAtRestOrUnfocused()
    {
        // The part of the loop that takes the 16 ms wake away: a resting caret leaves the loop's wait as it was.
        var (ui, clock) = FocusedAtBoundary();
        var input = clock.GetTimestamp();
        var painted = Step(ui, clock, input);

        // Blinking and owing nothing yet: the wait is capped at the next change, never above the loop's base.
        clock.Advance(TimeSpan.FromMilliseconds(100));
        CaretBlinkPacing.Decide(ui, painted, clock, input, null, 1000).ShouldBe((false, 16));

        // At a phase change: a frame is owed.
        clock.Advance(TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds));
        CaretBlinkPacing.Decide(ui, painted, clock, input, null, 1000).Owed.ShouldBeTrue();

        // The cap of the wait ending at the moment of rest: 5 ms before it, with the paint current, Decide waits 5 ms.
        {
            var (ui2, clock2) = FocusedAtBoundary();
            var input2 = clock2.GetTimestamp();
            clock2.Advance(CaretBlinkPacing.DefaultRestsAfter - TimeSpan.FromMilliseconds(5));
            var painted2 = Step(ui2, clock2, input2);
            CaretBlinkPacing.Decide(ui2, painted2, clock2, input2, null, 1000).ShouldBe((false, 5));
        }

        // At rest and drawn: nothing owed, and the wait untouched.
        clock.Advance(CaretBlinkPacing.DefaultRestsAfter);
        painted = Step(ui, clock, input);
        CaretBlinkPacing.Decide(ui, painted, clock, input, null, 1000).ShouldBe((false, 1000));

        // No field with the keyboard: nothing at all.
        CaretBlinkPacing.Decide(new WindowUiSettings(), painted, clock, input, null, 1000).ShouldBe((false, 1000));
    }

    [Fact]
    public void AnInfiniteRestTimeKeepsTheCaretBlinkingAsBefore()
    {
        var (ui, clock) = FocusedAtBoundary();
        var input = clock.GetTimestamp();
        var painted = Step(ui, clock, input, System.Threading.Timeout.InfiniteTimeSpan);
        clock.Advance(CaretBlinkPacing.DefaultRestsAfter * 10 + TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds));

        CaretBlinkPacing.Resting(clock, input, System.Threading.Timeout.InfiniteTimeSpan).ShouldBeFalse();
        CaretBlinkPacing.FrameOwed(ui, painted, clock, input, System.Threading.Timeout.InfiniteTimeSpan).ShouldBeTrue();
    }

    [Fact]
    public void WithNoInputKnownACaretNeverRests()
    {
        var (ui, clock) = FocusedAtBoundary();
        var painted = Step(ui, clock);
        clock.Advance(CaretBlinkPacing.DefaultRestsAfter + TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds));
        CaretBlinkPacing.Resting(clock, 0).ShouldBeFalse();
        CaretBlinkPacing.FrameOwed(ui, painted, clock).ShouldBeTrue();
    }

    [Fact]
    public void FocusedFieldOwesAFrameAtEachBoundaryAndNotBetween()
    {
        var (ui, clock) = FocusedAtBoundary();
        long painted = CaretBlinkPacing.NeverPainted;
        CaretBlinkPacing.FrameOwed(ui, painted, clock).ShouldBeTrue();
        painted = Step(ui, clock);

        clock.Advance(TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds - 1));
        CaretBlinkPacing.FrameOwed(ui, painted, clock).ShouldBeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        CaretBlinkPacing.FrameOwed(ui, painted, clock).ShouldBeTrue();
        painted = Step(ui, clock);

        clock.Advance(TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds - 1));
        CaretBlinkPacing.FrameOwed(ui, painted, clock).ShouldBeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        CaretBlinkPacing.FrameOwed(ui, painted, clock).ShouldBeTrue();
    }

    [Fact]
    public void PhaseSetOnTheSettingsBlinksOnThenOff()
    {
        var (ui, clock) = FocusedAtBoundary();
        var first = Step(ui, clock);
        ui.CaretPhase.ShouldBe(first);
        var visible = CaretBlink.IsVisible(ui.CaretPhase);
        clock.Advance(TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds));
        Step(ui, clock);
        CaretBlink.IsVisible(ui.CaretPhase).ShouldBe(!visible);
    }

    [Fact]
    public void WaitIsTheTimeToTheNextChange()
    {
        var (_, clock) = FocusedAtBoundary();
        CaretBlinkPacing.MillisecondsToNextChange(clock).ShouldBe(CaretBlink.PhaseMilliseconds);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        CaretBlinkPacing.MillisecondsToNextChange(clock).ShouldBe(CaretBlink.PhaseMilliseconds - 100);
        clock.Advance(TimeSpan.FromMilliseconds(429));
        CaretBlinkPacing.MillisecondsToNextChange(clock).ShouldBe(1);
    }

    [Fact]
    public void NoFocusedFieldOrNoUiNeverOwesAFrame()
    {
        var clock = new FakeTimeProvider();
        var ui = new WindowUiSettings();
        for (var i = 0; i < 5; i++)
        {
            CaretBlinkPacing.HasFocusedField(ui).ShouldBeFalse();
            CaretBlinkPacing.FrameOwed(ui, CaretBlinkPacing.NeverPainted, clock).ShouldBeFalse();
            CaretBlinkPacing.FrameOwed(null, CaretBlinkPacing.NeverPainted, clock).ShouldBeFalse();
            clock.Advance(TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds));
        }
    }

    /// <summary>A clock whose timestamp moves on every read, to hold that a decision reads it once.</summary>
    private sealed class TickingClock(long start, long stepTicks) : TimeProvider
    {
        private long _now = start;
        public int Reads;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() { Reads++; var t = _now; _now += stepTicks; return t; }
    }

    [Fact]
    public void DecideReadsTheClockOnceSoTheMomentOfRestCannotStraddleItsParts()
    {
        var ui = new WindowUiSettings();
        FocusField(ui);
        const long start = 1_000_000;
        var clock = new TickingClock(start, 1);
        // 1 ms short of rest at the first reading, the paint current: one reading says "not owed, wait 1 ms". A decision that
        // read again would see the rest on a later reading, and answer (false, 1000): no cap, no frame to draw the caret on.
        var input = start - 4999;
        var painted = CaretBlink.PhaseAt(start, clock.TimestampFrequency);
        CaretBlinkPacing.Decide(ui, painted, clock, input, null, 1000).ShouldBe((false, 1));
        clock.Reads.ShouldBe(1);
    }

    [Fact]
    public void APhaseChangeAfterDecideIsOwedAtCommitWithTheNewPhase()
    {
        var (ui, clock) = FocusedAtBoundary();
        var painted = CaretBlinkPacing.PhaseAt(clock);
        CaretBlinkPacing.Decide(ui, painted, clock, 0, null, 100).Owed.ShouldBeFalse();
        // The wait before the commit crosses a phase change.
        clock.Advance(TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds));
        var (phase, owed) = CaretBlinkPacing.AtCommit(ui, painted, clock);
        owed.ShouldBeTrue();
        phase.ShouldBe(CaretBlinkPacing.PhaseAt(clock));
        phase.ShouldNotBe(painted);
    }

    [Fact]
    public void ComingToRestAfterDecideIsOwedAtCommitWithTheRestingPhase()
    {
        var (ui, clock) = FocusedAtBoundary();
        var input = clock.GetTimestamp();
        clock.Advance(CaretBlinkPacing.DefaultRestsAfter - TimeSpan.FromMilliseconds(1));
        var painted = CaretBlinkPacing.PhaseAt(clock, input);
        painted.ShouldNotBe(CaretBlinkPacing.RestingPhase);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        CaretBlinkPacing.AtCommit(ui, painted, clock, input).ShouldBe((CaretBlinkPacing.RestingPhase, true));
    }

    [Fact]
    public void AWindowWithNoFocusedFieldOwesNothingAtCommitButStillGetsThePhase()
    {
        var ui = new WindowUiSettings();
        var clock = new FakeTimeProvider();
        clock.Advance(TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds * 3));
        var (phase, owed) = CaretBlinkPacing.AtCommit(ui, CaretBlinkPacing.NeverPainted, clock);
        owed.ShouldBeFalse();
        phase.ShouldBe(CaretBlinkPacing.PhaseAt(clock));
        CaretBlinkPacing.AtCommit(null, CaretBlinkPacing.NeverPainted, clock).Owed.ShouldBeFalse();
    }

    [Fact]
    public void AtCommitReadsTheClockOnceAndApplyGivesTheSettingsThatPhase()
    {
        var ui = new WindowUiSettings();
        FocusField(ui);
        var clock = new TickingClock(1_000_000, 7);
        var (phase, _) = CaretBlinkPacing.AtCommit(ui, CaretBlinkPacing.NeverPainted, clock);
        clock.Reads.ShouldBe(1);
        CaretBlinkPacing.Apply(ui, phase);
        clock.Reads.ShouldBe(1);
        ui.CaretPhase.ShouldBe(phase);
    }

    [Fact]
    public void AnUnchangedPhaseIsNotOwedAtCommit()
    {
        var (ui, clock) = FocusedAtBoundary();
        var painted = CaretBlinkPacing.PhaseAt(clock);
        CaretBlinkPacing.AtCommit(ui, painted, clock).Owed.ShouldBeFalse();
    }
}
