using System.Runtime.InteropServices;

namespace SdlVulkan.Renderer;

/// <summary>
/// A corner of a triangle that lets what is behind it through (<see cref="VkRenderer.DrawBlendedMesh(ReadOnlySpan{BlendedMeshVertex}, ReadOnlySpan{uint}, ReadOnlySpan{float}, System.Numerics.Vector3, float, float, float, float)"/>):
/// where it is, which way the surface faces there, and its colour and opacity. As the shader reads it, so a buffer of them is
/// uploaded as it stands.
/// </summary>
/// <remarks>The colour is the corner's and not the draw's, because one draw holds the triangles of many surfaces: they blend
/// back to front, in whatever order that brings them.</remarks>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly struct BlendedMeshVertex
{
    /// <summary>Bytes a vertex takes.</summary>
    public const uint Stride = 24;

    private readonly float _x, _y, _z;
    private readonly short _normalX, _normalY, _normalZ, _nearer;
    private readonly byte _red, _green, _blue, _alpha;

    /// <param name="position">Where the corner is, in the mesh's own space.</param>
    /// <param name="normal">The surface's direction there, of length 1. Either side: it is lit from both. Zero for a surface that is
    /// not lit and keeps its colour as it is.</param>
    /// <param name="color">Its colour, and in the alpha how much of what is behind it is hidden.</param>
    /// <param name="nearer">Its share of the draw's depth bias, 0 to 1. Two surfaces that lie in each other flicker as the mesh
    /// turns, unless one is drawn a little nearer than the other.</param>
    public BlendedMeshVertex(System.Numerics.Vector3 position, System.Numerics.Vector3 normal, RGBAColor32 color, float nearer = 0f)
    {
        (_x, _y, _z) = (position.X, position.Y, position.Z);
        (_normalX, _normalY, _normalZ, _nearer) = (Snorm(normal.X), Snorm(normal.Y), Snorm(normal.Z), Snorm(nearer));
        (_red, _green, _blue, _alpha) = (color.Red, color.Green, color.Blue, color.Alpha);
    }

    /// <summary>-1 to 1 as a signed 16-bit share of it; what is not a number is 0.</summary>
    internal static short Snorm(float value)
        => float.IsNaN(value) ? (short)0 : (short)MathF.Round(Math.Clamp(value, -1f, 1f) * short.MaxValue);
}
