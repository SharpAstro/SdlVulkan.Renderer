#version 450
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
layout(location = 0) in vec3 vNormal;
layout(location = 1) in vec3 vPosition;
layout(location = 2) in vec4 vDiffuse;
layout(location = 3) in vec3 vAmbient;
layout(location = 4) in vec4 vSpecular;
layout(location = 0) out vec4 FragColor;

vec3 unfold(uint folded) {
    vec2 e = unpackSnorm2x16(folded);
    vec3 v = vec3(e, 1.0 - abs(e.x) - abs(e.y));
    if (v.z < 0.0)
        v.xy = (1.0 - abs(v.yx)) * vec2(v.x >= 0.0 ? 1.0 : -1.0, v.y >= 0.0 ? 1.0 : -1.0);
    return normalize(v);
}

// The normal on the side that is lit: that which is seen, or for a lamp that lights both sides the one it is on. Tessellated CAD models
// disagree about winding, and about which way normals point, from one part to the next, so neither is asked; culling is off for the same
// reason. Seen at a small angle a normal between those of its corners may point away though its triangle does not, so there it is taken to
// the side of the triangle, whose own direction comes from where its pixels are.
vec3 litSide(vec3 n, vec3 toLamp) {
    vec3 across = cross(dFdx(vPosition), dFdy(vPosition));
    if ((pc.kind & 1u) != 0u) return dot(n, toLamp) < 0.0 ? -n : n;
    vec3 toEye = pc.eye.xyz - vPosition * pc.eye.w;
    float facing = dot(n, toEye);
    if (abs(facing) < 0.3 * length(toEye) && dot(across, across) > 0.0) facing = dot(n, across) * dot(across, toEye);
    return facing < 0.0 ? -n : n;
}

void main() {
    // No direction: a surface that is not lit, such as a helper drawn into the model, and has the colour it was given.
    bool isLit = dot(vNormal, vNormal) >= 1e-6;
    vec3 toLamp = unfold(pc.toLamp);
    vec3 n = litSide(isLit ? normalize(vNormal) : toLamp, toLamp);

    // mesh.frag's light, so a surface looks the same in both but for what shows through it.
    vec3 rgb = vAmbient;
    float lit = isLit ? dot(n, toLamp) : 1.0;
    if (lit > 0.0) {
        rgb += vDiffuse.rgb * lit;
        if (isLit && vSpecular.a > 0.0) rgb += vSpecular.rgb * pow(max(dot(n, unfold(pc.halfway)), 0.0), vSpecular.a);
    }
    FragColor = vec4(min(rgb, vec3(1.0)), (pc.kind & 2u) != 0u ? vDiffuse.a : 1.0);
}
