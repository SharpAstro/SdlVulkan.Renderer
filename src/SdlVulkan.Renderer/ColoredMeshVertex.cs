using System.Numerics;
using System.Runtime.InteropServices;

namespace SdlVulkan.Renderer;

/// <summary>
/// A corner of a mesh coloured by corner
/// (<see cref="VkRenderer.DrawColoredMesh(ReadOnlySpan{ColoredMeshVertex}, ReadOnlySpan{float}, in MeshLight)"/>):
/// where it is, which way the surface faces there, and what it is made of. As the shader reads it, so a buffer of them is
/// uploaded as it stands.
/// </summary>
/// <remarks>Its colours are kept in a byte a channel, and its shininess in halves up to 127.5.</remarks>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
public readonly struct ColoredMeshVertex
{
    /// <summary>Bytes a vertex takes.</summary>
    public const uint Stride = 32;

    private readonly float _x, _y, _z;
    private readonly short _normalX, _normalY, _normalZ, _unused;
    private readonly uint _diffuse, _ambient, _specular;

    /// <param name="position">Where the corner is, in the mesh's own space.</param>
    /// <param name="normal">The surface's direction there, of length 1, on either side of it.</param>
    /// <param name="color">Its colour: lit as <see cref="MeshMaterial.Of"/> has it, without a highlight. Its alpha is its opacity, which a
    /// solid has no use for.</param>
    public ColoredMeshVertex(Vector3 position, Vector3 normal, RGBAColor32 color) : this(position, normal)
    {
        // A quarter for the ambient light, and what is left of the colour for the lamp's, so that the two make up exactly that colour.
        var (red, green, blue) = (color.Red / 4, color.Green / 4, color.Blue / 4);
        _ambient = Pack(red, green, blue, 0);
        _diffuse = Pack(color.Red - red, color.Green - green, color.Blue - blue, color.Alpha);
    }

    /// <param name="position">Where the corner is, in the mesh's own space.</param>
    /// <param name="normal">The surface's direction there, of length 1, on either side of it.</param>
    /// <param name="material">What the surface is made of there; a solid has no use for its opacity. What it mirrors is kept with its ambient colour, so
    /// that a see-through mesh takes it down with its opacity: what the mesh as a whole mirrors is there in full.</param>
    public ColoredMeshVertex(Vector3 position, Vector3 normal, in MeshMaterial material) : this(position, normal)
    {
        _ambient = Pack(material.Ambient + material.Mirrored, 0f);
        _diffuse = Pack(material.Diffuse, material.Opacity);
        _specular = Pack(material.Specular, material.Shininess / 127.5f);
    }

    private ColoredMeshVertex(Vector3 position, Vector3 normal)
    {
        (_x, _y, _z) = (position.X, position.Y, position.Z);
        (_normalX, _normalY, _normalZ) = (Snorm(normal.X), Snorm(normal.Y), Snorm(normal.Z));
    }

    private static uint Pack(Vector3 rgb, float alpha) => Pack(Unorm(rgb.X), Unorm(rgb.Y), Unorm(rgb.Z), Unorm(alpha));

    private static uint Pack(int red, int green, int blue, int alpha) => (uint)(red | green << 8 | blue << 16 | alpha << 24);

    /// <summary>0 to 1 as a byte's share of it.</summary>
    private static int Unorm(float value) => (int)MathF.Round(Math.Clamp(value, 0f, 1f) * 255f);

    /// <summary>-1 to 1 as a signed 16-bit share of it; what is not a number is 0.</summary>
    internal static short Snorm(float value)
        => float.IsNaN(value) ? (short)0 : (short)MathF.Round(Math.Clamp(value, -1f, 1f) * short.MaxValue);
}
