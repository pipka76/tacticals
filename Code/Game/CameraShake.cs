using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// Shakes the view when something blows up near where the camera looks. Blasts add "trauma"
/// (0..1) that drains over time; the shake is trauma squared, so small knocks stay subtle and big
/// ones jolt. The shake is a small turn of the camera (pitch, yaw, roll) driven by smooth noise:
/// a turn moves the picture by the same share of the screen at any zoom. Client side only.
/// </summary>
public static class CameraShake
{
	private static readonly float MAX_PITCH = Mathf.DegToRad(3f);
	private static readonly float MAX_YAW = Mathf.DegToRad(3f);
	private static readonly float MAX_ROLL = Mathf.DegToRad(2f);
	/// <summary>Trauma lost per second.</summary>
	private const float DECAY = 1.4f;
	/// <summary>How fast the noise is walked: higher shakes quicker.</summary>
	private const float FREQUENCY = 22f;
	/// <summary>Blast radius that gives the full kick; smaller blasts give less.</summary>
	private const float FULL_RADIUS = 10f;

	private static float _trauma;
	private static float _time;
	private static ulong _frame = ulong.MaxValue;
	private static Vector3 _offset;
	private static FastNoiseLite? _noise;

	/// <summary>
	/// A blast of <paramref name="radius"/> went off at <paramref name="at"/>. It kicks the hardest
	/// where the camera looks and fades out further than 30 m plus eight blast radii from there.
	/// </summary>
	public static void Add(Vector3 at, float radius)
	{
		var camera = Main3d.Current?.GetViewport()?.GetCamera3D();
		if (camera == null) return;

		float reach = 30f + radius * 8f;
		float distance = FocusPoint(camera, at.Y).DistanceTo(new Vector2(at.X, at.Z));
		if (distance >= reach) return;

		float falloff = 1f - distance / reach;
		float strength = Mathf.Clamp(radius / FULL_RADIUS, 0.3f, 1f) * falloff * falloff;
		_trauma = Mathf.Min(1f, _trauma + strength);
	}

	/// <summary>This frame's shake as pitch/yaw/roll in radians, to add to the camera's rotation.</summary>
	public static Vector3 Sample(float delta)
	{
		// Several Player nodes may ask in the same frame: step it once.
		ulong frame = Engine.GetProcessFrames();
		if (frame == _frame) return _offset;
		_frame = frame;

		if (_trauma <= 0f)
			return _offset = Vector3.Zero;

		_noise ??= new FastNoiseLite { NoiseType = FastNoiseLite.NoiseTypeEnum.Simplex, Frequency = 1f };
		_time += delta;
		_trauma = Mathf.Max(0f, _trauma - DECAY * delta);
		float shake = _trauma * _trauma;
		float t = _time * FREQUENCY;
		return _offset = new Vector3(
			_noise.GetNoise2D(t, 0f) * MAX_PITCH,
			_noise.GetNoise2D(t, 100f) * MAX_YAW,
			_noise.GetNoise2D(t, 200f) * MAX_ROLL) * shake;
	}

	/// <summary>Where on the XZ plane the camera's centre ray meets the height <paramref name="y"/>.</summary>
	private static Vector2 FocusPoint(Camera3D camera, float y)
	{
		var origin = camera.GlobalPosition;
		var forward = -camera.GlobalBasis.Z;
		var point = forward.Y < -0.01f ? origin + forward * ((y - origin.Y) / forward.Y) : origin;
		return new Vector2(point.X, point.Z);
	}
}
