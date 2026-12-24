#version 450
// A lit mesh with a picture on it (VkRenderer.DrawTexturedMesh): mesh.vert with a texture coordinate beside the normal.
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec2 aTexCoord;
layout(push_constant) uniform PC {
    mat4 mvp;
    vec4 diffuse;   // rgb = what the surface adds by the angle to the lamp, a = its opacity
    vec4 specular;  // rgb = the highlight, a = the power it falls off by; a <= 0 draws none
    vec4 eye;       // in the mesh's own space: where it is seen from (w = 1), or the direction TO the viewer (w = 0)
    uint ambient;   // what it has whichever way it faces: ten bits each of red, green and blue from the lowest
    uint toLamp;    // the direction to the lamp in the mesh's own space, and
    uint halfway;   // the one between the lamp and the viewer, each folded to an octahedron
    uint kind;      // 1 = the lamp lights both sides alike, 2 = drawn see-through; and from the third bit, ten each, what it mirrors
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
