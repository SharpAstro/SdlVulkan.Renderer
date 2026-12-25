using System;
using System.IO;
using System.Linq;
using System.Text;
using DIR.Lib;
using SdlVulkan.Renderer;
using Shouldly;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// What a glyph of the bitmap atlas is drawn in is said by its font (<see cref="RgbaGlyphBitmap.IsColored"/>), as in DIR.Lib's own renderer: an outline in the ink it
/// is asked for, to its last pixel, and a colour glyph in its own colours, whatever the ink. The shader used to guess it for each pixel from the colour it sampled.
/// Between two texels a sample mixes with the empty ones beside the glyph, so the edge of an outline passed for a colour and stayed white: a line of white under the
/// tick on a button. And what is white in a colour glyph passed for an outline and took the ink.
///
/// Skips when no Vulkan ICD is available on the host (same policy as <see cref="ShapedTextGidTests"/>).
/// </summary>
[Collection("OffscreenGpu")]
public sealed class BitmapGlyphInkTests(OffscreenGpuFixture gpu)
{
    private const int Width = 96;
    private const int Height = 64;

    private static readonly Rune Tick = new(0x2714);
    private static readonly Rune Arrows = new(0x1F504);

    private static string Text { get; } = Path.Combine(AppContext.BaseDirectory, "Fixtures", "DejaVuSans.ttf");

    private static string Emoji { get; } = Path.Combine(AppContext.BaseDirectory, "Fixtures", "NotoColorEmoji-COLRv1-Subset.ttf");

    [Fact]
    public void AnOutlineIsDrawnInItsInkToItsLastPixel()
    {
        using var renderer = RendererOrSkip(out var ctx);
        for (var size = 11f; size < 34f; size += 1.7f)
        {
            foreach (var shift in new[] { 0f, 0.25f, 0.5f, 0.75f })
            {
                var rgba = Draw(renderer, ctx, new RGBAColor32(0, 0, 0, 255), new RGBAColor32(0xf0, 0, 0, 255), r => r.AddBatchedGlyphAtBaseline(Text, size, Tick, -1, 20 + shift, 40 + shift));

                Sum(rgba, 0).ShouldBeGreaterThan(2000, "the tick is drawn at all");
                (Sum(rgba, 1), Sum(rgba, 2)).ShouldBe((0L, 0L), $"a red tick has no green and no blue, at {size} px and {shift} px between two pixels");
            }
        }
    }

    [Fact]
    public void WhatIsWhiteInAColourGlyphStaysWhiteWhateverTheInk()
    {
        using var renderer = RendererOrSkip(out var ctx);

        // What this font calls white is a little less; a tint from black to white makes it that.
        renderer.ColorGlyphTint = new GlyphTint(new RGBAColor32(0, 0, 0, 255), new RGBAColor32(255, 255, 255, 255));
        int WhiteWith(RGBAColor32 ink)
        {
            var rgba = Draw(renderer, ctx, new RGBAColor32(0, 0, 0, 255), ink, r => r.AddBatchedGlyphAtBaseline(Emoji, 40f, Arrows, -1, 20, 48));
            return Enumerable.Range(0, Width * Height).Count(i => rgba[i * 4] > 240 && rgba[(i * 4) + 1] > 240 && rgba[(i * 4) + 2] > 240);
        }

        var underWhite = WhiteWith(new RGBAColor32(255, 255, 255, 255));
        underWhite.ShouldBeGreaterThan(50, "the arrows are white (else the test proves nothing)");
        WhiteWith(new RGBAColor32(0, 0, 0, 255)).ShouldBe(underWhite);
        WhiteWith(new RGBAColor32(0xf0, 0, 0, 255)).ShouldBe(underWhite);
    }

    /// <summary>
    /// A colour glyph all in the page's own colour cannot be seen on it, wherever it lies. The empty texels beside a glyph are black, and what its edge took from them
    /// between two pixels was drawn: a dark rim.
    /// </summary>
    [Fact]
    public void AColourGlyphBetweenTwoPixelsHasNoDarkRim()
    {
        using var renderer = RendererOrSkip(out var ctx);
        var page = new RGBAColor32(200, 200, 200, 255);
        renderer.ColorGlyphTint = new GlyphTint(page, page);
        foreach (var shift in new[] { 0f, 0.25f, 0.5f, 0.75f })
        {
            var rgba = Draw(renderer, ctx, page, page, r => r.AddBatchedGlyphAtBaseline(Emoji, 40f, Arrows, -1, 20 + shift, 48 + shift));
            Enumerable.Range(0, rgba.Length).Where(static i => i % 4 != 3).Max(i => Math.Abs(rgba[i] - 200)).ShouldBeLessThanOrEqualTo(2, $"{shift} px between two pixels");
        }

        renderer.ColorGlyphTint = new GlyphTint(new RGBAColor32(0, 0, 0, 255), page);
        Sum(Draw(renderer, ctx, page, page, r => r.AddBatchedGlyphAtBaseline(Emoji, 40f, Arrows, -1, 20, 48)), 0)
            .ShouldBeLessThan(200L * Width * Height * 9 / 10, "in another colour it is seen (else the test proves nothing)");
    }

    /// <summary>
    /// A rim that is in the glyph's own pixels is seen only where they are drawn as they are: the tint above paints them all anew. Of a pixel that is partly the glyph's
    /// a black page shows that part alone, and what a white one adds is the rest. So the two say how much of the pixel is the glyph's, and that part may not be darker
    /// than the glyph is where it hides the page. The COLR bitmaps of SharpAstro.Fonts before 3.3 had their soft edge multiplied by its coverage already, and the atlas does
    /// that too (SharpAstro/Fonts.Lib#56).
    /// </summary>
    [Fact]
    public void AColourGlyphInItsOwnColoursHasNoDarkRim()
    {
        using var renderer = RendererOrSkip(out var ctx);
        foreach (var shift in new[] { 0f, 0.25f, 0.5f, 0.75f })
        {
            byte[] On(byte page) => Draw(renderer, ctx, new RGBAColor32(page, page, page, 255), new RGBAColor32(0, 0, 0, 255),
                r => r.AddBatchedGlyphAtBaseline(Emoji, 40f, Arrows, -1, 20 + shift, 48 + shift));

            var (onWhite, onBlack) = (On(255), On(0));
            int Covered(int i) => 255 - (onWhite[i] - onBlack[i]);

            var blue = Enumerable.Range(0, Width * Height).Select(static i => (i * 4) + 2).ToArray();
            var solid = blue.Where(i => Covered(i) == 255).ToArray();
            solid.Length.ShouldBeGreaterThan(500, "the glyph is drawn, and most of it hides the page");
            blue.Count(i => Covered(i) is > 30 and < 225).ShouldBeGreaterThan(50, "it has a soft edge");

            var darkest = solid.Min(i => onBlack[i]);
            darkest.ShouldBeGreaterThan((byte)100, "it has some blue everywhere (else a rim could not be told from it)");
            blue.Min(i => onBlack[i] - (darkest * Covered(i) / 255)).ShouldBeGreaterThanOrEqualTo(-2, $"{shift} px between two pixels");
        }
    }

    [Fact]
    public void ABatchMayHoldBothKinds()
    {
        using var renderer = RendererOrSkip(out var ctx);
        var ground = new RGBAColor32(0, 0, 0, 255);
        var ink = new RGBAColor32(0xf0, 0, 0, 255);
        Action<VkRenderer>[] glyphs =
        [
            r => r.AddBatchedGlyphAtBaseline(Text, 22f, Tick, -1, 4.5f, 40.5f),
            r => r.AddBatchedGlyphAtBaseline(Emoji, 24f, Arrows, -1, 30.5f, 40.5f),
            r => r.AddBatchedGlyphAtBaseline(Text, 22f, Tick, -1, 68.5f, 40.5f),
        ];

        var together = Draw(renderer, ctx, ground, ink, glyphs);

        // None overlaps another and the ground is black, so the three drawn alone add up to the three drawn together.
        var alone = new byte[together.Length];
        foreach (var glyph in glyphs)
        {
            var one = Draw(renderer, ctx, ground, ink, glyph);
            for (var i = 0; i < alone.Length; i++)
            {
                alone[i] = Math.Max(alone[i], one[i]);
            }
        }

        together.AsSpan().SequenceEqual(alone).ShouldBeTrue();
        Sum(together, 2).ShouldBeGreaterThan(1000, "the colour glyph is among them");
    }

    private VkRenderer RendererOrSkip(out VulkanContext ctx)
    {
        if (gpu.Context is not { } context)
        {
            Assert.Skip("Vulkan runtime not available on this host");
            throw new InvalidOperationException("a skipped test does not go on");
        }

        // The offscreen context is owned by the shared collection fixture; never dispose it here.
        ctx = context;
        ctx.ResizeOffscreen(Width, Height);
        return new VkRenderer(ctx, Width, Height);
    }

    // One batch, drawn twice: a glyph rasterized during a frame first shows in the next.
    private static byte[] Draw(VkRenderer renderer, VulkanContext ctx, RGBAColor32 ground, RGBAColor32 ink, params Action<VkRenderer>[] glyphs)
    {
        byte[] rgba = [];
        for (var frame = 0; frame < 2; frame++)
        {
            renderer.BeginOffscreenFrame(ground).ShouldBeTrue();
            renderer.BeginGlyphBatch(ink);
            foreach (var glyph in glyphs)
            {
                glyph(renderer);
            }

            renderer.EndGlyphBatch();
            renderer.EndOffscreenFrame();
            ctx.WaitOffscreenFrameComplete();
            rgba = ctx.ReadbackOffscreenRgba();
        }

        return rgba;
    }

    private static long Sum(byte[] rgba, int channel)
    {
        var sum = 0L;
        for (var i = channel; i < rgba.Length; i += 4)
        {
            sum += rgba[i];
        }

        return sum;
    }
}
