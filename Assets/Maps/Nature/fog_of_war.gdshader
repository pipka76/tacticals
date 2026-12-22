// The fog of war over the battlefield (FogOfWar.cs): one quad over the whole screen that finds from
// the depth buffer which spot of the map each pixel shows, and dims it where nobody of ours looks.
// Drawn before everything else transparent, so icons, markers and explosions stay bright.
shader_type spatial;
render_mode unshaded, cull_disabled, depth_test_disabled, depth_draw_never, shadows_disabled, fog_disabled;

#include "res://Assets/Maps/Nature/fog_shades.gdshaderinc"

uniform sampler2D depth_texture : hint_depth_texture, filter_nearest, repeat_disable;
// Red: 1 where the ground is watched; green: 1 where it is known. Spans the map, world XZ 0..map_size.
uniform sampler2D seen : filter_linear, repeat_disable;
uniform vec2 map_size = vec2(1500.0);
uniform vec4 fog_color : source_color = vec4(0.05, 0.07, 0.11, 1.0);
// How much of fog_color covers ground that is only known, and ground nobody watches.
uniform float known_dim = 0.16;
uniform float unknown_dim = 0.38;

void vertex() {
	POSITION = vec4(VERTEX.xy, 1.0, 1.0);
}

void fragment() {
	float depth = texture(depth_texture, SCREEN_UV).r;
	// Reversed Z: 0 is infinitely far, the sky.
	if (depth <= 0.0)
		discard;
	vec4 view = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, depth, 1.0);
	vec3 world = (INV_VIEW_MATRIX * vec4(view.xyz / view.w, 1.0)).xyz;
	ALBEDO = fog_color.rgb;
	ALPHA = fog_shade(seen, world.xz / map_size, known_dim, unknown_dim);
}
