#version 450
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
layout(set = 0, binding = 0) uniform sampler2D uTexture;
layout(location = 0) in vec3 vNormal;
layout(location = 1) in vec3 vPosition;
layout(location = 2) in vec2 vTexCoord;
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
    // Drawn as a solid a texel is there or not, and one that is there hides all that is behind it: what is cut out so leaves the target as
    // solid as it was. Drawn see-through it hides its share, and only one that is as good as clear is left out. The picture alone says
    // which is which: the material's opacity is for see-through draws, and at 0 what the surface mirrors is still there.
    vec4 texel = texture(uTexture, vTexCoord);
    float opacity = texel.a * pc.diffuse.a;
    bool isSeeThrough = (pc.kind & 2u) != 0u;
    vec3 toLamp = unfold(pc.toLamp);
    vec3 n = litSide(normalize(vNormal), toLamp);
    if (texel.a < (isSeeThrough ? 0.004 : 0.5)) discard;

    // mesh.frag's light. The picture is what the surface is made of, so it takes the ambient and the diffuse light; the highlight lies on
    // top of it, in the lamp's colour.
    vec3 rgb = vec3(uvec3(pc.ambient, pc.ambient >> 10, pc.ambient >> 20) & 1023u) / 1023.0;
    vec3 highlight = vec3(0.0);
    float lit = dot(n, toLamp);
    if (lit > 0.0) {
        rgb += pc.diffuse.rgb * lit;
        if (pc.specular.a > 0.0) highlight = pc.specular.rgb * pow(max(dot(n, unfold(pc.halfway)), 0.0), pc.specular.a);
    }
    rgb = min(min(rgb, vec3(1.0)) * texel.rgb + highlight, vec3(1.0));
    // A see-through mesh is blended with its colour as it is here, so what it mirrors is there in full, as far as the picture is.
    vec3 mirrored = vec3(uvec3(pc.kind >> 2, pc.kind >> 12, pc.kind >> 22) & 1023u) / 1023.0;
    FragColor = isSeeThrough ? vec4(min(rgb * opacity + mirrored * texel.a, vec3(1.0)), opacity) : vec4(min(rgb + mirrored, vec3(1.0)), 1.0);
}
