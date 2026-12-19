// The level's ground (Plains): coloured by height in the minimap's terraced bands.
shader_type spatial;

#include "res://Assets/Maps/Nature/terrain_bands.gdshaderinc"

// Brightness reference: the lowest band is drawn as bright as this.
uniform vec4 ground_color : source_color = vec4(0.0, 0.392, 0.0, 1.0);

varying float world_height;

void vertex() {
	world_height = (MODEL_MATRIX * vec4(VERTEX, 1.0)).y;
}

void fragment() {
	ALBEDO = band_tint(world_height, ground_color.rgb);
	ROUGHNESS = 1.0;
}
