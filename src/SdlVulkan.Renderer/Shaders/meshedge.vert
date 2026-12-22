#version 450
// A mesh's edges as lines of a width in pixels (VkRenderer.DrawMeshEdges), depth-tested among its surfaces.
// ONE INSTANCE per edge: its two ends and the normals of the two faces that meet in it. The normals are what make an
// outline: an edge is on it while one of its faces looks at the viewer and the other away, which changes with every
// turn of the model, and is decided here so that nothing has to be written for it.
layout(location = 0) in vec3 aFrom;
layout(location = 1) in vec3 aTo;
layout(location = 2) in vec4 aFaces;    // two unit vectors folded to an octahedron: xy one face's, zw the other's
layout(push_constant) uniform PC {
    mat4 mvp;
    vec4 color;
    vec4 eye;       // in the mesh's own space: where it is seen from (w = 1), or the direction TO the viewer (w = 0)
    vec4 line;      // xy = half the width in normalised device units; z = how much nearer than it lies; w = 1: outline only
} pc;

const vec2 kCorners[6] = vec2[6](
    vec2(-1.0, 0.0), vec2(1.0, 0.0), vec2(1.0, 1.0),
    vec2(-1.0, 0.0), vec2(1.0, 1.0), vec2(-1.0, 1.0)
);

vec3 unfold(vec2 e) {
    vec3 v = vec3(e, 1.0 - abs(e.x) - abs(e.y));
    if (v.z < 0.0)
        v.xy = (1.0 - abs(v.yx)) * vec2(v.x >= 0.0 ? 1.0 : -1.0, v.y >= 0.0 ? 1.0 : -1.0);
    return v;
}

void main() {
    // Not drawn: every corner in one place, before the near end.
    gl_Position = vec4(0.0, 0.0, -1.0, 1.0);

    if (pc.line.w > 0.5) {
        vec3 view = pc.eye.xyz - aFrom * pc.eye.w;
        if (dot(unfold(aFaces.xy), view) * dot(unfold(aFaces.zw), view) > 0.0) return;
    }

    vec4 a = pc.mvp * vec4(aFrom, 1.0);
    vec4 b = pc.mvp * vec4(aTo, 1.0);
    // Cut at the near end first. The clipping would do it too, but not for the half width past an end: that far to the side of a
    // point behind the viewer is another line in depth.
    if (a.z < 0.0 && b.z >= 0.0) a = mix(a, b, a.z / (a.z - b.z));
    else if (b.z < 0.0 && a.z >= 0.0) b = mix(b, a, b.z / (b.z - a.z));

    // Which way the line runs on the screen, in units of half its width: it is as wide on a surface that is not square.
    // Multiplied out and not divided: a line wholly before the near end is not drawn, but may have an end level with the viewer.
    vec2 along = (b.xy * a.w - a.xy * b.w) / pc.line.xy;
    float len = length(along);
    along = len > 0.0 ? along / len : vec2(1.0, 0.0);
    vec2 across = vec2(-along.y, along.x);

    vec2 corner = kCorners[gl_VertexIndex];
    vec4 at = corner.y < 0.5 ? a : b;
    // Half a width past each end: lines that meet in a corner close it, and an edge seen end on is a dot.
    vec2 off = across * corner.x + along * (corner.y * 2.0 - 1.0);
    at.xy += off * pc.line.xy * at.w;
    at.z -= pc.line.z * at.w;
    gl_Position = at;
}
