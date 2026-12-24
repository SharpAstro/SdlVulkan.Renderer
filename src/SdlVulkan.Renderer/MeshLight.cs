using System.Numerics;

namespace SdlVulkan.Renderer;

/// <summary>
/// The lamp that lights a mesh and where it is looked at from, both in the mesh's own space. Beside the lamp there is light everywhere,
/// of which a <see cref="MeshMaterial"/> gives back its <see cref="MeshMaterial.Ambient"/>.
/// </summary>
/// <remarks>
/// A surface is lit on the side that is seen, however its triangles are wound and whichever way its normals point: tessellated CAD
/// models routinely disagree about both from one part to the next. The lamp may stand anywhere, and what faces away from it has the
/// light that is everywhere and no more.
/// </remarks>
public readonly record struct MeshLight
{
    /// <param name="toLamp">The direction to the lamp, of any length; without one it is at the viewer.</param>
    /// <param name="toViewer">The direction to the viewer, of any length: with a perspective, from what is in the middle of the view. It
    /// places the highlight, which is taken to be seen from that direction all over the mesh.</param>
    /// <param name="seenFrom">Where the viewer stands, for a perspective: which side of a surface is seen depends on it. Null for a
    /// parallel projection.</param>
    public MeshLight(Vector3 toLamp, Vector3 toViewer, Vector3? seenFrom = null)
    {
        var viewer = Unit(toViewer, Vector3.UnitZ);
        ToLamp = Unit(toLamp, viewer);
        // With the one straight behind the mesh from the other, half way between them is at right angles to both.
        Halfway = Unit(ToLamp + viewer, Vector3.Normalize(Vector3.Cross(ToLamp, MathF.Abs(ToLamp.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY)));
        Viewer = seenFrom is { } at ? new Vector4(at, 1f) : new Vector4(viewer, 0f);
    }

    /// <summary>
    /// A lamp that lights both sides of a surface alike, by nothing but the angle between the two, with its highlight where the surface
    /// faces it: right for one that goes with the viewer, and what
    /// <see cref="VkRenderer.DrawMesh(ReadOnlySpan{float}, ReadOnlySpan{float}, RGBAColor32, Vector3, Vector3, float)"/> draws by.
    /// </summary>
    public static MeshLight FromBothSides(Vector3 toLamp) => new(toLamp, toLamp) { IsFromBothSides = true };

    /// <summary>The direction to the lamp, of length 1.</summary>
    public Vector3 ToLamp { get; }

    /// <summary>Half way between the lamp and the viewer, where a surface faces that mirrors one to the other; of length 1.</summary>
    public Vector3 Halfway { get; }

    /// <summary>Where the viewer stands (w = 1), or the direction to them (w = 0).</summary>
    public Vector4 Viewer { get; }

    /// <summary>Whether it lights both sides alike (<see cref="FromBothSides"/>).</summary>
    public bool IsFromBothSides { get; private init; }

    /// <summary>A direction as a point of the square an octahedron unfolds to, each number -1 to 1; none at all is the square's middle.</summary>
    internal static (short X, short Y) Fold(Vector3 n)
    {
        var sum = MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z);
        if (!(sum > 0f) || !float.IsFinite(sum)) return (0, 0);
        var (x, y) = (n.X / sum, n.Y / sum);
        if (n.Z < 0f)
            (x, y) = ((1f - MathF.Abs(y)) * (x >= 0f ? 1f : -1f), (1f - MathF.Abs(x)) * (y >= 0f ? 1f : -1f));
        return (ColoredMeshVertex.Snorm(x), ColoredMeshVertex.Snorm(y));
    }

    private static Vector3 Unit(Vector3 v, Vector3 orElse)
        => v.LengthSquared() is var squared && float.IsNormal(squared) ? v / MathF.Sqrt(squared) : orElse;
}

/// <summary>
/// What a surface gives back of the light on it, by the law of Blinn and Phong, each in red, green and blue from 0 to 1: the surface's own
/// colour times that of the light.
/// </summary>
/// <param name="Ambient">What it has whichever way it faces: of the light that is everywhere, and what it shines by itself.</param>
/// <param name="Diffuse">What it has besides where it faces the lamp, and less by the cosine of the angle to it.</param>
/// <param name="Specular">Its highlight, where it mirrors the lamp to the viewer.</param>
/// <param name="Shininess">The power by which the highlight falls off around that; 0 or less for none.</param>
/// <param name="Opacity">How much of what is behind it a mesh hides that is drawn see-through, from 0 to 1.</param>
/// <param name="Mirrored">What it has besides all that whichever way it faces, such as a mirror image of what is around it: neither a picture
/// on it nor its opacity takes that down.</param>
public readonly record struct MeshMaterial(Vector3 Ambient, Vector3 Diffuse, Vector3 Specular = default, float Shininess = 0f, float Opacity = 1f,
    Vector3 Mirrored = default)
{
    /// <summary>A quarter of <paramref name="color"/> everywhere and the rest by the angle to the lamp, with its alpha for the opacity.</summary>
    public static MeshMaterial Of(RGBAColor32 color, Vector3 specular = default, float shininess = 0f)
    {
        var own = new Vector3(color.Red, color.Green, color.Blue) / 255f;
        return new(0.25f * own, 0.75f * own, specular, shininess, color.Alpha / 255f);
    }
}
