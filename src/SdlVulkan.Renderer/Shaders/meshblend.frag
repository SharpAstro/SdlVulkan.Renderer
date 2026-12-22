#version 450
layout(push_constant) uniform PC {
    mat4 mvp;
    vec4 color;
    vec4 lightDir;
    vec4 specular;  // x = how far the highlight goes from the surface's colour to white, a = its exponent
} pc;
layout(location = 0) in vec3 vNormal;
layout(location = 1) in vec4 vColor;
layout(location = 0) out vec4 FragColor;
void main() {
    // No direction: a surface that is not lit, such as a helper drawn into the model, and has the colour it was given.
    if (dot(vNormal, vNormal) < 1e-6) {
        FragColor = vColor;
        return;
    }
    // mesh.frag's shade, so a surface looks the same in both but for what shows through it. The highlight is a share of
    // the way to white rather than a colour, which one draw over many colours could not state.
    vec3 n = normalize(vNormal);
    float lambert = abs(dot(n, normalize(pc.lightDir.xyz)));
    vec3 rgb = vColor.rgb * (0.25 + 0.75 * lambert);
    if (pc.specular.a > 0.0)
        rgb += (vec3(1.0) - vColor.rgb) * pc.specular.x * pow(lambert, pc.specular.a);
    FragColor = vec4(min(rgb, vec3(1.0)), vColor.a);
}
