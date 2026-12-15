using Microsoft.Extensions.Logging;
using Vortice.Vulkan;

namespace SdlVulkan.Renderer;

/// <summary>
/// Source-generated log events for the renderer's unconditional diagnostics (see
/// <see cref="SdlVulkanLog"/> for where they go). <c>[LoggerMessage]</c> compiles each template
/// once at build time — the generated body gates on <c>IsEnabled</c>, allocates nothing when the
/// level is filtered, and never runtime-parses a template — which also makes it safe for messages
/// whose arguments may themselves contain braces (breadcrumbs, validation text).
/// <para>
/// Message templates deliberately reproduce the exact former <c>Console.Error</c> text, including
/// the <c>[SdlEventLoop]</c>/<c>[VulkanContext]</c> prefixes: field-log tooling greps these lines,
/// and the default stderr sink prints message-only, so the prefix is the only component identity
/// the line carries there. Event ids: 1xx event loop, 2xx context/frame, 3xx readback,
/// 4xx validation, 5xx device selection.
/// </para>
/// </summary>
internal static partial class LogEvents
{
    [LoggerMessage(101, LogLevel.Information, "[SdlEventLoop] GPU recovery completed (window {WindowId}); resuming.")]
    public static partial void GpuRecoveryCompleted(this ILogger logger, uint windowId);

    [LoggerMessage(102, LogLevel.Critical, "[SdlEventLoop] GPU recovery failed: {Reason}. Stopping event loop.")]
    public static partial void GpuRecoveryFailed(this ILogger logger, string? reason);

    [LoggerMessage(103, LogLevel.Critical, "[SdlEventLoop] GPU wedged: recovery did not return within {DeadlineMs}ms (window {WindowId}). Abandoning device.")]
    public static partial void GpuWedgedRecoveryDeadline(this ILogger logger, long deadlineMs, uint windowId);

    [LoggerMessage(116, LogLevel.Warning, "[VulkanContext] Context abandoned: leaking device, surface and instance rather than freeing them under a recovery task that is still running.")]
    public static partial void AbandonedContextLeaked(this ILogger logger);

    [LoggerMessage(104, LogLevel.Error, "[SdlEventLoop] OnGpuWedged handler threw: {ExceptionType}: {ExceptionMessage}")]
    public static partial void OnGpuWedgedHandlerThrew(this ILogger logger, string exceptionType, string exceptionMessage);

    [LoggerMessage(105, LogLevel.Information, "[SdlEventLoop] GPU fence recovered after {StuckMs}ms (window {WindowId}); no teardown needed.")]
    public static partial void GpuFenceRecovered(this ILogger logger, long stuckMs, uint windowId);

    [LoggerMessage(106, LogLevel.Warning, "[SdlEventLoop] GPU fence late (window {WindowId}); retrying without teardown ({Idle}); {Ledger}.")]
    public static partial void GpuFenceLate(this ILogger logger, uint windowId, string idle, string ledger);

    [LoggerMessage(107, LogLevel.Warning, "[SdlEventLoop] GPU fence stuck for {StuckMs}ms (window {WindowId}); escalating to full recovery.")]
    public static partial void GpuFenceStuckEscalating(this ILogger logger, long stuckMs, uint windowId);

    [LoggerMessage(119, LogLevel.Information, "[SdlEventLoop] frame {Frame} (window {WindowId}): {FrameMs:F2}ms = begin {BeginMs:F2} + hooks {HooksMs:F2} + render {RenderMs:F2} + end {EndMs:F2}; GPU frame {GpuFrame}: {GpuMs:F2}ms ({GpuSections}); present {PresentRegion}")]
    public static partial void FrameTiming(this ILogger logger, uint windowId, long frame, double frameMs, double beginMs,
        double hooksMs, double renderMs, double endMs, long gpuFrame, double gpuMs, string gpuSections, string presentRegion);

    [LoggerMessage(121, LogLevel.Information, "[SdlEventLoop] input in {Seconds:F1}s: mouse {Mouse}, touch-as-mouse {TouchMouse}, pen-as-mouse {PenMouse}, finger {Finger}, wheel {Wheel}, key {Key}, held back {HeldBack}; queued {AgeAvgMs:F1}ms avg, {AgeMaxMs:F1}ms max")]
    public static partial void InputTraced(this ILogger logger, double seconds, int mouse, int touchMouse, int penMouse, int finger,
        int wheel, int key, int heldBack, double ageAvgMs, double ageMaxMs);

    [LoggerMessage(120, LogLevel.Warning, "[VkRenderer] the single-sample pipelines could not be built ({Reason}); every main pass stays multisampled.")]
    public static partial void SingleSamplePipelinesFailed(this ILogger logger, string? reason);

    [LoggerMessage(108, LogLevel.Error, "[SdlEventLoop] wedge breadcrumb (window {WindowId}): {AtlasBreadcrumb}; {ChurnBreadcrumb}; {Ledger}; {CleanFrameAge}")]
    public static partial void WedgeBreadcrumb(this ILogger logger, uint windowId, string atlasBreadcrumb, string churnBreadcrumb, string ledger, string cleanFrameAge);

    [LoggerMessage(109, LogLevel.Critical, "[SdlEventLoop] GPU wedged: {Escalations} stuck escalations without a clean frame (window {WindowId}). Abandoning device.")]
    public static partial void GpuWedgedEscalationLimit(this ILogger logger, int escalations, uint windowId);

    [LoggerMessage(110, LogLevel.Warning, "[SdlEventLoop] Vulkan error mid-frame (window {WindowId}): {Result}. Recovering swapchain.")]
    public static partial void VulkanErrorMidFrame(this ILogger logger, uint windowId, VkResult result);

    [LoggerMessage(111, LogLevel.Error, "[SdlEventLoop] render degraded (recover streak {RecoverStreak}, window {WindowId}); requesting load-shed.")]
    public static partial void RenderDegraded(this ILogger logger, int recoverStreak, uint windowId);

    [LoggerMessage(112, LogLevel.Error, "[SdlEventLoop] OnRenderDegraded handler threw: {ExceptionType}: {ExceptionMessage}")]
    public static partial void OnRenderDegradedHandlerThrew(this ILogger logger, string exceptionType, string exceptionMessage);

    [LoggerMessage(113, LogLevel.Critical, "[SdlEventLoop] Vulkan recovery failed: {ExceptionType}: {ExceptionMessage}. Stopping event loop.")]
    public static partial void VulkanRecoveryFailed(this ILogger logger, string exceptionType, string exceptionMessage);

    [LoggerMessage(114, LogLevel.Error, "[SdlEventLoop] AbortFrame after a mid-frame exception threw: {ExceptionType}: {ExceptionMessage}")]
    public static partial void AbortFrameThrew(this ILogger logger, string exceptionType, string exceptionMessage);

    [LoggerMessage(117, LogLevel.Critical, "[SdlEventLoop] device is not taking work: {Recoveries} recoveries over {ElapsedMs}ms with no clean frame ({Result}, window {WindowId}); treating it as lost and stopping.")]
    public static partial void DeviceNotTakingWork(this ILogger logger, int recoveries, long elapsedMs, VkResult result, uint windowId);

    [LoggerMessage(115, LogLevel.Critical, "[SdlEventLoop] device lost mid-frame (window {WindowId}); terminal by spec, abandoning the device without attempting swapchain recovery.")]
    public static partial void DeviceLostTerminal(this ILogger logger, uint windowId);

    [LoggerMessage(208, LogLevel.Warning, "[VulkanContext] GPU frame {FrameOrdinal} took {GpuMs:F0}ms on the GPU (budget {BudgetMs:F0}ms; the OS resets a context whose work runs past its GPU timeout, 2 s by default on Windows); sections: {Sections}.")]
    public static partial void GpuFrameSlow(this ILogger logger, long frameOrdinal, double gpuMs, double budgetMs, string sections);

    [LoggerMessage(209, LogLevel.Information, "[VulkanContext] GPU frame timing unavailable on this queue (timestampValidBits = 0); LastGpuFrameMs stays NaN.")]
    public static partial void GpuTimingUnsupported(this ILogger logger);

    [LoggerMessage(212, LogLevel.Information, "[VulkanContext] frame did not reach the queue ({Why}); put {Count} piece(s) of recorded work back in line for the next frame.")]
    public static partial void FrameDroppedWorkRequeued(this ILogger logger, int count, string why);

#if DEBUG
    // Warning, not Information: a log carrying a faked wedge must say so where anyone reading it for a
    // real one will look, because the lines the renderer writes in reply (201, 202, 207) are the real ones.
    [LoggerMessage(210, LogLevel.Warning, "[VulkanContext] GPU FAULT INJECTION armed (DEBUG): {Fault}. The submit failures that follow are faked; nothing is sent to the GPU while it is armed.")]
    public static partial void GpuFaultArmed(this ILogger logger, string fault);

    [LoggerMessage(211, LogLevel.Warning, "[VulkanContext] GPU FAULT INJECTION cleared (DEBUG) after {Faked} faked submit result(s) on this device.")]
    public static partial void GpuFaultCleared(this ILogger logger, long faked);
#endif

    [LoggerMessage(207, LogLevel.Error, "[VulkanContext] {Streak} consecutive vkQueueSubmit rejections (ErrorInitializationFailed): the device is not taking work; escalating to mid-frame recovery.")]
    public static partial void SubmitRejectedStreak(this ILogger logger, int streak);

    [LoggerMessage(201, LogLevel.Error, "[VulkanContext] vkQueueSubmit rejected frame {FrameIndex} (ErrorInitializationFailed); dropped the frame and replaced its acquire semaphore.")]
    public static partial void SubmitRejectedFrameDropped(this ILogger logger, int frameIndex);

    [LoggerMessage(202, LogLevel.Critical, "[VulkanContext] VK_ERROR_DEVICE_LOST from {Where} — the device is gone (GPU reset / TDR). This is a real device loss, not a late fence.")]
    public static partial void DeviceLostReported(this ILogger logger, string where);

    [LoggerMessage(203, LogLevel.Warning, "[VulkanContext] GPU already known stuck; skipping drain before {Context}.")]
    public static partial void DrainSkippedGpuStuck(this ILogger logger, string context);

    [LoggerMessage(204, LogLevel.Warning, "[VulkanContext] GPU did not idle within {TimeoutMs}ms during {Context}; forcing teardown.")]
    public static partial void DrainTimedOut(this ILogger logger, ulong timeoutMs, string context);

    [LoggerMessage(205, LogLevel.Warning, "[VulkanContext] GPU already known stuck; skipping {Context} drain.")]
    public static partial void AtlasDrainSkippedGpuStuck(this ILogger logger, string context);

    [LoggerMessage(206, LogLevel.Warning, "[VulkanContext] {Context} drain timed out after {TimeoutMs}ms; proceeding (atlas swap may race a wedged GPU that is about to be recovered).")]
    public static partial void AtlasDrainTimedOut(this ILogger logger, string context, ulong timeoutMs);

    [LoggerMessage(301, LogLevel.Warning, "[VulkanContext] screenshot readback skipped: GPU known stuck.")]
    public static partial void ReadbackSkippedGpuStuck(this ILogger logger);

    [LoggerMessage(302, LogLevel.Warning, "[VulkanContext] screenshot readback timed out after {TimeoutMs}ms; aborting (GPU saturated).")]
    public static partial void ReadbackTimedOut(this ILogger logger, ulong timeoutMs);

    // Once per layered window: a refusal that repeats would otherwise be a line per frame. The window keeps showing
    // the last frame it took, so a window that stops updating is attributable to this.
    [LoggerMessage(303, LogLevel.Warning, "[VulkanContext] UpdateLayeredWindow failed (error {Error}); the layered window keeps its last frame.")]
    public static partial void LayeredWindowUpdateFailed(this ILogger logger, int error);

    [LoggerMessage(401, LogLevel.Warning, "[validation] messenger install failed: {Reason}")]
    public static partial void ValidationMessengerInstallFailed(this ILogger logger, string reason);

    // Level comes from the validation layer's own severity, so it is a runtime parameter.
    [LoggerMessage(EventId = 402, Message = "{ValidationLine}")]
    public static partial void ValidationMessage(this ILogger logger, LogLevel level, string validationLine);

    // Logged once per device creation. On a multi-GPU host (a discrete card plus an iGPU) the picker
    // takes the first device that satisfies the requirements, and enumeration order is up to the
    // loader, so which GPU is in use is not otherwise knowable. A later GPU report (device loss, a
    // wedge, a driver quirk) cannot be attributed to hardware without this line.
    [LoggerMessage(501, LogLevel.Information, "[VulkanDevice] selected {DeviceName} ({DeviceType}, driver {DriverVersion}, Vulkan {ApiVersion}), queue family {QueueFamily}, from {DeviceCount} enumerated.")]
    public static partial void PhysicalDeviceSelected(this ILogger logger, string deviceName, string deviceType, string driverVersion, string apiVersion, uint queueFamily, uint deviceCount);

    // A transparent window is the one place the renderer may run on a second device, typically Mesa's Dozen on
    // Windows, whose native drivers offer no premultiplied alpha. Logged so a slower window, or one whose GPU resources are
    // not the other windows', is attributable to that choice.
    [LoggerMessage(502, LogLevel.Information, "[VulkanDevice] {NativeDevice} offers no premultiplied alpha on a transparent window's surface; that window uses {AlphaDevice}.")]
    public static partial void TransparentWindowDevice(this ILogger logger, string nativeDevice, string alphaDevice);

    // ...and when the window's context is on a device that does not offer it (no other device does, or the caller kept
    // the window on the native one), where there are no layered windows to fall back on, it gets an opaque swapchain.
    [LoggerMessage(503, LogLevel.Information, "[VulkanContext] {Device} offers no premultiplied alpha on a transparent window's surface, and there are no layered windows here: the window's swapchain is opaque.")]
    public static partial void TransparentWindowOpaque(this ILogger logger, string device);

    // On Windows there are: the window is drawn into an image of its own on that device, read back after every frame and
    // handed over with UpdateLayeredWindow. Logged because that readback is a cost per frame, growing with the window's
    // size, that a swapchain does not have.
    [LoggerMessage(504, LogLevel.Information, "[VulkanContext] {Device} offers no premultiplied alpha on a transparent window's surface: the window is drawn offscreen on it and handed to Windows as a layered window, one readback per frame.")]
    public static partial void TransparentWindowLayered(this ILogger logger, string device);

    // Said once per swapchain, since it changes what a frame costs and where its pixels are: a full repaint is drawn
    // once where it would be drawn once per swapchain image, at the price of a copy per frame.
    [LoggerMessage(505, LogLevel.Information, "[VulkanContext] the frame is kept in one image on {Device} and copied to the swapchain's {ImageCount} (a software rasteriser, or SDLVK_RETAINED_FRAME=1): a full repaint is drawn once.")]
    public static partial void FrameRetained(this ILogger logger, string device, uint imageCount);

    // DisposeThreadGuard's warning for a window or context disposed off the loop's thread.
    [LoggerMessage(506, LogLevel.Warning, "[Dispose] {Message}")]
    public static partial void DisposedOffThread(this ILogger logger, string message);

    // VulkanDevice.PipelineCache: a saved cache that was not this device's, or one that could not be read or written.
    // Either way the device builds without it, as it did before there was a cache; the launch is only slower.
    [LoggerMessage(507, LogLevel.Information, "[VulkanDevice] pipeline cache {File} ({Bytes} bytes) not used: {Reason}; starting an empty one.")]
    public static partial void PipelineCacheRejected(this ILogger logger, string file, int bytes, string reason);

    [LoggerMessage(508, LogLevel.Warning, "[VulkanDevice] pipeline cache {File} could not be {Action}: {Message}")]
    public static partial void PipelineCacheIoFailed(this ILogger logger, string action, string file, string message);
}
