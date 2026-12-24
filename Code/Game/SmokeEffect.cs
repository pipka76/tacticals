using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// The look of a smoke cloud, in the low-poly style of the blasts: a few big faceted pale balls, solid
/// ones. They roll out of the canister low over the ground and billow up, turn slowly and lean
/// downwind; at the end the cloud loosens and the balls go one by one. As big as what SmokeScreens lets
/// nobody see through (RadiusAt) on the whole, though lumpy and never quite round. All of it follows from its age, so it can
/// start part-way. Frees itself. Client/offline only.
/// </summary>
public partial class SmokeEffect : MultiMeshInstance3D
{
	private const int BALLS = 18;
	/// <summary>The first few fill the middle, so no lopsided cloud has a hole to look through.</summary>
	private const int CORE = 4;
	/// <summary>Size of a ball, as a share of the cloud's radius.</summary>
	private const float BALL_MIN = 0.3f, BALL_MAX = 0.62f;
	/// <summary>How far out a ball sits, as a share of where a round cloud would have it: what makes the outline ragged.</summary>
	private const float REACH_MIN = 0.72f, REACH_MAX = 1.15f;
	/// <summary>The cloud is this much longer one way than round, narrower across, and lower.</summary>
	private const float LONG = 1.22f, NARROW = 0.88f, LOW = 0.85f;
	/// <summary>The last ball leaves the canister this long after the first, and each takes GROW_SECONDS to get where it stands.</summary>
	private const float POUR_SECONDS = 0.7f, GROW_SECONDS = 1.6f;
	/// <summary>At the end the balls go over this long, each taking VANISH_SECONDS.</summary>
	private const float BREAK_UP_SECONDS = 3f, VANISH_SECONDS = 1.4f;
	/// <summary>How much further out they drift meanwhile.</summary>
	private const float SPREAD = 0.2f;
	private const float CHURN_SPEED = 0.6f, CHURN = 0.04f;
	/// <summary>Turn of the whole cloud, radians per second.</summary>
	private const float SWIRL = 0.03f;
	/// <summary>Metres the cloud leans downwind, per metre of height.</summary>
	private const float LEAN = 0.12f;
	/// <summary>The canister lies this far under the middle of the cloud.</summary>
	private const float GROUND = -1.6f;

	private static Mesh _ball;
	private static Material _material;
	private static Vector3 _wind;

	private struct Ball
	{
		public Vector3 At;
		public float Size, Phase, Born, Leaves;
	}

	private readonly Ball[] _balls = new Ball[BALLS];
	private float _age;

	public static void Spawn(Node parent, Vector3 center, float age)
	{
		var smoke = new SmokeEffect { Name = "Smoke", _age = age };
		parent.AddChild(smoke, true);
		smoke.GlobalPosition = center;
	}

	/// <summary>Draws one out of sight for a moment, so the first real one doesn't stall on its shader (as ExplosionEffect.Prewarm).</summary>
	public static void Prewarm(Node parent, Vector3 hidden)
	{
		var smoke = new SmokeEffect { Name = "SmokePrewarm", _age = SmokeScreens.SECONDS - 0.5f };
		parent.AddChild(smoke);
		smoke.GlobalPosition = hidden;
	}

	public override void _Ready()
	{
		Build();
		Multimesh = new MultiMesh
		{
			TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
			UseColors = true,
			Mesh = _ball,
			InstanceCount = BALLS,
		};
		MaterialOverride = _material;
		CustomAabb = new Aabb(Vector3.One * -SmokeScreens.RADIUS * 1.5f, Vector3.One * SmokeScreens.RADIUS * 3f);

		var rng = new RandomNumberGenerator();
		rng.Randomize();
		float golden = Mathf.Pi * (3f - Mathf.Sqrt(5f));
		// No two alike: each is drawn out its own way.
		var stretch = new Basis(Vector3.Up, rng.Randf() * Mathf.Tau) * Basis.FromScale(new Vector3(LONG, LOW, NARROW));
		for (int i = 0; i < BALLS; i++)
		{
			bool core = i < CORE;
			// The rest unevenly over the cloud's skin, down to a little under the ground.
			float y = core ? rng.RandfRange(-0.2f, 0.3f) : 1f - 1.35f * (i - CORE + 0.5f) / (BALLS - CORE);
			float flat = Mathf.Sqrt(1f - y * y);
			float around = golden * i + rng.RandfRange(-0.4f, 0.4f);
			float size = core ? BALL_MAX : rng.RandfRange(BALL_MIN, BALL_MAX);
			float reach = core ? 0.35f : rng.RandfRange(REACH_MIN, REACH_MAX);
			_balls[i] = new Ball
			{
				At = stretch * new Vector3(Mathf.Cos(around) * flat, y, Mathf.Sin(around) * flat) * (1f - size * 0.8f) * reach,
				Size = size,
				Phase = rng.Randf() * Mathf.Tau,
				Born = rng.Randf() * POUR_SECONDS,
				Leaves = SmokeScreens.SECONDS - BREAK_UP_SECONDS + rng.Randf() * (BREAK_UP_SECONDS - VANISH_SECONDS),
			};
			// Lighter on top, where the sun comes through; greyer down by the ground.
			float shade = Mathf.Lerp(0.72f, 0.93f, Mathf.Clamp((y + 0.45f) / 1.3f, 0f, 1f)) + rng.RandfRange(-0.02f, 0.02f);
			Multimesh.SetInstanceColor(i, new Color(shade, shade, shade * 1.01f));
		}
		Pose();
	}

	public override void _Process(double delta)
	{
		_age += (float)delta;
		if (_age >= SmokeScreens.SECONDS)
		{
			QueueFree();
			return;
		}
		Pose();
	}

	private void Pose()
	{
		float loosened = Mathf.Clamp((_age - SmokeScreens.SECONDS + BREAK_UP_SECONDS) / BREAK_UP_SECONDS, 0f, 1f);
		var swirl = new Basis(Vector3.Up, _age * SWIRL);
		for (int i = 0; i < BALLS; i++)
		{
			var ball = _balls[i];
			float grown = 1f - Mathf.Pow(1f - Mathf.Clamp((_age - ball.Born) / GROW_SECONDS, 0f, 1f), 3f);
			float left = 1f - Mathf.SmoothStep(0f, 1f, Mathf.Clamp((_age - ball.Leaves) / VANISH_SECONDS, 0f, 1f));

			float t = _age * CHURN_SPEED + ball.Phase;
			var churn = new Vector3(Mathf.Sin(t), Mathf.Sin(t * 1.3f), Mathf.Cos(t * 0.9f)) * CHURN;
			var at = swirl * (ball.At + churn) * SmokeScreens.RADIUS * (1f + SPREAD * loosened);
			// Rolls out along the ground first, and rises after.
			at = new Vector3(at.X * grown, Mathf.Lerp(GROUND, at.Y, grown * grown), at.Z * grown);
			at += _wind * LEAN * Mathf.Max(0f, at.Y - GROUND);

			float size = Mathf.Max(0.001f, ball.Size * SmokeScreens.RADIUS * grown * left);
			var basis = Basis.FromEuler(new Vector3(t * 0.3f, t * 0.5f, 0f)).Scaled(Vector3.One * size);
			Multimesh.SetInstanceTransform(i, new Transform3D(basis, at));
		}
	}

	private static void Build()
	{
		if (_material != null)
			return;

		_ball = ExplosionEffect.Faceted(new SphereMesh { Radius = 1f, Height = 2f, RadialSegments = 12, Rings = 7 });
		// A little glow, so the side away from the sun stays grey: smoke scatters light, rock doesn't.
		_material = new StandardMaterial3D
		{
			VertexColorUseAsAlbedo = true,
			VertexColorIsSrgb = true,
			Roughness = 1f,
			EmissionEnabled = true,
			Emission = new Color(0.45f, 0.46f, 0.48f),
			EmissionEnergyMultiplier = 0.6f,
		};
		// The wind the grass bends in (project settings, shader globals).
		if (ProjectSettings.GetSetting("shader_globals/wind_direction").Obj is Godot.Collections.Dictionary wind
		    && wind.TryGetValue("value", out var direction))
			_wind = (direction.AsVector3() with { Y = 0f }).Normalized();
	}
}
