using Vortice.Vulkan;

namespace SdlVulkan.Renderer;

/// <summary>
/// A Vulkan texture created from raw BGRA pixel data.
/// Owns its own VkImage, VkImageView, VkSampler, VkDeviceMemory, and VkDescriptorSet.
///
/// Supports two creation modes:
/// - CreateFromBgra: immediate upload via one-shot command (blocks GPU — use sparingly)
/// - CreateDeferred + RecordUpload + CleanupStaging: non-blocking, records into frame command buffer
/// </summary>
public sealed unsafe partial class VkTexture : IDisposable
{
    public VkDescriptorSet DescriptorSet { get; }

    /// <summary>
    /// A descriptor set binding THIS texture at 0 and <paramref name="mask"/> at 1, for
    /// <see cref="VkPipelineSet.MaskedPipeline"/>. The caller owns the set and returns it with
    /// <see cref="VulkanContext.FreeMaskedDescriptorSet"/>; neither texture is captured, so both must
    /// outlive any frame that draws with it.
    /// </summary>
    /// <remarks>
    /// A method here rather than the image views being made public: a view handed out is a view
    /// somebody can bind after the texture that owns it has been deferred for destruction, which is
    /// exactly the use-after-free the deferred-destroy machinery exists to prevent.
    /// </remarks>
    public VkDescriptorSet CreateMaskedDescriptorSet(VkTexture mask)
    {
        ArgumentNullException.ThrowIfNull(mask);
        var set = _ctx.AllocateMaskedDescriptorSet();
        _ctx.UpdateMaskedDescriptorSet(set, _imageView, _sampler, mask._imageView, mask._sampler);
        return set;
    }
    public int Width { get; }
    public int Height { get; }

    /// <summary>The bytes of the image's pixels in its own format, what a memory budget should count: four a
    /// pixel for an 8-bit RGBA texture, half a pixel for BC1. Set by <see cref="CreateDeferred"/>; a texture made
    /// another way (Y'CbCr planes) reports four a pixel.</summary>
    public long ImageBytes
    {
        get => _imageBytes > 0 ? _imageBytes : (long)Width * Height * 4;
        private init => _imageBytes = value;
    }
    private readonly long _imageBytes;

    /// <summary>The image and its smaller versions, which follow it in the staging buffer.</summary>
    private uint Levels { get; init; } = 1;

    /// <summary>True once the upload commands have been recorded and the staging buffer can be freed after submit.
    /// False again if the frame that carried the upload never reached the queue: the upload is then recorded
    /// into the next frame on its own, as long as the staging buffer is still held.</summary>
    public bool IsUploaded { get; private set; }

    // Cached so a re-queued upload allocates no delegate per frame it rides.
    private Action? _requeueUpload;

    private readonly VulkanContext _ctx;
    private VkImage _image;
    private VkDeviceMemory _imageMemory;
    private VkImageView _imageView;
    private VkSampler _sampler;

    // Staging resources — kept alive until upload is submitted, then freed
    private VkBuffer _stagingBuffer;
    private VkDeviceMemory _stagingMemory;
    private bool _disposed;

    private VkTexture(VulkanContext ctx, VkImage image, VkDeviceMemory imageMemory,
        VkImageView imageView, VkSampler sampler, VkDescriptorSet descriptorSet,
        int width, int height, VkBuffer stagingBuffer, VkDeviceMemory stagingMemory, bool uploaded)
    {
        _ctx = ctx;
        _image = image;
        _imageMemory = imageMemory;
        _imageView = imageView;
        _sampler = sampler;
        DescriptorSet = descriptorSet;
        Width = width;
        Height = height;
        _stagingBuffer = stagingBuffer;
        _stagingMemory = stagingMemory;
        IsUploaded = uploaded;
    }

    /// <summary>
    /// Bytes one texel occupies in <paramref name="format"/>, for sizing a staging buffer.
    /// </summary>
    /// <remarks>
    /// Deliberately a closed set that THROWS on anything else, rather than assuming four. The upload
    /// path used to take a format and size its staging buffer at four bytes a pixel regardless, which
    /// went wrong in two different directions and neither is the one it looks like.
    /// <para>WIDER than four bytes, and the buffer is too small: the copy into it throws, so no format
    /// above 32 bits could be uploaded at all.</para>
    /// <para>NARROWER, and the buffer is oversized but the bytes still land where the image copy reads
    /// them, since Vulkan derives the copy's extent from the image rather than the buffer. So a
    /// single-channel texture rendered CORRECTLY and quietly cost four times the staging it needed --
    /// which for the masks this exists to carry is megabytes per tile, on exactly the path that was
    /// trying to save them.</para>
    /// <para>Adding a format here is one line. Being wrong about one is a throw on the wide side and
    /// wasted memory on the narrow, so it fails loudly in the direction that matters.</para>
    /// </remarks>
    private static bool IsBc1(VkFormat format) => format is VkFormat.Bc1RgbUnormBlock or VkFormat.Bc1RgbaUnormBlock;

    /// <summary>The bytes of a <paramref name="width"/> × <paramref name="height"/> image of
    /// <paramref name="format"/>, tightly packed: what its staging buffer holds and its upload copies. A BC1
    /// image is 8 bytes for every 4×4 block, the last column and row of blocks covering a partial edge
    /// (the copy's extent stops at the image's edge, as Vulkan allows for a block format).</summary>
    internal static long StagingBytes(VkFormat format, int width, int height) => IsBc1(format)
        ? (long)((width + 3) / 4) * ((height + 3) / 4) * 8
        : (long)width * height * BytesPerPixel(format);

    private static int BytesPerPixel(VkFormat format) => format switch
    {
        VkFormat.R8Unorm or VkFormat.R8Snorm or VkFormat.R8Uint or VkFormat.R8Sint or VkFormat.R8Srgb => 1,
        VkFormat.R8G8Unorm or VkFormat.R16Unorm or VkFormat.R16Sfloat => 2,
        VkFormat.B8G8R8A8Unorm or VkFormat.B8G8R8A8Srgb
            or VkFormat.R8G8B8A8Unorm or VkFormat.R8G8B8A8Srgb
            or VkFormat.R32Sfloat or VkFormat.R16G16Sfloat => 4,
        VkFormat.R16G16B16A16Sfloat or VkFormat.R32G32Sfloat => 8,
        VkFormat.R32G32B32A32Sfloat => 16,
        _ => throw new ArgumentOutOfRangeException(nameof(format), format,
            "texel size unknown; add it to VkTexture.BytesPerPixel rather than letting the staging "
            + "buffer be sized wrong")
    };

    /// <summary>
    /// Creates a texture with deferred upload. Call RecordUpload() with the frame's command buffer
    /// before the render pass to schedule the GPU copy. No vkQueueWaitIdle — zero blocking.
    /// Call CleanupStaging() after the frame is submitted to free the staging buffer.
    /// </summary>
    /// <param name="format">Pixel format of <paramref name="pixelData"/>. Defaults to
    /// <see cref="VkFormat.B8G8R8A8Unorm"/> for historical reasons; callers with RGBA byte
    /// layout (the common CPU-renderer output) should pass <see cref="VkFormat.R8G8B8A8Unorm"/>
    /// and skip any CPU-side swizzle — letting the driver read the bytes directly is cheaper
    /// than a per-pixel swap loop. <see cref="VkFormat.Bc1RgbUnormBlock"/> takes BC1 blocks, 8 bytes for
    /// every 4×4 pixels in rows of blocks, a partial block at the right and bottom edges where the size is
    /// not a multiple of 4: an eighth of the RGBA in memory and in the upload. Only on a device whose
    /// <see cref="VulkanDevice.SupportsBc1Textures"/> is true; elsewhere it throws.</param>
    public static VkTexture CreateDeferred(VulkanContext ctx, ReadOnlySpan<byte> pixelData, int width, int height,
        VkFormat format = VkFormat.B8G8R8A8Unorm)
        => Create(ctx, pixelData, width, height, format, levels: 1, StagingBytes(format, width, height), ctx.LinearClampSampler);

    /// <summary>
    /// A texture of packed RGBA pixels that may be seen from any distance, for a picture on a mesh: from afar it is taken from a smaller version
    /// of itself, without which a wall tiled with it would flicker with single pixels. Uploaded as <see cref="CreateDeferred"/>'s are.
    /// </summary>
    /// <param name="ctx">The context it is drawn in.</param>
    /// <param name="versions">What <see cref="WithSmallerVersions"/> makes of the picture.</param>
    /// <param name="width">How wide the picture itself is.</param>
    /// <param name="height">How high it is.</param>
    /// <param name="across">What is to the left and the right of it.</param>
    /// <param name="down">What is above and below it.</param>
    public static VkTexture CreateTiled(VulkanContext ctx, ReadOnlySpan<byte> versions, int width, int height,
        PictureBeyond across = PictureBeyond.Again, PictureBeyond down = PictureBeyond.Again)
    {
        var (levels, bytes) = SmallerVersions(width, height);
        if (versions.Length != bytes)
            throw new ArgumentException($"{versions.Length} bytes are not a picture of {width} x {height} with its smaller versions, which take {bytes}.", nameof(versions));
        return Create(ctx, versions, width, height, VkFormat.R8G8B8A8Unorm, levels, bytes, ctx.GraphicsDevice.PictureSampler(across, down));
    }

    /// <summary>How many versions a picture has with those half as wide and high as the one before, down to a single pixel, and their bytes.</summary>
    private static (uint Levels, long Bytes) SmallerVersions(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        var (levels, bytes) = (1u, 4L * width * height);
        for (; width > 1 || height > 1; levels++)
        {
            (width, height) = (Math.Max(1, width / 2), Math.Max(1, height / 2));
            bytes += 4L * width * height;
        }
        return (levels, bytes);
    }

    /// <summary>
    /// A picture of packed RGBA pixels and behind it its smaller versions, for <see cref="CreateTiled"/>. No device is asked, so a worker
    /// can make it. A pixel is the mean of the four it stands for, their colours by their opacity: what is clear lends nothing of a colour
    /// that nobody sees to the edge beside it. Where a side is odd a pixel stands for parts of three texels along it, so that every texel
    /// counts alike and the picture keeps its mean.
    /// </summary>
    public static byte[] WithSmallerVersions(ReadOnlySpan<byte> rgba, int width, int height)
    {
        var all = new byte[SmallerVersions(width, height).Bytes];
        rgba[..checked(4 * width * height)].CopyTo(all);
        var from = 0;
        Span<int> across = stackalloc int[3], down = stackalloc int[3];
        for (var (w, h) = (width, height); w > 1 || h > 1;)
        {
            var (smallW, smallH, to) = (Math.Max(1, w / 2), Math.Max(1, h / 2), from + 4 * w * h);
            for (var y = 0; y < smallH; y++)
            {
                var (rows, rowsTotal) = Shares(y, h, down);
                for (var x = 0; x < smallW; x++)
                {
                    var (columns, columnsTotal) = Shares(x, w, across);
                    long red = 0, green = 0, blue = 0, opacity = 0, plainRed = 0, plainGreen = 0, plainBlue = 0;
                    for (var row = 0; row < rows; row++)
                        for (var column = 0; column < columns; column++)
                        {
                            var at = from + 4 * ((2 * y + row) * w + 2 * x + column);
                            var share = (long)down[row] * across[column];
                            long r = all[at] * share, g = all[at + 1] * share, b = all[at + 2] * share, a = all[at + 3];
                            (red, green, blue, opacity) = (red + r * a, green + g * a, blue + b * a, opacity + a * share);
                            (plainRed, plainGreen, plainBlue) = (plainRed + r, plainGreen + g, plainBlue + b);
                        }
                    var total = (long)rowsTotal * columnsTotal;
                    var pixel = all.AsSpan(to + 4 * (y * smallW + x), 4);
                    (pixel[0], pixel[1], pixel[2]) = opacity > 0
                        ? ((byte)((red + opacity / 2) / opacity), (byte)((green + opacity / 2) / opacity), (byte)((blue + opacity / 2) / opacity))
                        : ((byte)((plainRed + total / 2) / total), (byte)((plainGreen + total / 2) / total), (byte)((plainBlue + total / 2) / total));
                    pixel[3] = (byte)((opacity + total / 2) / total);
                }
            }
            (from, w, h) = (to, smallW, smallH);
        }
        return all;

        // What pixel i of a side half as long takes of the texels from 2i on along a side of `length`: how many of them, how much of each
        // (in `shares`), and the sum of that. An odd side of 2n + 1 has n pixels, each over 2 + 1/n texels: n - i of the first, n of the
        // middle one and i + 1 of the third, so each texel is shared out in full.
        static (int Count, int Total) Shares(int i, int length, Span<int> shares)
        {
            var n = length / 2;
            if (length == 1) { shares[0] = 1; return (1, 1); }
            if (length % 2 == 0) { shares[0] = shares[1] = 1; return (2, 2); }
            (shares[0], shares[1], shares[2]) = (n - i, n, i + 1);
            return (3, length);
        }
    }

    private static VkTexture Create(VulkanContext ctx, ReadOnlySpan<byte> pixelData, int width, int height,
        VkFormat format, uint levels, long bytes, VkSampler sampler)
    {
        var api = ctx.DeviceApi;
        var bufferSize = (ulong)bytes;
        if (IsBc1(format) && !ctx.GraphicsDevice.SupportsBc1Textures)
            throw new NotSupportedException(
                $"{format} needs the device's textureCompressionBC feature; check VulkanDevice.SupportsBc1Textures first.");

        // Create and fill staging buffer
        VkBufferCreateInfo bufCI = new()
        {
            size = bufferSize,
            usage = VkBufferUsageFlags.TransferSrc,
            sharingMode = VkSharingMode.Exclusive
        };
        api.vkCreateBuffer(&bufCI, null, out var stagingBuffer).CheckResult();

        api.vkGetBufferMemoryRequirements(stagingBuffer, out var memReqs);
        ctx.GraphicsDevice.NoteBufferCreated();
        VkMemoryAllocateInfo allocInfo = new()
        {
            allocationSize = memReqs.size,
            memoryTypeIndex = ctx.FindMemoryType(memReqs.memoryTypeBits,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent)
        };
        api.vkAllocateMemory(&allocInfo, null, out var stagingMemory).CheckResult();
        api.vkBindBufferMemory(stagingBuffer, stagingMemory, 0);

        void* mapped;
        api.vkMapMemory(stagingMemory, 0, bufferSize, 0, &mapped);
        pixelData.CopyTo(new Span<byte>(mapped, (int)bufferSize));
        api.vkUnmapMemory(stagingMemory);

        // Create device-local image
        VkImageCreateInfo imageCI = new()
        {
            imageType = VkImageType.Image2D,
            format = format,
            extent = new VkExtent3D((uint)width, (uint)height, 1),
            mipLevels = levels,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.TransferDst | VkImageUsageFlags.Sampled,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined
        };
        api.vkCreateImage(&imageCI, null, out var image).CheckResult();
        ctx.GraphicsDevice.NoteImageCreated();

        api.vkGetImageMemoryRequirements(image, out var imgMemReqs);
        VkMemoryAllocateInfo imgAllocInfo = new()
        {
            allocationSize = imgMemReqs.size,
            memoryTypeIndex = ctx.FindMemoryType(imgMemReqs.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal)
        };
        api.vkAllocateMemory(&imgAllocInfo, null, out var imageMemory).CheckResult();
        api.vkBindImageMemory(image, imageMemory, 0);

        // Create image view
        var viewCI = new VkImageViewCreateInfo(
            image, VkImageViewType.Image2D, format,
            VkComponentMapping.Rgba,
            new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, levels, 0, 1));
        api.vkCreateImageView(&viewCI, null, out var imageView).CheckResult();

        // Samplers carry no per-image state, so every texture asking for its own identical one only
        // burned maxSamplerAllocationCount (commonly 4096) — reached by a single page carrying a few
        // thousand small images. The device's are shared.

        // Allocate and update descriptor set
        var descriptorSet = ctx.AllocateDescriptorSet();
        ctx.UpdateDescriptorSet(descriptorSet, imageView, sampler);

        return new VkTexture(ctx, image, imageMemory, imageView, sampler, descriptorSet,
            width, height, stagingBuffer, stagingMemory, uploaded: false)
        {
            ImageBytes = (long)bufferSize,
            Levels = levels,
        };
    }

    /// <summary>
    /// Records the staging→image copy commands into the given command buffer.
    /// Must be called BEFORE BeginRenderPass (transfers can't happen inside a render pass).
    /// </summary>
    public void RecordUpload(VkCommandBuffer cmd)
    {
        if (IsUploaded) return;
        // A texture made from Y'CbCr planes is written by a compute dispatch, not copied (VkTexture.YCbCr.cs).
        if (_conversion is { } conversion)
        {
            if (!_disposed) RecordConversionIntoFrame(cmd, conversion);
            return;
        }
        // Nothing left to upload from: disposed, or its staging already freed. Recording a copy from a
        // null buffer is what this used to do for a disposed texture.
        if (_disposed || _stagingBuffer == VkBuffer.Null) return;

        var api = _ctx.DeviceApi;

        VulkanHelpers.TransitionImageLayout(api, cmd, _image,
            VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal, Levels);

        var regions = stackalloc VkBufferImageCopy[(int)Levels];
        var (offset, w, h) = (0UL, Width, Height);
        for (var level = 0u; level < Levels; level++)
        {
            regions[level] = new()
            {
                bufferOffset = offset,
                bufferRowLength = 0,
                bufferImageHeight = 0,
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, level, 0, 1),
                imageOffset = new VkOffset3D(0, 0, 0),
                imageExtent = new VkExtent3D((uint)w, (uint)h, 1)
            };
            // Only a tiled texture has more than one, and it is of four bytes a pixel.
            offset += 4UL * (ulong)w * (ulong)h;
            (w, h) = (Math.Max(1, w / 2), Math.Max(1, h / 2));
        }
        api.vkCmdCopyBufferToImage(cmd, _stagingBuffer, _image, VkImageLayout.TransferDstOptimal, Levels, regions);

        VulkanHelpers.TransitionImageLayout(api, cmd, _image,
            VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal, Levels);

        IsUploaded = true;
        // Provisional until the frame carrying it reaches the queue (VulkanContext.OnFrameDropped). A
        // one-shot's command buffer registers nothing: its submit is synchronous and its caller sees it fail.
        _ctx.OnFrameDropped(cmd, _requeueUpload ??= RequeueUpload);
    }

    /// <summary>The frame that carried this upload was dropped: the image is still unwritten (and
    /// Undefined), so mark it so and have the context record the upload into the next frame.</summary>
    private void RequeueUpload()
    {
        if (_disposed) return;
        IsUploaded = false;
        _ctx.RequeueTextureUpload(this);
    }

    /// <summary>
    /// Frees the staging buffer once no frame can still be copying from it. Safe to call multiple times.
    /// A no-op while the upload is not recorded (<see cref="IsUploaded"/> false), which includes an upload
    /// whose frame was dropped and is waiting to be recorded again: freeing its staging then would leave
    /// the image unwritten for good. Such a buffer is freed with the texture instead.
    /// </summary>
    public void CleanupStaging()
    {
        if (!IsUploaded) return;
        ReleaseStaging();
    }

    /// <summary>
    /// Deferred, never destroyed on the spot. "After the frame that uploads it was submitted" is not
    /// "after the GPU finished reading it": a frame is in flight for a while after its submit, and an
    /// upload re-recorded after a dropped frame rides a LATER frame than the one its owner saw, so a
    /// consumer disposing the texture a frame after it made it (the planner chart does) freed the buffer
    /// under a copy still running. The deferred-destroy schedule waits for every frame that could read it.
    /// </summary>
    private void ReleaseStaging()
    {
        if (_stagingBuffer == VkBuffer.Null) return;
        var device = _ctx.GraphicsDevice;
        _ctx.DeferDestroy(buffer: _stagingBuffer, memory: _stagingMemory);
        _ctx.DeferDestroy(device.NoteBufferDestroyed);
        _stagingBuffer = VkBuffer.Null;
        _stagingMemory = VkDeviceMemory.Null;
    }

    /// <summary>
    /// Legacy: creates and uploads immediately via one-shot command (blocks GPU).
    /// Use CreateDeferred + RecordUpload for non-blocking uploads.
    /// </summary>
    public static VkTexture CreateFromBgra(VulkanContext ctx, ReadOnlySpan<byte> bgraData, int width, int height)
    {
        var tex = CreateDeferred(ctx, bgraData, width, height);
        try
        {
            ctx.ExecuteOneShot(cmd => tex.RecordUpload(cmd));
        }
        catch (VkException ex) when (ex.Result != VkResult.Timeout)
        {
            // The submit did not take, so nothing references the texture: free it rather than leak it
            // per attempt. A timeout is left alone, since its copy is still pending on the staging buffer.
            tex.Dispose();
            throw;
        }
        tex.CleanupStaging();
        return tex;
    }

    /// <summary>
    /// <see cref="CreateDeferred"/> for float RGBA: converts to <see cref="Half"/> and makes an
    /// <see cref="VkFormat.R16G16B16A16Sfloat"/> texture, to be drawn with <see cref="VkRenderer.DrawHdrImage"/>.
    /// Half precision keeps ~3 decimal digits and reaches 65504, which holds any HDR image in scene-linear light;
    /// it is half the memory of 32-bit floats and what every GPU filters.
    /// </summary>
    /// <param name="rgba">Four floats a pixel, R, G, B, A, row 0 at the TOP (the order Vulkan uploads), no row
    /// padding. RGB are linear light in whatever units the caller draws them in (for
    /// <see cref="VkRenderer.DrawHdrImage"/>, 1.0 = 203 cd/m²); alpha is STRAIGHT (not premultiplied), 0 to 1.
    /// Length must be <c>width * height * 4</c>.</param>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    public static VkTexture CreateDeferredFromRgbaFloat(VulkanContext ctx, ReadOnlySpan<float> rgba, int width, int height)
    {
        var count = checked(width * height * 4);
        if (rgba.Length != count)
            throw new ArgumentException($"expected {count} floats for {width}x{height} RGBA, got {rgba.Length}", nameof(rgba));
        var halves = new Half[count];
        for (var i = 0; i < count; i++) halves[i] = (Half)rgba[i];
        return CreateDeferred(ctx, System.Runtime.InteropServices.MemoryMarshal.AsBytes(halves.AsSpan()), width, height,
            VkFormat.R16G16B16A16Sfloat);
    }

    /// <summary>
    /// <see cref="CreateFromBgra"/> for float RGBA: uploads immediately via a one-shot command (blocks the GPU).
    /// See <see cref="CreateDeferredFromRgbaFloat"/> for the layout of <paramref name="rgba"/> and the format.
    /// </summary>
    /// <param name="rgba">Four floats a pixel, R, G, B, A, top row first, straight alpha; length
    /// <c>width * height * 4</c>.</param>
    /// <param name="width">Width in pixels.</param>
    /// <param name="height">Height in pixels.</param>
    public static VkTexture CreateFromRgbaFloat(VulkanContext ctx, ReadOnlySpan<float> rgba, int width, int height)
    {
        var tex = CreateDeferredFromRgbaFloat(ctx, rgba, width, height);
        try
        {
            ctx.ExecuteOneShot(cmd => tex.RecordUpload(cmd));
        }
        catch (VkException ex) when (ex.Result != VkResult.Timeout)
        {
            tex.Dispose();
            throw;
        }
        tex.CleanupStaging();
        return tex;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        IsUploaded = false; // prevent use-after-free via stale references
        ReleaseStaging();
        ReleaseConversion();
        // Deferred, not destroyed: a texture is routinely disposed in the same frame that drew it (a
        // consumer swaps an image and drops the old one), and the frame's command buffer already holds
        // its descriptor set. Destroying now would submit that frame against freed objects -- the GPU
        // fault behind the TianWen viewer's watchdog crashes. The context destroys these once every frame
        // that could reference them has retired (see VulkanContext.DeferredDestroy).
        // _sampler is the device's shared sampler — outlives every texture, never destroyed here.
        var device = _ctx.GraphicsDevice;
        _ctx.DeferDestroy(view: _imageView, image: _image, memory: _imageMemory, descriptorSet: DescriptorSet);
        _ctx.DeferDestroy(device.NoteImageDestroyed);
    }
}
