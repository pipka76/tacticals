// The fog of war's shades, for the ground (fog_of_war.gdshader) and the minimap (minimap_fog.gdshader),
// in the low-poly look of everything else: FogOfWar's grid is read only at the corners of a coarse
// lattice of triangles and cut off sharply in between, so every edge is a straight line across a
// triangle and every area one flat shade.

// Cells of the grid along one side of a triangle.
const float FACET = 2.0;

// Averaged over the cells round a corner, so the lines run at any angle instead of along the grid.
vec2 fog_corner(sampler2D grid, vec2 corner, vec2 cells) {
	vec2 uv = corner * FACET / cells;
	vec2 o = vec2(0.75) / cells;
	return 0.25 * (texture(grid, uv + o).rg + texture(grid, uv - o).rg
			+ texture(grid, uv + vec2(o.x, -o.y)).rg + texture(grid, uv + vec2(-o.x, o.y)).rg);
}

// How strongly to dim at uv (0..1 over the map): 0 where the ground is watched, known where it is only
// known, unknown elsewhere.
float fog_shade(sampler2D grid, vec2 uv, float known, float unknown) {
	vec2 cells = vec2(textureSize(grid, 0));
	vec2 at = clamp(uv, 0.0, 1.0) * cells / FACET;
	vec2 base = floor(at);
	vec2 f = at - base;
	vec2 a = fog_corner(grid, base, cells);
	vec2 d = fog_corner(grid, base + vec2(1.0), cells);
	vec2 v;
	if (f.x > f.y) {
		vec2 b = fog_corner(grid, base + vec2(1.0, 0.0), cells);
		v = a + (b - a) * f.x + (d - b) * f.y;
	} else {
		vec2 c = fog_corner(grid, base + vec2(0.0, 1.0), cells);
		v = a + (d - c) * f.x + (c - a) * f.y;
	}
	// Sharp, a pixel of smoothing aside.
	vec2 w = clamp(fwidth(v), vec2(0.0001), vec2(0.25));
	vec2 on = smoothstep(vec2(0.5) - w, vec2(0.5) + w, v);
	return mix(mix(unknown, known, on.g), 0.0, on.r);
}
