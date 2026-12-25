using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using DIR.Lib;
using Shouldly;
using Vortice.Vulkan;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// What a mesh region holds beside lit solids: meshes that let what is behind them through, some coloured by corner, and some
/// with a picture on them. Each is tested against the solids around it, since that is what makes them part of a model and
/// not a drawing over it.
/// </summary>
/// <remarks>Clip space is given directly, as in <see cref="MeshRegionDepthTests"/>: a corner's Z is its depth, and a surface that
/// faces the light shows in its exact colour.</remarks>
[Collection("OffscreenGpu")]
public sealed partial class MeshRegionKindsTests(OffscreenGpuFixture gpu)
{
    private const uint Size = 64;
    private const int Centre = (int)Size / 2;

    private static readonly RGBAColor32 Black = new(0, 0, 0, 255);
    private static readonly RGBAColor32 White = new(255, 255, 255, 255);
    private static readonly RGBAColor32 Red = new(255, 0, 0, 255);
    private static readonly RGBAColor32 Green = new(0, 255, 0, 255);
    private static readonly RGBAColor32 Blue = new(0, 0, 255, 255);
    private static readonly RGBAColor32 HalfRed = new(255, 0, 0, 128);
    private static readonly RGBAColor32 HalfBlue = new(0, 0, 255, 128);
    private static readonly Vector3 Light = new(0f, 0f, 1f);
    private static readonly MeshLight Lamp = MeshLight.FromBothSides(Light);

    private static readonly float[] Identity =
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1,
    ];

    // --- See-through meshes --------------------------------------------------------------------------------------------

    private static void DrawPane(VkRenderer renderer, float[] vertices, RGBAColor32 color)
        => renderer.DrawMesh(vertices, Identity, MeshMaterial.Of(color), Lamp, isSeeThrough: true);

    /// <summary>Half of a red pane over green: both show, and the page under them stays as solid as it was, which a layer that is
    /// drawn over a window needs: an alpha left at the pane's would be a hole to whatever lies under the window.</summary>
    [Fact]
    public void ASeeThroughMeshMixesWithWhatIsBehindItAndLeavesTheTargetSolid()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var rgba = RenderFrame(ctx, renderer =>
        {
            renderer.FillRectangle(Everything, Green);
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            DrawPane(renderer, Solid(0.5f), HalfRed);
            renderer.EndMeshRegion();
        });
        ShouldBeNear(PixelAt(rgba, Centre, Centre), (128, 127, 0, 255));
    }

    [Fact]
    public void ASolidBehindASeeThroughMeshShowsThroughItAndOneInFrontHidesIt()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var behind = InRegion(ctx, renderer =>
        {
            renderer.DrawMesh(Solid(0.75f), Identity, Blue, Light);
            DrawPane(renderer, Solid(0.5f), HalfRed);
        });
        ShouldBeNear(PixelAt(behind, Centre, Centre), (128, 0, 127, 255));

        var inFront = InRegion(ctx, renderer =>
        {
            renderer.DrawMesh(Solid(0.25f), Identity, Blue, Light);
            DrawPane(renderer, Solid(0.5f), HalfRed);
        });
        PixelAt(inFront, Centre, Centre).ShouldBe((0, 0, 255, 255));
    }

    /// <summary>A mesh hides what is behind it once, however many walls it has there, and in whatever order they come it is the nearest that
    /// is seen: here the one turned to the light, and the others are dark.</summary>
    [Theory]
    [InlineData(0.25f, 0.5f, 0.75f)]
    [InlineData(0.75f, 0.5f, 0.25f)]
    [InlineData(0.5f, 0.25f, 0.75f)]
    public void ASeeThroughMeshIsItsNearestSurfaceAlone(params float[] walls)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var rgba = InRegion(ctx, renderer =>
        {
            renderer.DrawMesh(Solid(0.9f), Identity, Blue, Light);
            DrawPane(renderer, [.. walls.SelectMany(z => Solid(z, z == walls.Min() ? Vector3.UnitZ : Vector3.UnitX))], HalfRed);
        });
        ShouldBeNear(PixelAt(rgba, Centre, Centre), (128, 0, 127, 255));
    }

    /// <summary>Of two see-through meshes both are seen when the farther is drawn first. The other way round it lies behind one that is there
    /// already, and is hidden.</summary>
    [Fact]
    public void ASeeThroughMeshHidesWhatIsDrawnBehindItAfterIt()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        ShouldBeNear(PixelAt(Draw((0.75f, HalfBlue), (0.25f, HalfRed)), Centre, Centre), (128, 0, 64, 255));
        ShouldBeNear(PixelAt(Draw((0.25f, HalfRed), (0.75f, HalfBlue)), Centre, Centre), (128, 0, 0, 255));

        byte[] Draw(params (float Depth, RGBAColor32 Color)[] panes) => InRegion(ctx, renderer =>
        {
            foreach (var (depth, color) in panes) DrawPane(renderer, Solid(depth), color);
        });
    }

    /// <summary>
    /// A see-through triangle by itself is drawn in one pass, and looks as it does in a mesh with another: over what is behind it, over
    /// one that was drawn in its very plane, before one that is drawn behind it later, and hidden by a solid in front of it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneSeeThroughTriangleIsDrawnAsAMeshIs(bool hasPicture)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        using var white = Plain(ctx, White);
        var (alone, inAMesh) = (Draw(isAlone: true), Draw(isAlone: false));
        ShouldBeNear(PixelAt(alone, 8, Centre), (128, 0, 127, 255));
        ShouldBeNear(PixelAt(alone, 24, Centre), (64, 128, 63, 255));
        ShouldBeNear(PixelAt(alone, 40, Centre), (128, 0, 127, 255));
        ShouldBeNear(PixelAt(alone, 60, Centre), (255, 255, 255, 255));
        alone.ShouldBe(inAMesh);

        byte[] Draw(bool isAlone) => InRegion(ctx, renderer =>
        {
            renderer.DrawMesh(Solid(0.9f), Identity, Blue, Light);
            renderer.DrawMesh(Strip(0.75f, 1f, 0.1f), Identity, White, Light);
            Triangle(renderer, -1f, 1f, 0.5f, HalfRed, isAlone);
            Triangle(renderer, -0.5f, 0f, 0.5f, new RGBAColor32(0, 255, 0, 128), isAlone);
            Triangle(renderer, 0f, 0.5f, 0.7f, new RGBAColor32(0, 255, 0, 128), isAlone);
        });

        // A triangle that covers the strip from left to right, beside itself left and right for a mesh of two.
        void Triangle(VkRenderer renderer, float left, float right, float z, RGBAColor32 color, bool isAlone)
        {
            float[] corners = hasPicture ? WithPicture(z, Vector3.UnitZ) : Solid(z);
            var each = corners.Length / 6;
            corners = corners[..(3 * each)];
            Vector2[] at = [new(left, -9f), new(right, 0f), new(left, 9f)];
            for (var i = 0; i < 3; i++) (corners[i * each], corners[i * each + 1]) = (at[i].X, at[i].Y);
            if (!isAlone)
            {
                var beside = (float[])corners.Clone();
                for (var i = 0; i < 3; i++) beside[i * each] += 9f;
                corners = [.. corners, .. beside];
            }
            if (hasPicture) renderer.DrawTexturedMesh(corners, white.DescriptorSet, Identity, MeshMaterial.Of(color), Lamp, isSeeThrough: true);
            else DrawPane(renderer, corners, color);
        }

        static float[] Strip(float left, float right, float z)
        {
            var corners = Solid(z);
            for (var i = 0; i < corners.Length; i += 6) corners[i] = corners[i] < 0f ? left : right;
            return corners;
        }
    }

    [Fact]
    public void ASeeThroughMeshKeptInABufferIsDrawnFromItsPlaceInIt()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var rgba = FromBuffer(ctx, [.. LeftHalf(0.25f), .. Solid(0.75f)], (renderer, buffer) =>
            renderer.DrawMesh(buffer, 6 * VkMeshPipeline.VertexStride, 6, Identity, MeshMaterial.Of(HalfRed), Lamp, isSeeThrough: true));
        ShouldBeNear(PixelAt(rgba, 8, Centre), (128, 0, 0, 255));
        ShouldBeNear(PixelAt(rgba, 56, Centre), (128, 0, 0, 255));
    }

    // --- A mesh with a picture on it ----------------------------------------------------------------------------------

    /// <summary>The picture's four quarters each where the corners' coordinates put them, shaded as a mesh is and multiplied by the
    /// draw's colour, behind a nearer solid and before a farther one.</summary>
    [Fact]
    public void APictureLiesOnTheMeshWhereItsCoordinatesPutIt()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        using var picture = Quarters(ctx, alpha: 255);
        var plain = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawMesh(Solid(0.75f), Identity, Black, Light);
            renderer.DrawTexturedMesh(WithPicture(0.5f, Vector3.UnitZ), picture.DescriptorSet, Identity, MeshMaterial.Of(White), Lamp);
            renderer.DrawMesh(LeftHalf(0.25f), Identity, White, Light);
            renderer.EndMeshRegion();
        });
        PixelAt(plain, 16, 16).ShouldBe((255, 255, 255, 255), "the solid in front of it");
        PixelAt(plain, 48, 16).ShouldBe((0, 255, 0, 255), "the picture's right upper quarter");
        PixelAt(plain, 48, 48).ShouldBe((255, 255, 0, 255), "its right lower quarter");

        // At 60 degrees to the light: a quarter and half of three quarters, 0.625, of a picture taken down to half its green.
        var shaded = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawTexturedMesh(WithPicture(0.5f, new Vector3(MathF.Sqrt(3f) / 2f, 0f, 0.5f)), picture.DescriptorSet, Identity,
                MeshMaterial.Of(new RGBAColor32(255, 128, 255, 255)), Lamp);
            renderer.EndMeshRegion();
        });
        ShouldBeNear(PixelAt(shaded, 16, 16), (159, 0, 0, 255));
        ShouldBeNear(PixelAt(shaded, 48, 16), (0, 80, 0, 255));

        // A highlight is added to it, whatever the picture has there.
        var lit = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawTexturedMesh(WithPicture(0.5f, Vector3.UnitZ), picture.DescriptorSet, Identity,
                MeshMaterial.Of(White, new Vector3(0.2f, 0.4f, 0.6f), 20f), Lamp);
            renderer.EndMeshRegion();
        });
        ShouldBeNear(PixelAt(lit, 16, 16), (255, 102, 153, 255));
    }

    // --- All of them ---------------------------------------------------------------------------------------------------

    /// <summary>Outside a region none of them draws, like a mesh.</summary>
    [Fact]
    public void NothingIsDrawnOutsideARegion()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        using var picture = Quarters(ctx, alpha: 255);
        var rgba = RenderFrame(ctx, renderer =>
        {
            DrawPane(renderer, Solid(0.5f), HalfRed);
            renderer.DrawColoredMesh(Pane(0.5f, Red), Identity, Lamp);
            renderer.DrawTexturedMesh(WithPicture(0.5f, Vector3.UnitZ), picture.DescriptorSet, Identity, MeshMaterial.Of(White), Lamp);
            renderer.DrawMirrored(Solid(0.5f), picture.DescriptorSet, Identity, Vector3.One, Lamp);
        });
        PixelAt(rgba, Centre, Centre).ShouldBe((0, 0, 0, 255));
    }

    /// <summary>Every kind of draw in one region, over more frames than are in flight and at four samples, under the validation
    /// layer: it sees what a driver does not report.</summary>
    [Fact]
    public async Task ARegionOfEveryKindIsSilentUnderTheValidationLayer()
    {
        if (!ValidatedOffscreen.TryCreate(Size, Size, out var ctx, out var messenger, out var api, out var skip,
                VkSampleCountFlags.Count4))
        {
            Assert.Skip(skip);
            return;
        }

        ValidatedOffscreen.Messages.Clear();
        var isStuck = false;
        try
        {
            var run = Task.Run(() => DrawEveryKind(ctx!), TestContext.Current.CancellationToken);
            isStuck = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken)) != run;
            if (isStuck) Assert.Fail($"the frames did not finish. Messages so far:\n{ValidatedOffscreen.DumpMessages()}");
            await run;
            var offences = ValidatedOffscreen.Messages
                .Where(m => ValidatedOffscreen.IsError(m) || ValidatedOffscreen.IsSyncHazard(m))
                .ToArray();
            Assert.True(offences.Length == 0, string.Join("\n\n", offences));
        }
        finally
        {
            if (!isStuck) ValidatedOffscreen.Destroy(ctx, messenger, api);
        }
    }

    private static void DrawEveryKind(VulkanContext ctx)
    {
        ctx.RequireMeshDepth();
        using var renderer = new VkRenderer(ctx, Size, Size);
        using var picture = Quarters(ctx, alpha: 255);
        using var tiled = Tiled(ctx, QuartersRgba, 8, 8);
        for (var frame = 0; frame < 2 * VulkanContext.MaxFramesInFlight + 1; frame++)
        {
            if (!renderer.BeginOffscreenFrame(Black)) continue;
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawMesh(Solid(0.75f), Identity, Blue, Light);
            renderer.DrawTexturedMesh(WithPicture(0.6f, Vector3.UnitZ), picture.DescriptorSet, Identity, MeshMaterial.Of(White), Lamp);
            renderer.DrawColoredMesh(Pane(0.4f, Red), Identity, Lamp);
            renderer.DrawMirrored(Solid(0.4f), tiled.DescriptorSet, Identity, new Vector3(0.5f), Lamp);
            DrawPane(renderer, Solid(0.3f), HalfRed);
            renderer.DrawColoredMesh(Pane(0.25f, HalfBlue), Identity, AsItIs, Lamp, isSeeThrough: true);
            renderer.DrawTexturedMesh(WithPicture(0.2f, Vector3.UnitZ, repeats: 3f), tiled.DescriptorSet, Identity, MeshMaterial.Of(HalfBlue), Beside, isSeeThrough: true);
            renderer.EndMeshRegion();
            renderer.FillRectangle(new RectInt(new PointInt((int)Size, 8), new PointInt(0, 0)), Green);
            renderer.EndOffscreenFrame();
            ctx.WaitOffscreenFrameComplete();
        }
    }

    // --- What they are made of ----------------------------------------------------------------------------------------

    private static readonly RectInt Everything = new(new PointInt((int)Size, (int)Size), new PointInt(0, 0));

    private static void Skip() => Assert.Skip("Vulkan runtime not available on this host");

    private static readonly Vector2[] Corners = [new(-1f, -1f), new(1f, -1f), new(1f, 1f), new(-1f, -1f), new(1f, 1f), new(-1f, 1f)];

    private static float[] Solid(float z, Vector3? normal = null)
    {
        var n = normal ?? Vector3.UnitZ;
        return [.. Corners.SelectMany(c => new[] { c.X, c.Y, z, n.X, n.Y, n.Z })];
    }

    private static float[] LeftHalf(float z) => [.. Corners.SelectMany(c => new[] { MathF.Min(c.X, 0f), c.Y, z, 0f, 0f, 1f })];

    /// <summary>Over the whole region, the picture's first texel at its upper left, or that at <paramref name="from"/> of it, and so often
    /// across and down as <paramref name="repeats"/> says.</summary>
    private static float[] WithPicture(float z, Vector3 n, float repeats = 1f, float from = 0f)
        => [.. Corners.SelectMany(c => new[] { c.X, c.Y, z, n.X, n.Y, n.Z, from + repeats * (c.X + 1f) / 2f, from + repeats * (c.Y + 1f) / 2f })];

    private static ColoredMeshVertex[] Pane(float z, RGBAColor32 color)
        => [.. Corners.Select(c => new ColoredMeshVertex(new Vector3(c, z), Vector3.UnitZ, color))];

    /// <summary>A picture of 8 x 8: red and green over blue and yellow, all of one opacity.</summary>
    private static VkTexture Quarters(VulkanContext ctx, byte alpha)
    {
        const int side = 8;
        var bgra = new byte[side * side * 4];
        for (var i = 0; i < side * side; i++)
        {
            var (isRight, isLower) = (i % side >= side / 2, i / side >= side / 2);
            bgra[i * 4] = (byte)(!isRight && isLower ? 255 : 0);
            bgra[i * 4 + 1] = (byte)(isRight ? 255 : 0);
            bgra[i * 4 + 2] = (byte)(isRight == isLower ? 255 : 0);
            bgra[i * 4 + 3] = alpha;
        }
        return VkTexture.CreateFromBgra(ctx, bgra, side, side);
    }

    /// <summary>A region into which <paramref name="draw"/> draws from a buffer that holds <paramref name="floats"/>.</summary>
    private static byte[] FromBuffer(VulkanContext ctx, ReadOnlySpan<float> floats, Action<VkRenderer, VkBuffer> draw)
    {
        ctx.ResizeOffscreen(Size, Size);
        ctx.RequireMeshDepth();
        using var renderer = new VkRenderer(ctx, Size, Size);
        var (buffer, memory) = renderer.CreatePersistentVertexBuffer(floats);
        renderer.BeginOffscreenFrame(Black).ShouldBeTrue();
        renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
        draw(renderer, buffer);
        renderer.EndMeshRegion();
        renderer.EndOffscreenFrame();
        ctx.WaitOffscreenFrameComplete();
        var rgba = ctx.ReadbackOffscreenRgba();
        renderer.DestroyBuffer(buffer, memory);
        return rgba;
    }

    private static byte[] RenderFrame(VulkanContext ctx, Action<VkRenderer> draw)
    {
        ctx.ResizeOffscreen(Size, Size);
        ctx.RequireMeshDepth();
        // The offscreen context belongs to the shared collection fixture; never dispose it here.
        using var renderer = new VkRenderer(ctx, Size, Size);
        renderer.BeginOffscreenFrame(Black).ShouldBeTrue();
        draw(renderer);
        renderer.EndOffscreenFrame();
        ctx.WaitOffscreenFrameComplete();
        return ctx.ReadbackOffscreenRgba();
    }

    private static (int R, int G, int B, int A) PixelAt(byte[] rgba, int x, int y)
    {
        var i = (y * (int)Size + x) * 4;
        return (rgba[i], rgba[i + 1], rgba[i + 2], rgba[i + 3]);
    }

    /// <summary>Within one level of each other, which is what rounding a mix to 8 bits may cost.</summary>
    private static void ShouldBeNear((int R, int G, int B, int A) actual, (int R, int G, int B, int A) expected)
    {
        actual.R.ShouldBeInRange(expected.R - 1, expected.R + 1);
        actual.G.ShouldBeInRange(expected.G - 1, expected.G + 1);
        actual.B.ShouldBeInRange(expected.B - 1, expected.B + 1);
        actual.A.ShouldBe(expected.A);
    }
}
