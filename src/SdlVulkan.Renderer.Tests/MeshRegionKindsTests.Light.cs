using System;
using System.Linq;
using System.Numerics;
using DIR.Lib;
using Shouldly;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

/// <summary>The light on a mesh, which every kind of draw has by the same law, and what a surface can be made of.</summary>
public sealed partial class MeshRegionKindsTests
{
    // In clip space what is farther has the larger z, so the viewer is on its negative side.
    private static readonly Vector3 ToViewer = -Vector3.UnitZ;
    private static readonly MeshLight Beside = new(new Vector3(MathF.Sqrt(3f) / 4f, 0.5f, -0.75f), ToViewer);
    private static readonly MeshMaterial Shiny = new(new(0.1f, 0.05f, 0.02f), new(0.6f, 0.4f, 0.1f), new(0.3f, 0.2f, 0.5f), 12f, Mirrored: new(0.02f, 0.06f, 0.1f));

    /// <summary>What the law of Blinn and Phong has for a surface that faces along <paramref name="normal"/>, in levels of 255.</summary>
    private static Vector3 Law(in MeshMaterial material, in MeshLight light, Vector3 normal)
    {
        var lit = Vector3.Dot(normal, light.ToLamp);
        var rgb = material.Ambient;
        if (lit > 0f)
            rgb += material.Diffuse * lit + material.Specular * MathF.Pow(MathF.Max(0f, Vector3.Dot(normal, light.Halfway)), material.Shininess);
        return 255f * Vector3.Min(Vector3.One, Vector3.Min(Vector3.One, rgb) + material.Mirrored);
    }

    /// <summary>
    /// Draws one surface over the region as each kind of draw has it, and holds the middle of it against <paramref name="expected"/>: within
    /// two levels, one for the colour's rounding and one for the material's, which a corner has in a byte a channel.
    /// </summary>
    private static void EachKindShouldBe(VulkanContext ctx, Vector3 expected, float slope, Vector3 normal, MeshMaterial material, MeshLight light)
    {
        using var white = Plain(ctx, White);
        float Depth(Vector2 c) => 0.5f + slope * c.X;
        float[] solid = [.. Corners.SelectMany(c => new[] { c.X, c.Y, Depth(c), normal.X, normal.Y, normal.Z })];
        float[] pictured = [.. Corners.SelectMany(c => new[] { c.X, c.Y, Depth(c), normal.X, normal.Y, normal.Z, 0f, 0f })];
        ColoredMeshVertex[] corners = [.. Corners.Select(c => new ColoredMeshVertex(new Vector3(c, Depth(c)), normal, material))];
        foreach (var (kind, draw) in ((string, Action<VkRenderer>)[])
        [
            ("a mesh", r => r.DrawMesh(solid, Identity, material, light)),
            ("see-through", r => r.DrawMesh(solid, Identity, material, light, isSeeThrough: true)),
            ("coloured by corner", r => r.DrawColoredMesh(corners, Identity, light)),
            ("with a picture", r => r.DrawTexturedMesh(pictured, white.DescriptorSet, Identity, material, light)),
            ("with a picture, see-through", r => r.DrawTexturedMesh(pictured, white.DescriptorSet, Identity, material, light, isSeeThrough: true)),
        ])
        {
            var (r, g, b, a) = PixelAt(InRegion(ctx, draw), Centre, Centre);
            var off = Vector3.Abs(new Vector3(r, g, b) - expected);
            MathF.Max(off.X, MathF.Max(off.Y, off.Z)).ShouldBeLessThan(2f, $"{kind}: {(r, g, b)}, not {expected}");
            a.ShouldBe(255, kind);
        }
    }

    /// <summary>A lamp beside the viewer: some of these face it, the first two are one surface with its normal on either side, and the last
    /// but one faces away from it and has the ambient light alone.</summary>
    [Theory]
    [InlineData(0f, 0f, -1f)]
    [InlineData(0f, 0f, 1f)]
    [InlineData(0.6f, 0f, -0.8f)]
    [InlineData(-0.6f, 0f, -0.8f)]
    [InlineData(0.24f, 0.28f, -0.93f)]
    [InlineData(-0.7f, -0.6f, -0.4f)]
    [InlineData(0.7f, 0.6f, 0.4f)]
    public void EveryKindOfSurfaceIsLitByTheSameLaw(float x, float y, float z)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var normal = Vector3.Normalize(new Vector3(x, y, z));
        var seen = Vector3.Dot(normal, ToViewer) < 0f ? -normal : normal;
        EachKindShouldBe(ctx, Law(Shiny, Beside, seen), 0f, normal, Shiny, Beside);
        if (Vector3.Dot(seen, Beside.ToLamp) < 0f) Law(Shiny, Beside, seen).ShouldBe(255f * (Shiny.Ambient + Shiny.Mirrored));
    }

    /// <summary>A lamp for both sides lights what faces away from it as it does what faces it, with its highlight around itself.</summary>
    [Fact]
    public void ALampForBothSidesLightsTheOneTurnedAwayToo()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var normal = Vector3.Normalize(new Vector3(-0.7f, -0.6f, -0.4f));
        var both = MeshLight.FromBothSides(Beside.ToLamp);
        both.Halfway.ShouldBe(both.ToLamp);
        EachKindShouldBe(ctx, Law(Shiny, both, -normal), 0f, normal, Shiny, both);
        EachKindShouldBe(ctx, Law(Shiny, both, -normal), 0f, -normal, Shiny, both);

        // Nothing but the angle between the two counts, a small one too, where the triangle would have the normal on its other side.
        var aslant = Vector3.Normalize(new Vector3(0.98f, 0f, 0.2f));
        both = MeshLight.FromBothSides(ToViewer);
        EachKindShouldBe(ctx, Law(Shiny, both, -aslant), 0.45f, aslant, Shiny, both);
    }

    /// <summary>
    /// The normals of a rounded surface run on past its outline, so near it one may point away from the viewer though its triangle is seen.
    /// Turned round it would be lit from the wrong side: it is the triangle that says on which side it is.
    /// </summary>
    [Fact]
    public void ANormalNearTheOutlineIsOnTheSideOfItsTriangle()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        // The triangle faces (0.45, 0, -1); the normal points a little away, and is on the same side of it.
        var normal = Vector3.Normalize(new Vector3(0.98f, 0f, 0.2f));
        var light = new MeshLight(Vector3.UnitX, ToViewer);
        Vector3.Dot(normal, ToViewer).ShouldBeLessThan(0f);
        EachKindShouldBe(ctx, Law(Shiny, light, normal), 0.45f, normal, Shiny, light);
        EachKindShouldBe(ctx, Law(Shiny, light, normal), 0.45f, -normal, Shiny, light);
    }

    /// <summary>With a perspective the side that is seen is that turned to where the viewer stands, not to the middle of the view.</summary>
    [Fact]
    public void WhichSideIsSeenDependsOnWhereTheViewerStands()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var normal = new Vector3(-0.8f, 0f, -0.6f);
        var parallel = new MeshLight(Vector3.UnitX, ToViewer);
        EachKindShouldBe(ctx, Law(Shiny, parallel, normal), 0f, normal, Shiny, parallel);
        var perspective = new MeshLight(Vector3.UnitX, ToViewer, seenFrom: new Vector3(3f, 0f, -1f));
        EachKindShouldBe(ctx, Law(Shiny, perspective, -normal), 0f, normal, Shiny, perspective);
        // From close by it depends on where the surface is too.
        var near = new MeshLight(Vector3.UnitX, ToViewer, seenFrom: new Vector3(0.1f, 0f, 0.1f));
        EachKindShouldBe(ctx, Law(Shiny, near, normal), 0f, normal, Shiny, near);
    }

    /// <summary>A material by the corner runs from one to the next, and the surface is as solid as a mesh is: it hides what is drawn after it
    /// and lies behind, and leaves the target solid, whatever opacity its colours had.</summary>
    [Fact]
    public void ColoursRunFromCornerToCornerOfASolid()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        ColoredMeshVertex[] corners = [.. Corners.Select(c => new ColoredMeshVertex(new Vector3(c, 0.5f), Vector3.UnitZ, c.X < 0f ? HalfRed : HalfBlue))];
        var rgba = InRegion(ctx, renderer =>
        {
            renderer.DrawColoredMesh(corners, Identity, Lamp);
            renderer.DrawMesh(Solid(0.75f), Identity, White, Light);
        });
        foreach (var x in (int[])[4, 16, 48])
        {
            var share = (x + 0.5f) / Size;
            var (r, g, b, a) = PixelAt(rgba, x, Centre);
            r.ShouldBeInRange((int)(255f * (1f - share)) - 2, (int)(255f * (1f - share)) + 2);
            b.ShouldBeInRange((int)(255f * share) - 2, (int)(255f * share) + 2);
            (g, a).ShouldBe((0, 255));
        }
    }

    [Fact]
    public void AColouredMeshKeptInABufferIsDrawnFromItsPlaceInIt()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        ColoredMeshVertex[] both = [.. Pane(0.75f, Blue), .. Pane(0.25f, Red)];
        var rgba = FromBuffer(ctx, System.Runtime.InteropServices.MemoryMarshal.Cast<ColoredMeshVertex, float>(both), (renderer, buffer) =>
            renderer.DrawColoredMesh(buffer, 6 * ColoredMeshVertex.Stride, 6, Identity, Lamp));

        PixelAt(rgba, Centre, Centre).ShouldBe((255, 0, 0, 255));
    }

    // --- Pictures ------------------------------------------------------------------------------------------------------

    /// <summary>Drawn see-through a picture mixes with what is behind it by its opacity and the material's, by the nearest surface of its mesh
    /// alone, leaves the target as solid as it was, and hides what is drawn after it and lies behind it. Where it is clear it is not there.</summary>
    [Theory]
    [InlineData(128, 1f, 128)]
    [InlineData(255, 0.5f, 128)]
    [InlineData(128, 0.5f, 64)]
    [InlineData(0, 1f, 0)]
    public void APictureDrawnSeeThroughShowsWhatIsBehindIt(byte alpha, float opacity, int there)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        using var picture = Quarters(ctx, alpha);
        var material = MeshMaterial.Of(White) with { Opacity = opacity };
        var rgba = InRegion(ctx, renderer =>
        {
            renderer.DrawMesh(Solid(0.75f), Identity, Blue, Light);
            renderer.DrawTexturedMesh([.. WithPicture(0.3f, Vector3.UnitZ), .. WithPicture(0.25f, Vector3.UnitZ)], picture.DescriptorSet, Identity,
                material, Lamp, isSeeThrough: true);
            // Nearer than the blue and farther than the picture.
            renderer.DrawMesh(LeftHalf(0.5f), Identity, White, Light);
        });
        ShouldBeNear(PixelAt(rgba, 48, 16), (0, there, 255 - there, 255));
        ShouldBeNear(PixelAt(rgba, 16, 16), there == 0 ? (255, 255, 255, 255) : (there, 0, 255 - there, 255));
    }

    /// <summary>
    /// What a surface mirrors is added to it as it is: a black picture on it does not take it down, nor does it that half of what is behind
    /// it shows. Where half of a picture is there, half of it is.
    /// </summary>
    [Theory]
    [InlineData(1f, 255, 51 + 0, 51)]
    [InlineData(0.5f, 255, 51 + 0, 51 + 128)]
    [InlineData(1f, 128, 26 + 0, 26 + 127)]
    [InlineData(0f, 255, 51 + 0, 255)]
    public void WhatASurfaceMirrorsIsNotTakenDown(float opacity, byte alpha, int red, int blue)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        using var black = Plain(ctx, new RGBAColor32(0, 0, 0, alpha));
        var material = new MeshMaterial(new Vector3(0.25f), new Vector3(0.75f), Opacity: opacity, Mirrored: new Vector3(0.2f));
        ShouldBeNear(Seen(r => r.DrawTexturedMesh(WithPicture(0.25f, Vector3.UnitZ), black.DescriptorSet, Identity, material, Lamp, isSeeThrough: true)),
            (red, red, blue, 255));
        if (alpha < 255) return;
        // And without a picture.
        ShouldBeNear(Seen(r => r.DrawMesh(Solid(0.25f), Identity, material with { Ambient = Vector3.Zero, Diffuse = Vector3.Zero }, Lamp, isSeeThrough: true)),
            (red, red, blue, 255));

        (int, int, int, int) Seen(Action<VkRenderer> draw) => PixelAt(InRegion(ctx, renderer =>
        {
            renderer.DrawMesh(Solid(0.75f), Identity, Blue, Light);
            draw(renderer);
        }), Centre, Centre);
    }

    /// <summary>Drawn as a solid a picture's texel is there or is not, by which half its opacity is in.</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(120, false)]
    [InlineData(136, true)]
    public void ATexelOfASolidIsThereOrIsAHole(byte alpha, bool isThere)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        using var picture = Quarters(ctx, alpha);
        var rgba = InRegion(ctx, renderer =>
        {
            renderer.DrawTexturedMesh(WithPicture(0.25f, Vector3.UnitZ), picture.DescriptorSet, Identity, MeshMaterial.Of(White), Lamp);
            // Behind it and drawn after it: a hole that had left its depth would hide this.
            renderer.DrawMesh(Solid(0.75f), Identity, Blue, Light);
        });
        PixelAt(rgba, 48, 16).ShouldBe(isThere ? (0, 255, 0, 255) : (0, 0, 255, 255));
    }

    /// <summary>The material's opacity is for see-through draws: a solid with a picture is there whole at any.</summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(127f / 255f)]
    [InlineData(0.6f)]
    public void TheMaterialsOpacityDoesNotCutASolidWithAPicture(float opacity)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        using var picture = Quarters(ctx, 200);
        var rgba = InRegion(ctx, renderer => renderer.DrawTexturedMesh(WithPicture(0.25f, Vector3.UnitZ), picture.DescriptorSet, Identity,
            MeshMaterial.Of(White) with { Opacity = opacity }, Lamp));
        PixelAt(rgba, 48, 16).ShouldBe((0, 255, 0, 255));
    }

    /// <summary>More light than makes white does not make a picture brighter than it is.</summary>
    [Fact]
    public void InFullLightAPictureIsAsItIs()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        using var grey = Plain(ctx, new RGBAColor32(100, 100, 100, 255));
        var rgba = InRegion(ctx, renderer
            => renderer.DrawTexturedMesh(WithPicture(0.5f, Vector3.UnitZ), grey.DescriptorSet, Identity, new MeshMaterial(new Vector3(0.8f), Vector3.One), Lamp));
        PixelAt(rgba, Centre, Centre).ShouldBe((100, 100, 100, 255));
    }

    [Fact]
    public void ATiledPictureWithoutItsSmallerVersionsIsRefused()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        Should.Throw<ArgumentException>(() => VkTexture.CreateTiled(ctx, QuartersRgba, 8, 8)).Message.ShouldContain("340");
    }

    /// <summary>A picture made to be tiled begins again past its edges.</summary>
    [Fact]
    public void ATiledPictureRepeats()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        using var picture = Tiled(ctx, QuartersRgba, 8, 8);
        var rgba = InRegion(ctx, renderer
            => renderer.DrawTexturedMesh(WithPicture(0.5f, Vector3.UnitZ, repeats: 2f), picture.DescriptorSet, Identity, MeshMaterial.Of(White), Lamp));
        foreach (var (left, upper) in ((int, int)[])[(0, 0), (32, 0), (0, 32), (32, 32)])
        {
            PixelAt(rgba, left + 8, upper + 8).ShouldBe((255, 0, 0, 255));
            PixelAt(rgba, left + 24, upper + 8).ShouldBe((0, 255, 0, 255));
            PixelAt(rgba, left + 8, upper + 24).ShouldBe((0, 0, 255, 255));
            PixelAt(rgba, left + 24, upper + 24).ShouldBe((255, 255, 0, 255));
        }
    }

    /// <summary>From so far that a pixel holds a whole picture it is the picture's mean everywhere, and not whatever texel lies in the middle
    /// of the pixel, which here would be a yellow one.</summary>
    [Fact]
    public void FromAfarATiledPictureIsItsMean()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        using var picture = Tiled(ctx, QuartersRgba, 8, 8);
        var rgba = InRegion(ctx, renderer
            => renderer.DrawTexturedMesh(WithPicture(0.5f, Vector3.UnitZ, repeats: Size, from: 0.2f), picture.DescriptorSet, Identity, MeshMaterial.Of(White), Lamp));
        ShouldBeNear(PixelAt(rgba, Centre, Centre), (128, 128, 64, 255));
        ShouldBeNear(PixelAt(rgba, 5, 40), (128, 128, 64, 255));
    }

    // --- What they are made of ----------------------------------------------------------------------------------------

    private static byte[] InRegion(VulkanContext ctx, Action<VkRenderer> draw) => RenderFrame(ctx, renderer =>
    {
        renderer.BeginMeshRegion(0f, 0f, Size, Size).ShouldBeTrue();
        draw(renderer);
        renderer.EndMeshRegion();
    });

    /// <summary>Red and green over blue and yellow, 8 x 8.</summary>
    private static readonly byte[] QuartersRgba = [.. Enumerable.Range(0, 64).SelectMany(i => (i % 8 >= 4, i / 8 >= 4) switch
    {
        (false, false) => new byte[] { 255, 0, 0, 255 },
        (true, false) => [0, 255, 0, 255],
        (false, true) => [0, 0, 255, 255],
        _ => [255, 255, 0, 255],
    })];

    private static VkTexture Plain(VulkanContext ctx, RGBAColor32 color)
        => VkTexture.CreateFromBgra(ctx, [color.Blue, color.Green, color.Red, color.Alpha], 1, 1);

    private static VkTexture Tiled(VulkanContext ctx, byte[] rgba, int width, int height)
    {
        var texture = VkTexture.CreateTiled(ctx, VkTexture.WithSmallerVersions(rgba, width, height), width, height);
        ctx.ExecuteOneShot(cmd => texture.RecordUpload(cmd));
        texture.CleanupStaging();
        return texture;
    }
}
