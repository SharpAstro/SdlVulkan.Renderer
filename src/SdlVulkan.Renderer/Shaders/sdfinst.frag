#version 450
// Persistent MTSDF text (sdfinst.vert): sdf.frag and sdflarge.frag in one shader, chosen per GLYPH by its
// size on screen, because one draw here holds glyphs of many sizes. The arithmetic of each branch is that
// shader's, verbatim; see them for why each number is what it is. The choice is the batch path's
// (VkSdfFontAtlas.IsSingleSample): one sample from 64 px a em, where the thinnest stroke spans about two
// pixels, two below it. vEdge is flat across a glyph's two triangles, so the branch is uniform within
// every 2x2 quad and the derivatives, taken before it anyway, stay defined.
// Below 4 px/em the small branch is blended into a box filter of the glyph's ink, as in sdf.frag, by
// the same function; sdfinst.vert widens such a glyph's quad.
layout(location = 0) in vec2 vTexCoord;
layout(location = 1) flat in vec4 vCell;
layout(location = 2) flat in vec2 vEdge;   // x: field units per screen pixel, y: em in screen pixels
layout(push_constant) uniform PC { mat4 proj; vec4 color; float scale; } pc;
layout(set = 0, binding = 0) uniform sampler2D uTexture;
layout(location = 0) out vec4 FragColor;
float median(vec3 v) { return max(min(v.r, v.g), min(max(v.r, v.g), v.b)); }
// sdf.frag's, verbatim.
// The glyph's ink averaged over this pixel. The pixel's footprint in texture space is taken as a box
// (the pixel itself for upright text, its bounding box when the text is turned) and cut to the cell;
// the field is read on a grid over what is left, about one read every 4 texels and from 2x2 to 6x6 reads,
// a read r texels inside the edge (r = (d - 0.5) * 8) covering its step's square by about 1/2 + r / step.
// That step is held under 7 texels in the slope because the field saturates 4 texels out, and a read
// deep inside must still count as whole. lo and hi are the cell pulled in by half a texel, as for every
// other read.
float boxCoverage(vec2 uv, vec2 dx, vec2 dy, vec4 cell, vec2 lo, vec2 hi) {
    vec2 halfFootprint = 0.5 * (abs(dx) + abs(dy));
    vec2 a = max(uv - halfFootprint, cell.xy);
    vec2 size = min(uv + halfFootprint, cell.zw) - a;
    if (size.x <= 0.0 || size.y <= 0.0) return 0.0;
    float share = (size.x * size.y) / (4.0 * halfFootprint.x * halfFootprint.y);
    vec2 sizeTexels = size * vec2(textureSize(uTexture, 0));
    ivec2 n = ivec2(clamp(ceil(sizeTexels / 4.0), vec2(2.0), vec2(6.0)));
    vec2 stepUv = size / vec2(n);
    vec2 stepTexels = sizeTexels / vec2(n);
    float slope = 8.0 / clamp(sqrt(stepTexels.x * stepTexels.y), 1.0, 7.0);
    float ink = 0.0;
    for (int j = 0; j < n.y; j++)
        for (int i = 0; i < n.x; i++)
            ink += clamp(0.5 + (median(texture(uTexture, clamp(a + (vec2(i, j) + 0.5) * stepUv, lo, hi)).rgb) - 0.5) * slope, 0.0, 1.0);
    return share * ink / float(n.x * n.y);
}
void main() {
    vec2 dx = dFdx(vTexCoord);
    vec2 dy = dFdy(vTexCoord);
    float px = vEdge.x;
    float t = max(0.5 - 0.025 * px, 0.05);
    vec2 halfTexel = 0.5 / vec2(textureSize(uTexture, 0));
    vec2 lo = vCell.xy + halfTexel;
    vec2 hi = vCell.zw - halfTexel;
    float alpha;
    if (vEdge.y >= 64.0)
    {
        // sdflarge.frag
        float dist = median(texture(uTexture, clamp(vTexCoord, lo, hi)).rgb);
        float w = min(0.5 * px, 0.45);
        alpha = smoothstep(t - w, t + w, dist);
    }
    else
    {
        // sdf.frag
        float box = smoothstep(2.0, 2.6667, px);
        alpha = 0.0;
        if (box < 1.0) {
            float ws = min(0.3536 * px, t - 0.01);
            alpha = 0.5 * (
                smoothstep(t - ws, t + ws, median(texture(uTexture, clamp(vTexCoord - 0.25 * (dx + dy), lo, hi)).rgb)) +
                smoothstep(t - ws, t + ws, median(texture(uTexture, clamp(vTexCoord + 0.25 * (dx + dy), lo, hi)).rgb)));
        }
        if (box > 0.0) {
            // The widened quad's pixels beyond the cell were never drawn by the two samples, and still
            // are not: clamped onto the cell's edge they would each read a little ink.
            vec2 inside = step(vCell.xy, vTexCoord) * step(vTexCoord, vCell.zw);
            alpha = mix(alpha * inside.x * inside.y, boxCoverage(vTexCoord, dx, dy, vCell, lo, hi), box);
        }
    }
    if (alpha < 0.005) discard;
    FragColor = vec4(pc.color.rgb, pc.color.a * alpha);
}
