using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using DIR.Lib;
using Shouldly;
using Xunit;
using Src = SdlVulkan.Renderer.InputTrace.Source;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// <see cref="SdlWindowView.CurrentPointerSource"/> (issue #238) on a view with no window and no device, through the entry
/// points <see cref="SdlEventLoop"/> calls. Every handler records the source it reads as "kind source": D a press, M a move,
/// U a release, L a leave, W a wheel. The legacy callbacks and OnPointerInput each record into their own list, so a source
/// wrong in one of the four shows.
/// </summary>
public class PointerSourceTests
{
    private const uint Left = 1;

    private sealed class Rig
    {
        internal readonly List<string> Seen = [];
        internal readonly List<string> Legacy = [];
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
                    InputEvent.MouseMove => $"M {Name()}",
                    InputEvent.MouseDown => $"D {Name()}",
                    InputEvent.MouseUp => $"U {Name()}",
                    InputEvent.PointerLeft => $"L {Name()}",
                    InputEvent.Scroll => $"W {Name()}",
                    _ => evt.GetType().Name,
                });
                return true;
            };
            View.OnMouseDown = (_, _, _, _, _) => { Legacy.Add($"D {Name()}"); return true; };
            View.OnMouseMove = (_, _) => { Legacy.Add($"M {Name()}"); return true; };
            View.OnMouseUp = _ => Legacy.Add($"U {Name()}");
            View.OnMouseWheel = (_, _, _) => { Legacy.Add($"W {Name()}"); return true; };
        }

        private string Name() => View.CurrentPointerSource?.ToString() ?? "null";

        internal void Down(Src s, float x, float y, byte b = 1) => View.PointerDown(s, b, x, y, 1, InputModifier.None);

        internal void Up(Src s, float x, float y, byte b = 1, bool foreignWindow = false) => View.PointerUp(s, b, x, y, foreignWindow);

        internal void Move(Src s, float x, float y, uint buttons = 0) => View.PointerMotion(s, x, y, buttons, InputModifier.None);

        internal List<string> Take()
        {
            // The legacy callbacks must read the same source as OnPointerInput for the same events.
            Legacy.ShouldBe(Seen.Where(e => e[0] != 'L').ToList());
            var l = Seen.ToList();
            Seen.Clear();
            Legacy.Clear();
            return l;
        }
    }

    [Fact]
    public void NullOutsideADispatch()
    {
        var r = new Rig();
        r.View.CurrentPointerSource.ShouldBeNull();
        r.Down(Src.Mouse, 1, 1);
        r.View.CurrentPointerSource.ShouldBeNull();
    }

    [Theory]
    [InlineData((int)Src.Mouse, "Mouse")]
    [InlineData((int)Src.TouchMouse, "Touch")]
    [InlineData((int)Src.PenMouse, "Pen")]
    public void PressDragAndReleaseReadTheirOwnSource(int source, string name)
    {
        var s = (Src)source;
        var r = new Rig();
        r.Move(s, 5, 5);
        r.Down(s, 5, 5);
        r.Move(s, 9, 9, Left);
        r.Up(s, 9, 9);
        r.Take().ShouldBe([$"M {name}", $"D {name}", $"M {name}", $"U {name}"]);
        r.View.CurrentPointerSource.ShouldBeNull();
    }

    [Fact]
    public void ATakeoverEndsTheOldOwnersButtonAsTheOldOwnerAndMovesAndPressesAsTheNewSource()
    {
        var r = new Rig();
        r.Down(Src.Mouse, 1, 1);
        r.Take();
        r.Down(Src.PenMouse, 20, 20);
        r.Take().ShouldBe(["U Mouse", "M Pen", "D Pen"]);
    }

    [Fact]
    public void ADroppedPalmDispatchesNothingAndThePensNextPointStillReadsPen()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Take();
        r.Down(Src.TouchMouse, 50, 50);
        r.Take().ShouldBeEmpty();
        r.Move(Src.PenMouse, 12, 12);
        r.Take().ShouldBe(["M Pen"]);
    }

    [Fact]
    public void APenUpReleaseIsThePens()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Take();
        r.View.PointerPenUp();
        r.Take().ShouldBe(["U Pen"]);
        r.Up(Src.PenMouse, 10, 10); // the mouse-up that follows is dropped
        r.Take().ShouldBeEmpty();
    }

    [Fact]
    public void APenLeavingRangeReleasesAsThePen()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 10, 10);
        r.Take();
        r.View.PointerPenOut();
        r.Take().ShouldBe(["U Pen"]);
    }

    [Theory]
    [InlineData((int)Src.Mouse, "Mouse")]
    [InlineData((int)Src.TouchMouse, "Touch")]
    public void ALostReleaseIsReleasedAsItsOwnerThenTheMotionHovers(int source, string name)
    {
        var s = (Src)source;
        var r = new Rig();
        r.Down(s, 1, 1);
        r.Take();
        r.Move(s, 4, 4, 0);
        r.Take().ShouldBe([$"U {name}", $"M {name}"]);
    }

    [Fact]
    public void ARepeatedPressReleasesTheFirstAsTheOwnerThenPresses()
    {
        var r = new Rig();
        r.Down(Src.Mouse, 1, 1);
        r.Take();
        r.Down(Src.Mouse, 2, 2);
        r.Take().ShouldBe(["U Mouse", "D Mouse"]);
    }

    [Fact]
    public void FocusLostThenAnotherSourceEndsTheHoldAsTheOldOwnerAndMovesAsTheNew()
    {
        var r = new Rig();
        r.Down(Src.Mouse, 1, 1);
        r.Take();
        r.View.PointerFocusLost();
        r.Move(Src.TouchMouse, 30, 30, Left);
        r.Take().ShouldBe(["U Mouse", "M Touch"]);
    }

    [Fact]
    public void AReleaseStampedWithAnotherWindowIsTheOwners()
    {
        var r = new Rig();
        r.Down(Src.PenMouse, 5, 5);
        r.Take();
        r.Up(Src.PenMouse, 700, 700, foreignWindow: true);
        r.Take().ShouldBe(["U Pen"]);
    }

    [Fact]
    public void AHeldBackLeaveFlushedByTheReleaseReadsNull()
    {
        var r = new Rig();
        r.Down(Src.Mouse, 1, 1);
        r.Take();
        r.View.DispatchPointerLeave().ShouldBeFalse();
        r.Up(Src.Mouse, 1, 1);
        r.Seen.ShouldBe(["U Mouse", "L null"]);
        r.Seen.Clear();
        r.Legacy.Clear();
    }

    [Fact]
    public void AWheelReadsTheSourceItWasGivenAndMouseByDefault()
    {
        var r = new Rig();
        r.View.DispatchPointerWheel(1, 0, 0, InputModifier.None);
        r.Take().ShouldBe(["W Mouse"]);
        r.View.DispatchPointerWheel(1, 0, 0, InputModifier.None, PointerSource.Touch);
        r.Take().ShouldBe(["W Touch"]);
        r.View.CurrentPointerSource.ShouldBeNull();
    }

    [Fact]
    public void AThrowingHandlerLeavesThePropertyNull()
    {
        var r = new Rig();
        r.View.OnPointerInput = _ => throw new InvalidOperationException("boom");
        Should.Throw<InvalidOperationException>(() => r.Down(Src.PenMouse, 1, 1));
        r.View.CurrentPointerSource.ShouldBeNull();
    }

    [Fact]
    public void TheMappingCoversEverySource()
    {
        PointerSourceMap.From(Src.Mouse).ShouldBe(PointerSource.Mouse);
        PointerSourceMap.From(Src.TouchMouse).ShouldBe(PointerSource.Touch);
        PointerSourceMap.From(Src.PenMouse).ShouldBe(PointerSource.Pen);
        PointerSourceMap.From(Src.Finger).ShouldBeNull();
    }
}
