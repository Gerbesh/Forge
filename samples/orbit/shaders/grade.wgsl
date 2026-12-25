// Subtle falloff at the edges of the cabinet.
let d = uv - vec2f(0.5);
return rgb * (1.0 - 0.26 * dot(d,d));
