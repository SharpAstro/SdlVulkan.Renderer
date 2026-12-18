using System;
using System.Collections.Generic;
using DIR.Lib;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// The frame schedule on a fake clock and a fake processor-time reading: no SDL, no window, no device, no waiting.
/// Ported in part from tianwen's GuiFrameReasonsTests and GuiFrameSchedulerTests (#2130, #2187, #2188).
/// </summary>
public class FrameScheduleTests
{
    private static readonly RectF32 Crosshair = new(10f, 20f, 30f, 40f);
    private static readonly RectF32 Clock = new(500f, 0f, 100f, 20f);

    // The fake clock and the processor time a test advances by hand.
    private sealed class Rig
    {
        public FakeTimeProvider Time { get; } = new();
        public TimeSpan Cpu { get; set; } = TimeSpan.FromSeconds(10);
        public FrameSchedule Schedule { get; }

        public Rig()
        {
            Schedule = new FrameSchedule(Time, () => Cpu);
        }

        // A schedule whose first (full) frame was begun, so the next frame has a previous one to keep.
        public static Rig Drawn()
        {
            var rig = new Rig();
            rig.Schedule.BeginFrame().Count.ShouldBe(0);
            return rig;
        }

        // Begins a full frame that costs `cost` of processor, lets its window run out and reads it.
        public void DrawFullCosting(TimeSpan cost)
        {
            Schedule.Full();
            Schedule.BeginFrame().Count.ShouldBe(0);
            Cpu += cost;
            Time.Advance(FrameSchedule.CostWindow);
            Schedule.IsFrameOwed();
        }

        // Steps the clock by 50 ms until a frame is owed; returns how long after `from` that was. Bounded by `limit`.
        public TimeSpan OwedAfter(TimeSpan limit)
        {
            var from = Time.GetTimestamp();
            var step = TimeSpan.FromMilliseconds(50);
            for (var waited = TimeSpan.Zero; waited <= limit; waited += step)
            {
                if (Schedule.IsFrameOwed())
                {
                    return Time.GetElapsedTime(from);
                }

                Time.Advance(step);
            }

            throw new TimeoutException("no frame fell due within " + limit);
        }
    }

    [Fact]
    public void TheFirstFrameIsFull()
    {
        var rig = new Rig();
        rig.Schedule.IsFrameOwed().ShouldBeTrue("a new window owes its first frame");
        rig.Schedule.Narrow(Crosshair);
        rig.Schedule.BeginFrame().Count.ShouldBe(0, "a new window has no previous frame to keep");
        rig.Schedule.FrameIsNarrow.ShouldBeFalse();
    }

    [Fact]
    public void AStatedRectangleNarrowsTheFrameToIt()
    {
        var rig = Rig.Drawn();
        rig.Schedule.IsFrameOwed().ShouldBeFalse();
        rig.Schedule.Narrow(Crosshair);
        rig.Schedule.IsFrameOwed().ShouldBeTrue();

        var rects = rig.Schedule.BeginFrame();

        rects.ShouldBe([Crosshair]);
        rig.Schedule.FrameIsNarrow.ShouldBeTrue();
        rig.Schedule.FrameIsTickAlone.ShouldBeFalse();
    }

    [Fact]
    public void SeveralStatedRectanglesAreAllDeclared()
    {
        var rig = Rig.Drawn();
        var other = new RectF32(1f, 2f, 3f, 4f);
        rig.Schedule.Narrow(Crosshair);
        rig.Schedule.Narrow(other);
        rig.Schedule.BeginFrame().ShouldBe([Crosshair, other]);
    }

    [Fact]
    public void AnEmptyRectangleIsNoChange()
    {
        var rig = Rig.Drawn();
        rig.Schedule.Narrow(new RectF32(5f, 5f, 0f, 10f));
        rig.Schedule.Narrow(new RectF32(5f, 5f, 10f, 0f));
        rig.Schedule.IsFrameOwed().ShouldBeFalse("a change of nothing owes nothing");
        rig.Schedule.Counts.AskedNarrow.ShouldBe(0);
    }

    // The order must not matter: a change may be noticed before another or after it, across several checks while a
    // frame is held back (paced, minimised).
    [Theory]
    [InlineData(true, "full")]
    [InlineData(false, "full")]
    [InlineData(true, "moving")]
    [InlineData(false, "moving")]
    public void ARectangleBesideAnUnstatedCauseIsFull(bool rectangleFirst, string other)
    {
        var rig = Rig.Drawn();
        void Unstated()
        {
            if (other == "full") { rig.Schedule.Full(); } else { rig.Schedule.Moving(); }
        }

        if (rectangleFirst)
        {
            rig.Schedule.Narrow(Crosshair);
            Unstated();
        }
        else
        {
            Unstated();
            rig.Schedule.Narrow(Crosshair);
        }

        rig.Schedule.BeginFrame().Count.ShouldBe(0);
        rig.Schedule.FrameIsNarrow.ShouldBeFalse();
    }

    [Fact]
    public void ARectangleBesideATickWithNoRectangleKnownIsFull()
    {
        var rig = Rig.Drawn();
        rig.Schedule.DeclareTick();
        rig.Schedule.Narrow(Crosshair);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        rig.Schedule.IsFrameOwed().ShouldBeTrue();

        rig.Schedule.BeginFrame(tickRect: null).Count.ShouldBe(0, "the tick fell due and nobody knows where it is drawn");
        rig.Schedule.FrameIsNarrow.ShouldBeFalse();
    }

    [Fact]
    public void AFrameWithNoStatedCauseIsFull()
    {
        var rig = Rig.Drawn();
        rig.Schedule.BeginFrame().Count.ShouldBe(0, "a frame nobody described is not one to take chances with");
    }

    [Fact]
    public void TheVerdictIsTakenOnce()
    {
        var rig = Rig.Drawn();
        rig.Schedule.Full();
        rig.Schedule.BeginFrame().Count.ShouldBe(0);

        // The next frame starts over: the full repaint it was owed has been drawn.
        rig.Schedule.Narrow(Crosshair);
        rig.Schedule.BeginFrame().ShouldBe([Crosshair]);
        rig.Schedule.IsFrameOwed().ShouldBeFalse("the rectangle was that frame's, not the next one's");
    }

    [Fact]
    public void AShuttingDownWindowDrawsFull()
    {
        var rig = Rig.Drawn();
        rig.Schedule.Narrow(Crosshair);
        rig.Schedule.BeginFrame(shuttingDown: true).Count.ShouldBe(0);
    }

    [Fact]
    public void ATickAloneNarrowsToItsRectangleAndReadsAsTickAlone()
    {
        var rig = Rig.Drawn();
        rig.Schedule.DeclareTick();
        rig.Schedule.IsFrameOwed().ShouldBeFalse();
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        rig.Schedule.IsFrameOwed().ShouldBeTrue();

        rig.Schedule.BeginFrame(tickRect: Clock).ShouldBe([Clock]);

        rig.Schedule.FrameIsNarrow.ShouldBeTrue();
        rig.Schedule.FrameIsTickAlone.ShouldBeTrue();
        rig.Schedule.IsFrameOwed().ShouldBeFalse();
    }

    [Fact]
    public void ATickBesideARectangleIsNarrowButNotTickAlone()
    {
        var rig = Rig.Drawn();
        rig.Schedule.DeclareTick();
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        rig.Schedule.Narrow(Crosshair);

        rig.Schedule.BeginFrame(tickRect: Clock).ShouldBe([Clock, Crosshair], ignoreOrder: true);

        rig.Schedule.FrameIsNarrow.ShouldBeTrue();
        rig.Schedule.FrameIsTickAlone.ShouldBeFalse();
    }

    [Fact]
    public void ATickPeriodOtherThanASecondIsHonoured()
    {
        var rig = Rig.Drawn();
        rig.Schedule.DeclareTick(TimeSpan.FromSeconds(5));
        rig.Schedule.TickPeriod.ShouldBe(TimeSpan.FromSeconds(5));
        rig.Time.Advance(TimeSpan.FromSeconds(4));
        rig.Schedule.IsFrameOwed().ShouldBeFalse();
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        rig.Schedule.IsFrameOwed().ShouldBeTrue();
    }

    [Fact]
    public void ANarrowedFrameCarriesAPaddedCaret()
    {
        var rig = Rig.Drawn();
        rig.Schedule.Narrow(Crosshair);
        var caret = new RectF32(100f, 50f, 2f, 16f);

        var rects = rig.Schedule.BeginFrame(caret: caret);

        rects.Count.ShouldBe(2);
        rects[1].ShouldBe(new RectF32(99f, 49f, 4f, 18f));
    }

    [Fact]
    public void ACaretMakesATickFrameNarrowButNotTickAlone()
    {
        var rig = Rig.Drawn();
        rig.Schedule.DeclareTick();
        rig.Time.Advance(TimeSpan.FromSeconds(1));

        rig.Schedule.BeginFrame(tickRect: Clock, caret: new RectF32(100f, 50f, 2f, 16f)).Count.ShouldBe(2);

        rig.Schedule.FrameIsNarrow.ShouldBeTrue();
        rig.Schedule.FrameIsTickAlone.ShouldBeFalse();
    }

    [Fact]
    public void AFullFrameIgnoresTheCaret()
    {
        var rig = Rig.Drawn();
        rig.Schedule.Full();
        rig.Schedule.BeginFrame(caret: new RectF32(100f, 50f, 2f, 16f)).Count.ShouldBe(0);
    }

    // The time-driven cases: a full frame at the declared interval, stretched by what full frames cost.

    [Fact]
    public void AnIntervalIsDrawnWhenItRunsOut()
    {
        var rig = Rig.Drawn();
        rig.Schedule.TimeDrivenInterval = TimeSpan.FromMilliseconds(500);

        rig.OwedAfter(TimeSpan.FromSeconds(5)).ShouldBe(TimeSpan.FromMilliseconds(500));
        rig.Schedule.BeginFrame(tickRect: Clock).Count.ShouldBe(0, "time-driven content is a full frame");
        rig.Schedule.Counts.TimeDrivenFrames.ShouldBe(1);
    }

    [Fact]
    public void NoIntervalNoDueTimeOwesNothingBySimplyWaiting()
    {
        var rig = Rig.Drawn();
        rig.Time.Advance(TimeSpan.FromHours(1));
        rig.Schedule.IsFrameOwed().ShouldBeFalse();
    }

    [Theory]
    [InlineData(100, 1, 2.0)]
    [InlineData(5, 1, 1.0)]
    [InlineData(0, 1, 1.0)]
    [InlineData(1000, 1, 10.0)]
    [InlineData(100, 30, 30.0)]
    [InlineData(100, 20, 20.0)]
    public void AnIntervalIsStretchedUntilFullFramesTakeNoMoreThanTheShare(int costMs, int intervalSeconds, double drawnEverySeconds)
    {
        var rig = Rig.Drawn();
        rig.Schedule.TimeDrivenInterval = TimeSpan.FromSeconds(intervalSeconds);
        rig.DrawFullCosting(TimeSpan.FromMilliseconds(costMs));

        // The cost window ran out inside the interval: the time that passed counts toward it.
        var drawn = rig.OwedAfter(TimeSpan.FromSeconds(60)) + FrameSchedule.CostWindow;

        drawn.TotalSeconds.ShouldBe(drawnEverySeconds, 0.06);
    }

    [Fact]
    public void ATimeDrivenFrameIsNeverSlowedForCostBeyondTheCeiling()
    {
        var rig = Rig.Drawn();
        rig.Schedule.TimeDrivenInterval = TimeSpan.FromSeconds(1);
        rig.DrawFullCosting(TimeSpan.FromSeconds(5));

        rig.Schedule.PacedForCost(TimeSpan.FromSeconds(1)).ShouldBe(FrameSchedule.SlowestForCost);
    }

    [Fact]
    public void AZeroReadingStretchesNothing()
    {
        var rig = Rig.Drawn();
        rig.DrawFullCosting(TimeSpan.Zero);
        rig.Schedule.FullFrameCost.ShouldBe(TimeSpan.Zero);
        rig.Schedule.PacedForCost(TimeSpan.FromSeconds(1)).ShouldBe(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void AHostWithNoProcessorTimeStretchesNothingAndWaitsForNoReading()
    {
        var rig = Rig.Drawn();
        rig.Cpu = TimeSpan.Zero;
        rig.Schedule.Full();
        rig.Schedule.BeginFrame();
        rig.Schedule.NextTimedNeed().ShouldBeNull("no cost reading is awaited when the host cannot say what the process used");
    }

    [Fact]
    public void ADueTimeEachSecondAtHundredMillisecondsIsDrawnEveryTwoSeconds()
    {
        var rig = Rig.Drawn();
        rig.DrawFullCosting(TimeSpan.FromMilliseconds(100));
        rig.Schedule.SetTimeDrivenDueIn(TimeSpan.FromSeconds(1));
        var asked = rig.Time.GetTimestamp();

        rig.OwedAfter(TimeSpan.FromSeconds(10));
        var drawn = rig.Time.GetElapsedTime(asked) + FrameSchedule.CostWindow;

        drawn.TotalSeconds.ShouldBe(2.0, 0.06);
    }

    [Fact]
    public void ADueTimeIsDrawnWhenItFallsDueAndThenSpent()
    {
        var rig = Rig.Drawn();
        rig.Schedule.SetTimeDrivenDueIn(TimeSpan.FromSeconds(1));
        rig.Time.Advance(TimeSpan.FromMilliseconds(900));
        rig.Schedule.IsFrameOwed().ShouldBeFalse();
        rig.Time.Advance(TimeSpan.FromMilliseconds(100));
        rig.Schedule.IsFrameOwed().ShouldBeTrue();

        rig.Schedule.BeginFrame().Count.ShouldBe(0);

        rig.Schedule.TimeDrivenDue.ShouldBeNull();
        rig.Time.Advance(TimeSpan.FromSeconds(30));
        rig.Schedule.IsFrameOwed().ShouldBeFalse("the due time was drawn once");
    }

    [Fact]
    public void AChangeMidIntervalIsDrawnAtOnce()
    {
        var rig = Rig.Drawn();
        rig.Schedule.TimeDrivenInterval = TimeSpan.FromSeconds(1);
        rig.DrawFullCosting(TimeSpan.FromMilliseconds(100));
        rig.Schedule.IsFrameOwed().ShouldBeFalse();

        rig.Schedule.Full();

        rig.Schedule.IsFrameOwed().ShouldBeTrue("a change is never held back by the pace");
    }

    [Fact]
    public void TheTickIsNeverHeldBack()
    {
        var rig = Rig.Drawn();
        rig.Schedule.DeclareTick();
        rig.Schedule.TimeDrivenInterval = TimeSpan.FromSeconds(1);
        rig.DrawFullCosting(TimeSpan.FromMilliseconds(500));
        var sinceFrame = FrameSchedule.CostWindow;
        rig.Time.Advance(TimeSpan.FromSeconds(1) - sinceFrame);

        rig.Schedule.IsFrameOwed().ShouldBeTrue();
        rig.Schedule.BeginFrame(tickRect: Clock).ShouldBe([Clock], "the interval is stretched to 10 s, the tick is not");
        rig.Schedule.FrameIsTickAlone.ShouldBeTrue();
    }

    [Fact]
    public void AnIntervalOfASecondIsDrawnOnTheTicksFrame()
    {
        var rig = Rig.Drawn();
        rig.Schedule.DeclareTick();
        rig.Schedule.TimeDrivenInterval = TimeSpan.FromSeconds(1);
        rig.Time.Advance(TimeSpan.FromSeconds(1));

        rig.Schedule.IsFrameOwed().ShouldBeTrue();
        rig.Schedule.BeginFrame(tickRect: Clock).Count.ShouldBe(0, "the time-driven content rides the tick as one full frame");
        rig.Schedule.Counts.TimeDrivenFrames.ShouldBe(1);
        rig.Schedule.Counts.AskedTick.ShouldBe(1);
    }

    [Fact]
    public void AnIntervalOfAMinuteLetsTheTickNarrow()
    {
        var rig = Rig.Drawn();
        rig.Schedule.DeclareTick();
        rig.Schedule.TimeDrivenInterval = TimeSpan.FromMinutes(1);
        rig.Time.Advance(TimeSpan.FromSeconds(1));

        rig.Schedule.BeginFrame(tickRect: Clock).ShouldBe([Clock]);
    }

    [Fact]
    public void ANarrowedFrameInsideTheWindowDropsTheReading()
    {
        var rig = Rig.Drawn();
        rig.Schedule.Full();
        rig.Schedule.BeginFrame();
        rig.Time.Advance(TimeSpan.FromMilliseconds(100));
        rig.Schedule.Narrow(Crosshair);
        rig.Schedule.BeginFrame().Count.ShouldBe(1);
        rig.Cpu += TimeSpan.FromMilliseconds(100);
        rig.Time.Advance(TimeSpan.FromMilliseconds(300));
        rig.Schedule.IsFrameOwed();

        rig.Schedule.FullFrameCost.ShouldBe(TimeSpan.Zero, "the narrowed frame's cost must not be counted into a full frame's");
    }

    [Fact]
    public void ALowerReadingReplacesTheFigureAndAHigherOneMovesItAQuarterOfTheWay()
    {
        var rig = Rig.Drawn();
        rig.DrawFullCosting(TimeSpan.FromMilliseconds(100));
        rig.Schedule.FullFrameCost.TotalMilliseconds.ShouldBe(100.0, 0.01);

        rig.DrawFullCosting(TimeSpan.FromMilliseconds(200));
        rig.Schedule.FullFrameCost.TotalMilliseconds.ShouldBe(125.0, 0.01);

        rig.DrawFullCosting(TimeSpan.FromMilliseconds(40));
        rig.Schedule.FullFrameCost.TotalMilliseconds.ShouldBe(40.0, 0.01);
    }

    // NextTimedNeed and the counts.

    [Fact]
    public void NextTimedNeedIsNullWhenTheClockOwesNothing()
    {
        var rig = Rig.Drawn();
        rig.Cpu = TimeSpan.Zero;
        rig.Schedule.Full();
        rig.Schedule.BeginFrame();
        rig.Schedule.NextTimedNeed().ShouldBeNull();
    }

    [Fact]
    public void NextTimedNeedIsZeroWhenAFrameIsOwed()
    {
        var rig = new Rig();
        rig.Schedule.NextTimedNeed().ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public void NextTimedNeedIsTheTimeToTheTick()
    {
        var rig = Rig.Drawn();
        rig.Cpu = TimeSpan.Zero;
        rig.Schedule.Full();
        rig.Schedule.BeginFrame();
        rig.Schedule.DeclareTick();
        rig.Time.Advance(TimeSpan.FromMilliseconds(300));

        rig.Schedule.NextTimedNeed().ShouldBe(TimeSpan.FromMilliseconds(700));
    }

    [Fact]
    public void NextTimedNeedCountsAnIntervalFasterThanTheTickButNotOneTheTickCovers()
    {
        var rig = Rig.Drawn();
        rig.Cpu = TimeSpan.Zero;
        rig.Schedule.Full();
        rig.Schedule.BeginFrame();
        rig.Schedule.DeclareTick();
        rig.Schedule.TimeDrivenInterval = TimeSpan.FromMilliseconds(400);
        rig.Schedule.NextTimedNeed().ShouldBe(TimeSpan.FromMilliseconds(400));

        rig.Schedule.TimeDrivenInterval = TimeSpan.FromSeconds(30);
        rig.Schedule.NextTimedNeed().ShouldBe(TimeSpan.FromSeconds(1), "the tick is the nearer, and carries the slow interval");
    }

    [Fact]
    public void NextTimedNeedWithNoTickIsTheIntervalOrTheDueTime()
    {
        var rig = Rig.Drawn();
        rig.Cpu = TimeSpan.Zero;
        rig.Schedule.Full();
        rig.Schedule.BeginFrame();
        rig.Schedule.TimeDrivenInterval = TimeSpan.FromSeconds(30);
        rig.Schedule.NextTimedNeed().ShouldBe(TimeSpan.FromSeconds(30));

        rig.Schedule.SetTimeDrivenDueIn(TimeSpan.FromSeconds(2));
        rig.Schedule.NextTimedNeed().ShouldBe(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void NextTimedNeedWaitsForTheCostWindowOfAFullFrame()
    {
        var rig = Rig.Drawn();
        rig.Time.Advance(TimeSpan.FromMilliseconds(100));

        rig.Schedule.NextTimedNeed().ShouldBe(TimeSpan.FromMilliseconds(150));
    }

    [Fact]
    public void NextTimedNeedFollowsTheStretchedInterval()
    {
        var rig = Rig.Drawn();
        rig.Schedule.TimeDrivenInterval = TimeSpan.FromSeconds(1);
        rig.DrawFullCosting(TimeSpan.FromMilliseconds(100));

        // Stretched to 2 s, 250 ms of which have passed.
        rig.Schedule.NextTimedNeed().ShouldBe(TimeSpan.FromMilliseconds(1750));
    }

    [Fact]
    public void CountsAnswerAsStatedAndTakeResetsThem()
    {
        var rig = Rig.Drawn();
        rig.Schedule.Full();
        rig.Schedule.Moving();
        rig.Schedule.BeginFrame();
        rig.Schedule.Narrow(new RectF32(0f, 0f, 10f, 10f));
        rig.Schedule.Narrow(new RectF32(0f, 0f, 5f, 4f));
        rig.Schedule.BeginFrame();
        rig.Schedule.TimeDrivenInterval = TimeSpan.FromSeconds(1);
        rig.Time.Advance(TimeSpan.FromSeconds(1));
        rig.Schedule.IsFrameOwed().ShouldBeTrue();
        rig.Schedule.BeginFrame();

        var counts = rig.Schedule.TakeCounts();

        counts.FullFrames.ShouldBe(3, "the first, the one that followed Full, and the time-driven one");
        counts.NarrowedFrames.ShouldBe(1);
        counts.NarrowedAreaPixels.ShouldBe(120.0);
        counts.TimeDrivenFrames.ShouldBe(1);
        counts.TimeDrivenIntervalUsed.ShouldBe(TimeSpan.FromSeconds(1));
        counts.AskedFull.ShouldBe(1);
        counts.AskedMoving.ShouldBe(1);
        counts.AskedNarrow.ShouldBe(2);
        counts.AskedTimeDriven.ShouldBe(1);

        var again = rig.Schedule.TakeCounts();
        again.FullFrames.ShouldBe(0);
        again.NarrowedFrames.ShouldBe(0);
        again.AskedFull.ShouldBe(0);
        again.TimeDrivenIntervalUsed.ShouldBe(TimeSpan.FromSeconds(1), "a state, kept across a take");
    }

    [Fact]
    public void CountsCarryTheMeasuredCostAndTheStretchedInterval()
    {
        var rig = Rig.Drawn();
        rig.Schedule.TimeDrivenInterval = TimeSpan.FromSeconds(1);
        rig.DrawFullCosting(TimeSpan.FromMilliseconds(100));
        rig.OwedAfter(TimeSpan.FromSeconds(10));
        rig.Schedule.BeginFrame();

        var counts = rig.Schedule.TakeCounts();

        counts.FullFrameCost.TotalMilliseconds.ShouldBe(100.0, 0.01);
        counts.TimeDrivenIntervalUsed.ShouldBe(TimeSpan.FromSeconds(2));
    }

    // Declaring the answer to a renderer: every full frame is marked full, a narrowed one adds its rectangles.

    [Fact]
    public void ANarrowedAnswerIsDeclaredRectangleByRectangle()
    {
        var added = new List<(float, float, float, float)>();
        var markedFull = 0;

        FrameSchedule.Declare([Crosshair, Clock], (x, y, w, h) => added.Add((x, y, w, h)), () => markedFull++);

        added.ShouldBe([(10f, 20f, 30f, 40f), (500f, 0f, 100f, 20f)]);
        markedFull.ShouldBe(0);
    }

    [Fact]
    public void AFullAnswerIsMarkedFull()
    {
        var added = 0;
        var markedFull = 0;

        FrameSchedule.Declare([], (_, _, _, _) => added++, () => markedFull++);

        added.ShouldBe(0);
        markedFull.ShouldBe(1);
    }
}
