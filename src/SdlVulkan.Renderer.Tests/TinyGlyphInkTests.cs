using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using DIR.Lib;
using SdlVulkan.Renderer;
using Shouldly;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// Text smaller than a pixel or two keeps its ink. A glyph's ink is its area, so at s px/em it is the
/// ink it draws at a size where the field is sampled finely, times (s / that size) squared, however small
/// s gets. The glyphs are drawn apart from each other on a grid, each at its own sub-pixel phase, through
/// the batch path (sdf.frag) and the persistent path (sdfinst), and their summed coverage is held to that.
/// <para>Point-sampling the field does not keep it: at half a pixel a em a glyph's quad covers half a pixel,
/// so half of them reach no pixel centre at all, and the samples of those that do land where a glyph's cell
/// is mostly padding. A page of CAD text viewed whole drew nothing where pdfium draws grey.</para>
///
/// Skips when no Vulkan ICD is available on the host.
/// </summary>
[Collection("OffscreenGpu")]
public sealed class TinyGlyphInkTests(OffscreenGpuFixture gpu)
{
    private const uint Width = 384;
    private const uint Height = 256;
    private const float ReferenceSize = 48f;

    private static string FontPath =>
        System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "DejaVuSans.ttf");

    [Theory]
    [InlineData(0.5f)]
    [InlineData(0.75f)]
    [InlineData(1f)]
    [InlineData(1.5f)]
    [InlineData(2f)]
    [InlineData(2.5f)]
    [InlineData(3f)]
    [InlineData(3.5f)]
    [InlineData(4f)]
    [InlineData(6f)]
    [InlineData(9f)]
    public void TinyGlyphsKeepTheirInk(float sizePx)
    {
        if (gpu.Context is not { } ctx)
        {
            Assert.Skip("Vulkan runtime not available on this host");
            return;
        }
        ctx.ResizeOffscreen(Width, Height);
        using var renderer = new VkRenderer(ctx, Width, Height);
        var rasterizer = new ManagedFontRasterizer();
        var gid = rasterizer.ResolveGlyphIdentity(FontPath, new Rune('e'), -1, GlyphMapHint.Auto).Gid;
        renderer.OnPreFlush = () => renderer.PreWarmSdfGlyphByGid(FontPath, sizePx, gid);

        // The reference: a few glyphs at a size the field resolves, each at its own phase.
        var reference = Grid(ReferenceSize, maxCount: 6);
        var referenceInk = 0.0;
        for (var f = 0; f < 4; f++)
            referenceInk = Ink(DrawBatch(renderer, ctx, gid, ReferenceSize, reference)) / reference.Count;
        referenceInk.ShouldBeGreaterThan(10.0, "the reference glyphs drew nothing");
        var expected = referenceInk * (sizePx / ReferenceSize) * (sizePx / ReferenceSize);

        var tiny = Grid(sizePx, maxCount: 400);
        var batchFrame = DrawBatch(renderer, ctx, gid, sizePx, tiny);
        var batch = Ink(batchFrame) / tiny.Count / expected;
        var persistent = Ink(DrawPersistent(renderer, ctx, gid, sizePx, tiny)) / tiny.Count / expected;
        var (least, most) = InkPerGlyph(batchFrame, tiny, sizePx);

        var report = $"{sizePx} px/em: batch {batch:F3}, persistent {persistent:F3} of the area-scaled ink;"
            + $" one glyph {least / expected:F3} to {most / expected:F3}";
        TestContext.Current.TestOutputHelper?.WriteLine(report);
        batch.ShouldBeInRange(0.85, 1.2, report);
        persistent.ShouldBeInRange(0.85, 1.2, report);
        // Where the box filter alone draws, where a glyph lands hardly changes how much ink it puts down. At
        // half a pixel a em a glyph is 0.07 px of ink over four pixels, which one 8-bit level a pixel moves by
        // 5%, so the bound leaves room for the readback's rounding.
        if (8f / sizePx >= VkSdfFontAtlas.BoxFilterOnlyFromFieldUnits)
            (least / most).ShouldBeGreaterThan(0.75, report);
    }

    // The least and the most ink any one glyph of the grid put down: the pixels of its own grid square, which
    // starts two pixels left of its pen and runs a square down to three below its baseline.
    private static (double Least, double Most) InkPerGlyph(byte[] rgba, List<(float X, float Y)> baselines, float sizePx)
    {
        var step = (int)MathF.Max(6f, sizePx * 1.5f);
        var least = double.MaxValue;
        var most = 0.0;
        foreach (var (bx, by) in baselines)
        {
            var x0 = (int)MathF.Floor(bx) - 2;
            var y0 = (int)MathF.Floor(by) + 3 - step;
            var ink = 0.0;
            for (var y = Math.Max(y0, 0); y < Math.Min(y0 + step, (int)Height); y++)
            for (var x = Math.Max(x0, 0); x < Math.Min(x0 + step, (int)Width); x++)
                ink += rgba[(y * (int)Width + x) * 4] / 255.0;
            least = Math.Min(least, ink);
            most = Math.Max(most, ink);
        }
        return (least, most);
    }

    // Baselines on a grid far enough apart that no two glyphs share a pixel, each at a different sub-pixel
    // phase in x and y (golden-ratio steps, so no two land alike).
    private static List<(float X, float Y)> Grid(float sizePx, int maxCount)
    {
        var step = MathF.Max(6f, sizePx * 1.5f);
        var cols = (int)((Width - 8f - sizePx) / step);
        var rows = (int)((Height - 8f - sizePx) / step);
        var list = new List<(float, float)>();
        for (var r = 0; r < rows && list.Count < maxCount; r++)
        for (var c = 0; c < cols && list.Count < maxCount; c++)
        {
            var i = list.Count;
            list.Add((4f + c * step + Frac(i * 0.618034f), 4f + sizePx + r * step + Frac(i * 0.381966f)));
        }
        return list;
    }

    private static float Frac(float v) => v - MathF.Floor(v);

    // Summed coverage: white text on black, so red / 255 is the pixel's coverage.
    private static double Ink(byte[] rgba)
    {
        var sum = 0.0;
        for (var i = 0; i < rgba.Length; i += 4) sum += rgba[i] / 255.0;
        return sum;
    }

    private static byte[] DrawBatch(VkRenderer renderer, VulkanContext ctx, uint gid, float sizePx,
        List<(float X, float Y)> baselines)
    {
        renderer.BeginOffscreenFrame(new RGBAColor32(0, 0, 0, 255)).ShouldBeTrue();
        renderer.BeginSdfGlyphBatch(new RGBAColor32(255, 255, 255, 255), sizePx);
        foreach (var (x, y) in baselines)
            renderer.AddBatchedSdfGlyphAtBaselineByGid(FontPath, gid, null, x, y);
        renderer.EndGlyphBatch();
        renderer.EndOffscreenFrame();
        ctx.WaitOffscreenFrameComplete();
        return ctx.ReadbackOffscreenRgba();
    }

    // The same glyphs laid out once in a space twice as large and drawn at half scale, as a page's text is.
    private static byte[] DrawPersistent(VkRenderer renderer, VulkanContext ctx, uint gid, float sizePx,
        List<(float X, float Y)> baselines)
    {
        const float scale = 0.5f;
        var instances = new float[baselines.Count * VkRenderer.SdfInstanceFloats];
        var page = -1;
        var laidOut = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (laidOut < baselines.Count && clock.Elapsed < TimeSpan.FromSeconds(15))
        {
            renderer.BeginOffscreenFrame(new RGBAColor32(0, 0, 0, 255)).ShouldBeTrue();
            laidOut = 0;
            for (var i = 0; i < baselines.Count; i++)
            {
                var laid = renderer.LayoutSdfGlyph(FontPath, gid, null, baselines[i].X / scale, baselines[i].Y / scale,
                    sizePx / scale, 0f, 1f, largeTier: false,
                    instances.AsSpan(i * VkRenderer.SdfInstanceFloats, VkRenderer.SdfInstanceFloats),
                    out var glyphPage, out _);
                if (laid != VkRenderer.SdfGlyphLayout.Quad) break;
                page = glyphPage;
                laidOut++;
            }
            renderer.EndOffscreenFrame();
            ctx.WaitOffscreenFrameComplete();
            if (laidOut < baselines.Count) Thread.Sleep(10);
        }
        laidOut.ShouldBe(baselines.Count, "every glyph should lay out once the atlas holds it");

        var (buffer, memory) = renderer.CreatePersistentVertexBuffer(instances);
        try
        {
            renderer.BeginOffscreenFrame(new RGBAColor32(0, 0, 0, 255)).ShouldBeTrue();
            renderer.DrawPersistentSdfGlyphs(buffer, 0, (uint)baselines.Count, page, largeTier: false,
                new RGBAColor32(255, 255, 255, 255), 0f, 0f, scale);
            renderer.EndOffscreenFrame();
            ctx.WaitOffscreenFrameComplete();
            return ctx.ReadbackOffscreenRgba();
        }
        finally
        {
            renderer.DestroyBuffer(buffer, memory);
        }
    }
}
