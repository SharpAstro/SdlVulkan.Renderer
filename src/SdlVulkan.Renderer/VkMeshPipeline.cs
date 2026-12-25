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
/// is asked for: a mesh whose corners each have a material of their own (<see cref="Colored"/>), one with a picture
/// on it (<see cref="Textured"/>), and what a mesh that is drawn mirrors of its surroundings (<see cref="Mirroring"/>). They test
/// depth against the lit mesh and each other as the lit mesh does.</para>
/// <para>A see-through mesh takes two, drawn one after the other (<see cref="MeshPass"/>): the first leaves the depth of its
/// nearest surface, and the second blends that surface alone over what is there. One triangle, which cannot lie over itself, takes one.</para>
/// <para>The one thing that makes these different from every other pipeline here is
/// <c>depthTestEnable</c>. The 2D pipelines carry a depth-stencil state too — a pass with a depth
/// attachment requires one (and one without ignores it) — with the test switched off, so painter's order goes on deciding what
/// covers what among them, and a 2D draw after a mesh paints over it as it would over anything.</para>
/// </remarks>
public sealed unsafe class VkMeshPipeline : IDisposable
{
    /// <summary>What a pipeline does with what is there already.</summary>
    public enum MeshPass
    {
        /// <summary>It hides what is behind it.</summary>
        Solid,

        /// <summary>It leaves the depth of the mesh's nearest surface and no colour: the first half of a see-through mesh.</summary>
        Nearest,

        /// <summary>It blends what lies at that depth over what is there and leaves no depth: the other half.</summary>
        Over,

        /// <summary>Both halves in one, for a see-through mesh that cannot lie over itself.</summary>
        Once,

        /// <summary>It adds to what is there where a mesh has been drawn, at that mesh's own depth, and leaves none.</summary>
        Added,
    }

    /// <summary>
    /// Push-constant floats: <c>mat4 mvp</c> (16), and 16 numbers most of which are packed, as <c>mesh.frag</c> has them: four for the
    /// material, four for where it is seen from, one for the kind of draw, and seven for the lamps. 128 bytes, which every device offers and
    /// no more.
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
    private VkPipeline _nearest, _over, _once, _mirroring;
    private readonly VkPipeline[] _colored = new VkPipeline[4];
    private readonly VkPipeline[] _textured = new VkPipeline[4];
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

    /// <summary>The lit mesh's pipeline for <paramref name="pass"/>: <see cref="Pipeline"/>, or one half of a see-through mesh. In <see cref="Layout"/>.</summary>
    public VkPipeline Of(MeshPass pass)
    {
        if (pass == MeshPass.Solid) return Pipeline;
        ref var made = ref pass == MeshPass.Nearest ? ref _nearest : ref pass == MeshPass.Over ? ref _over : ref _once;
        return made != VkPipeline.Null ? made : made = CreatePlain(_deviceApi, _cache, _renderPass, _samples, Layout, pass);
    }

    /// <summary>A solid whose corners each have a material of their own (<see cref="ColoredMeshVertex"/>). In <see cref="Layout"/>.</summary>
    public VkPipeline ByCorner => Colored(MeshPass.Solid);

    /// <summary>A mesh whose corners each have a material of their own (<see cref="ColoredMeshVertex"/>), a solid or one half of a see-through
    /// one. In <see cref="Layout"/>.</summary>
    public VkPipeline Colored(MeshPass pass)
    {
        ref var made = ref _colored[(int)pass];
        if (made != VkPipeline.Null) return made;
        VkVertexInputBindingDescription binding = new(ColoredMeshVertex.Stride);
        var attributes = stackalloc VkVertexInputAttributeDescription[5];
        attributes[0] = new(0, VkFormat.R32G32B32Sfloat, 0);                   // position
        attributes[1] = new(1, VkFormat.R16G16B16A16Snorm, 3 * sizeof(float)); // normal
        attributes[2] = new(2, VkFormat.R8G8B8A8Unorm, 5 * sizeof(float));     // diffuse colour and opacity
        attributes[3] = new(3, VkFormat.R8G8B8A8Unorm, 6 * sizeof(float));     // ambient colour
        attributes[4] = new(4, VkFormat.R8G8B8A8Unorm, 7 * sizeof(float));     // highlight and its power
        return made = CreatePipeline(_deviceApi, _cache, _renderPass, _samples, Layout, "meshcolor.vert", "meshcolor.frag",
            &binding, attributes, 5, pass);
    }

    /// <summary>
    /// The lit mesh with a picture on it, eight floats a vertex: position, normal and the picture's coordinate. In
    /// <see cref="TexturedLayout"/>, which takes the picture's set; <paramref name="setLayout"/> is what such a set is laid out by
    /// (<see cref="VulkanDevice.DescriptorSetLayout"/>).
    /// </summary>
    public VkPipeline Textured(VkDescriptorSetLayout setLayout, MeshPass pass)
    {
        ref var made = ref _textured[(int)pass];
        if (made != VkPipeline.Null) return made;
        WithPicture(setLayout);
        VkVertexInputBindingDescription binding = new(TexturedVertexStride);
        var attributes = stackalloc VkVertexInputAttributeDescription[3];
        attributes[0] = new(0, VkFormat.R32G32B32Sfloat, 0);                 // position
        attributes[1] = new(1, VkFormat.R32G32B32Sfloat, 3 * sizeof(float)); // normal
        attributes[2] = new(2, VkFormat.R32G32Sfloat, 6 * sizeof(float));    // the picture's coordinate
        return made = CreatePipeline(_deviceApi, _cache, _renderPass, _samples, _texturedLayout, "meshtex.vert", "meshtex.frag",
            &binding, attributes, 3, pass);
    }

    /// <summary>
    /// What a mesh mirrors of the picture of its surroundings, added to the mesh where it has been drawn: its corners as <see cref="Pipeline"/>
    /// has them. In <see cref="TexturedLayout"/>, with the picture's set, as <see cref="Textured"/>.
    /// </summary>
    public VkPipeline Mirroring(VkDescriptorSetLayout setLayout)
        => _mirroring != VkPipeline.Null ? _mirroring
            : _mirroring = CreatePlain(_deviceApi, _cache, _renderPass, _samples, WithPicture(setLayout), MeshPass.Added, "meshmirror.frag");

    private VkPipelineLayout WithPicture(VkDescriptorSetLayout setLayout)
        => _texturedLayout != VkPipelineLayout.Null ? _texturedLayout : _texturedLayout = CreateLayout(_deviceApi, setLayout);

    /// <summary>The layout <see cref="Textured"/> and <see cref="Mirroring"/> are drawn with; null until one of them has been asked for.</summary>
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
        return new VkMeshPipeline(deviceApi, CreatePlain(deviceApi, cache, renderPass, msaaSamples, layout, MeshPass.Solid), layout,
            renderPass, msaaSamples, cache);
    }

    private static VkPipeline CreatePlain(VkDeviceApi deviceApi, VkPipelineCache cache, VkRenderPass renderPass,
        VkSampleCountFlags msaaSamples, VkPipelineLayout layout, MeshPass pass, string fragmentShader = "mesh.frag")
    {
        VkVertexInputBindingDescription binding = new(VertexStride);
        var attributes = stackalloc VkVertexInputAttributeDescription[2];
        attributes[0] = new(0, VkFormat.R32G32B32Sfloat, 0);                 // position
        attributes[1] = new(1, VkFormat.R32G32B32Sfloat, 3 * sizeof(float)); // normal
        return CreatePipeline(deviceApi, cache, renderPass, msaaSamples, layout, "mesh.vert", fragmentShader, &binding, attributes, 2, pass);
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
        MeshPass pass)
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
            // frame never test against each other. The second half of a see-through mesh meets the depth its first has left, and
            // so passes where that of another mesh in the same plane is, as one that is drawn in one pass has to. What is added to a mesh is
            // so where that mesh is seen and nowhere else, which its very depth tells: not in its holes, nor on what lies before it.
            VkPipelineDepthStencilStateCreateInfo depthStencil = new()
            {
                depthTestEnable = true,
                depthWriteEnable = pass is not (MeshPass.Over or MeshPass.Added),
                depthCompareOp = pass switch
                {
                    MeshPass.Over or MeshPass.Once => VkCompareOp.LessOrEqual,
                    MeshPass.Added => VkCompareOp.Equal,
                    _ => VkCompareOp.Less
                },
                depthBoundsTestEnable = false,
                stencilTestEnable = false
            };

            // Blending OFF for a solid, unlike every other pipeline here. Depth decides visibility, and alpha
            // blending depth-tested geometry is order-dependent again — the exact property this
            // pipeline exists to escape. See-through meshes are drawn after the solid ones, sorted back to front
            // by the caller (VkRenderer.DrawMesh), and the alpha that ends in the target is the coverage of both,
            // so a surface over a solid page leaves the page solid. Their colour comes multiplied by their opacity
            // already, but for what they mirror, which it does not take down.
            var blendAttachments = stackalloc VkPipelineColorBlendAttachmentState[1];
            blendAttachments[0] = new VkPipelineColorBlendAttachmentState
            {
                colorWriteMask = pass == MeshPass.Nearest ? VkColorComponentFlags.None : VkColorComponentFlags.All,
                blendEnable = pass is MeshPass.Over or MeshPass.Once or MeshPass.Added,
                srcColorBlendFactor = VkBlendFactor.One,
                // What is added has an alpha of 0, and so leaves that of the target as well.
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
        foreach (var made in (ReadOnlySpan<VkPipeline>)[_nearest, _over, _once, _mirroring, .. _colored, .. _textured])
            if (made != VkPipeline.Null) _deviceApi.vkDestroyPipeline(made);
        if (_texturedLayout != VkPipelineLayout.Null) _deviceApi.vkDestroyPipelineLayout(_texturedLayout);
        _deviceApi.vkDestroyPipelineLayout(Layout);
    }
}
