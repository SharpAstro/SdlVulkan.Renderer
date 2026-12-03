#version 450
// MTSDF text pipeline: samples a multi-channel signed distance field atlas
// (RGBA8; RGB = per-channel pseudo-distance, A = true distance). The edge is
// reconstructed from median(r,g,b), which keeps sharp corners crisp where a
// single-channel SDF would round them off. Its vertex stage is sdf.vert: the
// textured layout plus the glyph's cell in the atlas page.
//
// This is the SMALL-text shader, below 64 px/em. Text at and above that size goes through
// sdflarge.frag, one sample a pixel, on a pipeline of its own (VkSdfFontAtlas.SingleSampleMinPx):
// there the thinnest stroke spans about two pixels and one sample is as good as two.
//
// The sdfEdge push constant is ONE SCREEN PIXEL in distance-field units, computed per draw from
// the batch fontSize (VkSdfFontAtlas.FieldUnitsPerPixel); the band and the edge shift below are
// fractions of it. A caller that never sets it (0) falls back to fwidth of the field, which
// estimates the same thing.
//
// Why not fwidth normally: the reconstructed median(r,g,b) is piecewise-linear with derivative
// jumps along MSDF channel-switch boundaries (and along the generator's error-correction
// collapses). fwidth() spikes at those seams, ballooning the AA band exactly where the
// field value hovers near 0.5 -- which rendered as faint detached gray dashes hugging the
// shallow bottom curves of round glyphs (o/c/e/g/b, the "defective o" class). An analytic
// band is what the reference msdfgen shader uses (screenPxRange) and is immune to seams.
//
// The alpha channel (true distance) is available for outline / glow / weight
// effects; the base text pass reconstructs coverage from the RGB median only.
//
// TWO SAMPLES A PIXEL, not one at its centre. One sample measures how far the pixel CENTRE is
// from the nearest edge, which estimates coverage well at an edge and badly across a stroke
// thinner than a pixel: two neighbouring centres can both fall just outside it, and the stroke
// draws nearly white. At reading size (29 px/em) that helped erase the hairline top of a Times
// 'a' (the rest was the field itself; see the edge shift below). The two samples sit a quarter
// pixel either side of the centre on the diagonal, so a horizontal or vertical stroke is always
// straddled, each blended over a
// sqrt(2)-quarter-pixel band (half the pixel's area apiece). Modelled on an ideal stroke, the
// ink stays within 1-3% across sub-pixel phases, where one sample swings 30-50%; four samples on
// a rotated grid were no steadier and cost half as much again (a page of 212 dpi body text:
// 0.82 ms of GPU with one sample, 1.21 with two, 1.46 with four, on an Adreno X1-85). A stroke
// running exactly along the pairs' own diagonal sees them as one sample; italic stems lean the
// other way.
//
// EDGE SHIFTED OUT BY 0.025 px, which puts the ink on pdfium's (and so DB PDF's and every viewer
// built on it). Measured as whole-page ink at 150-300 dpi, it lands within 0.6% of pdfium on a
// Type 1 arXiv paper and on TrueType documents alike (one page -1.8%), where exact coverage, no
// shift, is 1-4% lighter and 0.05 px is already up to 4% heavier. pdfium's small text is a little
// heavier than its outlines: it renders through FreeType's LCD filter, averages the subpixels back
// to grey and applies a text-gamma table. Its snapping of glyph origins to whole pixels is not
// copied (it would make text step against scrolling geometry).
//
// The shift was 0.1 px, calibrated against an "11% lighter than pdfium" that was mostly not pdfium:
// SharpAstro.Fonts before 1.13 generated every CFF and Type 1 glyph with a counter (a, e, o) half a
// texel thin, having read its contour windings as TrueType's, and the paper the shift was measured
// on is set in Type 1. With correct fields 0.1 px drew 3-13% heavier than pdfium, and TrueType text,
// which never had the bug, 3-7% heavier. Weigh any change here against pdfium on both kinds of
// font, and check the atlas field before blaming the shader. It is a constant offset on the
// threshold, so it costs nothing.
//
// Every sample is clamped into the glyph's own cell (vCell), half a texel in, so bilinear
// filtering never reaches a texel outside it. Outside a cell is not "outside the glyph": the
// atlas uploads only the rectangle its new cells span, and never clears a page, so the space
// around a cell holds whatever the page held before -- uninitialised device memory on a new
// page, the glyphs a recycled page used to carry. On lavapipe, which reuses freed memory as it
// is, samples that left the cell picked up an earlier test's glyphs, and only in the order a CI
// run happened to take. Inside the cell the field is exact to its edge, where the spread padding
// has already fallen to "outside", so a clamped sample reads what an unclamped one should have.
//
// TEXT TOO SMALL TO POINT-SAMPLE IS BOX-FILTERED. Below about 4 px/em two points a pixel no longer
// measure a glyph. Each glyph's ink came to depend on where it landed (at 3 px/em from 0.45 to 1.5 times
// its area, at 2 px/em from 0.23 to 2.2), and below 1.5 px/em the glyphs went missing: at half a pixel a
// em half of them reach no pixel centre at all and the samples of the rest land mostly in the cell's
// padding, so a page of small text viewed whole drew nothing where pdfium draws grey (0.5 px/em: no
// ink; 1 px/em: a third of it). There a pixel's coverage is the glyph's ink averaged over the pixel
// instead (boxCoverage), read on a grid over the part of the pixel inside the cell, so it keeps the
// glyph's shape where a pixel is smaller than the cell and its total ink where the cell is smaller than
// a pixel. Between 4 and 3 px/em the two are blended, so nothing jumps while a zoom crosses them; from
// 4 px/em up nothing changes. Wherever it blends, the quad is widened
// (VkSdfFontAtlas.BoxFilterQuadPadPx), so a glyph smaller than a pixel still reaches the pixels it
// overlaps. The thresholds are in field units a pixel (px below; a field unit is 2 * SdfSpread = 8
// texels and the base tier holds 64 texels an em, so px = 8 / (px/em)) and are
// VkSdfFontAtlas.BoxFilterFromFieldUnits and BoxFilterOnlyFromFieldUnits.
layout(location = 0) in vec2 vTexCoord;
layout(location = 1) flat in vec4 vCell;
layout(push_constant) uniform PC { mat4 proj; vec4 color; float sdfEdge; } pc;
layout(set = 0, binding = 0) uniform sampler2D uTexture;
layout(location = 0) out vec4 FragColor;
float median(vec3 v) { return max(min(v.r, v.g), min(max(v.r, v.g), v.b)); }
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
    // One screen pixel in field units. The field goes flat 4 texels outside an edge (at 0), so the
    // band must not reach below it: past that point every sample reads the same 0, the band is cut
    // on one side, and a thin stroke's ink comes to depend on its sub-pixel phase again (at 7 px/em
    // a hyphen swung 0.83:1 before this cap). The cap binds only below about 8 px/em.
    float px = pc.sdfEdge > 0.0 ? pc.sdfEdge : fwidth(median(texture(uTexture, vTexCoord).rgb)) + 1e-4;
    // The cell, pulled in by half a texel so a bilinear tap at its edge reads only its own texels.
    vec2 halfTexel = 0.5 / vec2(textureSize(uTexture, 0));
    vec2 lo = vCell.xy + halfTexel;
    vec2 hi = vCell.zw - halfTexel;
    // How much of the coverage is the box filter: none from 4 px/em up, all from 3 px/em down.
    float box = smoothstep(2.0, 2.6667, px);
    float alpha = 0.0;
    if (box < 1.0) {
        float t = max(0.5 - 0.025 * px, 0.05);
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
    if (alpha < 0.005) discard;
    FragColor = vec4(pc.color.rgb, pc.color.a * alpha);
}
