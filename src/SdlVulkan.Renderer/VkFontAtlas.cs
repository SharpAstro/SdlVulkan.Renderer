using System.Text;
using DIR.Lib;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace SdlVulkan.Renderer;

internal sealed unsafe class VkFontAtlas : IDisposable
{
    // Glyphs are keyed by resolved identity (A1): the numeric glyph id for OpenType fonts
    // (Name == null), or the PostScript glyph name for Type1/PFB fonts (Gid == 0). Codepoint→
    // identity is resolved once at the GetGlyph boundary via ManagedFontRasterizer.
    // ResolveGlyphIdentity, so the old (charCode, character) CID workaround collapses away.
    // Tint is the renderer's ColorGlyphTint when the glyph was asked for: a colour glyph is kept once per tint, so a palette switch
    // rasterizes it again in the new colours rather than drawing the old ones (SharpAstro/.github#33).
    private readonly record struct GlyphKey(string Font, float Size, uint Gid, string? Name, GlyphTint? Tint);

    // Sentinel Gid for whitespace (no ink; advance derives from the 'n' reference glyph). Kept off
    // gid 0 (the shared notdef/blank entry) and off any real glyph id so it never collides.
    private const uint WhitespaceGid = uint.MaxValue;

    // IsColored is the font's word for it (RgbaGlyphBitmap.IsColored): a colour glyph is drawn in its own colours, any other in the ink (tex.frag).
    internal readonly record struct GlyphInfo(float U0, float V0, float U1, float V1, int Width, int Height, float AdvanceX, int BearingX, int BearingY, bool IsColored = false);

    private readonly VulkanContext _ctx;
    // The glyph rasterizer. Normally this atlas creates and owns it, but a multi-window host injects a
    // single PROCESS-OWNED rasterizer shared by every window's atlas (and the PDF parser). That shared
    // instance must outlive any one window — a document tab can be torn out into another window, and its
    // parser keeps rasterizing through this same instance — so an injected rasterizer is NOT disposed
    // here (see _ownsRasterizer). Dispose() on this rasterizer only clears its font cache, which would
    // otherwise pull every registered embedded font out from under a tab that outlived its origin window.
    internal readonly ManagedFontRasterizer Rasterizer;
    private bool _ownsRasterizer;
    private readonly Dictionary<GlyphKey, GlyphInfo> _glyphs = new();

    /// <summary>
    /// The colours a colour glyph is drawn in from now on (<see cref="Renderer{TSurface}.ColorGlyphTint"/>, which the renderer passes on);
    /// null draws it in its own. Part of every glyph's key: while a tint is on, the glyphs this atlas holds (the colour runs, and the
    /// glyphs drawn by char code or id) are kept once more under it, the colour ones recoloured.
    /// </summary>
    internal GlyphTint? Tint { get; set; }
    private readonly HashSet<GlyphKey> _unflushedGlyphs = new();

    // The cap a grow stops at, after which a full atlas evicts. Settable for tests, which cannot afford the
    // thousands of glyphs it takes to reach 4096.
    internal const int DefaultMaxAtlasSize = 4096;
    internal int MaxAtlasSize { get; set; }

    private int _atlasWidth;
    private int _atlasHeight;
    private int _cursorX;
    private int _cursorY;
    private int _rowHeight;

    private byte[] _staging;

    private int _dirtyX0, _dirtyY0, _dirtyX1, _dirtyY1;
    private bool _needsEviction;
    // Set when a glyph did not fit and the atlas can still double; BeginFrame grows it (see RasterizeGlyph).
    private bool _needsGrow;

    // Set whenever CreateImage allocates a fresh VkImage (initial + every Grow). The image starts
    // in VK_IMAGE_LAYOUT_UNDEFINED; the first Flush must transition from there. Previously CreateImage
    // did this via ctx.ExecuteOneShot — a SECOND vkQueueSubmit to the graphics queue while the frame's
    // command buffer is already recording (CreateImage runs inside Grow → RasterizeGlyph → OnPreFlush,
    // which is after vkBeginCommandBuffer). Some drivers (Nvidia/Intel) then return
    // VK_ERROR_INITIALIZATION_FAILED from the next vkQueueSubmit, which spins the swapchain-recovery
    // loop. Deferring the transition into the frame's own command buffer (as VkSdfFontAtlas does)
    // avoids the side-submit entirely.
    private bool _needsInitialTransition;

    private VkImage _image;
    private VkDeviceMemory _imageMemory;
    private VkImageView _imageView;
    private VkSampler _sampler;
    // This atlas's OWN descriptor set. ctx.DescriptorSet is the device's one set, shared by every window's atlas
    // on a shared device, so an atlas must never write it; a grow gets a new set and defers the old one.
    private VkDescriptorSet _descriptorSet;

    // Per-frame upload ring — one slot per frame-in-flight. See VkSdfFontAtlas
    // for the rationale: the previous single-slot design needed a
    // vkDeviceWaitIdle() on every Flush (full-GPU stall); N slots indexed by
    // _ctx.CurrentFrame are naturally race-free because BeginFrame has already
    // waited on the matching per-slot fence before Flush is reached.
    private readonly VkBuffer[] _uploadBuffers = new VkBuffer[VulkanContext.MaxFramesInFlight];
    private readonly VkDeviceMemory[] _uploadMemories = new VkDeviceMemory[VulkanContext.MaxFramesInFlight];
    private readonly ulong[] _uploadBufferSizes = new ulong[VulkanContext.MaxFramesInFlight];
    // Persistently mapped pointer per slot (HostCoherent memory — legal to keep mapped
    // for the buffer's lifetime; vkFreeMemory unmaps implicitly).
    private readonly IntPtr[] _uploadMapped = new IntPtr[VulkanContext.MaxFramesInFlight];

    public VkImageView ImageView => _imageView;
    public VkSampler Sampler => _sampler;
    /// <summary>The set that binds the atlas image and sampler; changes when the atlas grows (at a frame start).</summary>
    public VkDescriptorSet DescriptorSet => _descriptorSet;

    public VkFontAtlas(VulkanContext ctx, ManagedFontRasterizer? rasterizer = null,
        int initialWidth = 512, int initialHeight = 512, int maxAtlasSize = DefaultMaxAtlasSize)
    {
        _ctx = ctx;
        MaxAtlasSize = maxAtlasSize;
        // Use the injected (process-owned, shared) rasterizer when given; otherwise create and own one.
        Rasterizer = rasterizer ?? new ManagedFontRasterizer();
        _ownsRasterizer = rasterizer is null;
        _atlasWidth = initialWidth;
        _atlasHeight = initialHeight;
        _staging = new byte[initialWidth * initialHeight * 4];
        ResetDirtyRegion();

        CreateImage(initialWidth, initialHeight);
        CreateSampler();
        _descriptorSet = ctx.AllocateDescriptorSet();
        ctx.UpdateDescriptorSet(_descriptorSet, _imageView, _sampler);
    }

    /// <summary>
    /// Call at the start of each frame, before anything is recorded that binds the atlas, to handle a
    /// deferred grow or eviction.
    /// This ensures no stale UV coordinates exist in the current frame's batch.
    /// </summary>
    public void BeginFrame()
    {
        if (_needsGrow)
        {
            Grow();
            _needsGrow = false;
        }
        if (_needsEviction)
        {
            EvictAll();
            _needsEviction = false;
        }
    }

    /// <summary>
    /// Returns the scale factor between the requested fontSize and the actual rasterized size.
    /// Callers must scale glyph metrics (Width, Height, BearingX, BearingY) by this factor.
    /// </summary>
    public static float GetGlyphScale(float requestedFontSize)
    {
        var quantized = QuantizeFontSize(requestedFontSize);
        return requestedFontSize / quantized;
    }

    /// <summary>
    /// Gets glyph info, rasterizing into the staging buffer if needed.
    /// Use <paramref name="skipUnflushed"/> in draw loops to avoid sampling stale GPU texture data.
    /// </summary>
    public GlyphInfo GetGlyph(string fontPath, float fontSize, Rune character, bool skipUnflushed = false, int charCode = -1, GlyphMapHint hint = GlyphMapHint.Auto)
    {
        fontSize = QuantizeFontSize(fontSize);
        // Resolve (character, charCode, hint) → glyph identity once, here at the draw boundary.
        var key = MakeKey(fontPath, fontSize, character, charCode, hint);
        return GetGlyphByKey(key, skipUnflushed);
    }

    /// <summary>
    /// GID-direct variant of <see cref="GetGlyph(string, float, Rune, bool, int, GlyphMapHint)"/>:
    /// fetches by a pre-resolved glyph identity (the glyph id, or the PostScript name for Type1)
    /// instead of mapping a codepoint through the font cmap. This is the shaped-text entry point —
    /// once an <c>ITextShaper</c> has substituted glyphs (ligatures, contextual forms, …) the source
    /// codepoint no longer identifies the glyph, only the substituted id does. Colour/emoji glyphs
    /// route here through the bitmap atlas the same way the codepoint path does.
    /// </summary>
    public GlyphInfo GetGlyphByGid(string fontPath, float fontSize, uint gid, string? type1Name = null, bool skipUnflushed = false)
    {
        fontSize = QuantizeFontSize(fontSize);
        var key = new GlyphKey(fontPath, fontSize, gid, type1Name, Tint);
        return GetGlyphByKey(key, skipUnflushed);
    }

    // Shared cache lookup + skipUnflushed logic behind both the codepoint path (GetGlyph) and the
    // GID-direct path (GetGlyphByGid).
    private GlyphInfo GetGlyphByKey(GlyphKey key, bool skipUnflushed)
    {
        if (_glyphs.TryGetValue(key, out var existing))
        {
            // Cache hit — safe to draw only if this glyph has been flushed to GPU
            if (skipUnflushed && _unflushedGlyphs.Contains(key))
                return existing with { Width = 0 }; // metrics preserved for advance, but skip quad
            return existing;
        }
        var result = RasterizeGlyph(key);
        if (skipUnflushed && result.Width > 0)
            return result with { Width = 0 }; // just rasterized, not flushed yet — skip quad
        return result;
    }

    // Resolve a (character, PDF charCode, cmap hint) request to the atlas identity key: the glyph
    // id for OpenType fonts, the glyph name for Type1/PFB. Whitespace shares one sentinel key (its
    // advance derives from the 'n' reference glyph in RasterizeGlyph). Size is the quantized size.
    // Only reached for colour/emoji runs — see VkRenderer.ResolveBitmapGlyph — so in practice the
    // whitespace branch is the tab/newline case, never a space between words.
    private GlyphKey MakeKey(string fontPath, float size, Rune character, int charCode, GlyphMapHint hint)
    {
        if (Rune.IsWhiteSpace(character))
            return new GlyphKey(fontPath, size, WhitespaceGid, null, Tint);
        var id = Rasterizer.ResolveGlyphIdentity(fontPath, character, charCode, hint);
        return new GlyphKey(fontPath, size, id.Gid, id.Type1Name, Tint);
    }

    /// <summary>
    /// Max rasterization size in pixels. Larger glyphs are rasterized at this size
    /// and the textured quad is scaled up by the GPU — avoids atlas overflow at high zoom.
    /// </summary>
    private const float MaxRasterSize = 128f;

    /// <summary>
    /// Snaps font sizes to coarser steps at larger sizes to reduce atlas churn during zoom.
    /// Small text (≤16pt): 1pt steps. Medium (≤48pt): 2pt steps. Large: 4pt steps.
    /// Capped at MaxRasterSize — the GPU scales the quad for anything larger.
    /// </summary>
    private static float QuantizeFontSize(float size)
    {
        if (size < 4f) return 4f;
        if (size <= 16f) return MathF.Ceiling(size);
        if (size <= 48f) return MathF.Ceiling(size / 2f) * 2f;
        if (size <= MaxRasterSize) return MathF.Ceiling(size / 4f) * 4f;
        return MaxRasterSize;
    }

    public bool IsDirty => _needsGrow || _needsEviction || (_dirtyX0 < _dirtyX1 && _dirtyY0 < _dirtyY1);

    /// <summary>The atlas image's current width, in pixels (tests: a grow happened).</summary>
    internal int AtlasWidth => _atlasWidth;

    /// <summary>GPU bytes of the atlas image: width x height x 4 (R8G8B8A8Unorm).</summary>
    internal long Bytes => (long)_atlasWidth * _atlasHeight * 4;

    /// <summary>How many times a full atlas at its cap was wiped (tests: eviction happened).</summary>
    internal int EvictionCount { get; private set; }

    public void Flush(VkCommandBuffer cmd)
    {
        if (_dirtyX0 >= _dirtyX1 || _dirtyY0 >= _dirtyY1)
            return;

        // What this queue will actually accept — see ImageTransferGranularity. (1,1,1) leaves the
        // dirty rect alone; a queue that reports (0,0,0) takes whole subresources only, so the rect
        // becomes the whole atlas. Snapped before the staging copy, so the bytes uploaded are the
        // bytes the copy claims.
        var g = _ctx.MinImageTransferGranularity;
        var rect = ImageTransferGranularity.Snap(
            new CopyRect(_dirtyX0, _dirtyY0, _dirtyX1 - _dirtyX0, _dirtyY1 - _dirtyY0),
            g.width, g.height, _atlasWidth, _atlasHeight);

        var regionX = rect.X;
        var regionY = rect.Y;
        var regionW = rect.Width;
        var regionH = rect.Height;
        var pixelCount = regionW * regionH;

        var bufferSize = (ulong)(pixelCount * 4);

        // Pick this frame's upload slot. BeginFrame has already waited on the
        // fence that guards this slot's last submit, so the GPU is done with it.
        var slot = _ctx.CurrentFrame;
        EnsureUploadBuffer(slot, bufferSize);

        // Copy the dirty region row-by-row straight into the persistently mapped upload
        // buffer — no intermediate heap array (large dirty regions would land on the LOH)
        // and no map/unmap round-trip per flush (memory is HostCoherent).
        var dst = (byte*)_uploadMapped[slot];
        fixed (byte* pStaging = _staging)
        {
            for (var row = 0; row < regionH; row++)
            {
                var srcOffset = ((regionY + row) * _atlasWidth + regionX) * 4;
                var rowBytes = regionW * 4;
                Buffer.MemoryCopy(pStaging + srcOffset, dst + row * rowBytes, rowBytes, rowBytes);
            }
        }

        // First Flush after CreateImage: the image is still in Undefined layout, so transition from
        // there (a fresh image has no prior contents to preserve). Subsequent flushes come from
        // ShaderReadOnly. This replaces the side-submit that CreateImage used to do.
        var srcLayout = _needsInitialTransition ? VkImageLayout.Undefined : VkImageLayout.ShaderReadOnlyOptimal;
        VulkanHelpers.TransitionImageLayout(_ctx.DeviceApi, cmd, _image, srcLayout, VkImageLayout.TransferDstOptimal);
        // ...and a fresh image's contents are undefined, while only the dirty region is uploaded below: clear it once,
        // so the texels around a glyph that linear filtering reaches are transparent, not the driver's leftovers.
        if (srcLayout == VkImageLayout.Undefined)
            VulkanHelpers.ClearToTransparent(_ctx.DeviceApi, cmd, _image);
        _needsInitialTransition = false;

        VkBufferImageCopy region = new()
        {
            bufferOffset = 0,
            bufferRowLength = 0,
            bufferImageHeight = 0,
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageOffset = new VkOffset3D(regionX, regionY, 0),
            imageExtent = new VkExtent3D((uint)regionW, (uint)regionH, 1)
        };
        _ctx.DeviceApi.vkCmdCopyBufferToImage(cmd, _uploadBuffers[slot], _image, VkImageLayout.TransferDstOptimal, 1, &region);

        VulkanHelpers.TransitionImageLayout(_ctx.DeviceApi, cmd, _image, VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal);

        // Provisional until the frame carrying the copy reaches the queue (VulkanContext.OnFrameDropped):
        // a dropped frame took the upload with it, so the region goes back in line, and so does the
        // initial transition if this was the image's first flush (it is still Undefined on the GPU).
        var consumedInitialTransition = srcLayout == VkImageLayout.Undefined;
        _ctx.OnFrameDropped(cmd, () => RequeueFlush(regionX, regionY, regionW, regionH, consumedInitialTransition));

        ResetDirtyRegion();
        _unflushedGlyphs.Clear();
    }

    /// <summary>Puts a flushed region back in the dirty rect, because the frame that carried its upload
    /// never reached the queue. The staging copy is still the truth, so uploading it again is exact.
    /// Clamped, and harmless on a disposed atlas: it only moves the rect.</summary>
    private void RequeueFlush(int x, int y, int w, int h, bool neededInitialTransition)
    {
        _dirtyX0 = Math.Min(_dirtyX0, x);
        _dirtyY0 = Math.Min(_dirtyY0, y);
        _dirtyX1 = Math.Min(Math.Max(_dirtyX1, x + w), _atlasWidth);
        _dirtyY1 = Math.Min(Math.Max(_dirtyY1, y + h), _atlasHeight);
        if (neededInitialTransition) _needsInitialTransition = true;
    }

    /// <summary>Stops this atlas owning its rasterizer, so disposing it leaves the rasterizer (and the fonts registered
    /// on it) alive for a rebuilt atlas. Returns whether the atlas owned it, i.e. whether the caller now must dispose it.</summary>
    internal bool DetachRasterizer()
    {
        var owned = _ownsRasterizer;
        _ownsRasterizer = false;
        return owned;
    }

    public void Dispose()
    {
        // Only dispose the rasterizer if this atlas created it. An injected shared rasterizer is owned
        // by the host (it outlives this window — see the Rasterizer field comment).
        if (_ownsRasterizer)
            Rasterizer.Dispose();

        var api = _ctx.DeviceApi;

        for (var i = 0; i < VulkanContext.MaxFramesInFlight; i++)
        {
            if (_uploadBuffers[i] != VkBuffer.Null)
            {
                api.vkDestroyBuffer(_uploadBuffers[i]);
                api.vkFreeMemory(_uploadMemories[i]);
            }
        }

        api.vkDestroySampler(_sampler);
        api.vkDestroyImageView(_imageView);
        api.vkDestroyImage(_image);
        api.vkFreeMemory(_imageMemory);
        _ctx.FreeDescriptorSet(_descriptorSet);
    }

    private GlyphInfo RasterizeGlyph(GlyphKey key)
    {
        if (key.Gid == WhitespaceGid)
        {
            var refGlyph = GetGlyph(key.Font, key.Size, new Rune('n'));
            var info = new GlyphInfo(0, 0, 0, 0, 0, 0, refGlyph.AdvanceX, 0, 0);
            _glyphs[key] = info;
            return info;
        }

        // Rasterize by the resolved identity in the key: Type1 by glyph name, otherwise by GID.
        // (RasterizeGlyphByGid tries the color path first, so COLR/CBDT glyphs still resolve here.)
        var bitmap = key.Name is not null
            ? Rasterizer.RasterizeGlyphByType1Name(key.Font, key.Size, key.Name)
            : Rasterizer.RasterizeGlyphByGid(key.Font, key.Size, key.Gid);
        // A colour glyph in the tint's colours; any other glyph is left as it is (GlyphTint.Apply).
        if (key.Tint is { } tint)
            bitmap = tint.Apply(bitmap);
        var glyphWidth = bitmap.Width;
        var glyphHeight = bitmap.Height;

        if (glyphWidth == 0 || glyphHeight == 0)
        {
            // No ink to pack, but the glyph can still move the pen — a space is the whole point of
            // the case. Record it as a blank entry CARRYING ITS ADVANCE, both so text lays out with
            // the right gaps and so the lookup hits instead of re-rasterizing on every draw.
            var blank = new GlyphInfo(0, 0, 0, 0, 0, 0, bitmap.AdvanceX, 0, 0);
            _glyphs[key] = blank;
            return blank;
        }

        if (_cursorX + glyphWidth > _atlasWidth)
        {
            _cursorX = 0;
            _cursorY += _rowHeight + 1;
            _rowHeight = 0;
        }

        if (_cursorY + glyphHeight > _atlasHeight)
        {
            // Full. A miss reaches here from the draw calls, mid-recording, and a glyph drawn earlier in
            // this frame has already bound the current image and set, so a draw-path call must not
            // replace them (tianwen#621; on the Adreno and on Windows' ICDs the frame's submit fails).
            // It only records the need: the grow (or the eviction below) runs at the next BeginFrame,
            // where Grow allocates a new image and set and defers the old ones. The glyph is not cached,
            // so the next frame rasterizes it into the grown atlas; this frame it only moves the pen.
            if (_atlasWidth < MaxAtlasSize || _atlasHeight < MaxAtlasSize)
            {
                _needsGrow = true;
            }
            else
            {
                // Defer eviction to next frame start to avoid stale UVs in current batch
                _needsEviction = true;
            }
            return new GlyphInfo(0, 0, 0, 0, 0, 0, bitmap.AdvanceX, 0, 0);
        }

        // Blit glyph RGBA into staging buffer, premultiplied: a sample between two texels is their mean, and the empty ones beside a glyph are black.
        for (var row = 0; row < glyphHeight; row++)
        {
            var srcOffset = row * glyphWidth * 4;
            var dstOffset = ((_cursorY + row) * _atlasWidth + _cursorX) * 4;
            Premultiply(bitmap.Rgba.AsSpan(srcOffset, glyphWidth * 4), _staging.AsSpan(dstOffset, glyphWidth * 4));
        }

        _dirtyX0 = Math.Min(_dirtyX0, _cursorX);
        _dirtyY0 = Math.Min(_dirtyY0, _cursorY);
        _dirtyX1 = Math.Max(_dirtyX1, _cursorX + glyphWidth);
        _dirtyY1 = Math.Max(_dirtyY1, _cursorY + glyphHeight);

        var glyphInfo = new GlyphInfo(
            U0: _cursorX / (float)_atlasWidth,
            V0: _cursorY / (float)_atlasHeight,
            U1: (_cursorX + glyphWidth) / (float)_atlasWidth,
            V1: (_cursorY + glyphHeight) / (float)_atlasHeight,
            Width: glyphWidth,
            Height: glyphHeight,
            AdvanceX: bitmap.AdvanceX,
            BearingX: bitmap.BearingX,
            BearingY: bitmap.BearingY,
            IsColored: bitmap.IsColored);

        _glyphs[key] = glyphInfo;
        _unflushedGlyphs.Add(key);
        _cursorX += glyphWidth + 1;
        _rowHeight = Math.Max(_rowHeight, glyphHeight);
        return glyphInfo;
    }

    private static void Premultiply(ReadOnlySpan<byte> straight, Span<byte> premultiplied)
    {
        for (var i = 0; i + 3 < straight.Length; i += 4)
        {
            var alpha = straight[i + 3];
            for (var channel = 0; channel < 3; channel++)
            {
                premultiplied[i + channel] = (byte)(((straight[i + channel] * alpha) + 127) / 255);
            }

            premultiplied[i + 3] = alpha;
        }
    }

    private void Grow()
    {
        var oldWidth = _atlasWidth;
        var oldHeight = _atlasHeight;

        _atlasWidth = Math.Min(_atlasWidth * 2, MaxAtlasSize);
        _atlasHeight = Math.Min(_atlasHeight * 2, MaxAtlasSize);

        var newStaging = new byte[_atlasWidth * _atlasHeight * 4];
        // Copy old rows into the wider buffer
        for (var row = 0; row < oldHeight; row++)
        {
            var srcOffset = row * oldWidth * 4;
            var dstOffset = row * _atlasWidth * 4;
            Buffer.BlockCopy(_staging, srcOffset, newStaging, dstOffset, oldWidth * 4);
        }
        _staging = newStaging;

        var scaleX = (float)oldWidth / _atlasWidth;
        var scaleY = (float)oldHeight / _atlasHeight;
        var keys = new GlyphKey[_glyphs.Count];
        _glyphs.Keys.CopyTo(keys, 0);
        foreach (var key in keys)
        {
            var g = _glyphs[key];
            _glyphs[key] = g with { U0 = g.U0 * scaleX, V0 = g.V0 * scaleY, U1 = g.U1 * scaleX, V1 = g.V1 * scaleY };
        }

        // The old image, view, memory and set may be bound by a frame still in flight (or by one recorded
        // and not yet submitted), so they go through DeferDestroy rather than a wait: it retires them once
        // every such frame has. The new image gets its own set, so no set a command buffer holds is rewritten.
        var oldView = _imageView;
        var oldImage = _image;
        var oldMemory = _imageMemory;
        var oldSet = _descriptorSet;
        CreateImage(_atlasWidth, _atlasHeight);
        _descriptorSet = _ctx.AllocateDescriptorSet();
        _ctx.UpdateDescriptorSet(_descriptorSet, _imageView, _sampler);
        _ctx.DeferDestroy(oldView, oldImage, oldMemory, descriptorSet: oldSet);

        _dirtyX0 = 0; _dirtyY0 = 0;
        _dirtyX1 = _atlasWidth; _dirtyY1 = _atlasHeight;
    }

    private void EvictAll()
    {
        EvictionCount++;
        _glyphs.Clear();
        _cursorX = 0; _cursorY = 0; _rowHeight = 0;
        _staging = new byte[_atlasWidth * _atlasHeight * 4];
        _dirtyX0 = 0; _dirtyY0 = 0;
        _dirtyX1 = _atlasWidth; _dirtyY1 = _atlasHeight;
    }

    private void CreateImage(int width, int height)
    {
        var api = _ctx.DeviceApi;

        VkImageCreateInfo imageCI = new()
        {
            imageType = VkImageType.Image2D,
            format = VkFormat.R8G8B8A8Unorm,
            extent = new VkExtent3D((uint)width, (uint)height, 1),
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.TransferDst | VkImageUsageFlags.Sampled,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined
        };
        api.vkCreateImage(&imageCI, null, out _image).CheckResult();

        api.vkGetImageMemoryRequirements(_image, out var memReqs);
        VkMemoryAllocateInfo allocInfo = new()
        {
            allocationSize = memReqs.size,
            memoryTypeIndex = _ctx.FindMemoryType(memReqs.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal)
        };
        api.vkAllocateMemory(&allocInfo, null, out _imageMemory).CheckResult();
        api.vkBindImageMemory(_image, _imageMemory, 0);

        // Defer the Undefined→ShaderReadOnly transition into the next Flush (the frame's own command
        // buffer) instead of side-submitting here — see _needsInitialTransition above.
        _needsInitialTransition = true;

        var viewCI = new VkImageViewCreateInfo(
            _image, VkImageViewType.Image2D, VkFormat.R8G8B8A8Unorm,
            VkComponentMapping.Rgba,
            new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1));
        api.vkCreateImageView(&viewCI, null, out _imageView).CheckResult();
    }

    private void CreateSampler()
    {
        VkSamplerCreateInfo samplerCI = new()
        {
            magFilter = VkFilter.Linear,
            minFilter = VkFilter.Linear,
            addressModeU = VkSamplerAddressMode.ClampToEdge,
            addressModeV = VkSamplerAddressMode.ClampToEdge,
            addressModeW = VkSamplerAddressMode.ClampToEdge,
            mipmapMode = VkSamplerMipmapMode.Linear,
            maxLod = 1.0f
        };
        _ctx.DeviceApi.vkCreateSampler(&samplerCI, null, out _sampler).CheckResult();
    }

    private void EnsureUploadBuffer(int slot, ulong size)
    {
        if (_uploadBuffers[slot] != VkBuffer.Null && _uploadBufferSizes[slot] >= size)
            return;

        var api = _ctx.DeviceApi;

        if (_uploadBuffers[slot] != VkBuffer.Null)
        {
            // The slot grows only when the dirty region is larger than the previous peak for this slot.
            // The old buffer is retired through DeferDestroy like every other object an atlas replaces,
            // rather than relying on the slot's fence having been waited.
            _ctx.DeferDestroy(memory: _uploadMemories[slot], buffer: _uploadBuffers[slot]);
        }

        VkBufferCreateInfo bufCI = new()
        {
            size = size,
            usage = VkBufferUsageFlags.TransferSrc,
            sharingMode = VkSharingMode.Exclusive
        };
        api.vkCreateBuffer(&bufCI, null, out _uploadBuffers[slot]).CheckResult();

        api.vkGetBufferMemoryRequirements(_uploadBuffers[slot], out var memReqs);
        VkMemoryAllocateInfo allocInfo = new()
        {
            allocationSize = memReqs.size,
            memoryTypeIndex = _ctx.FindMemoryType(memReqs.memoryTypeBits,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent)
        };
        api.vkAllocateMemory(&allocInfo, null, out _uploadMemories[slot]).CheckResult();
        api.vkBindBufferMemory(_uploadBuffers[slot], _uploadMemories[slot], 0);
        _uploadBufferSizes[slot] = size;

        // Map once for the buffer's lifetime; Flush writes through this pointer every
        // flush instead of paying a vkMapMemory/vkUnmapMemory round-trip each time.
        void* mapped;
        api.vkMapMemory(_uploadMemories[slot], 0, size, 0, &mapped).CheckResult();
        _uploadMapped[slot] = (IntPtr)mapped;
    }

    private void ResetDirtyRegion()
    {
        _dirtyX0 = _atlasWidth; _dirtyY0 = _atlasHeight;
        _dirtyX1 = 0; _dirtyY1 = 0;
    }
}
