// The fog of war on the minimap (MinimapView's Fog): the same shades as on the ground (FogOfWar).
shader_type canvas_item;

#include "res://Assets/Maps/Nature/fog_shades.gdshaderinc"

uniform vec4 fog_color : source_color = vec4(0.05, 0.07, 0.11, 1.0);
uniform float known_dim = 0.14;
uniform float unknown_dim = 0.34;

void fragment() {
	COLOR = vec4(fog_color.rgb, fog_shade(TEXTURE, UV, known_dim, unknown_dim));
}
