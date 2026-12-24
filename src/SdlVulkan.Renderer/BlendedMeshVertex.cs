using System.Numerics;
using System.Runtime.InteropServices;

namespace SdlVulkan.Renderer;

/// <summary>
/// A corner of a triangle that lets what is behind it through (<see cref="VkRenderer.DrawBlendedMesh(ReadOnlySpan{BlendedMeshVertex}, ReadOnlySpan{uint}, ReadOnlySpan{float}, in MeshLight, float, float)"/>):
/// where it is, which way the surface faces there, and what it is made of. As the shader reads it, so a buffer of them is
/// uploaded as it stands. A solid mesh coloured by corner is made of the same
/// (<see cref="VkRenderer.DrawColoredMesh(ReadOnlySpan{BlendedMeshVertex}, ReadOnlySpan{float}, in MeshLight)"/>).
/// </summary>
/// <remarks>The material is the corner's and not the draw's, because one draw holds the triangles of many surfaces: they blend
/// back to front, in whatever order that brings them. Its colours are kept in a byte a channel, and its shininess in halves up to
/// 127.5.</remarks>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly struct BlendedMeshVertex
{
    /// <summary>Bytes a vertex takes.</summary>
    public const uint Stride = 32;

    private readonly float _x, _y, _z;
    private readonly short _normalX, _normalY, _normalZ, _nearer;
    private readonly uint _diffuse, _ambient, _specular;

    /// <param name="position">Where the corner is, in the mesh's own space.</param>
    /// <param name="normal">The surface's direction there, of length 1, on either side of it. Zero for a surface that is
    /// not lit and keeps its colour as it is.</param>
    /// <param name="color">Its colour, and in the alpha how much of what is behind it is hidden: lit as
    /// <see cref="MeshMaterial.Of"/> has it, without a highlight.</param>
    /// <param name="nearer">Its share of the draw's depth bias, 0 to 1. Two surfaces that lie in each other flicker as the mesh
    /// turns, unless one is drawn a little nearer than the other.</param>
    public BlendedMeshVertex(Vector3 position, Vector3 normal, RGBAColor32 color, float nearer = 0f) : this(position, normal, nearer)
    {
        // A quarter for the ambient light, and what is left of the colour for the lamp's, so that the two make up exactly that colour.
        var (red, green, blue) = (color.Red / 4, color.Green / 4, color.Blue / 4);
        _ambient = Pack(red, green, blue, 0);
        _diffuse = Pack(color.Red - red, color.Green - green, color.Blue - blue, color.Alpha);
    }

    /// <param name="position">Where the corner is, in the mesh's own space.</param>
    /// <param name="normal">The surface's direction there, of length 1, on either side of it. Zero for a surface that is
    /// not lit and has the sum of its ambient and its diffuse colour.</param>
    /// <param name="material">What the surface is made of there.</param>
    /// <param name="nearer">Its share of the draw's depth bias, 0 to 1.</param>
    public BlendedMeshVertex(Vector3 position, Vector3 normal, in MeshMaterial material, float nearer = 0f) : this(position, normal, nearer)
    {
        _ambient = Pack(material.Ambient, 0f);
        _diffuse = Pack(material.Diffuse, material.Opacity);
        _specular = Pack(material.Specular, material.Shininess / 127.5f);
    }

    private BlendedMeshVertex(Vector3 position, Vector3 normal, float nearer)
    {
        (_x, _y, _z) = (position.X, position.Y, position.Z);
        (_normalX, _normalY, _normalZ, _nearer) = (Snorm(normal.X), Snorm(normal.Y), Snorm(normal.Z), Snorm(nearer));
    }

    private static uint Pack(Vector3 rgb, float alpha) => Pack(Unorm(rgb.X), Unorm(rgb.Y), Unorm(rgb.Z), Unorm(alpha));

    private static uint Pack(int red, int green, int blue, int alpha) => (uint)(red | green << 8 | blue << 16 | alpha << 24);

    /// <summary>0 to 1 as a byte's share of it.</summary>
    private static int Unorm(float value) => (int)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f);

    /// <summary>-1 to 1 as a signed 16-bit share of it; what is not a number is 0.</summary>
    internal static short Snorm(float value)
        => float.IsNaN(value) ? (short)0 : (short)MathF.Round(Math.Clamp(value, -1f, 1f) * short.MaxValue);
}
