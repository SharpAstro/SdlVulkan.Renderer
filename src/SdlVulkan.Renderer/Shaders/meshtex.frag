#version 450
layout(push_constant) uniform PC {
    mat4 mvp;
    vec4 color;     // multiplies the picture: white shows it in its own colours
    vec4 lightDir;
    vec4 specular;  // rgb = highlight colour, a = Blinn-Phong exponent; a <= 0 draws no highlight
} pc;
layout(set = 0, binding = 0) uniform sampler2D uTexture;
layout(location = 0) in vec3 vNormal;
layout(location = 1) in vec2 vTexCoord;
layout(location = 0) out vec4 FragColor;
void main() {
    // mesh.frag, with the picture for the colour. A texel that is see-through is too: drawn blended, back to front, that
    // is glass; drawn as a solid it is a hole, so nothing nearly empty is drawn at all.
    vec4 base = texture(uTexture, vTexCoord) * pc.color;
    if (base.a < 0.004) discard;
    vec3 n = normalize(vNormal);
    float lambert = abs(dot(n, normalize(pc.lightDir.xyz)));
    vec3 rgb = base.rgb * (0.25 + 0.75 * lambert);
    if (pc.specular.a > 0.0)
        rgb += pc.specular.rgb * pow(lambert, pc.specular.a);
    FragColor = vec4(min(rgb, vec3(1.0)), base.a);
}
