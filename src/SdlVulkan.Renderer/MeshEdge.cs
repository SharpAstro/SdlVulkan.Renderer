using System.Numerics;
using System.Runtime.InteropServices;

namespace SdlVulkan.Renderer;

/// <summary>
/// An edge of a mesh, drawn as a line (<see cref="VkRenderer.DrawMeshEdges(ReadOnlySpan{MeshEdge}, ReadOnlySpan{float}, RGBAColor32, float, float, Vector4, bool)"/>):
/// its two ends, and which way the two faces that meet in it look. As the shader reads it, so a buffer of them is uploaded as it
/// stands.
/// </summary>
/// <remarks>
/// The two faces are what an outline is made of: an edge is on the outline while one of its faces is turned to the viewer and the
/// other away, which changes with every turn of the model and is worked out on the GPU. They are kept folded to an octahedron,
/// two numbers each, so an edge takes 32 bytes.
/// </remarks>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly struct MeshEdge
{
    /// <summary>Bytes an edge takes.</summary>
    public const uint Stride = 32;

    private readonly Vector3 _from, _to;
    private readonly short _firstX, _firstY, _secondX, _secondY;

    /// <param name="from">One end, in the mesh's own space.</param>
    /// <param name="to">The other.</param>
    /// <param name="firstFace">Which way one of the two faces looks, of any length.</param>
    /// <param name="secondFace">
    /// Which way the other looks, from the SAME side of the surface as the first: both out of the body or both into it. Two faces
    /// that go on flat have the same direction then, and never an outline between them.
    /// </param>
    public MeshEdge(Vector3 from, Vector3 to, Vector3 firstFace, Vector3 secondFace)
    {
        (_from, _to) = (from, to);
        (_firstX, _firstY) = Fold(firstFace);
        (_secondX, _secondY) = Fold(secondFace);
    }

    /// <summary>An edge that is no outline whichever way it is looked at: a wire, or an edge drawn always.</summary>
    public MeshEdge(Vector3 from, Vector3 to) : this(from, to, Vector3.UnitZ, Vector3.UnitZ) { }

    /// <summary>A direction as a point of the square an octahedron unfolds to, each number -1 to 1; none at all is the square's middle.</summary>
    internal static (short X, short Y) Fold(Vector3 n)
    {
        var sum = MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z);
        if (!(sum > 0f) || !float.IsFinite(sum)) return (0, 0);
        var (x, y) = (n.X / sum, n.Y / sum);
        if (n.Z < 0f)
            (x, y) = ((1f - MathF.Abs(y)) * (x >= 0f ? 1f : -1f), (1f - MathF.Abs(x)) * (y >= 0f ? 1f : -1f));
        return (BlendedMeshVertex.Snorm(x), BlendedMeshVertex.Snorm(y));
    }
}
