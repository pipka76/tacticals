// Holes cut into the level's ground (and the grass on it) where something is sunk into it - a
// trench - so the terrain mesh itself never has to change. Set by GroundHoles.cs: each hole is a
// box standing upright, turned about Y; a fragment inside one is thrown away.

const int MAX_GROUND_HOLES = 32;

uniform int hole_count = 0;
// Middle of the hole's opening (world xyz) and its turn about Y (radians).
uniform vec4 hole_at[MAX_GROUND_HOLES];
// Half its size along its own X and Z, how far below and above the middle it cuts.
uniform vec4 hole_size[MAX_GROUND_HOLES];

bool in_ground_hole(vec3 world) {
	for (int i = 0; i < hole_count; i++) {
		vec3 d = world - hole_at[i].xyz;
		vec4 size = hole_size[i];
		if (d.y < -size.z || d.y > size.w)
			continue;
		float c = cos(hole_at[i].w);
		float s = sin(hole_at[i].w);
		vec2 local = vec2(c * d.x - s * d.z, s * d.x + c * d.z);
		if (abs(local.x) <= size.x && abs(local.y) <= size.y)
			return true;
	}
	return false;
}
