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

    /// <summary>What the law of Blinn and Phong has for a surface that faces along <paramref name="normal"/>, in the middle of the region and
    /// half way into it, in levels of 255.</summary>
    private static Vector3 Law(in MeshMaterial material, in MeshLight light, Vector3 normal)
    {
        var middle = new Vector3(0f, 0f, 0.5f);
        var place = light.Viewer.W != 0f ? light.Viewer.AsVector3() : light.HighlightsFrom;
        var toEye = place is { } from && !light.IsSideGiven ? Vector3.Normalize(from - middle) : light.ToViewer;
        var rgb = material.Ambient;
        foreach (var lamp in (MeshLamp[])[light.First, light.Second, light.Third, new(light.ToViewer, light.AtViewer)])
        {
            var towards = lamp.IsOnBothSides && Vector3.Dot(normal, lamp.Towards) < 0f ? -lamp.Towards : lamp.Towards;
            var lit = Vector3.Dot(normal, towards);
            if (lit <= 0f) continue;
            var halfway = Vector3.Normalize(towards + toEye);
            var glint = material.Shininess > 0f ? MathF.Pow(MathF.Max(0f, Vector3.Dot(normal, halfway)), material.Shininess) : 0f;
            rgb += lamp.Color * (material.Diffuse * lit + material.Specular * glint);
        }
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
            ("coloured by corner, see-through", r => r.DrawColoredMesh(corners, Identity, AsItIs, light, isSeeThrough: true)),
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
        EachKindShouldBe(ctx, Law(Shiny, both, -normal), 0f, normal, Shiny, both with { IsSideGiven = true });

        // Nothing but the angle between the two counts, a small one too, where the triangle would have the normal on its other side.
        var aslant = Vector3.Normalize(new Vector3(0.98f, 0f, 0.2f));
        both = MeshLight.FromBothSides(ToViewer);
        EachKindShouldBe(ctx, Law(Shiny, both, -aslant), 0.45f, aslant, Shiny, both);
    }

    /// <summary>
    /// Several lamps in colours of their own, one of them at the viewer: each gives what it would by itself, highlight and all, and a surface
    /// has them all together. None of them reaches the last of these.
    /// </summary>
    [Theory]
    [InlineData(0f, 0f, -1f)]
    [InlineData(0.6f, 0f, -0.8f)]
    [InlineData(-0.6f, 0f, -0.8f)]
    [InlineData(0.24f, 0.28f, -0.93f)]
    [InlineData(-0.7f, -0.6f, -0.4f)]
    [InlineData(0.1f, 0.9f, -0.2f)]
    [InlineData(-0.1f, -0.9f, 0.2f)]
    public void TheLightOfSeveralLampsAddsUp(float x, float y, float z)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var normal = Vector3.Normalize(new Vector3(x, y, z));
        var seen = Vector3.Dot(normal, ToViewer) < 0f ? -normal : normal;
        MeshLamp right = new(new(3f, 0.5f, -1f), new(0.5f, 0.1f, 0.2f)), left = new(new(-2f, -1.1f, -2.5f), new(0.1f, 0.4f, 0.1f)), above = new(new(0.1f, 2f, 0.5f), new(0.1f, 0.2f, 0.6f));
        foreach (var light in (MeshLight[])
        [
            MeshLight.FromLamps(ToViewer, right, left, above, new(0.3f, 0.2f, 0.1f)), MeshLight.FromLamps(ToViewer, right, left),
            MeshLight.FromLamps(ToViewer, default, left, above), MeshLight.FromLamps(ToViewer, default, atViewer: new(0.3f, 0.2f, 0.1f)),
            MeshLight.FromLamps(ToViewer, default, default, above),
        ])
            EachKindShouldBe(ctx, Law(Shiny, light, seen), 0f, normal, Shiny, light);

        // One lamp of several is the lamp there was.
        var alone = MeshLight.FromLamps(ToViewer, new MeshLamp(Beside.ToLamp, Vector3.One));
        Vector3.Distance(Law(Shiny, alone, seen), Law(Shiny, Beside, seen)).ShouldBeLessThan(1e-3f);
        EachKindShouldBe(ctx, Law(Shiny, Beside, seen), 0f, normal, Shiny, alone);
    }

    /// <summary>A lamp with another one opposite to it: three of them along the axes light a mesh all round, so that no side of it is dark.</summary>
    [Theory]
    [InlineData(0f, 0f, -1f)]
    [InlineData(0.6f, 0f, -0.8f)]
    [InlineData(-0.6f, -0.3f, -0.7f)]
    [InlineData(-0.1f, 0.9f, -0.2f)]
    public void ALampOnBothSidesHasOneOppositeToIt(float x, float y, float z)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var normal = Vector3.Normalize(new Vector3(x, y, z));
        MeshLamp Along(Vector3 axis) => new(axis, new Vector3(0.4f), IsOnBothSides: true);
        var round = MeshLight.FromLamps(ToViewer, Along(Vector3.UnitX), Along(-Vector3.UnitY), Along(Vector3.UnitZ));
        EachKindShouldBe(ctx, Law(Shiny, round, normal), 0f, normal, Shiny, round);

        var dull = new MeshMaterial(default, new Vector3(0.5f));
        var whole = 0.2f * (MathF.Abs(normal.X) + MathF.Abs(normal.Y) + MathF.Abs(normal.Z));
        Vector3.Distance(Law(dull, round, normal), 255f * new Vector3(whole)).ShouldBeLessThan(1e-3f);
        EachKindShouldBe(ctx, 255f * new Vector3(whole), 0f, normal, dull, round);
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

    /// <summary>A material whose highlight has no power has none, whatever colour it says.</summary>
    [Theory]
    [InlineData(0f)]
    [InlineData(-3f)]
    public void WithoutAPowerThereIsNoHighlight(float power)
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var dull = Shiny with { Shininess = power };
        EachKindShouldBe(ctx, Law(Shiny with { Specular = default }, Beside, ToViewer), 0f, ToViewer, dull, Beside);
    }

    /// <summary>Normals that are said to be on the side that is seen are taken as they are, though their triangle faces elsewhere.</summary>
    [Fact]
    public void ANormalSaidToBeOnTheSideThatIsSeenIsNotTurned()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var normal = Vector3.Normalize(new Vector3(0.7f, 0.6f, 0.4f));
        Vector3.Dot(normal, ToViewer).ShouldBeLessThan(0f);
        EachKindShouldBe(ctx, Law(Shiny, Beside, normal), 0f, normal, Shiny, Beside with { IsSideGiven = true });
        // And at a small angle, where the triangle would have a say, in a parallel view and in a perspective.
        var aslant = Vector3.Normalize(new Vector3(0.98f, 0f, 0.2f));
        foreach (var seenFrom in (Vector3?[])[null, new(0.2f, 0f, -3f)])
        {
            var light = new MeshLight(Vector3.UnitX, ToViewer, seenFrom) with { IsSideGiven = true };
            EachKindShouldBe(ctx, Law(Shiny, light, aslant), -0.45f, aslant, Shiny, light);
        }
    }

    /// <summary>
    /// A line along a surface is drawn where the picture has it, and not where the surface is: with the surface's normals, a side that is given and the
    /// same light it is as light as the surface in the middle of the view, whether that is seen from nowhere near or from a place that lies from there
    /// towards the viewer.
    /// </summary>
    [Fact]
    public void WhatIsDrawnInOtherCoordinatesIsLitAsItsSurface()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        // The surface is a hundred units wide and stands off to a side, and the viewer is eighty before the middle of it.
        var middle = new Vector3(300f, -200f, 60f);
        var normal = Vector3.Normalize(new Vector3(0.4f, 0.3f, -0.8f));
        float[] model = [0.02f, 0f, 0f, 0f, 0f, 0.02f, 0f, 0f, 0f, 0f, 0.001f, 0f, -0.02f * middle.X, -0.02f * middle.Y, 0.5f - 0.001f * middle.Z, 1f];
        float[] surface = [.. Corners.SelectMany(c => new[] { middle.X + 50f * c.X, middle.Y + 50f * c.Y, middle.Z, normal.X, normal.Y, normal.Z })];
        float[] line = [.. Corners.SelectMany(c => new[] { c.X, c.Y, 0.5f, normal.X, normal.Y, normal.Z })];
        var seenFrom = middle + 80f * ToViewer;
        foreach (var light in (MeshLight[])[Beside, Beside with { HighlightsFrom = seenFrom }, new MeshLight(Beside.ToLamp, ToViewer, seenFrom)])
        {
            var (on, along) = (Middle(r => r.DrawMesh(surface, model, Shiny, light)), Middle(r => r.DrawMesh(line, Identity, Shiny, light with { IsSideGiven = true })));
            Vector3.Distance(on, Law(Shiny, Beside, normal)).ShouldBeLessThan(3f);
            Vector3.Distance(on, along).ShouldBeLessThan(3f);
        }

        Vector3 Middle(Action<VkRenderer> draw)
        {
            var (r, g, b, _) = PixelAt(InRegion(ctx, draw), Centre, Centre);
            return new Vector3(r, g, b);
        }
    }

    /// <summary>In a parallel view the highlights may be seen from a place all the same: it has no say in which side of a surface is seen.</summary>
    [Fact]
    public void AParallelViewMayHaveItsHighlightsFromAPlace()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        var here = Beside with { HighlightsFrom = new Vector3(0.6f, 0.7f, -0.9f) };
        EachKindShouldBe(ctx, Law(Shiny, here, ToViewer), 0f, ToViewer, Shiny, here);
        Vector3.Distance(Law(Shiny, here, ToViewer), Law(Shiny, Beside, ToViewer)).ShouldBeGreaterThan(20f);
        // From there this side of it would be the one that is turned away.
        var normal = new Vector3(-0.8f, 0f, -0.6f);
        var beside = new MeshLight(-Vector3.UnitX, ToViewer) with { HighlightsFrom = new Vector3(3f, 0f, 0.4f) };
        EachKindShouldBe(ctx, Law(Shiny, beside, normal), 0f, normal, Shiny, beside);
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
        // Which another place for the highlights changes nothing of.
        EachKindShouldBe(ctx, Law(Shiny, perspective, -normal), 0f, normal, Shiny, perspective with { HighlightsFrom = new Vector3(-3f, 0f, -1f) });
        // From close by it depends on where the surface is too.
        var near = new MeshLight(Vector3.UnitX, ToViewer, seenFrom: new Vector3(0.1f, 0f, 0.1f));
        EachKindShouldBe(ctx, Law(Shiny, near, normal), 0f, normal, Shiny, near);
        // Where they stand is where they see a highlight from, and the lamp that goes with them is where they look from: not straight above
        // what is here, in the middle of this.
        var aside = new MeshLight(ToViewer, ToViewer, seenFrom: new Vector3(2f, 0f, -1f));
        EachKindShouldBe(ctx, Law(Shiny, aside, ToViewer), 0f, ToViewer, Shiny, aside);
        var theirs = MeshLight.FromLamps(new Vector3(0.5f, 0f, -1f), default, atViewer: new Vector3(0.7f, 0.8f, 0.9f), seenFrom: new Vector3(2f, 0f, -1f));
        EachKindShouldBe(ctx, Law(Shiny, theirs, ToViewer), 0f, ToViewer, Shiny, theirs);
        Vector3.Distance(Law(Shiny, aside, ToViewer), Law(Shiny, new MeshLight(ToViewer, ToViewer), ToViewer)).ShouldBeGreaterThan(20f);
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

    /// <summary>Beyond a picture there may also be its mirror image, or its edge drawn on, across and down each by itself.</summary>
    [Fact]
    public void BeyondAPictureIsWhatItWasMadeWith()
    {
        if (gpu.Context is not { } ctx) { Skip(); return; }

        // Three pictures wide and high, the one itself in the middle: which half of it is in the middle of each half of them, from the left or the top.
        static bool[] Halves(PictureBeyond beyond) => beyond switch
        {
            PictureBeyond.Mirrored => [true, false, false, true, true, false],
            PictureBeyond.Edge => [false, false, false, true, true, true],
            _ => [false, true, false, true, false, true],
        };
        foreach (var across in Enum.GetValues<PictureBeyond>())
            foreach (var down in Enum.GetValues<PictureBeyond>())
            {
                using var picture = Tiled(ctx, QuartersRgba, 8, 8, across, down);
                var rgba = InRegion(ctx, renderer
                    => renderer.DrawTexturedMesh(WithPicture(0.5f, Vector3.UnitZ, repeats: 3f, from: -1f), picture.DescriptorSet, Identity, MeshMaterial.Of(White), Lamp));
                for (var i = 0; i < 36; i++)
                {
                    var (column, row) = (i % 6, i / 6);
                    var at = (int x) => (int)((x + 0.5f) * Size / 6f);
                    PixelAt(rgba, at(column), at(row)).ShouldBe((Halves(across)[column], Halves(down)[row]) switch
                    {
                        (false, false) => (255, 0, 0, 255),
                        (true, false) => (0, 255, 0, 255),
                        (false, true) => (0, 0, 255, 255),
                        _ => (255, 255, 0, 255),
                    }, $"{across} across, {down} down, at {column}, {row}");
                }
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

    private static VkTexture Tiled(VulkanContext ctx, byte[] rgba, int width, int height, PictureBeyond across = default, PictureBeyond down = default)
    {
        var texture = VkTexture.CreateTiled(ctx, VkTexture.WithSmallerVersions(rgba, width, height), width, height, across, down);
        ctx.ExecuteOneShot(cmd => texture.RecordUpload(cmd));
        texture.CleanupStaging();
        return texture;
    }
}
