// The level's ground (Plains): coloured by height in the minimap's terraced bands.
shader_type spatial;

#include "res://Assets/Maps/Nature/terrain_bands.gdshaderinc"
#include "res://Assets/Maps/Nature/ground_holes.gdshaderinc"

// Brightness reference: the lowest band is drawn as bright as this.
uniform vec4 ground_color : source_color = vec4(0.0, 0.392, 0.0, 1.0);

varying vec3 world_pos;

void vertex() {
	world_pos = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
}

void fragment() {
	if (in_ground_hole(world_pos))
		discard;
	ALBEDO = band_tint(world_pos.y, ground_color.rgb);
	ROUGHNESS = 1.0;
}
