#version 450
// A glyph of the bitmap atlas (VkFontAtlas). An outline is drawn in the batch's ink and a colour glyph in its own colours, and which of the two it is comes with the
// draw: the font says so. It used to be guessed here from the texel, white being an outline's. Between two texels a sample mixes with the empty ones beside the glyph,
// so an outline's edge passed for a colour and stayed white, and what is white in a colour glyph took the ink.
layout(location = 0) in vec2 vTexCoord;
layout(push_constant) uniform PC { mat4 proj; vec4 color; float isColored; } pc;
layout(set = 0, binding = 0) uniform sampler2D uTexture;
layout(location = 0) out vec4 FragColor;
void main() {
    // The atlas is premultiplied, so that the empty texels beside a glyph take nothing from the colour of its edge.
    vec4 texel = texture(uTexture, vTexCoord);
    vec3 own = texel.rgb / max(texel.a, 1.0 / 255.0);
    FragColor = vec4(pc.isColored > 0.5 ? own : pc.color.rgb, pc.color.a * texel.a);
}
