using System;
using DIR.Lib;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

/// <summary>The motion clock's frame rule on a fake clock: no SDL, no GPU, no waiting.</summary>
public class MotionPacingTests
{
    [Fact]
    public void Step_sets_the_clock_and_advances_with_it()
    {
        var ui = new WindowUiSettings();
        var clock = new FakeTimeProvider();
        var first = MotionPacing.Step(ui, clock);
        ui.MotionMilliseconds.ShouldBe(first);
        clock.Advance(TimeSpan.FromMilliseconds(250));
        MotionPacing.Step(ui, clock).ShouldBe(first + 250);
        ui.MotionMilliseconds.ShouldBe(first + 250);
    }

    [Fact]
    public void Frame_is_owed_after_moving_and_not_after_a_cycle_that_did_not_note_it()
    {
        var ui = new WindowUiSettings();
        MotionPacing.FrameOwed(ui).ShouldBeFalse();
        ui.NoteMoving();
        MotionPacing.FrameOwed(ui).ShouldBeTrue();
        // A new paint cycle of the same widget clears it; a paint that does not note motion leaves it clear.
        var widget = new object();
        ui.NoteFrameBegin(widget);
        ui.NoteFrameBegin(widget);
        MotionPacing.FrameOwed(ui).ShouldBeFalse();
    }

    [Fact]
    public void No_frame_is_owed_without_a_ui() => MotionPacing.FrameOwed(null).ShouldBeFalse();
}
