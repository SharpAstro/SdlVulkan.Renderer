using Microsoft.Extensions.Logging;
using System.Diagnostics;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace SdlVulkan.Renderer;

/// <summary>
/// Per-window swapchain + frame loop. Owns the surface, swapchain, framebuffers, per-frame sync,
/// the per-frame vertex ring, and the per-frame command buffers. The device-level state (logical
/// device, queue, command pool, render pass, descriptor pool/layout, pipeline layout) lives in a
/// shared <see cref="VulkanDevice"/> that this context references and forwards — so several windows
/// can present from one device. A context disposes the device only when it created it (the
/// single-window and offscreen paths); shared-device windows leave teardown to the device owner.
/// </summary>
public sealed unsafe partial class VulkanContext : IDisposable
{
    private readonly VulkanDevice _dev;
    private readonly bool _ownsDevice;
    private readonly uint _vertexBufferSize;
    /// <summary>
    /// Number of frames in flight on the GPU. Exposed so side-car resources
    /// (per-frame ring buffers, staging uploads) can size themselves to match
    /// the renderer's own per-frame sync discipline. Pair with
    /// <see cref="CurrentFrame"/> to index ring-buffered resources.
    /// </summary>
    public const int MaxFramesInFlight = 2;
    // Cap the per-frame in-flight fence wait (ns) so a never-signaled fence can't hard-freeze the loop.
    // 500ms is still tens of times a normal frame; only a stuck or starved GPU reaches it. The FIRST
    // timeout flips the context into "stuck" mode, where subsequent BeginFrame attempts poll the SAME
    // fence with a short wait instead - each retry is then nearly free, so the event loop keeps pumping
    // input between attempts (see SdlEventLoop's Timeout handling) instead of going blind for the full
    // cap. A successful wait (or RecoverFromGpuError rebuilding the sync objects) clears stuck mode.
    // A timeout is NOT destructive by itself: the loop only escalates into the sync+swapchain rebuild
    // after the fence has been stuck for a sustained period - a fence that is merely late (heavy frame,
    // TDR in progress, or a DirectML/ONNX compute job hogging the same hardware) signals on a later
    // poll and rendering resumes with zero teardown.
    private const ulong FenceWaitTimeoutNs = 500_000_000UL;
    private const ulong FenceStuckPollTimeoutNs = 10_000_000UL;
    // Set when a swapchain image acquire timed out; later attempts then poll with the short timeout, as a
    // stuck fence's do, so the loop stays responsive. Cleared by the next acquire that succeeds.
    private bool _acquireStuck;
    // Cap (ns) for the device drain on the UI-thread recovery/resize paths (see TryDrainDevice).
    // 1s is well past any legitimate frame; reaching it means the GPU is genuinely wedged, in
    // which case we force the teardown rather than block the UI thread on an unbounded wait.
    private const ulong DrainTimeoutNs = 1_000_000_000UL;

    // Set when the event loop has given up waiting for a sacrificial recovery task and declared the
    // device abandoned. Two independent bounded waits meet here, and each is correct alone: the loop
    // stops waiting after GpuWedgeRecoveryDeadlineMs, and TryDrainDevice below stops waiting after
    // DrainTimeoutNs and then FORCES its teardown. So the abandoned task is not, as the loop's comment
    // assumed, a permanently blocked thread -- it is guaranteed to wake up and carry on rebuilding,
    // into a process that has already torn its device down. Observed as an access violation inside
    // vkGetPhysicalDeviceSurfaceCapabilitiesKHR, reached from CreateSwapchain, on a surface Dispose
    // had destroyed (the handle is not nulled, so it is dangling rather than Null and no null check
    // would have caught it).
    //
    // Volatile because it is written by the render thread and read by the recovery task.
    private volatile bool _abandoned;

    /// <summary>
    /// Whether the event loop has abandoned an in-flight recovery on this context. Once true, the
    /// context is terminal: recovery stops at its next checkpoint and <see cref="Dispose"/> leaks
    /// rather than frees.
    /// </summary>
    public bool IsAbandoned => _abandoned;

    /// <summary>
    /// Declare this context abandoned, after the event loop has stopped waiting for a recovery task
    /// it can no longer account for.
    /// </summary>
    /// <remarks>
    /// One-way and idempotent. Call this BEFORE tearing anything down: the abandoned task may still
    /// be running, so this is the only thing that stops it touching handles the teardown is about to
    /// invalidate.
    /// </remarks>
    public void Abandon() => _abandoned = true;

    // Per-window fence-stuck state. Wrapped in a property so the one setter is the single writer
    // that also mirrors the state onto the shared device (_dev.IsGpuStuck) — that way device-level
    // teardown and cross-component render-thread drains can consult one known-good signal, and no
    // call site can set the fence state without the device flag following it.
    private bool _fenceWaitStuckBacking;
    private bool _fenceWaitStuck
    {
        get => _fenceWaitStuckBacking;
        set
        {
            _fenceWaitStuckBacking = value;
            _dev.IsGpuStuck = value;
        }
    }

    /// <summary>
    /// True when this window's GPU work is known wedged (its per-frame fence is timing out). Lets
    /// render-thread consumers (e.g. buffer-swap drains) skip an unbounded device wait that would
    /// hang while the GPU is stuck.
    /// </summary>
    public bool IsGpuStuck => _fenceWaitStuck;

    /// <summary>The shared device backing this window. GPU resources reused across windows (font
    /// atlases, textures, pipelines) are created against this rather than the context.</summary>
    public VulkanDevice GraphicsDevice => _dev;

    // Device-level members, forwarded to the shared VulkanDevice. Kept on the context so existing
    // consumers (VkRenderer, VkFontAtlas, VkTexture, side-car pipelines) that read ctx.Device /
    // ctx.RenderPass / ctx.PipelineLayout etc. continue to work whether or not the device is shared.
    public VkInstance Instance => _dev.Instance;
    public VkInstanceApi InstanceApi => _dev.InstanceApi;
    public VkPhysicalDevice PhysicalDevice => _dev.PhysicalDevice;
    public VkDevice Device => _dev.Device;
    public VkDeviceApi DeviceApi => _dev.DeviceApi;
    public VkQueue GraphicsQueue => _dev.GraphicsQueue;
    public uint GraphicsQueueFamily => _dev.GraphicsQueueFamily;
    /// <summary>What offsets and extents a buffer→image copy may use on this queue — (0,0,0) means
    /// whole subresources only. See <see cref="ImageTransferGranularity"/>.</summary>
    public VkExtent3D MinImageTransferGranularity => _dev.MinImageTransferGranularity;
    public VkCommandPool CommandPool => _dev.CommandPool;
    public VkRenderPass RenderPass => _dev.RenderPass;

    /// <summary>The depth-less variant of <see cref="RenderPass"/>: the same shape without the depth attachment,
    /// which every target is on until a mesh asks for depth (see <see cref="RequireMeshDepth"/>). A side-car
    /// pipeline is render-pass compatible with one shape or the other, so it is created against this pass, or
    /// against <see cref="RenderPass"/>, or both, and bound by <see cref="VkRenderer.CurrentPassHasDepth"/>.</summary>
    public VkRenderPass RenderPassNoDepth => _dev.RenderPassNoDepth;

    /// <summary>The depth-less variant of <see cref="SingleSampleRenderPass"/>; Null when the device does not
    /// multisample.</summary>
    public VkRenderPass SingleSampleRenderPassNoDepth => _dev.SingleSampleRenderPassNoDepth;
    public VkDescriptorPool DescriptorPool => _dev.DescriptorPool;

    /// <summary>The one linear/clamp sampler every <see cref="VkTexture"/> binds — see
    /// <see cref="VulkanDevice.LinearClampSampler"/>.</summary>
    public VkSampler LinearClampSampler => _dev.LinearClampSampler;
    public VkDescriptorSetLayout DescriptorSetLayout => _dev.DescriptorSetLayout;
    public VkDescriptorSet DescriptorSet => _dev.DescriptorSet;
    public VkPipelineLayout PipelineLayout => _dev.PipelineLayout;

    /// <summary>The two-sampler layout <see cref="VkPipelineSet.MaskedPipeline"/> draws through.</summary>
    public VkPipelineLayout MaskedPipelineLayout => _dev.MaskedPipelineLayout;

    /// <summary>MSAA sample count (Count1 = no MSAA). Inherited from the shared device.</summary>
    public VkSampleCountFlags MsaaSamples => _dev.MsaaSamples;

    /// <summary>Device <c>maxImageDimension2D</c> limit. Forwarded from the shared device.</summary>
    public uint MaxImageDimension2D => _dev.MaxImageDimension2D;

    // Swapchain state
    public VkSwapchainKHR Swapchain { get; private set; }
    public VkFormat SwapchainFormat { get; private set; }
    public uint SwapchainWidth { get; internal set; }
    public uint SwapchainHeight { get; internal set; }

    private VkImage[] _swapchainImages = [];
    private VkImageView[] _swapchainImageViews = [];
    private VkFramebuffer[] _framebuffers = [];

    // MSAA resolve target (only when MsaaSamples > Count1)
    private VkImage _msaaImage;
    private VkDeviceMemory _msaaMemory;
    private VkImageView _msaaImageView;

    // Depth attachment shared by every swapchain framebuffer (and by the offscreen target, which
    // reuses these fields as it does the MSAA ones). One image suffices: see VulkanContext.Depth.cs.
    private VkImage _depthImage;
    private VkDeviceMemory _depthMemory;
    private VkImageView _depthImageView;

    // Per-frame sync
    private readonly VkSemaphore[] _imageAvailableSemaphores = new VkSemaphore[MaxFramesInFlight];
    // One per SWAPCHAIN IMAGE, not per frame in flight, and therefore owned by the swapchain rather
    // than by CreateSyncObjects. vkQueuePresentKHR waits on this semaphore, and the wait is only
    // finished once the presentation engine is done with that image, which is NOT bounded by
    // MaxFramesInFlight: with more swapchain images than frames in flight, a per-frame semaphore gets
    // re-signaled while a previous present is still waiting on it. That is
    // VUID-vkQueueSubmit-pSignalSemaphores-00067, and it is a real hang/device-loss source rather
    // than a papercut, because it only misbehaves once present timing turns irregular.
    private VkSemaphore[] _renderFinishedSemaphores = [];
    private readonly VkFence[] _inFlightFences = new VkFence[MaxFramesInFlight];
    private readonly VkCommandBuffer[] _commandBuffers = new VkCommandBuffer[MaxFramesInFlight];
    private int _currentFrame;
    private uint _currentImageIndex;

    // Frame state machine. Render thread ONLY (BeginFrame / BeginRenderPass / SubmitFrame /
    // AbortFrame all run on the event-loop thread), so these are deliberately plain fields —
    // volatile would imply a sharing that does not exist.
    private bool _frameBegun;       // BeginFrame acquired an image; a submit must resolve the frame
    private bool _renderPassBegun;  // vkCmdBeginRenderPass has been recorded into this frame

    // ---- Submission ledger (wedge forensics) ----------------------------------------------------
    // A wedge presents as a fence that never signals, and until now the log could not distinguish
    // the two causes: the GPU is genuinely slow/hung under work we submitted, versus nothing was
    // ever submitted under that fence (the orphan case — see the note in BeginFrame). Recording the
    // frame ordinal of each index's last submit answers it in one line, with no repro needed.
    //
    // Written on the render thread; read from breadcrumbs and (in DEBUG) the inspector's MCP thread,
    // hence Volatile/Interlocked — matching VulkanDevice's churn counters. Single writer, so no CAS.
    private long _frameOrdinal;                                            // ++ per frame that clears its fence wait
    private readonly long[] _submitOrdinal = new long[MaxFramesInFlight];   // 0 = never submitted under this index
    // 1 = a submit succeeded under this index and its fence will signal. 0 = nothing in flight, so the
    // fence CANNOT signal and BeginFrame must not wait on it. int rather than bool for Volatile access.
    private readonly int[] _submitPending = new int[MaxFramesInFlight];
    private long _submitsTotal, _submitsRejected;
    private volatile bool _deviceLost;

    // Consecutive vkQueueSubmit rejections, reset by a successful submit. One or two are the transient
    // the dropped-frame path in SubmitFrame absorbs; a streak is a device that is not taking work at
    // all, which the event loop has to be TOLD about -- see RejectedSubmitStreakLimit.
    private int _rejectedSubmitStreak;

    /// <summary>
    /// How many consecutive rejected submits are absorbed as dropped frames before
    /// <see cref="SubmitFrame"/> throws the driver's result, handing the device to the event loop's
    /// mid-frame recovery.
    /// </summary>
    /// <remarks>
    /// Measured 2026-08-04: after a recovery the Adreno driver rejected exactly two frames and took
    /// the third, which is the transient the silent drop exists for. Measured 2026-09-22: it rejected
    /// EVERY frame for minutes, and because a dropped frame threw nothing and the loop counted each
    /// as clean, no recovery was ever attempted, the window froze on its last frame (the state behind
    /// it went on changing: a tab click still retitled the window) and the process stayed alive with a
    /// session it could no longer show. Three: past the measured transient, short enough that
    /// a dead device is noticed in tens of milliseconds.
    /// </remarks>
    public const int RejectedSubmitStreakLimit = 3;

    /// <summary>
    /// Whether the last <see cref="EndFrame"/> put work on the queue. False for a frame the driver
    /// rejected, which was dropped, not drawn, and must not count as a clean frame to the event loop.
    /// </summary>
    public bool LastFrameSubmitted { get; private set; } = true;

    /// <summary>True once any queue/fence/present call has reported VK_ERROR_DEVICE_LOST.</summary>
    public bool DeviceLost => _deviceLost;

    // Frame-state ownership, enforced rather than merely documented. The frame state machine is
    // single-threaded, and the ONLY legal transfer of this context to another thread is the sacrificial
    // recovery task (SdlEventLoop hands the renderer over while the render thread polls
    // GpuRecoveryTask.IsCompletedSuccessfully, whose completion is the publish barrier — that is why
    // none of this state needs volatile). If a future change ever calls a frame method from a second
    // thread, that reasoning silently breaks and the symptom would be another unexplained wedge; this
    // turns it into an immediate, named failure in DEBUG at zero release cost.
    private int _frameThreadId;

    // Recorded in Release too (AssertFrameThread is DEBUG only), so Dispose can name a wrong-thread teardown.
    private void RecordFrameThread()
    {
        if (!_isOffscreen && _frameThreadId == 0) _frameThreadId = Environment.CurrentManagedThreadId;
    }

    [Conditional("DEBUG")]
    private void AssertFrameThread(string method)
    {
        // Headless opts out, for the reason VulkanDevice.AssertQueueThread does. What both checks
        // are really defending is that nothing touches this state CONCURRENTLY; on the windowed path
        // a single owning thread is how that is guaranteed, so thread identity is a faithful proxy
        // for it. An offscreen context has no render thread at all -- it is driven by whichever job
        // is running, one at a time -- so identity stops being a proxy for concurrency and starts
        // being a false alarm: a serial test collection failed here on whichever pool thread it drew
        // second, having done nothing wrong.
        if (_isOffscreen) return;

        var id = Environment.CurrentManagedThreadId;
        if (_frameThreadId == 0)
        {
            _frameThreadId = id;
            return;
        }
        if (_frameThreadId != id)
        {
            throw new InvalidOperationException(
                $"{method} called from thread {id}, but this context's frame state machine is owned by " +
                $"thread {_frameThreadId}. Frame methods are single-threaded; only the sacrificial " +
                "recovery task may touch this context, and only while the render thread polls it.");
        }
    }

    /// <summary>
    /// Re-seat frame-state ownership after the sacrificial recovery task legitimately ran frame-adjacent
    /// teardown on its own thread. Called by <see cref="RecoverFromGpuError"/> so the assertion tracks the
    /// handoff instead of tripping on it.
    /// </summary>
    [Conditional("DEBUG")]
    private void ReseatFrameThread() => _frameThreadId = 0;

    /// <summary>
    /// One-line submission ledger for the wedge breadcrumb. A gap larger than
    /// <see cref="MaxFramesInFlight"/> — or "NEVER" — means the fence being waited on has no
    /// submission behind it, so the GPU is idle and the stall is ours, not the driver's.
    /// </summary>
    public string SubmissionLedger
    {
        get
        {
            var idx = _currentFrame;
            var ord = Volatile.Read(ref _submitOrdinal[idx]);
            var now = Volatile.Read(ref _frameOrdinal);
            var last = ord == 0 ? "NEVER" : $"frame {ord} ({now - ord} frame(s) ago)";
            var rejected = Interlocked.Read(ref _submitsRejected);
            var ledger = $"ledger: waiting fence[{idx}], last submit under it {last}" +
                   (Volatile.Read(ref _submitPending[idx]) == 0 ? " (NOTHING PENDING)" : "") +
                   $"; frames {now}, submits {Interlocked.Read(ref _submitsTotal)}" +
                   (rejected > 0 ? $", REJECTED {rejected}" : "") +
                   (_deviceLost ? "; DEVICE_LOST seen" : "");
#if DEBUG
            // The breadcrumb is what a wedge report is read from, so it has to say when the wedge is ours.
            if (_dev.FaultInjection.Describe() is { } fault) ledger += $"; {fault}";
#endif
            return ledger;
        }
    }

#if DEBUG
    /// <summary>DEBUG-only: this context's device's fault switch (see <see cref="GpuFaultInjection"/>). The
    /// fault belongs to the device, so under a shared device arming it here reaches every window.</summary>
    public GpuFaultInjection FaultInjection => _dev.FaultInjection;
#endif

    /// <summary>
    /// Replace one frame index's image-available semaphore after a submit the driver rejected. The acquire
    /// signaled it and the rejected submit never queued the wait that would consume that signal, so it is
    /// signaled-but-not-pending: legal to destroy, and unsafe to reuse, because the next acquire on this
    /// index would otherwise signal an already-signaled binary semaphore.
    /// </summary>
    private void ReplaceImageAvailableSemaphore(int frameIndex)
    {
        DeviceApi.vkDestroySemaphore(_imageAvailableSemaphores[frameIndex]);
        VkSemaphoreCreateInfo ci = new();
        DeviceApi.vkCreateSemaphore(&ci, null, out var replacement).CheckResult();
        _imageAvailableSemaphores[frameIndex] = replacement;
        SdlVulkanLog.Logger.SubmitRejectedFrameDropped(frameIndex);
    }

    /// <summary>
    /// Log a real device loss distinctly, once. Nothing in the renderer used to single DEVICE_LOST out
    /// — every non-success came back as a generic VkException — so no field log could tell a GPU reset
    /// (TDR) apart from a fence that simply never got a submission. That distinction is the first thing
    /// a wedge report needs.
    /// </summary>
    private void NoteDeviceLost(VkResult result, string where)
    {
        if (result != VkResult.ErrorDeviceLost || _deviceLost) return;
        _deviceLost = true;
        SdlVulkanLog.Logger.DeviceLostReported(where);
    }

    /// <summary>
    /// Index of the current frame-in-flight (0 or 1 for double-buffered).
    /// Consumers that need per-frame GPU resources (UBO copies, staging buffers)
    /// use this to select the correct slot, guaranteed safe to write after
    /// <see cref="BeginFrame"/> returns (the fence for this slot was waited on).
    /// </summary>
    public int CurrentFrame => _currentFrame;

    /// <summary>
    /// Index into <c>_swapchainImages</c> of the most recently presented frame.
    /// Stays valid after <see cref="EndFrame"/> (only <see cref="CurrentFrame"/> advances there),
    /// so the inspector's render-thread readback can copy the just-presented image.
    /// </summary>
    internal uint CurrentSwapchainImageIndex => _currentImageIndex;

    // Per-frame vertex staging buffers (avoids race between in-flight frames)
    private readonly VkBuffer[] _vertexBuffers = new VkBuffer[MaxFramesInFlight];
    private readonly VkDeviceMemory[] _vertexMemories = new VkDeviceMemory[MaxFramesInFlight];
    private readonly float*[] _vertexMapped = new float*[MaxFramesInFlight];
    // Each slot's capacity in bytes. They start at the size the consumer asked for and grow on
    // demand, one slot at a time: the slot a frame runs out in grows there and then, its old buffer
    // retired through DeferDestroy (TryGrowVertexRingNow), and the other takes the same demand at the
    // start of its own next frame, where its fence has retired and the swap is free.
    private readonly uint[] _vertexBufferSizes = new uint[MaxFramesInFlight];
    private int _vertexOffset; // in floats
    // Everything the current frame ASKED to write, in floats, whether or not it fit. A frame that
    // runs out keeps issuing writes, each of which fails the same way, so the size the ring grows to
    // has to be what the whole frame needed rather than where it first ran out.
    private int _vertexDemand;
    private uint _vertexRingWanted;        // bytes a frame needed and did not have; 0 = nothing pending
    private uint _vertexRingPeakBytes;
    private int _vertexRingOverflowFrames;
    private bool _vertexRingOverflowed;
    private int _vertexRingGrownMidFrame;

    /// <summary>
    /// Ceiling for one slot of the per-frame vertex ring. Growth stops here and a frame needing more
    /// drops draws the way every frame used to; the old fixed ring's worst case was a consumer asking
    /// for this much up front, for every window, whatever it turned out to draw.
    /// </summary>
    public const uint VertexRingMaxBytes = 512u * 1024 * 1024;

    /// <summary>The most bytes a single frame has written into the ring over this context's life.
    /// What a consumer should size its initial ring from, once it has looked.</summary>
    public uint VertexRingPeakBytes => _vertexRingPeakBytes;
    /// <summary>The current frame's slot capacity, in bytes.</summary>
    public uint VertexRingCapacityBytes => _vertexBufferSizes[_currentFrame];

    /// <summary>GPU bytes the vertex ring holds over both in-flight slots (this library's allocation, not the driver's total).</summary>
    public long VertexRingTotalBytes
    {
        get
        {
            long total = 0;
            foreach (var s in _vertexBufferSizes) total += s;
            return total;
        }
    }

    /// <summary>Images the frame loop cycles: the swapchain's (the HDR layers, the retained or layered image when one
    /// stands in for it). 0 for an offscreen context, which has no swapchain.</summary>
    public int SwapchainImageCount => _swapchainImages.Length;

    /// <summary>When true the next swapchain build asks for the surface's <c>minImageCount</c> images instead of
    /// <c>minImageCount + 1</c>. One image fewer saves its memory but is one frame less of latency headroom, and Mailbox
    /// needs 3 to be useful. Applied at the next build: set it, then call <see cref="RecreateSwapchain"/> or let the next
    /// resize take it.</summary>
    public bool PreferFewestSwapchainImages { get; set; }

    /// <summary>The swapchain image count for a surface's limits: <c>min + 1</c>, or <c>min</c> when
    /// <paramref name="fewest"/>, clamped to <paramref name="max"/> when that is not 0 (no limit).</summary>
    internal static uint ChooseSwapchainImageCount(uint min, uint max, bool fewest)
    {
        var count = fewest ? min : min + 1;
        if (max > 0 && count > max) count = max;
        return count;
    }
    /// <summary>Frames that dropped at least one write because the ring was full, which since the ring
    /// grows mid-frame takes a frame needing more than <see cref="VertexRingMaxBytes"/>.</summary>
    public int VertexRingOverflowFrames => _vertexRingOverflowFrames;
    /// <summary>How many times a frame ran out of its slot and moved to a bigger buffer mid-frame,
    /// dropping nothing (see TryGrowVertexRingNow).</summary>
    public int VertexRingGrownMidFrame => _vertexRingGrownMidFrame;
    /// <summary>
    /// True from the first write the current frame dropped until the next frame begins. The ring
    /// grows at that next frame start, so a consumer that sees this after its frame should draw
    /// once more: the frame it just drew is missing whatever did not fit. Only a frame needing more
    /// than <see cref="VertexRingMaxBytes"/> drops a write; short of that the ring grows mid-frame.
    /// </summary>
    public bool VertexRingOverflowed => _vertexRingOverflowed;

    // Not readonly: Android destroys the native surface on background and hands back a fresh one on
    // foreground, so the swapchain is rebuilt against a new surface via AdoptSurface.
    private VkSurfaceKHR _surface;
    private bool _disposed;

    // A transparent window's context: its swapchain asks for PRE_MULTIPLIED composite alpha wherever the surface
    // offers it (see ChooseCompositeAlpha), so every swapchain rebuild keeps asking.
    private readonly bool _wantsAlpha;

    /// <summary>
    /// True when what is behind this window shows through wherever its pixels are not opaque: its frames reach the
    /// screen with their alpha, by either way <see cref="AlphaPresentation"/> names.
    /// </summary>
    /// <remarks>
    /// <para>Only a context made by <see cref="CreateTransparent"/> or <see cref="CreateTransparentForSharedDevice"/>
    /// asks for it. Clear to alpha 0 and draw as usual: the pipelines blend colour with <c>SrcAlpha</c> /
    /// <c>OneMinusSrcAlpha</c> and alpha with <c>One</c> / <c>OneMinusSrcAlpha</c>, which over a transparent clear
    /// leaves exactly premultiplied pixels. The four blend-mode fills (multiply, screen, darken, lighten) are written
    /// for an opaque backdrop and are not premultiplied-correct over a transparent one.</para>
    /// <para>False on a transparent window means its device's surface offered no premultiplied alpha and the platform
    /// has no layered windows to fall back on (so not on Windows), and the swapchain is <c>OPAQUE</c>, whose alpha the
    /// spec says is ignored. Some Windows drivers blend it anyway on an <c>SDL_WINDOW_TRANSPARENT</c> window, outside
    /// anything Vulkan reports: observed for NVIDIA 582.66 with Mailbox presentation (not Fifo) and for Intel UHD 630
    /// with Fifo (it offers no Mailbox), in a Remote Desktop session; Qualcomm's Adreno X1-85 (31.0.170.0), at its
    /// console, blends it under neither. Do not count on it either way; a context built with <see cref="Create"/> on a
    /// transparent window is such a swapchain on purpose.
    /// <see cref="SdlVulkanWindow.SetShape"/> still cuts the window to a hard-edged silhouette.</para>
    /// </remarks>
    public bool PresentsAlpha => AlphaPresentation != AlphaPresentation.None;

    private VulkanContext(VulkanDevice device, VkSurfaceKHR surface, uint vertexBufferSize, bool ownsDevice,
        bool wantsAlpha = false, ILayeredTarget? layered = null, bool wantsHdr = false)
    {
        // Never for a transparent window: its alpha is carried another way (see VulkanContext.Hdr.cs).
        _wantsHdr = wantsHdr && !wantsAlpha && layered is null;
        _dev = device;
        _surface = surface;
        _vertexBufferSize = vertexBufferSize;
        Array.Fill(_vertexBufferSizes, vertexBufferSize);
        _ownsDevice = ownsDevice;
        _wantsAlpha = wantsAlpha;
        _layered = layered;
    }

    /// <param name="hdr">Ask for an scRGB swapchain (<see cref="HdrActive"/>): taken when the surface offers
    /// <c>R16G16B16A16_SFLOAT</c> with <c>EXTENDED_SRGB_LINEAR_EXT</c>, else today's SDR swapchain, unchanged. Off by
    /// default; with it off nothing HDR is created and no frame does anything differently. See VulkanContext.Hdr.cs.</param>
    public static VulkanContext Create(VkInstance instance, VkSurfaceKHR surface, uint width, uint height,
        uint vertexBufferSize = 4 * 1024 * 1024, VkSampleCountFlags msaaSamples = VkSampleCountFlags.Count1,
        bool hdr = false)
    {
        // Single-window path: this context creates and owns its device.
        var device = VulkanDevice.Create(instance, surface, msaaSamples);
        return CreateOwning(device, surface, width, height, vertexBufferSize, wantsAlpha: false, wantsHdr: hdr);
    }

    /// <summary>
    /// <see cref="Create"/> for a transparent window (<see cref="SdlVulkanWindow.CreateTransparent"/>), which gets the
    /// first of these that the machine can do (<see cref="AlphaPresentation"/> says which it got): a swapchain with
    /// premultiplied alpha on the native device; one on another device that offers it, typically Mesa's Dozen on
    /// Windows (see <see cref="VulkanDevice.CreateForTransparentSurface"/>); on Windows, a layered window drawn for by
    /// the native device; an opaque swapchain, which <see cref="SdlVulkanWindow.SetShape"/> cuts to a hard edge.
    /// </summary>
    /// <param name="nativeDeviceOnly">Skip the second: stay on the device <see cref="Create"/> would pick even where
    /// another offers alpha. On Windows the window is then a layered one, with no second device made.</param>
    public static VulkanContext CreateTransparent(SdlVulkanWindow window, uint width, uint height,
        uint vertexBufferSize = 4 * 1024 * 1024, VkSampleCountFlags msaaSamples = VkSampleCountFlags.Count1,
        bool nativeDeviceOnly = false)
    {
        var device = nativeDeviceOnly
            ? VulkanDevice.Create(window.Instance, window.Surface, msaaSamples)
            : VulkanDevice.CreateForTransparentSurface(window.Instance, window.Surface, msaaSamples);
        return CreateOwning(device, window.Surface, width, height, vertexBufferSize, wantsAlpha: true,
            LayeredTargetFor(device, window));
    }

    private static VulkanContext CreateOwning(VulkanDevice device, VkSurfaceKHR surface, uint width, uint height,
        uint vertexBufferSize, bool wantsAlpha, ILayeredTarget? layered = null, bool wantsHdr = false)
    {
        var ctx = new VulkanContext(device, surface, vertexBufferSize, ownsDevice: true, wantsAlpha, layered, wantsHdr);

        ctx.CreateSyncObjects();
        ctx.AllocateCommandBuffers();
        ctx.CreateVertexBuffers();
        ctx.CreateSwapchain(width, height);

        return ctx;
    }

    /// <summary>
    /// Creates a window context that SHARES an existing <see cref="VulkanDevice"/> rather than
    /// creating its own. This is the multi-window path: <see cref="SdlVulkanApp"/> builds the device
    /// once (from the first window's surface) and hands it to every window's context here. The
    /// context owns only its swapchain / sync / vertex ring / command buffers — not the device, which
    /// the app disposes after the last window is gone. GPU resources built against the shared device
    /// (page geometry buffers, image textures) stay valid across all windows that share it, so a
    /// document session can move between windows without re-uploading them.
    /// </summary>
    /// <param name="hdr">Ask for an scRGB swapchain, as <see cref="Create"/>'s. The shared device stays B8G8R8A8: the
    /// frame renders into an SDR layer on it as ever, so HDR and SDR windows share one device and its resources.</param>
    public static VulkanContext CreateForSharedDevice(VulkanDevice device, VkSurfaceKHR surface,
        uint width, uint height, uint vertexBufferSize = 4 * 1024 * 1024, bool hdr = false)
        => CreateShared(device, surface, width, height, vertexBufferSize, wantsAlpha: false, wantsHdr: hdr);

    /// <summary>
    /// <see cref="CreateForSharedDevice"/> for a transparent window: pass <see cref="SdlVulkanApp.DeviceFor"/>'s
    /// device, which is the shared one unless only another device can give this window alpha through its swapchain.
    /// On a device whose surface offers no premultiplied alpha, the window is a layered one on Windows (drawn by that
    /// device, so with <see cref="SdlVulkanApp.Device"/> it shares the other windows' resources) and otherwise has an
    /// opaque swapchain. <see cref="AlphaPresentation"/> says which it got.
    /// </summary>
    public static VulkanContext CreateTransparentForSharedDevice(VulkanDevice device, SdlVulkanWindow window,
        uint width, uint height, uint vertexBufferSize = 4 * 1024 * 1024)
        => CreateShared(device, window.Surface, width, height, vertexBufferSize, wantsAlpha: true,
            LayeredTargetFor(device, window));

    private static VulkanContext CreateShared(VulkanDevice device, VkSurfaceKHR surface,
        uint width, uint height, uint vertexBufferSize, bool wantsAlpha, ILayeredTarget? layered = null,
        bool wantsHdr = false)
    {
        var ctx = new VulkanContext(device, surface, vertexBufferSize, ownsDevice: false, wantsAlpha, layered, wantsHdr);

        ctx.CreateSyncObjects();
        ctx.AllocateCommandBuffers();
        ctx.CreateVertexBuffers();
        ctx.CreateSwapchain(width, height);

        return ctx;
    }

    // --- Device-level operations, forwarded to the shared VulkanDevice ---

    /// <summary>Allocates a new descriptor set from the shared pool with the shared layout.</summary>
    public VkDescriptorSet AllocateDescriptorSet() => _dev.AllocateDescriptorSet();

    /// <summary>Frees a descriptor set back to the shared pool.</summary>
    public void FreeDescriptorSet(VkDescriptorSet set) => _dev.FreeDescriptorSet(set);

    /// <summary>Updates a descriptor set to point to the given image view and sampler.</summary>
    public void UpdateDescriptorSet(VkDescriptorSet targetSet, VkImageView imageView, VkSampler sampler)
        => _dev.UpdateDescriptorSet(targetSet, imageView, sampler);

    /// <summary>Allocates a set with the texture-plus-mask layout; see
    /// <see cref="VulkanDevice.AllocateMaskedDescriptorSet"/>.</summary>
    public VkDescriptorSet AllocateMaskedDescriptorSet() => _dev.AllocateMaskedDescriptorSet();

    /// <summary>Frees a masked set back to the shared pool.</summary>
    public void FreeMaskedDescriptorSet(VkDescriptorSet set) => _dev.FreeMaskedDescriptorSet(set);

    /// <summary>Points a masked set at its texture and its coverage mask.</summary>
    public void UpdateMaskedDescriptorSet(VkDescriptorSet targetSet,
        VkImageView imageView, VkSampler sampler, VkImageView maskView, VkSampler maskSampler)
        => _dev.UpdateMaskedDescriptorSet(targetSet, imageView, sampler, maskView, maskSampler);

    public uint FindMemoryType(uint typeFilter, VkMemoryPropertyFlags properties)
        => _dev.FindMemoryType(typeFilter, properties);

    /// <summary>The memory type for a transient attachment; see <see cref="VulkanDevice.FindTransientMemoryType"/>.</summary>
    public uint FindTransientMemoryType(uint typeFilter) => _dev.FindTransientMemoryType(typeFilter);

    public void ExecuteOneShot(Action<VkCommandBuffer> action) => _dev.ExecuteOneShot(action);

    /// <summary>Creates a persistent vertex buffer with the given data (lives until destroyed).</summary>
    public (VkBuffer Buffer, VkDeviceMemory Memory) CreatePersistentVertexBuffer(ReadOnlySpan<float> data)
        => _dev.CreatePersistentVertexBuffer(data);

    public void DestroyBuffer(VkBuffer buffer, VkDeviceMemory memory) => _dev.DestroyBuffer(buffer, memory);

    /// <summary>
    /// Flush the present queue after a SUCCESSFUL bounded fence drain, so vkQueuePresentKHR has
    /// finished reading the swapchain images and consuming the per-image render-finished semaphores
    /// before <see cref="CleanupSwapchain"/> destroys them
    /// (VUID-vkDestroySwapchainKHR-swapchain-01282 / VUID-vkDestroySemaphore-semaphore-05149).
    /// <para>
    /// <see cref="TryDrainDevice"/> waits only on the graphics-SUBMIT fences; present is a separate
    /// queue operation gated by no fence, so the fence drain alone leaves the swapchain images and the
    /// present semaphores still in use by the queue -- which is exactly what a validation run flags on
    /// every resize (destroy-while-in-use), benign on desktop NVIDIA but a rejected vkQueueSubmit on
    /// Adreno. Gated on the drain having SUCCEEDED: a successful drain proves the GPU is healthy, so
    /// this vkQueueWaitIdle returns within a frame; on a drain timeout (wedged GPU) the caller skips
    /// it and forces the teardown regardless, preserving the "never hang the UI thread on a wedged
    /// GPU" property TryDrainDevice exists for. A device lost during the flush is routed through
    /// <see cref="NoteDeviceLost"/> like every other queue op, never thrown.
    /// </para>
    /// </summary>
    private void FlushPresentQueueAfterDrain(bool drained)
    {
        if (!drained) return;
        _dev.NoteDeviceWait();
        NoteDeviceLost(DeviceApi.vkQueueWaitIdle(GraphicsQueue), "vkQueueWaitIdle (swapchain teardown)");
    }

    /// <summary>
    /// How many drains or queue waits have been made on this context's device (TryDrainDevice, TryWaitPriorFramesIdle,
    /// the queue flush of a swapchain teardown, <see cref="VulkanDevice.WaitIdle"/>, the offscreen readback's queue
    /// wait, teardown), for tests that hold a path to none. Device-wide, so a wait made through the device directly
    /// is counted, not only those routed through this context; see <see cref="VulkanDevice.DeviceWaits"/>.
    /// </summary>
    internal long DeviceWaits => _dev.DeviceWaits;

    public void RecreateSwapchain(uint width, uint height)
    {
        // Bounded drain (see TryDrainDevice): a resize that races a wedged GPU must not hang the
        // UI thread on an unbounded vkDeviceWaitIdle.
        var drained = TryDrainDevice(DrainTimeoutNs, "swapchain recreate");
        // The fence drain retires the graphics submits; present is a separate queue op gated by no
        // fence, so the swapchain images and present semaphores CleanupSwapchain destroys are still
        // in use by vkQueuePresentKHR until the queue drains too. See FlushPresentQueueAfterDrain.
        FlushPresentQueueAfterDrain(drained);
        CleanupSwapchain();
        CreateSwapchain(width, height);
    }

    /// <summary>
    /// Android surface loss (app backgrounded): drain in-flight frames (bounded, like
    /// <see cref="RecreateSwapchain"/> — never an unbounded vkDeviceWaitIdle on the UI thread) and
    /// destroy the swapchain so the old surface is no longer referenced by it. Pair with
    /// <see cref="AdoptSurface"/> once the window has created a fresh surface. Split from AdoptSurface
    /// so the caller can recreate the window's surface in between: the old surface must outlive its
    /// swapchain (destroyed here) yet be gone before the new swapchain binds.
    /// </summary>
    public void PrepareForSurfaceLoss()
    {
        FlushPresentQueueAfterDrain(TryDrainDevice(DrainTimeoutNs, "surface loss"));
        CleanupSwapchain();
    }

    /// <summary>
    /// Adopt a freshly-created presentation surface (created and owned by the window) and rebuild the
    /// swapchain against it. The previous surface was destroyed by the window, not here — so this does
    /// not touch the old handle.
    /// </summary>
    public void AdoptSurface(VkSurfaceKHR newSurface, uint width, uint height)
    {
        _surface = newSurface;
        CreateSwapchain(width, height);
    }

    /// <summary>
    /// Recover from a non-fatal Vulkan error (e.g. a queue submit that failed mid-frame).
    /// Waits for the device to idle, then rebuilds per-frame sync objects (fences and
    /// semaphores) and the swapchain. After this returns, the next BeginFrame can proceed
    /// without hitting a stuck unsignaled fence from the failed submit.
    /// <para>
    /// Throws if the device itself is lost — callers should treat that as terminal.
    /// </para>
    /// </summary>
    public void RecoverFromGpuError(uint width, uint height)
    {
        // Drain in-flight work before recreating the sync objects below. If the previous frame's
        // submit failed before signaling its fence, the next BeginFrame would otherwise block
        // forever on vkWaitForFences — recreating the sync objects sidesteps that.
        //
        // This used to be an unbounded vkDeviceWaitIdle, but on a genuinely wedged GPU (the fence
        // never signals — a TDR, or a frame that overran the event loop's fence-escalation window)
        // that blocks the UI thread forever and the window goes "Not responding" (the user is then
        // forced to kill it). TryDrainDevice caps the wait and forces the teardown on timeout: a
        // clean rebuild-after-timeout is recoverable (or at worst surfaces as a recovery failure the
        // event loop turns into a clean exit), whereas the unbounded wait could not escape the hang.
        //
        // attemptEvenIfStuck: on the stuck-fence escalation this method runs on the sacrificial
        // recovery task, where even a pathological block is abandonable — so unlike the UI-thread
        // resize path there is no reason to skip the bounded drain. And the drain matters here:
        // a stuck fence is usually a frame that is merely SLOW (Windows has never logged a TDR for
        // these — the GPU is alive), and destroying its fences and semaphores while the submission
        // still references them is illegal. A 2026-08-04 capture showed exactly that teardown being
        // followed by the driver rejecting every subsequent vkQueueSubmit; giving in-flight work up
        // to the drain cap to retire first makes the teardown legal whenever the frame completes,
        // and on a truly dead fence it degrades to today's behaviour after the cap.
        var drained = TryDrainDevice(DrainTimeoutNs, "GPU-error recovery", attemptEvenIfStuck: true);

        // The drain is where this method spends its time, so it is where the loop's deadline is
        // realistically blown. If that happened, stop: everything below either destroys or rebuilds
        // objects the host is now entitled to free.
        if (_abandoned) return;

        // A frame begun before the error dies below with its command buffer, and so does every upload
        // it recorded. Put them back in line while the frame index still names the frame they rode.
        if (_recordingFrameCmd != VkCommandBuffer.Null)
            NoteFrameDropped("recovery discarded the frame");

        // Flush the present queue (VUID-...-01282 / -05149) before the sync-object teardown and
        // CleanupSwapchain below, on the same drain-succeeded gate as the resize path.
        FlushPresentQueueAfterDrain(drained);

        // The drain retired (or gave up on) every frame that could reference a deferred object, and the
        // fences the schedule is measured in are about to be destroyed: flush the queue now.
        FlushAllDeferredDestroys();

        // Present-wait semaphores are deliberately absent here: they belong to the swapchain, and the
        // CleanupSwapchain/CreateSwapchain pair at the end of this method replaces them. Destroying
        // them here as well would double-free them.
        for (var i = 0; i < MaxFramesInFlight; i++)
        {
            DeviceApi.vkDestroyFence(_inFlightFences[i]);
            DeviceApi.vkDestroySemaphore(_imageAvailableSemaphores[i]);
        }
        CreateSyncObjects();
        ForgetGpuTiming();
        _currentFrame = 0;
        _fenceWaitStuck = false; // fresh fences start signaled — leave stuck-mode polling

        // The in-flight frame (if any) died with its semaphores and command buffer: it can never be
        // submitted now, and the fences it would have signaled no longer exist. Clear the frame state
        // so AbortFrame cannot try to resolve a frame against replaced sync objects, and clear the
        // ledger so it reports against the new fences rather than the destroyed ones.
        _frameBegun = false;
        _renderPassBegun = false;
        Array.Clear(_submitOrdinal);
        Array.Clear(_submitPending);   // fresh fences are signaled but have nothing behind them
        // This ran on the sacrificial task's thread; let the render thread re-seat ownership.
        ReseatFrameThread();

        // Checked again rather than only above, because the sync-object teardown between the two
        // checkpoints can itself block on a wedged driver -- which is the whole reason this runs on
        // a sacrificial task. CreateSwapchain is the observed crash site.
        if (_abandoned) return;

        CleanupSwapchain();
        CreateSwapchain(width, height);
    }

    /// <summary>
    /// Bounded replacement for <c>vkDeviceWaitIdle</c> on the UI-thread recovery/resize paths.
    /// An unbounded device-wait-idle on a wedged GPU (fence never signals) blocks the calling
    /// thread forever, freezing the window. This waits on all in-flight fences with a hard cap
    /// and returns <c>false</c> on timeout so the caller can force its teardown anyway — the
    /// caller is about to destroy + recreate the sync objects and swapchain regardless, so a
    /// timed-out drain degrades to a recoverable rebuild (or a clean exit) instead of a hang.
    /// </summary>
    private bool TryDrainDevice(ulong timeoutNs, string context, bool attemptEvenIfStuck = false)
    {
        _dev.NoteDeviceWait();
        // Guard on the GPU's known-good state. When the per-frame fence is already known stuck,
        // BeginFrame has been timing out — which is exactly how the event loop escalated into
        // recovery — and on the UI-thread callers (resize, surface loss) burning the full timeout
        // before failing is a stall the window can't afford, so those skip straight to the teardown
        // (the fences are recreated next regardless). The sacrificial recovery path passes
        // attemptEvenIfStuck instead: it can afford the bounded wait, and a "stuck" fence is usually
        // a slow frame whose in-flight work makes the teardown illegal until it retires — see the
        // caller. The other recovery trigger is a mid-frame submit/present error with a healthy
        // fence, where the drain always runs.
        if (_fenceWaitStuck && !attemptEvenIfStuck)
        {
            SdlVulkanLog.Logger.DrainSkippedGpuStuck(context);
            return false;
        }

        // Only wait on fences that have a submission behind them. A fence whose submit was rejected
        // (see SubmitFrame) is unsignaled with nothing in flight — waiting on it can only ever burn
        // the full cap. No pending fences at all means the device is drained by definition.
        var fences = stackalloc VkFence[MaxFramesInFlight];
        var pending = 0u;
        for (var i = 0; i < MaxFramesInFlight; i++)
        {
            if (Volatile.Read(ref _submitPending[i]) != 0)
                fences[pending++] = _inFlightFences[i];
        }
        if (pending == 0)
        {
            return true;
        }
        if (DeviceApi.vkWaitForFences(pending, fences, true, timeoutNs) == VkResult.Timeout)
        {
            SdlVulkanLog.Logger.DrainTimedOut(timeoutNs / 1_000_000, context);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Bounded "wait for prior in-flight frames" for the font-atlas grow/evict drains, which must
    /// ensure no previously-submitted frame is still sampling the atlas image before it is swapped or
    /// destroyed (the Adreno use-after-free hazard those drains were added for). Waits on every
    /// in-flight fence EXCEPT the current frame's: the atlas grow runs mid-record (between BeginFrame
    /// and EndFrame), so the current frame's fence is unsignaled and not yet submitted — waiting on it
    /// would always time out. Capped at <see cref="DrainTimeoutNs"/> and skipped when the GPU is
    /// already known stuck, so a rare atlas grow coinciding with a wedged GPU can't hard-freeze the
    /// render thread the way the old unbounded <c>vkDeviceWaitIdle</c> here could. On a healthy GPU it
    /// is equivalent (the prior frame's fence signals promptly), so the Adreno protection is preserved.
    /// </summary>
    /// <remarks>
    /// Public because a consumer can own GPU images too -- a pipeline that destroys a sampled
    /// texture faces exactly the hazard this exists for, and without this its only options were an
    /// unbounded vkDeviceWaitIdle or nothing.
    /// <para><b>But check which one you want first:</b> the current-frame exclusion above makes this
    /// the MID-RECORD form. A consumer destroying a resource BETWEEN frames wants
    /// <see cref="TryWaitAllFramesIdle"/> instead — the current index can hold a pending submit there,
    /// and it is the likeliest reader of what is about to be destroyed. This is the wrong default for
    /// that case despite being the one a consumer finds first.</para>
    /// </remarks>
    public bool TryWaitPriorFramesIdle(string context)
    {
        _dev.NoteDeviceWait();
        if (_fenceWaitStuck)
        {
            SdlVulkanLog.Logger.AtlasDrainSkippedGpuStuck(context);
            return false;
        }
        var fences = stackalloc VkFence[MaxFramesInFlight];
        var n = 0;
        for (var i = 0; i < MaxFramesInFlight; i++)
        {
            // Skip fences with no submission behind them (never submitted, or the submit was
            // rejected — see SubmitFrame): they cannot signal, and nothing is sampling the atlas
            // from a frame that never reached the GPU.
            if (i != _currentFrame && Volatile.Read(ref _submitPending[i]) != 0)
            {
                fences[n++] = _inFlightFences[i];
            }
        }
        if (n == 0)
        {
            return true; // nothing in flight -> no prior frame can reference the atlas
        }
        if (DeviceApi.vkWaitForFences((uint)n, fences, true, DrainTimeoutNs) == VkResult.Timeout)
        {
            SdlVulkanLog.Logger.AtlasDrainTimedOut(context, DrainTimeoutNs / 1_000_000);
            return false;
        }
        return true;
    }

    /// <summary>
    /// Bounded "wait for every in-flight frame" for a consumer about to destroy a GPU resource a
    /// submitted frame may still be reading. Companion to <see cref="TryWaitPriorFramesIdle"/>, and the
    /// difference between them is the whole reason this exists separately.
    ///
    /// <para><b>Which one to call.</b> <see cref="TryWaitPriorFramesIdle"/> deliberately skips the
    /// CURRENT frame's fence, because it was written for an atlas grow that runs MID-RECORD — between
    /// BeginFrame and EndFrame — where that fence has been reset and has nothing submitted behind it, so
    /// waiting on it could only ever burn the cap. This one includes it, for a destroy that runs BETWEEN
    /// frames: there the current index is what the next BeginFrame will wait on, and it can still hold a
    /// pending submit from <c>MaxFramesInFlight</c> frames ago — the frame most likely to still be
    /// reading the resource. Calling the prior-frames form from a between-frames destroy skips exactly
    /// the fence that mattered, which trades a hang for a destroy-while-referenced; on an Adreno X1-85
    /// that presents as a rejected <c>vkQueueSubmit</c> rather than as anything resembling a
    /// use-after-free, so it is not a mistake the symptom leads you back from.</para>
    ///
    /// <para>Capped and skipped on a known-stuck GPU, like its companion, so a destroy coinciding with a
    /// wedged device cannot hard-freeze the caller the way an unbounded <c>vkDeviceWaitIdle</c> would.
    /// Fences with no submission behind them are not waited on at all.</para>
    ///
    /// <para><b>Returning <c>false</c> is a decision, not just a status.</b> It means the drain timed
    /// out and nothing has been waited for. A caller that is about to destroy AND RECREATE the resource
    /// can proceed regardless — that is what the internal resize and surface-loss paths do, since the
    /// worst case degrades to the rebuild they were already doing. A caller with no rebuild behind it is
    /// choosing to destroy something the GPU may still be reading, which is usually still better than
    /// hanging, but should be an explicit choice with a comment on it rather than an inherited default.
    /// </para>
    /// </summary>
    /// <param name="context">Short label for the diagnostic logged if the drain is skipped or times out.</param>
    /// <returns><c>true</c> when nothing is in flight or every pending fence signalled inside the cap.</returns>
    public bool TryWaitAllFramesIdle(string context) => TryDrainDevice(DrainTimeoutNs, context);

    public VkCommandBuffer BeginFrame(out bool resized)
    {
        RecordFrameThread();
        AssertFrameThread(nameof(BeginFrame));
        resized = false;
        NoteUnendedFrameDropped();
        RestoreAfterTrim();
        // A mesh asked for depth since the last frame (RequireMeshDepth, or a BeginMeshRegion that found
        // none): the swapchain's framebuffers change shape here, between frames, so this one records with it.
        if (_mainWantsDepth && !_mainHasDepth) AddSwapchainDepth();
        var fence = _inFlightFences[_currentFrame];
        // Bounded wait. We rely on the submit signaling this fence — including on drivers (Adreno
        // X1-85) where vkQueueSubmit returns a bogus error yet still signals normally. If a fence is
        // genuinely never signaled, an unbounded wait here would hard-freeze the loop with no escape,
        // so cap it and throw on timeout. The throw happens BEFORE any frame state is mutated (no
        // fence reset, no command-buffer reset, no acquire), so re-entering BeginFrame just waits on
        // the same fence again — that is what makes the event loop's non-destructive retry safe. While
        // stuck, retries use the short poll timeout so the loop stays responsive between attempts (see
        // FenceWaitTimeoutNs comment). A real device-loss comes back as a negative result (DEVICE_LOST),
        // which CheckResult turns into the destructive recovery path.
        // Skip the wait entirely when nothing was ever submitted under this index (a submit the driver
        // rejected). Such a fence is unsignaled with no pending work, so no wait and no escalation can
        // ever satisfy it -- waiting on it was the wedge.
        var waitResult = Volatile.Read(ref _submitPending[_currentFrame]) == 0
            ? VkResult.Success
            : DeviceApi.vkWaitForFences(1, &fence, true,
                _fenceWaitStuck ? FenceStuckPollTimeoutNs : FenceWaitTimeoutNs);
        if (waitResult == VkResult.Timeout)
        {
            _fenceWaitStuck = true;
            throw new VkException(waitResult, "in-flight fence wait timed out — GPU late or stuck");
        }
        NoteDeviceLost(waitResult, "vkWaitForFences");
        waitResult.CheckResult();
        _fenceWaitStuck = false;

        // Acquired HERE, before anything below advances frame state, and bounded. Unbounded (UINT64_MAX)
        // it may block for good once every image is held, which is where rejected submits lead: a frame
        // the driver refused skips its present, so its image is never handed back. A timeout is thrown
        // like the fence wait's, for the same non-destructive retry and, if it persists, the escalation
        // whose rebuild releases every image. It must precede the ordinal bump: a retry after the bump
        // would count a frame that never ran, and the deferred destroys keyed on the ordinal would run
        // under a frame still in flight.
        //
        // A layered context has no swapchain and so nothing to acquire: its one image is its own, and the fence just
        // waited proves the last copy out of it is done. What a swapchain reports as out of date is the window having
        // changed size under the image, and it is answered the same way, by the caller resizing
        // (VulkanContext.Layered.cs).
        if (_layered is not null)
        {
            if (LayeredWindowResized())
            {
                resized = true;
                return VkCommandBuffer.Null;
            }
            _currentImageIndex = 0;
        }
        else if (!AcquireSwapchainImage())
        {
            resized = true;
            return VkCommandBuffer.Null;
        }

        // The fence proves this slot's last submission finished, so what it measured is readable now.
        CollectGpuTiming(_currentFrame);
        _frameOrdinal++;
        // The wait above is the proof that frame (ordinal - MaxFramesInFlight) and everything before it
        // has retired, so this is where deferred destroys scheduled against those frames become legal.
        FlushRetiredDeferredDestroys();

        // The fence for _currentFrame is now signaled (just waited, not yet reset). If a thumbnail
        // capture's copy rode this fence index, its GPU work is complete — snapshot it now without
        // any extra GPU wait. Done before the reset below so the fence is still in its signaled state.
        ConsumeThumbnailReadback();
        // Same contract for the inspector screenshot capture (a no-op unless one was requested).
        ConsumePresentCaptureReadback();

        // NOTE: the fence is deliberately NOT reset here — see EndFrame, which resets it immediately
        // before the submit that signals it.
        //
        // It used to be reset at this point, which opened a window in which the frame's fence was
        // unsignaled and NOTHING but EndFrame's vkQueueSubmit could ever signal it again. Everything
        // between here and that submit runs inside that window: the three atlas Flushes (including a
        // page Grow), OnPreFlush, OnPreRenderPass texture uploads, BeginRenderPass, and the whole of
        // the consumer's OnRender. Any exit on that stretch that skipped EndFrame — a throw, or a
        // Timeout raised mid-frame rather than by the wait above — orphaned the fence permanently:
        // _currentFrame was never advanced either, so the NEXT BeginFrame waited on a fence no
        // submission would ever signal. That presents exactly like a hung GPU (fence never signals)
        // while the GPU is in fact idle, and it defeats the event loop's non-destructive retry, whose
        // whole premise is that a Timeout leaves no mutated frame state. Resetting at submit time
        // instead means an abandoned frame leaves the fence SIGNALED and the next frame proceeds.
        var cmd = _commandBuffers[_currentFrame];
        DeviceApi.vkResetCommandBuffer(cmd, 0);
        BeginFrameRecording(cmd);

        VkCommandBufferBeginInfo beginInfo = new()
        {
            flags = VkCommandBufferUsageFlags.OneTimeSubmit
        };
        DeviceApi.vkBeginCommandBuffer(cmd, &beginInfo);
        BeginGpuFrameTiming(cmd);
        // From here until EndFrame there is an acquired swapchain image and a recording command
        // buffer that must be resolved by a submit. AbortFrame does that when the frame is abandoned.
        _frameBegun = true;
        _renderPassBegun = false;
        // Uploads a dropped frame carried away, recorded again before anything else this frame draws.
        RecordRequeuedTextureUploads(cmd);

        // Grow the ring if the last frame in this slot ran out, and reset its cursor. Legal here
        // because the slot's fence was waited on above.
        BeginVertexRingFrame();

        return cmd;
    }

    // BeginFrame's acquire. False when the swapchain is out of date, which the caller answers by resizing; any other
    // failure throws, before BeginFrame has moved any frame state.
    private bool AcquireSwapchainImage()
    {
        var result = DeviceApi.vkAcquireNextImageKHR(Swapchain,
            _acquireStuck ? FenceStuckPollTimeoutNs : FenceWaitTimeoutNs,
            _imageAvailableSemaphores[_currentFrame], VkFence.Null, out _currentImageIndex);
        NoteDeviceLost(result, "vkAcquireNextImageKHR");
        if (result is VkResult.Timeout or VkResult.NotReady)
        {
            _acquireStuck = true;
            throw new VkException(VkResult.Timeout, "swapchain image acquire timed out: every image is held");
        }
        _acquireStuck = false;
        if (result == VkResult.ErrorOutOfDateKHR)
            return false;
        // Any other failure (the surface lost, the device lost) must not reach a frame recorded against an
        // image that was never acquired. Thrown before any state below moves.
        if (result != VkResult.SuboptimalKHR) result.CheckResult();
        return true;
    }

    public void BeginRenderPass(VkCommandBuffer cmd, float clearR, float clearG, float clearB, float clearA,
        bool singleSample = false)
    {
        Span<VkClearValue> clears = stackalloc VkClearValue[ClearValueCount];
        var clearCount = FillClearValues(clears, clearR, clearG, clearB, clearA, _mainHasDepth);
        var single = singleSample && SingleSampleMainPassAvailable;
        LastFrameSingleSampled = single;

        fixed (VkClearValue* pClears = clears)
        {
            VkRenderPassBeginInfo rpBI = new()
            {
                renderPass = single ? MainSingleSampleRenderPass : MainRenderPass,
                framebuffer = single ? _singleSampleFramebuffers[_currentImageIndex] : _framebuffers[_currentImageIndex],
                renderArea = new VkRect2D(0, 0, SwapchainWidth, SwapchainHeight),
                clearValueCount = (uint)clearCount,
                pClearValues = pClears
            };
            DeviceApi.vkCmdBeginRenderPass(cmd, &rpBI, VkSubpassContents.Inline);
        }
        _renderPassBegun = true;

        // Set dynamic viewport and scissor
        VkViewport viewport = new(0, 0, SwapchainWidth, SwapchainHeight, 0, 1);
        DeviceApi.vkCmdSetViewport(cmd, 0, viewport);
        VkRect2D scissor = new(0, 0, SwapchainWidth, SwapchainHeight);
        DeviceApi.vkCmdSetScissor(cmd, 0, scissor);
    }

    public void EndFrame(VkCommandBuffer cmd) => SubmitFrame(cmd, endRenderPass: true);

    private void SubmitFrame(VkCommandBuffer cmd, bool endRenderPass)
    {
        // A frame that makes no present (rejected submit, layered window) must not report the last one's rectangle.
        LastPresentRegion = null;
        AssertFrameThread(nameof(SubmitFrame));
        var layeredReadback = false;
        if (endRenderPass)
        {
            DeviceApi.vkCmdEndRenderPass(cmd);
            _renderPassBegun = false;
            // A requested inspector screenshot is recorded HERE — after the render pass left the image
            // in PresentSrcKHR, before the present below releases it — the only window in which this
            // process owns the acquired image. It used to run post-present against an image the
            // presentation engine already owned, which the validation layer flags on every screenshot
            // and which entitles a driver to park the queue (the stuck-fence wedge shape).
            RecordPresentCapture(cmd);
            // HDR only: the composite on the scRGB image, from the SDR layer the main pass just finished (and the
            // capture above just read). Nothing on an SDR context runs this.
            if (_hdrActive) RecordHdrComposite(cmd);
            // A retained frame: what the acquired swapchain image is missing of it, copied across.
            if (_retainedActive) RecordRetainedCopy(cmd);
            // A layered context's frame reaches its window through a readback, recorded here for the same reason:
            // after all the rendering, in the frame's own command buffer. A frame that died before its render pass
            // has nothing to show, and the window keeps what it had.
            if (_layered is not null)
            {
                RecordLayeredReadback(cmd);
                layeredReadback = true;
            }
        }
        EndGpuFrameTiming(cmd);
        DeviceApi.vkEndCommandBuffer(cmd);

        // A layered context acquires nothing and presents nothing, so its submit waits on and signals no semaphore.
        var layered = _layered is not null;
        var waitSemaphore = _imageAvailableSemaphores[_currentFrame];
        // Indexed by ACQUIRED IMAGE, not by frame slot: this is the semaphore vkQueuePresentKHR waits
        // on below, and its availability tracks the image's presentation, not the frame in flight.
        var signalSemaphore = layered ? VkSemaphore.Null : _renderFinishedSemaphores[_currentImageIndex];
        VkPipelineStageFlags waitStage = VkPipelineStageFlags.ColorAttachmentOutput;

        VkSubmitInfo submitInfo = new()
        {
            waitSemaphoreCount = layered ? 0u : 1u,
            pWaitSemaphores = &waitSemaphore,
            pWaitDstStageMask = &waitStage,
            commandBufferCount = 1,
            pCommandBuffers = &cmd,
            signalSemaphoreCount = layered ? 0u : 1u,
            pSignalSemaphores = &signalSemaphore
        };

        // Reset the fence HERE, not in BeginFrame — the whole point is that only the few statements
        // between this reset and the submit below can leave it unsignaled (see the note in BeginFrame).
        // Legal: BeginFrame waited this fence to the signaled state and nothing has been submitted
        // under it since, so it is not in use by any pending submission.
        var frameFence = _inFlightFences[_currentFrame];
        DeviceApi.vkResetFences(1, &frameFence);

        var swapchain = Swapchain;
        var imageIndex = _currentImageIndex;
        VkPresentInfoKHR presentInfo = new()
        {
            waitSemaphoreCount = 1,
            pWaitSemaphores = &signalSemaphore,
            swapchainCount = 1,
            pSwapchains = &swapchain,
            pImageIndices = &imageIndex
        };

        // Submit then present, both on this device's owning thread — the device relies on single-owner
        // submission rather than a lock (see VulkanDevice.AssertQueueThread), so nothing can interleave
        // between the two halves of this frame's queue work.
        VkResult presentResult;
        _dev.AssertQueueThread(nameof(SubmitFrame));
        var submitResult = _dev.QueueSubmit(&submitInfo, frameFence);
        RenderDiag.Vk("submit", submitResult, $"frame={_currentFrame} img={_currentImageIndex}");
        NoteDeviceLost(submitResult, "vkQueueSubmit");

        // Qualcomm Adreno X1-85 (qcdx8380, Windows-on-ARM) returns VK_ERROR_INITIALIZATION_FAILED from
        // vkQueueSubmit, which is not a spec-legal return here (only SUCCESS, OUT_OF_{HOST,DEVICE}_MEMORY
        // and DEVICE_LOST are). It used to be tolerated on the belief that the work executed anyway and the
        // fence signaled normally, which made it free to ignore.
        //
        // MEASURED 2026-08-04: that belief is wrong — the work does NOT execute. A field capture caught the
        // failure mode exactly. After each escalation-recovery, precisely TWO frames were submitted, both
        // rejected with this code, and the third frame then waited forever on the first one's fence. That is
        // what the "GPU wedge" has been all along: not a hung GPU (Windows logged no TDR across any wedge,
        // and the GPU sat idle) but a submission that never happened, leaving a fence nothing could ever
        // signal. Escalation rebuilt the sync objects, which bought exactly two more frames, and it looped —
        // 7 cycles, 14 rejected submits, in one capture.
        //
        // So a rejected submit is now treated as what it is: a DROPPED FRAME. Nothing is in flight, so
        //   - the fence is left unmarked, and BeginFrame skips the wait for an index with no pending submit
        //     (a fence with no submission behind it can never signal; waiting on it WAS the wedge);
        //   - present is skipped, because it would wait on a render-finished semaphore that will never be
        //     signaled either;
        //   - the acquire semaphore is replaced (see ReplaceImageAvailableSemaphore).
        // The frame index still advances, so this degrades to one visibly dropped frame, not a stall.
        var submitted = submitResult == VkResult.Success;
        NoteGpuFrameSubmitted(submitted);
        if (submitted)
        {
            // Ledger: this index now has work in flight that will signal its fence. On a stuck fence the
            // breadcrumb compares this against the index being waited on, which is what tells "the GPU is
            // slow" apart from "nothing was ever submitted under it".
            Volatile.Write(ref _submitOrdinal[_currentFrame], _frameOrdinal);
            Volatile.Write(ref _submitPending[_currentFrame], 1);
            Interlocked.Increment(ref _submitsTotal);
            _rejectedSubmitStreak = 0;
            LastFrameSubmitted = true;
            NoteFrameSubmitted();
        }
        else if (submitResult == VkResult.ErrorInitializationFailed)
        {
            Interlocked.Increment(ref _submitsRejected);
            // Clear the pending mark, do not merely leave it. The ledger has to mean "work is in flight
            // under this index that will signal its fence", and after an EARLIER successful submit on this
            // index it would still read 1 — while the fence has just been reset for a submit that did not
            // take. The next BeginFrame would then wait on a fence with nothing behind it, which is the
            // very wedge this branch exists to prevent. Only the first rejection on a fresh index was
            // covered before.
            Volatile.Write(ref _submitPending[_currentFrame], 0);
            ReplaceImageAvailableSemaphore(_currentFrame);
            // Everything this frame recorded died with it: the uploads it carried go back in line, and a
            // thumbnail copy on this index is cancelled, or the next BeginFrame on it — which skips the
            // fence wait, there being nothing to wait for — would snapshot a readback buffer the GPU
            // never wrote.
            NoteFrameDropped("submit rejected");
            _frameBegun = false;
            _currentFrame = (_currentFrame + 1) % MaxFramesInFlight;
            LastFrameSubmitted = false;

            // A streak is not a dropped frame, it is a device that is not taking work, and a loop that
            // is told nothing goes on counting blank frames as clean forever. Throw the result the
            // driver gave, so the event loop's mid-frame recovery rebuilds sync and swapchain, backs
            // off, and asks the host to shed load when that does not stick. The frame index has
            // already advanced and nothing is in flight under it, so the recovery finds the same
            // state every other mid-frame throw leaves.
            if (++_rejectedSubmitStreak >= RejectedSubmitStreakLimit)
            {
                SdlVulkanLog.Logger.SubmitRejectedStreak(_rejectedSubmitStreak);
                _rejectedSubmitStreak = 0;
                throw new VkException(submitResult,
                    $"{RejectedSubmitStreakLimit} consecutive vkQueueSubmit rejections: the device is not taking work");
            }
            return;
        }
        else
        {
            // Same reasoning as the rejection branch above: the fence is reset and this submit did not
            // take, so nothing will ever signal it. Clear the mark before throwing, or the throw leaves
            // the trap behind for whatever recovers.
            Volatile.Write(ref _submitPending[_currentFrame], 0);
            NoteFrameDropped("submit failed");
            submitResult.CheckResult();
        }

        if (layered)
        {
            // In place of the present: the frame is shown once the GPU has finished it, so this waits for that,
            // bounded like every other wait on the render thread (see PresentLayered).
            _frameBegun = false;
            var submittedFrame = _currentFrame;
            _currentFrame = (_currentFrame + 1) % MaxFramesInFlight;
            if (layeredReadback)
                PresentLayered(submittedFrame);
            return;
        }

        // What changed since the last present, named for the presentation engine (VulkanContext.PresentRegion.cs):
        // taken here, where the present is certain, so a frame that never got this far leaves its damage to the next.
        VkRectLayerKHR changedRect = default;
        VkPresentRegionKHR changedRegion = default;
        VkPresentRegionsKHR changedRegions = default;
        NamePresentRegion(ref presentInfo, &changedRect, &changedRegion, &changedRegions, _dev.IncrementalPresentAvailable);

        // Present is intentionally not CheckResult'd — ErrorOutOfDateKHR/SuboptimalKHR on resize are
        // handled by the next BeginFrame's acquire. Log it (DEBUG only) so we can confirm present is
        // actually succeeding now that submit no longer throws on the benign Adreno quirk above.
        presentResult = DeviceApi.vkQueuePresentKHR(GraphicsQueue, &presentInfo);
        RenderDiag.Vk("present", presentResult, $"frame={_currentFrame} img={_currentImageIndex}");
        NoteDeviceLost(presentResult, "vkQueuePresentKHR");
        NotePresentResult(presentResult);

        _frameBegun = false;
        _currentFrame = (_currentFrame + 1) % MaxFramesInFlight;
    }

    /// <summary>
    /// Resolve a frame that was begun but will not be presented normally, so its fence and its acquired
    /// swapchain image do not leak into the next frame. Safe to call when no frame is in flight (no-op).
    /// <para>
    /// A frame between BeginFrame and EndFrame owns an acquired image, a pending acquire-semaphore signal
    /// and a recording command buffer. Simply walking away from it leaves the semaphore signaled with no
    /// waiter — and the next acquire on the same index would then signal an already-signaled binary
    /// semaphore, which is illegal and is a plausible route to a submit that waits forever. The cheapest
    /// legal resolution is to finish the frame anyway: close the render pass, submit (which consumes the
    /// acquire signal and signals the fence) and present whatever was recorded. A partially-drawn frame
    /// flashes; a wedged device does not come back.
    /// </para>
    /// Render thread only, like the rest of the frame state machine.
    /// </summary>
    public void AbortFrame()
    {
        if (!_frameBegun) return;
        // A frame that threw inside a cached-layer pass still has it open; ending the command buffer
        // inside a render pass is invalid, so close it first (it and the main pass never nest).
        if (_inLayerPass) EndCachedLayerPass(_commandBuffers[_currentFrame]);
        // endRenderPass tracks reality: a frame that died before BeginRenderPass must not have
        // vkCmdEndRenderPass recorded into it (illegal), but still needs the submit to retire its
        // semaphore and fence.
        SubmitFrame(_commandBuffers[_currentFrame], endRenderPass: _renderPassBegun);
    }

    // Inspector screenshot capture, implemented in VulkanContext.SwapchainReadback.cs. Every hook returns at
    // once unless a capture was requested, so with the inspector off there is no readback and no allocation.
    partial void RecordPresentCapture(VkCommandBuffer cmd);
    partial void CancelPresentCaptureOnDroppedFrame();
    partial void ConsumePresentCaptureReadback();
    partial void CleanupPresentCapture();

    [Conditional("DEBUG")]
    private static void DebugLogBufferFull(int vertexOffset, int requestLength)
    {
        var usedMB = (vertexOffset * sizeof(float)) / (1024f * 1024f);
        var requestKB = (requestLength * sizeof(float)) / 1024f;
        Console.Error.WriteLine($"[VkBuffer] FULL at {usedMB:F1}MB, rejected {requestKB:F0}KB write");
    }

    public uint WriteVertices(ReadOnlySpan<float> data)
    {
        _vertexDemand += data.Length;
        var maxFloats = (int)(_vertexBufferSizes[_currentFrame] / sizeof(float));
        if (_vertexOffset + data.Length > maxFloats && !TryGrowVertexRingNow(data.Length))
        {
            // Past VertexRingMaxBytes: dropped for THIS frame; the ring grows to the whole frame's
            // demand at the next frame start (see BeginVertexRingFrame), and VertexRingOverflowed tells
            // the loop to draw again.
            var wanted = (uint)Math.Min((long)_vertexDemand * sizeof(float), VertexRingMaxBytes);
            if (wanted > _vertexRingWanted) _vertexRingWanted = wanted;
            if (!_vertexRingOverflowed)
            {
                _vertexRingOverflowed = true;
                _vertexRingOverflowFrames++;
            }
            DebugLogBufferFull(_vertexOffset, data.Length);
            return uint.MaxValue;
        }

        var byteOffset = (uint)(_vertexOffset * sizeof(float));
        data.CopyTo(new Span<float>(_vertexMapped[_currentFrame] + _vertexOffset, data.Length));
        _vertexOffset += data.Length;
        var used = (uint)_vertexOffset * sizeof(float);
        if (used > _vertexRingPeakBytes) _vertexRingPeakBytes = used;
        return byteOffset;
    }

    /// <summary>
    /// Starts the current slot's frame in the vertex ring: grows the slot's buffer if an earlier
    /// frame ran out, then resets the write cursor. Only legal where the slot's in-flight fence has
    /// just been waited on, which is what makes replacing its buffer safe -- the frame that last
    /// drew from it has retired, and the other slot's frame draws from its own buffer.
    /// </summary>
    /// <remarks>
    /// Growth is per slot and the demand is shared, so a slot grows when its own turn comes and the
    /// request stays pending until every slot can hold it. Sized to the larger of twice the current
    /// size and a quarter over the demand, rounded up to a megabyte and capped at
    /// <see cref="VertexRingMaxBytes"/>: doubling keeps a slowly rising demand from reallocating
    /// every other frame, and the margin over demand keeps the very next frame, which is usually a
    /// little larger than the one that overflowed, from overflowing again.
    /// </remarks>
    private void BeginVertexRingFrame()
    {
        var slot = _currentFrame;
        // What the previous frame needed, whole: a frame that grew its slot mid-frame (see
        // TryGrowVertexRingNow) wrote everything, so this is the only place its total is known, and the
        // slot that did not grow takes it here, where the swap is free, rather than mid-frame.
        var lastDemand = (uint)Math.Min((long)_vertexDemand * sizeof(float), VertexRingMaxBytes);
        if (lastDemand > _vertexRingWanted) _vertexRingWanted = lastDemand;
        var wanted = _vertexRingWanted;
        if (wanted > _vertexBufferSizes[slot])
        {
            var grown = GrownVertexRingSize(_vertexBufferSizes[slot], wanted);
            if (grown > _vertexBufferSizes[slot]) RecreateVertexBuffer(slot, grown);
        }
        if (wanted != 0)
        {
            var everySlotFits = true;
            for (var i = 0; i < MaxFramesInFlight; i++)
                if (_vertexBufferSizes[i] < wanted) everySlotFits = false;
            if (everySlotFits) _vertexRingWanted = 0;
        }
        _vertexOffset = 0;
        _vertexDemand = 0;
        _vertexRingOverflowed = false;
    }

    // The larger of twice the current size and a quarter over the demand, rounded up to a megabyte and
    // capped at VertexRingMaxBytes (see BeginVertexRingFrame's remarks for why both).
    private static uint GrownVertexRingSize(uint current, ulong wanted)
    {
        const ulong megabyte = 1UL << 20;
        var grown = Math.Max(current * 2UL, wanted * 5UL / 4);
        grown = Math.Min(grown, VertexRingMaxBytes);
        grown = (grown + megabyte - 1) & ~(megabyte - 1);
        return (uint)Math.Min(grown, VertexRingMaxBytes);
    }

    /// <summary>
    /// The frame being recorded has run out of its slot's ring: move the slot to a bigger buffer now,
    /// so the write that did not fit, and every one after it, lands. Returns false only past
    /// <see cref="VertexRingMaxBytes"/>, where the write is dropped as before.
    /// </summary>
    /// <remarks>
    /// The ring used to drop the rest of such a frame's draws and grow at the next frame start, and the
    /// frame was presented anyway, missing them: a dense sheet's first draw (98,425 glyphs of text into
    /// a 16 MB ring) came up as an empty page for one frame, then came back. Growing here costs one
    /// allocation on the render thread instead. The draws already recorded bound the old buffer, which
    /// stays alive until this frame has retired (DeferDestroy); every later write and bind goes to the
    /// new one, because every caller binds <see cref="VertexBuffer"/> after its own write. A caller that
    /// draws several writes as ONE range (the bitmap glyph batch) has to notice the buffer change itself.
    /// </remarks>
    private bool TryGrowVertexRingNow(int floats)
    {
        var slot = _currentFrame;
        var needed = (ulong)floats * sizeof(float);
        var grown = GrownVertexRingSize(_vertexBufferSizes[slot], (ulong)_vertexDemand * sizeof(float));
        if (grown < needed || grown <= _vertexBufferSizes[slot]) return false;

        DebugLogRingGrewMidFrame(_vertexBufferSizes[slot], grown);
        DeferDestroy(buffer: _vertexBuffers[slot], memory: _vertexMemories[slot]);
        _vertexBuffers[slot] = VkBuffer.Null;
        _vertexMemories[slot] = VkDeviceMemory.Null;
        _vertexMapped[slot] = null;
        CreateVertexBuffer(slot, grown);
        _vertexOffset = 0;
        _vertexRingGrownMidFrame++;
        return true;
    }

    [Conditional("DEBUG")]
    private static void DebugLogRingGrewMidFrame(uint fromBytes, uint toBytes)
        => Console.Error.WriteLine($"[VkBuffer] grew mid-frame from {fromBytes / (1024f * 1024f):F1}MB to {toBytes / (1024f * 1024f):F1}MB");

    public VkBuffer VertexBuffer => _vertexBuffers[_currentFrame];

    /// <summary>Whether <see cref="Dispose"/> has run: its fences are gone, so nothing may wait on them.</summary>
    internal bool IsDisposed => _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        // An abandoned context is torn down (leaked) by design from wherever the app is on its way down;
        // offscreen contexts have no owning thread.
        if (!_abandoned && !_isOffscreen) DisposeThreadGuard.Enforce(_frameThreadId, "VulkanContext");
        _disposed = true;

        // An abandoned recovery task is still running on a thread nobody can join -- that is what
        // being abandoned means. Freeing the device, surface and instance out from under it is what
        // turns a benign leak into an access violation, so leak them instead and let process exit
        // reclaim them. The loop already chose to leak the THREAD; leaking what that thread can still
        // reach is the same decision carried through, and it is only reachable while the app is on
        // its way down.
        if (_abandoned)
        {
            SdlVulkanLog.Logger.AbandonedContextLeaked();
            return;
        }

        // Drain before teardown so we don't destroy resources the GPU is still reading — but skip
        // it when the GPU is already known stuck (an unbounded vkDeviceWaitIdle on a wedged device
        // would hang the quit, the same "Not responding" failure mode the recovery path avoids).
        if (!_fenceWaitStuck)
        {
            _dev.NoteDeviceWait();
            DeviceApi.vkDeviceWaitIdle();
        }

        // Everything a consumer deferred is destroyed here, before the objects it may depend on go.
        FlushAllDeferredDestroys();
        DestroyGpuTiming();

        CleanupSwapchain();
        CleanupHdrComposite();
        CleanupLoadRenderPass();
        if (_isOffscreen) CleanupOffscreenTarget();
        CleanupThumbnailTarget();
        CleanupCachedLayerTargets();
        CleanupPresentCapture();
        CleanupLayered();

        for (var i = 0; i < MaxFramesInFlight; i++)
        {
            if (_vertexBuffers[i] != VkBuffer.Null)
            {
                DeviceApi.vkUnmapMemory(_vertexMemories[i]);
                DeviceApi.vkDestroyBuffer(_vertexBuffers[i]);
                DeviceApi.vkFreeMemory(_vertexMemories[i]);
            }
        }

        // Present-wait semaphores were already destroyed by the CleanupSwapchain call above, which is
        // why this loop only covers the per-frame objects.
        for (var i = 0; i < MaxFramesInFlight; i++)
        {
            DeviceApi.vkDestroySemaphore(_imageAvailableSemaphores[i]);
            DeviceApi.vkDestroyFence(_inFlightFences[i]);
        }

        // Return the per-frame command buffers to the shared pool. When this context owns the device
        // the pool is destroyed just below anyway, but a shared-device window (one of several) must
        // free them explicitly or they leak until the app tears the device down.
        fixed (VkCommandBuffer* pCmds = _commandBuffers)
            DeviceApi.vkFreeCommandBuffers(CommandPool, (uint)_commandBuffers.Length, pCmds);

        // The surface is per-window (created against the shared instance). Destroy it before the
        // device tears the instance down. The swapchain that referenced it is already gone above.
        // Offscreen contexts have no surface — skip the destroy (Vortice binding AVs on Null).
        if (_surface != VkSurfaceKHR.Null)
            InstanceApi.vkDestroySurfaceKHR(_surface);

        // Only tear down the device if this context created it (single-window / offscreen). A device
        // shared by several windows is disposed by its owner once the last window is gone.
        if (_ownsDevice)
            _dev.Dispose();
    }

    /// <summary>
    /// The extent a swapchain is built at: the surface's <c>currentExtent</c> whenever it states one
    /// (Win32, Android, and X11 always do — and it need not equal the window's pixel size as SDL last
    /// reported it), and the requested size, clamped to the surface's limits, only where it is left
    /// undefined (<c>0xFFFFFFFF</c>, Wayland). So the requested size is a hint; what the swapchain has
    /// is <see cref="SwapchainWidth"/>/<see cref="SwapchainHeight"/>.
    /// </summary>
    internal static VkExtent2D ChooseSwapchainExtent(in VkSurfaceCapabilitiesKHR caps, uint width, uint height)
    {
        var extent = caps.currentExtent;
        if (extent.width == uint.MaxValue)
        {
            extent.width = Math.Clamp(width, caps.minImageExtent.width, caps.maxImageExtent.width);
            extent.height = Math.Clamp(height, caps.minImageExtent.height, caps.maxImageExtent.height);
        }
        return extent;
    }

    /// <summary>
    /// The composite-alpha mode a swapchain asks for, given what the surface offers. An ordinary window takes Opaque,
    /// which desktop surfaces offer; Android surfaces commonly offer Inherit ONLY, and asking for a mode the surface
    /// does not offer fails swapchain creation (reported as VK_ERROR_SURFACE_LOST_KHR on Mali), so without Opaque the
    /// first offered of Inherit, PreMultiplied, PostMultiplied is taken. A transparent window takes PreMultiplied
    /// wherever it is offered, since that is what the pipelines' blending leaves in the framebuffer, and otherwise
    /// falls back to the ordinary choice. PostMultiplied is never chosen for it: the pixels are not straight alpha.
    /// </summary>
    internal static VkCompositeAlphaFlagsKHR ChooseCompositeAlpha(VkCompositeAlphaFlagsKHR supported, bool wantsAlpha)
    {
        if (wantsAlpha && (supported & VkCompositeAlphaFlagsKHR.PreMultiplied) != 0)
            return VkCompositeAlphaFlagsKHR.PreMultiplied;
        if ((supported & VkCompositeAlphaFlagsKHR.Opaque) != 0)
            return VkCompositeAlphaFlagsKHR.Opaque;
        if ((supported & VkCompositeAlphaFlagsKHR.Inherit) != 0)
            return VkCompositeAlphaFlagsKHR.Inherit;
        if ((supported & VkCompositeAlphaFlagsKHR.PreMultiplied) != 0)
            return VkCompositeAlphaFlagsKHR.PreMultiplied;
        if ((supported & VkCompositeAlphaFlagsKHR.PostMultiplied) != 0)
            return VkCompositeAlphaFlagsKHR.PostMultiplied;
        return VkCompositeAlphaFlagsKHR.Opaque;
    }

    private void CreateSwapchain(uint width, uint height)
    {
        // Chosen once against the surface in VulkanDevice.Create; the render pass baked in the same
        // format, so the swapchain images must match it (BGRA on desktop, RGBA on Android/Mali).
        var format = _dev.ColorFormat;
        VkExtent2D extent;
        uint imgCount;
        if (_layered is { } layered)
        {
            // No swapchain: one image of the context's own, the window's size now (which is what a Win32 surface
            // reports as its current extent), read back after every frame (VulkanContext.Layered.cs).
            var (w, h) = layered.PixelSize;
            extent = new VkExtent2D(Math.Max(w, 1u), Math.Max(h, 1u));
            imgCount = CreateLayeredImage(format, extent);
        }
        else
        {
            InstanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(PhysicalDevice, _surface, out var caps);

            extent = ChooseSwapchainExtent(caps, width, height);

            var imageCount = ChooseSwapchainImageCount(caps.minImageCount, caps.maxImageCount, PreferFewestSwapchainImages);
            // HDR asked for: take scRGB when the surface offers it. Asked of the surface itself, each time the swapchain is
            // built, because the formats are per surface (a window on another display). Not asked at all otherwise.
            SurfaceFormatChoice? scRgb = null;
            if (_wantsHdr && ChooseHdrSurfaceFormat() is { IsScRgb: true } choice) scRgb = choice;
            // A software rasteriser keeps the frame in one image of its own (VulkanContext.Retained.cs), which needs the
            // swapchain's images to be a copy's destination.
            var retain = WantsRetainedFrame(caps, hdr: scRgb is not null);
            imgCount = scRgb is { } hdrChoice
                ? CreateSwapchainImages(caps, extent, hdrChoice.Format, imageCount, hdrChoice.ColorSpace)
                : CreateSwapchainImages(caps, extent, format, imageCount, copyDestination: retain);
            if (scRgb is not null) AdoptHdrSwapchain(extent, imgCount);
            else if (retain) AdoptRetainedFrame(extent, imgCount);
        }
        SwapchainFormat = format;
        SwapchainWidth = extent.width;
        SwapchainHeight = extent.height;

        // Create image views
        _swapchainImageViews = new VkImageView[imgCount];
        for (var i = 0; i < imgCount; i++)
        {
            var viewCI = new VkImageViewCreateInfo(
                _swapchainImages[i],
                VkImageViewType.Image2D,
                format,
                VkComponentMapping.Rgba,
                new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1));
            DeviceApi.vkCreateImageView(&viewCI, null, out _swapchainImageViews[i]).CheckResult();
        }

        // Create MSAA color image if needed
        if (MsaaSamples != VkSampleCountFlags.Count1)
        {
            VkImageCreateInfo msaaImageCI = new()
            {
                imageType = VkImageType.Image2D,
                format = format,
                extent = new VkExtent3D(extent.width, extent.height, 1),
                mipLevels = 1,
                arrayLayers = 1,
                samples = MsaaSamples,
                tiling = VkImageTiling.Optimal,
                usage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransientAttachment,
                sharingMode = VkSharingMode.Exclusive
            };
            DeviceApi.vkCreateImage(&msaaImageCI, null, out _msaaImage).CheckResult();

            DeviceApi.vkGetImageMemoryRequirements(_msaaImage, out var memReqs);
            VkMemoryAllocateInfo allocInfo = new()
            {
                allocationSize = memReqs.size,
                memoryTypeIndex = FindTransientMemoryType(memReqs.memoryTypeBits)
            };
            DeviceApi.vkAllocateMemory(&allocInfo, null, out _msaaMemory).CheckResult();
            DeviceApi.vkBindImageMemory(_msaaImage, _msaaMemory, 0).CheckResult();

            var msaaViewCI = new VkImageViewCreateInfo(
                _msaaImage, VkImageViewType.Image2D, format,
                VkComponentMapping.Rgba,
                new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1));
            DeviceApi.vkCreateImageView(&msaaViewCI, null, out _msaaImageView).CheckResult();
        }

        // A swapchain image that has just been created holds nothing, and a resized one holds the
        // wrong size, so no frame may be preserved until each has been painted once.
        ResetDamageState((int)imgCount);
        CreateSwapchainFramebuffers(extent.width, extent.height);
        if (_hdrActive) CreateHdrSwapchainComposite(extent);
    }

    // The part of the swapchain that follows the depth shape: the depth image, the damage load pass, the
    // framebuffers and the single-sample targets, built for whatever has been asked for, so a recreation keeps
    // the shape and a late request is honoured at once. None of it holds a frame's pixels: those are the
    // swapchain's images and, under MSAA, the multisample image, which stay.
    private void CreateSwapchainFramebuffers(uint width, uint height)
    {
        _mainHasDepth = _mainWantsDepth;
        // One depth image for every framebuffer: frames execute in order and the depth is never
        // stored, so image N's pass and image N+1's cannot see each other's values. None at all on the
        // depth-less shape: that is the allocation this saves.
        if (_mainHasDepth)
            CreateDepthAttachment(width, height, out _depthImage, out _depthMemory, out _depthImageView);

        CleanupLoadRenderPass();
        _loadRenderPass = CreateLoadRenderPass(SwapchainFormat);

        // Create framebuffers. Under MSAA the multisample image is the colour attachment and the
        // swapchain image its resolve target; without it the swapchain image is the colour attachment.
        var imgCount = _swapchainImageViews.Length;
        _framebuffers = new VkFramebuffer[imgCount];
        var msaa = MsaaSamples != VkSampleCountFlags.Count1;
        for (var i = 0; i < imgCount; i++)
        {
            _framebuffers[i] = CreateCompatibleFramebuffer(MainRenderPass,
                colorView: msaa ? _msaaImageView : _swapchainImageViews[i],
                depthView: _depthImageView,
                resolveView: _swapchainImageViews[i],
                width, height);
        }
        CreateSingleSampleSwapchainTargets(SwapchainFormat, width, height);
    }

    // The framebuffers and depth images, and nothing else of the swapchain: what a change of shape replaces.
    private void DestroySwapchainFramebuffers()
    {
        CleanupSingleSampleSwapchainTargets();
        foreach (var fb in _framebuffers)
            DeviceApi.vkDestroyFramebuffer(fb);
        _framebuffers = [];
        DestroyDepthAttachment(ref _depthImage, ref _depthMemory, ref _depthImageView);
    }

    // Switches the swapchain to the depth shape: the allocation a mesh asked for. Runs between frames, from
    // BeginFrame; the framebuffers and load passes it replaces may still be named by a frame in flight, so
    // the device is drained first. Bounded: on a drain that times out (a stuck GPU) the switch waits for a
    // later frame, the request standing, rather than destroy what a frame may still read. With no swapchain
    // (surface lost) there is nothing to change and the recreation builds the shape asked for.
    private void AddSwapchainDepth()
    {
        if (_swapchainImageViews.Length == 0) return;
        if (!TryDrainDevice(DrainTimeoutNs, "swapchain depth")) return;
        DestroySwapchainFramebuffers();
        CreateSwapchainFramebuffers(SwapchainWidth, SwapchainHeight);
    }

    // The swapchain itself and its images, for CreateSwapchain: everything about presenting through the surface.
    // Returns how many images the surface handed out.
    private uint CreateSwapchainImages(in VkSurfaceCapabilitiesKHR caps, VkExtent2D extent, VkFormat format,
        uint imageCount, VkColorSpaceKHR colorSpace = VkColorSpaceKHR.SrgbNonLinear, bool copyDestination = false)
    {
        // Prefer Mailbox over Fifo when the driver offers it: Fifo (vsync) can block
        // vkAcquireNextImageKHR for up to a full vblank interval, adding up to ~16 ms of
        // input-to-pixel latency while actively rendering (zoom/pan). Mailbox replaces the
        // queued image instead of waiting — stale intermediate frames are worthless for an
        // interactive viewer. Fifo is the spec-guaranteed fallback. The event loop is
        // idle-suppressing, so Mailbox does not turn the app into a busy renderer.
        var presentMode = VkPresentModeKHR.Fifo;
        uint pmCount;
        InstanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(PhysicalDevice, _surface, &pmCount, null);
        if (pmCount > 0)
        {
            Span<VkPresentModeKHR> modes = stackalloc VkPresentModeKHR[(int)pmCount];
            fixed (VkPresentModeKHR* pModes = modes)
                InstanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(PhysicalDevice, _surface, &pmCount, pModes);
            foreach (var mode in modes)
            {
                if (mode == VkPresentModeKHR.Mailbox)
                {
                    presentMode = VkPresentModeKHR.Mailbox;
                    break;
                }
            }
        }

        var imageUsage = VkImageUsageFlags.ColorAttachment;
        // A retained frame reaches the swapchain's images by a copy; asked only where the surface offers it
        // (WantsRetainedFrame).
        if (copyDestination) imageUsage |= VkImageUsageFlags.TransferDst;
        // TransferSrc lets the inspector copy the presented frame out for screenshots
        // (see VulkanContext.SwapchainReadback.cs). Desktop drivers always support it as a swapchain
        // usage, but Android/Mali swapchains often expose ColorAttachment ONLY — and requesting an
        // unsupported usage fails vkCreateSwapchainKHR (reported as VK_ERROR_SURFACE_LOST_KHR on
        // Android). Only add it when the surface actually advertises it.
        if ((caps.supportedUsageFlags & VkImageUsageFlags.TransferSrc) != 0)
            imageUsage |= VkImageUsageFlags.TransferSrc;

        var compositeAlpha = ChooseCompositeAlpha(caps.supportedCompositeAlpha, _wantsAlpha);
        AlphaPresentation = _wantsAlpha && compositeAlpha == VkCompositeAlphaFlagsKHR.PreMultiplied
            ? AlphaPresentation.Swapchain
            : AlphaPresentation.None;

        VkSwapchainCreateInfoKHR swapCI = new()
        {
            surface = _surface,
            minImageCount = imageCount,
            imageFormat = format,
            imageColorSpace = colorSpace,
            imageExtent = extent,
            imageArrayLayers = 1,
            imageUsage = imageUsage,
            imageSharingMode = VkSharingMode.Exclusive,
            // After a device rotation, currentTransform becomes Rotate90/270 — an app that adopts it
            // as preTransform must render pre-rotated (rotate its projection), which VkRenderer does
            // not. Prefer Identity when supported: the presentation engine applies the rotation
            // itself (small compositor cost on mobile, correct visuals). Desktop surfaces report
            // Identity as current anyway, so this is Android-rotation-only in practice.
            preTransform = (caps.supportedTransforms & VkSurfaceTransformFlagsKHR.Identity) != 0
                ? VkSurfaceTransformFlagsKHR.Identity
                : caps.currentTransform,
            compositeAlpha = compositeAlpha,
            presentMode = presentMode,
            clipped = true,
            oldSwapchain = VkSwapchainKHR.Null
        };

        DeviceApi.vkCreateSwapchainKHR(&swapCI, null, out var swapchain).CheckResult();
        Swapchain = swapchain;
        _swapchainTransformIsIdentity = swapCI.preTransform == VkSurfaceTransformFlagsKHR.Identity;

        // Get swapchain images
        DeviceApi.vkGetSwapchainImagesKHR(Swapchain, out uint imgCount).CheckResult();
        Span<VkImage> images = stackalloc VkImage[(int)imgCount];
        DeviceApi.vkGetSwapchainImagesKHR(Swapchain, images).CheckResult();
        _swapchainImages = images.ToArray();

        // Present-wait semaphores are per image (see the field), so they are built here and torn down
        // in CleanupSwapchain. Rebuilding them with the swapchain also keeps the count correct when a
        // resize changes how many images the surface hands out.
        _renderFinishedSemaphores = new VkSemaphore[imgCount];
        for (var i = 0; i < imgCount; i++)
            DeviceApi.vkCreateSemaphore(out _renderFinishedSemaphores[i]).CheckResult();
        return imgCount;
    }

    private void CleanupSwapchain()
    {
        DestroySwapchainFramebuffers();
        foreach (var iv in _swapchainImageViews)
            DeviceApi.vkDestroyImageView(iv);
        // HDR only: the SDR layers behind those views, the float views, the composite's framebuffers and descriptors.
        if (_hdrLayerImages.Length != 0) CleanupHdrSwapchain();
        // A retained frame's image, behind those views too.
        CleanupRetainedFrame();
        // A layered context's image is its own, where a swapchain's belong to the swapchain, so it goes here.
        CleanupLayeredImage();

        // Cleanup MSAA resources
        if (_msaaImageView != VkImageView.Null)
        {
            DeviceApi.vkDestroyImageView(_msaaImageView);
            _msaaImageView = VkImageView.Null;
        }
        if (_msaaImage != VkImage.Null)
        {
            DeviceApi.vkDestroyImage(_msaaImage);
            _msaaImage = VkImage.Null;
        }
        if (_msaaMemory != VkDeviceMemory.Null)
        {
            DeviceApi.vkFreeMemory(_msaaMemory);
            _msaaMemory = VkDeviceMemory.Null;
        }

        if (Swapchain != VkSwapchainKHR.Null)
            DeviceApi.vkDestroySwapchainKHR(Swapchain);

        // Per-image present-wait semaphores die with the swapchain that sized them. Callers flush the
        // present queue before getting here -- resize / surface-loss / GPU-error recovery via
        // FlushPresentQueueAfterDrain, dispose via vkDeviceWaitIdle -- so nothing is waiting. A fence
        // drain alone would NOT be enough: present is a queue op gated by no fence.
        foreach (var s in _renderFinishedSemaphores)
            DeviceApi.vkDestroySemaphore(s);
        _renderFinishedSemaphores = [];

        _framebuffers = [];
        _swapchainImageViews = [];
        _swapchainImages = [];
        Swapchain = VkSwapchainKHR.Null;
    }

    private void CreateSyncObjects()
    {
        for (var i = 0; i < MaxFramesInFlight; i++)
        {
            // Only the acquire semaphore and the fence are per frame in flight. The present-wait
            // semaphore is per swapchain image and is created in CreateSwapchain (see the field).
            DeviceApi.vkCreateSemaphore(out _imageAvailableSemaphores[i]).CheckResult();
            DeviceApi.vkCreateFence(VkFenceCreateFlags.Signaled, out _inFlightFences[i]).CheckResult();
        }
    }

    private void AllocateCommandBuffers()
    {
        for (var i = 0; i < MaxFramesInFlight; i++)
        {
            DeviceApi.vkAllocateCommandBuffer(CommandPool, out _commandBuffers[i]).CheckResult();
        }
    }

    private void CreateVertexBuffers()
    {
        for (var i = 0; i < MaxFramesInFlight; i++)
            CreateVertexBuffer(i, _vertexBufferSizes[i]);
    }

    private void CreateVertexBuffer(int slot, uint size)
    {
        VkBufferCreateInfo bufCI = new()
        {
            size = size,
            // Indices too: the order see-through triangles are drawn in is written anew with every turn of a model.
            usage = VkBufferUsageFlags.VertexBuffer | VkBufferUsageFlags.IndexBuffer,
            sharingMode = VkSharingMode.Exclusive
        };
        DeviceApi.vkCreateBuffer(&bufCI, null, out _vertexBuffers[slot]).CheckResult();

        DeviceApi.vkGetBufferMemoryRequirements(_vertexBuffers[slot], out var memReqs);
        VkMemoryAllocateInfo allocInfo = new()
        {
            allocationSize = memReqs.size,
            memoryTypeIndex = FindMemoryType(memReqs.memoryTypeBits,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent)
        };
        DeviceApi.vkAllocateMemory(&allocInfo, null, out _vertexMemories[slot]).CheckResult();
        DeviceApi.vkBindBufferMemory(_vertexBuffers[slot], _vertexMemories[slot], 0);

        void* mapped;
        DeviceApi.vkMapMemory(_vertexMemories[slot], 0, size, 0, &mapped);
        _vertexMapped[slot] = (float*)mapped;
        _vertexBufferSizes[slot] = size;
    }

    /// <summary>Replaces one slot's ring buffer with a larger one. The caller has waited on the slot's
    /// fence, so nothing on the GPU still reads the old buffer; it is freed outright, not deferred.</summary>
    private void RecreateVertexBuffer(int slot, uint size)
    {
        if (_vertexBuffers[slot] != VkBuffer.Null)
        {
            DeviceApi.vkUnmapMemory(_vertexMemories[slot]);
            DeviceApi.vkDestroyBuffer(_vertexBuffers[slot]);
            DeviceApi.vkFreeMemory(_vertexMemories[slot]);
            _vertexBuffers[slot] = VkBuffer.Null;
        }
        CreateVertexBuffer(slot, size);
    }
}
