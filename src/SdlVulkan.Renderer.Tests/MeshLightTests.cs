using System;
using System.Linq;
using System.Numerics;
using DIR.Lib;
using Shouldly;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

/// <summary>What of a mesh's light and pictures is worked out before a device is asked.</summary>
public sealed class MeshLightTests
{
    private const float Close = 1e-5f;

    [Fact]
    public void HalfWayIsBetweenTheLampAndTheViewer()
    {
        var light = new MeshLight(new Vector3(0f, 7f, 0f), new Vector3(0f, 0f, 0.01f));
        light.ToLamp.ShouldBe(Vector3.UnitY);
        Vector3.Distance(light.Halfway, Vector3.Normalize(new Vector3(0f, 1f, 1f))).ShouldBeLessThan(Close);
        light.Viewer.ShouldBe(new Vector4(0f, 0f, 1f, 0f));
        light.IsFromBothSides.ShouldBeFalse();

        new MeshLight(Vector3.UnitY, Vector3.UnitZ, seenFrom: new Vector3(3f, 4f, 5f)).Viewer.ShouldBe(new Vector4(3f, 4f, 5f, 1f));
    }

    /// <summary>Directions of any length, a very small model's among them, and those that are none: there is never one that is not a number.</summary>
    [Theory]
    [InlineData(1e-15f)]
    [InlineData(1f)]
    [InlineData(1e15f)]
    public void ADirectionMayHaveAnyLength(float length)
    {
        var light = new MeshLight(length * new Vector3(0.6f, 0f, 0.8f), length * Vector3.UnitZ);
        Vector3.Distance(light.ToLamp, new Vector3(0.6f, 0f, 0.8f)).ShouldBeLessThan(Close);
        light.Halfway.Length().ShouldBeInRange(1f - Close, 1f + Close);
    }

    [Fact]
    public void WithoutADirectionTheLampIsAtTheViewer()
    {
        foreach (var none in (Vector3[])[default, new(float.NaN), new(float.PositiveInfinity)])
        {
            var light = new MeshLight(none, Vector3.UnitX);
            (light.ToLamp, light.Halfway).ShouldBe((Vector3.UnitX, Vector3.UnitX));
            new MeshLight(none, none).ToLamp.ShouldBe(Vector3.UnitZ);
        }
    }

    /// <summary>With the lamp straight behind the mesh there is no middle between the two: any direction at right angles to them will do.</summary>
    [Fact]
    public void ALampBehindTheMeshHasItsHighlightAtItsSide()
    {
        foreach (var toLamp in (Vector3[])[Vector3.UnitX, Vector3.UnitY, -Vector3.UnitZ])
        {
            var light = new MeshLight(toLamp, -toLamp);
            Vector3.Dot(light.Halfway, toLamp).ShouldBeInRange(-Close, Close);
            light.Halfway.Length().ShouldBeInRange(1f - Close, 1f + Close);
        }
    }

    /// <summary>Of several lamps each may be named by a direction of any length, or by none, which is at the viewer; one lamp is white.</summary>
    [Fact]
    public void SeveralLampsHaveTheirColoursAndDirections()
    {
        Vector3 blue = new(0f, 0f, 1f), grey = new(0.3f);
        var light = MeshLight.FromLamps(new Vector3(0f, 0f, 5f), new MeshLamp(new Vector3(9f, 0f, 0f), blue), new MeshLamp(default, grey, IsOnBothSides: true),
            atViewer: grey, seenFrom: new Vector3(1f, 2f, 3f));
        (light.First, light.Second).ShouldBe((new MeshLamp(Vector3.UnitX, blue), new MeshLamp(Vector3.UnitZ, grey, true)));
        light.Third.Color.ShouldBe(Vector3.Zero);
        (light.ToViewer, light.AtViewer, light.Viewer).ShouldBe((Vector3.UnitZ, grey, new Vector4(1f, 2f, 3f, 1f)));
        (light.ToLamp, light.IsFromBothSides).ShouldBe((Vector3.UnitX, false));

        var one = new MeshLight(Vector3.UnitY, Vector3.UnitZ);
        (one.First, one.AtViewer, one.Second.Color).ShouldBe((new MeshLamp(Vector3.UnitY, Vector3.One), Vector3.Zero, Vector3.Zero));
        (MeshLight.FromBothSides(Vector3.UnitY).First, MeshLight.FromBothSides(Vector3.UnitY).ToViewer).ShouldBe((new MeshLamp(Vector3.UnitY, Vector3.One), Vector3.UnitY));
    }

    [Fact]
    public void AColourIsAQuarterAmbientLight()
    {
        var made = MeshMaterial.Of(new RGBAColor32(255, 51, 0, 102), new Vector3(0.5f), 20f);
        Vector3.Distance(made.Ambient, new Vector3(0.25f, 0.05f, 0f)).ShouldBeLessThan(Close);
        Vector3.Distance(made.Diffuse, new Vector3(0.75f, 0.15f, 0f)).ShouldBeLessThan(Close);
        (made.Specular, made.Shininess, made.Opacity).ShouldBe((new Vector3(0.5f), 20f, 0.4f));
    }

    // ---- A picture's smaller versions ----

    /// <summary>A direction is told the shader in two numbers, and comes out of them as it went in wherever it points.</summary>
    [Fact]
    public void ADirectionIsKeptWhereverItPoints()
    {
        foreach (var x in (float[])[-1f, -0.3f, 0f, 0.6f])
            foreach (var y in (float[])[-0.8f, 0f, 0.1f, 1f])
                foreach (var z in (float[])[-1f, -0.2f, 0.4f])
                {
                    var direction = Vector3.Normalize(new Vector3(x, y, z));
                    var folded = MeshLight.Fold(direction);
                    // As the shaders unfold it.
                    var (u, v) = (folded.X / (float)short.MaxValue, folded.Y / (float)short.MaxValue);
                    var back = new Vector3(u, v, 1f - MathF.Abs(u) - MathF.Abs(v));
                    if (back.Z < 0f) (back.X, back.Y) = ((1f - MathF.Abs(v)) * (u >= 0f ? 1f : -1f), (1f - MathF.Abs(u)) * (v >= 0f ? 1f : -1f));
                    Vector3.Distance(Vector3.Normalize(back), direction).ShouldBeLessThan(1e-4f);
                }
        MeshLight.Fold(Vector3.Zero).ShouldBe(((short)0, (short)0));
    }

    private static byte[] Rgba(params (byte R, byte G, byte B, byte A)[] pixels) => [.. pixels.SelectMany(p => new[] { p.R, p.G, p.B, p.A })];

    [Fact]
    public void EachVersionHasTheMeansOfTheOneBefore()
    {
        var versions = VkTexture.WithSmallerVersions(Rgba((0, 0, 0, 255), (100, 0, 0, 255), (0, 40, 0, 255), (0, 0, 10, 255),
            (100, 0, 0, 255), (202, 0, 0, 255), (0, 80, 0, 255), (0, 0, 0, 255)), 4, 2);

        versions.Length.ShouldBe(4 * (8 + 2 + 1));
        versions[32..].ShouldBe(Rgba((101, 0, 0, 255), (0, 30, 3, 255), (51, 15, 2, 255)));
    }

    /// <summary>What is clear lends an edge nothing of its colour, which nobody sees: a leaf cut out of white paper has no pale rim.</summary>
    [Fact]
    public void AClearPixelsColourDoesNotCount()
    {
        VkTexture.WithSmallerVersions(Rgba((200, 0, 0, 255), (255, 255, 255, 0), (255, 255, 255, 0), (255, 255, 255, 0)), 2, 2)[16..]
            .ShouldBe(Rgba((200, 0, 0, 64)));
        VkTexture.WithSmallerVersions(Rgba((200, 0, 0, 0), (100, 0, 0, 0)), 2, 1)[8..].ShouldBe(Rgba((150, 0, 0, 0)));
    }

    /// <summary>A picture that is not a power of two keeps its mean to the last pixel: the texels of an odd side all count.</summary>
    [Theory]
    [InlineData(6, 6, 2, 85)]
    [InlineData(5, 1, 1, 51)]
    [InlineData(1, 7, 1, 36)]
    [InlineData(7, 5, 2, 73)]
    public void AnOddSidesLastTexelsCount(int width, int height, int white, int mean)
    {
        // Black, with the last `white` columns white, or the last rows where there is but one column.
        var picture = Rgba([.. Enumerable.Range(0, width * height).Select(i =>
        {
            var level = (byte)((width > 1 ? i % width >= width - white : i / width >= height - white) ? 255 : 0);
            return (level, level, level, (byte)255);
        })]);
        VkTexture.WithSmallerVersions(picture, width, height)[^4..].ShouldBe(Rgba(((byte)mean, (byte)mean, (byte)mean, 255)));
    }

    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(5, 3, 15 + 2 + 1)]
    [InlineData(1, 8, 8 + 4 + 2 + 1)]
    [InlineData(256, 256, 87381)]
    public void AVersionIsHalfAsWideAndHighDownToOnePixel(int width, int height, int pixels)
    {
        var grey = Enumerable.Repeat((byte)77, 4 * width * height).ToArray();
        var versions = VkTexture.WithSmallerVersions(grey, width, height);
        versions.Length.ShouldBe(4 * pixels);
        versions.AsSpan().IndexOfAnyExcept((byte)77).ShouldBe(-1);
    }

    [Fact]
    public void APictureWithoutPixelsOrWithTooFewIsRefused()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => VkTexture.WithSmallerVersions([], 0, 4));
        Should.Throw<ArgumentOutOfRangeException>(() => VkTexture.WithSmallerVersions(new byte[12], 2, 2));
    }
}
