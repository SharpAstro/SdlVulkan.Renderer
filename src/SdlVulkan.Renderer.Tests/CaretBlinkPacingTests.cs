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

    private static void FocusField(WindowUiSettings ui) => ui.Focus.Focus(new TextInputState());

    [Fact]
    public void ACaretRestsDrawnOnceNoInputCameForItsTimeoutAndOwesNoMoreFrames()
    {
        // A field that keeps the keyboard in an idle window asked for two full frames a second for good; after RestsAfter it rests.
        var (ui, clock) = FocusedAtBoundary();
        var input = clock.GetTimestamp();
        var painted = CaretBlinkPacing.Step(ui, clock, input);

        clock.Advance(CaretBlinkPacing.DefaultRestsAfter - TimeSpan.FromMilliseconds(1));
        CaretBlinkPacing.Resting(clock, input).ShouldBeFalse();
        // The wait before the next change never runs past the moment it comes to rest.
        CaretBlinkPacing.MillisecondsToNextChange(clock, input).ShouldBeLessThanOrEqualTo(1);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        CaretBlinkPacing.Resting(clock, input).ShouldBeTrue();
        // At most one frame draws it at rest, and it rests drawn.
        if (CaretBlinkPacing.FrameOwed(ui, painted, clock, input))
        {
            painted = CaretBlinkPacing.Step(ui, clock, input);
        }
        painted.ShouldBe(CaretBlinkPacing.RestingPhase);
        CaretBlink.IsVisible(ui.CaretPhase).ShouldBeTrue();
        for (var i = 0; i < 20; i++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds));
            CaretBlinkPacing.FrameOwed(ui, painted, clock, input).ShouldBeFalse();
        }

        // Input wakes it: it blinks again from there.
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
        var painted = CaretBlinkPacing.Step(ui, clock, input);

        // Blinking and owing nothing yet: the wait is capped at the next change, never above the loop's base.
        clock.Advance(TimeSpan.FromMilliseconds(100));
        CaretBlinkPacing.Decide(ui, painted, clock, input, null, 1000).ShouldBe((false, 16));

        // At a phase change: a frame is owed.
        clock.Advance(TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds));
        CaretBlinkPacing.Decide(ui, painted, clock, input, null, 1000).Owed.ShouldBeTrue();

        // At rest and drawn: nothing owed, and the wait untouched.
        clock.Advance(CaretBlinkPacing.DefaultRestsAfter);
        painted = CaretBlinkPacing.Step(ui, clock, input);
        CaretBlinkPacing.Decide(ui, painted, clock, input, null, 1000).ShouldBe((false, 1000));

        // No field with the keyboard: nothing at all.
        CaretBlinkPacing.Decide(new WindowUiSettings(), painted, clock, input, null, 1000).ShouldBe((false, 1000));
    }

    [Fact]
    public void AnInfiniteRestTimeKeepsTheCaretBlinkingAsBefore()
    {
        var (ui, clock) = FocusedAtBoundary();
        var input = clock.GetTimestamp();
        var painted = CaretBlinkPacing.Step(ui, clock, input, System.Threading.Timeout.InfiniteTimeSpan);
        clock.Advance(CaretBlinkPacing.DefaultRestsAfter * 10 + TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds));

        CaretBlinkPacing.Resting(clock, input, System.Threading.Timeout.InfiniteTimeSpan).ShouldBeFalse();
        CaretBlinkPacing.FrameOwed(ui, painted, clock, input, System.Threading.Timeout.InfiniteTimeSpan).ShouldBeTrue();
    }

    [Fact]
    public void WithNoInputKnownACaretNeverRests()
    {
        var (ui, clock) = FocusedAtBoundary();
        var painted = CaretBlinkPacing.Step(ui, clock);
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
        painted = CaretBlinkPacing.Step(ui, clock);

        clock.Advance(TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds - 1));
        CaretBlinkPacing.FrameOwed(ui, painted, clock).ShouldBeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        CaretBlinkPacing.FrameOwed(ui, painted, clock).ShouldBeTrue();
        painted = CaretBlinkPacing.Step(ui, clock);

        clock.Advance(TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds - 1));
        CaretBlinkPacing.FrameOwed(ui, painted, clock).ShouldBeFalse();
        clock.Advance(TimeSpan.FromMilliseconds(1));
        CaretBlinkPacing.FrameOwed(ui, painted, clock).ShouldBeTrue();
    }

    [Fact]
    public void PhaseSetOnTheSettingsBlinksOnThenOff()
    {
        var (ui, clock) = FocusedAtBoundary();
        var first = CaretBlinkPacing.Step(ui, clock);
        ui.CaretPhase.ShouldBe(first);
        var visible = CaretBlink.IsVisible(ui.CaretPhase);
        clock.Advance(TimeSpan.FromMilliseconds(CaretBlink.PhaseMilliseconds));
        CaretBlinkPacing.Step(ui, clock);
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
}
