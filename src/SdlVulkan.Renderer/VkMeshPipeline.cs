using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace SdlVulkan.Renderer;

/// <summary>
/// The depth-tested lit-mesh pipeline, created against the same render pass as every 2D pipeline so a
/// mesh is drawn inline in the frame — after whatever is under it, before whatever goes over it,
/// antialiased by the same MSAA — and its triangles sort themselves through the pass's depth attachment.
/// </summary>
/// <remarks>
/// <para>Held by <see cref="VkPipelineSet"/> beside the 2D pipelines, but a class of its own because it
/// cannot share their layout: the shared push-constant range is 84 bytes and a 3D transform with a
/// material and a light needs 128, and the shared layout declares a combined-image-sampler set this shader has no
/// use for.</para>
/// <para>Three more kinds of draw stand beside it, each a pipeline of its own that is built the first time it
/// is asked for: triangles whose corners each have a material of their own, solid or letting what is behind them
/// through (<see cref="ByCorner"/>), a mesh's edges as
/// lines (<see cref="Edges"/>) and a mesh with a picture on it (<see cref="Textured"/>). They test depth
/// against the lit mesh and each other as the lit mesh does; only the see-through ones write none.</para>
/// <para>The one thing that makes these different from every other pipeline here is
/// <c>depthTestEnable</c>. The 2D pipelines carry a depth-stencil state too — a pass with a depth
/// attachment requires one (and one without ignores it) — with the test switched off, so painter's order goes on deciding what
/// covers what among them, and a 2D draw after a mesh paints over it as it would over anything.</para>
/// </remarks>
public sealed unsafe class VkMeshPipeline : IDisposable
{
    /// <summary>
    /// Push-constant floats: <c>mat4 mvp</c> (16), the diffuse colour and the opacity (4), the highlight and its power (4), where it is
    /// seen from (4), and four packed numbers: the ambient colour, the direction to the lamp, that half way to the viewer, and the kind
    /// of draw. 128 bytes, which every device offers and no more.
    /// </summary>
    public const int PushConstantFloats = 32;

    /// <summary>Bytes per vertex: <c>vec3 position</c> + <c>vec3 normal</c>.</summary>
    public const uint VertexStride = 6 * sizeof(float);

    /// <summary>Bytes per vertex of a mesh with a picture on it: <c>vec3 position</c> + <c>vec3 normal</c> + <c>vec2</c> the
    /// picture's coordinate.</summary>
    public const uint TexturedVertexStride = 8 * sizeof(float);

    private readonly VkDeviceApi _deviceApi;

    // What the pipelines built on first use are built against: the pass and the cache this one was.
    private readonly VkRenderPass _renderPass;
    private readonly VkSampleCountFlags _samples;
    private readonly VkPipelineCache _cache;
    private VkPipeline _colored, _blended;
    private VkPipeline _edges;
    private VkPipeline _textured, _texturedBlended;
    private VkPipelineLayout _texturedLayout;

    public VkPipeline Pipeline { get; }
    public VkPipelineLayout Layout { get; }

    private VkMeshPipeline(VkDeviceApi deviceApi, VkPipeline pipeline, VkPipelineLayout layout,
        VkRenderPass renderPass, VkSampleCountFlags samples, VkPipelineCache cache)
    {
        _deviceApi = deviceApi;
        Pipeline = pipeline;
        Layout = layout;
        _renderPass = renderPass;
        _samples = samples;
        _cache = cache;
    }

    /// <summary>
    /// Triangles whose corners each have a material of their own (<see cref="BlendedMeshVertex"/>), in <see cref="Layout"/>. With
    /// <paramref name="isBlended"/> they let what is behind them through: blended over what is drawn, tested against its depth and
    /// leaving none of their own, so they hide nothing.
    /// </summary>
    public VkPipeline ByCorner(bool isBlended)
    {
        ref var made = ref isBlended ? ref _blended : ref _colored;
        if (made != VkPipeline.Null) return made;
        VkVertexInputBindingDescription binding = new(BlendedMeshVertex.Stride);
        var attributes = stackalloc VkVertexInputAttributeDescription[5];
        attributes[0] = new(0, VkFormat.R32G32B32Sfloat, 0);                   // position
        attributes[1] = new(1, VkFormat.R16G16B16A16Snorm, 3 * sizeof(float)); // normal
        attributes[2] = new(2, VkFormat.R8G8B8A8Unorm, 5 * sizeof(float));     // diffuse colour and opacity
        attributes[3] = new(3, VkFormat.R8G8B8A8Unorm, 6 * sizeof(float));     // ambient colour
        attributes[4] = new(4, VkFormat.R8G8B8A8Unorm, 7 * sizeof(float));     // highlight and its power
        return made = CreatePipeline(_deviceApi, _cache, _renderPass, _samples, Layout, "meshblend.vert", "meshblend.frag",
            &binding, attributes, 5, isBlended);
    }

    /// <summary>A mesh's edges as lines, an instance each (<see cref="MeshEdge"/>). In <see cref="Layout"/>.</summary>
    public VkPipeline Edges
    {
        get
        {
            if (_edges != VkPipeline.Null) return _edges;
            VkVertexInputBindingDescription binding = new(MeshEdge.Stride, VkVertexInputRate.Instance);
            var attributes = stackalloc VkVertexInputAttributeDescription[3];
            attributes[0] = new(0, VkFormat.R32G32B32Sfloat, 0);                   // one end
            attributes[1] = new(1, VkFormat.R32G32B32Sfloat, 3 * sizeof(float));   // the other
            attributes[2] = new(2, VkFormat.R16G16B16A16Snorm, 6 * sizeof(float)); // the two faces
            return _edges = CreatePipeline(_deviceApi, _cache, _renderPass, _samples, Layout, "meshedge.vert", "flat.frag",
                &binding, attributes, 3, isBlended: false);
        }
    }

    /// <summary>
    /// The lit mesh with a picture on it, eight floats a vertex: position, normal and the picture's coordinate. In
    /// <see cref="TexturedLayout"/>, which takes the picture's set; <paramref name="setLayout"/> is what such a set is laid out by
    /// (<see cref="VulkanDevice.DescriptorSetLayout"/>). With <paramref name="isBlended"/> it is blended over what is drawn, tested
    /// against its depth and leaving none of its own.
    /// </summary>
    public VkPipeline Textured(VkDescriptorSetLayout setLayout, bool isBlended)
    {
        ref var made = ref isBlended ? ref _texturedBlended : ref _textured;
        if (made != VkPipeline.Null) return made;
        if (_texturedLayout == VkPipelineLayout.Null) _texturedLayout = CreateLayout(_deviceApi, setLayout);
        VkVertexInputBindingDescription binding = new(TexturedVertexStride);
        var attributes = stackalloc VkVertexInputAttributeDescription[3];
        attributes[0] = new(0, VkFormat.R32G32B32Sfloat, 0);                 // position
        attributes[1] = new(1, VkFormat.R32G32B32Sfloat, 3 * sizeof(float)); // normal
        attributes[2] = new(2, VkFormat.R32G32Sfloat, 6 * sizeof(float));    // the picture's coordinate
        return made = CreatePipeline(_deviceApi, _cache, _renderPass, _samples, _texturedLayout, "meshtex.vert", "meshtex.frag",
            &binding, attributes, 3, isBlended);
    }

    /// <summary>The layout <see cref="Textured"/> is drawn with; null until it has been asked for.</summary>
    public VkPipelineLayout TexturedLayout => _texturedLayout;

    /// <summary>
    /// Create the pipeline for <paramref name="renderPass"/> at <paramref name="msaaSamples"/> — the
    /// device's shared pass and sample count, which every pass on the depth shape is compatible with. Only
    /// that shape: a mesh tests depth, so there is no such pipeline for a pass without the attachment.
    /// </summary>
    public static VkMeshPipeline Create(VkDeviceApi deviceApi, VkRenderPass renderPass, VkSampleCountFlags msaaSamples)
        => Create(deviceApi, renderPass, msaaSamples, VkPipelineCache.Null);

    /// <summary>As <see cref="Create(VkDeviceApi, VkRenderPass, VkSampleCountFlags)"/>, built through
    /// <paramref name="cache"/> (the device's <see cref="VulkanDevice.PipelineCache"/>).</summary>
    public static VkMeshPipeline Create(VkDeviceApi deviceApi, VkRenderPass renderPass, VkSampleCountFlags msaaSamples,
        VkPipelineCache cache)
    {
        var layout = CreateLayout(deviceApi, VkDescriptorSetLayout.Null);
        VkVertexInputBindingDescription binding = new(VertexStride);
        var attributes = stackalloc VkVertexInputAttributeDescription[2];
        attributes[0] = new(0, VkFormat.R32G32B32Sfloat, 0);                 // position
        attributes[1] = new(1, VkFormat.R32G32B32Sfloat, 3 * sizeof(float)); // normal
        var pipeline = CreatePipeline(deviceApi, cache, renderPass, msaaSamples, layout, "mesh.vert", "mesh.frag",
            &binding, attributes, 2, isBlended: false);
        return new VkMeshPipeline(deviceApi, pipeline, layout, renderPass, msaaSamples, cache);
    }

    /// <summary>The push block every mesh shader reads, and the set of a picture where there is one.</summary>
    private static VkPipelineLayout CreateLayout(VkDeviceApi deviceApi, VkDescriptorSetLayout setLayout)
    {
        VkPushConstantRange pushRange = new()
        {
            stageFlags = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment,
            offset = 0,
            size = PushConstantFloats * sizeof(float)
        };
        VkPipelineLayoutCreateInfo layoutCI = new()
        {
            setLayoutCount = setLayout == VkDescriptorSetLayout.Null ? 0u : 1u,
            pSetLayouts = &setLayout,
            pushConstantRangeCount = 1,
            pPushConstantRanges = &pushRange
        };
        deviceApi.vkCreatePipelineLayout(&layoutCI, null, out var layout).CheckResult();

        return layout;
    }

    private static VkPipeline CreatePipeline(VkDeviceApi deviceApi, VkPipelineCache cache, VkRenderPass renderPass,
        VkSampleCountFlags msaaSamples, VkPipelineLayout layout, string vertexShader, string fragmentShader,
        VkVertexInputBindingDescription* binding, VkVertexInputAttributeDescription* attributes, uint attributeCount,
        bool isBlended)
    {
        var vertModule = VkPipelineSet.LoadEmbeddedModule(deviceApi, vertexShader);
        var fragModule = VkPipelineSet.LoadEmbeddedModule(deviceApi, fragmentShader);
        try
        {
            VkUtf8ReadOnlyString entryPoint = "main"u8;
            var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
            stages[0] = new() { stage = VkShaderStageFlags.Vertex, module = vertModule, pName = entryPoint };
            stages[1] = new() { stage = VkShaderStageFlags.Fragment, module = fragModule, pName = entryPoint };

            VkPipelineVertexInputStateCreateInfo vertexInput = new()
            {
                vertexBindingDescriptionCount = 1,
                pVertexBindingDescriptions = binding,
                vertexAttributeDescriptionCount = attributeCount,
                pVertexAttributeDescriptions = attributes
            };

            VkPipelineInputAssemblyStateCreateInfo inputAssembly = new(VkPrimitiveTopology.TriangleList);
            VkPipelineViewportStateCreateInfo viewportState = new(1, 1);

            // Culling OFF. A tessellated CAD assembly routinely disagrees about winding between parts,
            // and a dropped face is a hole in the model; the fragment shader lights two-sided to match.
            VkPipelineRasterizationStateCreateInfo rasterizer = new()
            {
                polygonMode = VkPolygonMode.Fill,
                lineWidth = 1.0f,
                cullMode = VkCullModeFlags.None,
                frontFace = VkFrontFace.CounterClockwise
            };

            // The pass's sample count, like every other pipeline: the mesh's edges are antialiased by the
            // same MSAA as the strokes and fills around it.
            VkPipelineMultisampleStateCreateInfo multisample = new()
            {
                rasterizationSamples = msaaSamples
            };

            // The whole point of the pipeline. Less against the pass's 1.0 clear: a fragment survives
            // when it is nearer than what is already there, and on a freshly cleared buffer everything
            // is. VkRenderer.BeginMeshRegion re-clears the depth under each model so two models on one
            // frame never test against each other. A see-through surface leaves no depth: what is drawn after it and
            // lies behind it still shows through.
            VkPipelineDepthStencilStateCreateInfo depthStencil = new()
            {
                depthTestEnable = true,
                depthWriteEnable = !isBlended,
                depthCompareOp = VkCompareOp.Less,
                depthBoundsTestEnable = false,
                stencilTestEnable = false
            };

            // Blending OFF for a solid, unlike every other pipeline here. Depth decides visibility, and alpha
            // blending depth-tested geometry is order-dependent again — the exact property this
            // pipeline exists to escape. Translucent meshes are drawn after the solid ones, sorted back to front
            // by the caller (VkRenderer.DrawBlendedMesh), and blend as the 2D pipelines do: the alpha that ends in the
            // target is the coverage of both, so a surface over a solid page leaves the page solid.
            var blendAttachments = stackalloc VkPipelineColorBlendAttachmentState[1];
            blendAttachments[0] = new VkPipelineColorBlendAttachmentState
            {
                colorWriteMask = VkColorComponentFlags.All,
                blendEnable = isBlended,
                srcColorBlendFactor = VkBlendFactor.SrcAlpha,
                dstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                colorBlendOp = VkBlendOp.Add,
                srcAlphaBlendFactor = VkBlendFactor.One,
                dstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                alphaBlendOp = VkBlendOp.Add
            };
            VkPipelineColorBlendStateCreateInfo colorBlend = new()
            {
                attachmentCount = 1,
                pAttachments = blendAttachments
            };

            var dynamicStates = stackalloc VkDynamicState[2];
            dynamicStates[0] = VkDynamicState.Viewport;
            dynamicStates[1] = VkDynamicState.Scissor;
            VkPipelineDynamicStateCreateInfo dynamicState = new()
            {
                dynamicStateCount = 2,
                pDynamicStates = dynamicStates
            };

            VkGraphicsPipelineCreateInfo pipelineCI = new()
            {
                stageCount = 2,
                pStages = stages,
                pVertexInputState = &vertexInput,
                pInputAssemblyState = &inputAssembly,
                pViewportState = &viewportState,
                pRasterizationState = &rasterizer,
                pMultisampleState = &multisample,
                pDepthStencilState = &depthStencil,
                pColorBlendState = &colorBlend,
                pDynamicState = &dynamicState,
                layout = layout,
                renderPass = renderPass,
                subpass = 0
            };

            VkPipeline pipeline;
            deviceApi.vkCreateGraphicsPipelines(cache, 1, &pipelineCI, null, &pipeline).CheckResult();
            return pipeline;
        }
        finally
        {
            deviceApi.vkDestroyShaderModule(vertModule);
            deviceApi.vkDestroyShaderModule(fragModule);
        }
    }

    /// <summary>
    /// Push the constants and draw one mesh. <paramref name="pushConstants"/> is
    /// <see cref="PushConstantFloats"/> floats, laid out as that says. The caller binds <see cref="Pipeline"/> first — <c>VkRenderer</c> does
    /// so through its bind cache, which is what lets a model of many parts bind once.
    /// </summary>
    public void Draw(VkCommandBuffer cmd, ReadOnlySpan<float> pushConstants,
        VkBuffer vertexBuffer, ulong vertexOffset, uint vertexCount)
    {
        if (pushConstants.Length < PushConstantFloats || vertexCount == 0) return;

        fixed (float* pPC = pushConstants)
            _deviceApi.vkCmdPushConstants(cmd, Layout,
                VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0,
                PushConstantFloats * sizeof(float), pPC);

        var buffer = vertexBuffer;
        var offset = vertexOffset;
        _deviceApi.vkCmdBindVertexBuffers(cmd, 0, 1, &buffer, &offset);
        _deviceApi.vkCmdDraw(cmd, vertexCount, 1, 0, 0);
    }

    public void Dispose()
    {
        _deviceApi.vkDestroyPipeline(Pipeline);
        if (_colored != VkPipeline.Null) _deviceApi.vkDestroyPipeline(_colored);
        if (_blended != VkPipeline.Null) _deviceApi.vkDestroyPipeline(_blended);
        if (_edges != VkPipeline.Null) _deviceApi.vkDestroyPipeline(_edges);
        if (_textured != VkPipeline.Null) _deviceApi.vkDestroyPipeline(_textured);
        if (_texturedBlended != VkPipeline.Null) _deviceApi.vkDestroyPipeline(_texturedBlended);
        if (_texturedLayout != VkPipelineLayout.Null) _deviceApi.vkDestroyPipelineLayout(_texturedLayout);
        _deviceApi.vkDestroyPipelineLayout(Layout);
    }
}
