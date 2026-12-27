using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using DIR.Lib;
using Vortice.Vulkan;

namespace SdlVulkan.Renderer;

public sealed unsafe class VkRenderer : Renderer<VulkanContext>
{
    // The set the next bind draws with. A pipeline must match the pass it is drawn in in its sample count
    // AND its shape (a pass with a depth attachment or without, see VulkanDevice.CreateCompatibleRenderPass),
    // so there is a set per pass the renderer draws in: the main pass at the device's own sample count, or
    // inside a main pass the consumer asked to run single-sampled (SingleSampleMainPass) at one, each on the
    // depth shape or the depth-less one. Every target (window, offscreen, cached layer, thumbnail capture)
    // starts on the depth-less shape and moves to the depth one when a mesh asks for it, each on its own, so
    // the pass being recorded says which set it draws with (BeginMainPassPipelines, BeginCachedLayer,
    // BeginThumbnailCapture).
    private VkPipelineSet? _pipelines;
    private readonly PipelineSlot _mainPipelines = new();
    private readonly PipelineSlot _mainPipelinesNoDepth = new();
    private readonly PipelineSlot _singleSamplePipelines = new();
    private readonly PipelineSlot _singleSamplePipelinesNoDepth = new();
    // Whether the main pass being recorded is on the depth shape; set as it begins, since a target's shape
    // can change between frames.
    private bool _mainPassHasDepth;
    // The set that was current when a cached layer or a thumbnail capture opened: those passes have a shape
    // of their own, whatever the main pass is, so they draw with the set matching it and hand this one back.
    private VkPipelineSet? _savedLayerPipelines;
    private VkPipelineSet? _savedThumbnailPipelines;

    // One set of the four, with the build that may be producing it. A set other than the first one wanted
    // is built off the render thread: a pipeline set is 70 to 100 ms of driver compile without a pipeline cache
    // (Adreno X1-85), about 10 ms from a saved one (VulkanDevice.PipelineCache), which a window's creation should
    // not pay for a feature its first frames rarely use. vkCreateGraphicsPipelines needs no external
    // synchronisation: the device's cache is created without VK_PIPELINE_CACHE_CREATE_EXTERNALLY_SYNCHRONIZED_BIT,
    // so the driver synchronises it and two sets may be built at once. Until a
    // single-sample set is in, a frame that asks for a single-sample main pass gets the multisampled one,
    // which is correct, merely slower; a main set a pass needs is waited for (Require), since a pass cannot
    // be recorded without one.
    private sealed class PipelineSlot
    {
        private VkPipelineSet? _set;
        private Task<VkPipelineSet>? _build;

        public bool Started => _set is not null || _build is not null;
        public bool Ready => _set is not null || _build is { IsCompletedSuccessfully: true };

        public void Start(Func<VkPipelineSet> create)
        {
            if (!Started) _build = Task.Run(create);
        }

        // The set if it is in; takes in a finished build, and reports a failed one to onFailed once.
        public VkPipelineSet? Poll(Action<string?> onFailed)
        {
            if (_set is null && _build is { IsCompleted: true } built)
            {
                if (built.IsCompletedSuccessfully) _set = built.Result;
                else onFailed(built.Exception?.GetBaseException().Message);
                _build = null;
            }
            return _set;
        }

        // The set, from a running build (waited for) or built here when none was started.
        public VkPipelineSet Require(Func<VkPipelineSet> create)
        {
            if (_set is null)
            {
                _set = _build is { } build ? build.GetAwaiter().GetResult() : create();
                _build = null;
            }
            return _set;
        }

        // A build still running would create pipelines on a device about to go, so it is waited out first.
        // It is CPU work on a pool thread with a bounded end (one pipeline set), not I/O.
        public void Dispose(Action<string?> onFailed)
        {
            if (_set is null && _build is { } build)
            {
                ((IAsyncResult)build).AsyncWaitHandle.WaitOne();
                Poll(onFailed);
            }
            _set?.Dispose();
            _set = null;
            _build = null;
        }
    }

    private PipelineSlot MainSlot(bool depth) => depth ? _mainPipelines : _mainPipelinesNoDepth;
    private PipelineSlot SingleSlot(bool depth) => depth ? _singleSamplePipelines : _singleSamplePipelinesNoDepth;

    private VkPipelineSet CreateMainPipelines(bool depth)
        => VkPipelineSet.Create(Surface, depth ? Surface.RenderPass : Surface.RenderPassNoDepth,
            Surface.MsaaSamples, depth);

    private VkPipelineSet CreateSingleSamplePipelines(bool depth)
        => VkPipelineSet.Create(Surface,
            depth ? Surface.SingleSampleRenderPass : Surface.SingleSampleRenderPassNoDepth,
            VkSampleCountFlags.Count1, depth);

    // The main pass's set on a shape, waiting for it or building it here if it is not in.
    private VkPipelineSet MainPipelinesFor(bool depth)
        => MainSlot(depth).Require(() => CreateMainPipelines(depth));

    private void StartSingleSamplePipelines(bool depth)
    {
        if (Surface.SingleSampleMainPassAvailable)
            SingleSlot(depth).Start(() => CreateSingleSamplePipelines(depth));
    }

    private static void LogSingleSampleFailed(string? message)
        => SdlVulkanLog.Logger.SingleSamplePipelinesFailed(message);
    private VkFontAtlas? _fontAtlas;
    private VkSdfFontAtlas? _sdfFontAtlas;
    // Optional large-text tier: a second SDF atlas at a bigger raster (e.g. 128px). BeginSdfGlyphBatch
    // routes a batch here once its on-screen fontSize exceeds the small tier's raster, so display-size
    // glyphs stop magnifying a 64px field. null = single-tier (unchanged behaviour).
    private VkSdfFontAtlas? _sdfFontAtlasLarge;
    private VkSlugGlyphStore? _slugGlyphStore;
    // What a rebuild after Trim needs (see Trim).
    private readonly SdfGlyphDiskCache? _atlasDiskCache;
    private readonly int _atlasSdfInitialDim;
    private readonly SdfLargeTierOptions? _atlasLargeTier;
    private bool _trimmed;
    private bool _rendererDisposed;
    // The rasterizer is kept across a trim (it holds the fonts and encodings registered on it); while trimmed it is
    // held here. _heldRasterizerOwned: the renderer's own atlas made it, so renderer Dispose must dispose it.
    private ManagedFontRasterizer? _heldRasterizer;
    private bool _heldRasterizerOwned;
    // Bumped by every Trim; see TrimEpoch.
    private int _trimEpoch;
    // The SDF atlas the CURRENT batch draws from (small or large tier); set in BeginSdfGlyphBatch and
    // used by every batched-glyph op + the flush for that batch.
    private VkSdfFontAtlas? _activeSdfAtlas;
    // Tier-select threshold in device px (see ctor). Meaningful only when _sdfFontAtlasLarge exists.
    private readonly float _sdfLargeTierMinPx;
    private uint _width;
    private uint _height;
    private VkCommandBuffer _currentCmd;

    // Saved swapchain projection dims while a thumbnail capture redirects _width/_height (below).
    private uint _savedWidth;
    private uint _savedHeight;
    private bool _inThumbnailCapture;

    // Push constant data: mat4 (16 floats) + vec4 color (4 floats) + one float (the ellipse pipeline's
    // strokeWidth in pixels, the SDF text's edge, a bitmap glyph's isColored, unread by every other pipeline) = 84 bytes
    private readonly float[] _pushConstants = new float[21];

    // Content→device transform folded into the projection (see UpdateProjection). Identity by default,
    // so the projection is byte-identical to the plain screen-space ortho until a consumer sets it.
    private ContentTransform _contentTransform = ContentTransform.Identity;

    // Glyph batching state — accumulates contiguous glyph quads for a single draw call.
    // A batch is either bitmap (TexturedPipeline + RGBA atlas) or SDF (SdfPipeline +
    // R8 SDF atlas). BeginGlyphBatch opens a bitmap batch; BeginSdfGlyphBatch opens
    // an SDF batch. EndGlyphBatch dispatches to the correct pipeline based on _glyphBatchIsSdf.
    private uint _glyphBatchStartOffset = uint.MaxValue;
    private int _glyphBatchVertexCount;
    private bool _glyphBatchActive;
    private bool _glyphBatchIsSdf;
    // Whether the bitmap glyphs of the run so far are colour glyphs: one draw is of one kind.
    private bool _glyphBatchIsColored;
    // A Slug batch (BeginSlugGlyphBatch): glyph quads of the Slug store, one draw at EndGlyphBatch.
    private bool _glyphBatchIsSlug;
    // Its vertices (SlugFloatsPerVertex floats each), reused across frames.
    private readonly List<float> _slugVertices = new(SlugFloatsPerVertex * 6 * 256);
    // SDF batches share a single fontSize (drives edge-softness push constant).
    private float _glyphBatchFontSize;
    // SDF glyphs are accumulated per atlas page (the atlas may span several page textures, each
    // with its own descriptor set). At EndGlyphBatch each non-empty page is one bind+draw. Lists
    // are reused across frames (Clear, not realloc). Index = atlas page index.
    private readonly List<List<float>> _sdfPageVertices = new();
    // Companion buckets for the tiered fallback: when a large-tier glyph isn't rasterized yet, its
    // small-tier (64px) placeholder is accumulated here and flushed in a second pass with the small
    // atlas's descriptor sets + AA band, so nothing disappears on a zoom-in — it upgrades to the sharp
    // glyph a frame later. Empty in single-tier batches.
    private readonly List<List<float>> _sdfFallbackPageVertices = new();

    // Reused per-line shaping buffer (cleared + refilled by ITextShaper.Shape each call). DrawText
    // runs every frame for every UI label, so this stays allocation-free after warmup — a foreach
    // over List<ShapedGlyph> uses the struct enumerator (no alloc). Not reentrant: DrawText fully
    // consumes it per line before reshaping, and never calls MeasureText mid-iteration.
    private readonly List<ShapedGlyph> _shapedLine = new();
    // How far each glyph of _shapedLine moves the pen, scaled: DrawText measures the line, then draws it by the same
    // numbers, so a glyph whose pixels are still to come keeps its place. Reused like the line.
    private readonly List<float> _lineAdvances = new();

    // MeasureText's results, by font and size and then by text. A measurement runs the whole shaper
    // (GSUB, GPOS, bidi itemization) and resolves every glyph, and UI chrome measures the same strings on
    // every frame it paints: a sidebar fitting its page labels, a tab strip fitting its titles, both
    // re-measuring as they trim a label to an ellipsis. On a 219-page document that was two thirds of the
    // CPU of a frame that drew nothing new. A width depends on the text, font, size and shaper, so the
    // cache is dropped when the shaper is replaced, and it is bounded by clearing past
    // MeasureCacheLimit entries rather than by LRU: chrome is a small working set, and a clear costs one
    // frame of measuring. Not thread-safe, like the rest of the frame API.
    private readonly Dictionary<(string Font, float Size), Dictionary<string, (float Width, float Height)>> _measureCache = new();
    private ITextShaper? _measureCacheShaper;
    private int _measureCacheCount;
    private const int MeasureCacheLimit = 4096;

    // sdfInitialAtlasDim: square size of each SDF atlas PAGE (0 = the atlas default, 2048²). The
    // atlas never reallocates — when a page fills it appends a new page — so this is the page
    // granularity, not a glyph cap. A glyph-heavy consumer can raise it (must be a power of two)
    // to pack more glyphs per page = fewer pages / fewer per-page draw calls.
    // rasterizer: an optional PROCESS-OWNED glyph rasterizer shared across windows. A multi-window host
    // passes one so every window's atlas — and the PDF parser — rasterize through the same instance,
    // which lets a document tab tear out into another window without losing its embedded-font
    // registrations when the origin window closes. When null, this renderer's atlas creates and owns its
    // own rasterizer (the single-window / standalone case), unchanged.
    public VkRenderer(VulkanContext ctx, uint width, uint height, SdfGlyphDiskCache? sdfDiskCache = null,
        int sdfInitialAtlasDim = 0, ManagedFontRasterizer? rasterizer = null,
        SdfLargeTierOptions? sdfLargeTier = null) : base(ctx)
    {
        // A window context has built its swapchain already, at the extent its surface chose, which
        // need not be the size passed here; an offscreen one has none, and the size passed stands.
        (_width, _height) = SizeAfterSwapchainBuild(ctx.SwapchainWidth, ctx.SwapchainHeight, width, height);
        // The sets for the shape the first frame will have: every target, a window or an offscreen one, starts
        // without depth and pays for no mesh pipeline, unless depth was asked for up front (CreateOffscreen's
        // meshDepth, RequireMeshDepth). The other shape is built when something needs it.
        var depth = ctx.MainPassWillHaveDepth;
        _mainPassHasDepth = depth;
        _pipelines = MainPipelinesFor(depth);
        StartSingleSamplePipelines(depth);
        // Kept so Trim can build the atlases again with the arguments the renderer was made with.
        _atlasDiskCache = sdfDiskCache;
        _atlasSdfInitialDim = sdfInitialAtlasDim;
        _atlasLargeTier = sdfLargeTier;
        RasterizeGlyphsInBackground = !ctx.IsOffscreen;
        _fontAtlas = new VkFontAtlas(ctx, rasterizer);
        _sdfFontAtlas = sdfInitialAtlasDim > 0
            ? new VkSdfFontAtlas(ctx, _fontAtlas.Rasterizer, sdfDiskCache, sdfInitialAtlasDim, sdfInitialAtlasDim)
            : new VkSdfFontAtlas(ctx, _fontAtlas.Rasterizer, sdfDiskCache);
        // Optional big-text tier (host passes SdfLargeTierOptions). Hard-capped + saturation-
        // refusing: a dense-CJK doc's glyph vocabulary at 128px can exceed ANY cap several-fold
        // (measured: 2,285 identities ≈ 47 pages vs 16), so past the cap the tier refuses inserts
        // and those glyphs draw from the base atlas via the fallback pass — bounded GPU cost, and
        // never the evict-all wipe+refill thrash that hammers the driver's allocation path.
        if (sdfLargeTier is { RasterSize: > 0f } lt)
        {
            _sdfFontAtlasLarge = new VkSdfFontAtlas(ctx, _fontAtlas.Rasterizer, lt.DiskCache,
                rasterSize: lt.RasterSize,
                maxPages: lt.MaxPages,
                refuseWhenSaturated: true);
            // Tier-select threshold (device px). 0 → the base raster (anything that would magnify
            // the base field); hosts pass a higher value to keep body-text-at-zoom out of the tier.
            _sdfLargeTierMinPx = lt.MinOnScreenPx > 0f ? lt.MinOnScreenPx : _sdfFontAtlas!.RasterSize;
        }
        else
        {
            _sdfLargeTierMinPx = _sdfFontAtlas!.RasterSize;
        }
        UpdateProjection();
    }

    public override uint Width => _width;
    public override uint Height => _height;

    /// <summary>The pipelines the current pass draws with (see <see cref="SingleSampleMainPass"/>).</summary>
    public VkPipelineSet? Pipelines => _pipelines;

    /// <summary>
    /// Run each frame's main pass at one sample on a device that multisamples, from the next pass begun.
    /// Read when <see cref="BeginFrame"/> or <see cref="BeginOffscreenFrame"/> opens the main pass, so a
    /// consumer can decide it per frame, as late as its <see cref="OnPreRenderPass"/> hook, once it knows
    /// what the frame will draw. A cached-layer or thumbnail pass recorded in that hook stays multisampled.
    /// <para>For a frame that draws only what antialiases itself: text, rounded boxes, ellipses, textured
    /// quads (a blit of an antialiased layer), axis-aligned rectangles and <see cref="DrawLine"/>. Those
    /// come out the same at one sample as at the device's count, and skip multisampling the whole window,
    /// which on a tiling GPU is most of an idle frame's cost (3.09 against 2.22 ms of GPU in one viewer).
    /// Geometry that takes its edges from MSAA (<see cref="DrawTriangles"/>, persistent fills and strokes,
    /// meshes) is aliased in such a frame. No effect on a single-sampled device; see
    /// <see cref="VulkanContext.LastFrameSingleSampled"/> for what a frame actually did.</para>
    /// </summary>
    public bool SingleSampleMainPass { get; set; }

    /// <summary>
    /// Whether <see cref="SingleSampleMainPass"/> can take effect: the device multisamples, and the
    /// single-sample pipelines for the target's pass, built off the render thread from construction, are
    /// in. Until then a frame that asks for it runs multisampled.
    /// </summary>
    public bool SingleSampleMainPassReady => SingleSlot(Surface.MainPassWillHaveDepth).Ready;

    // The main pass's sample count, as asked for and available, on the shape the target has; the set to
    // draw it with follows.
    private bool BeginMainPassPipelines(bool depth)
    {
        _mainPassHasDepth = depth;
        var slot = SingleSlot(depth);
        if (SingleSampleMainPass) StartSingleSamplePipelines(depth);
        var singleSet = slot.Poll(LogSingleSampleFailed);
        var single = SingleSampleMainPass && singleSet is not null;
        _pipelines = single ? singleSet : MainPipelinesFor(depth);
        return single;
    }

    // What a pass is on when no main pass is open: the set of the shape the target has.
    private void RestPipelines() => _pipelines = MainSlot(Surface.MainPassHasDepth).Poll(LogSingleSampleFailed) ?? _pipelines;

    /// <summary>
    /// Whether the pass being recorded has a depth attachment, which each target takes only once asked (see
    /// <see cref="RequireMeshDepth"/>): it can host a mesh region, and it is render-pass compatible with
    /// pipelines built against <see cref="VulkanContext.RenderPass"/> (true) or
    /// <see cref="VulkanContext.RenderPassNoDepth"/> (false), never the other. A side-car pipeline binds the one
    /// that matches, and so is created against both unless it only ever draws where it knows the answer.
    /// </summary>
    public bool CurrentPassHasDepth => _inCachedLayer ? Surface.CachedLayerPassHasDepth
        : _inThumbnailCapture ? Surface.ThumbnailPassHasDepth
        : _mainPassHasDepth;

    private bool PassHasDepth => CurrentPassHasDepth;

    // The target the pass being recorded draws into, for the request a refused mesh region makes.
    private MeshDepthTargets PassTarget => _inCachedLayer ? MeshDepthTargets.CachedLayer
        : _inThumbnailCapture ? MeshDepthTargets.Thumbnail
        : MeshDepthTargets.Main;

    // Set by a BeginMeshRegion refused for want of depth, taken by the event loop (TakeMeshDepthRedraw).
    private bool _meshDepthRefused;

    /// <summary>
    /// Asks for the given targets (the main pass by default) to carry depth from the next frame, so
    /// <see cref="BeginMeshRegion"/> draws in them, and has the depth pipelines ready by then (built off the
    /// render thread). Every target starts without depth (see <see cref="VulkanContext.RequireMeshDepth"/>);
    /// a consumer that knows it will draw a mesh, and where, calls this before the first frame so that frame
    /// draws it. A frame that reaches <see cref="BeginMeshRegion"/> without it makes the same request itself,
    /// for the target it is in, and loses only that frame's mesh.
    /// </summary>
    public void RequireMeshDepth(MeshDepthTargets targets = MeshDepthTargets.Main)
    {
        Surface.RequireMeshDepth(targets);
        // The cached layer and the thumbnail capture draw with the main set of the depth shape too.
        MainSlot(true).Start(() => CreateMainPipelines(true));
        if ((targets & MeshDepthTargets.Main) != 0) StartSingleSamplePipelines(true);
    }

    /// <summary>
    /// True once after a <see cref="BeginMeshRegion"/> was refused for want of a depth image: the target now
    /// has one coming, but the frame that was refused drew without its mesh, so another is due. The event
    /// loop asks after each frame and redraws; a consumer driving frames itself does the same. What a cached
    /// layer or thumbnail capture was refused stays missing until the consumer renders it again, which is why
    /// a consumer that draws meshes into one asks up front (<see cref="RequireMeshDepth"/>).
    /// </summary>
    public bool TakeMeshDepthRedraw()
    {
        var refused = _meshDepthRefused;
        _meshDepthRefused = false;
        return refused;
    }
    internal VkFontAtlas? FontAtlas => _fontAtlas;

    /// <inheritdoc />
    /// <remarks>
    /// This renderer keeps its colour glyphs in its bitmap atlas, which hears of a change at once and keeps a glyph once per tint: a palette
    /// switch draws the next frame's emoji in the new colours, and switching back finds the old ones still there.
    /// Setting the tint only changes which atlas entries are drawn and marks nothing for repaint, so a host redraws
    /// whatever holds colour glyphs (a cached layer, a thumbnail) itself after a change.
    /// </remarks>
    public override GlyphTint? ColorGlyphTint
    {
        get => base.ColorGlyphTint;
        set
        {
            base.ColorGlyphTint = value;
            if (_fontAtlas is { } atlas)
                atlas.Tint = value;
        }
    }

    /// <summary>
    /// The Slug glyph store (one storage buffer of encoded glyphs, see <see cref="VkSlugGlyphStore"/>), created on
    /// first use so a renderer that never draws Slug text pays for no buffer and no threads. Render thread only.
    /// It uploads inside each frame's <c>BeginFrame</c>, from the frame after it is created.
    /// </summary>
    internal VkSlugGlyphStore SlugGlyphStore =>
        _slugGlyphStore ??= new VkSlugGlyphStore(Surface, _fontAtlas!.Rasterizer, SlugInitialCapacityWords);

    /// <summary>Starting size, in words, of the Slug store made on first use. A test sets it small to make the store grow;
    /// it has no effect once the store exists.</summary>
    internal int SlugInitialCapacityWords { get; set; } = VkSlugGlyphStore.DefaultInitialCapacityWords;

    /// <summary>
    /// True while the Slug store has a glyph asked for that is not in its buffer yet (still encoding, or waiting for
    /// its upload frame), so the caller that skipped that glyph asks for another frame, like for
    /// <see cref="FontAtlasDirty"/> (which includes this).
    /// </summary>
    internal bool SlugGlyphsPending => _slugGlyphStore?.HasPending == true;
    public ManagedFontRasterizer? GlyphRasterizer => _fontAtlas?.Rasterizer ?? _heldRasterizer;
    public bool FontAtlasDirty => _fontAtlas?.IsDirty == true || _sdfFontAtlas?.IsDirty == true
        || _sdfFontAtlasLarge?.IsDirty == true || _slugGlyphStore?.HasPending == true;

    public VulkanContext Context => Surface;

    /// <summary>
    /// The active command buffer for the current frame. Only valid between BeginFrame and EndFrame.
    /// Allows side-car pipelines to record custom draw commands within the same render pass.
    /// </summary>
    public VkCommandBuffer CurrentCommandBuffer
    {
        get
        {
            // A side-car may bind its own pipeline into this command buffer — the renderer's
            // redundant-bind cache can no longer assume its pipeline is still bound.
            _lastBoundPipeline = VkPipeline.Null;
            return _currentCmd;
        }
    }

    // Last pipeline bound into the current command buffer. vkCmdBindPipeline is a real
    // state-change token on the GPU command processor (a tile flush on mobile GPUs), and
    // page-content rendering binds the same Flat/Stroke pipeline hundreds of times in a row.
    // Push constants are always (re-)pushed by every draw — only the bind is deduplicated.
    private VkPipeline _lastBoundPipeline;

    private void BindPipeline(VkPipeline pipeline)
    {
        if (pipeline == _lastBoundPipeline) return;
        Surface.DeviceApi.vkCmdBindPipeline(_currentCmd, VkPipelineBindPoint.Graphics, pipeline);
        _lastBoundPipeline = pipeline;
    }

    // --- Shaped-glyph atlas resolution -------------------------------------------------------
    // Resolve one shaped slot to its atlas glyph. When the shaper substituted an identity
    // (sg.Glyph is set — a real ITextShaper ran GSUB/GPOS: ligatures, Arabic joined forms,
    // contextual alternates) the glyph is fetched GID-direct, because the source codepoint no
    // longer identifies it. When null (the default AdvanceShaper, one glyph per rune) we fetch by
    // the source codepoint exactly as the pre-seam loop did, keeping that path byte-identical.
    // Callers guarantee the relevant atlas is non-null (checked at DrawText/MeasureText entry, and
    // the bitmap helper is only reached inside an `_fontAtlas is not null` colour-glyph branch).
    private SdfFontAtlas.GlyphInfo ResolveSdfGlyph(in ShapedGlyph sg, string fontFamily, float fontSize, bool skipUnflushed = false,
        bool rasterizeOnMiss = true)
        => sg.Glyph is { } id
            ? _sdfFontAtlas!.GetGlyphByGid(fontFamily, id.Gid, id.Type1Name, skipUnflushed, rasterizeOnMiss)
            : _sdfFontAtlas!.GetGlyph(fontFamily, fontSize, sg.Source, skipUnflushed: skipUnflushed, rasterizeOnMiss: rasterizeOnMiss);

    // The size and advance of the glyph ResolveSdfGlyph draws, for layout. The same numbers on both paths, to the bit:
    // the one reads them off the outline and leaves the pixels to the background, the other makes the glyph first.
    private MtsdfGlyphMetrics MeasureSdfGlyph(VkSdfFontAtlas atlas, in ShapedGlyph sg, string fontFamily, float fontSize)
    {
        if (RasterizeGlyphsInBackground)
            return sg.Glyph is { } id
                ? atlas.MeasureGlyphByGid(fontFamily, id.Gid, id.Type1Name)
                : atlas.MeasureGlyph(fontFamily, sg.Source);
        var glyph = ResolveSdfGlyph(sg, fontFamily, fontSize);
        return new MtsdfGlyphMetrics(glyph.Width, glyph.Height, glyph.BearingX, glyph.BearingY, glyph.AdvanceX, glyph.Spread);
    }

    private VkFontAtlas.GlyphInfo ResolveBitmapGlyph(in ShapedGlyph sg, string fontFamily, float fontSize, bool skipUnflushed = false)
        => sg.Glyph is { } id
            ? _fontAtlas!.GetGlyphByGid(fontFamily, fontSize, id.Gid, id.Type1Name, skipUnflushed)
            : _fontAtlas!.GetGlyph(fontFamily, fontSize, sg.Source, skipUnflushed: skipUnflushed);

    /// <summary>
    /// Whether the pixels of a character that <see cref="MeasureText"/> or <see cref="DrawText"/> meets for the first
    /// time are made on other threads. They take some milliseconds each, so a window that waited for them stood still
    /// for a third of a second at an answer in Chinese. Text is laid out at once either way, by the same numbers. With
    /// this on, a new character shows a frame or a few later, in its place, and <see cref="FontAtlasDirty"/> is true
    /// until then, which has <see cref="SdlEventLoop"/> draw again.
    /// <para>On for a window. Off for an off-screen target, where a picture is often taken of a single frame: what was
    /// measured before the frame began is in it. A host that draws its window once and looks no further turns it off;
    /// one that draws off screen until nothing is dirty may turn it on. A window's host that keeps a picture with text
    /// in it, such as a cached layer or a thumbnail, draws that again too until <see cref="FontAtlasDirty"/> is false,
    /// or the picture keeps a gap.</para>
    /// <para>An emoji is made at once in either case (it is in the other atlas), and the <c>PreWarm</c> methods and the
    /// glyph batches do what they did.</para>
    /// </summary>
    public bool RasterizeGlyphsInBackground { get; set; }

    /// <summary>
    /// Measures the size of the given text in pixels at the specified font size.
    /// Returns (width, height) where height is ascent + descent.
    /// </summary>
    public override (float Width, float Height) MeasureText(ReadOnlySpan<char> text, string fontFamily, float fontSize)
    {
        if (text.IsEmpty) return (0f, 0f);
        // Between Trim and the next frame the atlases are gone. A text already measured is answered from the cache;
        // a new one builds the atlases again (outside any frame, so safe), as layout while hidden must not read zeros.
        if (_sdfFontAtlas is null)
        {
            if (!_trimmed) return (0f, 0f);
            if (MeasureCacheHas(text, fontFamily, fontSize)
                && _measureCache[(fontFamily, fontSize)].GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(text, out var known0))
                return known0;
            RebuildAtlasesAfterTrim();
        }

        if (!ReferenceEquals(TextShaper, _measureCacheShaper) || _measureCacheCount >= MeasureCacheLimit)
        {
            _measureCache.Clear();
            _measureCacheCount = 0;
            _measureCacheShaper = TextShaper;
        }
        if (!_measureCache.TryGetValue((fontFamily, fontSize), out var byText))
        {
            byText = new Dictionary<string, (float Width, float Height)>(StringComparer.Ordinal);
            _measureCache[(fontFamily, fontSize)] = byText;
        }
        var cached = byText.GetAlternateLookup<ReadOnlySpan<char>>();
        if (cached.TryGetValue(text, out var known))
            return known;

        var glyphScale = _sdfFontAtlas!.GetGlyphScale(fontSize);
        var bitmapScale = VkFontAtlas.GetGlyphScale(fontSize);

        // Same shaper as DrawText, so measured width matches drawn advance exactly (incl. any
        // opt-in kerning). Under AdvanceShaper this is the old per-rune advance sum verbatim —
        // '\n' is treated as a whitespace rune (its advance derives from the 'n' reference glyph),
        // matching the pre-seam loop which also never split lines here.
        TextShaper.Shape(text, fontFamily, fontSize, _sdfFontAtlas.Rasterizer, _shapedLine);

        var width = 0f;
        var maxAscent = 0f;
        var maxDescent = 0f;
        // A glyph that could not be resolved comes back with no advance and no height, and measures as
        // nothing. Such a measurement is returned but not cached, so a short width is not frozen.
        var complete = true;
        // ref readonly over the backing array (no List enumerator, no per-glyph struct copy).
        foreach (ref readonly var sg in CollectionsMarshal.AsSpan(_shapedLine))
        {
            var ch = sg.Source;
            float advance, bearingY, height;
            var isEmoji = ch.Value >= 0x1F000
                || (ch.Value >= 0x2600 && ch.Value <= 0x27BF)
                || (ch.Value >= 0xFE00 && ch.Value <= 0xFE0F)
                || ch.Value == 0x200D;
            if (isEmoji && _fontAtlas is not null)
            {
                var bg = ResolveBitmapGlyph(sg, fontFamily, fontSize);
                advance = bg.AdvanceX * bitmapScale;
                bearingY = bg.BearingY * bitmapScale;
                height = bg.Height * bitmapScale;
            }
            else
            {
                var glyph = MeasureSdfGlyph(_sdfFontAtlas, sg, fontFamily, fontSize);
                advance = glyph.AdvanceX * glyphScale;
                bearingY = glyph.BearingY * glyphScale;
                height = glyph.Height * glyphScale;
            }
            if (advance == 0f && height == 0f) complete = false;
            width += advance + sg.XAdvanceAdjust;
            if (bearingY > maxAscent) maxAscent = bearingY;
            var descent = height - bearingY;
            if (descent > maxDescent) maxDescent = descent;
        }
        var result = (width, maxAscent + maxDescent);
        if (complete)
        {
            cached[text] = result;
            _measureCacheCount++;
        }
        return result;
    }

    private bool MeasureCacheHas(ReadOnlySpan<char> text, string fontFamily, float fontSize)
        => ReferenceEquals(TextShaper, _measureCacheShaper)
           && _measureCache.TryGetValue((fontFamily, fontSize), out var byText)
           && byText.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(text);

    /// <summary>
    /// Called after font atlas BeginFrame but before Flush.
    /// Use to pre-warm glyphs so they are available in the same frame they're first needed.
    /// </summary>
    public Action? OnPreFlush { get; set; }

    /// <summary>
    /// Called after font atlas flush but before render pass begin.
    /// Use for recording texture upload commands (transfers must happen outside render pass).
    /// </summary>
    public Action<VkCommandBuffer>? OnPreRenderPass { get; set; }

    /// <summary>
    /// CPU time, in milliseconds, that the last <see cref="BeginFrame"/> or <see cref="BeginOffscreenFrame"/>
    /// spent in <see cref="OnPreFlush"/>. Zero when that frame did not reach the hook.
    /// </summary>
    public double LastPreFlushMs { get; private set; }

    /// <summary>
    /// CPU time, in milliseconds, that the last <see cref="BeginFrame"/> or <see cref="BeginOffscreenFrame"/>
    /// spent in <see cref="OnPreRenderPass"/>. Zero when that frame did not reach the hook.
    /// <para>This is the consumer's own work, timed inside the renderer's: a consumer that renders a
    /// cached layer does it here, and a consumer that times only its draw callback leaves that out of its
    /// frame time, while a timer around <see cref="BeginFrame"/> reads it as the renderer waiting on the
    /// GPU.</para>
    /// </summary>
    public double LastPreRenderPassMs { get; private set; }

    /// <summary>
    /// Begins a new frame. Must be called before any draw calls.
    /// Returns false if the swapchain needs recreation (caller should resize and retry).
    /// </summary>
    public bool BeginFrame(RGBAColor32 clearColor)
    {
        LastPreFlushMs = 0;
        LastPreRenderPassMs = 0;
        RebuildAtlasesAfterTrim();
        _pipelines = MainPipelinesFor(Surface.MainPassWillHaveDepth);
        ForgetCachedLayer();
        _currentCmd = Surface.BeginFrame(out var resized);
        if (resized || _currentCmd == VkCommandBuffer.Null)
            return false;
        // The context has taken the swapchain to the shape it is to have this frame.
        _pipelines = MainPipelinesFor(Surface.MainPassHasDepth);

        // A scissor lives on the command buffer, and this one is fresh, so the region is already gone
        // whatever the stack says. Drop it to match — otherwise a widget that threw between its push
        // and its pop leaves every later frame clipped to a rect nobody can name, which reads as
        // content vanishing rather than as the bug that caused it.
        ResetClipStack();

        // Churn snapshot for the wedge breadcrumb. Taken only after the fence wait succeeds — like
        // the atlas counters below, so on a stuck fence DeviceChurnBreadcrumb reports what the LAST
        // SUBMITTED frame (the hung one) plus the stall was doing, not a half-begun frame.
        _churnAtFrameStart = Surface.GraphicsDevice.ChurnCounters;

        // Handle deferred eviction, then flush font atlas changes before render pass
        _fontAtlas?.BeginFrame();
        _sdfFontAtlas?.BeginFrame();
        _sdfFontAtlasLarge?.BeginFrame();
        InvokePreFlush();
        _fontAtlas?.Flush(_currentCmd);
        _sdfFontAtlas?.Flush(_currentCmd);
        _sdfFontAtlasLarge?.Flush(_currentCmd);
        _slugGlyphStore?.RecordUploads(_currentCmd);

        // Record pending texture uploads before the render pass (transfers can't happen inside)
        InvokePreRenderPass();

        // Preserves the previous contents and confines painting to the accumulated damage when the
        // caller supplied any, otherwise clears and paints in full. Sets _damageRegion so every clip
        // below is bounded by it.
        var single = BeginMainPassPipelines(Surface.MainPassHasDepth);
        Surface.BeginFrameRenderPass(_currentCmd, clearColor.Red / 255f, clearColor.Green / 255f, clearColor.Blue / 255f, clearColor.Alpha / 255f,
            single);
        var region = Surface.LastFrameRegion;
        _damageRegion = (region.offset.x, region.offset.y, (int)region.extent.width, (int)region.extent.height);
        _scissor = region; // the pass begin set it to the region
        _lastBoundPipeline = VkPipeline.Null; // fresh command buffer — nothing is bound
        return true;
    }

    /// <summary>
    /// Ends the current frame and presents.
    /// </summary>
    public void EndFrame()
    {
        Surface.EndFrame(_currentCmd);
        RestPipelines();
    }

    private void InvokePreFlush()
    {
        if (OnPreFlush is not { } hook) return;
        var start = Stopwatch.GetTimestamp();
        hook();
        LastPreFlushMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    private void InvokePreRenderPass()
    {
        if (OnPreRenderPass is not { } hook) return;
        var start = Stopwatch.GetTimestamp();
        hook(_currentCmd);
        LastPreRenderPassMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    // ---- Live-device thumbnail capture (see VulkanContext.ThumbnailCapture.cs) ----

    // ---- Deferred destruction (see VulkanContext.DeferredDestroy.cs) ----

    /// <summary>
    /// Destroys the given handles once every frame that could reference them has retired: the frame
    /// being recorded and every frame in flight. The ONLY correct way for a consumer to release a GPU
    /// object a frame may have bound; a fence drain at the call site retires previous frames but never
    /// the one being recorded, which is how a mid-frame destroy submits a frame against freed objects
    /// and the GPU faults. Null handles are ignored. Render thread only.
    /// </summary>
    public void DeferDestroy(
        VkImageView view = default, VkImage image = default, VkDeviceMemory memory = default,
        VkBuffer buffer = default, VkDescriptorSet descriptorSet = default)
        => Surface.DeferDestroy(view, image, memory, buffer, descriptorSet);

    /// <summary>Runs <paramref name="destroy"/> once every frame that could reference what it frees has
    /// retired. For objects the typed overload does not cover.</summary>
    public void DeferDestroy(System.Action destroy) => Surface.DeferDestroy(destroy);

    /// <summary>How many deferred destroys are still waiting for their frames to retire.</summary>
    public int PendingDeferredDestroys => Surface.PendingDeferredDestroys;

    // ---- Cached layer (see VulkanContext.CachedLayer.cs) ----

    /// <summary>
    /// Allocate the cached-layer targets, one per frame in flight, at a fixed capacity. Size it to
    /// the largest region you will cache; a consumer that wants panning to cost nothing should add a
    /// margin so a pan inside it is a blit rather than a re-render.
    /// </summary>
    public bool EnsureCachedLayerTargets(uint maxW, uint maxH)
        => Surface.EnsureCachedLayerTargets(maxW, maxH);

    /// <summary>Drop the targets (drains first) so they can be rebuilt at a new capacity on resize.</summary>
    public void ReleaseCachedLayerTargets() => Surface.ReleaseCachedLayerTargets();

    /// <summary>True once the targets exist.</summary>
    public bool CachedLayerTargetReady => Surface.CachedLayerTargetReady;

    /// <summary>
    /// The slot this frame must render into and sample from. It alternates with the frame-in-flight
    /// index, which is what keeps a frame from writing a target another may still be reading.
    /// </summary>
    public int CachedLayerSlot => Surface.CachedLayerSlot;

    /// <summary>How many slots exist; a content change has to dirty them all.</summary>
    public int CachedLayerSlotCount => Surface.CachedLayerSlotCount;

    /// <summary>Whether this slot has ever been rendered, and so is legal to sample.</summary>
    public bool IsCachedLayerSlotRendered(int slot) => Surface.IsCachedLayerSlotRendered(slot);

    /// <summary>
    /// The slot's descriptor set, for <see cref="DrawTexture"/> / <see cref="DrawTextureRegion"/>.
    /// Pass UVs derived from the sub-rect actually rendered, since that is usually smaller than the
    /// allocated capacity.
    /// </summary>
    public VkDescriptorSet CachedLayerDescriptorSet(int slot) => Surface.CachedLayerDescriptorSet(slot);

    /// <summary>
    /// Opens the cached-layer render pass on this frame's command buffer and redirects the projection
    /// so draws land at cached-layer scale. MUST be called from the OnPreRenderPass hook (before the
    /// main render pass) and bracketed by <see cref="EndCachedLayer"/>.
    /// </summary>
    public bool BeginCachedLayer(uint w, uint h, RGBAColor32 clearColor)
    {
        if (_currentCmd == VkCommandBuffer.Null || _inCachedLayer) return false;
        if (!Surface.BeginCachedLayerPass(_currentCmd, w, h, clearColor)) return false;
        // The layer's pass has a shape of its own, whatever the main pass is, and draws with the set that
        // matches it (a slot takes depth as its turn comes, once a mesh has asked).
        _savedLayerPipelines = _pipelines;
        _pipelines = MainPipelinesFor(Surface.CachedLayerPassHasDepth);

        _savedLayerWidth = _width;
        _savedLayerHeight = _height;
        _width = w;
        _height = h;
        UpdateProjection();
        // The layer's render area is the paintable region while its pass is open: every clip pushed
        // inside it, and every depth clear (BeginMeshRegion), is bounded by it. This pass is recorded
        // before the frame's own BeginRenderPass sets the field, so without this it held the PREVIOUS
        // frame's region — the whole surface on a full frame, a stale strip after a partial one.
        _savedLayerRegion = _damageRegion;
        _damageRegion = (0, 0, (int)w, (int)h);
        _inCachedLayer = true;
        return true;
    }

    /// <summary>Closes the pass opened by <see cref="BeginCachedLayer"/> and restores the projection.</summary>
    public void EndCachedLayer()
    {
        if (!_inCachedLayer) return;
        Surface.EndCachedLayerPass(_currentCmd);
        _pipelines = _savedLayerPipelines;
        _width = _savedLayerWidth;
        _height = _savedLayerHeight;
        UpdateProjection();
        _damageRegion = _savedLayerRegion;
        _inCachedLayer = false;
    }

    /// <summary>
    /// Drops a cached layer left open by a frame that threw inside it, restoring the frame's own projection
    /// and paintable region. Records nothing: it runs where that frame's command buffer is already gone (a
    /// new frame, a recovery). Left alone, the stale flag refused every later layer pass, and the next
    /// frame drew at the layer's scale.
    /// </summary>
    private void ForgetCachedLayer()
    {
        if (!_inCachedLayer) return;
        _width = _savedLayerWidth;
        _height = _savedLayerHeight;
        UpdateProjection();
        _damageRegion = _savedLayerRegion;
        _inCachedLayer = false;
    }

    private bool _inCachedLayer;
    private uint _savedLayerWidth;
    private uint _savedLayerHeight;
    private (int X, int Y, int W, int H) _savedLayerRegion;

    // ---- Depth-tested meshes, inline in the current pass ----
    //
    // A mesh is just more draws in the frame: it goes into whatever pass is being recorded (the
    // swapchain, the cached layer, a thumbnail capture, the offscreen target), after what is under it
    // and before what goes over it, antialiased by the pass's MSAA and clipped by the caller's clip,
    // with no intermediate target. What makes it different from the 2D draws is that its triangles
    // sort themselves through the pass's depth attachment -- which is why a pass that hosts one carries one
    // (see VulkanContext.Depth.cs; every target starts without and takes it when asked, RequireMeshDepth, or
    // on a first refused region), and why a region has to be opened first: the depth under the model
    // is cleared so its triangles are tested only against each other, never against a model drawn
    // earlier in the same frame.

    /// <summary>
    /// Opens a region of the current pass in which visibility is decided by depth rather than draw
    /// order: clears the depth attachment over the rect, clips to it, and maps the clip space of the
    /// <see cref="DrawMesh(ReadOnlySpan{float}, ReadOnlySpan{float}, RGBAColor32, System.Numerics.Vector3)"/> calls that follow onto it. The rect is in the same coordinates as every
    /// 2D draw (content space, through <see cref="ContentTransform"/>). Pair with
    /// <see cref="EndMeshRegion"/>. Returns false and opens nothing when no pass is being recorded, a
    /// region is already open, or the rect misses the area this pass may paint — the caller then draws
    /// no meshes, and whatever was under them stays.
    /// <para>Also false, with a side effect, in a pass whose target has no depth image yet (every target
    /// starts without, see <see cref="VulkanContext.RequireMeshDepth"/>): nothing is drawn this frame, the
    /// target is marked as wanting depth and the next frame (<see cref="BeginFrame"/>,
    /// <see cref="BeginOffscreenFrame"/>, or the next cached-layer / capture pass) gives it some.
    /// <see cref="TakeMeshDepthRedraw"/> reports the refusal, and <c>SdlEventLoop</c> redraws on it. A
    /// consumer that draws a mesh every frame can call <see cref="RequireMeshDepth"/> before its first one
    /// to draw from the start.</para>
    /// </summary>
    /// <remarks>
    /// The clear is why this is a bracket rather than a flag on <see cref="DrawMesh(ReadOnlySpan{float}, ReadOnlySpan{float}, RGBAColor32, System.Numerics.Vector3)"/>. Depth is
    /// cleared once at pass start, so a single model needs nothing more; a second model on the same
    /// frame would otherwise be tested against the first's depth and lose wherever the first was
    /// nearer, even where their rects only meet on screen. Clearing per region makes each model's
    /// depth its own.
    /// </remarks>
    public bool BeginMeshRegion(float x, float y, float w, float h)
    {
        if (_currentCmd == VkCommandBuffer.Null || _pipelines is null || _inMeshRegion) return false;
        if (!PassHasDepth)
        {
            // No depth image under this pass, so nothing to test against: ask for one for this pass's
            // target, and draw the mesh from the next frame, which is asked for.
            RequireMeshDepth(PassTarget);
            _meshDepthRefused = true;
            return false;
        }
        if (!(w > 0f) || !(h > 0f)) return false;

        // Device pixels, whole and outward — a scissor and a clear rect are integer, and a model must
        // not lose its edge pixel to rounding — then intersected with what this pass may paint, because
        // a clear rect outside the render area is illegal rather than merely wasted. The transform is a
        // quarter-turn rotation, a uniform scale and a translation, so a rect maps to a rect and the
        // bounding box of two opposite corners is exact.
        var ct = _contentTransform.ToMatrix3x2();
        var c0 = Vector2.Transform(new Vector2(x, y), ct);
        var c1 = Vector2.Transform(new Vector2(x + w, y + h), ct);
        var x0 = Math.Max((int)MathF.Floor(MathF.Min(c0.X, c1.X)), _damageRegion.X);
        var y0 = Math.Max((int)MathF.Floor(MathF.Min(c0.Y, c1.Y)), _damageRegion.Y);
        var x1 = Math.Min((int)MathF.Ceiling(MathF.Max(c0.X, c1.X)), _damageRegion.X + _damageRegion.W);
        var y1 = Math.Min((int)MathF.Ceiling(MathF.Max(c0.Y, c1.Y)), _damageRegion.Y + _damageRegion.H);
        if (x1 <= x0 || y1 <= y0) return false;

        VkClearAttachment clear = new()
        {
            aspectMask = VkImageAspectFlags.Depth,
            clearValue = new VkClearValue
            {
                depthStencil = new VkClearDepthStencilValue(VulkanContext.DepthClearValue, 0)
            }
        };
        VkClearRect rect = new()
        {
            rect = new VkRect2D(x0, y0, (uint)(x1 - x0), (uint)(y1 - y0)),
            baseArrayLayer = 0,
            layerCount = 1
        };
        Surface.DeviceApi.vkCmdClearAttachments(_currentCmd, 1, &clear, 1, &rect);

        // The clip confines the meshes to the rect — a loosely fitted model may project outside its own
        // clip space — and going through the stack intersects it with the caller's clips as well.
        PushClip(new DIR.Lib.RectInt(new DIR.Lib.PointInt(x1, y1), new DIR.Lib.PointInt(x0, y0)));

        _meshRegion = (x, y, w, h);
        _inMeshRegion = true;
        return true;
    }

    /// <summary>Closes the region opened by <see cref="BeginMeshRegion"/>.</summary>
    public void EndMeshRegion()
    {
        if (!_inMeshRegion) return;
        PopClip();
        _inMeshRegion = false;
    }

    /// <summary>
    /// Draw one depth-tested mesh into the open region. <paramref name="vertices"/> is interleaved
    /// position(3) + normal(3) per vertex, in triangle-list order; <paramref name="mvp"/> is 16 floats,
    /// column-major, taking the mesh to clip space, where [-1,1]² is the region's rect and depth runs
    /// [0,1] near to far. <paramref name="lightDirection"/> is in the mesh's own space, the direction TO
    /// the light. No highlight: <see cref="DrawMesh(ReadOnlySpan{float}, ReadOnlySpan{float}, RGBAColor32, System.Numerics.Vector3, System.Numerics.Vector3, float)"/>
    /// adds one.
    /// </summary>
    /// <remarks>
    /// Draw order among the meshes of one region is irrelevant — that is the point of the depth test —
    /// so batching by material is a performance choice and never a correctness one. Order against the
    /// 2D draws is painter's: a fill drawn after the region paints over the model.
    /// </remarks>
    public void DrawMesh(ReadOnlySpan<float> vertices, ReadOnlySpan<float> mvp,
        RGBAColor32 color, System.Numerics.Vector3 lightDirection)
        => DrawMesh(vertices, mvp, color, lightDirection, System.Numerics.Vector3.Zero, 0f);

    /// <summary>
    /// <see cref="DrawMesh(ReadOnlySpan{float}, ReadOnlySpan{float}, RGBAColor32, System.Numerics.Vector3)"/>
    /// with a Blinn-Phong highlight added on top of the diffuse shade: <paramref name="specular"/> is its
    /// colour (linear 0-1 per channel, so it doubles as its strength) and <paramref name="shininess"/> the
    /// exponent; zero or less draws none. The highlight assumes the light travels with the eye (a
    /// headlamp), where the half vector is the light direction itself.
    /// </summary>
    public void DrawMesh(ReadOnlySpan<float> vertices, ReadOnlySpan<float> mvp,
        RGBAColor32 color, System.Numerics.Vector3 lightDirection,
        System.Numerics.Vector3 specular, float shininess)
        => DrawMesh(vertices, mvp, MeshMaterial.Of(color, specular, shininess), MeshLight.FromBothSides(lightDirection));

    /// <summary>
    /// <see cref="DrawMesh(ReadOnlySpan{float}, ReadOnlySpan{float}, RGBAColor32, System.Numerics.Vector3)"/> of a surface made of
    /// <paramref name="material"/> in <paramref name="light"/>: with a lamp beside the viewer, which leaves one side of the mesh in the shade
    /// and sets its highlights beside the middle, and with an ambient light that need not be the colour's.
    /// </summary>
    /// <param name="vertices">Position and normal of each corner, three corners a triangle.</param>
    /// <param name="mvp">16 floats, column-major, to clip space.</param>
    /// <param name="material">What the surface is made of.</param>
    /// <param name="light">The light on it.</param>
    /// <param name="isSeeThrough">
    /// Whether what is behind the mesh shows through it, as far as the material's <see cref="MeshMaterial.Opacity"/> lets it. That is said of
    /// the mesh and not of each of its walls: only the surface nearest to the viewer is drawn, so a bottle hides what is behind it once, and
    /// its triangles may come in any order. It hides what is drawn after it and lies behind it, so draw the solid meshes first, and
    /// then these, the farthest first.
    /// </param>
    public void DrawMesh(ReadOnlySpan<float> vertices, ReadOnlySpan<float> mvp, in MeshMaterial material, in MeshLight light, bool isSeeThrough = false)
    {
        if (!_inMeshRegion || _pipelines?.Mesh is null) return;
        if (mvp.Length < 16) return;
        var floatsPerVertex = (int)(VkMeshPipeline.VertexStride / sizeof(float));
        if (vertices.Length < floatsPerVertex * 3) return;

        var offset = Surface.WriteVertices(vertices);
        if (offset == uint.MaxValue) return;
        DrawMeshFrom(Surface.VertexBuffer, offset, (uint)(vertices.Length / floatsPerVertex), mvp, material, light, isSeeThrough);
    }

    /// <summary>
    /// <see cref="DrawMesh(ReadOnlySpan{float}, ReadOnlySpan{float}, RGBAColor32, System.Numerics.Vector3, System.Numerics.Vector3, float)"/>
    /// from a buffer the caller keeps (<see cref="CreatePersistentVertexBuffer"/>), so a model drawn
    /// frame after frame is uploaded once rather than copied through the frame's vertex ring each
    /// time: only the camera, colour and light change between frames, and those are push constants.
    /// <paramref name="byteOffset"/> is where the first vertex starts in the buffer and
    /// <paramref name="vertexCount"/> how many follow (a multiple of three; the layout is the span
    /// overload's). The buffer must outlive every frame in flight that draws from it.
    /// </summary>
    public void DrawMesh(Vortice.Vulkan.VkBuffer buffer, ulong byteOffset, uint vertexCount, ReadOnlySpan<float> mvp,
        RGBAColor32 color, System.Numerics.Vector3 lightDirection,
        System.Numerics.Vector3 specular, float shininess)
        => DrawMesh(buffer, byteOffset, vertexCount, mvp, MeshMaterial.Of(color, specular, shininess), MeshLight.FromBothSides(lightDirection));

    /// <summary>
    /// <see cref="DrawMesh(ReadOnlySpan{float}, ReadOnlySpan{float}, in MeshMaterial, in MeshLight, bool)"/> from a buffer the caller keeps
    /// (<see cref="CreatePersistentVertexBuffer"/>).
    /// </summary>
    public void DrawMesh(Vortice.Vulkan.VkBuffer buffer, ulong byteOffset, uint vertexCount, ReadOnlySpan<float> mvp,
        in MeshMaterial material, in MeshLight light, bool isSeeThrough = false)
    {
        if (!_inMeshRegion || _pipelines?.Mesh is null) return;
        if (mvp.Length < 16 || buffer.IsNull || vertexCount < 3) return;
        DrawMeshFrom(buffer, byteOffset, vertexCount, mvp, material, light, isSeeThrough);
    }

    /// <summary>All that the corners of a mesh say of it, as they say it.</summary>
    private static readonly MeshMaterial AsTheCornersHaveIt = new(Vector3.One, Vector3.One, Vector3.One);

    /// <summary>
    /// Draws a solid mesh whose corners each have a material of their own, which runs from one corner to the next: a model that has its
    /// colours by point, such as a scan or a plot of stress. Three corners a triangle, depth-tested and lit as
    /// <see cref="DrawMesh(ReadOnlySpan{float}, ReadOnlySpan{float}, in MeshMaterial, in MeshLight, bool)"/>'s are.
    /// </summary>
    public void DrawColoredMesh(ReadOnlySpan<ColoredMeshVertex> vertices, ReadOnlySpan<float> mvp, in MeshLight light)
        => DrawColoredMesh(vertices, mvp, AsTheCornersHaveIt, light);

    /// <summary>
    /// <see cref="DrawColoredMesh(ReadOnlySpan{ColoredMeshVertex}, ReadOnlySpan{float}, in MeshLight)"/> with the corners' materials multiplied by
    /// one for all of the mesh, so that it may be lighter, of another tint or see-through in one frame than in the next from the same corners.
    /// </summary>
    /// <param name="vertices">The corners.</param>
    /// <param name="mvp">16 floats, column-major, to clip space.</param>
    /// <param name="material">What each of the corners' colours, and their opacity, is multiplied by. What it mirrors is added, and its
    /// shininess, where it has one, takes the place of theirs.</param>
    /// <param name="light">The light on it.</param>
    /// <param name="isSeeThrough">Whether what is behind the mesh shows through it, once, as
    /// <see cref="DrawMesh(ReadOnlySpan{float}, ReadOnlySpan{float}, in MeshMaterial, in MeshLight, bool)"/> has it.</param>
    public void DrawColoredMesh(ReadOnlySpan<ColoredMeshVertex> vertices, ReadOnlySpan<float> mvp, in MeshMaterial material, in MeshLight light,
        bool isSeeThrough = false)
    {
        if (!_inMeshRegion || _pipelines?.Mesh is null || vertices.Length < 3) return;
        var offset = Surface.WriteVertices(MemoryMarshal.Cast<ColoredMeshVertex, float>(vertices));
        if (offset == uint.MaxValue) return;
        DrawColoredMesh(Surface.VertexBuffer, offset, (uint)vertices.Length, mvp, material, light, isSeeThrough);
    }

    /// <summary>
    /// <see cref="DrawColoredMesh(ReadOnlySpan{ColoredMeshVertex}, ReadOnlySpan{float}, in MeshLight)"/> from a buffer the caller keeps
    /// (<see cref="CreatePersistentVertexBuffer"/> of the vertices as they stand).
    /// </summary>
    public void DrawColoredMesh(Vortice.Vulkan.VkBuffer buffer, ulong byteOffset, uint vertexCount, ReadOnlySpan<float> mvp, in MeshLight light)
        => DrawColoredMesh(buffer, byteOffset, vertexCount, mvp, AsTheCornersHaveIt, light);

    /// <summary>
    /// <see cref="DrawColoredMesh(ReadOnlySpan{ColoredMeshVertex}, ReadOnlySpan{float}, in MeshMaterial, in MeshLight, bool)"/> from a buffer the
    /// caller keeps (<see cref="CreatePersistentVertexBuffer"/> of the vertices as they stand).
    /// </summary>
    public void DrawColoredMesh(Vortice.Vulkan.VkBuffer buffer, ulong byteOffset, uint vertexCount, ReadOnlySpan<float> mvp,
        in MeshMaterial material, in MeshLight light, bool isSeeThrough = false)
    {
        if (!_inMeshRegion || _pipelines?.Mesh is not { } mesh) return;
        if (mvp.Length < 16 || buffer.IsNull || vertexCount < 3) return;

        Span<float> pc = stackalloc float[VkMeshPipeline.PushConstantFloats];
        WriteMeshConstants(pc, mvp, material, light, isSeeThrough);
        var pass = FirstPass(vertexCount, isSeeThrough);
        BindPipeline(mesh.Colored(pass));
        BindMeshVertices(mesh.Layout, pc, buffer, byteOffset);
        Surface.DeviceApi.vkCmdDraw(_currentCmd, vertexCount, 1, 0, 0);
        if (pass != VkMeshPipeline.MeshPass.Nearest) return;
        BindPipeline(mesh.Colored(VkMeshPipeline.MeshPass.Over));
        Surface.DeviceApi.vkCmdDraw(_currentCmd, vertexCount, 1, 0, 0);
    }

    /// <summary>
    /// Adds to a mesh what it mirrors of its surroundings, of which there is a picture. Draw the mesh first, by whichever of the other calls, from
    /// the same corners and by the same matrix: this is added where that mesh is seen, and nowhere else, however see-through it is and whatever
    /// holes it has.
    /// </summary>
    /// <remarks>
    /// The picture is a panorama taken where the mesh stands, upright along its z axis: it goes round once from its left to its right, by the
    /// left hand's turn seen from above, from the direction of -y at its edges over that of y in its middle. Straight up is its upper edge and
    /// straight down its lower one, and between the two a direction is as high in the picture as it is in space. That is how programs that draw
    /// CAD models look one up. What a surface mirrors is seen from where its highlights are (<see cref="MeshLight.HighlightsFrom"/>).
    /// </remarks>
    /// <param name="vertices">Position and normal of each corner, three corners a triangle.</param>
    /// <param name="surroundings">The set of the picture's texture, made by <see cref="VkTexture.CreateTiled"/> to begin again across and to have
    /// its edge drawn on down.</param>
    /// <param name="mvp">16 floats, column-major, to clip space.</param>
    /// <param name="strength">How much of the picture is mirrored, in red, green and blue, each from 0 to 1.</param>
    /// <param name="light">Where the mesh is seen from.</param>
    public void DrawMirrored(ReadOnlySpan<float> vertices, VkDescriptorSet surroundings, ReadOnlySpan<float> mvp, Vector3 strength, in MeshLight light)
    {
        const int floatsPerVertex = (int)(VkMeshPipeline.VertexStride / sizeof(float));
        if (!_inMeshRegion || _pipelines?.Mesh is null || vertices.Length < floatsPerVertex * 3) return;
        var offset = Surface.WriteVertices(vertices);
        if (offset == uint.MaxValue) return;
        DrawMirrored(Surface.VertexBuffer, offset, (uint)(vertices.Length / floatsPerVertex), surroundings, mvp, strength, light);
    }

    /// <summary>
    /// <see cref="DrawMirrored(ReadOnlySpan{float}, VkDescriptorSet, ReadOnlySpan{float}, Vector3, in MeshLight)"/> from a buffer the caller keeps
    /// (<see cref="CreatePersistentVertexBuffer"/>).
    /// </summary>
    public void DrawMirrored(Vortice.Vulkan.VkBuffer buffer, ulong byteOffset, uint vertexCount, VkDescriptorSet surroundings, ReadOnlySpan<float> mvp,
        Vector3 strength, in MeshLight light)
    {
        if (!_inMeshRegion || _pipelines?.Mesh is not { } mesh) return;
        if (mvp.Length < 16 || buffer.IsNull || surroundings == VkDescriptorSet.Null || vertexCount < 3) return;

        Span<float> pc = stackalloc float[VkMeshPipeline.PushConstantFloats];
        WriteMeshConstants(pc, mvp, new MeshMaterial(default, strength), light);
        BindPipeline(mesh.Mirroring(Surface.GraphicsDevice.DescriptorSetLayout));
        Surface.DeviceApi.vkCmdBindDescriptorSets(_currentCmd, VkPipelineBindPoint.Graphics, mesh.TexturedLayout, 0, 1, &surroundings, 0, null);
        BindMeshVertices(mesh.TexturedLayout, pc, buffer, byteOffset);
        Surface.DeviceApi.vkCmdDraw(_currentCmd, vertexCount, 1, 0, 0);
    }

    /// <summary>
    /// Draws a mesh with a picture on it into the open region, lit and depth-tested as
    /// <see cref="DrawMesh(ReadOnlySpan{float}, ReadOnlySpan{float}, in MeshMaterial, in MeshLight, bool)"/> draws one of a single material.
    /// <paramref name="vertices"/> is position (3), normal (3) and the picture's coordinate (2) a vertex, (0, 0) being the picture's first
    /// texel. The picture is multiplied with the ambient and the diffuse light, a white material showing it as it is, and the highlight lies
    /// on top of it.
    /// </summary>
    /// <param name="vertices">The corners.</param>
    /// <param name="picture">The set of the picture's texture; one that is to repeat, or is seen from afar, is made by
    /// <see cref="VkTexture.CreateTiled"/>.</param>
    /// <param name="mvp">16 floats, column-major, to clip space.</param>
    /// <param name="material">What the surface is made of under the picture.</param>
    /// <param name="light">The light on it.</param>
    /// <param name="isSeeThrough">Whether what is behind it shows as far as the picture and the material let it, once, as
    /// <see cref="DrawMesh(ReadOnlySpan{float}, ReadOnlySpan{float}, in MeshMaterial, in MeshLight, bool)"/> has it; where the picture is
    /// clear nothing is there. Otherwise a texel that is more than half there is solid, and one that is less is a hole.</param>
    public void DrawTexturedMesh(ReadOnlySpan<float> vertices, VkDescriptorSet picture, ReadOnlySpan<float> mvp,
        in MeshMaterial material, in MeshLight light, bool isSeeThrough = false)
    {
        const int floatsPerVertex = (int)(VkMeshPipeline.TexturedVertexStride / sizeof(float));
        if (!_inMeshRegion || _pipelines?.Mesh is null || vertices.Length < floatsPerVertex * 3) return;
        var offset = Surface.WriteVertices(vertices);
        if (offset == uint.MaxValue) return;
        DrawTexturedMesh(Surface.VertexBuffer, offset, (uint)(vertices.Length / floatsPerVertex), picture, mvp, material, light, isSeeThrough);
    }

    /// <summary>
    /// <see cref="DrawTexturedMesh(ReadOnlySpan{float}, VkDescriptorSet, ReadOnlySpan{float}, in MeshMaterial, in MeshLight, bool)"/>
    /// from a buffer the caller keeps (<see cref="CreatePersistentVertexBuffer"/>).
    /// </summary>
    public void DrawTexturedMesh(Vortice.Vulkan.VkBuffer buffer, ulong byteOffset, uint vertexCount, VkDescriptorSet picture,
        ReadOnlySpan<float> mvp, in MeshMaterial material, in MeshLight light, bool isSeeThrough = false)
    {
        if (!_inMeshRegion || _pipelines?.Mesh is not { } mesh) return;
        if (mvp.Length < 16 || buffer.IsNull || picture == VkDescriptorSet.Null || vertexCount < 3) return;

        Span<float> pc = stackalloc float[VkMeshPipeline.PushConstantFloats];
        WriteMeshConstants(pc, mvp, material, light, isSeeThrough);
        var layout = Surface.GraphicsDevice.DescriptorSetLayout;
        var pass = FirstPass(vertexCount, isSeeThrough);
        BindPipeline(mesh.Textured(layout, pass));
        Surface.DeviceApi.vkCmdBindDescriptorSets(_currentCmd, VkPipelineBindPoint.Graphics, mesh.TexturedLayout, 0, 1, &picture, 0, null);
        BindMeshVertices(mesh.TexturedLayout, pc, buffer, byteOffset);
        Surface.DeviceApi.vkCmdDraw(_currentCmd, vertexCount, 1, 0, 0);
        if (pass != VkMeshPipeline.MeshPass.Nearest) return;
        BindPipeline(mesh.Textured(layout, VkMeshPipeline.MeshPass.Over));
        Surface.DeviceApi.vkCmdDraw(_currentCmd, vertexCount, 1, 0, 0);
    }

    /// <summary>
    /// The pass a mesh is drawn in, or the first of the two of a see-through one. One triangle cannot lie over itself, and takes one: a
    /// model made of thousands of them, each a mesh with a colour of its own, would else change the pipeline twice for each.
    /// </summary>
    private static VkMeshPipeline.MeshPass FirstPass(uint vertexCount, bool isSeeThrough)
        => !isSeeThrough ? VkMeshPipeline.MeshPass.Solid : vertexCount == 3 ? VkMeshPipeline.MeshPass.Once : VkMeshPipeline.MeshPass.Nearest;

    private void BindMeshVertices(VkPipelineLayout layout, ReadOnlySpan<float> constants, Vortice.Vulkan.VkBuffer buffer, ulong byteOffset)
    {
        var api = Surface.DeviceApi;
        fixed (float* pPC = constants)
            api.vkCmdPushConstants(_currentCmd, layout, VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0,
                VkMeshPipeline.PushConstantFloats * sizeof(float), pPC);
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &byteOffset);
    }

    private void DrawMeshFrom(Vortice.Vulkan.VkBuffer buffer, ulong byteOffset, uint vertexCount, ReadOnlySpan<float> mvp,
        in MeshMaterial material, in MeshLight light, bool isSeeThrough)
    {
        Span<float> pc = stackalloc float[VkMeshPipeline.PushConstantFloats];
        WriteMeshConstants(pc, mvp, material, light, isSeeThrough);

        // Through the bind cache, so a model of many parts binds the pipeline once; the 2D draw that
        // follows the region rebinds its own through the same cache.
        var mesh = _pipelines!.Mesh!;
        var pass = FirstPass(vertexCount, isSeeThrough);
        BindPipeline(mesh.Of(pass));
        mesh.Draw(_currentCmd, pc, buffer, byteOffset, vertexCount);
        if (pass != VkMeshPipeline.MeshPass.Nearest) return;
        BindPipeline(mesh.Of(VkMeshPipeline.MeshPass.Over));
        Surface.DeviceApi.vkCmdDraw(_currentCmd, vertexCount, 1, 0, 0);
    }

    /// <summary>The push block of a lit mesh: the matrix, then the material and the light.</summary>
    private void WriteMeshConstants(Span<float> pc, ReadOnlySpan<float> mvp, in MeshMaterial material, in MeshLight light, bool isSeeThrough = false)
    {
        WriteMeshMatrix(pc, mvp);
        // As mesh.frag has them, one number after the other.
        var packed = MemoryMarshal.Cast<float, uint>(pc[16..]);
        var isPerspective = light.Viewer.W != 0f;
        // Where a normal's side is given its pixels may be in other coordinates, in which a place means nothing.
        var place = light.IsSideGiven ? null : isPerspective ? light.Viewer.AsVector3() : light.HighlightsFrom;
        var eye = place ?? light.ToViewer;
        packed[0] = Tens(material.Diffuse) | (place is not null ? 1u << 30 : 0u) | (light.IsSideGiven ? 1u << 31 : 0u);
        packed[1] = Tens(material.Specular) | (isPerspective ? 1u << 30 : 0u);
        packed[2] = BitConverter.HalfToUInt16Bits((Half)material.Opacity) | (uint)BitConverter.HalfToUInt16Bits((Half)material.Shininess) << 16;
        packed[3] = Tens(material.Ambient);
        (pc[20], pc[21], pc[22]) = (eye.X, eye.Y, eye.Z);
        packed[7] = Folded(light.ToViewer);
        packed[8] = (light.IsFromBothSides ? 1u : 0u) | (isSeeThrough ? 2u : 0u) | Tens(material.Mirrored) << 2;
        packed[9] = Tens(light.AtViewer);
        WriteLamp(packed[10..], light.First);
        WriteLamp(packed[12..], light.Second);
        WriteLamp(packed[14..], light.Third);

        static void WriteLamp(Span<uint> to, in MeshLamp lamp)
        {
            var color = Tens(lamp.Color);
            (to[0], to[1]) = (Folded(lamp.Towards), color == 0u || !lamp.IsOnBothSides ? color : color | 1u << 30);
        }

        static uint Tens(Vector3 color) => Ten(color.X) | Ten(color.Y) << 10 | Ten(color.Z) << 20;

        static uint Ten(float share) => (uint)MathF.Round(Math.Clamp(share, 0f, 1f) * 1023f);

        static uint Folded(Vector3 direction)
        {
            var (x, y) = MeshLight.Fold(direction);
            return (ushort)x | (uint)(ushort)y << 16;
        }
    }

    /// <summary>What the push block of every mesh shader begins with: the matrix, taken on to the region.</summary>
    private void WriteMeshMatrix(Span<float> pc, ReadOnlySpan<float> mvp)
    {
        // Clip space → the region's rect → device → NDC, folded into the matrix AFTER the caller's mvp.
        // Into the matrix rather than a viewport so the viewport never changes: Vulkan 1.0 requires it
        // to lie inside the framebuffer, and a region half off screen is an ordinary case here, not one
        // to clamp around. The three steps are 2D affines, so they compose as a Matrix3x2 exactly as
        // UpdateProjection composes the 2D projection, and are then applied to the mvp's x and y rows:
        // column c, row r is mvp[c*4 + r]; rows 0 and 1 take the affine's linear part over rows 0 and 1
        // plus its translation times the w-row (3); z (row 2) and w pass through untouched.
        var (rx, ry, rw, rh) = _meshRegion;
        var toRegion = new Matrix3x2(rw / 2f, 0f, 0f, rh / 2f, rx + rw / 2f, ry + rh / 2f);
        var proj = new Matrix3x2(2f / _width, 0f, 0f, 2f / _height, -1f, -1f);
        var a = toRegion * _contentTransform.ToMatrix3x2() * proj;

        for (var c = 0; c < 4; c++)
        {
            var m0 = mvp[c * 4 + 0];
            var m1 = mvp[c * 4 + 1];
            var m3 = mvp[c * 4 + 3];
            pc[c * 4 + 0] = a.M11 * m0 + a.M21 * m1 + a.M31 * m3;
            pc[c * 4 + 1] = a.M12 * m0 + a.M22 * m1 + a.M32 * m3;
            pc[c * 4 + 2] = mvp[c * 4 + 2];
            pc[c * 4 + 3] = m3;
        }
    }

    private bool _inMeshRegion;
    private (float X, float Y, float W, float H) _meshRegion;

    /// <summary>
    /// Allocate the live-device thumbnail capture target once, up front (never mid steady-state).
    /// Size it to the largest thumbnail you will request — per-page captures use a (w,h) sub-rect.
    /// </summary>
    public bool EnsureThumbnailTarget(uint maxW, uint maxH) => Surface.EnsureThumbnailTarget(maxW, maxH);

    /// <summary>True while a capture is recorded-but-unconsumed or a finished snapshot awaits fetch.</summary>
    public bool ThumbnailCaptureBusy => Surface.ThumbnailCaptureBusy;

    /// <summary>
    /// Opens the thumbnail capture render pass on the current frame's command buffer and redirects the
    /// projection to a (w,h) target, so subsequent DrawPersistent* / glyph / textured draws land in the
    /// offscreen thumbnail target at thumbnail scale (page origin 0,0). MUST be called from the
    /// OnPreRenderPass hook (before the main render pass) and bracketed by <see cref="EndThumbnailCapture"/>.
    /// Returns false (and changes nothing) if the target isn't ready or a capture is already in flight.
    /// </summary>
    /// <param name="clearColor">
    /// What the target is cleared to before the capture draws — the page's paper. Explicit, like
    /// <see cref="BeginOffscreenFrame"/>'s, rather than assumed white: a consumer rendering a dark page
    /// gets ink that inverts over a sheet that does not, which reads as a bug in the ink.
    /// </param>
    public bool BeginThumbnailCapture(uint w, uint h, RGBAColor32 clearColor)
    {
        if (_currentCmd == VkCommandBuffer.Null || _inThumbnailCapture) return false;
        if (!Surface.BeginThumbnailCapturePass(_currentCmd, w, h, clearColor)) return false;
        // As the cached layer: the capture's pass has a shape of its own and draws with the set matching it.
        _savedThumbnailPipelines = _pipelines;
        _pipelines = MainPipelinesFor(Surface.ThumbnailPassHasDepth);

        _savedWidth = _width;
        _savedHeight = _height;
        _width = w;
        _height = h;
        // Refresh the cached screen-space projection matrix: glyph and textured-quad (image) draws
        // read _pushConstants, not _width/_height inline (only DrawPersistent* recompute inline), so
        // without this text and images would be projected at the swapchain scale into the thumbnail.
        UpdateProjection();
        // The capture's render area bounds its clips and depth clears, as BeginCachedLayer's does.
        _savedThumbnailRegion = _damageRegion;
        _damageRegion = (0, 0, (int)w, (int)h);
        // The command buffer is fresh this frame (reset in BeginFrame) but _lastBoundPipeline still
        // holds the previous frame's pipeline and isn't cleared until after the main BeginRenderPass.
        // Force a real bind on the first capture draw so we don't skip binding into an empty cmd.
        _lastBoundPipeline = VkPipeline.Null;
        _inThumbnailCapture = true;
        return true;
    }

    /// <summary>
    /// Closes the capture pass opened by <see cref="BeginThumbnailCapture"/>, records the readback
    /// copy, and restores the swapchain projection. The captured pixels become available
    /// (non-blocking, a couple of frames later) via <see cref="TryGetThumbnailCapture"/>.
    /// </summary>
    public void EndThumbnailCapture()
    {
        if (!_inThumbnailCapture) return;
        Surface.EndThumbnailCapturePassAndCopy(_currentCmd);
        _pipelines = _savedThumbnailPipelines;
        _width = _savedWidth;
        _height = _savedHeight;
        UpdateProjection(); // restore the swapchain-scale projection for the main render pass
        _damageRegion = _savedThumbnailRegion;
        _lastBoundPipeline = VkPipeline.Null; // main render pass will rebind from scratch
        _inThumbnailCapture = false;
    }

    private (int X, int Y, int W, int H) _savedThumbnailRegion;

    /// <summary>
    /// Fetches the most recent finished capture (RGBA, top-to-bottom rows). Call once per frame (e.g.
    /// from OnPreFlush). Returns false if none is ready.
    /// </summary>
    public bool TryGetThumbnailCapture(out byte[] rgba, out int width, out int height)
        => Surface.TryGetThumbnailReadback(out rgba, out width, out height);

    /// <summary>
    /// Offscreen equivalent of <see cref="BeginFrame"/>. Requires the backing context was
    /// created via <see cref="VulkanContext.CreateOffscreen"/>. Orchestrates the same font
    /// atlas + pre-render-pass callbacks as the swapchain path so consumers (VectorPageRenderer
    /// etc.) don't need to know which mode they're in.
    /// </summary>
    public bool BeginOffscreenFrame(RGBAColor32 clearColor)
    {
        LastPreFlushMs = 0;
        LastPreRenderPassMs = 0;
        RebuildAtlasesAfterTrim();
        ForgetCachedLayer();
        // The pre-render hook may record a cached layer or a thumbnail, which draw on the depth shape
        // themselves (BeginCachedLayer, BeginThumbnailCapture); the main pass's set is chosen below, once
        // the context has taken the target to the shape it is to have this frame.
        _currentCmd = Surface.BeginOffscreenFrame();
        _pipelines = MainPipelinesFor(Surface.MainPassHasDepth);
        if (_currentCmd == VkCommandBuffer.Null) return false;

        ResetClipStack();   // fresh command buffer, same as BeginFrame

        _fontAtlas?.BeginFrame();
        _sdfFontAtlas?.BeginFrame();
        _sdfFontAtlasLarge?.BeginFrame();
        InvokePreFlush();
        _fontAtlas?.Flush(_currentCmd);
        _sdfFontAtlas?.Flush(_currentCmd);
        _sdfFontAtlasLarge?.Flush(_currentCmd);
        _slugGlyphStore?.RecordUploads(_currentCmd);

        InvokePreRenderPass();

        var single = BeginMainPassPipelines(Surface.MainPassHasDepth);
        Surface.BeginOffscreenRenderPass(_currentCmd,
            clearColor.Red / 255f, clearColor.Green / 255f, clearColor.Blue / 255f, clearColor.Alpha / 255f, single);
        // The whole target is the paintable area of an offscreen frame. It used to go unset here, so a
        // clip popped to empty mid-frame reset the scissor to whatever the field held — nothing, on a
        // context that had never begun a swapchain frame.
        _damageRegion = (0, 0, (int)_width, (int)_height);
        _scissor = new VkRect2D(0, 0, _width, _height);
        _lastBoundPipeline = VkPipeline.Null; // fresh command buffer — nothing is bound
        return true;
    }

    /// <summary>Ends the offscreen frame; pair with <see cref="BeginOffscreenFrame"/>. No present.</summary>
    public void EndOffscreenFrame()
    {
        Surface.EndOffscreenFrame(_currentCmd);
        RestPipelines();
    }

    /// <summary>
    /// The size this renderer lays out and projects to once a swapchain has been built: the
    /// swapchain's own extent, which the surface may have chosen over the size that was asked for
    /// (see <see cref="VulkanContext.ChooseSwapchainExtent"/>); the requested size only where there is
    /// no swapchain extent to go by (an offscreen context).
    /// </summary>
    internal static (uint Width, uint Height) SizeAfterSwapchainBuild(
        uint swapchainWidth, uint swapchainHeight, uint requestedWidth, uint requestedHeight)
        => swapchainWidth > 0 && swapchainHeight > 0
            ? (swapchainWidth, swapchainHeight)
            : (requestedWidth, requestedHeight);

    // After the swapchain is (re)built: lay out and project to the size it was actually built at.
    private void AdoptSwapchainSize(uint requestedWidth, uint requestedHeight)
        => (_width, _height) = SizeAfterSwapchainBuild(
            Surface.SwapchainWidth, Surface.SwapchainHeight, requestedWidth, requestedHeight);

    public override void Resize(uint width, uint height)
    {
        Surface.RecreateSwapchain(width, height);
        AdoptSwapchainSize(width, height);
        UpdateProjection();
    }

    /// <summary>
    /// Rebuild the swapchain against a NEW presentation surface. Android destroys the native surface
    /// when the app is backgrounded and hands back a fresh one on foreground, so the old swapchain and
    /// surface are dead on return. <paramref name="recreateSurface"/> must create the replacement (the
    /// window destroys the old handle and returns the new one); it runs AFTER the old swapchain is torn
    /// down and BEFORE the new one binds. Bounded-drain, no vkDeviceWaitIdle (see
    /// <see cref="VulkanContext.PrepareForSurfaceLoss"/>).
    /// </summary>
    public void RecreateForNewSurface(Func<VkSurfaceKHR> recreateSurface, uint width, uint height)
    {
        Surface.PrepareForSurfaceLoss();
        Surface.AdoptSurface(recreateSurface(), width, height);
        AdoptSwapchainSize(width, height);
        UpdateProjection();
    }

    /// <summary>
    /// Resize the offscreen render target (offscreen contexts only) and update the projection to
    /// match. Unlike <see cref="Resize"/> this rebuilds the single VkImage target, not a swapchain,
    /// and leaves the glyph atlases intact — for multi-page offscreen raster/export where pages
    /// differ in size but should share a warm atlas.
    /// </summary>
    public void ResizeOffscreen(uint width, uint height)
    {
        _width = width;
        _height = height;
        Surface.ResizeOffscreen(width, height);
        UpdateProjection();
    }

    /// <summary>
    /// Drop the current frame's command buffer reference and ask the underlying context to
    /// rebuild its sync objects and swapchain. Use from an outer try/catch when a Vulkan call
    /// (typically vkQueueSubmit/Present) throws mid-frame, so the next frame can start clean
    /// instead of hanging on a stuck fence from the failed submit.
    /// </summary>
    public void RecoverFromGpuError()
    {
        ForgetCachedLayer();
        _currentCmd = VkCommandBuffer.Null;
        _lastBoundPipeline = VkPipeline.Null;
        Surface.RecoverFromGpuError(_width, _height);
        AdoptSwapchainSize(_width, _height);
        UpdateProjection();
    }

    /// <summary>
    /// Declare this renderer's device abandoned, after the event loop has stopped waiting for a
    /// recovery task it can no longer account for. See <see cref="VulkanContext.Abandon"/>.
    /// </summary>
    public void AbandonDevice() => Surface.Abandon();

    /// <summary>
    /// Resolve a frame that was begun but will not reach <see cref="EndFrame"/>, so its fence and
    /// acquired image cannot leak into the next frame. See <see cref="VulkanContext.AbortFrame"/>.
    /// </summary>
    public void AbortFrame()
    {
        // Closed properly rather than forgotten: the aborted frame is still submitted, so its layer
        // pass must be ended in the command buffer, and the projection restored with it.
        EndCachedLayer();
        Surface.AbortFrame();
        _currentCmd = VkCommandBuffer.Null;
        _lastBoundPipeline = VkPipeline.Null;
    }

    /// <summary>Submission ledger for the wedge breadcrumb — whether the fence being waited on ever
    /// had work submitted under it. See <see cref="VulkanContext.SubmissionLedger"/>.</summary>
    public string SubmissionLedger => Surface.SubmissionLedger;

    /// <summary>Whether the last <see cref="EndFrame"/> put work on the queue; see <see cref="VulkanContext.LastFrameSubmitted"/>.</summary>
    public bool LastFrameSubmitted => Surface.LastFrameSubmitted;

    /// <summary>GPU time of the most recently completed frame; see <see cref="VulkanContext.LastGpuFrameMs"/>.</summary>
    public double LastGpuFrameMs => Surface.LastGpuFrameMs;

    /// <summary>CPU-side composition of the current frame's glyph-atlas activity. The event loop
    /// logs it when a fence sticks (the wedge breadcrumb) — a GPU hang leaves no readable GPU
    /// state, so this is the best available record of what the hung submission contained.</summary>
    public string GlyphAtlasBreadcrumb => _sdfFontAtlas is { } a ? $"sdf atlas: {a.FrameStats}" : "sdf atlas: n/a";

    private VulkanDevice.DeviceChurn _churnAtFrameStart;

    /// <summary>Device-object churn since the last frame that got past its fence wait — the second
    /// half of the wedge breadcrumb. The 2026-08-04 field wedge had the SDF atlas (the breadcrumb's
    /// only subsystem at the time) completely idle while buffers and image textures churned at
    /// fling rate; this line means the next report distinguishes those on its own.</summary>
    public string DeviceChurnBreadcrumb
    {
        get
        {
            var c = Surface.GraphicsDevice.ChurnCounters;
            var s = _churnAtFrameStart;
            return $"device churn since frame: buf +{c.BuffersCreated - s.BuffersCreated}/-{c.BuffersFreed - s.BuffersFreed} " +
                $"img +{c.ImagesCreated - s.ImagesCreated}/-{c.ImagesFreed - s.ImagesFreed} " +
                $"mem +{c.MemAllocs - s.MemAllocs}/-{c.MemFrees - s.MemFrees} " +
                $"(lifetime buf {c.BuffersCreated} img {c.ImagesCreated})";
        }
    }

    /// <summary>The base and large-tier SDF atlases, for the validation tests.</summary>
    internal VkSdfFontAtlas? BaseSdfAtlas => _sdfFontAtlas;
    internal VkSdfFontAtlas? LargeSdfAtlas => _sdfFontAtlasLarge;

    /// <summary>Per-tier SDF atlas residency (pages + glyphs) for the tiered-atlas A/B — the small
    /// tier, plus the large tier when it's enabled. Cheap; intended for DEBUG/diagnostic reads.</summary>
    public string SdfAtlasStats => _sdfFontAtlasLarge is { } lg
        ? $"small[{_sdfFontAtlas?.FrameStats}]  large[{lg.FrameStats}]"
        : $"single[{_sdfFontAtlas?.FrameStats}]";

    /// <summary>The base SDF tier's raster size (px). See <see cref="SdfLargeTierMinPx"/> for the
    /// tier-select threshold — the two coincide only when the host didn't raise the threshold.</summary>
    public float SdfBaseRasterSize => _sdfFontAtlas?.RasterSize ?? SdfFontAtlas.SdfRasterSize;

    /// <summary>The tier-select threshold (device px): an SDF batch whose on-screen fontSize exceeds
    /// this routes to the large tier (see BeginSdfGlyphBatch). Hosts that split prewarm by tier must
    /// compare against THIS so their split stays in lockstep with the tier-select.</summary>
    public float SdfLargeTierMinPx => _sdfLargeTierMinPx > 0f ? _sdfLargeTierMinPx : SdfBaseRasterSize;

    public override void FillRectangle(in RectInt rect, RGBAColor32 fillColor)
    {
        if (_pipelines is null) return;

        var api = Surface.DeviceApi;
        var x0 = (float)rect.UpperLeft.X;
        var y0 = (float)rect.UpperLeft.Y;
        var x1 = (float)rect.LowerRight.X;
        var y1 = (float)rect.LowerRight.Y;

        ReadOnlySpan<float> vertices =
        [
            x0, y0, x1, y0, x1, y1,
            x0, y0, x1, y1, x0, y1
        ];

        SetColor(fillColor);
        var offset = Surface.WriteVertices(vertices);
        if (offset == uint.MaxValue) return;

        BindPipeline(_pipelines.FlatPipeline);
        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, 6, 1, 0, 0);
    }

    // Scratch vertex accumulator for FillRectangles — reused across calls to avoid a per-call
    // allocation. Render-thread only, like all draw APIs.
    private readonly List<float> _rectScratch = new();

    // Scratch vertex accumulator for batched polylines (DrawPolyline / DrawPolylineDashed) — reused,
    // render-thread only, like _rectScratch.
    private readonly List<float> _polyScratch = new();

    public override void FillRectangles(ReadOnlySpan<(RectInt Rect, RGBAColor32 Color)> rectangles)
    {
        if (_pipelines is null || rectangles.IsEmpty) return;

        var api = Surface.DeviceApi;

        // Batch consecutive same-color rectangles into one vertex run + one draw. Draw order
        // is preserved (rectangles may overlap), so only ADJACENT runs merge — which already
        // collapses the common UI case (rows, grids, highlight sets) to a handful of draws
        // instead of bind+push+draw per rectangle.
        var start = 0;
        while (start < rectangles.Length)
        {
            var color = rectangles[start].Color;
            var end = start + 1;
            while (end < rectangles.Length && rectangles[end].Color == color)
                end++;

            _rectScratch.Clear();
            for (var i = start; i < end; i++)
            {
                var r = rectangles[i].Rect;
                var x0 = (float)r.UpperLeft.X;
                var y0 = (float)r.UpperLeft.Y;
                var x1 = (float)r.LowerRight.X;
                var y1 = (float)r.LowerRight.Y;
                // Float by float: a collection expression handed to AddRange is an array made for every rectangle.
                _rectScratch.Add(x0); _rectScratch.Add(y0);
                _rectScratch.Add(x1); _rectScratch.Add(y0);
                _rectScratch.Add(x1); _rectScratch.Add(y1);
                _rectScratch.Add(x0); _rectScratch.Add(y0);
                _rectScratch.Add(x1); _rectScratch.Add(y1);
                _rectScratch.Add(x0); _rectScratch.Add(y1);
            }

            SetColor(color);
            var offset = Surface.WriteVertices(CollectionsMarshal.AsSpan(_rectScratch));
            if (offset != uint.MaxValue)
            {
                BindPipeline(_pipelines.FlatPipeline);
                fixed (float* pPC = _pushConstants)
                    api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                        VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

                var buffer = Surface.VertexBuffer;
                var vkOffset = (ulong)offset;
                api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
                api.vkCmdDraw(_currentCmd, (uint)((end - start) * 6), 1, 0, 0);
            }

            start = end;
        }
    }

    /// <summary>
    /// Draws raw triangles via the FlatPipeline. Vertices are flat x,y pairs (2 floats per vertex,
    /// 3 vertices per triangle). All triangles share the same color.
    /// </summary>
    /// <remarks>
    /// One draw call, whatever the triangle count. The base fills a triangle a row at a time through
    /// FillRectangle, which here is a quad and a push-constant update per scanline — so a 12px
    /// arrowhead costs a dozen draws instead of one, and anything taller (a filled chart area, a
    /// polygon) scales with its height where this stays flat.
    /// </remarks>
    public override void DrawTriangles(ReadOnlySpan<float> vertices, RGBAColor32 color)
    {
        if (_pipelines is null || vertices.Length < 6) return;

        var api = Surface.DeviceApi;
        var vertexCount = (uint)(vertices.Length / 2);

        SetColor(color);
        var offset = Surface.WriteVertices(vertices);
        if (offset == uint.MaxValue) return;

        BindPipeline(_pipelines.FlatPipeline);
        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, vertexCount, 1, 0, 0);
    }

    /// <summary>
    /// Draws triangles with a custom origin and scale (e.g. for tiled/paged rendering).
    /// Builds a combined projection so vertices stay in their original coordinate space.
    /// NOTE: this builds its own screen-space projection inline and does NOT honour
    /// <see cref="ContentTransform"/> (tiled/paged capture runs at the surface's native orientation).
    /// </summary>
    public void DrawTrianglesTransformed(ReadOnlySpan<float> vertices, RGBAColor32 color,
        float originX, float originY, float scale)
    {
        if (_pipelines is null || vertices.Length < 6) return;

        var api = Surface.DeviceApi;
        var vertexCount = (uint)(vertices.Length / 2);

        var offset = Surface.WriteVertices(vertices);
        if (offset == uint.MaxValue) return;

        Span<float> pc = stackalloc float[21];
        var w = (float)_width;
        var h = (float)_height;
        pc[0]  = 2f * scale / w;
        pc[5]  = 2f * scale / h;
        pc[10] = -1f;
        pc[12] = 2f * originX / w - 1f;
        pc[13] = 2f * originY / h - 1f;
        pc[15] = 1f;
        pc[16] = color.Red / 255f;
        pc[17] = color.Green / 255f;
        pc[18] = color.Blue / 255f;
        pc[19] = color.Alpha / 255f;

        BindPipeline(_pipelines.FlatPipeline);
        fixed (float* pPC = pc)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, vertexCount, 1, 0, 0);
    }

    /// <summary>
    /// Draws triangles from a persistent GPU buffer with a custom origin and scale.
    /// No frame-allocator usage — the buffer is pre-uploaded and reused across frames.
    /// </summary>
    public void DrawPersistentTriangles(Vortice.Vulkan.VkBuffer buffer, uint byteOffset, uint vertexCount,
        RGBAColor32 color, float originX, float originY, float scale,
        VkPipeline? pipelineOverride = null)
    {
        if (_pipelines is null || vertexCount < 3) return;

        var api = Surface.DeviceApi;

        Span<float> pc = stackalloc float[21];
        var w = (float)_width;
        var h = (float)_height;
        pc[0]  = 2f * scale / w;
        pc[5]  = 2f * scale / h;
        pc[10] = -1f;
        pc[12] = 2f * originX / w - 1f;
        pc[13] = 2f * originY / h - 1f;
        pc[15] = 1f;
        pc[16] = color.Red / 255f;
        pc[17] = color.Green / 255f;
        pc[18] = color.Blue / 255f;
        pc[19] = color.Alpha / 255f;

        BindPipeline(pipelineOverride ?? _pipelines.FlatPipeline);
        fixed (float* pPC = pc)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        var vkOffset = (ulong)byteOffset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, vertexCount, 1, 0, 0);
    }

    /// <summary>Triangles in each round cap the stroke shader builds (its <c>kCapTriangles</c>).</summary>
    public const int StrokeRoundCapTriangles = 8;

    /// <summary>
    /// Draws stroke segments from a persistent GPU buffer with a custom origin and scale.
    /// No frame-allocator usage — the buffer is pre-uploaded and reused across frames.
    /// </summary>
    /// <param name="segmentCount">The number of INSTANCES: one per line segment, each 4 floats (P0.xy, P1.xy) at <paramref name="byteOffset"/>. The six quad vertices are expanded from gl_VertexIndex in the shader.</param>
    /// <param name="roundCaps">Give every segment a round cap at each end, built in the vertex shader from
    /// the vertex index alone, so nothing is stored for them. Two segments meeting at a point cap it twice,
    /// which covers a round join, so a polyline that is round-capped and round-joined needs nothing but
    /// its segments. False draws the bare quads, the same six vertices a segment always had.</param>
    public void DrawPersistentStrokes(Vortice.Vulkan.VkBuffer buffer, uint byteOffset, uint segmentCount,
        RGBAColor32 color, float originX, float originY, float scale, float halfWidth, bool roundCaps = false)
    {
        if (_pipelines is null || segmentCount < 1) return;

        var api = Surface.DeviceApi;

        Span<float> pc = stackalloc float[21];
        var w = (float)_width;
        var h = (float)_height;
        pc[0]  = 2f * scale / w;
        pc[5]  = 2f * scale / h;
        pc[10] = -1f;
        pc[12] = 2f * originX / w - 1f;
        pc[13] = 2f * originY / h - 1f;
        pc[15] = 1f;
        pc[16] = color.Red / 255f;
        pc[17] = color.Green / 255f;
        pc[18] = color.Blue / 255f;
        pc[19] = color.Alpha / 255f;
        pc[20] = halfWidth;

        BindPipeline(_pipelines.StrokePipeline);
        fixed (float* pPC = pc)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        var vkOffset = (ulong)byteOffset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        // 6 vertices (the quad) per instance, one instance per segment, and with round caps a fan of
        // StrokeRoundCapTriangles triangles at each end after them.
        var vertexCount = roundCaps ? 6u + 2u * 3u * StrokeRoundCapTriangles : 6u;
        api.vkCmdDraw(_currentCmd, vertexCount, segmentCount, 0, 0);
    }

    /// <summary>
    /// Draws stroke segments via the StrokePipeline with a custom origin and scale.
    /// Segment data is 4 floats each (P0.xy, P1.xy); each segment is one instance of the 6-vertex quad.
    /// </summary>
    public void DrawStrokeSegments(ReadOnlySpan<float> segmentData, RGBAColor32 color,
        float originX, float originY, float scale, float halfWidth)
    {
        if (_pipelines is null || segmentData.Length < 4) return;

        var api = Surface.DeviceApi;
        var segmentCount = (uint)(segmentData.Length / 4);

        var offset = Surface.WriteVertices(segmentData);
        if (offset == uint.MaxValue) return;

        Span<float> pc = stackalloc float[21];
        var w = (float)_width;
        var h = (float)_height;
        pc[0]  = 2f * scale / w;
        pc[5]  = 2f * scale / h;
        pc[10] = -1f;
        pc[12] = 2f * originX / w - 1f;
        pc[13] = 2f * originY / h - 1f;
        pc[15] = 1f;
        pc[16] = color.Red / 255f;
        pc[17] = color.Green / 255f;
        pc[18] = color.Blue / 255f;
        pc[19] = color.Alpha / 255f;
        pc[20] = halfWidth;

        BindPipeline(_pipelines.StrokePipeline);
        fixed (float* pPC = pc)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        // 6 vertices (the quad) per instance, one instance per segment.
        api.vkCmdDraw(_currentCmd, 6, segmentCount, 0, 0);
    }

    /// <summary>
    /// Draws a textured quad using the PagePipeline (pass-through, no glyph color detection).
    /// The texture must have its own VkDescriptorSet from VkTexture.
    /// </summary>
    public void DrawTexture(VkDescriptorSet textureSet, float x, float y, float w, float h)
    {
        DrawTextureRegion(textureSet, x, y, w, h, 0f, 0f, 1f, 1f);
    }

    /// <summary>
    /// Draws a texture mapped to an arbitrary quad defined by 4 corners.
    /// Corners are: (x0,y0)=image origin, (x1,y1)=right edge, (x2,y2)=bottom edge, (x3,y3)=far corner.
    /// UV mapping: (0,0) at (x0,y0), (1,0) at (x1,y1), (0,1) at (x2,y2), (1,1) at (x3,y3).
    /// </summary>
    public void DrawTexturedQuad(VkDescriptorSet textureSet,
        float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3)
        => DrawTexturedQuadRegion(textureSet, x0, y0, x1, y1, x2, y2, x3, y3, 0f, 0f, 1f, 1f);

    /// <summary>
    /// Draws a SUB-REGION of a texture mapped to an arbitrary quad — <see cref="DrawTexturedQuad"/>
    /// with the UV rectangle spelled out instead of assumed to be the whole texture. Corners keep
    /// the same meaning: (x0,y0)=image origin, (x1,y1)=right edge, (x2,y2)=bottom edge,
    /// (x3,y3)=far corner, now mapping to (u0,v0)…(u1,v1).
    /// <para>
    /// This is what lets many small images share one atlas texture: each draws its own sub-rect off
    /// a single descriptor set, so the per-image descriptor set / sampler / allocation disappears.
    /// </para>
    /// </summary>
    public void DrawTexturedQuadRegion(VkDescriptorSet textureSet,
        float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3,
        float u0, float v0, float u1, float v1)
    {
        if (_pipelines is null) return;

        var api = Surface.DeviceApi;

        ReadOnlySpan<float> vertices =
        [
            x0, y0, u0, v0,  // image origin
            x1, y1, u1, v0,  // right edge
            x3, y3, u1, v1,  // far corner
            x0, y0, u0, v0,  // image origin
            x3, y3, u1, v1,  // far corner
            x2, y2, u0, v1   // bottom edge
        ];

        _pushConstants[16] = 1f;
        _pushConstants[17] = 1f;
        _pushConstants[18] = 1f;
        _pushConstants[19] = 1f;

        var offset = Surface.WriteVertices(vertices);
        if (offset == uint.MaxValue) return;

        BindPipeline(_pipelines.PagePipeline);

        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        api.vkCmdBindDescriptorSets(_currentCmd, VkPipelineBindPoint.Graphics,
            Surface.PipelineLayout, 0, 1, &textureSet, 0, null);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, 6, 1, 0, 0);
    }

    // Vertex scratch for DrawTexturedQuadRegions: grown to the largest run, kept for the renderer's life.
    private float[] _texturedQuadScratch = [];

    /// <summary>
    /// <see cref="DrawTexturedQuadRegion"/> for many quads off ONE texture in one draw: the vertices of
    /// every quad go into the ring together, then one bind and one <c>vkCmdDraw</c>. A sheet built from
    /// thousands of raster strips packed into an image atlas otherwise pays a descriptor bind and a draw
    /// for each strip. Each quad paints after the one before it, as separate calls would.
    /// </summary>
    public void DrawTexturedQuadRegions(VkDescriptorSet textureSet, ReadOnlySpan<TexturedQuad> quads)
    {
        if (_pipelines is null || quads.IsEmpty) return;
        if (quads.Length == 1)
        {
            ref readonly var q = ref quads[0];
            DrawTexturedQuadRegion(textureSet, q.X0, q.Y0, q.X1, q.Y1, q.X2, q.Y2, q.X3, q.Y3, q.U0, q.V0, q.U1, q.V1);
            return;
        }

        var api = Surface.DeviceApi;
        var floats = quads.Length * 24;
        if (_texturedQuadScratch.Length < floats) _texturedQuadScratch = new float[Math.Max(floats, _texturedQuadScratch.Length * 2)];
        var v = _texturedQuadScratch.AsSpan(0, floats);
        for (var i = 0; i < quads.Length; i++)
        {
            ref readonly var q = ref quads[i];
            var o = v.Slice(i * 24, 24);
            // The same two triangles DrawTexturedQuadRegion writes.
            o[0] = q.X0; o[1] = q.Y0; o[2] = q.U0; o[3] = q.V0;
            o[4] = q.X1; o[5] = q.Y1; o[6] = q.U1; o[7] = q.V0;
            o[8] = q.X3; o[9] = q.Y3; o[10] = q.U1; o[11] = q.V1;
            o[12] = q.X0; o[13] = q.Y0; o[14] = q.U0; o[15] = q.V0;
            o[16] = q.X3; o[17] = q.Y3; o[18] = q.U1; o[19] = q.V1;
            o[20] = q.X2; o[21] = q.Y2; o[22] = q.U0; o[23] = q.V1;
        }

        _pushConstants[16] = 1f;
        _pushConstants[17] = 1f;
        _pushConstants[18] = 1f;
        _pushConstants[19] = 1f;

        var offset = Surface.WriteVertices(v);
        if (offset == uint.MaxValue) return;

        BindPipeline(_pipelines.PagePipeline);

        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        api.vkCmdBindDescriptorSets(_currentCmd, VkPipelineBindPoint.Graphics,
            Surface.PipelineLayout, 0, 1, &textureSet, 0, null);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, (uint)(quads.Length * 6), 1, 0, 0);
    }

    /// <summary>
    /// <see cref="DrawTexturedQuad"/> through <see cref="VkPipelineSet.MaskedPipeline"/>: the drawn
    /// texture's alpha is multiplied by a coverage mask sampled at the same UV. Takes a set from
    /// <see cref="VkTexture.CreateMaskedDescriptorSet"/>, which binds both.
    /// </summary>
    /// <remarks>
    /// The mask is sampled in the TEXTURE's UV space, not the quad's, so it needs no relation to the
    /// quad's size or shape and may be a fraction of the texture's resolution -- which is the point,
    /// since a mask that had to match the texture pixel for pixel would cost what baking it into the
    /// texture's alpha costs.
    /// </remarks>
    public void DrawMaskedQuad(VkDescriptorSet maskedSet,
        float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3)
    {
        if (_pipelines is null) return;

        var api = Surface.DeviceApi;

        ReadOnlySpan<float> vertices =
        [
            x0, y0, 0f, 0f,  // image origin
            x1, y1, 1f, 0f,  // right edge
            x3, y3, 1f, 1f,  // far corner
            x0, y0, 0f, 0f,  // image origin
            x3, y3, 1f, 1f,  // far corner
            x2, y2, 0f, 1f   // bottom edge
        ];

        _pushConstants[16] = 1f;
        _pushConstants[17] = 1f;
        _pushConstants[18] = 1f;
        _pushConstants[19] = 1f;

        var offset = Surface.WriteVertices(vertices);
        if (offset == uint.MaxValue) return;

        BindPipeline(_pipelines.MaskedPipeline);

        // The MASKED layout throughout: the set has two bindings, and pushing or binding through the
        // single-sampler layout is a layout mismatch rather than a wrong picture.
        var layout = Surface.MaskedPipelineLayout;
        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, layout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        api.vkCmdBindDescriptorSets(_currentCmd, VkPipelineBindPoint.Graphics,
            layout, 0, 1, &maskedSet, 0, null);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, 6, 1, 0, 0);
    }

    /// <summary>
    /// Draws a sub-region of a texture using the PagePipeline.
    /// UV coordinates specify which part of the texture to sample.
    /// </summary>
    public void DrawTextureRegion(VkDescriptorSet textureSet, float x, float y, float w, float h,
        float u0, float v0, float u1, float v1)
    {
        if (_pipelines is null) return;

        var api = Surface.DeviceApi;

        var x0 = x;
        var y0 = y;
        var x1 = x + w;
        var y1 = y + h;

        ReadOnlySpan<float> vertices =
        [
            x0, y0, u0, v0,
            x1, y0, u1, v0,
            x1, y1, u1, v1,
            x0, y0, u0, v0,
            x1, y1, u1, v1,
            x0, y1, u0, v1
        ];

        // Set color to white so push constants are valid (PagePipeline ignores it, but layout expects 84 bytes)
        _pushConstants[16] = 1f;
        _pushConstants[17] = 1f;
        _pushConstants[18] = 1f;
        _pushConstants[19] = 1f;

        var offset = Surface.WriteVertices(vertices);
        if (offset == uint.MaxValue) return;

        BindPipeline(_pipelines.PagePipeline);

        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        api.vkCmdBindDescriptorSets(_currentCmd, VkPipelineBindPoint.Graphics,
            Surface.PipelineLayout, 0, 1, &textureSet, 0, null);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, 6, 1, 0, 0);
    }

    // 128-byte push block of the HDR image pipeline: proj (16 floats, copied from _pushConstants), the three rows of
    // the primaries matrix as vec4s, then (source peak, NitsScale, display peak in scRGB, unused). Allocated on the
    // first HDR draw, so a renderer that never draws one holds nothing for it.
    private float[]? _hdrPushConstants;

    /// <summary>
    /// Draws a float texture (<see cref="VkTexture.CreateFromRgbaFloat"/>) of scene-linear light into the rectangle,
    /// tone-mapped for the SDR target of today's swapchain: primaries converted to BT.709
    /// (<see cref="HdrColor.ToBt709"/>), a per-channel roll-off to the target's white (<see cref="HdrColor.ToneMap"/>)
    /// and the sRGB encode (<see cref="HdrColor.SrgbInverseEotf"/>), in <c>hdrimage.frag</c>. Alpha is the texture's,
    /// straight, blended as the other image draws do.
    /// <para>
    /// Costs nothing until it is called: the pipeline (<see cref="VkPipelineSet.GetHdrImagePipeline"/>) and its
    /// layout are built on the first draw, for the pass shape open at that moment, and no existing pipeline, pass
    /// or descriptor changes.
    /// </para>
    /// <para>
    /// On a context presenting scRGB (<see cref="VulkanContext.HdrActive"/>), in the main pass, the image is not
    /// tone-mapped: it is queued for the composite, which draws it as scRGB (scaled by 203/80, primaries converted,
    /// clamped to <see cref="VulkanContext.HdrPeakScRgb"/>, <c>sourcePeakNits</c> unused) in the order drawn, beneath
    /// the whole SDR layer, with the clip in force. Here the draw clears its rectangle (within the clip) to alpha 0 in
    /// the SDR layer, so what was drawn before it in that rectangle is covered and what is drawn after it lies over it
    /// (an image with alpha below 1 shows black, not the earlier drawing, through its transparency). The composite is
    /// not preserved from frame to frame, so every frame must draw every HDR image it shows. In a cached layer or a
    /// thumbnail capture (8-bit passes) it is the tone-mapped draw whatever the context presents.
    /// </para>
    /// </summary>
    /// <param name="texture">A float texture; its RGB is linear light in units of <paramref name="referenceWhiteNits"/>.</param>
    /// <param name="x">Left edge in pixels.</param>
    /// <param name="y">Top edge in pixels.</param>
    /// <param name="w">Width in pixels.</param>
    /// <param name="h">Height in pixels.</param>
    /// <param name="primaries">Primaries of the texture's RGB.</param>
    /// <param name="sourcePeakNits">The brightest the image gets, in cd/m²: what the tone curve maps to the
    /// target's white. At or below <paramref name="referenceWhiteNits"/> the curve is the identity.</param>
    /// <param name="referenceWhiteNits">The luminance in cd/m² that a texture value of 1.0 stands for
    /// (<see cref="HdrColor.ReferenceWhiteNits"/>, BT.2408).</param>
    public void DrawHdrImage(VkTexture texture, float x, float y, float w, float h,
        HdrPrimaries primaries = HdrPrimaries.Bt709, float sourcePeakNits = 1000f,
        float referenceWhiteNits = HdrColor.ReferenceWhiteNits)
    {
        ArgumentNullException.ThrowIfNull(texture);
        if (_pipelines is null) return;

        var api = Surface.DeviceApi;

        ReadOnlySpan<float> vertices =
        [
            x, y, 0f, 0f,
            x + w, y, 1f, 0f,
            x + w, y + h, 1f, 1f,
            x, y, 0f, 0f,
            x + w, y + h, 1f, 1f,
            x, y + h, 0f, 1f
        ];

        var offset = Surface.WriteVertices(vertices);
        if (offset == uint.MaxValue) return;

        // On an HDR frame of the main target (the context presents scRGB, VulkanContext.HdrActive) the image is queued
        // for the composite, which draws it scRGB beneath the SDR layer; anywhere else (an SDR context, a cached layer,
        // a thumbnail capture, all 8-bit) it is the tone-mapped draw below.
        var toComposite = Surface.HdrActive && !_inCachedLayer && !_inThumbnailCapture;
        // Always the SDR (tone-mapped) output unless queued; an scRGB target selects GetHdrImagePipeline(true).
        if (!toComposite)
            BindPipeline(_pipelines.GetHdrImagePipeline(scRgbOutput: false));

        var pc = _hdrPushConstants ??= new float[(int)(VulkanDevice.HdrImagePushBytes / sizeof(float))];
        Array.Copy(_pushConstants, pc, 16);
        var m = HdrColor.ToBt709(primaries);
        for (var row = 0; row < 3; row++)
        {
            pc[16 + row * 4] = m[row * 3];
            pc[16 + row * 4 + 1] = m[row * 3 + 1];
            pc[16 + row * 4 + 2] = m[row * 3 + 2];
            pc[16 + row * 4 + 3] = 0f;
        }
        pc[28] = HdrColor.Headroom(sourcePeakNits, referenceWhiteNits);
        pc[29] = HdrColor.NitsScale(referenceWhiteNits);
        // The display's peak in scRGB, which only the scRGB output reads (HdrColor.ClampToPeak).
        pc[30] = toComposite ? Surface.HdrPeakScRgb : 0f;
        pc[31] = 0f;

        if (toComposite)
        {
            Surface.QueueHdrImage(Surface.VertexBuffer, offset, texture.DescriptorSet, _scissor, pc);
            PunchHdrHole(x, y, w, h);
            return;
        }

        var layout = Surface.GraphicsDevice.HdrImagePipelineLayout;
        fixed (float* pPC = pc)
            api.vkCmdPushConstants(_currentCmd, layout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, VulkanDevice.HdrImagePushBytes, pPC);

        var textureSet = texture.DescriptorSet;
        api.vkCmdBindDescriptorSets(_currentCmd, VkPipelineBindPoint.Graphics,
            layout, 0, 1, &textureSet, 0, null);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, 6, 1, 0, 0);
    }

    // Clears the image's rectangle, within the clip, to alpha 0 in the SDR layer, so the composite shows the queued HDR
    // image through it and everything drawn after it lies over it. vkCmdClearAttachments ignores the scissor, so the
    // rectangle is intersected with it here, and a rectangle that ends mid-pixel takes the pixel (as the damage region does).
    private void PunchHdrHole(float x, float y, float w, float h)
    {
        var x0 = Math.Max((int)MathF.Floor(MathF.Min(x, x + w)), _scissor.offset.x);
        var y0 = Math.Max((int)MathF.Floor(MathF.Min(y, y + h)), _scissor.offset.y);
        var x1 = Math.Min((int)MathF.Ceiling(MathF.Max(x, x + w)), _scissor.offset.x + (int)_scissor.extent.width);
        var y1 = Math.Min((int)MathF.Ceiling(MathF.Max(y, y + h)), _scissor.offset.y + (int)_scissor.extent.height);
        if (x1 <= x0 || y1 <= y0) return;

        VkClearAttachment attachment = new() { aspectMask = VkImageAspectFlags.Color, colorAttachment = 0 };
        attachment.clearValue.color = new VkClearColorValue(0f, 0f, 0f, 0f);
        VkClearRect rect = new()
        {
            rect = new VkRect2D(x0, y0, (uint)(x1 - x0), (uint)(y1 - y0)),
            baseArrayLayer = 0,
            layerCount = 1
        };
        Surface.DeviceApi.vkCmdClearAttachments(_currentCmd, 1, &attachment, 1, &rect);
    }

    /// <summary>
    /// Sets the scissor rect for clipping. Call ResetScissor to restore to full viewport.
    /// </summary>
    public void SetScissor(int x, int y, uint w, uint h)
    {
        var api = Surface.DeviceApi;
        VkRect2D scissor = new(x, y, w, h);
        api.vkCmdSetScissor(_currentCmd, 0, scissor);
        _scissor = scissor;
    }

    // The scissor in force on the command buffer, which only an HDR image draw reads (to replay it against the composite
    // and to bound the hole it punches). Set by every SetScissor and by the pass begins.
    private VkRect2D _scissor;

    /// <summary>
    /// Resets the scissor rect to the full viewport.
    /// </summary>
    public void ResetScissor()
    {
        // The damaged region, not the whole surface: it is the OUTERMOST clip for the frame, so
        // popping every clip returns here rather than opening painting back up to the full window.
        SetScissor(_damageRegion.X, _damageRegion.Y, (uint)_damageRegion.W, (uint)_damageRegion.H);
    }

    // The region this frame is allowed to paint, in surface pixels. The full surface for an
    // ordinary frame; the accumulated damage for a partial one. Every clip intersects with it, so a
    // widget that clips to its own pane cannot paint outside the damage even though it knows
    // nothing about it.
    private (int X, int Y, int W, int H) _damageRegion;

    /// <summary>Declares a damaged rect for the frame about to be drawn, in surface pixels.</summary>
    public void AddFrameDamage(float x, float y, float width, float height)
        => Surface.AddFrameDamage(x, y, width, height);

    /// <summary>Declares that the whole surface must be repainted. The safe answer.</summary>
    public void MarkFullFrameDamage() => Surface.MarkFullFrameDamage();

    /// <summary>Whether the frame just begun is confined to a damaged region.</summary>
    public bool LastFrameWasPartial => Surface.LastFrameWasPartial;

    // DIR.Lib's clip stack → Vulkan scissor. The base owns the nesting and hands down one absolute
    // region already intersected with its parents, which is exactly what vkCmdSetScissor takes; the
    // rect arrives normalized too, so there is nothing to order here.
    protected override void ApplyClip(in DIR.Lib.RectInt rect)
    {
        // Intersected with the frame's damaged region. DIR.Lib has already intersected this rect
        // with its parent clips, but it knows nothing about damage -- so a widget clipping to its own
        // pane would otherwise paint the whole pane on a frame that only needed a status bar.
        var x = Math.Max(rect.UpperLeft.X, _damageRegion.X);
        var y = Math.Max(rect.UpperLeft.Y, _damageRegion.Y);
        var right = Math.Min(rect.UpperLeft.X + rect.Width, _damageRegion.X + _damageRegion.W);
        var bottom = Math.Min(rect.UpperLeft.Y + rect.Height, _damageRegion.Y + _damageRegion.H);
        SetScissor(x, y, (uint)Math.Max(0, right - x), (uint)Math.Max(0, bottom - y));
    }

    protected override void ClearClip() => ResetScissor();

    /// <summary>
    /// Pre-warms a glyph in the font atlas so it's available in the current frame's flush.
    /// Call this from OnPreFlush to avoid 1-frame text flicker when font sizes change.
    /// </summary>
    public void PreWarmGlyph(string fontPath, float fontSize, System.Text.Rune character, int charCode = -1, GlyphMapHint hint = GlyphMapHint.Auto)
    {
        _fontAtlas?.GetGlyph(fontPath, fontSize, character, charCode: charCode, hint: hint);
    }

    /// <summary>
    /// GID-direct <see cref="PreWarmGlyph"/>: pre-warms a bitmap-atlas glyph by a pre-resolved
    /// identity (glyph id, or PostScript name for Type1) — the companion to
    /// <see cref="AddBatchedGlyphAtBaselineByGid"/> the same way <see cref="PreWarmSdfGlyphByGid"/>
    /// pairs with the SDF ByGid draw endpoints.
    /// </summary>
    public void PreWarmGlyphByGid(string fontPath, float fontSize, uint gid, string? type1Name = null)
    {
        _fontAtlas?.GetGlyphByGid(fontPath, fontSize, gid, type1Name);
    }

    /// <summary>
    /// Draws a single glyph at the exact ink position.
    /// Supports CID subset fonts via charCode for glyph index lookup.
    /// <para>
    /// <paramref name="xScale"/> stretches the rendered quad along the writing direction
    /// only. The atlas glyph itself remains at the uniform <paramref name="fontSize"/>
    /// rasterization — we just scale the output quad's writing-axis vertex offsets.
    /// </para>
    /// </summary>
    public void DrawSingleGlyph(string fontPath, float fontSize, System.Text.Rune character,
        int charCode, RGBAColor32 color, float inkX, float inkY,
        float rotation = 0f, GlyphMapHint hint = GlyphMapHint.Auto,
        float xScale = 1f)
    {
        if (_pipelines is null || _fontAtlas is null) return;

        var glyph = _fontAtlas.GetGlyph(fontPath, fontSize, character, skipUnflushed: true, charCode: charCode, hint: hint);
        if (glyph.Width == 0) return;

        var api = Surface.DeviceApi;

        // Scale glyph metrics when rasterized at a capped size (e.g., 128px max)
        var glyphScale = VkFontAtlas.GetGlyphScale(fontSize);
        var w = glyph.Width * glyphScale * xScale;
        var h = glyph.Height * glyphScale;

        // Build glyph quad — rotated or axis-aligned
        Span<float> verts = stackalloc float[24];
        if (MathF.Abs(rotation) < 0.01f)
        {
            // Fast path: axis-aligned (no trig needed for ~99% of text)
            var gx1 = inkX + w;
            var gy1 = inkY + h;
            verts[0] = inkX; verts[1] = inkY; verts[2] = glyph.U0; verts[3] = glyph.V0;
            verts[4] = gx1;  verts[5] = inkY; verts[6] = glyph.U1; verts[7] = glyph.V0;
            verts[8] = gx1;  verts[9] = gy1;  verts[10] = glyph.U1; verts[11] = glyph.V1;
            verts[12] = inkX; verts[13] = inkY; verts[14] = glyph.U0; verts[15] = glyph.V0;
            verts[16] = gx1;  verts[17] = gy1;  verts[18] = glyph.U1; verts[19] = glyph.V1;
            verts[20] = inkX; verts[21] = gy1;  verts[22] = glyph.U0; verts[23] = glyph.V1;
        }
        else
        {
            // Rotated quad: right = advance direction, down = perpendicular
            var cosA = MathF.Cos(rotation);
            var sinA = MathF.Sin(rotation);
            var rx = cosA * w;  var ry = sinA * w;   // "right" vector (advance dir)
            var ddx = -sinA * h; var ddy = cosA * h;  // "down" vector (perpendicular)

            var trx = inkX + rx;      var try_ = inkY + ry;
            var blx = inkX + ddx;     var bly = inkY + ddy;
            var brx = inkX + rx + ddx; var bry = inkY + ry + ddy;

            verts[0] = inkX; verts[1] = inkY; verts[2] = glyph.U0; verts[3] = glyph.V0;
            verts[4] = trx;  verts[5] = try_; verts[6] = glyph.U1; verts[7] = glyph.V0;
            verts[8] = brx;  verts[9] = bry;  verts[10] = glyph.U1; verts[11] = glyph.V1;
            verts[12] = inkX; verts[13] = inkY; verts[14] = glyph.U0; verts[15] = glyph.V0;
            verts[16] = brx;  verts[17] = bry;  verts[18] = glyph.U1; verts[19] = glyph.V1;
            verts[20] = blx;  verts[21] = bly;  verts[22] = glyph.U0; verts[23] = glyph.V1;
        }
        ReadOnlySpan<float> vertices = verts;

        SetColor(color);
        _pushConstants[20] = glyph.IsColored ? 1f : 0f;
        var vertOffset = Surface.WriteVertices(vertices);
        if (vertOffset == uint.MaxValue) return;

        BindPipeline(_pipelines.TexturedPipeline);

        var descriptorSet = _fontAtlas!.DescriptorSet;
        api.vkCmdBindDescriptorSets(_currentCmd, VkPipelineBindPoint.Graphics,
            Surface.PipelineLayout, 0, 1, &descriptorSet, 0, null);

        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)vertOffset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, 6, 1, 0, 0);
    }

    /// <summary>
    /// Draw a glyph positioned at the text baseline (not ink-top).
    /// Computes ink-top from baseline using the glyph's FreeType bearing.
    /// Use this when the caller provides baseline coordinates (e.g., PDF.Lib parser).
    /// </summary>
    public void DrawGlyphAtBaseline(string fontPath, float fontSize, System.Text.Rune character,
        int charCode, RGBAColor32 color, float baselineX, float baselineY,
        float rotation = 0f, GlyphMapHint hint = GlyphMapHint.Auto,
        float xScale = 1f)
    {
        if (_pipelines is null || _fontAtlas is null) return;

        var glyph = _fontAtlas.GetGlyph(fontPath, fontSize, character, skipUnflushed: true, charCode: charCode, hint: hint);
        if (glyph.Width == 0) return;

        var glyphScale = VkFontAtlas.GetGlyphScale(fontSize);
        // Bearing-X lives along the writing direction, so it must scale with xScale —
        // otherwise compressed glyphs drift right of their narrow advance slots.
        var inkX = baselineX + glyph.BearingX * glyphScale * xScale;
        var inkY = baselineY - glyph.BearingY * glyphScale;

        DrawSingleGlyph(fontPath, fontSize, character, charCode, color, inkX, inkY, rotation, hint, xScale);
    }

    /// <summary>
    /// Begins a glyph batch. All subsequent AddBatchedGlyph/AddBatchedGlyphAtBaseline calls
    /// accumulate vertex data contiguously. Call EndGlyphBatch to issue a single draw call.
    /// </summary>
    public void BeginGlyphBatch(RGBAColor32 color)
    {
        _glyphBatchActive = true;
        _glyphBatchIsSdf = false;
        _glyphBatchIsSlug = false;
        _glyphBatchStartOffset = uint.MaxValue;
        _glyphBatchVertexCount = 0;
        SetColor(color);
    }

    /// <summary>
    /// Begins an SDF glyph batch. All subsequent AddBatchedSdfGlyph/AddBatchedSdfGlyphAtBaseline
    /// calls accumulate into a single draw through the SdfPipeline. The whole batch shares one
    /// <paramref name="fontSize"/>, which drives the edge-softness push constant — callers must
    /// end the batch and begin a new one when fontSize changes.
    /// </summary>
    public void BeginSdfGlyphBatch(RGBAColor32 color, float fontSize, bool allowLargeTier = true)
    {
        _glyphBatchActive = true;
        _glyphBatchIsSdf = true;
        _glyphBatchIsSlug = false;
        _glyphBatchFontSize = fontSize;
        // Tier-select: route this batch to the large atlas once the on-screen fontSize (already device
        // px) exceeds the host's threshold (default: the small tier's raster — anything that would
        // magnify the base field). fontSize is constant per SDF batch (a size change breaks the
        // batch), so tier is per-batch. allowLargeTier is false for the renderer's own DrawText so UI
        // labels stay single-tier (DrawText passes pre-resolved small-atlas glyphs, which must not be
        // drawn against large pages).
        _activeSdfAtlas = (allowLargeTier && _sdfFontAtlasLarge is not null && fontSize > _sdfLargeTierMinPx)
            ? _sdfFontAtlasLarge
            : _sdfFontAtlas;
        _glyphBatchStartOffset = uint.MaxValue;
        _glyphBatchVertexCount = 0;
        foreach (var l in _sdfPageVertices) l.Clear();  // reuse the per-page buffers, don't realloc
        foreach (var l in _sdfFallbackPageVertices) l.Clear();
        SetColor(color);
    }

    /// <summary>
    /// Adds a glyph to the current batch at the exact ink position (no draw call issued).
    /// <para>
    /// <paramref name="xScale"/> stretches the rendered quad along the writing direction only
    /// (the atlas glyph itself stays at the uniform <paramref name="fontSize"/> rasterization).
    /// 1.0 means no horizontal stretch — the common case. Values &lt; 1 compress glyphs
    /// horizontally; used for PDF text with /Tz or an anisotropic Tm/cm so wide outlines
    /// drawn on narrow advances don't crowd each other.
    /// </para>
    /// </summary>
    public void AddBatchedGlyph(string fontPath, float fontSize, System.Text.Rune character,
        int charCode, float inkX, float inkY,
        float rotation = 0f, GlyphMapHint hint = GlyphMapHint.Auto,
        float xScale = 1f)
    {
        if (_pipelines is null || _fontAtlas is null || !_glyphBatchActive) return;

        var glyph = _fontAtlas.GetGlyph(fontPath, fontSize, character, skipUnflushed: true, charCode: charCode, hint: hint);
        AddBatchedGlyph(glyph, fontSize, inkX, inkY, rotation, xScale);
    }

    /// <summary>
    /// Assembly-internal overload that accepts a pre-resolved <see cref="VkFontAtlas.GlyphInfo"/>
    /// directly — skips the atlas dictionary lookup that the <c>fontPath</c> overload performs
    /// internally. Used by <see cref="DrawText"/> which already holds the <c>GlyphInfo</c> from
    /// its metrics pass and would otherwise pay for a second lookup. Passed by <c>in</c> to
    /// avoid copying the ~36-byte record struct on the per-glyph hot path.
    /// </summary>
    internal void AddBatchedGlyph(in VkFontAtlas.GlyphInfo glyph, float fontSize,
        float inkX, float inkY, float rotation = 0f, float xScale = 1f)
    {
        if (_pipelines is null || _fontAtlas is null || !_glyphBatchActive) return;
        if (glyph.Width == 0) return;

        var glyphScale = VkFontAtlas.GetGlyphScale(fontSize);
        // Stretch only the writing direction. The atlas glyph stays at its uniform-fontSize
        // rasterization — we just scale the output quad's "right" basis vector by xScale.
        // Vertical ("down" basis) is unchanged.
        var w = glyph.Width * glyphScale * xScale;
        var h = glyph.Height * glyphScale;

        Span<float> verts = stackalloc float[24];
        if (MathF.Abs(rotation) < 0.01f)
        {
            var gx1 = inkX + w;
            var gy1 = inkY + h;
            verts[0] = inkX; verts[1] = inkY; verts[2] = glyph.U0; verts[3] = glyph.V0;
            verts[4] = gx1;  verts[5] = inkY; verts[6] = glyph.U1; verts[7] = glyph.V0;
            verts[8] = gx1;  verts[9] = gy1;  verts[10] = glyph.U1; verts[11] = glyph.V1;
            verts[12] = inkX; verts[13] = inkY; verts[14] = glyph.U0; verts[15] = glyph.V0;
            verts[16] = gx1;  verts[17] = gy1;  verts[18] = glyph.U1; verts[19] = glyph.V1;
            verts[20] = inkX; verts[21] = gy1;  verts[22] = glyph.U0; verts[23] = glyph.V1;
        }
        else
        {
            var cosA = MathF.Cos(rotation);
            var sinA = MathF.Sin(rotation);
            var rx = cosA * w;  var ry = sinA * w;
            var ddx = -sinA * h; var ddy = cosA * h;
            var trx = inkX + rx;      var try_ = inkY + ry;
            var blx = inkX + ddx;     var bly = inkY + ddy;
            var brx = inkX + rx + ddx; var bry = inkY + ry + ddy;

            verts[0] = inkX; verts[1] = inkY; verts[2] = glyph.U0; verts[3] = glyph.V0;
            verts[4] = trx;  verts[5] = try_; verts[6] = glyph.U1; verts[7] = glyph.V0;
            verts[8] = brx;  verts[9] = bry;  verts[10] = glyph.U1; verts[11] = glyph.V1;
            verts[12] = inkX; verts[13] = inkY; verts[14] = glyph.U0; verts[15] = glyph.V0;
            verts[16] = brx;  verts[17] = bry;  verts[18] = glyph.U1; verts[19] = glyph.V1;
            verts[20] = blx;  verts[21] = bly;  verts[22] = glyph.U0; verts[23] = glyph.V1;
        }
        ReadOnlySpan<float> vertices = verts;

        var ringBefore = Surface.VertexBuffer;
        var vertOffset = Surface.WriteVertices(vertices);
        if (vertOffset == uint.MaxValue) return;

        // The batch draws its glyphs as ONE range of the ring, and a write that did not fit has just
        // moved the ring to a bigger buffer, leaving the run so far in the old one. Draw that run from
        // there and start the range again at this glyph. The same where a colour glyph follows an outline
        // or an outline a colour glyph, since a draw is of one kind.
        if (_glyphBatchStartOffset != uint.MaxValue && (Surface.VertexBuffer != ringBefore || glyph.IsColored != _glyphBatchIsColored))
        {
            DrawBitmapGlyphRun(ringBefore, _glyphBatchStartOffset, _glyphBatchVertexCount);
            _glyphBatchStartOffset = uint.MaxValue;
            _glyphBatchVertexCount = 0;
        }

        if (_glyphBatchStartOffset == uint.MaxValue)
            _glyphBatchStartOffset = vertOffset;
        _glyphBatchVertexCount += 6;
        _glyphBatchIsColored = glyph.IsColored;
    }

    /// <summary>
    /// Adds a glyph to the current batch at the text baseline position (no draw call issued).
    /// Computes ink-top from baseline using FreeType bearings, accounting for rotation —
    /// for rotated text the baseline-to-ink-top offset must follow the rotated text frame,
    /// not the screen axes, or every rotated glyph lands at the wrong screen position.
    /// <para>
    /// <paramref name="xIsInkLeft"/>: when false (default), <paramref name="baselineX"/> is
    /// the glyph origin (pen position / cell-left) and the glyph's left-side bearing is
    /// added to reach ink-left. When true, the caller has already resolved ink-left and the
    /// LSB add is skipped — useful when feeding per-glyph positions from a layout engine
    /// that reports ink boxes (pdfium's GetCharQuad) rather than pen positions.
    /// </para>
    /// </summary>
    public void AddBatchedGlyphAtBaseline(string fontPath, float fontSize, System.Text.Rune character,
        int charCode, float baselineX, float baselineY,
        float rotation = 0f, GlyphMapHint hint = GlyphMapHint.Auto,
        bool xIsInkLeft = false, float xScale = 1f)
    {
        if (_pipelines is null || _fontAtlas is null || !_glyphBatchActive) return;

        var glyph = _fontAtlas.GetGlyph(fontPath, fontSize, character, skipUnflushed: true, charCode: charCode, hint: hint);
        AddBatchedGlyphAtBaselineCore(in glyph, fontSize, baselineX, baselineY, rotation, xIsInkLeft, xScale);
    }

    /// <summary>
    /// GID-direct variant of <see cref="AddBatchedGlyphAtBaseline"/>: adds a batched glyph by a
    /// pre-resolved identity (glyph id, or PostScript name for Type1) instead of mapping a
    /// codepoint through the font cmap at the draw boundary. For callers that already hold
    /// resolved glyph ids — a shaper's output, or a PDF renderer whose parser resolved CID→GID —
    /// this skips the per-glyph identity resolve the rune overload pays on every call, and cannot
    /// be hijacked by a broken Unicode cmap in symbolic subset fonts.
    /// </summary>
    public void AddBatchedGlyphAtBaselineByGid(string fontPath, float fontSize, uint gid,
        string? type1Name, float baselineX, float baselineY,
        float rotation = 0f, bool xIsInkLeft = false, float xScale = 1f)
    {
        if (_pipelines is null || _fontAtlas is null || !_glyphBatchActive) return;

        var glyph = _fontAtlas.GetGlyphByGid(fontPath, fontSize, gid, type1Name, skipUnflushed: true);
        AddBatchedGlyphAtBaselineCore(in glyph, fontSize, baselineX, baselineY, rotation, xIsInkLeft, xScale);
    }

    // Shared baseline→ink-top transform behind both AtBaseline overloads (rune-resolved and
    // GID-direct) — keeps the two resolve paths in lockstep, mirroring GetGlyphByKey in the atlas.
    // Hands the resolved glyph to the internal AddBatchedGlyph overload so neither path pays a
    // second atlas lookup.
    private void AddBatchedGlyphAtBaselineCore(in VkFontAtlas.GlyphInfo glyph, float fontSize,
        float baselineX, float baselineY, float rotation, bool xIsInkLeft, float xScale)
    {
        if (glyph.Width == 0) return;

        var glyphScale = VkFontAtlas.GetGlyphScale(fontSize);
        // Skip the LSB shift when the caller already has ink-left — otherwise narrow glyphs
        // in monospace fonts (e.g. 'S' or 'i' in Courier) end up shifted right by their LSB,
        // opening a visible gap between them and the next glyph.
        // The LSB lives along the writing direction so it must scale with xScale: when text
        // is horizontally compressed, the bearing-X shifts proportionally — otherwise each
        // glyph drifts right of its baseline by an unstretched LSB.
        var bx = xIsInkLeft ? 0f : glyph.BearingX * glyphScale * xScale;
        var by = glyph.BearingY * glyphScale;
        float inkX, inkY;
        if (MathF.Abs(rotation) < 0.001f)
        {
            // Hot path for horizontal text — same as the old formula.
            inkX = baselineX + bx;
            inkY = baselineY - by;
        }
        else
        {
            // Rotate the (bearingX along baseline, -bearingY perpendicular) offset into
            // screen coords. Baseline direction = (cos R, sin R) in Y-down; the "above
            // baseline" perpendicular is (sin R, -cos R) so the ink-top offset is
            // bx * baseline_dir + (-by) * up_dir.
            var cosR = MathF.Cos(rotation);
            var sinR = MathF.Sin(rotation);
            inkX = baselineX + bx * cosR + by * sinR;
            inkY = baselineY + bx * sinR - by * cosR;
        }

        AddBatchedGlyph(in glyph, fontSize, inkX, inkY, rotation, xScale);
    }

    /// <summary>
    /// Adds an SDF glyph to the current batch at the exact ink top-left position (no draw call
    /// issued). All glyphs in the batch share the fontSize passed to <see cref="BeginSdfGlyphBatch"/>.
    /// <para>Semantics match <see cref="AddBatchedGlyph(string, float, System.Text.Rune, int, float, float, float, GlyphMapHint, float)"/>: <paramref name="inkX"/>/<paramref name="inkY"/>
    /// is where the top-left of the glyph's *ink* bounding box should land. The SDF texture itself
    /// extends <c>spread*scale</c> pixels beyond the ink on every side; this function offsets the
    /// quad so the ink inside lines up with the caller's coordinates.</para>
    /// </summary>
    public void AddBatchedSdfGlyph(string fontPath, System.Text.Rune character, int charCode,
        float inkX, float inkY, float rotation = 0f,
        GlyphMapHint hint = GlyphMapHint.Auto, float xScale = 1f)
    {
        if (_pipelines is null || _sdfFontAtlas is null || !_glyphBatchActive || !_glyphBatchIsSdf) return;

        // rasterizeOnMiss: false — the draw path must never rasterize on the render thread. A glyph
        // not yet in the atlas is queued for background rasterization and skipped this frame (Width=0);
        // it appears once DrainPendingRasterized inserts it (a redraw is kept alive via IsDirty).
        var glyph = _activeSdfAtlas!.GetGlyph(fontPath, _glyphBatchFontSize, character,
            skipUnflushed: true, charCode: charCode, hint: hint, rasterizeOnMiss: false);
        AddBatchedSdfGlyph(glyph, inkX, inkY, rotation, xScale);
    }

    /// <summary>
    /// Assembly-internal overload that accepts a pre-resolved <see cref="SdfFontAtlas.GlyphInfo"/>
    /// directly — skips the atlas dictionary lookup that the <c>fontPath</c> overload performs
    /// internally. Uses the current batch's <c>fontSize</c> (set by <see cref="BeginSdfGlyphBatch"/>)
    /// to compute scale and spread padding. Passed by <c>in</c> to avoid copying the ~40-byte
    /// record struct on the per-glyph hot path.
    /// </summary>
    internal void AddBatchedSdfGlyph(in SdfFontAtlas.GlyphInfo glyph, float inkX, float inkY,
        float rotation = 0f, float xScale = 1f)
    {
        if (_pipelines is null || _sdfFontAtlas is null || !_glyphBatchActive || !_glyphBatchIsSdf) return;
        if (glyph.Width == 0) return;
        AddSdfQuad(_activeSdfAtlas!, _sdfPageVertices, in glyph, inkX, inkY, rotation, xScale);
    }

    // Emits one glyph quad into <paramref name="atlas"/>'s per-page vertex <paramref name="buckets"/>.
    // Split out so the tiered fallback can route a not-yet-ready large glyph's small-tier placeholder
    // into a separate bucket set — each is flushed with its own atlas's descriptor sets + AA band.
    // An SDF vertex: vec2 pos + vec2 uv + vec4 cell (see sdf.vert and the SdfPipeline's layout).
    private const int SdfFloatsPerVertex = 8;

    private void AddSdfQuad(VkSdfFontAtlas atlas, List<List<float>> buckets,
        in SdfFontAtlas.GlyphInfo glyph, float inkX, float inkY, float rotation, float xScale)
    {
        Span<float> withCell = stackalloc float[SdfFloatsPerVertex * 6];
        var padPx = VkSdfFontAtlas.IsBoxFiltered(atlas.FieldUnitsPerPixel(_glyphBatchFontSize))
            ? VkSdfFontAtlas.BoxFilterQuadPadPx
            : 0f;
        WriteSdfQuad(atlas, in glyph, atlas.GetGlyphScale(_glyphBatchFontSize), inkX, inkY, rotation, xScale,
            padPx, withCell, out var page);

        // Accumulate into this glyph's page bucket; EndGlyphBatch writes each page to the vertex
        // ring and issues one bind+draw per page. (No immediate WriteVertices — draws are grouped
        // by page so each binds its own page descriptor set.)
        while (buckets.Count <= page)
            buckets.Add(new List<float>(SdfFloatsPerVertex * 6 * 64));
        var pageList = buckets[page];
        pageList.AddRange(withCell);
        _glyphBatchVertexCount += 6;
    }

    // One glyph's six SDF vertices (SdfFloatsPerVertex floats each) at glyphScale, into withCell, and the
    // atlas page they sample. The batch path and LayoutSdfGlyph both come through here, so a glyph laid out
    // for a persistent buffer lands exactly where the batch would have drawn it.
    private static void WriteSdfQuad(VkSdfFontAtlas atlas, in SdfFontAtlas.GlyphInfo glyph, float glyphScale,
        float inkX, float inkY, float rotation, float xScale, float padPx, Span<float> withCell, out int page)
    {
        // The atlas may span several page textures; recover this glyph's page + page-local V
        // (U is already page-local). Each page is drawn separately in EndGlyphBatch.
        atlas.DecodePage(glyph, out page, out var lv0, out var lv1);

        // Stretch only the writing direction. SDF spread padding follows xScale on the X-axis
        // too so the ink inside the texture continues to land at (inkX, inkY) after scaling
        // — otherwise compressed text would slip leftward by (1 - xScale) * spread.
        var w = glyph.Width * glyphScale * xScale;   // SDF texture width along writing dir (ink + 2*spread*xScale)
        var h = glyph.Height * glyphScale;            // SDF texture height (ink + 2*spread)
        var padX = glyph.Spread * glyphScale * xScale;
        var padY = glyph.Spread * glyphScale;

        Span<float> verts = stackalloc float[24];
        if (MathF.Abs(rotation) < 0.01f)
        {
            // Quad top-left = ink top-left shifted by (-padX, -padY) so the ink
            // inside the SDF texture lands at (inkX, inkY).
            var x0 = inkX - padX;
            var y0 = inkY - padY;
            var x1 = x0 + w;
            var y1 = y0 + h;
            verts[0] = x0; verts[1] = y0; verts[2] = glyph.U0; verts[3] = lv0;
            verts[4] = x1; verts[5] = y0; verts[6] = glyph.U1; verts[7] = lv0;
            verts[8] = x1; verts[9] = y1; verts[10] = glyph.U1; verts[11] = lv1;
            verts[12] = x0; verts[13] = y0; verts[14] = glyph.U0; verts[15] = lv0;
            verts[16] = x1; verts[17] = y1; verts[18] = glyph.U1; verts[19] = lv1;
            verts[20] = x0; verts[21] = y1; verts[22] = glyph.U0; verts[23] = lv1;
        }
        else
        {
            // Rotation basis: right = (cosA, sinA) for local +x, down = (-sinA, cosA) for local +y.
            // Texture top-left in rotated screen space = ink top-left shifted by -padX along the
            // writing axis and -padY along the perpendicular — otherwise the ink inside the texture
            // would land off along either direction.
            var cosA = MathF.Cos(rotation);
            var sinA = MathF.Sin(rotation);
            var rxU = cosA;  var ryU = sinA;   // right unit
            var dxU = -sinA; var dyU = cosA;   // down unit
            var tlx = inkX - padX * rxU - padY * dxU;
            var tly = inkY - padX * ryU - padY * dyU;
            var wrx = w * rxU; var wry = w * ryU;       // "right" scaled by texture width
            var hdx = h * dxU; var hdy = h * dyU;       // "down"  scaled by texture height
            var trx = tlx + wrx;        var try_ = tly + wry;
            var blx = tlx + hdx;        var bly  = tly + hdy;
            var brx = tlx + wrx + hdx;  var bry  = tly + wry + hdy;

            verts[0] = tlx; verts[1] = tly; verts[2] = glyph.U0; verts[3] = lv0;
            verts[4] = trx; verts[5] = try_; verts[6] = glyph.U1; verts[7] = lv0;
            verts[8] = brx; verts[9] = bry;  verts[10] = glyph.U1; verts[11] = lv1;
            verts[12] = tlx; verts[13] = tly; verts[14] = glyph.U0; verts[15] = lv0;
            verts[16] = brx; verts[17] = bry; verts[18] = glyph.U1; verts[19] = lv1;
            verts[20] = blx; verts[21] = bly; verts[22] = glyph.U0; verts[23] = lv1;
        }

        // A glyph the shader box-filters is widened on every side by padPx screen pixels times |cos| + |sin|
        // of its angle, its texture coordinates running on past the cell, as sdfinst.vert widens an instance
        // (see VkSdfFontAtlas.BoxFilterQuadPadPx). Each vertex moves out along the writing direction and down
        // by its corner's sign: -1 at the left or top edge, +1 at the right or bottom.
        if (padPx > 0f && w > 0f && h > 0f)
        {
            float cosA = 1f, sinA = 0f;
            if (MathF.Abs(rotation) >= 0.01f)
            {
                cosA = MathF.Cos(rotation);
                sinA = MathF.Sin(rotation);
            }
            ReadOnlySpan<float> cornerX = [-1f, 1f, 1f, -1f, 1f, -1f];
            ReadOnlySpan<float> cornerY = [-1f, -1f, 1f, -1f, 1f, 1f];
            padPx *= MathF.Abs(cosA) + MathF.Abs(sinA);
            var du = (glyph.U1 - glyph.U0) * padPx / w;
            var dv = (lv1 - lv0) * padPx / h;
            for (var v = 0; v < 6; v++)
            {
                var sx = cornerX[v];
                var sy = cornerY[v];
                verts[v * 4] += padPx * (sx * cosA - sy * sinA);
                verts[v * 4 + 1] += padPx * (sx * sinA + sy * cosA);
                verts[v * 4 + 2] += sx * du;
                verts[v * 4 + 3] += sy * dv;
            }
        }

        // Widen each vertex with the glyph's cell in its page (u0, v0, u1, v1), the same on all six:
        // sdf.frag clamps its coverage samples into it, because the texels around a cell are whatever
        // the page held before (see sdf.vert).
        for (var v = 0; v < 6; v++)
        {
            verts.Slice(v * 4, 4).CopyTo(withCell.Slice(v * SdfFloatsPerVertex));
            withCell[v * SdfFloatsPerVertex + 4] = glyph.U0;
            withCell[v * SdfFloatsPerVertex + 5] = lv0;
            withCell[v * SdfFloatsPerVertex + 6] = glyph.U1;
            withCell[v * SdfFloatsPerVertex + 7] = lv1;
        }
    }

    /// <summary>
    /// Adds an SDF glyph to the current batch at the text baseline position (no draw call issued).
    /// Computes ink-top from baseline using the glyph's bearing, then delegates to
    /// <see cref="AddBatchedSdfGlyph(string, System.Text.Rune, int, float, float, float, GlyphMapHint, float)"/>.
    /// <para>
    /// <paramref name="xIsInkLeft"/>: when false (default), <paramref name="baselineX"/> is
    /// treated as glyph origin (pen position) and the glyph's LSB is added to reach ink-left.
    /// When true, <paramref name="baselineX"/> already IS ink-left and the LSB add is skipped
    /// — see the non-SDF <see cref="AddBatchedGlyphAtBaseline"/> overload for details.
    /// </para>
    /// </summary>
    public void AddBatchedSdfGlyphAtBaseline(string fontPath, System.Text.Rune character, int charCode,
        float baselineX, float baselineY, float rotation = 0f,
        GlyphMapHint hint = GlyphMapHint.Auto,
        bool xIsInkLeft = false, float xScale = 1f)
    {
        if (_pipelines is null || _sdfFontAtlas is null || !_glyphBatchActive || !_glyphBatchIsSdf) return;

        // rasterizeOnMiss: false — a draw-path miss queues a background rasterize + skips this frame.
        var atlas = _activeSdfAtlas!;
        var buckets = _sdfPageVertices;
        var glyph = atlas.GetGlyph(fontPath, _glyphBatchFontSize, character,
            skipUnflushed: true, charCode: charCode, hint: hint, rasterizeOnMiss: false);
        if (glyph.Width == 0 && !ReferenceEquals(atlas, _sdfFontAtlas))
        {
            // Large tier not ready yet (now queued). Draw the small-tier glyph as a placeholder so
            // nothing vanishes on a zoom-in; it upgrades to the sharp glyph once the large one lands.
            glyph = _sdfFontAtlas!.GetGlyph(fontPath, _glyphBatchFontSize, character,
                skipUnflushed: true, charCode: charCode, hint: hint, rasterizeOnMiss: false);
            atlas = _sdfFontAtlas!;
            buckets = _sdfFallbackPageVertices;
        }
        AddBatchedSdfGlyphAtBaselineCore(atlas, buckets, in glyph, baselineX, baselineY, rotation, xIsInkLeft, xScale);
    }

    /// <summary>
    /// GID-direct variant of <see cref="AddBatchedSdfGlyphAtBaseline"/>: adds a batched SDF glyph
    /// by a pre-resolved identity (glyph id, or PostScript name for Type1) instead of mapping a
    /// codepoint through the font cmap at the draw boundary. For callers that already hold
    /// resolved glyph ids — a shaper's output, or a PDF renderer whose parser resolved CID→GID —
    /// this skips the per-glyph identity resolve the rune overload pays on every call, and cannot
    /// be hijacked by a broken Unicode cmap in symbolic subset fonts. Same queue+skip semantics as
    /// the rune overload: a glyph not yet in the atlas is rasterized in the background and appears
    /// a frame later.
    /// </summary>
    public void AddBatchedSdfGlyphAtBaselineByGid(string fontPath, uint gid, string? type1Name,
        float baselineX, float baselineY, float rotation = 0f,
        bool xIsInkLeft = false, float xScale = 1f)
    {
        if (_pipelines is null || _sdfFontAtlas is null || !_glyphBatchActive || !_glyphBatchIsSdf) return;

        var atlas = _activeSdfAtlas!;
        var buckets = _sdfPageVertices;
        var glyph = atlas.GetGlyphByGid(fontPath, gid, type1Name, skipUnflushed: true, rasterizeOnMiss: false);
        if (glyph.Width == 0 && !ReferenceEquals(atlas, _sdfFontAtlas))
        {
            // Large tier not ready yet (now queued) — small-tier placeholder so nothing vanishes.
            glyph = _sdfFontAtlas!.GetGlyphByGid(fontPath, gid, type1Name, skipUnflushed: true, rasterizeOnMiss: false);
            atlas = _sdfFontAtlas!;
            buckets = _sdfFallbackPageVertices;
        }
        AddBatchedSdfGlyphAtBaselineCore(atlas, buckets, in glyph, baselineX, baselineY, rotation, xIsInkLeft, xScale);
    }

    // ---- Slug text: the outline's own coverage, from the glyph store, beside the MTSDF batch above ----

    /// <summary>Floats in one Slug vertex: vec2 position, vec2 em-space sample coordinate, and the glyph's blob word
    /// offset in the last (a uint's bits; see slug.vert).</summary>
    public const int SlugFloatsPerVertex = 5;

    // The quad is the glyph's em box widened by this many screen pixels on every side, so an edge pixel the outline only
    // touches is still drawn. The coverage a pixel further out is 0 (a crossing more than half a pixel away adds nothing).
    private const float SlugQuadPadPx = 1f;

    /// <summary>
    /// Begins a Slug glyph batch: glyphs from the Slug store (<see cref="VkSlugGlyphStore"/>), drawn by
    /// <see cref="VkPipelineSet.SlugPipeline"/>, whose coverage is analytic in the shader (no atlas, no field to
    /// magnify, nothing that depends on MSAA, so it is as smooth on <c>SingleSampleMainPass</c>). The batch shares one
    /// <paramref name="color"/> and one <paramref name="fontSize"/> (pixels per em, as for
    /// <see cref="BeginSdfGlyphBatch"/>); <see cref="EndGlyphBatch"/> issues ONE draw for all of it, however many glyphs,
    /// since every glyph is in the one storage buffer. A glyph the store has not encoded yet is skipped and the frame
    /// reported dirty (<see cref="FontAtlasDirty"/>), so the host draws it a frame later; the rest of the batch draws.
    /// </summary>
    public void BeginSlugGlyphBatch(RGBAColor32 color, float fontSize)
    {
        _glyphBatchActive = true;
        _glyphBatchIsSdf = false;
        _glyphBatchIsSlug = true;
        _glyphBatchFontSize = fontSize;
        _glyphBatchStartOffset = uint.MaxValue;
        _glyphBatchVertexCount = 0;
        _slugVertices.Clear();
        SetColor(color);
    }

    /// <summary>
    /// Adds a Slug glyph to the current batch at the text baseline (no draw call issued): <paramref name="baselineX"/>,
    /// <paramref name="baselineY"/> is the pen position, the glyph's origin on the baseline, in the space the projection
    /// maps (y down); <paramref name="rotation"/> turns it about that point and <paramref name="xScale"/> stretches
    /// it along the writing direction. With <paramref name="xIsInkLeft"/> the x is the glyph's ink-left instead, as for
    /// <see cref="AddBatchedSdfGlyphAtBaseline"/>.
    /// </summary>
    public void AddBatchedSlugGlyphAtBaseline(string fontPath, System.Text.Rune character, int charCode,
        float baselineX, float baselineY, float rotation = 0f,
        GlyphMapHint hint = GlyphMapHint.Auto,
        bool xIsInkLeft = false, float xScale = 1f)
    {
        if (_pipelines is null || _fontAtlas is null || !_glyphBatchActive || !_glyphBatchIsSlug) return;
        var identity = _fontAtlas.Rasterizer.ResolveGlyphIdentity(fontPath, character, charCode, hint);
        AddBatchedSlugGlyph(fontPath, identity, baselineX, baselineY, rotation, xIsInkLeft, xScale);
    }

    /// <summary>
    /// GID-direct <see cref="AddBatchedSlugGlyphAtBaseline"/>: the glyph by a pre-resolved identity (glyph id, or the
    /// PostScript name of a Type 1 glyph), for a shaper's output or a PDF parser's CID to GID, as
    /// <see cref="AddBatchedSdfGlyphAtBaselineByGid"/> does.
    /// </summary>
    public void AddBatchedSlugGlyphAtBaselineByGid(string fontPath, uint gid, string? type1Name,
        float baselineX, float baselineY, float rotation = 0f,
        bool xIsInkLeft = false, float xScale = 1f)
    {
        if (_pipelines is null || _fontAtlas is null || !_glyphBatchActive || !_glyphBatchIsSlug) return;
        AddBatchedSlugGlyph(fontPath, new GlyphIdentity(gid, type1Name),
            baselineX, baselineY, rotation, xIsInkLeft, xScale);
    }

    private void AddBatchedSlugGlyph(string fontPath, GlyphIdentity identity,
        float baselineX, float baselineY, float rotation, bool xIsInkLeft, float xScale)
    {
        // A miss answers false at once and queues the encode: skip this glyph only. The store's HasPending keeps the
        // frame dirty (FontAtlasDirty), which is what has the host draw again.
        if (!SlugGlyphStore.TryGet(fontPath, identity, out var entry) || entry.IsEmpty) return;
        WriteSlugQuad(in entry, _glyphBatchFontSize, baselineX, baselineY, rotation, xIsInkLeft, xScale, _slugVertices);
        _glyphBatchVertexCount += 6;
    }

    // One glyph's six Slug vertices: the glyph's em box, padded, as two triangles. Em coordinates are y up; the screen's
    // y is down, so the em y axis maps to the "down" vector negated.
    private static void WriteSlugQuad(in VkSlugGlyphStore.Entry glyph, float fontSize, float baselineX, float baselineY,
        float rotation, bool xIsInkLeft, float xScale, List<float> into)
    {
        float cosA = 1f, sinA = 0f;
        if (MathF.Abs(rotation) >= 0.001f)
        {
            cosA = MathF.Cos(rotation);
            sinA = MathF.Sin(rotation);
        }
        // Screen pixels per em along the writing direction and across it.
        var sx = fontSize * xScale;
        var sy = fontSize;
        // The pen: the glyph's own origin. With an ink-left x it is that far left of it along the baseline.
        var penX = baselineX;
        var penY = baselineY;
        if (xIsInkLeft)
        {
            var back = glyph.MinXEm * sx;
            penX -= back * cosA;
            penY -= back * sinA;
        }

        // Pad in em so it is SlugQuadPadPx on screen along each axis (a zero scale pads nothing rather than dividing).
        var padX = sx > 0f ? SlugQuadPadPx / sx : 0f;
        var padY = sy > 0f ? SlugQuadPadPx / sy : 0f;
        var x0 = glyph.MinXEm - padX;
        var x1 = glyph.MaxXEm + padX;
        var y0 = glyph.MinYEm - padY;
        var y1 = glyph.MaxYEm + padY;
        var blob = BitConverter.UInt32BitsToSingle(glyph.WordOffset);

        // Em (x, y) to screen: along the baseline direction (cos, sin) by x * sx, and up the glyph, which is
        // (sin, -cos) on screen, by y * sy.
        void Vertex(float ex, float ey)
        {
            into.Add(penX + ex * sx * cosA + ey * sy * sinA);
            into.Add(penY + ex * sx * sinA - ey * sy * cosA);
            into.Add(ex);
            into.Add(ey);
            into.Add(blob);
        }
        Vertex(x0, y1); Vertex(x1, y1); Vertex(x1, y0);
        Vertex(x0, y1); Vertex(x1, y0); Vertex(x0, y0);
    }

    // The batch's one draw: SlugPipeline, the store's CURRENT descriptor set (a growth replaces it, so never a remembered
    // one), the batch's colour in the shared push block (against the Slug layout, whose push range is the same).
    private void FlushSlugBatch()
    {
        if (_glyphBatchVertexCount == 0 || _slugGlyphStore is not { } store) return;

        var vertOffset = Surface.WriteVertices(CollectionsMarshal.AsSpan(_slugVertices));
        if (vertOffset == uint.MaxValue) return; // ring full this frame; drop the batch

        var api = Surface.DeviceApi;
        var layout = Surface.GraphicsDevice.SlugPipelineLayout;
        _pushConstants[20] = 0f; // unused by the Slug shaders
        BindPipeline(_pipelines!.SlugPipeline);
        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, layout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);
        var descriptorSet = store.DescriptorSet;
        api.vkCmdBindDescriptorSets(_currentCmd, VkPipelineBindPoint.Graphics, layout, 0, 1, &descriptorSet, 0, null);
        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)vertOffset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, (uint)(_slugVertices.Count / SlugFloatsPerVertex), 1, 0, 0);
        SlugDrawCalls++;
    }

    /// <summary>vkCmdDraw calls issued for Slug text so far, the batch path's and <see cref="DrawPersistentSlugGlyphs"/>'s
    /// together: a counter for tests, diagnostics and <c>tools/SlugProbe</c> to prove a page of glyphs is one draw a
    /// colour. Public so a probe outside this assembly can read it.</summary>
    public int SlugDrawCalls { get; private set; }

    // At the head of each frame begin, before anything is recorded (the #193 rule: never in a draw path).
    private void RebuildAtlasesAfterTrim()
    {
        if (!_trimmed) return;
        _trimmed = false;
        var ctx = Surface;
        // The rebuilt atlas draws colour glyphs in the tint the renderer has now, as the one it replaces did.
        _fontAtlas = new VkFontAtlas(ctx, _heldRasterizer) { Tint = ColorGlyphTint };
        _sdfFontAtlas = _atlasSdfInitialDim > 0
            ? new VkSdfFontAtlas(ctx, _fontAtlas.Rasterizer, _atlasDiskCache, _atlasSdfInitialDim, _atlasSdfInitialDim)
            : new VkSdfFontAtlas(ctx, _fontAtlas.Rasterizer, _atlasDiskCache);
        if (_atlasLargeTier is { RasterSize: > 0f } lt)
            _sdfFontAtlasLarge = new VkSdfFontAtlas(ctx, _fontAtlas.Rasterizer, lt.DiskCache,
                rasterSize: lt.RasterSize, maxPages: lt.MaxPages, refuseWhenSaturated: true);
    }

    /// <summary>
    /// Releases the GPU memory this renderer holds while nothing is drawn (a window hidden, the app asleep): the bitmap
    /// atlas, both SDF tiers, the Slug store, and (through <see cref="VulkanContext.Trim"/>) the vertex ring and a
    /// window's swapchain. The next <see cref="BeginFrame"/> or <see cref="BeginOffscreenFrame"/> builds them again, before
    /// anything is recorded, so a frame after a trim draws the same pixels as one before it; glyphs are rasterised again
    /// (cheap when an SDF disk cache was given). Only between frames. Returns false, having released nothing, when the
    /// bounded device drain timed out. Throws when called inside a frame, or after Dispose.
    /// <para>The font rasterizer (<see cref="GlyphRasterizer"/>) survives, with every font and encoding registered on it.
    /// <see cref="MeasureText"/> keeps answering: a text measured before comes from its cache, and a text it has not
    /// measured rebuilds the atlases to measure it, so a hidden view that keeps laying text out holds that memory again
    /// (<see cref="MemoryStats"/> shows it).</para>
    /// <para><b>Persistent glyph instances do not survive.</b> The rebuilt Slug store and SDF atlases are new: a Slug
    /// instance written by <see cref="WriteSlugGlyphInstance"/> holds word offsets into the old store, and an SDF
    /// instance holds cells of the old pages. <see cref="TrimEpoch"/> changes on every trim (and is mixed into
    /// <see cref="SdfPageStamp"/> and the stamp <see cref="LayoutSdfGlyph"/> returns, so a saved stamp no longer matches);
    /// a caller that keeps instances compares it and lays all of them out again.</para>
    /// </summary>
    public bool Trim()
    {
        ObjectDisposedException.ThrowIf(_rendererDisposed, this);
        if (!Surface.Trim()) return false;
        // Keep the rasterizer: detach it from the atlas so disposing the atlas leaves it and its registered fonts.
        if (_fontAtlas is not null)
        {
            _heldRasterizer = _fontAtlas.Rasterizer;
            if (_fontAtlas.DetachRasterizer()) _heldRasterizerOwned = true;
        }
        // The device is idle (the context drained it), so the atlases are destroyed outright.
        _slugGlyphStore?.Dispose();
        _slugGlyphStore = null;
        _sdfFontAtlas?.Dispose();
        _sdfFontAtlas = null;
        _sdfFontAtlasLarge?.Dispose();
        _sdfFontAtlasLarge = null;
        _fontAtlas?.Dispose();
        _fontAtlas = null;
        _activeSdfAtlas = null;
        _trimmed = true;
        _trimEpoch++;
        Surface.RunDeferredDestroysNow();
        return true;
    }

    /// <summary>Counts the trims this renderer has had. Persistent glyph instances (Slug, and SDF cells) are valid only
    /// for the epoch they were laid out in; see <see cref="Trim"/>.</summary>
    public int TrimEpoch => _trimEpoch;

    /// <summary>What the Slug glyph store holds, as <see cref="SlugStoreStats"/> reads it.</summary>
    /// <param name="Glyphs">Glyphs with an answer (including empty ones).</param>
    /// <param name="UsedWords">32-bit words of the buffer in use.</param>
    /// <param name="CapacityWords">Words the buffer holds before it must grow.</param>
    /// <param name="GrowCount">How many times the buffer has been replaced by a bigger one.</param>
    /// <param name="FailedGlyphs">Glyphs the face could not draw or that did not fit.</param>
    /// <param name="Pending">True while a glyph asked for is not yet in the buffer (a frame is wanted).</param>
    public readonly record struct SlugStoreInfo(int Glyphs, int UsedWords, int CapacityWords, int GrowCount,
        int FailedGlyphs, bool Pending);

    /// <summary>The Slug glyph store's occupancy and growth so far; all zero before the first Slug glyph is asked for
    /// (the store is created on first use, and this does not create it).</summary>
    public SlugStoreInfo SlugStoreStats => _slugGlyphStore is { } s
        ? new SlugStoreInfo(s.GlyphCount, s.UsedWords, s.CapacityWords, s.GrowCount, s.FailedGlyphs, s.HasPending)
        : default;

    /// <summary>GPU memory this library has allocated for a renderer's atlases, vertex ring and swapchain, as
    /// <see cref="MemoryStats"/> reads it. It is what this library asked for, not the driver's total (no padding, no
    /// driver-internal allocations). An atlas not yet created reports 0.</summary>
    /// <param name="BitmapAtlasBytes">The bitmap glyph atlas image (width x height x 4).</param>
    /// <param name="SdfBasePages">Pages of the base MTSDF atlas tier.</param>
    /// <param name="SdfBasePageDimension">Side of a base-tier page in texels.</param>
    /// <param name="SdfBaseBytes">Bytes of the base-tier pages (pages x side squared x 4).</param>
    /// <param name="SdfLargePages">Pages of the large MTSDF tier (0 when there is none).</param>
    /// <param name="SdfLargePageDimension">Side of a large-tier page in texels.</param>
    /// <param name="SdfLargeBytes">Bytes of the large-tier pages.</param>
    /// <param name="SlugStoreBytes">The Slug glyph buffer at its current capacity.</param>
    /// <param name="VertexRingBytes">The vertex ring over both in-flight slots.</param>
    /// <param name="SwapchainImageCount">Images the frame loop cycles (0 offscreen).</param>
    public readonly record struct GpuMemoryStats(long BitmapAtlasBytes, int SdfBasePages, int SdfBasePageDimension,
        long SdfBaseBytes, int SdfLargePages, int SdfLargePageDimension, long SdfLargeBytes, long SlugStoreBytes,
        long VertexRingBytes, int SwapchainImageCount)
    {
        /// <summary>The sum of the byte counters (the swapchain images are the presentation engine's, not counted).</summary>
        public long TotalBytes => BitmapAtlasBytes + SdfBaseBytes + SdfLargeBytes + SlugStoreBytes + VertexRingBytes;
    }

    /// <summary>A snapshot of the GPU memory this renderer's atlases, Slug store and vertex ring hold, and the
    /// swapchain image count. Does not create anything.</summary>
    public GpuMemoryStats MemoryStats => new(
        _fontAtlas?.Bytes ?? 0,
        _sdfFontAtlas?.PageCount ?? 0, _sdfFontAtlas?.PageDimension ?? 0, _sdfFontAtlas?.Bytes ?? 0,
        _sdfFontAtlasLarge?.PageCount ?? 0, _sdfFontAtlasLarge?.PageDimension ?? 0, _sdfFontAtlasLarge?.Bytes ?? 0,
        _slugGlyphStore?.CapacityBytes ?? 0,
        Surface.VertexRingTotalBytes, Surface.SwapchainImageCount);

    /// <summary>Floats in one Slug glyph INSTANCE as <see cref="WriteSlugGlyphInstance"/> writes it and
    /// <see cref="DrawPersistentSlugGlyphs"/> draws it (sluginst.vert): the quad's top-left corner and its two edge
    /// vectors in the caller's space (2 + 2 + 2), the glyph's tight em box as left, top, right, bottom with y up (4), and
    /// the word offset of its blob in the store (1, a uint's bits).</summary>
    public const int SlugInstanceFloats = 11;

    /// <summary>What <see cref="WriteSlugGlyphInstance"/> made of a glyph.</summary>
    public enum SlugGlyphLayout
    {
        /// <summary>An instance was written.</summary>
        Quad,
        /// <summary>The glyph has no outline to draw (a space), and that is final. An empty instance was written.</summary>
        Blank,
        /// <summary>The glyph is not in the store yet and has been queued. An EMPTY instance (no area, no pixel) was
        /// written in its place, so the rest of the buffer is whole, and the frame is reported dirty
        /// (<see cref="FontAtlasDirty"/>); write the glyph again once the store has it.</summary>
        Pending,
    }

    /// <summary>
    /// Lays out one glyph for a caller that keeps it across frames, such as a page's text held in a persistent buffer:
    /// one instance of <see cref="SlugInstanceFloats"/> floats into <paramref name="instance"/>, at
    /// <paramref name="fontSize"/> in the caller's own coordinate space (a page's points, say), with the pen at
    /// <paramref name="baselineX"/>, <paramref name="baselineY"/> (y down), turned by <paramref name="rotation"/> about
    /// it and stretched by <paramref name="xScale"/> along the writing direction. <see cref="DrawPersistentSlugGlyphs"/>
    /// then draws it at any origin and zoom where <see cref="AddBatchedSlugGlyphAtBaselineByGid"/> would have drawn it
    /// at <paramref name="fontSize"/> times the zoom: the instance holds no pixel size, and the quad's padding is made
    /// in the vertex shader from the zoom. A glyph the store does not have yet is queued and written as an empty
    /// instance (see <see cref="SlugGlyphLayout.Pending"/>); the blob's offset in the store never changes once it has
    /// one, across the store's growth, so a written instance stays valid, but NOT across <see cref="Trim"/>, which
    /// rebuilds the store: compare <see cref="TrimEpoch"/> and write the instances again when it changed.
    /// </summary>
    public SlugGlyphLayout WriteSlugGlyphInstance(string fontPath, uint gid, string? type1Name,
        float baselineX, float baselineY, float fontSize, float rotation, float xScale, Span<float> instance)
    {
        instance[..SlugInstanceFloats].Clear();
        if (_pipelines is null || _fontAtlas is null) return SlugGlyphLayout.Blank;
        if (!SlugGlyphStore.TryGet(fontPath, new GlyphIdentity(gid, type1Name), out var glyph))
            return SlugGlyphLayout.Pending;
        if (glyph.IsEmpty) return SlugGlyphLayout.Blank;

        float cosA = 1f, sinA = 0f;
        if (MathF.Abs(rotation) >= 0.001f)
        {
            cosA = MathF.Cos(rotation);
            sinA = MathF.Sin(rotation);
        }
        // Caller units per em along the writing direction and across it.
        var sx = fontSize * xScale;
        var sy = fontSize;
        // The corner is the em box's top-left (em y up, so its max y): em (x, y) is at the pen plus x * sx along
        // (cos, sin) and y * sy along (sin, -cos), as WriteSlugQuad has it.
        var left = glyph.MinXEm;
        var top = glyph.MaxYEm;
        var width = glyph.MaxXEm - glyph.MinXEm;
        var height = glyph.MaxYEm - glyph.MinYEm;
        instance[0] = baselineX + left * sx * cosA + top * sy * sinA;
        instance[1] = baselineY + left * sx * sinA - top * sy * cosA;
        instance[2] = width * sx * cosA;  instance[3] = width * sx * sinA;     // along the writing direction
        instance[4] = -height * sy * sinA; instance[5] = height * sy * cosA;   // down the glyph
        instance[6] = glyph.MinXEm; instance[7] = glyph.MaxYEm;
        instance[8] = glyph.MaxXEm; instance[9] = glyph.MinYEm;
        instance[10] = BitConverter.UInt32BitsToSingle(glyph.WordOffset);
        return SlugGlyphLayout.Quad;
    }

    /// <summary>
    /// Draws glyphs written by <see cref="WriteSlugGlyphInstance"/> from a persistent buffer: the
    /// <paramref name="glyphCount"/> instances at <paramref name="byteOffset"/>, in ONE draw call and one
    /// <paramref name="color"/>, placed by <paramref name="originX"/>, <paramref name="originY"/> and
    /// <paramref name="scale"/> as <see cref="DrawPersistentSdfGlyphs"/> places its glyphs. Glyphs of any mix of sizes
    /// share the draw (each instance carries its own em box and axes; the coverage is the shader's own at whatever
    /// pixel size results, and the padding follows the zoom). An empty instance (a glyph that was pending when it was
    /// written) costs a vertex shader run and nothing else. Draws with the store's current buffer, so the buffer a
    /// store has grown into is the one read.
    /// <para>The caller must write the instances again after <see cref="TrimEpoch"/> changes: a trim rebuilds the store,
    /// and an instance written before it holds word offsets the rebuilt store does not hold (this draw cannot tell an
    /// old buffer from a new one, so nothing here guards it).</para>
    /// </summary>
    public void DrawPersistentSlugGlyphs(Vortice.Vulkan.VkBuffer buffer, uint byteOffset, uint glyphCount,
        RGBAColor32 color, float originX, float originY, float scale)
    {
        if (_pipelines is null || glyphCount == 0 || _slugGlyphStore is not { } store) return;

        var api = Surface.DeviceApi;
        var layout = Surface.GraphicsDevice.SlugPipelineLayout;
        Span<float> pc = stackalloc float[21];
        var w = (float)_width;
        var h = (float)_height;
        pc[0]  = 2f * scale / w;
        pc[5]  = 2f * scale / h;
        pc[10] = -1f;
        pc[12] = 2f * originX / w - 1f;
        pc[13] = 2f * originY / h - 1f;
        pc[15] = 1f;
        pc[16] = color.Red / 255f;
        pc[17] = color.Green / 255f;
        pc[18] = color.Blue / 255f;
        pc[19] = color.Alpha / 255f;
        // The zoom, from which sluginst.vert derives the quad's padding.
        pc[20] = scale;

        BindPipeline(_pipelines.SlugInstancedPipeline);
        fixed (float* pPC = pc)
            api.vkCmdPushConstants(_currentCmd, layout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);
        var descriptorSet = store.DescriptorSet;
        api.vkCmdBindDescriptorSets(_currentCmd, VkPipelineBindPoint.Graphics, layout, 0, 1, &descriptorSet, 0, null);
        var vkOffset = (ulong)byteOffset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, 6, glyphCount, 0, 0);
        SlugDrawCalls++;
    }

    /// <summary>What <see cref="LayoutSdfGlyph"/> made of a glyph.</summary>
    public enum SdfGlyphLayout
    {
        /// <summary>A quad was written, sampling the atlas page returned with it.</summary>
        Quad,
        /// <summary>The glyph has no ink to draw (a space), and that is final.</summary>
        Blank,
        /// <summary>The glyph is not in the atlas yet, or not uploaded yet, and has been queued. Lay the
        /// text out again once the atlas has settled.</summary>
        Pending,
        /// <summary>The large tier refused the glyph for want of a free page: lay it out from the small
        /// tier, as the batch path draws it.</summary>
        Refused,
    }

    /// <summary>Floats in one glyph INSTANCE as <see cref="LayoutSdfGlyph"/> writes it and
    /// <see cref="DrawPersistentSdfGlyphs"/> draws it (sdfinst.vert): the quad's top-left corner and its two
    /// edge vectors, the glyph's cell in its atlas page, and its em size with the distance-field units one
    /// unit of the caller's space spans.</summary>
    public const int SdfInstanceFloats = 12;

    /// <summary>Whether text <paramref name="fontSizePx"/> tall on screen draws from the large SDF tier, by
    /// the rule <see cref="BeginSdfGlyphBatch"/> applies to a batch.</summary>
    public bool UsesLargeSdfTier(float fontSizePx) => _sdfFontAtlasLarge is not null && fontSizePx > _sdfLargeTierMinPx;

    /// <summary>
    /// Lays out one glyph for a caller that keeps it across frames, such as a page's text held in a
    /// persistent buffer: one instance of <see cref="SdfInstanceFloats"/> floats into
    /// <paramref name="instance"/>, at <paramref name="fontSize"/> in the caller's own coordinate space (a
    /// page's points, say). Drawn by <see cref="DrawPersistentSdfGlyphs"/> at that space's origin and
    /// scale, the glyph lands where <see cref="AddBatchedSdfGlyphAtBaselineByGid"/> would have drawn it at
    /// <paramref name="fontSize"/> times the scale, and with the same antialiasing: the quad scales
    /// linearly with the size, and the band is derived per glyph in the shader from the size it carries,
    /// so laying a glyph out once serves every zoom. It samples <paramref name="atlasPage"/> of the small or
    /// large tier, whose <see cref="SdfPageStamp"/> is <paramref name="pageStamp"/>; when that changes the
    /// page was recycled and the glyph must be laid out again. Like the batch path this never rasterizes on
    /// the render thread: a glyph not ready yet is queued and reported <see cref="SdfGlyphLayout.Pending"/>.
    /// </summary>
    public SdfGlyphLayout LayoutSdfGlyph(string fontPath, uint gid, string? type1Name,
        float baselineX, float baselineY, float fontSize, float rotation, float xScale, bool largeTier,
        Span<float> instance, out int atlasPage, out long pageStamp)
    {
        atlasPage = -1;
        pageStamp = -1;
        var atlas = largeTier ? _sdfFontAtlasLarge : _sdfFontAtlas;
        // No large tier: the caller uses the small one, as for a refusal. No SDF atlas at all: nothing
        // can ever draw, which is final.
        if (atlas is null) return largeTier ? SdfGlyphLayout.Refused : SdfGlyphLayout.Blank;

        var glyph = atlas.GetGlyphByGid(fontPath, gid, type1Name, skipUnflushed: true, rasterizeOnMiss: false);
        if (glyph.IsRefused) return SdfGlyphLayout.Refused;
        if (!glyph.IsFinal) return SdfGlyphLayout.Pending;
        if (glyph.Width == 0) return SdfGlyphLayout.Blank;

        var glyphScale = atlas.GetGlyphScale(fontSize);
        InkTopLeft(in glyph, glyphScale, baselineX, baselineY, rotation, xIsInkLeft: false, xScale,
            out var inkX, out var inkY);
        WriteSdfInstance(atlas, in glyph, glyphScale, inkX, inkY, rotation, xScale, instance, out atlasPage);
        instance[10] = fontSize;
        // VkSdfFontAtlas.FieldUnitsPerPixel at this size, before its clamp: one unit of the caller's space
        // in field units. The shader divides by the zoom and clamps there.
        instance[11] = 1f / (glyphScale * 2f * SdfFontAtlas.SdfSpread);
        pageStamp = WithEpoch(atlas.PageStamp(atlasPage));
        return SdfGlyphLayout.Quad;
    }

    // One glyph's instance: the frame WriteSdfQuad builds its six vertices from, by the same arithmetic,
    // with the shader adding the edge vectors to the corner as WriteSdfQuad adds them on the CPU.
    private static void WriteSdfInstance(VkSdfFontAtlas atlas, in SdfFontAtlas.GlyphInfo glyph, float glyphScale,
        float inkX, float inkY, float rotation, float xScale, Span<float> instance, out int page)
    {
        atlas.DecodePage(glyph, out page, out var lv0, out var lv1);
        var w = glyph.Width * glyphScale * xScale;
        var h = glyph.Height * glyphScale;
        var padX = glyph.Spread * glyphScale * xScale;
        var padY = glyph.Spread * glyphScale;
        if (MathF.Abs(rotation) < 0.01f)
        {
            instance[0] = inkX - padX; instance[1] = inkY - padY;
            instance[2] = w;           instance[3] = 0f;
            instance[4] = 0f;          instance[5] = h;
        }
        else
        {
            var cosA = MathF.Cos(rotation);
            var sinA = MathF.Sin(rotation);
            var rxU = cosA;  var ryU = sinA;   // right unit
            var dxU = -sinA; var dyU = cosA;   // down unit
            instance[0] = inkX - padX * rxU - padY * dxU;
            instance[1] = inkY - padX * ryU - padY * dyU;
            instance[2] = w * rxU; instance[3] = w * ryU;
            instance[4] = h * dxU; instance[5] = h * dyU;
        }
        instance[6] = glyph.U0; instance[7] = lv0; instance[8] = glyph.U1; instance[9] = lv1;
    }

    /// <summary>The stamp of a page of the small or large SDF tier (<see cref="SdfFontAtlas.PageStamp"/>),
    /// or -1 for a page that does not exist. A glyph laid out by <see cref="LayoutSdfGlyph"/> is valid
    /// while its page's stamp is the one it was laid out with.</summary>
    public long SdfPageStamp(int atlasPage, bool largeTier) =>
        WithEpoch((largeTier ? _sdfFontAtlasLarge : _sdfFontAtlas)?.PageStamp(atlasPage) ?? -1);

    // A rebuilt atlas restarts its stamps, so the trim epoch goes in the high bits: a stamp saved before a trim never
    // equals one taken after it.
    private long WithEpoch(long stamp) => stamp < 0 ? stamp : stamp + ((long)_trimEpoch << 32);

    /// <summary>
    /// Draws glyphs laid out by <see cref="LayoutSdfGlyph"/> from a persistent buffer: the
    /// <paramref name="glyphCount"/> instances at <paramref name="byteOffset"/>, all sampling
    /// <paramref name="atlasPage"/> of one tier, placed by <paramref name="originX"/>,
    /// <paramref name="originY"/> and <paramref name="scale"/> as <see cref="DrawPersistentTriangles"/>
    /// places its triangles. One draw holds glyphs of any mix of sizes: each picks its coverage path and
    /// antialiasing band from its own size times the scale, as a batch of that size would (sdfinst.frag).
    /// The page is marked used, so the atlas's LRU, which sees no lookups for these glyphs, does not
    /// recycle it while it is on screen. The caller checks <see cref="SdfPageStamp"/> first; a stamp saved before a
    /// <see cref="Trim"/> never matches one after it, so the same check lays the glyphs out again after a trim.
    /// </summary>
    public void DrawPersistentSdfGlyphs(Vortice.Vulkan.VkBuffer buffer, uint byteOffset, uint glyphCount,
        int atlasPage, bool largeTier, RGBAColor32 color, float originX, float originY, float scale)
    {
        var atlas = largeTier ? _sdfFontAtlasLarge : _sdfFontAtlas;
        if (_pipelines is null || atlas is null || glyphCount == 0 || (uint)atlasPage >= (uint)atlas.PageCount)
            return;
        atlas.TouchPage(atlasPage);

        var api = Surface.DeviceApi;
        Span<float> pc = stackalloc float[21];
        var w = (float)_width;
        var h = (float)_height;
        pc[0]  = 2f * scale / w;
        pc[5]  = 2f * scale / h;
        pc[10] = -1f;
        pc[12] = 2f * originX / w - 1f;
        pc[13] = 2f * originY / h - 1f;
        pc[15] = 1f;
        pc[16] = color.Red / 255f;
        pc[17] = color.Green / 255f;
        pc[18] = color.Blue / 255f;
        pc[19] = color.Alpha / 255f;
        // The zoom, from which sdfinst.vert derives each glyph's band and on-screen size.
        pc[20] = scale;

        BindPipeline(_pipelines.SdfInstancedPipeline);
        fixed (float* pPC = pc)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);
        var descriptorSet = atlas.GetPageDescriptorSet(atlasPage);
        api.vkCmdBindDescriptorSets(_currentCmd, VkPipelineBindPoint.Graphics,
            Surface.PipelineLayout, 0, 1, &descriptorSet, 0, null);
        var vkOffset = (ulong)byteOffset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, 6, glyphCount, 0, 0);
    }

    // Shared baseline→ink-top transform behind both SDF AtBaseline overloads (rune-resolved and
    // GID-direct) — keeps the two resolve paths in lockstep, mirroring GetGlyphByKey in the atlas.
    private void AddBatchedSdfGlyphAtBaselineCore(VkSdfFontAtlas atlas, List<List<float>> buckets,
        in SdfFontAtlas.GlyphInfo glyph,
        float baselineX, float baselineY, float rotation, bool xIsInkLeft, float xScale)
    {
        if (glyph.Width == 0) return;

        InkTopLeft(in glyph, atlas.GetGlyphScale(_glyphBatchFontSize), baselineX, baselineY, rotation,
            xIsInkLeft, xScale, out var inkX, out var inkY);

        // The glyph is already resolved above for its bearings — emit its quad straight into the
        // chosen atlas's buckets (the active tier, or the small-tier fallback set).
        AddSdfQuad(atlas, buckets, in glyph, inkX, inkY, rotation, xScale);
    }

    // Shared baseline→ink-top transform, at glyphScale: the batch path's and LayoutSdfGlyph's.
    private static void InkTopLeft(in SdfFontAtlas.GlyphInfo glyph, float glyphScale,
        float baselineX, float baselineY, float rotation, bool xIsInkLeft, float xScale,
        out float inkX, out float inkY)
    {
        // BearingX/BearingY on the SDF atlas are to the SDF TEXTURE edges (inc. spread padding).
        // Convert to INK bearings so we can pass ink-top-left to AddBatchedSdfGlyph:
        //   ink_bearing_X = texture_bearing_X + spread (ink is spread pixels right of texture left)
        //   ink_bearing_Y = texture_bearing_Y - spread (ink is spread pixels below texture top)
        // When the caller already has ink-left (xIsInkLeft), skip the horizontal LSB add —
        // otherwise monospace narrow glyphs (pdfium's GetCharQuad returns ink boxes, not pen
        // positions) drift right by their own LSB, producing visible gaps in the rendered run.
        // The bearing-X lives along the writing direction so it must scale with xScale —
        // otherwise compressed glyphs slip out of their narrow advance slots.
        var bx = xIsInkLeft ? 0f : (glyph.BearingX + glyph.Spread) * glyphScale * xScale;
        var by = (glyph.BearingY - glyph.Spread) * glyphScale;
        if (MathF.Abs(rotation) < 0.001f)
        {
            inkX = baselineX + bx;
            inkY = baselineY - by;
        }
        else
        {
            // Same rotated-bearing transform as the bitmap AddBatchedGlyphAtBaseline — see
            // the comment there for the derivation.
            var cosR = MathF.Cos(rotation);
            var sinR = MathF.Sin(rotation);
            inkX = baselineX + bx * cosR + by * sinR;
            inkY = baselineY + bx * sinR - by * cosR;
        }
    }

    /// <summary>
    /// Pre-warms an SDF glyph so it's available in the current frame's flush.
    /// Mirror of <see cref="PreWarmGlyph"/> for the SDF atlas.
    /// </summary>
    public void PreWarmSdfGlyph(string fontPath, float fontSize, System.Text.Rune character,
        int charCode = -1, GlyphMapHint hint = GlyphMapHint.Auto)
    {
        _sdfFontAtlas?.GetGlyph(fontPath, fontSize, character, charCode: charCode, hint: hint);
    }

    /// <summary>
    /// GID-direct <see cref="PreWarmSdfGlyph"/>: pre-warms a substituted glyph (identified by glyph
    /// id, or PostScript name for Type1) so it's uploaded in the current frame's flush. A consumer
    /// driving a real <see cref="ITextShaper"/> shapes a run into <see cref="ShapedGlyph"/>s, then
    /// pre-warms each <see cref="GlyphIdentity"/> here before drawing — otherwise a freshly
    /// substituted glyph (ligature, Arabic joined form) is rasterized on the draw thread and skipped
    /// for one frame; the codepoint-keyed <see cref="PreWarmSdfGlyph"/> would never cover it.
    /// (fontSize is accepted for symmetry with <see cref="PreWarmSdfGlyph"/>; SDF glyphs rasterize
    /// at a fixed size and the quad is scaled, so it does not affect the atlas key.)
    /// </summary>
    public void PreWarmSdfGlyphByGid(string fontPath, float fontSize, uint gid, string? type1Name = null)
    {
        _ = fontSize;
        _sdfFontAtlas?.GetGlyphByGid(fontPath, gid, type1Name);
    }

    /// <summary>
    /// Batch SDF prewarm with parallel rasterization. Hand the renderer a list of unique
    /// glyph keys to prime — it dedups against the atlas, rasterizes the missing ones across
    /// the thread pool, then inserts them serially. Use instead of looping
    /// <see cref="PreWarmSdfGlyph"/> when a page has tens-to-hundreds of unique glyphs:
    /// the per-glyph SDF distance-field computation is the expensive part and parallelizes
    /// well (4x on a 4-core box for typical architectural pages).
    /// </summary>
    public void PreWarmSdfGlyphBatch(IReadOnlyList<(string Font, System.Text.Rune Character, int CharCode, GlyphMapHint Hint)> keys)
    {
        _sdfFontAtlas?.PreRasterizeBatch(keys);
    }

    /// <summary>
    /// GID-direct <see cref="PreWarmSdfGlyphBatch"/>: batch prewarm keyed by pre-resolved glyph
    /// identity (glyph id, or PostScript name for Type1), skipping the per-key cmap resolve. The
    /// companion to <see cref="AddBatchedSdfGlyphAtBaselineByGid"/> — a consumer that draws by
    /// resolved ids prewarms by the same ids, so the two paths share atlas entries exactly.
    /// </summary>
    public void PreWarmSdfGlyphBatchByGid(IReadOnlyList<(string Font, uint Gid, string? Type1Name)> keys)
    {
        _sdfFontAtlas?.PreRasterizeBatchByGid(keys);
    }

    /// <summary>Large-tier variants of the SDF batch prewarm: prewarm display-size glyphs (drawn
    /// larger than the base raster on screen) into the large tier so they're ready before first draw
    /// — eliminating even first-time pop-in on a fresh page. When the large tier is disabled these
    /// fall back to the base atlas, since without a tier those glyphs draw from it (so single-tier
    /// hosts still prewarm every visible glyph exactly as before).</summary>
    public void PreWarmSdfGlyphBatchLarge(IReadOnlyList<(string Font, System.Text.Rune Character, int CharCode, GlyphMapHint Hint)> keys)
        => (_sdfFontAtlasLarge ?? _sdfFontAtlas)?.PreRasterizeBatch(keys);

    public void PreWarmSdfGlyphBatchByGidLarge(IReadOnlyList<(string Font, uint Gid, string? Type1Name)> keys)
        => (_sdfFontAtlasLarge ?? _sdfFontAtlas)?.PreRasterizeBatchByGid(keys);

    /// <summary>
    /// Ends the current glyph batch and issues a single draw call for all accumulated glyphs.
    /// Dispatches to TexturedPipeline (bitmap atlas) or SdfPipeline (SDF atlas) based on which
    /// Begin*GlyphBatch opened the batch.
    /// </summary>
    public void EndGlyphBatch()
    {
        if (!_glyphBatchActive) return;
        var isSdf = _glyphBatchIsSdf;
        var isSlug = _glyphBatchIsSlug;
        _glyphBatchActive = false;
        _glyphBatchIsSdf = false;
        _glyphBatchIsSlug = false;
        if (isSlug)
        {
            FlushSlugBatch();
            return;
        }

        var api = Surface.DeviceApi;
        // Slot 20 = sdfEdge: one screen pixel in distance-field units at this batch's fontSize, from which
        // the text shaders derive their AA band and edge shift (see VkSdfFontAtlas.FieldUnitsPerPixel).
        // The shaders prefer it over fwidth(dist), whose derivative spikes at median channel-switch seams
        // painted faint gray dashes under round glyphs. A bitmap batch says there what kind its glyphs are
        // (DrawBitmapGlyphRun).
        _pushConstants[20] = isSdf ? _activeSdfAtlas!.FieldUnitsPerPixel(_glyphBatchFontSize) : 0f;

        if (isSdf && _activeSdfAtlas is not null)
        {
            if (_glyphBatchVertexCount == 0) return;
            // The atlas spans one or more page textures, each its own descriptor set. Bind the SDF
            // pipeline + push constants once, then issue ONE bind(page descriptor)+draw per page.
            // Rebinding descriptor sets between draws is legal Vulkan and Adreno-safe — pages are
            // never destroyed mid-frame, unlike the old Grow() image swap.
            // Two coverage samples a pixel for small text, one from SingleSampleMinPx up; the fallback
            // pass below shares the batch's size and so this choice.
            BindPipeline(VkSdfFontAtlas.IsSingleSample(_glyphBatchFontSize)
                ? _pipelines!.SdfLargePipeline
                : _pipelines!.SdfPipeline);
            fixed (float* pPC = _pushConstants)
                api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                    VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

            for (var p = 0; p < _sdfPageVertices.Count; p++)
            {
                var list = _sdfPageVertices[p];
                if (list.Count == 0) continue;
                var vertOffset = Surface.WriteVertices(CollectionsMarshal.AsSpan(list));
                if (vertOffset == uint.MaxValue) continue; // ring full this frame; drop the page
                var descriptorSet = _activeSdfAtlas!.GetPageDescriptorSet(p);
                api.vkCmdBindDescriptorSets(_currentCmd, VkPipelineBindPoint.Graphics,
                    Surface.PipelineLayout, 0, 1, &descriptorSet, 0, null);
                var buffer = Surface.VertexBuffer;
                var vkOffset = (ulong)vertOffset;
                api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
                api.vkCmdDraw(_currentCmd, (uint)(list.Count / SdfFloatsPerVertex), 1, 0, 0); // pos.xy+uv.xy+cell/vertex
            }

            // Second pass: small-tier placeholders for not-yet-ready large-tier glyphs. Same SDF
            // pipeline, but the small atlas → its own descriptor sets and 64px AA band, so re-push
            // sdfEdge and bind its pages.
            FlushSdfFallbackGlyphs();
            return;
        }

        // Bitmap atlas path: a single contiguous vertex range, one draw (unchanged).
        if (_glyphBatchVertexCount == 0 || _glyphBatchStartOffset == uint.MaxValue) return;
        DrawBitmapGlyphRun(Surface.VertexBuffer, _glyphBatchStartOffset, _glyphBatchVertexCount);
    }

    // One draw of a run of bitmap-atlas glyph vertices: TexturedPipeline, the atlas's descriptor set and
    // the batch's push constants. EndGlyphBatch draws the run it ends; AddGlyph draws one early when the
    // ring moved to a bigger buffer under it or the next glyph is of the other kind.
    private void DrawBitmapGlyphRun(VkBuffer buffer, uint startOffset, int vertexCount)
    {
        var api = Surface.DeviceApi;
        _pushConstants[20] = _glyphBatchIsColored ? 1f : 0f; // tex.frag's isColored, in the slot of the SDF text's edge
        BindPipeline(_pipelines!.TexturedPipeline);
        var bmpDescriptor = _fontAtlas!.DescriptorSet;
        api.vkCmdBindDescriptorSets(_currentCmd, VkPipelineBindPoint.Graphics,
            Surface.PipelineLayout, 0, 1, &bmpDescriptor, 0, null);
        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);
        var bmpOffset = (ulong)startOffset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &bmpOffset);
        api.vkCmdDraw(_currentCmd, (uint)vertexCount, 1, 0, 0);
    }

    // Second flush pass for a tiered SDF batch: draws the small-tier placeholder glyphs accumulated in
    // _sdfFallbackPageVertices (see AddSdfQuad). Called from EndGlyphBatch with the SdfPipeline already
    // bound; re-pushes the small atlas's AA band and binds ITS page descriptor sets (a different atlas
    // than the batch's active large tier). No-op when there are no fallbacks (the common case).
    private void FlushSdfFallbackGlyphs()
    {
        if (_sdfFontAtlas is null) return;
        var any = false;
        foreach (var l in _sdfFallbackPageVertices) if (l.Count > 0) { any = true; break; }
        if (!any) return;

        var api = Surface.DeviceApi;
        _pushConstants[20] = _sdfFontAtlas.FieldUnitsPerPixel(_glyphBatchFontSize);
        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        for (var p = 0; p < _sdfFallbackPageVertices.Count; p++)
        {
            var list = _sdfFallbackPageVertices[p];
            if (list.Count == 0) continue;
            var vertOffset = Surface.WriteVertices(CollectionsMarshal.AsSpan(list));
            if (vertOffset == uint.MaxValue) continue; // ring full this frame; drop the page
            var descriptorSet = _sdfFontAtlas.GetPageDescriptorSet(p);
            api.vkCmdBindDescriptorSets(_currentCmd, VkPipelineBindPoint.Graphics,
                Surface.PipelineLayout, 0, 1, &descriptorSet, 0, null);
            var buffer = Surface.VertexBuffer;
            var vkOffset = (ulong)vertOffset;
            api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
            api.vkCmdDraw(_currentCmd, (uint)(list.Count / SdfFloatsPerVertex), 1, 0, 0);
        }
    }

    /// <summary>
    /// Creates a persistent vertex buffer. The buffer lives until explicitly destroyed.
    /// </summary>
    public (Vortice.Vulkan.VkBuffer Buffer, Vortice.Vulkan.VkDeviceMemory Memory) CreatePersistentVertexBuffer(ReadOnlySpan<float> data)
        => Surface.CreatePersistentVertexBuffer(data);

    public void DestroyBuffer(Vortice.Vulkan.VkBuffer buffer, Vortice.Vulkan.VkDeviceMemory memory)
        => Surface.DestroyBuffer(buffer, memory);

    /// <summary>
    /// GPU-efficient line drawing: computes a rotated quad (2 triangles) from the
    /// line endpoints and submits via the FlatPipeline in a single draw call.
    /// </summary>
    public override void DrawLine(float x0, float y0, float x1, float y1, RGBAColor32 color, int thickness = 1)
    {
        if (_pipelines is null) return;

        var dx = x1 - x0;
        var dy = y1 - y0;
        var len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 0.001f) return;

        // A box from one end to the other, thickness wide, antialiased by its own distance field
        // (AppendLineBox), so a line comes out the same in a single-sampled main pass as at 4x. It was two
        // flat triangles, smooth only where MSAA made them so (SingleSampleMainPass).
        _polyScratch.Clear();
        AppendLineBox(_polyScratch, x0, y0, x1, y1, Math.Max(thickness, 1) * 0.5f);
        DrawLineBoxes(CollectionsMarshal.AsSpan(_polyScratch), color);
    }

    /// <summary>
    /// Batched polyline: expands every segment to the antialiased box <see cref="DrawLine"/> draws and
    /// records the whole run as ONE draw (single WriteVertices + bind + push + draw), instead of the base class's
    /// one-<see cref="DrawLine"/>-per-segment loop (N draws). Geometry is identical to calling
    /// <see cref="DrawLine"/> per consecutive pair; no join handling (matches the base contract).
    /// </summary>
    public override void DrawPolyline(ReadOnlySpan<(float X, float Y)> points, RGBAColor32 color, int thickness = 1)
    {
        if (_pipelines is null || points.Length < 2) return;

        var hw = Math.Max(thickness, 1) * 0.5f;
        _polyScratch.Clear();
        for (var i = 1; i < points.Length; i++)
            AppendLineBox(_polyScratch, points[i - 1].X, points[i - 1].Y, points[i].X, points[i].Y, hw);

        DrawLineBoxes(CollectionsMarshal.AsSpan(_polyScratch), color);
    }

    /// <summary>
    /// Batched dashed polyline: every visible dash across every segment becomes one rotated quad, and
    /// the whole run records as ONE draw. Dash pattern resets at each vertex (no phase
    /// continuity), matching the base <c>DrawLineDashed</c> semantics. Degrades to
    /// <see cref="DrawPolyline"/> when either length is non-positive.
    /// </summary>
    public override void DrawPolylineDashed(ReadOnlySpan<(float X, float Y)> points, RGBAColor32 color,
        float dashLength, float gapLength, int thickness = 1)
    {
        if (_pipelines is null || points.Length < 2) return;
        if (dashLength <= 0f || gapLength <= 0f) { DrawPolyline(points, color, thickness); return; }

        var hw = Math.Max(thickness, 1) * 0.5f;
        var period = dashLength + gapLength;
        _polyScratch.Clear();
        for (var i = 1; i < points.Length; i++)
        {
            float x0 = points[i - 1].X, y0 = points[i - 1].Y;
            var dx = points[i].X - x0;
            var dy = points[i].Y - y0;
            var len = MathF.Sqrt(dx * dx + dy * dy);
            if (len <= 0f) continue;
            var ux = dx / len;
            var uy = dy / len;
            for (var t = 0f; t < len; t += period)
            {
                var dashEnd = MathF.Min(t + dashLength, len);
                AppendLineBox(_polyScratch, x0 + ux * t, y0 + uy * t, x0 + ux * dashEnd, y0 + uy * dashEnd, hw);
            }
        }

        DrawLineBoxes(CollectionsMarshal.AsSpan(_polyScratch), color);
    }

    // Floats per vertex of a line box: the round-rect pipeline's position, offset from the box centre,
    // half extents and corner radius (roundrect.vert).
    private const int LineBoxFloatsPerVertex = 7;

    // Appends one segment as the round-rect pipeline's quad (6 vertices): a box from one end to the other,
    // 2*hw wide, with square ends and no rounding. Its coverage is a signed distance in the box's own frame,
    // feathered over a pixel (roundrect.frag), so it antialiases whatever the pass's sample count and at
    // any angle. The quad reaches a pixel past the box on every side so that feather is drawn. Degenerate
    // (zero-length) segments are skipped.
    private static void AppendLineBox(List<float> dst, float x0, float y0, float x1, float y1, float hw)
    {
        var dx = x1 - x0;
        var dy = y1 - y0;
        var len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 0.001f) return;

        var halfLen = len * 0.5f;
        var ux = dx / len; var uy = dy / len;        // along the line
        var vx = -uy; var vy = ux;                   // across it
        var cx = (x0 + x1) * 0.5f; var cy = (y0 + y1) * 0.5f;
        var ex = halfLen + 1f;
        var ey = hw + 1f;
        // Each vertex added float by float: a collection expression handed to AddRange is an array (and a wrapper
        // around it) made for every vertex, twelve objects for every line drawn (traced 2026-11-25: 8 MB in 18 s of
        // an atlas with an object's panel open, its night curve alone).
        Vertex(dst, -ex, -ey); Vertex(dst, ex, -ey); Vertex(dst, ex, ey);
        Vertex(dst, -ex, -ey); Vertex(dst, ex, ey); Vertex(dst, -ex, ey);

        void Vertex(List<float> d, float along, float across)
        {
            d.Add(cx + ux * along + vx * across);
            d.Add(cy + uy * along + vy * across);
            d.Add(along);
            d.Add(across);
            d.Add(halfLen);
            d.Add(hw);
            d.Add(0f);
        }
    }

    // One draw of the line boxes AppendLineBox accumulated.
    private void DrawLineBoxes(ReadOnlySpan<float> vertices, RGBAColor32 color)
    {
        if (_pipelines is null || vertices.Length < 6 * LineBoxFloatsPerVertex) return;
        var api = Surface.DeviceApi;
        SetColor(color);
        _pushConstants[20] = 0f; // unused by this shader; keep the shared block well-defined
        var offset = Surface.WriteVertices(vertices);
        if (offset == uint.MaxValue) return;

        BindPipeline(_pipelines.RoundRectPipeline);
        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, (uint)(vertices.Length / LineBoxFloatsPerVertex), 1, 0, 0);
    }

    public override void DrawRectangle(in RectInt rect, RGBAColor32 strokeColor, int strokeWidth)
    {
        if (_pipelines is null) return;

        var api = Surface.DeviceApi;
        var x0 = (float)rect.UpperLeft.X;
        var y0 = (float)rect.UpperLeft.Y;
        var x1 = (float)rect.LowerRight.X;
        var y1 = (float)rect.LowerRight.Y;
        var sw = (float)strokeWidth;

        // All four sides share the pipeline and color — emit one 24-vertex draw instead of
        // four FillRectangle calls (4x bind + push constants + bind buffers + draw).
        Span<float> verts = stackalloc float[48];
        WriteQuad(verts, 0, x0, y0, x1, y0 + sw);             // top
        WriteQuad(verts, 12, x0, y1 - sw, x1, y1);            // bottom
        WriteQuad(verts, 24, x0, y0 + sw, x0 + sw, y1 - sw);  // left
        WriteQuad(verts, 36, x1 - sw, y0 + sw, x1, y1 - sw);  // right

        SetColor(strokeColor);
        var offset = Surface.WriteVertices(verts);
        if (offset == uint.MaxValue) return;

        BindPipeline(_pipelines.FlatPipeline);
        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, 24, 1, 0, 0);
    }

    private static void WriteQuad(Span<float> dst, int at, float x0, float y0, float x1, float y1)
    {
        dst[at + 0] = x0; dst[at + 1] = y0;
        dst[at + 2] = x1; dst[at + 3] = y0;
        dst[at + 4] = x1; dst[at + 5] = y1;
        dst[at + 6] = x0; dst[at + 7] = y0;
        dst[at + 8] = x1; dst[at + 9] = y1;
        dst[at + 10] = x0; dst[at + 11] = y1;
    }

    public override void FillEllipse(in RectInt rect, RGBAColor32 fillColor)
    {
        // DIR.Lib's one rect-to-corners expansion, so this backend and WebGL cannot each pick their own.
        var (c00, c10, c11, c01) = EllipseCorners(rect);
        FillEllipse(c00, c10, c11, c01, fillColor);
    }

    /// <summary>
    /// Fills the ellipse inscribed in an arbitrary parallelogram — so a rotated or sheared ellipse,
    /// which the <see cref="RectInt"/> overload cannot express.
    /// </summary>
    /// <remarks>
    /// The corners are the images of the unit square's, in the order (-1,-1), (+1,-1), (+1,+1),
    /// (-1,+1), and the shape drawn is the image of the unit DISC under that same map. Any affine
    /// transform of a circle is an ellipse, so passing a CTM's transformed corners is all that
    /// rotation and shear require: the local coordinate is a plain varying, interpolating it across
    /// a parallelogram inverts the map exactly, and its screen-space derivative is the gradient the
    /// pixel-distance rule on the base declaration divides by, so the edge is anti-aliased too.
    /// <para>
    /// Pass a genuine parallelogram: <paramref name="c01"/> is not free, it must be
    /// <c>c00 + c11 - c10</c>. A quad that is not one is not the image of a square under any affine
    /// map, so the two triangles disagree about where the centre is and the result is two clipped
    /// half-discs meeting at a seam rather than one ellipse.
    /// </para>
    /// </remarks>
    /// <param name="c00">Image of local (-1,-1).</param>
    /// <param name="c10">Image of local (+1,-1).</param>
    /// <param name="c11">Image of local (+1,+1).</param>
    /// <param name="c01">Image of local (-1,+1).</param>
    public override void FillEllipse((float X, float Y) c00, (float X, float Y) c10,
                                     (float X, float Y) c11, (float X, float Y) c01,
                                     RGBAColor32 fillColor)
        => EllipseQuad(c00, c10, c11, c01, fillColor, strokeWidth: 0f);

    /// <summary>
    /// The one draw behind every ellipse entry point: six vertices of <c>pos + local</c> through the
    /// EllipsePipeline, with <paramref name="strokeWidth"/> in PIXELS, 0 being the fill. The rule the
    /// shader evaluates is the one on the base's corner <c>DrawEllipse(c00, c10, c11, c01, colour, strokeWidth)</c>,
    /// and so is the footprint: the corners grown by <c>w/2 + 1</c> px along each axis, which is
    /// where the anti-aliased rim lands. <c>ellipseinst.vert</c> pads its instances the same way.
    /// </summary>
    private void EllipseQuad((float X, float Y) c00, (float X, float Y) c10,
                             (float X, float Y) c11, (float X, float Y) c01,
                             RGBAColor32 color, float strokeWidth)
    {
        if (_pipelines is null) return;

        var api = Surface.DeviceApi;

        // The corners imply the axes, as in the base default: c10 - c00 spans 2u, c01 - c00 spans 2v.
        // c11 is implied by the other three and is not read.
        var ux = (c10.X - c00.X) * 0.5f;
        var uy = (c10.Y - c00.Y) * 0.5f;
        var vx = (c01.X - c00.X) * 0.5f;
        var vy = (c01.Y - c00.Y) * 0.5f;
        var cx = c00.X + ux + vx;
        var cy = c00.Y + uy + vy;

        var pad = (strokeWidth * 0.5f) + 1f;
        var eu = 1f + (pad / MathF.Max(MathF.Sqrt((ux * ux) + (uy * uy)), 1e-6f));
        var ev = 1f + (pad / MathF.Max(MathF.Sqrt((vx * vx) + (vy * vy)), 1e-6f));

        ReadOnlySpan<float> vertices =
        [
            cx - (eu * ux) - (ev * vx), cy - (eu * uy) - (ev * vy), -eu, -ev,
            cx + (eu * ux) - (ev * vx), cy + (eu * uy) - (ev * vy),  eu, -ev,
            cx + (eu * ux) + (ev * vx), cy + (eu * uy) + (ev * vy),  eu,  ev,
            cx - (eu * ux) - (ev * vx), cy - (eu * uy) - (ev * vy), -eu, -ev,
            cx + (eu * ux) + (ev * vx), cy + (eu * uy) + (ev * vy),  eu,  ev,
            cx - (eu * ux) + (ev * vx), cy - (eu * uy) + (ev * vy), -eu,  ev
        ];

        SetColor(color);
        _pushConstants[20] = strokeWidth;
        var offset = Surface.WriteVertices(vertices);
        if (offset == uint.MaxValue) return;

        BindPipeline(_pipelines.EllipsePipeline);
        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, 6, 1, 0, 0);
    }

    /// <summary>
    /// Rounded-rect fill as a SINGLE distance-field quad, replacing the base class's one-span-per-row
    /// scanline fallback: one draw instead of one per row, and antialiased corners into the bargain.
    /// <para>
    /// A zero (or negative) radius delegates to <see cref="FillRectangle"/>, so the square path is
    /// untouched -- callers can thread a radius through unconditionally. The radius is clamped to half
    /// the shorter side, matching the base class, so an over-large value degrades to a stadium or a
    /// circle rather than inverting the arc.
    /// </para>
    /// </summary>
    public override void FillRoundedRectangle(in RectInt rect, RGBAColor32 fillColor, float cornerRadius)
    {
        if (_pipelines is null) return;

        var x0 = (float)Math.Min(rect.UpperLeft.X, rect.LowerRight.X);
        var x1 = (float)Math.Max(rect.UpperLeft.X, rect.LowerRight.X);
        var y0 = (float)Math.Min(rect.UpperLeft.Y, rect.LowerRight.Y);
        var y1 = (float)Math.Max(rect.UpperLeft.Y, rect.LowerRight.Y);
        var halfW = (x1 - x0) * 0.5f;
        var halfH = (y1 - y0) * 0.5f;
        if (halfW <= 0f || halfH <= 0f) return;

        var radius = MathF.Min(cornerRadius, MathF.Min(halfW, halfH));
        if (radius <= 0f)
        {
            FillRectangle(rect, fillColor);
            return;
        }

        var api = Surface.DeviceApi;

        // Per vertex: screen pos, offset-from-centre (px), half extents (px), radius (px). The last two
        // are the same at all six vertices -- constant across the quad, so interpolation reproduces them
        // exactly and the shared push-constant block never has to grow. See roundrect.vert.
        ReadOnlySpan<float> vertices =
        [
            x0, y0, -halfW, -halfH, halfW, halfH, radius,
            x1, y0,  halfW, -halfH, halfW, halfH, radius,
            x1, y1,  halfW,  halfH, halfW, halfH, radius,
            x0, y0, -halfW, -halfH, halfW, halfH, radius,
            x1, y1,  halfW,  halfH, halfW, halfH, radius,
            x0, y1, -halfW,  halfH, halfW, halfH, radius
        ];

        SetColor(fillColor);
        _pushConstants[20] = 0f; // the ellipse strokeWidth slot is unused by this shader; keep the shared block well-defined
        var offset = Surface.WriteVertices(vertices);
        if (offset == uint.MaxValue) return;

        BindPipeline(_pipelines.RoundRectPipeline);
        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, 6, 1, 0, 0);
    }

    /// <summary>
    /// GPU-efficient ellipse outline via the EllipsePipeline ring shader.
    /// </summary>
    public override void DrawEllipse(in RectInt rect, RGBAColor32 strokeColor, float strokeWidth)
        => DrawEllipseOutline(rect, strokeColor, strokeWidth);

    /// <summary>
    /// Draws an ellipse outline (ring) with the given stroke width in pixels. Nothing is converted
    /// here: the rect expands through DIR.Lib's one <c>EllipseCorners</c> and the stroke goes to the
    /// shader as the pixel width it is. This used to derive a local hole fraction from the LONGER
    /// semi-axis while WebGL derived its own from the SHORTER, so the same call drew two different
    /// rings; with the rule on the abstraction there is nothing left to derive.
    /// </summary>
    public void DrawEllipseOutline(in RectInt rect, RGBAColor32 strokeColor, float strokeWidth)
    {
        var (c00, c10, c11, c01) = EllipseCorners(rect);
        DrawEllipse(c00, c10, c11, c01, strokeColor, strokeWidth);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One <c>vkCmdDraw</c> of six vertices through the EllipsePipeline, in place of the base
    /// coverage default; the rule both implement is stated once on the base declaration.
    /// </remarks>
    public override void DrawEllipse((float X, float Y) c00, (float X, float Y) c10,
                                     (float X, float Y) c11, (float X, float Y) c01,
                                     RGBAColor32 strokeColor, float strokeWidth)
    {
        if (strokeWidth <= 0f) return;
        EllipseQuad(c00, c10, c11, c01, strokeColor, strokeWidth);
    }

    // The centre-plus-semi-axes forms are NOT repeated here. They are non-virtual on
    // Renderer<TSurface>, which expands them to their own corners and reaches the two overrides
    // above, so every backend speaks that form and this one overrides one method per shape. They
    // were a second pair of entry points into EllipseQuad while the API was Vulkan-only; once the
    // shape is declared on the abstraction, a copy here would be the drift the quad refactor
    // removed in the first place.

    /// <summary>
    /// Floats per instance for <see cref="DrawEllipseInstances"/>: <c>centre(2), axisU(2), axisV(2),
    /// strokeWidth(1), colour(4)</c> = 11, matching the attribute layout the pipeline declares.
    /// </summary>
    public const int EllipseInstanceFloats = 11;

    /// <summary>
    /// Writes one instance for <see cref="DrawEllipseInstances"/> into <paramref name="dst"/>, which
    /// must be at least <see cref="EllipseInstanceFloats"/> long. Exists so the layout is stated once
    /// here rather than open-coded by every caller building a buffer.
    /// </summary>
    public static void WriteEllipseInstance(Span<float> dst, (float X, float Y) centre,
                                            (float X, float Y) semiAxisU, (float X, float Y) semiAxisV,
                                            float strokeWidth, RGBAColor32 color)
    {
        dst[0] = centre.X;      dst[1] = centre.Y;
        dst[2] = semiAxisU.X;   dst[3] = semiAxisU.Y;
        dst[4] = semiAxisV.X;   dst[5] = semiAxisV.Y;
        dst[6] = MathF.Max(strokeWidth, 0f); // pixels; 0 fills
        dst[7] = color.RedF;    dst[8] = color.GreenF;
        dst[9] = color.BlueF;   dst[10] = color.AlphaF;
    }

    /// <summary>
    /// Draws every ellipse in <paramref name="instances"/> in ONE call — the bulk counterpart of
    /// <see cref="FillEllipse(in RectInt, RGBAColor32)"/>, for when there are hundreds or
    /// thousands of them and a call apiece would be the cost rather than the shading.
    /// </summary>
    /// <remarks>
    /// Each instance carries its own stroke width in pixels (0 fills) and its own colour, so one call
    /// covers fills and rings in
    /// mixed colours; nothing per-draw is read from the push block but the projection. Build the
    /// buffer with <see cref="WriteEllipseInstance"/>, <see cref="EllipseInstanceFloats"/> apiece.
    /// <para>
    /// Instances are written to the per-frame vertex ring like any other geometry, so a buffer too
    /// large for the remaining slot is dropped for the frame exactly as an over-long vertex run is —
    /// the ring grows at the next frame start and the redraw succeeds.
    /// </para>
    /// </remarks>
    /// <param name="instances">Tightly packed instances; length must be a multiple of
    /// <see cref="EllipseInstanceFloats"/>.</param>
    public void DrawEllipseInstances(ReadOnlySpan<float> instances)
    {
        if (_pipelines is null || instances.IsEmpty) return;
        if (instances.Length % EllipseInstanceFloats != 0)
        {
            throw new ArgumentException(
                $"Length must be a multiple of {EllipseInstanceFloats}; got {instances.Length}.",
                nameof(instances));
        }

        var api = Surface.DeviceApi;
        var offset = Surface.WriteVertices(instances);
        if (offset == uint.MaxValue) return;

        BindPipeline(_pipelines.EllipseInstancedPipeline);
        fixed (float* pPC = _pushConstants)
            api.vkCmdPushConstants(_currentCmd, Surface.PipelineLayout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 84, pPC);

        var buffer = Surface.VertexBuffer;
        var vkOffset = (ulong)offset;
        api.vkCmdBindVertexBuffers(_currentCmd, 0, 1, &buffer, &vkOffset);
        api.vkCmdDraw(_currentCmd, 6, (uint)(instances.Length / EllipseInstanceFloats), 0, 0);
    }

    public override void DrawText(ReadOnlySpan<char> text, string fontFamily, float fontSize,
        RGBAColor32 fontColor, in RectInt layout, TextAlign horizAlignment = TextAlign.Center,
        TextAlign vertAlignment = TextAlign.Near)
    {
        if (_pipelines is null || _sdfFontAtlas is null || text.IsEmpty)
            return;

        // Split on '\n' without materializing a string or string[] — DrawText runs every
        // frame for every UI label, so this path must stay allocation-free.
        var lineCount = text.Count('\n') + 1;

        var glyphScale = _sdfFontAtlas!.GetGlyphScale(fontSize);
        var lineHeight = DIR.Lib.TextBaseline.LineHeight(fontSize);
        var totalHeight = lineCount * lineHeight;

        var layoutX = (float)layout.UpperLeft.X;
        var layoutY = (float)layout.UpperLeft.Y;
        var layoutW = (float)layout.Width;
        var layoutH = (float)layout.Height;

        // What the scissor would discard is not shaped at all (TextCulling). A pass paints inside _damageRegion and
        // nowhere else, whichever target is bound: the whole surface on a full frame, a strip on one that repaints a
        // clock, the layer's own area in a cached layer. Under a content transform the layout is not in the pass's
        // pixels, and the text is drawn as it always was.
        if (_contentTransform.IsIdentity
            && !TextCulling.MayReach(text.Length, lineCount, fontSize, lineHeight, horizAlignment,
                layoutX, layoutY, layoutW, layoutH,
                _damageRegion.X, _damageRegion.Y, _damageRegion.W, _damageRegion.H))
        {
            return;
        }

        var startY = vertAlignment switch
        {
            TextAlign.Center => layoutY + (layoutH - totalHeight) / 2f,
            TextAlign.Far => layoutY + layoutH - totalHeight,
            _ => layoutY
        };

        // Open the SDF batch up front. Begin/EndGlyphBatch handles pipeline bind +
        // descriptor set + push constants + vkCmdDraw -- one set of commands per batch
        // run instead of one per glyph. Emoji (color) glyphs interrupt the SDF run and
        // switch to a bitmap batch; switching back reopens an SDF batch.
        BeginSdfGlyphBatch(fontColor, fontSize, allowLargeTier: false);
        var inSdfBatch = true;

        var remaining = text;
        for (var lineIdx = 0; lineIdx < lineCount; lineIdx++)
        {
            var nl = remaining.IndexOf('\n');
            var line = nl < 0 ? remaining : remaining[..nl];
            if (nl >= 0) remaining = remaining[(nl + 1)..];
            if (line.IsEmpty) continue;

            // Shape the line once; both passes below iterate the shaped run. AdvanceShaper yields
            // one glyph per rune in input order (byte-identical to the old EnumerateRunes loops),
            // sourcing base metrics from the atlas as before; a real shaper substitutes/kerns. The
            // shaper contributes only XAdvanceAdjust (kern/GPOS advance) + X/YOffset, all zero by
            // default. Color-glyph routing still keys off the source codepoint (sg.Source), not id.
            TextShaper.Shape(line, fontFamily, fontSize, _sdfFontAtlas.Rasterizer, _shapedLine);

            // Compute visual text metrics (scaled from SDF raster size to display size)
            var advanceSum = 0f;
            var firstBearingX = 0f;
            var lastRightEdge = 0f;
            var maxAscent = 0f;
            var maxDescent = 0f;
            var first = true;
            _lineAdvances.Clear();
            foreach (ref readonly var sg in CollectionsMarshal.AsSpan(_shapedLine))
            {
                var mc = sg.Source;
                // Use bitmap atlas metrics for color glyphs (emoji)
                var isEmoji = mc.Value >= 0x1F000
                    || (mc.Value >= 0x2600 && mc.Value <= 0x27BF)
                    || (mc.Value >= 0xFE00 && mc.Value <= 0xFE0F)
                    || mc.Value == 0x200D;
                float scaledBearingX, scaledBearingY, scaledWidth, scaledHeight, scaledAdvance;
                if (isEmoji && _fontAtlas is not null)
                {
                    var bg = ResolveBitmapGlyph(sg, fontFamily, fontSize);
                    var bScale = VkFontAtlas.GetGlyphScale(fontSize);
                    scaledBearingX = bg.BearingX * bScale;
                    scaledBearingY = bg.BearingY * bScale;
                    scaledWidth = bg.Width * bScale;
                    scaledHeight = bg.Height * bScale;
                    scaledAdvance = bg.AdvanceX * bScale;
                }
                else
                {
                    var g = MeasureSdfGlyph(_sdfFontAtlas, sg, fontFamily, fontSize);
                    scaledBearingX = g.BearingX * glyphScale;
                    scaledBearingY = g.BearingY * glyphScale;
                    scaledWidth = g.Width * glyphScale;
                    scaledHeight = g.Height * glyphScale;
                    scaledAdvance = g.AdvanceX * glyphScale;
                }
                if (first && scaledWidth > 0) { firstBearingX = scaledBearingX; first = false; }
                if (scaledWidth > 0) { lastRightEdge = advanceSum + sg.XOffset + scaledBearingX + scaledWidth; }
                if (scaledBearingY > maxAscent) maxAscent = scaledBearingY;
                var descent = scaledHeight - scaledBearingY;
                if (descent > maxDescent) maxDescent = descent;
                _lineAdvances.Add(scaledAdvance);
                advanceSum += scaledAdvance + sg.XAdvanceAdjust;
            }
            var visualWidth = first ? advanceSum : lastRightEdge - firstBearingX;

            var penX = horizAlignment switch
            {
                TextAlign.Center => layoutX + (layoutW - visualWidth) / 2f - firstBearingX,
                TextAlign.Far => layoutX + layoutW - visualWidth - firstBearingX,
                _ => layoutX
            };
            var penY = startY + lineIdx * lineHeight;

            // The FACE's metrics, not this run's ink: measuring the ink makes the baseline depend on
            // which letters are present, so independently drawn labels of one size cannot share one.
            // Falls back to the ink for a face that declares no hhea.
            var faceMetrics = _sdfFontAtlas.Rasterizer.GetVerticalMetrics(fontFamily, fontSize);
            var (baseAscent, baseDescent) = faceMetrics is { } fm
                ? (fm.Ascent, fm.Descent)
                : (maxAscent, maxDescent);
            var baseline = penY + DIR.Lib.TextBaseline.WithinLine(lineHeight, baseAscent, baseDescent);

            var drawn = 0;
            foreach (ref readonly var sg in CollectionsMarshal.AsSpan(_shapedLine))
            {
                var ch = sg.Source;
                var glyphAdvance = _lineAdvances[drawn++];
                // Color glyphs (emoji, symbols) can't render through the single-channel
                // SDF atlas. Fall back to the RGBA bitmap atlas + TexturedPipeline.
                var isColorGlyph = ch.Value >= 0x1F000 // Supplementary symbols & emoji
                    || (ch.Value >= 0x2600 && ch.Value <= 0x27BF) // Misc symbols, Dingbats
                    || (ch.Value >= 0xFE00 && ch.Value <= 0xFE0F) // Variation selectors
                    || (ch.Value >= 0x200D && ch.Value <= 0x200D); // ZWJ

                if (isColorGlyph && _fontAtlas is not null)
                {
                    if (inSdfBatch)
                    {
                        EndGlyphBatch();
                        BeginGlyphBatch(fontColor);
                        inSdfBatch = false;
                    }

                    var bitmapGlyph = ResolveBitmapGlyph(sg, fontFamily, fontSize, skipUnflushed: true);
                    var bScale = VkFontAtlas.GetGlyphScale(fontSize);
                    if (bitmapGlyph.Width > 0)
                    {
                        var bgx0 = penX + bitmapGlyph.BearingX * bScale + sg.XOffset;
                        var bgy0 = baseline - bitmapGlyph.BearingY * bScale - sg.YOffset;
                        AddBatchedGlyph(in bitmapGlyph, fontSize, bgx0, bgy0);
                    }
                    penX += glyphAdvance + sg.XAdvanceAdjust;
                    continue;
                }

                // SDF path for regular text glyphs
                if (!inSdfBatch)
                {
                    EndGlyphBatch();
                    BeginSdfGlyphBatch(fontColor, fontSize, allowLargeTier: false);
                    inSdfBatch = true;
                }

                var glyph = ResolveSdfGlyph(sg, fontFamily, fontSize, skipUnflushed: true,
                    rasterizeOnMiss: !RasterizeGlyphsInBackground);
                if (glyph.Width > 0)
                {
                    // gx0/gy0 is the TEXTURE quad top-left (BearingX/Y already include the
                    // SDF spread). AddBatchedSdfGlyph expects INK top-left and internally
                    // shifts by -pad to get texture top-left; adding pad here converts.
                    var pad = glyph.Spread * glyphScale;
                    var inkX = penX + glyph.BearingX * glyphScale + pad + sg.XOffset;
                    var inkY = baseline - glyph.BearingY * glyphScale + pad - sg.YOffset;
                    AddBatchedSdfGlyph(in glyph, inkX, inkY);
                }
                penX += glyphAdvance + sg.XAdvanceAdjust;
            }
        }

        // Flush the final batch (SDF or bitmap, whichever was last).
        EndGlyphBatch();
    }

    public override void Dispose()
    {
        _rendererDisposed = true;
        // The pipelines and atlases below may still be in use by a frame in flight: every host disposes the renderer
        // BEFORE its context, whose drain came too late for them (VUID-vkDestroyPipeline-pipeline-00765). Bounded, and
        // skipped on a GPU already known stuck; on a timeout they are destroyed anyway, since this is teardown with no
        // rebuild behind it and ending the app beats hanging on a wedged device. A context disposed first has drained.
        if (!Surface.IsDisposed)
        {
            Surface.TryWaitAllFramesIdle("renderer dispose");
        }

        _slugGlyphStore?.Dispose();
        _slugGlyphStore = null;
        _sdfFontAtlas?.Dispose();
        _sdfFontAtlas = null;
        _sdfFontAtlasLarge?.Dispose();
        _sdfFontAtlasLarge = null;
        _fontAtlas?.Dispose();
        _fontAtlas = null;
        if (_heldRasterizerOwned) _heldRasterizer?.Dispose();
        _heldRasterizer = null;
        _mainPipelines.Dispose(LogSingleSampleFailed);
        _mainPipelinesNoDepth.Dispose(LogSingleSampleFailed);
        _singleSamplePipelines.Dispose(LogSingleSampleFailed);
        _singleSamplePipelinesNoDepth.Dispose(LogSingleSampleFailed);
        _pipelines = _savedLayerPipelines = _savedThumbnailPipelines = null;
    }

    /// <inheritdoc/>
    public override ContentTransform ContentTransform
    {
        get => _contentTransform;
        set
        {
            _contentTransform = value;
            UpdateProjection(); // refold into the cached push-constant matrix
        }
    }

    private void UpdateProjection()
    {
        var w = (float)_width;
        var h = (float)_height;

        // Device→NDC orthographic as a 2D affine (Vulkan Y already points down, so no Y-flip here):
        //   (x, y) → (2x/w − 1, 2y/h − 1).
        var proj = new Matrix3x2(
            2f / w, 0f,
            0f, 2f / h,
            -1f, -1f);

        // Fold the content→device transform in front of it: content → device → NDC. This is the only
        // matrix MULTIPLY, and it stays 2×3 — the transform is a pure affine (no perspective, no z), so a
        // 4×4 multiply would waste half its lanes. System.Numerics keeps it to the six real coefficients.
        // Identity _contentTransform leaves `mvp` == `proj`, so the upload below is byte-identical to the
        // plain screen-space projection this method used to write.
        var mvp = _contentTransform.ToMatrix3x2() * proj;

        // Widen the composed affine into the mat4 the vertex shaders multiply (gl_Position = proj *
        // vec4(pos, 0, 1)). The push-constant block is a column-major GLSL mat4: the linear part lands in
        // slots 0/1/4/5, the translation in the last column (12/13), and the z/w rows are constants (all
        // geometry is z = 0, so m22 = −1 leaves clip.z = 0 exactly as before).
        Array.Clear(_pushConstants, 0, 16);
        _pushConstants[0] = mvp.M11;
        _pushConstants[1] = mvp.M12;
        _pushConstants[4] = mvp.M21;
        _pushConstants[5] = mvp.M22;
        _pushConstants[10] = -1f;         // z passthrough (clip.z = 0 for z = 0 geometry)
        _pushConstants[12] = mvp.M31;     // translation x
        _pushConstants[13] = mvp.M32;     // translation y
        _pushConstants[15] = 1f;
    }

    private void SetColor(RGBAColor32 color)
    {
        _pushConstants[16] = color.Red / 255f;
        _pushConstants[17] = color.Green / 255f;
        _pushConstants[18] = color.Blue / 255f;
        _pushConstants[19] = color.Alpha / 255f;
    }
}
