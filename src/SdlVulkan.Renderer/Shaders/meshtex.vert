#version 450
// A lit mesh with a picture on it (VkRenderer.DrawTexturedMesh): mesh.vert with a texture coordinate beside the normal.
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec2 aTexCoord;
layout(push_constant) uniform PC {
    mat4 mvp;
    vec4 color;
    vec4 lightDir;
    vec4 specular;
} pc;
layout(location = 0) out vec3 vNormal;
layout(location = 1) out vec2 vTexCoord;
void main() {
    vNormal = aNormal;
    vTexCoord = aTexCoord;
    gl_Position = pc.mvp * vec4(aPos, 1.0);
}
