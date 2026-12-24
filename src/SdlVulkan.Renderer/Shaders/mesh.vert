#version 450
// Depth-tested lit mesh, drawn inline in the same render pass as everything else (VkMeshPipeline,
// VkRenderer.DrawMesh). Unlike every other pipeline here the position is 3D and the pass's depth
// attachment decides visibility, so nothing about draw order matters among the mesh's triangles.
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aNormal;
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
// A see-through mesh is drawn twice, and the second time meets the depth of the first.
invariant gl_Position;
void main() {
    // The normal is passed through in model space and lit in model space, which is correct while the
    // model matrix has no non-uniform scale. A normal matrix belongs here the day one does.
    vNormal = aNormal;
    vPosition = aPos;
    gl_Position = pc.mvp * vec4(aPos, 1.0);
}
