#version 450
// A lit mesh whose corners each have a material of their own, which runs from one to the next (VkRenderer.DrawColoredMesh).
layout(location = 0) in vec3 aPos;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec4 aDiffuse;  // rgb, and the opacity
layout(location = 3) in vec3 aAmbient;
layout(location = 4) in vec4 aSpecular; // rgb, and the power it falls off by in halves
layout(push_constant) uniform PC {
    mat4 mvp;       // What follows it is for meshcolor.frag.
} pc;
layout(location = 0) out vec3 vNormal;
layout(location = 1) out vec3 vPosition;
layout(location = 2) out vec4 vDiffuse;
layout(location = 3) out vec3 vAmbient;
layout(location = 4) out vec4 vSpecular;
// A see-through mesh is drawn twice, and the second time meets the depth of the first.
invariant gl_Position;
void main() {
    vNormal = aNormal;
    vPosition = aPos;
    vDiffuse = aDiffuse;
    vAmbient = aAmbient;
    vSpecular = vec4(aSpecular.rgb, aSpecular.a * 127.5);
    gl_Position = pc.mvp * vec4(aPos, 1.0);
}
