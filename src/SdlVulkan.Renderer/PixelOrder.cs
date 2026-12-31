using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace SdlVulkan.Renderer;

/// <summary>From the order in which the card keeps a picture (B8G8R8A8) to the one a caller gets it in (R, G, B, A).</summary>
internal static class PixelOrder
{
    /// <summary>
    /// Copies a picture out of memory that the card shares, with red and blue in each other's place. It is copied whole and turned round where it then
    /// is: shared memory can be slow to read, and a byte at a time is the slowest way.
    /// </summary>
    public static void CopySwapped(ReadOnlySpan<byte> bgra, Span<byte> rgba)
    {
        bgra.CopyTo(rgba);
        SwapRedAndBlue(rgba[..bgra.Length]);
    }

    /// <summary>Puts the red and the blue of every pixel, four bytes each, in each other's place.</summary>
    public static void SwapRedAndBlue(Span<byte> pixels)
    {
        var at = 0;
        if (Vector128.IsHardwareAccelerated)
        {
            ref var first = ref MemoryMarshal.GetReference(pixels);
            var order = Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
            for (; at <= pixels.Length - Vector128<byte>.Count; at += Vector128<byte>.Count)
                Vector128.Shuffle(Vector128.LoadUnsafe(ref first, (nuint)at), order).StoreUnsafe(ref first, (nuint)at);
        }
        for (; at + 3 < pixels.Length; at += 4)
            (pixels[at], pixels[at + 2]) = (pixels[at + 2], pixels[at]);
    }
}
