// Height bands of the level's ground, the same as the minimap's (Minimap.cs): the map's height
// range split into Minimap.Bands equal bands, each with its colour from Minimap.BandColors.
// Set by Plains from the map (Minimap.HeightRange, Minimap.BandTexture).

uniform sampler2D band_colors : source_color, filter_nearest;
uniform float band_count = 7.0;
uniform float height_min = 0.0;
uniform float height_range = 1.0;

vec3 band_color(float world_height) {
	float t = clamp((world_height - height_min) / max(height_range, 0.001), 0.0, 1.0);
	int band = min(int(t * band_count), int(band_count) - 1);
	return texelFetch(band_colors, ivec2(band, 0), 0).rgb;
}

float luminance(vec3 c) {
	return dot(c, vec3(0.2126, 0.7152, 0.0722));
}

// The band's hue at the brightness of base: the lowest band comes out as bright as base was,
// the higher ones as much brighter / paler as on the minimap.
vec3 band_tint(float world_height, vec3 base) {
	vec3 lowest = texelFetch(band_colors, ivec2(0, 0), 0).rgb;
	return band_color(world_height) * luminance(base) / max(luminance(lowest), 0.0001);
}
