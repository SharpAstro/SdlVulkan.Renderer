using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using DIR.Lib;
using Shouldly;
using Vortice.Vulkan;
using Xunit;
using static Vortice.Vulkan.Vulkan;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// What a mesh region holds beside lit solids: triangles that let what is behind them through, edges as lines, and a mesh
/// with a picture on it. Each is tested against the solids around it, since that is what makes them part of a model and
/// not a drawing over it.
/// </summary>
/// <remarks>Clip space is given directly, as in <see cref="MeshRegionDepthTests"/>: a corner's Z is its depth, and a surface that
/// faces the light shows in its exact colour.</remarks>
[Collection("OffscreenGpu")]
public sealed class MeshRegionKindsTests(OffscreenGpuFixture gpu)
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

    private static readonly float[] Identity =
    [
        1, 0, 0, 0,
        0, 1, 0, 0,
        0, 0, 1, 0,
        0, 0, 0, 1,
    ];

    // --- See-through triangles ---------------------------------------------------------------------------------------

    /// <summary>Half of a red pane over green: both show, and the page under them stays as solid as it was, which a layer that is
    /// drawn over a window needs: an alpha left at the pane's would be a hole to whatever lies under the window.</summary>
    [Fact]
    public void ASeeThroughPaneMixesWithWhatIsBehindItAndLeavesTheTargetSolid()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var rgba = RenderFrame(ctx, renderer =>
        {
            renderer.FillRectangle(Everything, Green);
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawBlendedMesh(Pane(0.5f, HalfRed), InOrder(1), Identity, Light, 0f, 0f);
            renderer.EndMeshRegion();
        });
        ShouldBeNear(PixelAt(rgba, Centre, Centre), (128, 127, 0, 255));
    }

    [Fact]
    public void ASolidBehindAPaneShowsThroughItAndOneInFrontHidesIt()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var behind = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawMesh(Solid(0.75f), Identity, Blue, Light);
            renderer.DrawBlendedMesh(Pane(0.5f, HalfRed), InOrder(1), Identity, Light, 0f, 0f);
            renderer.EndMeshRegion();
        });
        ShouldBeNear(PixelAt(behind, Centre, Centre), (128, 0, 127, 255));

        var inFront = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawMesh(Solid(0.25f), Identity, Blue, Light);
            renderer.DrawBlendedMesh(Pane(0.5f, HalfRed), InOrder(1), Identity, Light, 0f, 0f);
            renderer.EndMeshRegion();
        });
        PixelAt(inFront, Centre, Centre).ShouldBe((0, 0, 255, 255));
    }

    /// <summary>Two panes, both drawn whichever is nearer: a pane leaves no depth. What comes out is the order they were given in,
    /// the later one over the earlier, so the caller's sorting is what the reader sees.</summary>
    [Fact]
    public void PanesAreDrawnInTheOrderOfTheirIndicesAndHideNothing()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        BlendedMeshVertex[] panes = [.. Pane(0.75f, HalfBlue), .. Pane(0.25f, HalfRed)];
        uint[] backToFront = InOrder(2);
        uint[] frontToBack = [.. backToFront.AsSpan(6), .. backToFront.AsSpan(0, 6)];

        ShouldBeNear(PixelAt(Draw(backToFront), Centre, Centre), (128, 0, 64, 255));
        ShouldBeNear(PixelAt(Draw(frontToBack), Centre, Centre), (64, 0, 128, 255));

        byte[] Draw(uint[] indices) => RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawBlendedMesh(panes, indices, Identity, Light, 0f, 0f);
            renderer.EndMeshRegion();
        });
    }

    /// <summary>A pane that lies in a solid shows on it when its corners have a share of the bias, and not when they have less than
    /// the most the solid was drawn nearer by; what is left of a share past the most is not counted. The bias is one of the depth
    /// a corner is drawn at, whatever it is divided by to get there.</summary>
    [Theory]
    [InlineData(0f, 1f, 1f, false)]
    [InlineData(0.1f, 1f, 1f, false)]
    [InlineData(0.5f, 1f, 1f, true)]
    [InlineData(0.5f, 1f, 100f, true)]
    [InlineData(0.1f, 1f, 0.01f, false)]
    [InlineData(1f, 0.001f, 1f, false)]
    public void APaneIsDrawnNearerByItsShareOfTheBias(float nearer, float most, float divisor, bool isSeen)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var rgba = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            // 0.002 nearer than the pane lies, which is a fifth of the pane's bias.
            renderer.DrawMesh(Solid(0.498f), Identity, Blue, Light);
            BlendedMeshVertex[] pane = [.. Corners.Select(c => new BlendedMeshVertex(new Vector3(c, 0.5f), Vector3.UnitZ, HalfRed, nearer))];
            renderer.DrawBlendedMesh(pane, InOrder(1), [.. Identity.Select(v => v * divisor)], Light, 0f, 0f, 0.01f, most);
            renderer.EndMeshRegion();
        });
        (PixelAt(rgba, Centre, Centre).R > 64).ShouldBe(isSeen);
    }

    /// <summary>A solid pane is a solid: a surface that is drawn see-through looks no different from one drawn as a mesh but for
    /// what comes through it, its shade and its highlight included.</summary>
    [Theory]
    [InlineData(1f, 0f)]
    [InlineData(0.5f, 0.4f)]
    [InlineData(0.9f, 0.4f)]
    public void APaneOfFullOpacityIsLitAsAMeshIs(float facing, float highlight)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var normal = new Vector3(MathF.Sqrt(1f - facing * facing), 0f, facing);
        var colour = new RGBAColor32(200, 120, 40, 255);
        var toWhite = new Vector3(255 - 200, 255 - 120, 255 - 40) / 255f * highlight;
        var asMesh = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawMesh(Solid(0.5f, normal), Identity, colour, Light, toWhite, 20f);
            renderer.EndMeshRegion();
        });
        var asPane = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawBlendedMesh(Pane(0.5f, colour, normal), InOrder(1), Identity, Light, highlight, 20f);
            renderer.EndMeshRegion();
        });
        ShouldBeNear(PixelAt(asPane, Centre, Centre), PixelAt(asMesh, Centre, Centre));
        PixelAt(asMesh, Centre, Centre).G.ShouldBeInRange(60, 180);
    }

    /// <summary>A pane without a direction is not lit: it has the colour it was given, wherever the light stands and however much
    /// of a highlight there is.</summary>
    [Fact]
    public void APaneWithoutADirectionKeepsItsColour()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var rgba = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawBlendedMesh(Pane(0.5f, new RGBAColor32(200, 120, 40, 255), Vector3.Zero), InOrder(1), Identity, Light, 0.4f, 20f);
            renderer.EndMeshRegion();
        });
        ShouldBeNear(PixelAt(rgba, Centre, Centre), (200, 120, 40, 255));
    }

    [Fact]
    public void PanesKeptInABufferAreDrawnFromTheirPlaceInIt()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        BlendedMeshVertex[] panes = [.. Pane(0.75f, HalfBlue), .. Pane(0.25f, HalfRed)];
        ctx.ResizeOffscreen(Size, Size);
        ctx.RequireMeshDepth();
        using var renderer = new VkRenderer(ctx, Size, Size);
        var (buffer, memory) = renderer.CreatePersistentVertexBuffer(System.Runtime.InteropServices.MemoryMarshal.Cast<BlendedMeshVertex, float>(panes));
        renderer.BeginOffscreenFrame(Black).ShouldBeTrue();
        renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
        renderer.DrawBlendedMesh(buffer, 6 * BlendedMeshVertex.Stride, InOrder(1), Identity, Light, 0f, 0f);
        renderer.EndMeshRegion();
        renderer.EndOffscreenFrame();
        ctx.WaitOffscreenFrameComplete();
        var rgba = ctx.ReadbackOffscreenRgba();
        renderer.DestroyBuffer(buffer, memory);

        ShouldBeNear(PixelAt(rgba, Centre, Centre), (128, 0, 0, 255));
    }

    /// <summary>The corners and their order both go through the frame's ring, and writing the second may move the ring to a larger
    /// buffer: the corners are read from the one they were written to.</summary>
    [Fact]
    public void PanesWhoseIndicesOutgrowTheRingAreDrawnFromBothBuffers()
    {
        const uint ringBytes = 4096;
        if (!TryCreateContext(ringBytes, out var ctx)) { Skip(); return; }
        using (ctx)
        {
            ctx.RequireMeshDepth();
            using var renderer = new VkRenderer(ctx, Size, Size);
            // The same two triangles over and over, the first of them red and all the rest beyond the far end, where nothing is drawn.
            BlendedMeshVertex[] panes = [.. Pane(0.5f, HalfRed), .. Pane(2f, White)];
            var indices = new uint[3000];
            for (var i = 0; i < indices.Length; i++) indices[i] = (uint)(i < 6 ? i : 6 + i % 6);

            renderer.BeginOffscreenFrame(Black).ShouldBeTrue();
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawBlendedMesh(panes, indices, Identity, Light, 0f, 0f);
            renderer.EndMeshRegion();
            renderer.EndOffscreenFrame();
            ctx.WaitOffscreenFrameComplete();

            ctx.VertexRingGrownMidFrame.ShouldBe(1, "the indices should not have fitted beside the corners");
            ShouldBeNear(PixelAt(ctx.ReadbackOffscreenRgba(), Centre, Centre), (128, 0, 0, 255));
        }
    }

    // --- Edges -------------------------------------------------------------------------------------------------------

    /// <summary>A line as wide as asked, in pixels, however the region is shaped: across a region twice as wide as it is high a
    /// width taken in clip space would be twice as thick one way as the other.</summary>
    [Theory]
    [InlineData(64f, 64f, 4)]
    [InlineData(64f, 32f, 4)]
    [InlineData(64f, 32f, 9)]
    public void AnEdgeIsAsManyPixelsWideAsAskedWhicheverWayItRuns(float regionWidth, float regionHeight, int width)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        MeshEdge[] level = [new(new(-0.8f, 0f, 0.5f), new(0.8f, 0f, 0.5f))];
        MeshEdge[] upright = [new(new(0f, -0.8f, 0.5f), new(0f, 0.8f, 0.5f))];

        var across = DrawEdges(ctx, level, regionWidth, regionHeight, width);
        var down = DrawEdges(ctx, upright, regionWidth, regionHeight, width);
        var (middleX, middleY) = ((int)regionWidth / 2, (int)regionHeight / 2);
        Enumerable.Range(0, (int)Size).Count(y => PixelAt(across, middleX, y).R > 128).ShouldBe(width);
        Enumerable.Range(0, (int)Size).Count(x => PixelAt(down, x, middleY).R > 128).ShouldBe(width);
    }

    [Fact]
    public void AnEdgeBehindASurfaceIsHiddenAndOneInItIsNot()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var rgba = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawMesh(Solid(0.5f), Identity, Blue, Light);
            // The upper line lies in the surface, and is drawn a little nearer; the lower one is behind it.
            renderer.DrawMeshEdges([new(new(-0.8f, -0.5f, 0.5f), new(0.8f, -0.5f, 0.5f))], Identity, Red, 4f, 0.001f, default, false);
            renderer.DrawMeshEdges([new(new(-0.8f, 0.5f, 0.6f), new(0.8f, 0.5f, 0.6f))], Identity, Red, 4f, 0.001f, default, false);
            renderer.EndMeshRegion();
        });
        PixelAt(rgba, Centre, (int)Size / 4).ShouldBe((255, 0, 0, 255), "the line in the surface");
        PixelAt(rgba, Centre, 3 * (int)Size / 4).ShouldBe((0, 0, 255, 255), "the line behind it");
    }

    /// <summary>
    /// The outline of a roof seen from above: its ridge is no outline, since both of its sides are turned to the viewer; seen from
    /// one side it is one. The four directions are every way two faces can stand to the viewer.
    /// </summary>
    [Theory]
    [InlineData(0f, 0f, 1f, false)]      // Both sides turned to the viewer.
    [InlineData(0f, 0f, -1f, false)]     // Both away.
    [InlineData(0f, 1f, 0.1f, true)]     // One of each.
    [InlineData(0f, -1f, 0.1f, true)]    // The other of each.
    public void OnlyAnEdgeBetweenAFaceTurnedToTheViewerAndOneTurnedAwayIsOutline(float x, float y, float z, bool isOutline)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var ridge = new MeshEdge(new(-0.8f, 0f, 0.5f), new(0.8f, 0f, 0.5f), new(0f, 1f, 1f), new(0f, -1f, 1f));
        var rgba = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawMeshEdges([ridge], Identity, Red, 4f, 0f, new Vector4(x, y, z, 0f), true);
            renderer.EndMeshRegion();
        });
        (PixelAt(rgba, Centre, Centre).R > 128).ShouldBe(isOutline);
    }

    /// <summary>In a perspective the viewer is a place, and the same edge is outline from beside the roof and not from above it.</summary>
    [Theory]
    [InlineData(0f, 0f, 9f, false)]
    [InlineData(0f, 9f, 0.6f, true)]
    [InlineData(0f, 0.2f, 0.6f, true)]
    [InlineData(0f, 0.05f, 0.7f, false)]
    public void AnOutlineIsReckonedFromWhereTheViewerStands(float x, float y, float z, bool isOutline)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var ridge = new MeshEdge(new(-0.8f, 0f, 0.5f), new(0.8f, 0f, 0.5f), new(0f, 1f, 1f), new(0f, -1f, 1f));
        var rgba = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawMeshEdges([ridge], Identity, Red, 4f, 0f, new Vector4(x, y, z, 1f), true);
            renderer.EndMeshRegion();
        });
        (PixelAt(rgba, Centre, Centre).R > 128).ShouldBe(isOutline);
    }

    /// <summary>
    /// Faces that look every way there is, each seen from a hair before its edge and from a hair behind it: folding a direction to
    /// two numbers and back keeps it to well under a degree wherever it points.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFacesDirectionIsKeptWhereverItLooks(bool isAway)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        const int columns = 8, rows = 8;
        var rgba = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            for (var i = 0; i < columns * rows; i++)
            {
                // Spread evenly over the ball (a Fibonacci spiral), and one direction square to it.
                var height = 1f - 2f * (i + 0.5f) / (columns * rows);
                var (sin, cos) = MathF.SinCos(i * 2.399963f);
                var radius = MathF.Sqrt(1f - height * height);
                var face = new Vector3(radius * cos, height, radius * sin);
                var beside = Vector3.Normalize(Vector3.Cross(face, MathF.Abs(height) < 0.7f ? Vector3.UnitY : Vector3.UnitX));
                // The other face looks at the viewer, so the edge is outline when this one is turned away.
                var viewer = beside + face * (isAway ? -0.01f : 0.01f);
                var at = new Vector3((i % columns + 0.5f) / columns * 2f - 1f, (i / columns + 0.5f) / rows * 2f - 1f, 0.5f);
                var along = new Vector3(0.05f, 0f, 0f);
                renderer.DrawMeshEdges([new MeshEdge(at - along, at + along, face, beside)], Identity, Red, 4f, 0f, new Vector4(viewer, 0f), true);
            }
            renderer.EndMeshRegion();
        });
        for (var i = 0; i < columns * rows; i++)
            (PixelAt(rgba, i % columns * 8 + 4, i / columns * 8 + 4).R > 128).ShouldBe(isAway, $"direction {i}");
    }

    /// <summary>
    /// An edge that starts level with the viewer, or behind them, is drawn from the near end on: its first end has no place on the
    /// screen, or that of a point on the other side.
    /// </summary>
    [Theory]
    [InlineData(-3f)]
    [InlineData(0f)]
    [InlineData(0.5f)]
    public void AnEdgeThatStartsBehindTheViewerIsDrawnFromTheNearEnd(float start)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        // Looking along +z from the origin, near end at 1: x' = x / z, depth = (z - 1) * 1.25 / z, so 1 is 0 and 5 is 1.
        float[] perspective =
        [
            1, 0, 0, 0,
            0, 1, 0, 0,
            0, 0, 1.25f, 1,
            0, 0, -1.25f, 0,
        ];
        // To 4 before the viewer, always 0.5 to the right: on the screen from x' = 0.5, where it passes the near end, to 0.125, and
        // the half width a line reaches past its ends: columns 36 to 48 and two more at both.
        foreach (var isReversed in new[] { false, true })
        {
            var (from, to) = (new Vector3(0.5f, 0f, start), new Vector3(0.5f, 0f, 4f));
            var rgba = DrawEdges(ctx, [isReversed ? new(to, from) : new(from, to)], Size, Size, 4, perspective);
            var drawn = Enumerable.Range(0, (int)Size).Where(x => PixelAt(rgba, x, Centre).R > 128).ToArray();
            drawn.ShouldBe(Enumerable.Range(34, 50 - 34), $"reversed: {isReversed}");
            Enumerable.Range(0, (int)Size).Count(y => PixelAt(rgba, 42, y).R > 128).ShouldBe(4);
        }

        var behind = DrawEdges(ctx, [new(new(0.5f, 0f, -3f), new(0.2f, 0f, -1f))], Size, Size, 4, perspective);
        for (var x = 0; x < Size; x++) PixelAt(behind, x, Centre).R.ShouldBe(0, "an edge wholly behind the viewer");
    }

    /// <summary>A line that runs aslant is as wide as one that does not, on a surface three times as wide as it is high too.</summary>
    [Fact]
    public void AnEdgeThatRunsAslantIsAsWide()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        const uint width = 192, height = 64;
        ctx.ResizeOffscreen(width, height);
        ctx.RequireMeshDepth();
        using var renderer = new VkRenderer(ctx, width, height);
        renderer.BeginOffscreenFrame(Black).ShouldBeTrue();
        renderer.BeginMeshRegion(0f, 0f, width, height).ShouldBeTrue();
        // From 24, 8 to 168, 56: three across for each one down.
        renderer.DrawMeshEdges([new(new(-0.75f, -0.75f, 0.5f), new(0.75f, 0.75f, 0.5f))], Identity, Red, 6f, 0f, default, false);
        renderer.EndMeshRegion();
        renderer.EndOffscreenFrame();
        ctx.WaitOffscreenFrameComplete();
        var rgba = ctx.ReadbackOffscreenRgba();

        var covered = 0;
        for (var i = 0; i < rgba.Length; i += 4) covered += rgba[i] > 128 ? 1 : 0;
        // As long as it is with half its width at both ends, by its width.
        var length = MathF.Sqrt(144f * 144f + 48f * 48f) + 6f;
        ((float)covered).ShouldBeInRange(length * 6f * 0.97f, length * 6f * 1.03f);
    }

    /// <summary>An edge seen end on is a dot as wide as a line, so a corner does not lose a point where one of its edges runs away
    /// from the viewer; and lines that meet close the corner between them.</summary>
    [Fact]
    public void AnEdgeSeenEndOnIsADotAndTwoThatMeetCloseTheirCorner()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var dot = DrawEdges(ctx, [new(new(0f, 0f, 0.2f), new(0f, 0f, 0.8f))], Size, Size, 6);
        Enumerable.Range(0, (int)Size).Count(x => PixelAt(dot, x, Centre).R > 128).ShouldBe(6);
        Enumerable.Range(0, (int)Size).Count(y => PixelAt(dot, Centre, y).R > 128).ShouldBe(6);

        MeshEdge[] corner = [new(new(0f, 0f, 0.5f), new(0.8f, 0f, 0.5f)), new(new(0f, 0f, 0.5f), new(0f, 0.8f, 0.5f))];
        var met = DrawEdges(ctx, corner, Size, Size, 6);
        PixelAt(met, Centre - 2, Centre - 2).R.ShouldBeGreaterThan(128, "the outside of the corner");
    }

    [Fact]
    public void EdgesKeptInABufferAreDrawnFromTheirPlaceInIt()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        MeshEdge[] edges =
        [
            new(new(-0.8f, -0.5f, 0.5f), new(0.8f, -0.5f, 0.5f)),
            new(new(-0.8f, 0f, 0.5f), new(0.8f, 0f, 0.5f)),
            new(new(-0.8f, 0.5f, 0.5f), new(0.8f, 0.5f, 0.5f)),
        ];
        ctx.ResizeOffscreen(Size, Size);
        ctx.RequireMeshDepth();
        using var renderer = new VkRenderer(ctx, Size, Size);
        var (buffer, memory) = renderer.CreatePersistentVertexBuffer(System.Runtime.InteropServices.MemoryMarshal.Cast<MeshEdge, float>(edges));
        renderer.BeginOffscreenFrame(Black).ShouldBeTrue();
        renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
        renderer.DrawMeshEdges(buffer, MeshEdge.Stride, 2, Identity, Red, 4f, 0f, default, false);
        renderer.EndMeshRegion();
        renderer.EndOffscreenFrame();
        ctx.WaitOffscreenFrameComplete();
        var rgba = ctx.ReadbackOffscreenRgba();
        renderer.DestroyBuffer(buffer, memory);

        PixelAt(rgba, Centre, (int)Size / 4).R.ShouldBe(0, "the first edge was left out");
        PixelAt(rgba, Centre, Centre).R.ShouldBe(255);
        PixelAt(rgba, Centre, 3 * (int)Size / 4).R.ShouldBe(255);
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
            renderer.DrawTexturedMesh(WithPicture(0.5f, Vector3.UnitZ), picture.DescriptorSet, Identity, White, Light, default, 0f);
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
                new RGBAColor32(255, 128, 255, 255), Light, default, 0f);
            renderer.EndMeshRegion();
        });
        ShouldBeNear(PixelAt(shaded, 16, 16), (159, 0, 0, 255));
        ShouldBeNear(PixelAt(shaded, 48, 16), (0, 80, 0, 255));

        // A highlight is added to it, whatever the picture has there.
        var lit = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawTexturedMesh(WithPicture(0.5f, Vector3.UnitZ), picture.DescriptorSet, Identity, White, Light, new Vector3(0.2f, 0.4f, 0.6f), 20f);
            renderer.EndMeshRegion();
        });
        ShouldBeNear(PixelAt(lit, 16, 16), (255, 102, 153, 255));
    }

    [Fact]
    public void WhereAPictureIsEmptyThereIsAHole()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        using var picture = Quarters(ctx, alpha: 0);
        var rgba = RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawTexturedMesh(WithPicture(0.25f, Vector3.UnitZ), picture.DescriptorSet, Identity, White, Light, default, 0f);
            // Behind it and drawn after it: a hole that had left its depth would hide this.
            renderer.DrawMesh(Solid(0.75f), Identity, Blue, Light);
            renderer.EndMeshRegion();
        });
        PixelAt(rgba, Centre, Centre).ShouldBe((0, 0, 255, 255));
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
            renderer.DrawBlendedMesh(Pane(0.5f, HalfRed), InOrder(1), Identity, Light, 0f, 0f);
            renderer.DrawMeshEdges([new(new(-1f, 0f, 0.5f), new(1f, 0f, 0.5f))], Identity, Red, 4f, 0f, default, false);
            renderer.DrawTexturedMesh(WithPicture(0.5f, Vector3.UnitZ), picture.DescriptorSet, Identity, White, Light, default, 0f);
        });
        PixelAt(rgba, Centre, Centre).ShouldBe((0, 0, 0, 255));
    }

    /// <summary>Every kind of draw in one region, over more frames than are in flight and at four samples, under the validation
    /// layer: it sees what a driver does not report, like an index buffer that was never made for one.</summary>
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
        for (var frame = 0; frame < 2 * VulkanContext.MaxFramesInFlight + 1; frame++)
        {
            if (!renderer.BeginOffscreenFrame(Black)) continue;
            renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
            renderer.DrawMesh(Solid(0.75f), Identity, Blue, Light);
            renderer.DrawTexturedMesh(WithPicture(0.6f, Vector3.UnitZ), picture.DescriptorSet, Identity, White, Light, default, 0f);
            renderer.DrawMeshEdges([new(new(-1f, 0f, 0.5f), new(1f, 0f, 0.5f))], Identity, Red, 4f, 0.001f, default, false);
            renderer.DrawBlendedMesh(Pane(0.3f, HalfRed), InOrder(1), Identity, Light, 0.4f, 20f);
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

    /// <summary>Over the whole region, the picture's first texel at its upper left.</summary>
    private static float[] WithPicture(float z, Vector3 n)
        => [.. Corners.SelectMany(c => new[] { c.X, c.Y, z, n.X, n.Y, n.Z, (c.X + 1f) / 2f, (c.Y + 1f) / 2f })];

    private static BlendedMeshVertex[] Pane(float z, RGBAColor32 color, Vector3? normal = null)
        => [.. Corners.Select(c => new BlendedMeshVertex(new Vector3(c, z), normal ?? Vector3.UnitZ, color))];

    private static uint[] InOrder(int panes) => [.. Enumerable.Range(0, panes * 6).Select(i => (uint)i)];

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

    private static byte[] DrawEdges(VulkanContext ctx, MeshEdge[] edges, float regionWidth, float regionHeight, int width, float[]? mvp = null)
        => RenderFrame(ctx, renderer =>
        {
            renderer.BeginMeshRegion(0f, 0f, regionWidth, regionHeight).ShouldBeTrue();
            renderer.DrawMeshEdges(edges, mvp ?? Identity, Red, width, 0f, default, false);
            renderer.EndMeshRegion();
        });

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

    private static bool TryCreateContext(uint ringBytes, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out VulkanContext? context)
    {
        try
        {
            context = CreateContext(ringBytes);
            return true;
        }
        catch (Exception)
        {
            context = null;
            return false;
        }
    }

    private static unsafe VulkanContext CreateContext(uint ringBytes)
    {
        vkInitialize().CheckResult();
        VkApplicationInfo appInfo = new() { apiVersion = SdlVulkanWindow.InstanceApiVersion() };
        VkInstanceCreateInfo ici = new() { pApplicationInfo = &appInfo };
        vkCreateInstance(&ici, null, out var instance).CheckResult();
        return VulkanContext.CreateOffscreen(instance, Size, Size, vertexBufferSize: ringBytes);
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
