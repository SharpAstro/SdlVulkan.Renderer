using System;
using DIR.Lib;
using SdlVulkan.Renderer;
using Shouldly;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// <see cref="VkRenderer.ColorGlyphTint"/> (SharpAstro/.github#33): with a tint set, a colour glyph is drawn in the tint's colours only, a night
/// view's reds; without one in its own; and switching back draws it as before. The glyph is 🔄 (white arrows on a blue tile), from a one-glyph
/// subset of Noto Color Emoji's COLRv1 build (<c>Fixtures/NotoColorEmoji-COLRv1-Subset.ttf</c>, OFL beside it).
///
/// Skips when no Vulkan ICD is available on the host (same policy as <see cref="ShapedTextGidTests"/>).
/// </summary>
[Collection("OffscreenGpu")]
public sealed class ColorGlyphTintTests(OffscreenGpuFixture gpu)
{
    private const uint Width = 64;
    private const uint Height = 64;

    private static readonly GlyphTint Night = new(new RGBAColor32(0x40, 0, 0), new RGBAColor32(0xf0, 0, 0));

    private static string EmojiFont =>
        System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", "NotoColorEmoji-COLRv1-Subset.ttf");

    [Fact]
    public void ATintedColourGlyphIsDrawnInTheTintsColoursOnly_AndSwitchingBackDrawsItAsBefore()
    {
        if (gpu.Context is not { } ctx)
        {
            Assert.Skip("Vulkan runtime not available on this host");
            return;
        }

        ctx.ResizeOffscreen(Width, Height);

        // The offscreen context is owned by the shared collection fixture; never dispose it here.
        {
            using var renderer = new VkRenderer(ctx, Width, Height);

            var own = Draw(renderer, ctx);
            renderer.ColorGlyphTint = Night;
            var night = Draw(renderer, ctx);
            renderer.ColorGlyphTint = null;
            var back = Draw(renderer, ctx);

            own.Blue.ShouldBeGreaterThan(0, "drawn in its own colours, the tile is blue (else the test proves nothing)");
            night.Red.ShouldBeGreaterThan(0, "drawn at all under the tint");
            (night.Green, night.Blue).ShouldBe((0L, 0L), "under the night tint nothing but red is drawn");
            back.ShouldBe(own, "with the tint off again the glyph is drawn in its own colours, as before");
        }
    }

    [Fact]
    public void ATintSetWhileTrimmedIsAppliedByTheAtlasRebuiltAtTheNextFrame()
    {
        if (gpu.Context is not { } ctx)
        {
            Assert.Skip("Vulkan runtime not available on this host");
            return;
        }

        ctx.ResizeOffscreen(Width, Height);

        using var renderer = new VkRenderer(ctx, Width, Height);
        Draw(renderer, ctx).Blue.ShouldBeGreaterThan(0, "own colours before the trim");

        renderer.Trim().ShouldBeTrue();
        renderer.ColorGlyphTint = Night;
        var night = Draw(renderer, ctx);

        night.Red.ShouldBeGreaterThan(0, "drawn at all after the trim");
        (night.Green, night.Blue).ShouldBe((0L, 0L), "the atlas rebuilt after the trim carries the renderer's tint");
    }

    // Draws 🔄 centred, twice (a glyph rasterized during a frame may first show in the next), and sums each channel of the second frame.
    private static (long Red, long Green, long Blue) Draw(VkRenderer renderer, VulkanContext ctx)
    {
        byte[] rgba = [];
        for (var frame = 0; frame < 2; frame++)
        {
            renderer.BeginOffscreenFrame(new RGBAColor32(0, 0, 0, 255)).ShouldBeTrue();
            var layout = new RectInt(new PointInt((int)Width, (int)Height), new PointInt(0, 0));
            renderer.DrawText("\U0001F504", EmojiFont, 40f, new RGBAColor32(255, 255, 255, 255), layout, TextAlign.Center, TextAlign.Center);
            renderer.EndOffscreenFrame();
            ctx.WaitOffscreenFrameComplete();
            rgba = ctx.ReadbackOffscreenRgba();
        }

        long r = 0, g = 0, b = 0;
        for (var i = 0; i < Width * Height; i++)
        {
            r += rgba[i * 4];
            g += rgba[i * 4 + 1];
            b += rgba[i * 4 + 2];
        }
        return (r, g, b);
    }
}
