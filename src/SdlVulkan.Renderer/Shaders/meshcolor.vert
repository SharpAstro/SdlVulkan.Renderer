#version 450
// A lit mesh whose corners each have a material of their own, which runs from one to the next (VkRenderer.DrawColoredMesh).
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec3 aDiffuse;
layout(location = 3) in vec3 aAmbient;
layout(location = 4) in vec4 aSpecular; // rgb, and the power it falls off by in halves
layout(push_constant) uniform PC {
    mat4 mvp;
    vec4 diffuse;   // not read, as the corners have what the other mesh shaders read here,
    vec4 specular;  // here
    vec4 eye;       // in the mesh's own space: where it is seen from (w = 1), or the direction TO the viewer (w = 0)
    uint ambient;   // and here
    uint toLamp;    // the direction to the lamp in the mesh's own space, and
    uint halfway;   // the one between the lamp and the viewer, each folded to an octahedron
    uint kind;      // 1 = the lamp lights both sides alike, 2 = drawn see-through; and from the third bit, ten each, what it mirrors
} pc;
layout(location = 0) out vec3 vNormal;
layout(location = 1) out vec3 vPosition;
layout(location = 2) out vec3 vDiffuse;
layout(location = 3) out vec3 vAmbient;
layout(location = 4) out vec4 vSpecular;
void main() {
    vNormal = aNormal;
    vPosition = aPos;
    vDiffuse = aDiffuse;
    vAmbient = aAmbient;
    vSpecular = vec4(aSpecular.rgb, aSpecular.a * 127.5);
    gl_Position = pc.mvp * vec4(aPos, 1.0);
}
