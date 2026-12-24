#version 450
// The law of Blinn and Phong for each pixel (MeshLight, MeshMaterial). meshtex.frag and meshcolor.frag light by the same.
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
layout(location = 0) in vec3 vNormal;
layout(location = 1) in vec3 vPosition;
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
    vec3 toLamp = unfold(pc.toLamp);
    vec3 n = litSide(normalize(vNormal), toLamp);
    vec3 rgb = vec3(uvec3(pc.ambient, pc.ambient >> 10, pc.ambient >> 20) & 1023u) / 1023.0;
    float lit = dot(n, toLamp);
    if (lit > 0.0) {
        rgb += pc.diffuse.rgb * lit;
        if (pc.specular.a > 0.0) rgb += pc.specular.rgb * pow(max(dot(n, unfold(pc.halfway)), 0.0), pc.specular.a);
    }
    // A see-through mesh is blended with its colour as it is here, so what it mirrors is there in full.
    vec3 mirrored = vec3(uvec3(pc.kind >> 2, pc.kind >> 12, pc.kind >> 22) & 1023u) / 1023.0;
    float share = (pc.kind & 2u) != 0u ? pc.diffuse.a : 1.0;
    FragColor = vec4(min(min(rgb, vec3(1.0)) * share + mirrored, vec3(1.0)), pc.diffuse.a);
}
