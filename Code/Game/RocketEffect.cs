using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// The look of a rocket: its model (Assets/Game/Rocket.glb, nose up its Y axis, middle on the node),
/// and while its motor burns a flame and a trail of smoke puffs - the warning a heli's pilot gets.
/// The smoke hangs in the air behind it and stays there when the rocket is gone.
/// Client/offline only, like ExplosionEffect; meshes and materials are shared.
/// </summary>
public static class RocketEffect
{
	private const string SCENE = "res://Assets/Game/Rocket.glb";
	/// <summary>The model stands on its base, 0.59 m tall.</summary>
	private const float HALF_LENGTH = 0.29f;
	private const string TUBE_SCENE = "res://Assets/Game/RocketTube-col.glb";
	/// <summary>From the tube's grip to its front end, m.</summary>
	private const float TUBE_FRONT = 0.21f;
	/// <summary>How far the middle of the bore is from the model's origin, which is down at the grip, m.</summary>
	private const float TUBE_BORE = 0.17f;
	private static readonly NodePath LOADED = "Rocket";
	private const string TRAIL = "Trail";
	private const string FLAME = "Flame";
	private const float PUFF_SECONDS = 1.8f;

	private static Mesh _mesh = null!;
	private static Transform3D _meshTransform;
	private static Mesh _tubeMesh = null!;
	private static Transform3D _tubeTransform;
	private static Mesh _puff = null!;
	private static Material _puffMaterial = null!, _flameMaterial = null!;
	private static ParticleProcessMaterial _trail = null!;

	/// <summary>Just the model. The file also holds a skeleton left over from its export, so only the mesh is taken.</summary>
	public static Node3D CreateModel()
	{
		_mesh ??= LoadMesh(SCENE, out _meshTransform);
		var root = new Node3D();
		root.AddChild(new MeshInstance3D { Mesh = _mesh, Transform = _meshTransform.Translated(Vector3.Down * HALF_LENGTH) });
		return root;
	}

	/// <summary>
	/// The tube it is fired from (Assets/Game/RocketTube-col.glb): front along its Y axis, grip towards -X, the
	/// node in the middle of the bore above the grip. A rocket sits in its front end (SetLoaded).
	/// </summary>
	public static Node3D CreateTube()
	{
		_tubeMesh ??= LoadMesh(TUBE_SCENE, out _tubeTransform);
		var root = new Node3D();
		root.AddChild(new MeshInstance3D { Mesh = _tubeMesh, Transform = _tubeTransform.Translated(Vector3.Left * TUBE_BORE) });
		var rocket = CreateModel();
		rocket.Name = "Rocket";
		rocket.Position = Vector3.Up * (TUBE_FRONT + HALF_LENGTH - 0.03f);
		root.AddChild(rocket);
		return root;
	}

	/// <summary>Whether the rocket is still in <paramref name="tube"/> (CreateTube).</summary>
	public static void SetLoaded(Node3D tube, bool loaded) => tube.GetNode<Node3D>(LOADED).Visible = loaded;

	/// <summary>The first mesh of a model and where it stands in it; none of its colliders.</summary>
	private static Mesh LoadMesh(string path, out Transform3D transform)
	{
		transform = Transform3D.Identity;
		Mesh mesh = null!;
		var scene = GD.Load<PackedScene>(path).Instantiate();
		foreach (var node in scene.FindChildren("*", nameof(MeshInstance3D), true, false))
		{
			var source = (MeshInstance3D)node;
			mesh = source.Mesh;
			transform = source.Transform;
			break;
		}
		scene.Free();
		return mesh;
	}

	/// <summary>The model with its motor burning.</summary>
	public static Node3D CreateFlying()
	{
		Build();
		var root = CreateModel();
		root.AddChild(new MeshInstance3D
		{
			Name = FLAME,
			Mesh = _puff,
			MaterialOverride = _flameMaterial,
			Position = Vector3.Down * (HALF_LENGTH + 0.12f),
			Scale = new Vector3(0.09f, 0.25f, 0.09f),
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
		});
		root.AddChild(CreateTrail());
		return root;
	}

	/// <summary>The motor is out: no more flame or smoke.</summary>
	public static void BurnOut(Node3D rocket)
	{
		if (rocket.GetNodeOrNull<Node3D>(FLAME) is { Visible: true } flame)
			flame.Visible = false;
		if (rocket.GetNodeOrNull<GpuParticles3D>(TRAIL) is { Emitting: true } trail)
			trail.Emitting = false;
	}

	/// <summary>The rocket is about to be removed: its smoke stays under <paramref name="parent"/> until it has thinned out.</summary>
	public static void LeaveTrail(Node3D rocket, Node3D parent)
	{
		if (rocket.GetNodeOrNull<GpuParticles3D>(TRAIL) is not { } trail)
			return;
		trail.Emitting = false;
		trail.Reparent(parent);
		parent.GetTree().CreateTimer(PUFF_SECONDS + 0.5).Timeout += () =>
		{
			if (GodotObject.IsInstanceValid(trail))
				trail.QueueFree();
		};
	}

	/// <summary>Draws one out of sight, so its shaders are compiled before the first launch (see ExplosionEffect.Prewarm).</summary>
	public static void Prewarm(Node3D parent, Vector3 hidden)
	{
		var root = CreateFlying();
		parent.AddChild(root);
		root.GlobalPosition = hidden;
		root.Scale = Vector3.One * 0.001f;
		parent.GetTree().CreateTimer(1.0).Timeout += root.QueueFree;
	}

	private static GpuParticles3D CreateTrail() => new()
	{
		Name = TRAIL,
		Position = Vector3.Down * HALF_LENGTH,
		Amount = 260,
		Lifetime = PUFF_SECONDS,
		Randomness = 0.3f,
		// In the world: the puffs stay where the rocket left them.
		LocalCoords = false,
		ProcessMaterial = _trail,
		DrawPass1 = _puff,
		MaterialOverride = _puffMaterial,
		// As far as the rocket gets before the first puffs are gone.
		VisibilityAabb = new Aabb(Vector3.One * -110f, Vector3.One * 220f),
		CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
	};

	private static void Build()
	{
		if (_puff != null)
			return;
		_puff = ExplosionEffect.Faceted(new SphereMesh { Radius = 1f, Height = 2f, RadialSegments = 6, Rings = 3 });
		_puffMaterial = new StandardMaterial3D { VertexColorUseAsAlbedo = true, VertexColorIsSrgb = true, Roughness = 1f };
		_flameMaterial = new StandardMaterial3D
		{
			ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
			AlbedoColor = new Color(1f, 0.75f, 0.3f),
		};
		_trail = new ParticleProcessMaterial
		{
			// As long as the way it flies in a frame, so the puffs make one trail instead of beads.
			EmissionShape = ParticleProcessMaterial.EmissionShapeEnum.Box,
			EmissionBoxExtents = new Vector3(0.05f, 0.45f, 0.05f),
			Spread = 180f,
			InitialVelocityMin = 0.1f,
			InitialVelocityMax = 0.5f,
			Gravity = new Vector3(0, 0.3f, 0),
			ScaleMin = 0.16f,
			ScaleMax = 0.34f,
			ScaleCurve = ExplosionEffect.Curve((0f, 0.3f), (0.2f, 1f), (1f, 0f)),
			ColorRamp = ExplosionEffect.Ramp((0f, new Color(1f, 0.85f, 0.6f)), (0.08f, new Color(0.95f, 0.94f, 0.92f)), (1f, new Color(0.75f, 0.75f, 0.76f))),
		};
	}
}
