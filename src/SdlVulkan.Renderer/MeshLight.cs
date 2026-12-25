using System.Numerics;

namespace SdlVulkan.Renderer;

/// <summary>A lamp so far off that its light comes from one side.</summary>
/// <param name="Towards">The direction to it in the mesh's own space, of any length; without one it is at the viewer.</param>
/// <param name="Color">How strong it is in red, green and blue, each from 0 to 1; black for no lamp.</param>
/// <param name="IsOnBothSides">Whether there is one of the same colour opposite to it. Three such lamps along the axes light a mesh all round.</param>
public readonly record struct MeshLamp(Vector3 Towards, Vector3 Color, bool IsOnBothSides = false);

/// <summary>
/// The lamps that light a mesh and where it is looked at from, both in the mesh's own space. Beside the lamps there is light everywhere,
/// of which a <see cref="MeshMaterial"/> gives back its <see cref="MeshMaterial.Ambient"/>.
/// </summary>
/// <remarks>
/// A surface is lit on the side that is seen, however its triangles are wound and whichever way its normals point: tessellated CAD
/// models routinely disagree about both from one part to the next. A lamp may stand anywhere, and what faces away from all of them has the
/// light that is everywhere and no more.
/// </remarks>
public readonly record struct MeshLight
{
    /// <summary>A white lamp.</summary>
    /// <param name="toLamp">The direction to the lamp, of any length; without one it is at the viewer.</param>
    /// <param name="toViewer">The direction to the viewer, of any length: with a perspective, from what is in the middle of the view.</param>
    /// <param name="seenFrom">Where the viewer stands, for a perspective: which side of a surface is seen depends on it, and where a highlight
    /// is. Null for a parallel projection.</param>
    public MeshLight(Vector3 toLamp, Vector3 toViewer, Vector3? seenFrom = null)
    {
        var viewer = Unit(toViewer, Vector3.UnitZ);
        ToLamp = Unit(toLamp, viewer);
        (ToViewer, First) = (viewer, new MeshLamp(ToLamp, Vector3.One));
        // With the one straight behind the mesh from the other, half way between them is at right angles to both.
        Halfway = Unit(ToLamp + viewer, Vector3.Normalize(Vector3.Cross(ToLamp, MathF.Abs(ToLamp.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY)));
        Viewer = seenFrom is { } at ? new Vector4(at, 1f) : new Vector4(viewer, 0f);
    }

    /// <summary>
    /// Up to four lamps: three that hang about the mesh, and one that goes with the viewer. The light of them all is added up, and each has a
    /// highlight of its own.
    /// </summary>
    /// <param name="toViewer">The direction to the viewer, as for a single lamp.</param>
    /// <param name="first">A lamp elsewhere, or none.</param>
    /// <param name="second">Another one, or none.</param>
    /// <param name="third">And another one, or none.</param>
    /// <param name="atViewer">The colour of the lamp that goes with the viewer; black for none.</param>
    /// <param name="seenFrom">Where the viewer stands, for a perspective, as for a single lamp.</param>
    public static MeshLight FromLamps(Vector3 toViewer, MeshLamp first, MeshLamp second = default, MeshLamp third = default, Vector3 atViewer = default,
        Vector3? seenFrom = null)
    {
        var light = new MeshLight(first.Towards, toViewer, seenFrom);
        return light with
        {
            First = first with { Towards = light.ToLamp },
            Second = second with { Towards = Unit(second.Towards, light.ToViewer) },
            Third = third with { Towards = Unit(third.Towards, light.ToViewer) },
            AtViewer = atViewer,
        };
    }

    /// <summary>
    /// A lamp that lights both sides of a surface alike, by nothing but the angle between the two, with its highlight where the surface
    /// faces it: right for one that goes with the viewer, and what
    /// <see cref="VkRenderer.DrawMesh(ReadOnlySpan{float}, ReadOnlySpan{float}, RGBAColor32, Vector3, Vector3, float)"/> draws by.
    /// </summary>
    public static MeshLight FromBothSides(Vector3 toLamp) => new(toLamp, toLamp) { IsFromBothSides = true };

    /// <summary>The direction to the lamp, of several to the first, of length 1.</summary>
    public Vector3 ToLamp { get; }

    /// <summary>Half way between that lamp and the viewer, where a surface faces that mirrors one to the other, in the middle of the view; of
    /// length 1.</summary>
    public Vector3 Halfway { get; }

    /// <summary>The direction to the viewer, of length 1: with a perspective, from what is in the middle of the view.</summary>
    public Vector3 ToViewer { get; }

    /// <summary>The colour of a lamp that goes with the viewer; black for none.</summary>
    public Vector3 AtViewer { get; private init; }

    /// <summary>The lamps that hang about the mesh. One that is black is none.</summary>
    public MeshLamp First { get; private init; }

    /// <inheritdoc cref="First"/>
    public MeshLamp Second { get; private init; }

    /// <inheritdoc cref="First"/>
    public MeshLamp Third { get; private init; }

    /// <summary>Where the viewer stands (w = 1), or the direction to them (w = 0).</summary>
    public Vector4 Viewer { get; }

    /// <summary>Whether it lights both sides alike (<see cref="FromBothSides"/>).</summary>
    public bool IsFromBothSides { get; private init; }

    /// <summary>
    /// Where the highlights are seen from in a parallel view, or null for the direction to the viewer: such a view is seen from nowhere near, and
    /// what draws CAD models has a camera that stands somewhere all the same, by which it sets the highlights. In a perspective this has no say:
    /// they are seen from where the viewer stands.
    /// </summary>
    public Vector3? HighlightsFrom { get; init; }

    /// <summary>
    /// Whether every normal is on the side that is seen already, so that none is turned to it: for what is drawn in other coordinates than its
    /// normals are in, such as a line of a few pixels along the edge of a surface, whose own triangles say nothing of how that faces.
    /// </summary>
    /// <remarks>
    /// Its corners say nothing of where on the surface it is either, so its highlight is seen from <see cref="ToViewer"/>, as in a parallel view
    /// that names no place. It is then as light as the surface in such a view. In a perspective it is so in the middle of the view, and beside that
    /// a highlight on the surface is a little elsewhere. With <see cref="HighlightsFrom"/> it is so in the middle of the view only if that place
    /// lies from there towards <see cref="ToViewer"/>, which nothing asks of it: with the place aside, the two have their highlights from
    /// different directions, there too. A lamp that lights both sides alike (<see cref="FromBothSides"/>) does so here too.
    /// </remarks>
    public bool IsSideGiven { get; init; }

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
/// What a surface gives back of the light on it, by the law of Blinn and Phong, each in red, green and blue from 0 to 1.
/// </summary>
/// <param name="Ambient">What it has whichever way it faces: of the light that is everywhere, and what it shines by itself.</param>
/// <param name="Diffuse">What it gives back of a lamp's light where it faces that, and less by the cosine of the angle to it.</param>
/// <param name="Specular">What it gives back of it as a highlight, where it mirrors the lamp to the viewer.</param>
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
