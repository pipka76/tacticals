// Open water: rolling waves, scrolling ripples, colour by depth, foam where it is shallow.
// Made for a mesh laid out in world space (OceanBorder): wave and ripple patterns are taken
// from world XZ, so separate pieces of water line up.
shader_type spatial;
render_mode blend_mix, depth_draw_always, cull_back, specular_schlick_ggx;

uniform vec4 shallow_color : source_color = vec4(0.10, 0.48, 0.52, 1.0);
uniform vec4 deep_color : source_color = vec4(0.02, 0.10, 0.22, 1.0);
uniform vec4 foam_color : source_color = vec4(0.92, 0.96, 0.97, 1.0);
/// Metres of water until it reads as fully deep (and fully opaque).
uniform float depth_fade = 8.0;
/// How see-through the water is right at the shore.
uniform float shallow_alpha : hint_range(0.0, 1.0) = 0.45;
/// Water shallower than this, in metres, foams.
uniform float foam_depth = 0.7;

// Waves: direction xy, amplitude (m), wavelength (m). Speed follows from the wavelength.
uniform vec4 wave_a = vec4(1.0, 0.35, 0.22, 90.0);
uniform vec4 wave_b = vec4(-0.45, 1.0, 0.14, 47.0);
uniform vec4 wave_c = vec4(0.7, -0.75, 0.07, 23.0);
uniform float wave_speed = 0.6;

// Small ripples: two normal maps scrolling against each other.
uniform sampler2D normal_a : hint_normal, filter_linear_mipmap, repeat_enable;
uniform sampler2D normal_b : hint_normal, filter_linear_mipmap, repeat_enable;
/// Normal map repeats per metre.
uniform float ripple_tiling = 0.025;
uniform vec2 ripple_flow_a = vec2(0.012, 0.007);
uniform vec2 ripple_flow_b = vec2(-0.008, 0.011);
uniform float ripple_strength = 0.6;

uniform sampler2D depth_tex : hint_depth_texture, filter_nearest;

varying vec3 world_pos;

// Height of one wave at p and its slope (dh/dx, dh/dz).
vec3 wave(vec4 w, vec2 p) {
	vec2 d = normalize(w.xy);
	float k = TAU / w.w;
	float c = sqrt(9.81 / k);
	float f = k * (dot(d, p) - c * TIME * wave_speed);
	return vec3(w.z * sin(f), d * (w.z * k * cos(f)));
}

void vertex() {
	vec3 wp = (MODEL_MATRIX * vec4(VERTEX, 1.0)).xyz;
	vec3 h = wave(wave_a, wp.xz) + wave(wave_b, wp.xz) + wave(wave_c, wp.xz);
	VERTEX.y += h.x;
	NORMAL = normalize(vec3(-h.y, 1.0, -h.z));
	world_pos = wp + vec3(0.0, h.x, 0.0);
}

void fragment() {
	// Ripples.
	vec2 uv = world_pos.xz * ripple_tiling;
	vec3 n1 = texture(normal_a, uv + TIME * ripple_flow_a).rgb;
	vec3 n2 = texture(normal_b, uv * 1.7 + TIME * ripple_flow_b).rgb;
	NORMAL_MAP = mix(n1, n2, 0.5);
	NORMAL_MAP_DEPTH = ripple_strength;

	// Vertical depth of water down to whatever is drawn behind it (reverse-Z, Godot 4.3+).
	float depth = textureLod(depth_tex, SCREEN_UV, 0.0).r;
	vec4 view = INV_PROJECTION_MATRIX * vec4(SCREEN_UV * 2.0 - 1.0, depth, 1.0);
	view.xyz /= view.w;
	vec3 behind = (INV_VIEW_MATRIX * vec4(view.xyz, 1.0)).xyz;
	vec3 here = (INV_VIEW_MATRIX * vec4(VERTEX, 1.0)).xyz;
	float water_depth = max(here.y - behind.y, 0.0);

	float t = clamp(water_depth / depth_fade, 0.0, 1.0);
	vec3 col = mix(shallow_color.rgb, deep_color.rgb, t);

	float foam = 1.0 - smoothstep(0.0, foam_depth, water_depth);
	foam *= 0.65 + 0.35 * sin(TIME * 1.3 + (world_pos.x + world_pos.z) * 0.21);

	float fresnel = pow(1.0 - clamp(dot(NORMAL, VIEW), 0.0, 1.0), 4.0);

	ALBEDO = mix(col, foam_color.rgb, foam);
	ALPHA = clamp(mix(shallow_alpha, 1.0, t) + foam + fresnel * 0.5, 0.0, 1.0);
	ROUGHNESS = mix(0.04, 0.7, foam);
	METALLIC = 0.0;
	SPECULAR = 0.6;
}
