using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// What a wreck does once it has blown up: it burns for a while and smokes for longer, a black
/// column leaning off with the wind, visible from across the map. Follows the wreck (a heli falls)
/// without taking its scale or turn; frees itself when the smoke is done or the wreck is gone.
/// Client/offline only.
/// </summary>
public partial class WreckFire : Node3D
{
	private const float FLAMES_SECONDS = 25f;
	private const float SMOKE_SECONDS = 80f;

	private Node3D _wreck = null!;
	private Vector3 _offset;
	private GpuParticles3D _flames = null!, _smoke = null!;
	private float _age;

	/// <summary>Sets <paramref name="wreck"/> burning, <paramref name="height"/> above its origin.</summary>
	public static void Start(Node3D wreck, float height)
	{
		var fire = new WreckFire { Name = "WreckFire", TopLevel = true, _wreck = wreck, _offset = Vector3.Up * height };
		wreck.AddChild(fire);
		fire.GlobalPosition = wreck.GlobalPosition + fire._offset;
		(fire._flames, fire._smoke) = ExplosionEffect.AddWreckEmitters(fire);
	}

	public override void _Process(double delta)
	{
		if (!GodotObject.IsInstanceValid(_wreck))
		{
			QueueFree();
			return;
		}
		GlobalPosition = _wreck.GlobalPosition + _offset;

		_age += (float)delta;
		if (_age >= FLAMES_SECONDS)
			_flames.Emitting = false;
		if (_age >= SMOKE_SECONDS)
			_smoke.Emitting = false;
		// Let the last puffs rise out before going.
		if (_age >= SMOKE_SECONDS + _smoke.Lifetime)
			QueueFree();
	}
}
