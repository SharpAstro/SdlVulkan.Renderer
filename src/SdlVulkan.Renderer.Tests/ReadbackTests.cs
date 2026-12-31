using System;
using DIR.Lib;
using Shouldly;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// A picture comes out of the card's memory with its colours in place, and into memory that the caller keeps: whoever draws one page after another
/// used to leave two arrays of the size of a page behind for each.
/// </summary>
[Collection("OffscreenGpu")]
public sealed class ReadbackTests(OffscreenGpuFixture gpu)
{
    /// <summary>Four pixels are turned round at a time, and the ones that are left over one by one.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(31)]
    [InlineData(64)]
    public void RedAndBlueOfEveryPixelChangePlaces(int pixels)
    {
        var bgra = new byte[pixels * 4];
        for (var i = 0; i < bgra.Length; i++) bgra[i] = (byte)(i * 7 + 1);
        // Four bytes that are not alike behind it, for two that are could change places and nobody would know.
        var rgba = new byte[bgra.Length + 4];
        Beyond.CopyTo(rgba, bgra.Length);

        PixelOrder.CopySwapped(bgra, rgba);

        for (var i = 0; i < bgra.Length; i += 4)
            (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]).ShouldBe((bgra[i + 2], bgra[i + 1], bgra[i], bgra[i + 3]));
        rgba.AsSpan(bgra.Length).ToArray().ShouldBe(Beyond);
    }

    private static readonly byte[] Beyond = [11, 22, 33, 44];

    [Fact]
    public void RedAndBlueChangePlacesWhereTheyAre()
    {
        byte[] picture = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24];

        PixelOrder.SwapRedAndBlue(picture.AsSpan(0, 20));

        picture.ShouldBe([3, 2, 1, 4, 7, 6, 5, 8, 11, 10, 9, 12, 15, 14, 13, 16, 19, 18, 17, 20, 21, 22, 23, 24]);
    }

    [Fact]
    public void APictureIsReadIntoMemoryThatTheCallerKeeps()
    {
        if (gpu.Context is not { } ctx)
        {
            Assert.Skip("Vulkan runtime not available on this host");
            return;
        }

        const uint w = 67, h = 33;
        ctx.ResizeOffscreen(w, h);
        using var renderer = new VkRenderer(ctx, w, h);
        var kept = new byte[w * h * 4 + Beyond.Length];
        Beyond.CopyTo(kept, kept.Length - Beyond.Length);

        foreach (var ground in (ReadOnlySpan<RGBAColor32>)[new RGBAColor32(200, 40, 20, 255), new RGBAColor32(10, 60, 250, 255)])
        {
            renderer.BeginOffscreenFrame(ground).ShouldBeTrue();
            renderer.FillRectangle(new RectInt(new(40, 20), new(8, 4)), new RGBAColor32(0, 255, 90, 255));
            renderer.EndOffscreenFrame();
            ctx.WaitOffscreenFrameComplete();

            var picture = ctx.ReadbackOffscreenRgba();
            picture.Length.ShouldBe((int)(w * h * 4));
            (picture[0], picture[1], picture[2], picture[3]).ShouldBe((ground.Red, ground.Green, ground.Blue, ground.Alpha));
            var inside = (int)(10 * w + 20) * 4;
            (picture[inside], picture[inside + 1], picture[inside + 2]).ShouldBe(((byte)0, (byte)255, (byte)90));

            ctx.ReadbackOffscreenRgba(kept);
            kept.AsSpan(0, picture.Length).SequenceEqual(picture).ShouldBeTrue();
            kept.AsSpan(picture.Length).ToArray().ShouldBe(Beyond);
        }

        Should.Throw<ArgumentException>(() => ctx.ReadbackOffscreenRgba(kept.AsSpan(0, (int)(w * h * 4) - 1)));
    }
}
