using System.Collections.Generic;
using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// The smoke on the battlefield. A cloud is a ball nobody of any team sees through, in or out of
/// (Sight and the units' own line-of-sight checks, Spotting, FogOfWar ask here); it is geometry
/// only, no collider, so bullets, shells and clicks pass. The game server (or the offline game) opens
/// clouds, where a thrown canister lands (ProjectileManager), and sends them to every player.
/// Also keeps each unit's wait until its next throw: the server judges by it, and tells the unit's
/// team for their palette. Added by Main3d under itself on both sides, so the RPCs reach their counterpart.
/// </summary>
public partial class SmokeScreens : Node
{
	public static SmokeScreens Current { get; private set; }

	/// <summary>Radius of a full-grown cloud, in metres.</summary>
	public const float RADIUS = 8f;
	/// <summary>How long a cloud stands, from the first puff to the last.</summary>
	public const float SECONDS = 20f;
	/// <summary>Each unit's wait between two throws.</summary>
	public const float COOLDOWN = 60f;
	/// <summary>Furthest a canister is thrown; an order beyond it lands this far that way.</summary>
	public const float RANGE = 35f;

	private const float GROW_SECONDS = 1.5f;
	private const float THIN_SECONDS = 3f;
	/// <summary>How far anyone sees through smoke: two men this close still make each other out, and a wisp hides nothing.</summary>
	private const float SEE_THROUGH = 2f;
	/// <summary>The middle of a cloud over the ground it stands on.</summary>
	private const float CENTER_HEIGHT = 2f;

	private const float THROW_SPEED = 22f;
	/// <summary>Seconds before a canister that has met nothing opens where it is.</summary>
	private const float FUSE = 10f;

	private class Cloud
	{
		public Vector3 Center;
		public float Age;
	}

	private readonly List<Cloud> _clouds = new();
	/// <summary>When each unit that threw can throw again (msec), by its path from the level - the same on every peer.</summary>
	private readonly Dictionary<string, ulong> _readyAt = new();
	private readonly List<(float From, float To)> _spans = new();

	private bool IsNetworkServer => Multiplayer.MultiplayerPeer is not OfflineMultiplayerPeer && Multiplayer.IsServer();

	public override void _Ready()
	{
		Current = this;
	}

	public override void _PhysicsProcess(double delta)
	{
		for (int i = _clouds.Count - 1; i >= 0; i--)
		{
			_clouds[i].Age += (float)delta;
			if (_clouds[i].Age >= SECONDS)
				_clouds.RemoveAt(i);
		}
	}

	/// <summary>Forgets everything, when the level goes away.</summary>
	public void Clear()
	{
		_clouds.Clear();
		_readyAt.Clear();
	}

	#region Sight

	/// <summary>Size of a cloud <paramref name="age"/> seconds old: billows up, stands, thins out. The effect follows it too.</summary>
	public static float RadiusAt(float age)
	{
		float grown = 1f - Mathf.Pow(1f - Mathf.Clamp(age / GROW_SECONDS, 0f, 1f), 2f);
		float left = Mathf.SmoothStep(0f, 1f, Mathf.Clamp((SECONDS - age) / THIN_SECONDS, 0f, 1f));
		return RADIUS * grown * left;
	}

	/// <summary>Whether smoke hides <paramref name="aim"/> from <paramref name="eye"/>.</summary>
	public static bool Blocks(Vector3 eye, Vector3 aim)
	{
		if (Current == null || Current._clouds.Count == 0)
			return false;
		return Current.SeenDistance(eye, aim) < eye.DistanceTo(aim);
	}

	/// <summary>How far a look from <paramref name="eye"/> towards <paramref name="to"/> gets before smoke ends it; all the way if none does.</summary>
	public static Vector3 Reach(Vector3 eye, Vector3 to)
	{
		if (Current == null || Current._clouds.Count == 0)
			return to;
		return eye.MoveToward(to, Current.SeenDistance(eye, to));
	}

	/// <summary>Whether <paramref name="point"/> is inside a cloud.</summary>
	public static bool Covers(Vector3 point)
	{
		if (Current == null)
			return false;
		foreach (var cloud in Current._clouds)
			if (cloud.Center.DistanceTo(point) < RadiusAt(cloud.Age))
				return true;
		return false;
	}

	/// <summary>Metres from <paramref name="eye"/> to where SEE_THROUGH of smoke lies behind, or the whole way.</summary>
	private float SeenDistance(Vector3 eye, Vector3 to)
	{
		float length = eye.DistanceTo(to);
		if (length < 0.001f)
			return length;
		var dir = (to - eye) / length;

		_spans.Clear();
		foreach (var cloud in _clouds)
		{
			float r = RadiusAt(cloud.Age);
			float along = (cloud.Center - eye).Dot(dir);
			float off2 = (cloud.Center - eye).LengthSquared() - along * along;
			if (off2 >= r * r)
				continue;
			float half = Mathf.Sqrt(r * r - off2);
			float from = Mathf.Max(0f, along - half), until = Mathf.Min(length, along + half);
			if (until > from)
				_spans.Add((from, until));
		}
		if (_spans.Count == 0)
			return length;

		// Along the look; where two clouds overlap it is the same smoke, counted once.
		_spans.Sort();
		float left = SEE_THROUGH, end = 0f;
		foreach (var span in _spans)
		{
			float from = Mathf.Max(span.From, end);
			if (span.To <= from)
				continue;
			if (span.To - from > left)
				return from + left;
			left -= span.To - from;
			end = span.To;
		}
		return length;
	}

	#endregion

	#region Throwing

	/// <summary>Whether there is someone in <paramref name="unit"/> who could throw one now, the wait aside. Right on every peer.</summary>
	public static bool CanThrow(TeamEntity unit)
	{
		if (unit.IsInState(TeamEntityStates.TERMINATED) || unit.IsMemberOf(TeamMembership.NEUTRAL))
			return false;
		return unit switch
		{
			// Aboard anything, it is the vehicle's or the post's to throw.
			Soldier s => !s.IsAirborne && !s.IsInState(TeamEntityStates.BOARDED) && s.IsVisibleInTree(),
			Heli h => !h.IsCrashing,
			Artillery a => a.IsManned,
			Tank => true,
			ILookout post => post.IsWatching,
			_ => false,
		};
	}

	/// <summary>Seconds until <paramref name="unit"/> can throw again; 0 when it can now.</summary>
	public float CooldownOf(TeamEntity unit)
	{
		if (!_readyAt.TryGetValue(PathOf(unit), out var at))
			return 0f;
		var now = Time.GetTicksMsec();
		return at > now ? (at - now) / 1000f : 0f;
	}

	/// <summary>The one of <paramref name="units"/> that throws at <paramref name="target"/>: the nearest that is ready; null if none is.</summary>
	public TeamEntity NearestReady(IEnumerable<TeamEntity> units, Vector3 target)
	{
		TeamEntity best = null;
		float bestD = float.PositiveInfinity;
		foreach (var unit in units)
		{
			float d = FlatDistance(unit.GlobalPosition, target);
			if (d >= bestD || !CanThrow(unit) || CooldownOf(unit) > 0f)
				continue;
			best = unit;
			bestD = d;
		}
		return best;
	}

	public static float FlatDistance(Vector3 a, Vector3 b) => new Vector2(a.X - b.X, a.Z - b.Z).Length();

	/// <summary>Server / offline: <paramref name="unit"/> throws smoke at <paramref name="target"/>, or as far that way as it can.</summary>
	public void Throw(TeamMembership team, TeamEntity unit, Vector3 target)
	{
		var from = unit.GlobalPosition + Vector3.Up * ThrowHeight(unit);
		float distance = FlatDistance(from, target);
		if (distance > RANGE)
		{
			var spot = new Vector2(from.X, from.Z).Lerp(new Vector2(target.X, target.Z), RANGE / distance);
			target = new Vector3(spot.X, Main3d.Current.Map.GetTerrainHeight(spot), spot.Y);
		}

		Main3d.Current.Projectiles.Spawn(new Projectile
		{
			Shooter = unit,
			Pos = from,
			Vel = Projectile.Lob(from, target, THROW_SPEED),
			Mask = 0b1111,
			ShooterRid = unit.GetRid(),
			ExtraExclude = CollidersOf(unit),
			Life = FUSE,
			Model = ProjectileModel.Smoke
		});

		var path = PathOf(unit);
		_readyAt[path] = Time.GetTicksMsec() + (ulong)(COOLDOWN * 1000f);
		if (IsNetworkServer)
			foreach (var (peer, theirs) in BattleNetwork.Current.ReadyPlayers())
				if (theirs == team)
					RpcId(peer, nameof(ReceiveCooldown), path, COOLDOWN);
	}

	/// <summary>Over the unit's origin: a man's shoulder, off the top of a hull, or out under a heli.</summary>
	private static float ThrowHeight(TeamEntity unit) => unit switch
	{
		Tank => 2.6f,
		Heli => 0.5f,
		SmallTower tower => tower.Eye.Y - tower.GlobalPosition.Y,
		_ => 1.3f,
	};

	/// <summary>What it must not burst on right away: the thrower's own colliders, and those of whoever is on it.</summary>
	private static Godot.Collections.Array<Rid> CollidersOf(TeamEntity unit)
	{
		var rids = new Godot.Collections.Array<Rid>();
		foreach (var node in unit.FindChildren("*", nameof(CollisionObject3D), recursive: true, owned: false))
			rids.Add(((CollisionObject3D)node).GetRid());
		foreach (var man in unit is ILookout post ? post.Watchers : unit.Passengers)
			if (GodotObject.IsInstanceValid(man))
				rids.Add(man.GetRid());
		return rids;
	}

	private static string PathOf(TeamEntity unit)
	{
		return Main3d.Current?.Map is Node level ? level.GetPathTo(unit).ToString() : string.Empty;
	}

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void ReceiveCooldown(string path, float seconds)
	{
		_readyAt[path] = Time.GetTicksMsec() + (ulong)(seconds * 1000f);
	}

	#endregion

	#region Clouds

	/// <summary>Server / offline: a canister opens at <paramref name="at"/>; the cloud stands on the ground below.</summary>
	public void Open(Vector3 at)
	{
		// It may have hit something in the air, or high up a wall.
		var query = PhysicsRayQueryParameters3D.Create(at + Vector3.Up * 0.5f, at + Vector3.Down * 300f, 1);
		var hit = Main3d.Current.Projectiles.GetWorld3D().DirectSpaceState.IntersectRay(query);
		var center = (hit.Count > 0 ? (Vector3)hit["position"] : at) + Vector3.Up * CENTER_HEIGHT;

		AddCloud(center, 0f);
		if (IsNetworkServer)
			foreach (var (peer, _) in BattleNetwork.Current.ReadyPlayers())
				RpcId(peer, nameof(AddCloud), center, 0f);
	}

	/// <summary>Server: what a player whose level has just been built missed.</summary>
	public void SendAllTo(long peer, TeamMembership team)
	{
		foreach (var cloud in _clouds)
			RpcId(peer, nameof(AddCloud), cloud.Center, cloud.Age);

		foreach (var path in _readyAt.Keys)
		{
			if ((Main3d.Current.Map as Node)?.GetNodeOrNull<TeamEntity>(path) is not { } unit || !unit.IsMemberOf(team))
				continue;
			float left = CooldownOf(unit);
			if (left > 0f)
				RpcId(peer, nameof(ReceiveCooldown), path, left);
		}
	}

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void AddCloud(Vector3 center, float age)
	{
		_clouds.Add(new Cloud { Center = center, Age = age });
		if (DisplayServer.GetName() != "headless" && Main3d.Current.Map is Node level)
			SmokeEffect.Spawn(level, center, age);
	}

	#endregion
}
