using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DIR.Lib;
using Shouldly;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// The pointer verbs' optional <c>source</c> (issue #238, wanted 3) on the inert inspector: no window, no socket, no clock. Each
/// event the host sees is recorded with the <see cref="SdlWindowView.CurrentPointerSource"/> it was dispatched under.
/// </summary>
[Collection("InspectorEnvironment")]
public class InspectorPointerSourceTests
{
    private sealed class Rig
    {
        internal readonly List<string> Seen = [];
        internal readonly SdlWindowView View;
        internal readonly DebugInspector Inspector;
        internal int PenSeenCalls;

        internal Rig()
        {
            View = new SdlWindowView(
                (SdlVulkanWindow)RuntimeHelpers.GetUninitializedObject(typeof(SdlVulkanWindow)),
                (VkRenderer)RuntimeHelpers.GetUninitializedObject(typeof(VkRenderer)));
            View.OnPointerInput = evt =>
            {
                var kind = evt switch
                {
                    InputEvent.MouseMove => "M",
                    InputEvent.MouseDown => "D",
                    InputEvent.MouseUp => "U",
                    _ => evt.GetType().Name,
                };
                Seen.Add($"{kind}:{View.CurrentPointerSource?.ToString() ?? "null"}");
                return true;
            };
            View.OnPenSeen = () =>
            {
                PenSeenCalls++;
                Seen.Add($"PenSeen(before press: {!Seen.Exists(s => s.StartsWith("D:", StringComparison.Ordinal))})");
            };
            var regions = new List<ClickableRegion> { new(10, 10, 20, 20, new HitResult.ButtonHit("ok")) };
            Inspector = DebugInspector.Attach(new SdlEventLoop(), View,
                new DebugInspectorOptions { EnableDiscovery = false, GetRegions = () => regions }, supported: false, TextWriter.Null);
        }

        internal string? Invoke(string method, string json)
        {
            using var doc = JsonDocument.Parse(json);
            return Inspector.Invoke(method, doc.RootElement);
        }
    }

    private static string WithSource(string body, string? source)
        => source is null ? "{" + body + "}" : "{" + body + ",\"source\":\"" + source + "\"}";

    public static TheoryData<string?, PointerSource> Sources => new()
    {
        { null, PointerSource.Mouse },
        { "mouse", PointerSource.Mouse },
        { "touch", PointerSource.Touch },
        { "pen", PointerSource.Pen },
    };

    private static void ShouldAllBe(IEnumerable<string> seen, PointerSource source, params string[] kinds)
    {
        var list = new List<string>(seen);
        list.RemoveAll(s => s.StartsWith("PenSeen", StringComparison.Ordinal));
        list.Count.ShouldBeGreaterThanOrEqualTo(kinds.Length);
        foreach (var s in list) s.ShouldEndWith(":" + source);
        foreach (var k in kinds) list.ShouldContain(k + ":" + source);
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void Click_PressesAsTheSource(string? source, PointerSource expected)
    {
        var r = new Rig();
        r.Invoke("click", WithSource("\"x\":5,\"y\":6", source)).ShouldBe("\"ok\"");
        ShouldAllBe(r.Seen, expected, "M", "D", "U");
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void ClickLabel_PressesAsTheSource(string? source, PointerSource expected)
    {
        var r = new Rig();
        r.Invoke("clickLabel", WithSource("\"label\":\"ok\"", source)).ShouldBe("\"ok\"");
        ShouldAllBe(r.Seen, expected, "D", "U");
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void Drag_PressesAsTheSource(string? source, PointerSource expected)
    {
        var r = new Rig();
        r.Invoke("drag", WithSource("\"x1\":1,\"y1\":2,\"x2\":30,\"y2\":40,\"steps\":3", source)).ShouldBe("\"ok\"");
        ShouldAllBe(r.Seen, expected, "M", "D", "U");
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void Move_MovesAsTheSource(string? source, PointerSource expected)
    {
        var r = new Rig();
        r.Invoke("move", WithSource("\"x1\":1,\"y1\":2,\"x2\":30,\"y2\":40,\"steps\":3", source)).ShouldBe("\"ok\"");
        ShouldAllBe(r.Seen, expected, "M");
        r.Seen.ShouldNotContain(s => s.StartsWith("D:", StringComparison.Ordinal));
    }

    [Fact]
    public void Move_IsNarrowedOnlyToARectangleItsOwnHandlerStated()
    {
        // The frame schedule (#244): a move is narrowed to what its handler stated during the dispatch. A rectangle stated
        // before it (a check, a move no handler took) is not the move's, so a move whose handler changed something and stated
        // nothing is full; pilot drives GUI checks through this verb.
        var r = new Rig();
        var stated = new RectF32(10f, 20f, 30f, 40f);
        r.View.RequestRedraw(stated);
        r.View.NeedsRedraw = false;
        r.View.CommitFrame(shuttingDown: false, out _).ShouldBe(LoopFrameSchedule.DamageAction.Full, "the first owned frame");

        r.View.RequestRedraw(stated);
        r.View.OnPointerInput = _ => true;
        r.Invoke("move", "{\"x1\":1,\"y1\":2,\"x2\":30,\"y2\":40,\"steps\":3}").ShouldBe("\"ok\"");
        r.View.NeedsRedraw = false;
        r.View.CommitFrame(shuttingDown: false, out _).ShouldBe(LoopFrameSchedule.DamageAction.Full);

        r.View.OnPointerInput = _ =>
        {
            r.View.RequestRedraw(stated);
            return true;
        };
        r.Invoke("move", "{\"x1\":30,\"y1\":40,\"x2\":1,\"y2\":2,\"steps\":3}").ShouldBe("\"ok\"");
        r.View.NeedsRedraw = false;
        r.View.CommitFrame(shuttingDown: false, out var rectangles).ShouldBe(LoopFrameSchedule.DamageAction.Narrow);
        rectangles.ShouldNotBeEmpty();
        rectangles.ShouldAllBe(x => x == stated);
    }

    [Theory]
    [MemberData(nameof(Sources))]
    public void PressHold_PressAndReleaseFramesLaterCarryTheSource(string? source, PointerSource expected)
    {
        var r = new Rig();
        var now = 1000L;
        r.Inspector.NowMs = () => now;
        using var doc = JsonDocument.Parse(WithSource("\"x\":5,\"y\":6,\"seconds\":1", source));
        var op = r.Inspector.Begin("pressHold", doc.RootElement).ShouldNotBeNull();
        r.Seen.ShouldContain("D:" + expected);
        r.Seen.ShouldNotContain("U:" + expected);
        op.Advance().ShouldBeNull();
        now += 999;
        op.Advance().ShouldBeNull();
        r.Seen.ShouldNotContain("U:" + expected);
        now += 1;
        op.Advance().ShouldBe("\"held 1000ms\"");
        ShouldAllBe(r.Seen, expected, "M", "D", "U");
    }

    [Theory]
    [InlineData(PointerSource.Mouse)]
    [InlineData(PointerSource.Touch)]
    [InlineData(PointerSource.Pen)]
    public void HoldOperation_ReleasesAsTheSourceOnceTheTimeIsUp(PointerSource expected)
    {
        var r = new Rig();
        var now = 1000L;
        var op = new DebugInspector.HoldOperation(r.View, 5, 6, 500, expected, () => now);
        op.Advance().ShouldBeNull();
        now += 499;
        op.Advance().ShouldBeNull();
        r.Seen.ShouldBeEmpty();
        now += 1;
        op.Advance().ShouldBe("\"held 500ms\"");
        r.Seen.ShouldBe([$"U:{expected}"]);
    }

    [Fact]
    public void Pen_FiresPenSeenOnceBeforeThePress()
    {
        var r = new Rig();
        r.Invoke("click", "{\"x\":5,\"y\":6,\"source\":\"pen\"}");
        r.Invoke("click", "{\"x\":5,\"y\":6,\"source\":\"PEN\"}");
        r.PenSeenCalls.ShouldBe(1);
        r.View.PenSeen.ShouldBeTrue();
        r.Seen.IndexOf("PenSeen(before press: True)").ShouldBe(0);
    }

    [Theory]
    [InlineData("mouse")]
    [InlineData("touch")]
    public void MouseAndTouch_NeverSetPenSeen(string source)
    {
        var r = new Rig();
        r.Invoke("click", $"{{\"x\":5,\"y\":6,\"source\":\"{source}\"}}");
        r.PenSeenCalls.ShouldBe(0);
        r.View.PenSeen.ShouldBeFalse();
        r.View.ActiveFingerCount.ShouldBe(0);
    }

    [Theory]
    [InlineData("Mouse", PointerSource.Mouse)]
    [InlineData("TOUCH", PointerSource.Touch)]
    [InlineData("finger", PointerSource.Touch)]
    [InlineData("Pen", PointerSource.Pen)]
    [InlineData("", PointerSource.Mouse)]
    [InlineData("  ", PointerSource.Mouse)]
    public void ResolveSource_AcceptsTheNamesInAnyCase(string raw, PointerSource expected)
    {
        using var doc = JsonDocument.Parse($"{{\"source\":\"{raw}\"}}");
        DebugInspector.ResolveSource(doc.RootElement).ShouldBe(expected);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"source\":null}")]
    public void ResolveSource_AbsentIsMouse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        DebugInspector.ResolveSource(doc.RootElement).ShouldBe(PointerSource.Mouse);
    }

    [Theory]
    [InlineData("\"source\":\"stylus\"", "stylus")]
    [InlineData("\"source\":5", "5")]
    [InlineData("\"source\":true", "true")]
    public void UnknownSource_IsRefusedNamingItAndTheAcceptedValues_AndNothingIsDispatched(string field, string named)
    {
        var r = new Rig();
        foreach (var (method, body) in new[]
        {
            ("click", "\"x\":5,\"y\":6"),
            ("clickLabel", "\"label\":\"ok\""),
            ("drag", "\"x1\":1,\"y1\":2,\"x2\":3,\"y2\":4"),
            ("move", "\"x1\":1,\"y1\":2,\"x2\":3,\"y2\":4"),
        })
        {
            var ex = Should.Throw<ArgumentException>(() => r.Invoke(method, "{" + body + "," + field + "}"));
            ex.Message.ShouldContain(named);
            ex.Message.ShouldContain("mouse");
            ex.Message.ShouldContain("touch");
            ex.Message.ShouldContain("pen");
        }

        using var doc = JsonDocument.Parse("{\"x\":5,\"y\":6," + field + "}");
        Should.Throw<ArgumentException>(() => r.Inspector.Begin("pressHold", doc.RootElement)).Message.ShouldContain(named);
        r.Seen.ShouldBeEmpty();
        r.PenSeenCalls.ShouldBe(0);
    }
}
