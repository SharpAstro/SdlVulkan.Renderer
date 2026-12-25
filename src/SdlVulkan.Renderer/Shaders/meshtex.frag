#version 450
layout(push_constant) uniform PC {
    mat4 mvp;
    uint diffuse;   // what the surface gives back of a lamp by the angle to it: ten bits each of red, green and blue from the lowest; the bits after
                    // those: `eye` is a place, and not a direction; and every normal is on the side that is seen already
    uint specular;  // what it gives back of it as a highlight, in ten bits each as well; the bit after those: in a perspective, seen from `eye`
    uint power;     // two halves: the surface's opacity, and the power the highlight falls off by; 0 or less draws none
    uint ambient;   // what it has whichever way it faces, ten bits each
    vec3 eye;       // in the mesh's own space: where its highlights are seen from, or the direction TO the viewer, of length 1
    uint toViewer;  // that direction, for a place the one from what is in the middle of the view: where the lamp that goes with the viewer is
    uint kind;      // 1 = the first lamp lights both sides alike, 2 = drawn see-through; and from the third bit, ten each, what it mirrors
    uint atViewer;  // the colour of a lamp that goes with the viewer, ten bits each; 0 for none
    uvec2 lamps[3]; // the others: the direction to one in the mesh's own space, and its colour, 0 for none; the bit after that: another one of the
                    // same colour is opposite to it. A direction is folded to an octahedron
} pc;
layout(set = 0, binding = 0) uniform sampler2D uTexture;
layout(location = 0) in vec3 vNormal;
layout(location = 1) in vec3 vPosition;
layout(location = 2) in vec2 vTexCoord;
layout(location = 0) out vec4 FragColor;

vec3 unfold(uint folded) {
    vec2 e = unpackSnorm2x16(folded);
    vec3 v = vec3(e, 1.0 - abs(e.x) - abs(e.y));
    v.xy += max(-v.z, 0.0) * mix(vec2(1.0), vec2(-1.0), greaterThanEqual(e, vec2(0.0)));
    return normalize(v);
}

vec3 three(uint tens) { return vec3(uvec3(tens, tens >> 10, tens >> 20) & 1023u) / 1023.0; }

// The normal on the side that is lit: that which is seen, or for a lamp that lights both sides the one it is on. Tessellated CAD models
// disagree about winding, and about which way normals point, from one part to the next, so neither is asked; culling is off for the same
// reason. Seen at a small angle a normal between those of its corners may point away though its triangle does not, so there it is taken to
// the side of the triangle, whose own direction comes from where its pixels are.
vec3 litSide(vec3 n) {
    vec3 across = cross(dFdx(vPosition), dFdy(vPosition));
    if ((pc.diffuse >> 31) != 0u) return n;
    if ((pc.kind & 1u) != 0u) return dot(n, unfold(pc.lamps[0].x)) < 0.0 ? -n : n;
    vec3 toEye = (pc.specular >> 30) != 0u ? pc.eye - vPosition : unfold(pc.toViewer);
    float facing = dot(n, toEye);
    if (abs(facing) < 0.3 * length(toEye) && dot(across, across) > 0.0) facing = dot(n, across) * dot(across, toEye);
    return facing < 0.0 ? -n : n;
}

// mesh.frag's light.
void lightOf(uint folded, uint colour, vec3 n, vec3 toEye, float power, inout vec3 lit, inout vec3 glint) {
    if (colour == 0u) return;
    vec3 toLamp = unfold(folded);
    float cosine = dot(n, toLamp);
    if ((colour >> 30) != 0u && cosine < 0.0) { toLamp = -toLamp; cosine = -cosine; }
    if (cosine <= 0.0) return;
    lit += three(colour) * cosine;
    vec3 halfway = toLamp + toEye;
    if (power > 0.0) glint += three(colour) * pow(max(dot(n, halfway), 0.0) / max(length(halfway), 1e-6), power);
}

void lightOn(vec3 n, float power, out vec3 lit, out vec3 glint) {
    lit = vec3(0.0);
    glint = vec3(0.0);
    // A highlight is where the eye sees it from here, so it wanders over a flat surface.
    vec3 toEye = (pc.diffuse >> 30 & 1u) != 0u ? normalize(pc.eye - vPosition) : pc.eye;
    for (int i = 0; i < 3; i++) lightOf(pc.lamps[i].x, pc.lamps[i].y, n, toEye, power, lit, glint);
    lightOf(pc.toViewer, pc.atViewer, n, toEye, power, lit, glint);
}

void main() {
    // Drawn as a solid a texel is there or not, and one that is there hides all that is behind it: what is cut out so leaves the target as
    // solid as it was. Drawn see-through it hides its share, and only one that is as good as clear is left out. The picture alone says
    // which is which: the material's opacity is for see-through draws, and at 0 what the surface mirrors is still there.
    vec4 texel = texture(uTexture, vTexCoord);
    vec2 power = unpackHalf2x16(pc.power);
    float opacity = texel.a * power.x;
    bool isSeeThrough = (pc.kind & 2u) != 0u;
    vec3 n = litSide(normalize(vNormal));
    if (texel.a < (isSeeThrough ? 0.004 : 0.5)) discard;

    // The picture is what the surface is made of, so it takes the ambient and the diffuse light; the highlight lies on top of it, in the
    // lamps' colours.
    vec3 lit, glint;
    lightOn(n, power.y, lit, glint);
    vec3 rgb = min(min(three(pc.ambient) + three(pc.diffuse) * lit, vec3(1.0)) * texel.rgb + three(pc.specular) * glint, vec3(1.0));
    // A see-through mesh is blended with its colour as it is here, so what it mirrors is there in full, as far as the picture is.
    vec3 mirrored = three(pc.kind >> 2);
    FragColor = isSeeThrough ? vec4(min(rgb * opacity + mirrored * texel.a, vec3(1.0)), opacity) : vec4(min(rgb + mirrored, vec3(1.0)), 1.0);
}
