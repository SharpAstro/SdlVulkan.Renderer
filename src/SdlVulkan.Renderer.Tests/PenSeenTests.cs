using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using DIR.Lib;
using Shouldly;
using Xunit;
using Src = SdlVulkan.Renderer.InputTrace.Source;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// <see cref="SdlWindowView.PenSeen"/> and <see cref="SdlWindowView.OnPenSeen"/> (issue #238) on views with no window and no
/// device. The log holds "P" for each OnPenSeen and "D" for a dispatched press, so the order shows.
/// </summary>
public class PenSeenTests
{
    private static SdlWindowView NewView(List<string> log)
    {
        var view = new SdlWindowView(
            (SdlVulkanWindow)RuntimeHelpers.GetUninitializedObject(typeof(SdlVulkanWindow)),
            (VkRenderer)RuntimeHelpers.GetUninitializedObject(typeof(VkRenderer)));
        view.OnPenSeen = () => log.Add("P");
        view.OnPointerInput = evt =>
        {
            if (evt is InputEvent.MouseDown)
            {
                log.Add("D");
            }
            return true;
        };
        return view;
    }

    [Fact]
    public void ThePenPressTellsBeforeItIsDispatchedAndOnlyOnce()
    {
        var log = new List<string>();
        var v = NewView(log);
        v.PenSeen.ShouldBeFalse();
        v.PointerDown(Src.PenMouse, 1, 1, 1, 1, InputModifier.None);
        v.PointerUp(Src.PenMouse, 1, 1, 1);
        v.PointerDown(Src.PenMouse, 1, 2, 2, 1, InputModifier.None);
        log.ShouldBe(["P", "D", "D"]);
        v.PenSeen.ShouldBeTrue();
    }

    [Fact]
    public void PenMotionTells()
    {
        var log = new List<string>();
        var v = NewView(log);
        v.PointerMotion(Src.PenMouse, 3, 3, 0, InputModifier.None);
        v.PointerMotion(Src.PenMouse, 4, 4, 0, InputModifier.None);
        log.ShouldBe(["P"]);
        v.PenSeen.ShouldBeTrue();
    }

    [Fact]
    public void AMouseOrTouchNeverTells()
    {
        var log = new List<string>();
        var v = NewView(log);
        v.PointerMotion(Src.Mouse, 3, 3, 0, InputModifier.None);
        v.PointerDown(Src.Mouse, 1, 3, 3, 1, InputModifier.None);
        v.PointerUp(Src.Mouse, 1, 3, 3);
        v.PointerMotion(Src.TouchMouse, 3, 3, 0, InputModifier.None);
        v.PointerDown(Src.TouchMouse, 1, 3, 3, 1, InputModifier.None);
        v.PointerUp(Src.TouchMouse, 1, 3, 3);
        log.Where(e => e == "P").ShouldBeEmpty();
        v.PenSeen.ShouldBeFalse();
    }

    [Fact]
    public void ThePenInRangeEventTellsEveryOpenViewWhicheverWindowSdlNamed()
    {
        var log = new List<string>();
        var a = NewView(log);
        var b = NewView(log);
        SdlEventLoop.NotePenSeenOn([a, b]);
        SdlEventLoop.NotePenSeenOn([a, b]);
        log.ShouldBe(["P", "P"]);
        a.PenSeen.ShouldBeTrue();
        b.PenSeen.ShouldBeTrue();
    }

    [Fact]
    public void AViewAddedAfterThePenWasSeenStartsSeenWithNoCallback()
    {
        var log = new List<string>();
        var seen = NewView(log);
        seen.NotePenSeen();
        log.Clear();
        var list = new List<SdlWindowView> { seen };
        var late = NewView(log);
        SdlEventLoop.AddToViewList(list, late);
        list.ShouldBe([seen, late]);
        late.PenSeen.ShouldBeTrue();
        late.PointerMotion(Src.PenMouse, 3, 3, 0, InputModifier.None);
        log.ShouldBeEmpty();
    }

    [Fact]
    public void AViewAddedBeforeAnyPenWasSeenStartsUnseen()
    {
        var log = new List<string>();
        var list = new List<SdlWindowView> { NewView(log) };
        var v = NewView(log);
        SdlEventLoop.AddToViewList(list, v);
        v.PenSeen.ShouldBeFalse();
    }

    [Fact]
    public void AHandlerMayAddAndRemoveViewsWhileTheyAreTold()
    {
        var log = new List<string>();
        var a = NewView(log);
        var b = NewView(log);
        var c = NewView(log);
        var added = NewView(log);
        var list = new List<SdlWindowView> { a, b, c };
        a.OnPenSeen = () =>
        {
            SdlEventLoop.AddToViewList(list, added); // a window opened from the handler
            list.Remove(b); // and one closed
        };
        Should.NotThrow(() => SdlEventLoop.NotePenSeenOn(list));
        a.PenSeen.ShouldBeTrue();
        b.PenSeen.ShouldBeFalse(); // removed by an earlier handler: not told
        c.PenSeen.ShouldBeTrue();
        added.PenSeen.ShouldBeTrue(); // added during the pen's first sighting: quiet, no callback
        log.ShouldBe(["P"]); // only c's handler from NewView; a's was replaced
    }

    [Fact]
    public void WithNoHandlerNothingIsArmedAndThePenIsStillNoted()
    {
        var v = new SdlWindowView(
            (SdlVulkanWindow)RuntimeHelpers.GetUninitializedObject(typeof(SdlVulkanWindow)),
            (VkRenderer)RuntimeHelpers.GetUninitializedObject(typeof(VkRenderer)));
        v.NeedsRedraw = false; // a new view owes its first frame
        v.NotePenSeen();
        v.PenSeen.ShouldBeTrue();
        v.NeedsRedraw.ShouldBeFalse();
    }
}
