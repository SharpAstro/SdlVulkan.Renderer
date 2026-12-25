#version 450
// What a mesh mirrors of a picture of its surroundings, added to the mesh where it has been drawn (VkRenderer.DrawMirrored).
layout(push_constant) uniform PC {
    mat4 mvp;
    uint diffuse;   // how much of the picture is mirrored, ten bits each of red, green and blue from the lowest; the bit after those: `eye` is a
                    // place, and not a direction
    uint specular;  // This and what follows are for the other mesh shaders, but for
    uint power;
    uint ambient;
    vec3 eye;       // where the mesh is seen from, as its highlights are, or the direction to there, of length 1. In the mesh's own space.
} pc;
layout(location = 0) in vec3 vNormal;
layout(location = 1) in vec3 vPosition;
layout(set = 0, binding = 0) uniform sampler2D uSurroundings;
layout(location = 0) out vec4 FragColor;

void main() {
    // The same for either side of the normal, so it does not matter which of them is seen.
    vec3 toEye = (pc.diffuse >> 30 & 1u) != 0u ? normalize(pc.eye - vPosition) : pc.eye;
    vec3 mirrored = reflect(-toEye, normalize(vNormal));
    // The angle round the axis jumps by a whole turn in one direction, where one pixel is at its end and the next at its beginning. They are
    // neighbours all the same: taken for a whole picture apart they would have its smallest version, and there would be a line. So where it jumps
    // it is counted from another place, for the jump to be on the other side. All four pixels that the card compares have to do the same. One of
    // them may see it only in the two that it is not compared with, so it asks those as well.
    float turn = atan(-mirrored.x, -mirrored.y) / 6.28318530718;
    float jumps = step(0.5, fwidthFine(turn));
    jumps += fwidthFine(jumps);
    float across = jumps > 0.5 ? fract(turn) : turn;
    vec3 strength = vec3(uvec3(pc.diffuse, pc.diffuse >> 10, pc.diffuse >> 20) & 1023u) / 1023.0;
    FragColor = vec4(texture(uSurroundings, vec2(across, 0.5 - 0.5 * mirrored.z)).rgb * strength, 0.0);
}
