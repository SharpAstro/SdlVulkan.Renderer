using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using DIR.Lib;
using Shouldly;
using Xunit;
using Src = SdlVulkan.Renderer.InputTrace.Source;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// The finger rules (issue #236, the last point): a pen is not a finger, and a palm resting beside a drawing pen neither
/// drops the stroke nor pinches. Run on a view with no window and no device, through the entry points
/// <see cref="SdlEventLoop"/> calls. What the host saw is recorded as short strings: "P scale" a pinch, "E" a pinch end,
/// "D b" a press, "U b" a release, "M x,y" a move; the finger count a handler read is in <c>Counts</c>.
/// </summary>
public class ActiveFingerTests
{
    private const ulong Screen = 7;

    private sealed class Rig
    {
        internal readonly List<string> Seen = [];
        internal readonly List<int> Counts = [];
        internal readonly SdlWindowView View;

        internal Rig()
        {
            View = new SdlWindowView(
                (SdlVulkanWindow)RuntimeHelpers.GetUninitializedObject(typeof(SdlVulkanWindow)),
                (VkRenderer)RuntimeHelpers.GetUninitializedObject(typeof(VkRenderer)));
            View.OnPinch = (scale, _, _, _) => Seen.Add($"P {scale:0.##}");
            View.OnPinchEnd = () =>
            {
                Counts.Add(View.ActiveFingerCount);
                Seen.Add("E");
            };
            View.OnPointerInput = evt =>
            {
                Counts.Add(View.ActiveFingerCount);
                Seen.Add(evt switch
                {
                    InputEvent.MouseMove m => $"M {m.X:0},{m.Y:0}",
                    InputEvent.MouseDown d => $"D {(int)d.Button}",
                    InputEvent.MouseUp u => $"U {(int)u.Button}",
                    _ => evt.GetType().Name,
                });
                return true;
            };
        }

        internal void FingerDown(long id, float x, float y, ulong touch = Screen) => View.FingerDown(touch, id, x, y);
        internal void FingerMove(long id, float x, float y, ulong touch = Screen) => View.FingerMotion(touch, id, x, y, true);
        internal void FingerUp(long id, ulong touch = Screen) => View.FingerUp(touch, id);
        internal void PenDown(float x = 50, float y = 50) => View.PointerDown(Src.PenMouse, 1, x, y, 1, InputModifier.None);
        internal void PenMove(float x, float y) => View.PointerMotion(Src.PenMouse, x, y, 1, InputModifier.None);
        internal void PenUp(float x = 60, float y = 60) => View.PointerUp(Src.PenMouse, 1, x, y);

        internal List<string> Take()
        {
            var l = Seen.ToList();
            Seen.Clear();
            Counts.Clear();
            return l;
        }
    }

    [Fact]
    public void TwoFingersPinchWithTheSameScaleAndEndOnce()
    {
        var r = new Rig();
        r.FingerDown(1, 100, 100);
        r.FingerDown(2, 200, 100);
        r.View.ActiveFingerCount.ShouldBe(2);
        r.FingerMove(2, 300, 100);
        r.FingerMove(2, 400, 100);
        r.FingerUp(2);
        r.FingerUp(1);
        r.Take().ShouldBe(["P 2", "P 1.5", "E"]);
        r.View.ActiveFingerCount.ShouldBe(0);
    }

    [Fact]
    public void PenAloneIsNoFinger()
    {
        var r = new Rig();
        r.FingerDown(1, 10, 10, unchecked((ulong)SDL3.SDL.PenTouchID));
        r.View.ActiveFingerCount.ShouldBe(0);
        r.FingerMove(1, 20, 20, unchecked((ulong)SDL3.SDL.PenTouchID));
        r.FingerUp(1, unchecked((ulong)SDL3.SDL.PenTouchID));
        r.Take().ShouldBeEmpty();
    }

    [Fact]
    public void AMouseIsNoFinger()
    {
        var r = new Rig();
        r.FingerDown(1, 10, 10, unchecked((ulong)SDL3.SDL.MouseTouchID));
        r.FingerDown(2, 90, 10, unchecked((ulong)SDL3.SDL.MouseTouchID));
        r.View.ActiveFingerCount.ShouldBe(0);
        r.FingerMove(2, 190, 10, unchecked((ulong)SDL3.SDL.MouseTouchID));
        r.Take().ShouldBeEmpty();
    }

    [Fact]
    public void PalmPlusPenReadsZeroWhileDrawingAndTheStrokeArrives()
    {
        var r = new Rig();
        r.FingerDown(2, 300, 300); // the palm, finger id 2, beside the pen's finger id 1
        r.PenDown();
        r.FingerDown(1, 50, 50, unchecked((ulong)SDL3.SDL.PenTouchID)); // SDL pushes the pen's finger after its press
        r.View.ActiveFingerCount.ShouldBe(0);
        r.PenMove(55, 55);
        r.FingerMove(1, 55, 55, unchecked((ulong)SDL3.SDL.PenTouchID));
        r.PenUp();
        r.FingerUp(1, unchecked((ulong)SDL3.SDL.PenTouchID));
        r.Counts.ShouldAllBe(c => c == 0); // inside every handler of the stroke
        r.Take().ShouldBe(["D 0", "M 55,55", "U 0"]);
        r.View.ActiveFingerCount.ShouldBe(1); // the palm counts again
    }

    [Fact]
    public void ThePenThenThePalm()
    {
        var r = new Rig();
        r.PenDown();
        r.FingerDown(1, 50, 50, unchecked((ulong)SDL3.SDL.PenTouchID));
        r.FingerDown(2, 300, 300);
        r.FingerDown(3, 400, 300);
        r.View.ActiveFingerCount.ShouldBe(0);
        r.FingerMove(3, 500, 300);
        r.PenMove(70, 70);
        r.Counts.ShouldNotBeEmpty();
        r.Counts.ShouldAllBe(c => c == 0); // every count read 0 inside the handlers
        r.Take().ShouldBe(["D 0", "M 70,70"]); // no pinch
        r.PenUp();
        r.View.ActiveFingerCount.ShouldBe(2);
    }

    [Fact]
    public void ATwoContactPalmLiftingInMidStrokeSendsNoPinchEnd()
    {
        var r = new Rig();
        r.FingerDown(2, 300, 300);
        r.FingerDown(3, 400, 300);
        r.PenDown();
        r.Take();
        r.FingerUp(3);
        r.FingerUp(2);
        r.PenMove(60, 60);
        r.PenUp();
        r.Take().ShouldBe(["M 60,60", "U 0"]);
        r.View.ActiveFingerCount.ShouldBe(0);
    }

    [Fact]
    public void APenPressDuringAPinchEndsItOnceAndTheCountReadsZeroBeforeAnythingGoesOut()
    {
        var r = new Rig();
        r.FingerDown(1, 100, 100);
        r.FingerDown(2, 200, 100);
        r.FingerMove(2, 300, 100);
        r.Take();
        r.PenDown();
        var counts = r.Counts.ToList(); // Take clears them
        r.Take().ShouldBe(["E", "D 0"]);
        counts.ShouldBe([0, 0]);
        r.FingerMove(2, 400, 100);
        r.FingerMove(1, 90, 100);
        r.Take().ShouldBeEmpty();
        r.PenUp();
        r.Take().ShouldBe(["U 0"]);
    }

    [Fact]
    public void FingersRestingAfterThePenCountButDoNotPinchFromTheOldDistance()
    {
        var r = new Rig();
        r.FingerDown(1, 100, 100);
        r.FingerDown(2, 200, 100);
        r.PenDown();
        r.FingerMove(2, 600, 100); // far from the distance they had when the pen landed
        r.PenUp();
        r.Take();
        r.View.ActiveFingerCount.ShouldBe(2);
        r.FingerMove(2, 650, 100);
        r.Seen.ShouldBeEmpty();
        r.FingerUp(2);
        r.Seen.ShouldBeEmpty(); // no pinch was active, so none ends
        r.FingerDown(2, 200, 100); // a finger lands anew: a pinch starts
        r.FingerMove(2, 300, 100);
        r.Take().ShouldBe(["P 2"]);
    }

    [Fact]
    public void ACancelledFingerLeavesTheCount()
    {
        var r = new Rig();
        r.FingerDown(1, 100, 100); // the palm the system rejects: FingerCanceled calls FingerUp
        r.FingerUp(1);
        r.View.ActiveFingerCount.ShouldBe(0);
        r.FingerDown(2, 100, 100);
        r.View.ActiveFingerCount.ShouldBe(1);
        r.Take().ShouldBeEmpty();
    }
}
