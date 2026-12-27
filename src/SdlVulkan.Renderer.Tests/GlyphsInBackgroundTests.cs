using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using DIR.Lib;
using SdlVulkan.Renderer;
using Shouldly;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// Text with characters the renderer has not shown yet (<see cref="VkRenderer.RasterizeGlyphsInBackground"/>). A window
/// used to make their glyphs before it went on, 8 ms for each Chinese one, first in <see cref="VkRenderer.MeasureText"/>
/// and otherwise in <see cref="VkRenderer.DrawText"/> (#256). Now it lays the text out at once and shows each glyph when
/// the background has it. What must hold: the layout is the same to the bit, no glyph is made on the way, and each one
/// shows up in the place it has in the finished text, so nothing moves.
///
/// Skips when no Vulkan ICD is available on the host.
/// </summary>
[Collection("OffscreenGpu")]
public sealed class GlyphsInBackgroundTests(OffscreenGpuFixture gpu)
{
    private const uint Width = 160;
    private const uint Height = 64;
    private const float Size = 30f;

    private static readonly RGBAColor32 Black = new(0, 0, 0, 255);
    private static readonly RGBAColor32 White = new(255, 255, 255, 255);

    private static string FontPath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "DejaVuSans.ttf");

    private VulkanContext Offscreen()
    {
        Assert.SkipWhen(gpu.Context is null, "Vulkan runtime not available on this host");
        var ctx = gpu.Context ?? throw new InvalidOperationException("skipped above");
        ctx.ResizeOffscreen(Width, Height);
        return ctx; // owned by the shared collection fixture, never disposed here
    }

    /// <summary>One frame with the text in its middle, as red values (all channels are equal here).</summary>
    private static byte[] Draw(VkRenderer renderer, VulkanContext ctx, string text)
    {
        renderer.BeginOffscreenFrame(Black).ShouldBeTrue();
        renderer.DrawText(text, FontPath, Size, White,
            new RectInt(new PointInt((int)Width, (int)Height), new PointInt(0, 0)), TextAlign.Center, TextAlign.Center);
        renderer.EndOffscreenFrame();
        ctx.WaitOffscreenFrameComplete();
        var rgba = ctx.ReadbackOffscreenRgba();
        return [.. Enumerable.Range(0, (int)(Width * Height)).Select(i => rgba[i * 4])];
    }

    /// <summary>The columns from the first to the last with ink in them; (-1, -1) for none.</summary>
    private static (int First, int Last) InkColumns(byte[] picture)
    {
        var columns = Enumerable.Range(0, (int)Width)
            .Where(x => Enumerable.Range(0, (int)Height).Any(y => picture[y * (int)Width + x] > 24)).ToList();
        return columns.Count == 0 ? (-1, -1) : (columns[0], columns[^1]);
    }

    /// <summary>Letters, accents, marks, spaces at both ends, and a character the face has no glyph for; and the same
    /// when a shaper names the glyphs by their ids.</summary>
    [Theory]
    [InlineData("Agjy, É.", false)]
    [InlineData("  a b ", false)]
    [InlineData("a好b", false)]
    [InlineData("Agjy, É.", true)]
    public void ATextMeasuresTheSameWhetherItsGlyphsAreThereOrNot(string text, bool shaped)
    {
        var ctx = Offscreen();
        float[] sizes = [13f, 14.5f, 40f];
        List<(float Width, float Height)> Measured(bool inBackground)
        {
            using var renderer = new VkRenderer(ctx, Width, Height) { RasterizeGlyphsInBackground = inBackground };
            if (shaped) renderer.TextShaper = new ByIdShaper();
            return [.. sizes.Select(size => renderer.MeasureText(text, FontPath, size))];
        }

        Measured(inBackground: true).ShouldBe(Measured(inBackground: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MeasuringMakesNoGlyph(bool shaped)
    {
        var ctx = Offscreen();
        using var renderer = new VkRenderer(ctx, Width, Height) { RasterizeGlyphsInBackground = true };
        if (shaped) renderer.TextShaper = new ByIdShaper();

        renderer.MeasureText("Ag", FontPath, Size).Width.ShouldBeGreaterThan(0f);

        renderer.GlyphAtlasBreadcrumb.ShouldEndWith(" 0 glyphs)");
        renderer.FontAtlasDirty.ShouldBeTrue("they are on their way, and the host is to draw again");
    }

    /// <summary>What the background has finished enters the atlas when a frame begins, so a glyph that is there after the
    /// first draw was made by the draw itself.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DrawingMakesNoGlyph(bool shaped)
    {
        var ctx = Offscreen();
        using var renderer = new VkRenderer(ctx, Width, Height) { RasterizeGlyphsInBackground = true };
        if (shaped) renderer.TextShaper = new ByIdShaper();

        Draw(renderer, ctx, "Ag");

        renderer.GlyphAtlasBreadcrumb.ShouldEndWith(" 0 glyphs)");
        renderer.FontAtlasDirty.ShouldBeTrue("they are on their way, and the host is to draw again");
    }

    /// <summary>Only the middle letter is there. It has to stand where the finished word has it: the word is centred by
    /// a width that counts the missing letters, and the pen moves on past the one before.</summary>
    [Fact]
    public void ALetterStandsWhereTheFinishedTextHasItWhileOthersAreMissing()
    {
        var ctx = Offscreen();
        using var renderer = new VkRenderer(ctx, Width, Height) { RasterizeGlyphsInBackground = true };
        renderer.OnPreFlush = () => renderer.PreWarmSdfGlyph(FontPath, Size, new Rune('I'));

        var first = Draw(renderer, ctx, "HIH");
        var finished = Settle(renderer, ctx, "HIH");

        var (left, right) = InkColumns(first);
        (right - left).ShouldBeInRange(1, (int)(Size / 3), "the I alone");
        var whole = InkColumns(finished);
        whole.First.ShouldBeLessThan(left - (int)(Size / 3), "the first H came to its left");
        whole.Last.ShouldBeGreaterThan(right + (int)(Size / 3), "and the second to its right");
        for (var i = 0; i < first.Length; i++)
            if (i % (int)Width >= left && i % (int)Width <= right)
                first[i].ShouldBe(finished[i], $"pixel ({i % Width}, {i / Width})");
    }

    /// <summary>With an emoji in the middle, which is in the other atlas, and shaped as well.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheFinishedTextIsTheOneAWaitingRendererDraws(bool shaped)
    {
        var ctx = Offscreen();
        const string text = "Ag ☺ é";
        byte[] expected;
        float width;
        using (var waiting = new VkRenderer(ctx, Width, Height))
        {
            if (shaped) waiting.TextShaper = new ByIdShaper();
            width = waiting.MeasureText(text, FontPath, Size).Width;
            Draw(waiting, ctx, text); // the first frame makes the glyphs, the second has them
            expected = Draw(waiting, ctx, text);
        }
        using var ahead = new VkRenderer(ctx, Width, Height) { RasterizeGlyphsInBackground = true };
        if (shaped) ahead.TextShaper = new ByIdShaper();

        var finished = Settle(ahead, ctx, text);

        // The glyphs lie in the atlas in the order they arrived, and one sampled from another cell may move an edge by
        // a level (TrimTests).
        for (var i = 0; i < expected.Length; i++)
            Math.Abs(finished[i] - expected[i]).ShouldBeLessThanOrEqualTo(1, $"pixel ({i % Width}, {i / Width})");
        // And it is as wide as it measures, less the spread at both ends, so the pen passed every glyph.
        var ink = InkColumns(finished);
        ((float)(ink.Last - ink.First + 1)).ShouldBeInRange(width - 7f, width);
    }

    /// <summary>A picture is often taken off screen of a single frame, and nobody draws it again. What was measured
    /// before that frame began is in it.</summary>
    [Fact]
    public void AnOffscreenFrameHasTheTextThatWasMeasuredBefore()
    {
        var ctx = Offscreen();
        using var renderer = new VkRenderer(ctx, Width, Height);
        renderer.RasterizeGlyphsInBackground.ShouldBeFalse();

        renderer.MeasureText("AV", FontPath, Size);
        var only = Draw(renderer, ctx, "AV");

        InkColumns(Draw(renderer, ctx, "AV")).ShouldBe(InkColumns(only));
        InkColumns(only).First.ShouldBeGreaterThan(0);
    }

    /// <summary>One glyph per character, named by its id in the font as a real shaper names it.</summary>
    private sealed class ByIdShaper : ITextShaper
    {
        public void Shape(ReadOnlySpan<char> text, string fontPath, float fontSize,
            ManagedFontRasterizer rasterizer, List<ShapedGlyph> output)
        {
            output.Clear();
            var cluster = 0;
            foreach (var rune in text.EnumerateRunes())
            {
                var id = rasterizer.ResolveGlyphIdentity(fontPath, rune, charCode: -1, GlyphMapHint.Auto);
                output.Add(new ShapedGlyph(rune, id, cluster, 0f, 0f, 0f));
                cluster += rune.Utf16SequenceLength;
            }
        }
    }

    // Draws until nothing is on its way, as the event loop does, with a timer wait between frames and an end. On one
    // thread throughout, which a renderer belongs to.
    private static byte[] Settle(VkRenderer renderer, VulkanContext ctx, string text)
    {
        for (var frame = 0; frame < 400; frame++)
        {
            var picture = Draw(renderer, ctx, text);
            if (!renderer.FontAtlasDirty) return picture;
            Thread.Sleep(5);
        }
        throw new Xunit.Sdk.XunitException("the text never settled");
    }
}
