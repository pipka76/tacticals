using System.Collections.Generic;
using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// The look of a blast, in the low-poly style of the models: a light flash, a fireball of faceted
/// balls, sparks, flying debris, a ring of dust along the ground, a smoke column, and a scorch mark
/// that fades away. Client/offline only - the headless server never builds it. All meshes and
/// materials are shared, made on the first blast; only the nodes are new each time.
/// </summary>
public static class ExplosionEffect
{
	/// <summary>Blast radius the effect is sized for; bigger and smaller blasts scale it.</summary>
	private const float REFERENCE_RADIUS = 7f;
	private const float MIN_SCALE = 0.3f;
	private const float MAX_SCALE = 1.6f;
	/// <summary>How long the particle nodes live; longer than the longest particle (smoke).</summary>
	private const float EFFECT_SECONDS = 7f;

	private const float FLASH_ENERGY = 10f;
	private const float FLASH_SECONDS = 0.35f;

	/// <summary>A blast further than this above the ground leaves no scorch and raises no dust.</summary>
	private const float GROUND_REACH = 3f;
	private const float SCORCH_SECONDS = 25f;
	private const float SCORCH_FADE_SECONDS = 5f;
	private const int MAX_SCORCHES = 40;

	private static readonly Queue<Decal> _scorches = new();

	private static bool _built;
	private static Mesh _ball = null!, _chunk = null!;
	private static Material _fireMaterial = null!, _shadedMaterial = null!;
	private static ParticleProcessMaterial _fireball = null!, _sparks = null!, _debris = null!, _dust = null!, _smoke = null!;
	private static ParticleProcessMaterial _wreckFlames = null!, _wreckSmoke = null!;
	private static Texture2D _scorchTexture = null!;

	/// <summary>
	/// Draws one blast out of sight at <paramref name="hidden"/> (under the ground, but inside the
	/// view), so its shaders are compiled before the first real one instead of stalling that frame.
	/// Shrunk to nothing as well: the point is only behind whatever the camera ray hit first, which
	/// may be a tree or a building with open ground behind it.
	/// </summary>
	private const float PREWARM_SCALE = 0.001f;

	public static void Prewarm(Node3D parent, Vector3 hidden)
	{
		Build();
		var root = new Node3D { Name = "ExplosionPrewarm" };
		parent.AddChild(root);
		root.GlobalPosition = hidden;
		root.Scale = Vector3.One * PREWARM_SCALE;
		AddAllParticles(root);
		AddWreckEmitters(root);
		var decal = new Decal { Size = Vector3.One, TextureAlbedo = _scorchTexture };
		root.AddChild(decal);
		parent.GetTree().CreateTimer(1.0).Timeout += root.QueueFree;
	}

	public static void Spawn(Node3D parent, Vector3 center, float radius)
	{
		Build();
		float scale = Mathf.Clamp(radius / REFERENCE_RADIUS, MIN_SCALE, MAX_SCALE);
		float? ground = GroundBelow(parent, center);

		var root = new Node3D { Name = "Explosion" };
		parent.AddChild(root);
		root.GlobalPosition = center;
		root.Scale = Vector3.One * scale;

		var dust = AddAllParticles(root, ground != null);
		// Along the ground, even when the blast went off a little above it.
		if (dust != null)
			dust.Position = Vector3.Up * ((ground!.Value - center.Y) / scale + 0.3f);
		parent.GetTree().CreateTimer(EFFECT_SECONDS).Timeout += root.QueueFree;

		AddFlash(parent, center, radius);
		if (ground != null)
			AddScorch(parent, new Vector3(center.X, ground.Value, center.Z), radius);
	}

	/// <summary>Every particle part of a blast; returns the dust ring, if asked for.</summary>
	private static GpuParticles3D? AddAllParticles(Node3D root, bool dust = true)
	{
		AddParticles(root, _fireball, _ball, _fireMaterial, 18, 0.7f, 1f);
		AddParticles(root, _sparks, _ball, _fireMaterial, 30, 0.7f, 1f);
		AddParticles(root, _debris, _chunk, _shadedMaterial, 18, 1.8f, 1f);
		AddParticles(root, _smoke, _ball, _shadedMaterial, 18, 5.5f, 0.8f);
		return dust ? AddParticles(root, _dust, _ball, _shadedMaterial, 20, 1.8f, 1f) : null;
	}

	private static GpuParticles3D AddParticles(Node3D root, ParticleProcessMaterial process, Mesh mesh, Material material,
		int amount, float lifetime, float explosiveness)
	{
		var particles = new GpuParticles3D
		{
			Amount = amount,
			Lifetime = lifetime,
			OneShot = true,
			Explosiveness = explosiveness,
			Randomness = 0.3f,
			// Local, so the root's scale sizes the whole blast: particles, speeds and spread.
			LocalCoords = true,
			ProcessMaterial = process,
			DrawPass1 = mesh,
			MaterialOverride = material,
			VisibilityAabb = new Aabb(new Vector3(-25, -6, -25), new Vector3(50, 56, 50)),
		};
		root.AddChild(particles);
		particles.Emitting = true;
		return particles;
	}

	private static void AddFlash(Node3D parent, Vector3 center, float radius)
	{
		var light = new OmniLight3D
		{
			LightColor = new Color(1f, 0.7f, 0.35f),
			LightEnergy = FLASH_ENERGY,
			OmniRange = radius * 3f,
			ShadowEnabled = false,
		};
		parent.AddChild(light);
		light.GlobalPosition = center + Vector3.Up;
		var tween = light.CreateTween();
		tween.TweenProperty(light, "light_energy", 0f, FLASH_SECONDS).SetEase(Tween.EaseType.Out).SetTrans(Tween.TransitionType.Quad);
		tween.TweenCallback(Callable.From(light.QueueFree));
	}

	private static void AddScorch(Node3D parent, Vector3 at, float radius)
	{
		while (_scorches.Count >= MAX_SCORCHES)
		{
			var old = _scorches.Dequeue();
			if (GodotObject.IsInstanceValid(old))
				old.QueueFree();
		}

		float size = radius * 1.2f;
		var decal = new Decal
		{
			Size = new Vector3(size, 4f, size),
			TextureAlbedo = _scorchTexture,
			// Fades out on steep faces, so walls and the sides of what stands in it barely get any.
			NormalFade = 0.5f,
		};
		parent.AddChild(decal);
		decal.GlobalPosition = at;
		decal.Rotation = new Vector3(0, GD.Randf() * Mathf.Tau, 0);
		_scorches.Enqueue(decal);

		var tween = decal.CreateTween();
		tween.TweenInterval(SCORCH_SECONDS);
		tween.TweenProperty(decal, "modulate:a", 0f, SCORCH_FADE_SECONDS);
		tween.TweenCallback(Callable.From(decal.QueueFree));
	}

	private static float? GroundBelow(Node3D parent, Vector3 center)
	{
		var query = PhysicsRayQueryParameters3D.Create(center + Vector3.Up, center + Vector3.Down * GROUND_REACH, 1);
		var hit = parent.GetWorld3D().DirectSpaceState.IntersectRay(query);
		return hit.Count > 0 ? ((Vector3)hit["position"]).Y : null;
	}

	// ---- Shared resources ----

	private static void Build()
	{
		if (_built) return;
		_built = true;

		_ball = Faceted(new SphereMesh { Radius = 1f, Height = 2f, RadialSegments = 7, Rings = 4 });
		_chunk = Faceted(new BoxMesh());

		// Glows in its own colour but still shows its facets, so the fireball keeps its shape.
		_fireMaterial = new ShaderMaterial
		{
			Shader = new Shader
			{
				Code = @"
shader_type spatial;
render_mode cull_back, specular_disabled;
void fragment() {
	vec3 c = pow(COLOR.rgb, vec3(2.2));
	ALBEDO = c * 0.5;
	EMISSION = c * 0.9;
	ROUGHNESS = 1.0;
}"
			}
		};
		_shadedMaterial = new StandardMaterial3D
		{
			VertexColorUseAsAlbedo = true,
			VertexColorIsSrgb = true,
			Roughness = 1f,
		};

		_fireball = new ParticleProcessMaterial
		{
			EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Sphere,
			EmissionSphereRadius = 1.5f,
			Spread = 180f,
			InitialVelocityMin = 5f,
			InitialVelocityMax = 10f,
			Gravity = new Vector3(0, 2f, 0),
			DampingMin = 8f,
			DampingMax = 11f,
			ScaleMin = 2.6f,
			ScaleMax = 4f,
			ScaleCurve = Curve((0f, 0.4f), (0.12f, 1f), (1f, 0f)),
			ColorRamp = Ramp(
				(0f, new Color(1f, 0.95f, 0.6f)),
				(0.3f, new Color(1f, 0.55f, 0.1f)),
				(0.75f, new Color(0.55f, 0.13f, 0.05f)),
				(1f, new Color(0.15f, 0.1f, 0.08f))),
		};

		_sparks = new ParticleProcessMaterial
		{
			Spread = 180f,
			InitialVelocityMin = 12f,
			InitialVelocityMax = 24f,
			Gravity = new Vector3(0, -9.8f, 0),
			ScaleMin = 0.06f,
			ScaleMax = 0.12f,
			ScaleCurve = Curve((0f, 1f), (0.7f, 1f), (1f, 0f)),
			ColorRamp = Ramp((0f, new Color(1f, 0.95f, 0.6f)), (1f, new Color(1f, 0.45f, 0.1f))),
		};

		_debris = new ParticleProcessMaterial
		{
			Direction = Vector3.Up,
			Spread = 50f,
			InitialVelocityMin = 10f,
			InitialVelocityMax = 20f,
			Gravity = new Vector3(0, -14f, 0),
			AngularVelocityMin = -360f,
			AngularVelocityMax = 360f,
			AngleMin = 0f,
			AngleMax = 360f,
			ScaleMin = 0.2f,
			ScaleMax = 0.45f,
			ScaleCurve = Curve((0f, 1f), (0.8f, 1f), (1f, 0f)),
			ColorRamp = Ramp((0f, new Color(0.3f, 0.24f, 0.18f)), (1f, new Color(0.22f, 0.2f, 0.18f))),
		};
		_debris.SetParticleFlag(ParticleProcessMaterial.ParticleFlags.RotateY, true);

		_dust = new ParticleProcessMaterial
		{
			Direction = Vector3.Right,
			Spread = 180f,
			Flatness = 1f,
			// Rolls out about as far as the blast reaches (v² / 2·damping ≈ 7 m).
			InitialVelocityMin = 9f,
			InitialVelocityMax = 11f,
			Gravity = new Vector3(0, 0.3f, 0),
			DampingMin = 6f,
			DampingMax = 6f,
			ScaleMin = 1.2f,
			ScaleMax = 2f,
			ScaleCurve = Curve((0f, 0.3f), (0.25f, 1f), (1f, 0f)),
			ColorRamp = Ramp((0f, new Color(0.5f, 0.44f, 0.34f)), (1f, new Color(0.58f, 0.54f, 0.46f))),
		};

		_smoke = new ParticleProcessMaterial
		{
			EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Sphere,
			EmissionSphereRadius = 2.5f,
			Direction = Vector3.Up,
			Spread = 30f,
			// Climbs some 20 m before it is gone.
			InitialVelocityMin = 2.5f,
			InitialVelocityMax = 4f,
			Gravity = new Vector3(0, 0.5f, 0),
			DampingMin = 0.3f,
			DampingMax = 0.3f,
			ScaleMin = 2f,
			ScaleMax = 3.4f,
			ScaleCurve = Curve((0f, 0.2f), (0.25f, 1f), (0.7f, 0.9f), (1f, 0f)),
			ColorRamp = Ramp(
				(0f, new Color(0.2f, 0.18f, 0.17f)),
				(0.4f, new Color(0.35f, 0.34f, 0.33f)),
				(1f, new Color(0.6f, 0.6f, 0.6f))),
		};

		// A wreck's fire: small flames licking up off the hull...
		_wreckFlames = new ParticleProcessMaterial
		{
			EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Sphere,
			EmissionSphereRadius = 0.8f,
			Direction = Vector3.Up,
			Spread = 15f,
			InitialVelocityMin = 1.5f,
			InitialVelocityMax = 3f,
			Gravity = new Vector3(0, 2f, 0),
			ScaleMin = 0.5f,
			ScaleMax = 0.9f,
			ScaleCurve = Curve((0f, 0.6f), (0.2f, 1f), (1f, 0f)),
			ColorRamp = Ramp(
				(0f, new Color(1f, 0.85f, 0.4f)),
				(0.5f, new Color(1f, 0.45f, 0.08f)),
				(1f, new Color(0.5f, 0.12f, 0.05f))),
		};

		// ...and the black column they feed, leaning off with the wind as it climbs.
		_wreckSmoke = new ParticleProcessMaterial
		{
			EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Sphere,
			EmissionSphereRadius = 0.8f,
			Direction = Vector3.Up,
			Spread = 10f,
			InitialVelocityMin = 3f,
			InitialVelocityMax = 4.5f,
			Gravity = new Vector3(0.6f, 0.4f, 0.25f),
			DampingMin = 0.2f,
			DampingMax = 0.2f,
			ScaleMin = 1f,
			ScaleMax = 1.6f,
			ScaleCurve = Curve((0f, 0.4f), (0.3f, 1.4f), (0.8f, 2f), (1f, 0f)),
			ColorRamp = Ramp(
				(0f, new Color(0.12f, 0.11f, 0.1f)),
				(0.5f, new Color(0.25f, 0.24f, 0.23f)),
				(1f, new Color(0.45f, 0.45f, 0.45f))),
		};

		_scorchTexture = ScorchTexture();
	}

	/// <summary>A wreck's fire and smoke, looping: for <see cref="WreckFire"/>.</summary>
	internal static (GpuParticles3D flames, GpuParticles3D smoke) AddWreckEmitters(Node3D parent)
	{
		Build();
		var flames = Looping(parent, _wreckFlames, _ball, _fireMaterial, 14, 0.9f);
		var smoke = Looping(parent, _wreckSmoke, _ball, _shadedMaterial, 24, 7f);
		return (flames, smoke);
	}

	private static GpuParticles3D Looping(Node3D parent, ParticleProcessMaterial process, Mesh mesh, Material material, int amount, float lifetime)
	{
		var particles = new GpuParticles3D
		{
			Amount = amount,
			Lifetime = lifetime,
			Randomness = 0.3f,
			// World space: the column stays where it rose while a falling wreck drops away from it.
			LocalCoords = false,
			ProcessMaterial = process,
			DrawPass1 = mesh,
			MaterialOverride = material,
			VisibilityAabb = new Aabb(new Vector3(-30, -10, -30), new Vector3(60, 60, 60)),
		};
		parent.AddChild(particles);
		particles.Emitting = true;
		return particles;
	}

	/// <summary>The same mesh with every face flat-shaded, like the low-poly models.</summary>
	internal static Mesh Faceted(PrimitiveMesh mesh)
	{
		var arrays = mesh.GetMeshArrays();
		var vertices = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
		var indices = arrays[(int)Mesh.ArrayType.Index].AsInt32Array();

		var st = new SurfaceTool();
		st.Begin(Mesh.PrimitiveType.Triangles);
		for (int i = 0; i + 2 < indices.Length; i += 3)
		{
			var a = vertices[indices[i]];
			var b = vertices[indices[i + 1]];
			var c = vertices[indices[i + 2]];
			var normal = (c - a).Cross(b - a);
			if (normal.LengthSquared() < 1e-10f) continue;   // the sphere's poles have empty triangles
			st.SetNormal(normal.Normalized());
			st.AddVertex(a);
			st.AddVertex(b);
			st.AddVertex(c);
		}
		return st.Commit();
	}

	internal static CurveTexture Curve(params (float x, float y)[] points)
	{
		var curve = new Curve();
		foreach (var (x, y) in points)
			curve.AddPoint(new Vector2(x, y));
		return new CurveTexture { Curve = curve };
	}

	internal static GradientTexture1D Ramp(params (float offset, Color color)[] stops)
	{
		var gradient = new Gradient
		{
			Offsets = System.Array.ConvertAll(stops, s => s.offset),
			Colors = System.Array.ConvertAll(stops, s => s.color),
		};
		return new GradientTexture1D { Gradient = gradient };
	}

	/// <summary>A dark blot with a ragged edge, soft at the rim; each decal turns it at random.</summary>
	private static Texture2D ScorchTexture()
	{
		const int size = 128;
		var image = Image.CreateEmpty(size, size, false, Image.Format.Rgba8);
		var rng = new RandomNumberGenerator { Seed = 7 };
		float p1 = rng.Randf() * Mathf.Tau, p2 = rng.Randf() * Mathf.Tau, p3 = rng.Randf() * Mathf.Tau;
		for (int y = 0; y < size; y++)
		for (int x = 0; x < size; x++)
		{
			var v = new Vector2(x + 0.5f, y + 0.5f) / size * 2f - Vector2.One;
			float d = v.Length();
			float angle = Mathf.Atan2(v.Y, v.X);
			float edge = 0.78f + 0.08f * Mathf.Sin(3f * angle + p1) + 0.06f * Mathf.Sin(7f * angle + p2) + 0.03f * Mathf.Sin(13f * angle + p3);
			float alpha = 1f - Mathf.SmoothStep(edge * 0.45f, edge, d);
			float shade = Mathf.Lerp(0.04f, 0.12f, Mathf.Clamp(d / edge, 0f, 1f));
			image.SetPixel(x, y, new Color(shade, shade * 0.92f, shade * 0.85f, alpha * 0.9f));
		}
		return ImageTexture.CreateFromImage(image);
	}
}
