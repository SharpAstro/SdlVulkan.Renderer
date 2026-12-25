using System;
using System.Linq;
using System.Numerics;
using DIR.Lib;
using Shouldly;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

// Meshes coloured by corner that let what is behind them through, what a mesh mirrors of its surroundings, and a picture on a surface that runs away
// from the viewer.
public sealed partial class MeshRegionKindsTests
{
    // --- Coloured by corner --------------------------------------------------------------------------------------------

    /// <summary>Drawn see-through it mixes with what is behind it by its corners' opacity and that of the draw, by its nearest surface alone, leaves the
    /// target as solid as it was, and hides what is drawn after it and lies behind it.</summary>
    [Theory]
    [InlineData(128, 1f, 128)]
    [InlineData(255, 0.5f, 128)]
    [InlineData(128, 0.5f, 64)]
    [InlineData(255, 1f, 255)]
    public void AColouredMeshDrawnSeeThroughShowsWhatIsBehindIt(byte alpha, float opacity, int there)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var rgba = InRegion(ctx, renderer =>
        {
            renderer.DrawMesh(Solid(0.75f), Identity, Blue, Light);
            renderer.DrawColoredMesh([.. Pane(0.3f, new(0, 255, 0, alpha)), .. Pane(0.25f, new(255, 0, 0, alpha))], Identity, AsItIs with { Opacity = opacity }, Lamp,
                isSeeThrough: true);
            // Nearer than the blue and farther than the panes.
            renderer.DrawMesh(LeftHalf(0.5f), Identity, White, Light);
        });
        ShouldBeNear(PixelAt(rgba, 48, 16), (there, 0, 255 - there, 255));
        ShouldBeNear(PixelAt(rgba, 16, 16), (there, 0, 255 - there, 255));
    }

    /// <summary>One triangle is drawn in one pass, and looks as it does in a mesh with others.</summary>
    [Fact]
    public void OneColouredSeeThroughTriangleIsDrawnAsAMeshIs()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var pane = Pane(0.25f, HalfRed);
        Draw(r => { DrawCorners(r, pane[..3]); DrawCorners(r, pane[3..]); }).ShouldBe(Draw(r => DrawCorners(r, pane)));

        byte[] Draw(Action<VkRenderer> panes) => InRegion(ctx, renderer =>
        {
            renderer.DrawMesh(Solid(0.75f), Identity, Blue, Light);
            panes(renderer);
        });

        static void DrawCorners(VkRenderer renderer, ReadOnlySpan<ColoredMeshVertex> corners) => renderer.DrawColoredMesh(corners, Identity, AsItIs, Lamp, isSeeThrough: true);
    }

    /// <summary>How opaque it is runs from corner to corner as its colour does, and is said by that colour or by the material that is there.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpacityRunsFromCornerToCorner(bool hasMaterials)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        ColoredMeshVertex Corner(Vector2 at)
        {
            var color = new RGBAColor32(255, 0, 0, (byte)(at.X < 0f ? 0 : 255));
            var place = new Vector3(at, 0.5f);
            return hasMaterials ? new(place, Vector3.UnitZ, MeshMaterial.Of(color)) : new(place, Vector3.UnitZ, color);
        }
        ColoredMeshVertex[] corners = [.. Corners.Select(Corner)];
        var rgba = InRegion(ctx, renderer =>
        {
            renderer.DrawMesh(Solid(0.75f), Identity, Blue, Light);
            renderer.DrawColoredMesh(corners, Identity, AsItIs, Lamp, isSeeThrough: true);
        });
        foreach (var x in (int[])[4, 16, 48])
        {
            var share = (x + 0.5f) / Size;
            ShouldBeNear(PixelAt(rgba, x, Centre), ((int)MathF.Round(255f * share), 0, (int)MathF.Round(255f * (1f - share)), 255));
        }
    }

    /// <summary>
    /// What is said for all of the mesh multiplies what its corners say, each of the ambient, the diffuse and the specular light by itself: it is as a mesh of
    /// one material that has the products. What that mirrors is added, and a shininess of its own takes the place of the corners'.
    /// </summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(24f)]
    public void AMaterialForAllMultipliesTheCorners(float shininess)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        MeshMaterial corner = new(new(0.4f, 0.2f, 0.1f), new(0.5f, 0.6f, 0.2f), new(0.8f, 0.6f, 0.4f), 8f), all = new(new(0.5f, 1f, 0.2f), new(1f, 0.5f, 0.8f), new(0.3f, 0.5f, 1f), shininess)
        {
            Mirrored = new(0.05f, 0.1f, 0.15f),
        };
        var product = new MeshMaterial(corner.Ambient * all.Ambient, corner.Diffuse * all.Diffuse, corner.Specular * all.Specular, shininess > 0f ? shininess : 8f, 1f, all.Mirrored);
        var light = new MeshLight(new Vector3(0.6f, 0f, 0.8f), Vector3.UnitZ);
        ColoredMeshVertex[] corners = [.. Corners.Select(c => new ColoredMeshVertex(new Vector3(c, 0.5f), Vector3.UnitZ, corner))];
        foreach (var isSeeThrough in (bool[])[false, true])
        {
            var (r, g, b, a) = PixelAt(InRegion(ctx, renderer => renderer.DrawColoredMesh(corners, Identity, all, light, isSeeThrough)), Centre, Centre);
            Vector3.Distance(new Vector3(r, g, b), Law(product, light, Vector3.UnitZ)).ShouldBeLessThan(2.5f, $"see-through {isSeeThrough}");
            a.ShouldBe(255);
        }
    }

    // --- What a mesh mirrors -------------------------------------------------------------------------------------------

    /// <summary>
    /// A surface that mirrors a direction shows what is there in the panorama: round the z axis from its left to its right by the left hand's turn, from the
    /// direction of -y, and over the horizon what is in its upper half.
    /// </summary>
    [Theory]
    [InlineData(-0.6f, -0.6f, 0.5f, 255, 0, 0)]
    [InlineData(-0.6f, 0.6f, 0.5f, 0, 255, 0)]
    [InlineData(0.6f, 0.6f, 0.5f, 0, 0, 255)]
    [InlineData(0.6f, -0.6f, 0.5f, 255, 255, 0)]
    [InlineData(-0.6f, 0.6f, -0.5f, 0, 100, 0)]
    [InlineData(0.6f, -0.6f, -0.5f, 100, 100, 0)]
    public void AMeshMirrorsWhatIsInThatDirection(float x, float y, float z, int red, int green, int blue)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        using var panorama = Panorama(ctx, 32, 16, (across, down) =>
        {
            var level = (byte)(down < 0.5f ? 255 : 100);
            return ((int)(4f * across)) switch { 0 => (level, (byte)0, (byte)0), 1 => ((byte)0, level, (byte)0), 2 => ((byte)0, (byte)0, level), _ => (level, level, (byte)0) };
        });
        // Half way between the viewer and what it mirrors to them is where a surface faces. On which side of it its normal is does not matter.
        var toViewer = Vector3.Normalize(new Vector3(0.1f, 0.2f, 1f));
        var normal = Vector3.Normalize(toViewer + Vector3.Normalize(new Vector3(x, y, z)));
        foreach (var side in (Vector3[])[normal, -normal])
        {
            var mesh = Solid(0.5f, side);
            var rgba = InRegion(ctx, renderer =>
            {
                renderer.DrawMesh(mesh, Identity, Black, Light);
                renderer.DrawMirrored(mesh, panorama.DescriptorSet, Identity, Vector3.One, new MeshLight(toViewer, toViewer));
            });
            ShouldBeNear(PixelAt(rgba, Centre, Centre), (red, green, blue, 255));
        }
    }

    /// <summary>A direction is as high in the picture as it is in space, not by its angle over the horizon.</summary>
    [Theory]
    [InlineData(0.5f, 64)]
    [InlineData(0f, 128)]
    [InlineData(-0.75f, 224)]
    public void HowHighADirectionIsInThePanoramaIsHowHighItIsInSpace(float z, int level)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        // As light as it is far down.
        using var panorama = Panorama(ctx, 4, 64, (_, down) => ((byte)(256f * down), (byte)(256f * down), (byte)(256f * down)));
        var direction = new Vector3(MathF.Sqrt(1f - z * z), 0f, z);
        var toViewer = Vector3.UnitY;
        var mesh = Solid(0.5f, Vector3.Normalize(toViewer + direction));
        var rgba = InRegion(ctx, renderer =>
        {
            renderer.DrawMesh(mesh, Identity, Black, Light);
            renderer.DrawMirrored(mesh, panorama.DescriptorSet, Identity, Vector3.One, new MeshLight(toViewer, toViewer));
        });
        PixelAt(rgba, Centre, Centre).R.ShouldBeInRange(level - 3, level + 3);
    }

    /// <summary>It is added to the mesh, as strongly as is said for each colour, and once more for a mesh that lets what is behind it through.</summary>
    [Fact]
    public void WhatIsMirroredIsAddedToTheMesh()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        using var panorama = Panorama(ctx, 4, 4, (_, _) => (200, 200, 200));
        var solid = InRegion(ctx, renderer =>
        {
            renderer.DrawMesh(Solid(0.5f), Identity, new MeshMaterial(new(0.2f, 0.4f, 0f), default), Lamp);
            renderer.DrawMirrored(Solid(0.5f), panorama.DescriptorSet, Identity, new(0.5f, 0.25f, 1f), Lamp);
        });
        ShouldBeNear(PixelAt(solid, Centre, Centre), (151, 152, 200, 255));

        var pane = InRegion(ctx, renderer =>
        {
            renderer.DrawMesh(Solid(0.75f), Identity, Blue, Light);
            DrawPane(renderer, Solid(0.5f), HalfRed);
            renderer.DrawMirrored(Solid(0.5f), panorama.DescriptorSet, Identity, new(0f, 0.5f, 0.1f), Lamp);
        });
        ShouldBeNear(PixelAt(pane, Centre, Centre), (128, 100, 147, 255));
    }

    /// <summary>It is there where the mesh is seen: not in a hole that a picture on it has, not on what lies before it, and not where it has not been drawn.</summary>
    [Fact]
    public void WhatIsMirroredIsWhereTheMeshIsSeen()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        using var panorama = Panorama(ctx, 4, 4, (_, _) => (0, 200, 0));
        // The left half of the picture is clear.
        using var cut = Tiled(ctx, [.. Enumerable.Range(0, 64).SelectMany(i => new byte[] { 0, 0, 0, (byte)(i % 8 < 4 ? 0 : 255) })], 8, 8);
        var rgba = InRegion(ctx, renderer =>
        {
            renderer.DrawMesh(Solid(0.75f), Identity, Blue, Light);
            renderer.DrawTexturedMesh(WithPicture(0.5f, Vector3.UnitZ), cut.DescriptorSet, Identity, MeshMaterial.Of(White), Lamp);
            // Before the upper half of it.
            renderer.DrawMesh([.. Corners.SelectMany(c => new[] { c.X, MathF.Min(c.Y, 0f), 0.25f, 0f, 0f, 1f })], Identity, Red, Light);
            renderer.DrawMirrored(Solid(0.5f), panorama.DescriptorSet, Identity, Vector3.One, Lamp);
        });
        ShouldBeNear(PixelAt(rgba, 48, 48), (0, 200, 0, 255));
        PixelAt(rgba, 16, 48).ShouldBe((0, 0, 255, 255));
        PixelAt(rgba, 48, 16).ShouldBe((255, 0, 0, 255));
        PixelAt(InRegion(ctx, renderer => renderer.DrawMirrored(Solid(0.5f), panorama.DescriptorSet, Identity, Vector3.One, Lamp)), Centre, Centre).ShouldBe((0, 0, 0, 255));
    }

    /// <summary>Whoever stands close by sees something else mirrored in each place of a flat surface: in a perspective, and in a parallel view that has its
    /// highlights from there.</summary>
    [Fact]
    public void WhatIsMirroredDependsOnWhereTheViewerStands()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        // Red to the left of the viewer and green to the right.
        using var panorama = Panorama(ctx, 32, 4, (across, _) => across < 0.5f ? ((byte)255, (byte)0, (byte)0) : ((byte)0, (byte)255, (byte)0));
        var place = new Vector3(0f, 0f, 1f);
        foreach (var light in (MeshLight[])[new(Light, Light, seenFrom: place), new MeshLight(Light, Light) with { HighlightsFrom = place }])
        {
            var rgba = InRegion(ctx, renderer =>
            {
                renderer.DrawMesh(Solid(0.5f), Identity, Black, Light);
                renderer.DrawMirrored(Solid(0.5f), panorama.DescriptorSet, Identity, Vector3.One, light);
            });
            ShouldBeNear(PixelAt(rgba, 8, 8), (255, 0, 0, 255));
            ShouldBeNear(PixelAt(rgba, 56, 8), (0, 255, 0, 255));
        }
    }

    /// <summary>The angle round the axis has to jump somewhere from its end to its beginning. There is no line there, in whichever direction it is and however it
    /// runs across the screen: a pixel beside that is not a whole picture from its neighbour.</summary>
    [Theory]
    [InlineData(1f, 0.5f, 0f)]
    [InlineData(-1f, 0f, 0f)]
    [InlineData(1f, 0.5f, -1f)]
    [InlineData(1f, 0.5f, -2f)]
    [InlineData(1f, 0.5f, 1f)]
    [InlineData(1f, 0.5f, 2f)]
    public void APanoramaHasNoLineWhereTheAngleJumps(float towards, float at, float slope)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        // Black where the surface mirrors it, and white for the most part.
        using var panorama = Panorama(ctx, 256, 4, (across, _) => MathF.Abs(across - at - MathF.Round(across - at)) < 0.1f ? ((byte)0, (byte)0, (byte)0) : ((byte)255, (byte)255, (byte)255));
        // It is bent a little, so that it mirrors from one side of that direction to the other. The card works out the differences of four pixels at a time. Where
        // the jump runs aslant one of them may be alone on its side of it: with a negative slope the top right or the bottom left one, with a positive slope the
        // top left or the bottom right one, so there it is bent the other way:
        // bent the same way, that pixel would draw no line. It is put in four places, half a pixel apart.
        for (var place = 0; place < 4; place++)
        {
            float[] bent = [.. Corners.SelectMany(c =>
            {
                var n = Vector3.Normalize(Vector3.UnitZ + Vector3.Normalize(new Vector3((slope > 0f ? -0.15f : 0.15f) * (c.X + slope * c.Y - (float)place / Size), towards, 0f)));
                return new[] { c.X, c.Y, 0.5f, n.X, n.Y, n.Z };
            })];
            var rgba = InRegion(ctx, renderer =>
            {
                renderer.DrawMesh(bent, Identity, Black, Light);
                renderer.DrawMirrored(bent, panorama.DescriptorSet, Identity, Vector3.One, Lamp);
            });
            for (var y = 0; y < Size; y++)
                for (var x = 0; x < Size; x++) PixelAt(rgba, x, y).R.ShouldBeLessThan(3, $"at {x}, {y} in place {place}");
        }
    }

    // --- Pictures at a flat angle --------------------------------------------------------------------------------------

    /// <summary>
    /// A picture that is made much smaller in one direction and not in the other, as on a surface that runs away from the viewer, keeps its lines along that
    /// direction. By one sample a pixel they would be the grey of all of them.
    /// </summary>
    [Fact]
    public void APictureAtAFlatAngleKeepsItsLines()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }
        if (ctx.GraphicsDevice.PictureAnisotropy < 8f) { Assert.Skip("no anisotropic filtering on this device"); return; }

        using var lines = Tiled(ctx, [.. Enumerable.Range(0, 64).SelectMany(i => i % 2 == 0 ? new byte[] { 0, 0, 0, 255 } : [255, 255, 255, 255])], 8, 8);
        // Every other of its columns is white. It is there once across, and 32 times down: four of its texels to a pixel there.
        float[] slope = [.. Corners.SelectMany(c => new[] { c.X, c.Y, 0.5f, 0f, 0f, 1f, (c.X + 1f) / 2f, 32f * (c.Y + 1f) / 2f })];
        var rgba = InRegion(ctx, renderer => renderer.DrawTexturedMesh(slope, lines.DescriptorSet, Identity, MeshMaterial.Of(White), Lamp));
        for (var column = 0; column < 8; column++)
        {
            var red = PixelAt(rgba, 8 * column + 4, Centre).R;
            if (column % 2 == 0) red.ShouldBeLessThan(25, $"column {column}");
            else red.ShouldBeGreaterThan(230, $"column {column}");
        }
    }

    // --- What they are made of -----------------------------------------------------------------------------------------

    private static readonly MeshMaterial AsItIs = new(Vector3.One, Vector3.One, Vector3.One);

    /// <summary>A picture of the surroundings by where in it, across and down, something is.</summary>
    private static VkTexture Panorama(VulkanContext ctx, int width, int height, Func<float, float, (byte Red, byte Green, byte Blue)> at)
        => Tiled(ctx, [.. Enumerable.Range(0, width * height).SelectMany(i =>
        {
            var (red, green, blue) = at((i % width + 0.5f) / width, (i / width + 0.5f) / height);
            return new byte[] { red, green, blue, 255 };
        })], width, height, down: PictureBeyond.Edge);
}
