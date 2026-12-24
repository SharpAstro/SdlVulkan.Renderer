#version 450
// Mesh triangles whose corners each have a material of their own: those that let what is behind them through (VkRenderer.DrawBlendedMesh),
// because blending needs the triangles of every surface in ONE order, back to front, and a draw per material could not interleave them;
// and solid ones whose colour runs from corner to corner (VkRenderer.DrawColoredMesh).
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec4 aNormal;   // xyz; w = the corner's share of the depth bias
layout(location = 2) in vec4 aDiffuse;  // rgb, and the opacity
layout(location = 3) in vec4 aAmbient;
layout(location = 4) in vec4 aSpecular; // rgb, and the power it falls off by in halves
layout(push_constant) uniform PC {
    mat4 mvp;
    vec4 bias;      // x = the depth bias, y = the most of it any corner gets
    vec4 unused;    // the corners have what the other mesh shaders read here, and the ambient light
    vec4 eye;       // in the mesh's own space: where it is seen from (w = 1), or the direction TO the viewer (w = 0)
    uint ambient;   // not read
    uint toLamp;    // the direction to the lamp in the mesh's own space, and
    uint halfway;   // the one between the lamp and the viewer, each folded to an octahedron
    uint kind;      // 1 = the lamp lights both sides alike, 2 = drawn see-through
} pc;
layout(location = 0) out vec3 vNormal;
layout(location = 1) out vec3 vPosition;
layout(location = 2) out vec4 vDiffuse;
layout(location = 3) out vec3 vAmbient;
layout(location = 4) out vec4 vSpecular;
void main() {
    vNormal = aNormal.xyz;
    vPosition = aPos;
    vDiffuse = aDiffuse;
    vAmbient = aAmbient.rgb;
    vSpecular = vec4(aSpecular.rgb, aSpecular.a * 127.5);
    gl_Position = pc.mvp * vec4(aPos, 1.0);
    gl_Position.z -= min(aNormal.w * pc.bias.x, pc.bias.y) * gl_Position.w;
}
