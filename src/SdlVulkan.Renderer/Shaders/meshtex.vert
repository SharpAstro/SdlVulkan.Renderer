#version 450
// A lit mesh with a picture on it (VkRenderer.DrawTexturedMesh): mesh.vert with a texture coordinate beside the normal.
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec2 aTexCoord;
layout(push_constant) uniform PC {
    mat4 mvp;       // What follows it is for meshtex.frag.
} pc;
layout(location = 0) out vec3 vNormal;
layout(location = 1) out vec3 vPosition;
layout(location = 2) out vec2 vTexCoord;
// A see-through mesh is drawn twice, and the second time meets the depth of the first.
invariant gl_Position;
void main() {
    vNormal = aNormal;
    vPosition = aPos;
    vTexCoord = aTexCoord;
    gl_Position = pc.mvp * vec4(aPos, 1.0);
}
