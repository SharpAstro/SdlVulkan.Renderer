using System;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace SdlVulkan.Renderer;

// Damage-based repaint: keep the previous frame's pixels and paint only the region that changed, so a
// frame drawn to update one number in a status bar does not re-shade the whole window. A consumer
// measured the alternative at 8% GPU on an Adreno X1-85 for a 4 Mpix pane, and without damage the only
// two states available are that and zero.
//
// PER SWAPCHAIN IMAGE, which is the whole difficulty. There are 2-3 images and the app renders into
// them in rotation, so the image acquired this frame does not hold the previous frame -- it holds the
// one from 2-3 frames ago. What has to be repainted into it is therefore the UNION of every frame's
// damage since that image was last painted, not this frame's damage. Get it wrong and stale pixels
// appear only at particular frame counts, which reads as an intermittent rendering glitch rather than a
// bookkeeping error. Hence one accumulator per image, unioned on every frame and cleared only for the
// image actually painted.
//
// The accumulator is a bounding box rather than a rect list on purpose. A draw takes ONE scissor
// (multiple scissors need a pipeline with multiple viewports and a shader that selects between them),
// and the app paints its frame once, so a list of rects could only be honoured by replaying the whole
// paint per rect. A box over merged damage is the useful approximation: a status-bar change stays a thin
// strip, which is the case this exists for.
public sealed unsafe partial class VulkanContext
{
    // Same attachments, samples and subpass refs as the swapchain pass -- so the pre-baked pipelines
    // stay render-pass compatible -- differing only in loading the previous colour instead of clearing
    // it. Depth is cleared on this pass as on every other: it is never preserved across frames. It is built
    // on the same shape as the clearing pass it pairs with (with depth or without, _mainHasDepth), so it
    // is rebuilt with the framebuffers when the target changes shape.
    private VkRenderPass _loadRenderPass;

    private readonly SwapchainDamage _damage = new SwapchainDamage();

    /// <summary>Whether the last <see cref="BeginFrameRenderPass"/> restricted painting to a region.</summary>
    public bool LastFrameWasPartial { get; private set; }

    /// <summary>The region the last partial frame was confined to, in swapchain pixels.</summary>
    public VkRect2D LastFrameRegion { get; private set; }

    /// <summary>
    /// Resets damage bookkeeping to "every image unknown", so the next frame for each image clears and
    /// repaints in full. Call whenever the swapchain is created or recreated: the images are new (or
    /// resized), so nothing can be preserved.
    /// </summary>
    private void ResetDamageState(int imageCount)
    {
        _damage.Reset(imageCount);
        // A new swapchain has shown nothing yet: its first present is the whole image (VulkanContext.PresentRegion.cs).
        _changedSincePresent.Reset(1);
        // A retained frame is one image whatever the swapchain holds (VulkanContext.Retained.cs); what each swapchain
        // image is missing of it is kept beside, and starts as all of it.
        if (_retainedActive) _presentDamage.Reset(imageCount);
    }

    /// <summary>
    /// Adds a damaged rect for THIS frame, in swapchain pixels. Accumulates into every image, because
    /// each one will need it whenever its turn comes round.
    /// </summary>
    public void AddFrameDamage(float x, float y, float width, float height)
    {
        _damage.Add(x, y, width, height);
        if (_retainedActive) _presentDamage.Add(x, y, width, height);
        _changedSincePresent.Add(x, y, width, height);
    }

    /// <summary>
    /// Declares that this frame changes an unknown region, so every image must be fully repainted. The
    /// safe answer, and the right one for a resize, a theme change, or any surface whose damage a caller
    /// cannot enumerate.
    /// </summary>
    public void MarkFullFrameDamage()
    {
        _damage.MarkFull();
        if (_retainedActive) _presentDamage.MarkFull();
        _changedSincePresent.MarkFull();
    }

    // The image whose damage this frame took, and the rollback that re-marks it if the frame is dropped.
    private int _damageTakenImage;
    private Action? _markTakenImageFull;

    /// <summary>
    /// Begins the frame's render pass, preserving the previous contents and confining painting to the
    /// accumulated damage when that is possible, and clearing the whole surface when it is not.
    /// </summary>
    /// <remarks>
    /// Viewport stays the FULL surface while the scissor and render area are the damaged region: the
    /// geometry the app submits is in surface coordinates, so shrinking the viewport would squash the
    /// whole frame into the region instead of cropping it to it.
    /// </remarks>
    public void BeginFrameRenderPass(VkCommandBuffer cmd, float clearR, float clearG, float clearB, float clearA,
        bool singleSample = false)
    {
        var idx = (int)_currentImageIndex;
        var single = singleSample && SingleSampleMainPassAvailable;
        // A single-sampled frame loads the swapchain image itself, so it can keep what is there even on a
        // device whose multisampled pass cannot (see VulkanContext.SingleSample.cs).
        var loadPass = single ? _singleSampleLoadRenderPass : _loadRenderPass;

        // TryTake CLEARS as it reads, so it must be asked exactly once per frame whichever path is
        // taken -- the image is about to be painted either way.
        // An HDR frame is composited whole (VulkanContext.Hdr.cs), so it is repainted whole, damage or not.
        // A retained frame is the same image whichever swapchain image was acquired, so its damage is kept at index 0
        // and is this frame's alone (VulkanContext.Retained.cs).
        var damageIdx = _retainedActive ? 0 : idx;
        var partial = _damage.TryTake(damageIdx, out var dx, out var dy, out var dw, out var dh)
            && loadPass != VkRenderPass.Null && !_hdrActive;
        // ...unless the frame never reaches the GPU, in which case nothing was painted and what the image
        // owed is gone with the take: repaint it in full on its next turn (OnFrameDropped). A cached
        // delegate over a field, because this runs every frame and a closure per frame is garbage per
        // frame; the field still names this frame's image when the rollback runs, which is before the
        // next frame takes one.
        _damageTakenImage = damageIdx;
        OnFrameDropped(cmd, _markTakenImageFull ??= () =>
        {
            _damage.MarkImageFull(_damageTakenImage);
            // The retained image never got this frame, and neither did any swapchain image.
            if (_retainedActive) _presentDamage.MarkFull();
        });

        if (!partial)
        {
            BeginRenderPass(cmd, clearR, clearG, clearB, clearA, single);
            LastFrameWasPartial = false;
            LastFrameRegion = new VkRect2D(0, 0, SwapchainWidth, SwapchainHeight);
            return;
        }

        var region = ClampToSwapchain(dx, dy, dw, dh);

        // The colour entry is ignored (loadOp Load), but a depth attachment, when the shape has one, is
        // cleared on this pass like every other, and a clear value must be supplied for every attachment
        // index up to it.
        Span<VkClearValue> clears = stackalloc VkClearValue[ClearValueCount];
        var clearCount = FillClearValues(clears, clearR, clearG, clearB, clearA, _mainHasDepth);

        fixed (VkClearValue* pClears = clears)
        {
            VkRenderPassBeginInfo rpBI = new()
            {
                renderPass = loadPass,
                framebuffer = single ? _singleSampleFramebuffers[idx] : _framebuffers[idx],
                renderArea = region,
                clearValueCount = (uint)clearCount,
                pClearValues = pClears
            };
            DeviceApi.vkCmdBeginRenderPass(cmd, &rpBI, VkSubpassContents.Inline);
        }
        _renderPassBegun = true;
        LastFrameSingleSampled = single;

        // The region is cleared to the frame's clear colour, as a full frame clears the whole image, so a narrowed frame
        // paints its region exactly as a full frame would and keeps every pixel outside it. Loaded and left, the region
        // would hold the last frame's ink under this one's: harmless under a host's opaque fill, but over a transparent
        // backdrop (a premultiplied swapchain, a layered window) or a host that leaves the clear colour as its background,
        // old text stays under new text and a translucent panel darkens with every narrowed frame.
        ClearRegion(cmd, region, clearR, clearG, clearB, clearA);

        VkViewport viewport = new(0, 0, SwapchainWidth, SwapchainHeight, 0, 1);
        DeviceApi.vkCmdSetViewport(cmd, 0, viewport);
        DeviceApi.vkCmdSetScissor(cmd, 0, region);

        LastFrameWasPartial = true;
        LastFrameRegion = region;
    }

    // Clears colour attachment 0 over the frame's region, inside the load pass just begun (the region is its render area,
    // which a clear rectangle must lie within). An empty region has nothing to clear, and a clear rectangle may not be empty.
    private void ClearRegion(VkCommandBuffer cmd, VkRect2D region, float r, float g, float b, float a)
    {
        if (region.extent.width == 0 || region.extent.height == 0)
        {
            return;
        }

        VkClearAttachment attachment = new() { aspectMask = VkImageAspectFlags.Color, colorAttachment = 0 };
        attachment.clearValue.color = new VkClearColorValue(r, g, b, a);
        VkClearRect rect = new()
        {
            rect = region,
            baseArrayLayer = 0,
            layerCount = 1
        };
        DeviceApi.vkCmdClearAttachments(cmd, 1, &attachment, 1, &rect);
    }

    private VkRect2D ClampToSwapchain(float rx, float ry, float rw, float rh)
        => RoundOutClamped(rx, ry, rw, rh, SwapchainWidth, SwapchainHeight);

    // The whole pixels a damage rectangle reaches, inside an image of this size: the origin down, the far edge up.
    internal static VkRect2D RoundOutClamped(float rx, float ry, float rw, float rh, uint swapchainWidth, uint swapchainHeight)
    {
        var x0 = rx < 0f ? 0 : (int)rx;
        var y0 = ry < 0f ? 0 : (int)ry;

        // Ceiling on the far edge: a damaged region that ends mid-pixel still needs that pixel.
        var x1 = (int)MathF.Ceiling(rx + rw);
        var y1 = (int)MathF.Ceiling(ry + rh);
        if (x1 > (int)swapchainWidth) { x1 = (int)swapchainWidth; }
        if (y1 > (int)swapchainHeight) { y1 = (int)swapchainHeight; }

        var w = x1 - x0;
        var h = y1 - y0;
        return new VkRect2D(x0, y0, (uint)(w < 0 ? 0 : w), (uint)(h < 0 ? 0 : h));
    }

    private VkRenderPass CreateLoadRenderPass(VkFormat format)
    {
        // Single sample only. Under MSAA the multisample attachment is transient (storeOp DontCare) and
        // cannot be reloaded from the resolved image, so preserving a frame would need a persistent
        // offscreen target and a blit back -- a different design. Returning Null here makes every frame
        // take the clearing path, which is correct rather than merely safe.
        if (MsaaSamples != VkSampleCountFlags.Count1)
        {
            return VkRenderPass.Null;
        }

        // The shared shape (attachments, samples, dependencies) with only the colour's load and layouts
        // stated here: keep what is already there, starting and ending where the device's main pass leaves
        // its image (ColorFinalLayout): where a presented image sits, on a device made for a surface.
        // The dependencies in particular must stay byte-identical to the clearing pass's: a render pass
        // is compatible with the framebuffers and pipelines created against another only if everything
        // but load/store ops and layouts matches, and dependencies are not in that exemption. The loadOp
        // read this pass needs ordered after its own layout transition is therefore admitted in
        // VulkanDevice.FillSubpassDependencies for every pass, not widened here (tried, and validation
        // answered with VUID-VkRenderPassBeginInfo-renderPass-00904 on every partial frame).
        return VulkanDevice.CreateCompatibleRenderPass(DeviceApi, format, DepthFormat, MsaaSamples,
            VkAttachmentLoadOp.Load, _dev.ColorFinalLayout, _dev.ColorFinalLayout, withDepth: _mainHasDepth);
    }

    private void CleanupLoadRenderPass()
    {
        if (_loadRenderPass != VkRenderPass.Null)
        {
            DeviceApi.vkDestroyRenderPass(_loadRenderPass);
            _loadRenderPass = VkRenderPass.Null;
        }
    }
}
