#version 450
// Mesh triangles that let what is behind them through (VkRenderer.DrawBlendedMesh). Each vertex has a colour and an
// opacity of its own, because blending needs the triangles of every surface in ONE order, back to front: a draw per
// colour could not interleave them.
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec4 aNormal;   // xyz; w = the corner's share of the depth bias
layout(location = 2) in vec4 aColor;
layout(push_constant) uniform PC {
    mat4 mvp;
    vec4 color;     // taken by the vertex's own; here so every mesh shader reads one block
    vec4 lightDir;  // xyz = direction TO the light, in the mesh's own space
    vec4 specular;  // x = how far the highlight goes from the surface's colour to white, a = its exponent; y = the depth bias,
                    // z = the most of it any corner gets
} pc;
layout(location = 0) out vec3 vNormal;
layout(location = 1) out vec4 vColor;
void main() {
    vNormal = aNormal.xyz;
    vColor = aColor * pc.color;
    gl_Position = pc.mvp * vec4(aPos, 1.0);
    gl_Position.z -= min(aNormal.w * pc.specular.y, pc.specular.z) * gl_Position.w;
}
