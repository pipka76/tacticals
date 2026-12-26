using System;
using System.Collections.Generic;
using Godot;
using tacticals.Code.Maps;

namespace tacticals.Code.Game;

/// <summary>What a danger comes from; a <see cref="SteeringProfile"/> weighs each kind per unit type.</summary>
public enum SteeringObstacle
{
	/// <summary>A standing tree's trunk (Forest).</summary>
	Tree,
	/// <summary>A pathfinding cell closed to the unit's domain (structures, AIR_ONLY, RESTRICTED).</summary>
	BlockedCell,
	/// <summary>Another unit on the ground (soldier, vehicle, gun, landed heli, crate, wreck), where it is about to be.</summary>
	Unit,
	/// <summary>A tent or the fire of the villagers' camp (Campsite).</summary>
	Camp,
}

/// <summary>
/// How a unit type steers: its body radius, how far ahead it looks, and how much each kind of
/// obstacle matters to it (0 = ignores it, 1 = never goes there if it can help it).
/// </summary>
public sealed class SteeringProfile
{
	public float BodyRadius = 0.4f;
	/// <summary>Room it keeps beyond its body: how wide it gives trees, closed ground and other units.</summary>
	public float Clearance = 0.3f;
	public float LookAhead = 4f;
	private readonly float[] _weights = new float[Enum.GetValues<SteeringObstacle>().Length];

	public SteeringProfile Weigh(SteeringObstacle kind, float weight)
	{
		_weights[(int)kind] = weight;
		return this;
	}

	public float WeightOf(SteeringObstacle kind) => _weights[(int)kind];

	/// <summary>Soldiers: weave between the trunks.</summary>
	public static readonly SteeringProfile Infantry = new SteeringProfile { BodyRadius = 0.4f, Clearance = 1f, LookAhead = 6f }
		.Weigh(SteeringObstacle.Tree, 1f)
		.Weigh(SteeringObstacle.BlockedCell, 1f)
		// A little give: in a press of men he still edges on rather than freezing.
		.Weigh(SteeringObstacle.Unit, 1f)
		.Weigh(SteeringObstacle.Camp, 1f);

	/// <summary>Tanks: drive through the forest (Forest.Crush), only go round what they can't cross.</summary>
	public static readonly SteeringProfile Tank = new SteeringProfile { BodyRadius = 1.8f, Clearance = 1.5f, LookAhead = 11f }
		.Weigh(SteeringObstacle.Tree, 0f)
		.Weigh(SteeringObstacle.BlockedCell, 1f)
		.Weigh(SteeringObstacle.Unit, 1f)
		.Weigh(SteeringObstacle.Camp, 1f);

	/// <summary>Artillery on the move: a wide carriage that can't push trees over.</summary>
	public static readonly SteeringProfile Gun = new SteeringProfile { BodyRadius = 1.4f, Clearance = 1.2f, LookAhead = 9f }
		.Weigh(SteeringObstacle.Tree, 1f)
		.Weigh(SteeringObstacle.BlockedCell, 1f)
		.Weigh(SteeringObstacle.Unit, 1f)
		.Weigh(SteeringObstacle.Camp, 1f);
}

/// <summary>One unit's look around, handed to every <see cref="ISteeringSource"/>.</summary>
public readonly struct SteeringQuery
{
	public readonly Vector3 Position;   // flat (Y = 0)
	public readonly Vector3 Target;     // flat
	public readonly SteeringProfile Profile;
	public readonly MovementDomain Domain;
	public readonly MovableTeamEntity Unit;
	/// <summary>How fast it means to go (m/s): what it would close on a moving obstacle with.</summary>
	public readonly float Speed;

	public SteeringQuery(Vector3 position, Vector3 target, SteeringProfile profile, MovementDomain domain, MovableTeamEntity unit, float speed)
	{
		Position = position;
		Target = target;
		Profile = profile;
		Domain = domain;
		Unit = unit;
		Speed = speed;
	}
}

/// <summary>Something units steer around: it marks the directions that lead into it.</summary>
public interface ISteeringSource
{
	SteeringObstacle Kind { get; }
	/// <summary>Raises <paramref name="danger"/>[i] (0..1, take the max) for each of <see cref="ContextSteering.Directions"/> that runs into it.</summary>
	void AddDanger(in SteeringQuery query, float[] danger);
}

/// <summary>
/// Context steering: several times a second (DECIDE_EVERY) a unit scores <see cref="SLOTS"/> directions round it - interest
/// (towards where it is going, a little for where it is already heading) against danger (the
/// worst any <see cref="ISteeringSource"/> gives that direction, weighed by the unit's
/// <see cref="SteeringProfile"/>) - takes the best, refined between its neighbours, and turns
/// towards it at a limited rate. Server/offline only, like all movement.
/// A new kind of obstacle is a new source in <see cref="Sources"/> and a weight in the profiles.
/// </summary>
public sealed class ContextSteering
{
	public const int SLOTS = 16;
	/// <summary>Share of interest that goes to keeping the current heading: stops it flipping sides round an obstacle.</summary>
	private const float HEADING_BIAS = 0.25f;
	/// <summary>
	/// A slight preference for the right of where it wants to go. Two units meeting head on both
	/// give way to their own right and pass, instead of mirroring each other's dodge.
	/// </summary>
	private const float RIGHT_BIAS = 0.06f;
	/// <summary>How fast the heading turns towards the chosen direction (per second, exponential).</summary>
	private const float TURN_RATE = 10f;
	/// <summary>Seconds between two looks around for a direction (give or take a quarter, so units don't all look in the same frame); in between it only turns towards the last one.</summary>
	private const float DECIDE_EVERY = 0.08f;
	/// <summary>This near its target (m) a unit looks every frame: a direction a little old would take it past.</summary>
	private const float ARRIVING = 2f;

	public static readonly Vector3[] Directions = MakeDirections();

	/// <summary>Every kind of obstacle there is. Order doesn't matter.</summary>
	public static readonly List<ISteeringSource> Sources = new()
	{
		new TreeSteeringSource(),
		new BlockedCellSteeringSource(),
		new UnitSteeringSource(),
		new CampSteeringSource(),
	};

	private readonly float[] _danger = new float[SLOTS];
	private readonly float[] _sourceDanger = new float[SLOTS];
	private readonly float[] _score = new float[SLOTS];
	private Vector3 _heading;
	private Vector3 _chosen;
	private Vector3 _chosenFor;
	private float _decideIn;

	/// <summary>
	/// Game seconds units have been steering, the same for all within a frame; jumps ahead after a
	/// frame in which none did. For sources that follow movement but aren't asked every frame.
	/// </summary>
	public static double Clock { get; private set; }
	private static ulong _clockFrame;

	private static void AdvanceClock(float delta)
	{
		ulong frame = Engine.GetProcessFrames();
		if (frame == _clockFrame)
			return;
		Clock += frame == _clockFrame + 1 ? delta : 1000.0;
		_clockFrame = frame;
	}

	/// <summary>The direction last chosen (flat, unit length), or zero before the first step.</summary>
	public Vector3 Heading => _heading;

	/// <summary>
	/// The direction to move in this step: <paramref name="desired"/> (flat, unit length - where the
	/// unit wants to go) bent round what is in the way.
	/// <paramref name="danger"/> is how bad the chosen direction still is (0 clear .. 1 blocked),
	/// for the caller to slow down by.
	/// </summary>
	public Vector3 Choose(in SteeringQuery query, Vector3 desired, float delta, out float danger)
	{
		AdvanceClock(delta);
		_decideIn -= delta;
		if (_decideIn <= 0f || _heading == Vector3.Zero || query.Target != _chosenFor
			|| query.Position.DistanceSquaredTo(query.Target) < ARRIVING * ARRIVING)
		{
			_chosen = Decide(query, desired);
			_chosenFor = query.Target;
			_decideIn = DECIDE_EVERY * (0.75f + 0.5f * Random.Shared.NextSingle());
		}

		// Turn towards it at a limited rate.
		float t = 1f - Mathf.Exp(-TURN_RATE * delta);
		_heading = _heading.LengthSquared() < 0.5f ? _chosen : SlerpFlat(_heading, _chosen, t);
		// The danger of where it actually goes (still turning, that may be worse than the choice).
		danger = DangerAlong(_heading);
		return _heading;
	}

	/// <summary>Looks round (into _danger) and picks the best direction.</summary>
	private Vector3 Decide(in SteeringQuery query, Vector3 desired)
	{
		Array.Clear(_danger);
		foreach (var source in Sources)
		{
			float weight = query.Profile.WeightOf(source.Kind);
			if (weight <= 0f)
				continue;

			Array.Clear(_sourceDanger);
			source.AddDanger(query, _sourceDanger);
			for (int i = 0; i < SLOTS; i++)
				_danger[i] = Mathf.Max(_danger[i], _sourceDanger[i] * weight);
		}

		var heading = _heading.LengthSquared() > 0.5f ? _heading : desired;
		// Right of the wish, looking down on the map (Y up): X/Z turned a quarter clockwise.
		var right = new Vector3(-desired.Z, 0, desired.X);
		int best = -1;
		float bestScore = float.NegativeInfinity;
		for (int i = 0; i < SLOTS; i++)
		{
			var dir = Directions[i];
			float interest = (1f - HEADING_BIAS) * dir.Dot(desired) + HEADING_BIAS * dir.Dot(heading)
				+ RIGHT_BIAS * Mathf.Max(0f, dir.Dot(right));
			// Danger takes interest away, and a little more besides, so a blocked way ahead loses
			// to a clear one sideways even though the side one leads less directly.
			// The last term keeps interest deciding between directions that are all fully blocked.
			_score[i] = interest * (1f - _danger[i]) - _danger[i] * 0.5f + interest * 0.01f;
			if (_score[i] > bestScore)
			{
				bestScore = _score[i];
				best = i;
			}
		}

		// Between the best slot and its better neighbour, by how close their scores are.
		int prev = (best + SLOTS - 1) % SLOTS, next = (best + 1) % SLOTS;
		int other = _score[prev] > _score[next] ? prev : next;
		float spread = _score[best] - _score[other];
		float lean = 0.5f / (1f + spread * 8f);
		return Directions[best].Slerp(Directions[other], lean).Normalized();
	}

	private float DangerAlong(Vector3 dir)
	{
		float a = Mathf.PosMod(Mathf.Atan2(dir.Z, dir.X), Mathf.Tau) / Mathf.Tau * SLOTS;
		int i = (int)a % SLOTS;
		return Mathf.Lerp(_danger[i], _danger[(i + 1) % SLOTS], a - Mathf.Floor(a));
	}

	/// <summary>Forgets the heading (a new order, a teleport): the next step starts from the wish alone.</summary>
	public void Reset() => _heading = Vector3.Zero;

	private static Vector3 SlerpFlat(Vector3 from, Vector3 to, float t)
	{
		// Slerp is undefined for opposite vectors: go round the left.
		if (from.Dot(to) < -0.999f)
			to = new Vector3(-from.Z, 0, from.X);
		var v = from.Slerp(to, t);
		v.Y = 0f;
		return v.Normalized();
	}

	private static Vector3[] MakeDirections()
	{
		var dirs = new Vector3[SLOTS];
		for (int i = 0; i < SLOTS; i++)
		{
			float a = Mathf.Tau * i / SLOTS;
			dirs[i] = new Vector3(Mathf.Cos(a), 0, Mathf.Sin(a));
		}
		return dirs;
	}

	/// <summary>
	/// Danger of a round obstacle at <paramref name="center"/> (flat) of <paramref name="radius"/>:
	/// each direction whose path within the look-ahead passes closer than the radius plus the
	/// unit's body (and a margin) gets 1 at contact, falling to 0 at the look-ahead. Overlapping
	/// it already, every direction into it is fully blocked. Shared by all round sources.
	/// </summary>
	public static void AddCircle(in SteeringQuery query, Vector3 center, float radius, float[] danger)
	{
		var profile = query.Profile;
		var toCenter = center - query.Position;
		toCenter.Y = 0f;
		float dist = toCenter.Length();
		float reach = radius + profile.BodyRadius + profile.Clearance;
		if (dist - reach > profile.LookAhead)
			return;

		// Never steer away from the goal itself (a target spot by a trunk): it would circle it forever.
		if (query.Target.DistanceTo(center) < reach)
			return;

		if (dist < 0.0001f)
			return;
		var away = toCenter / dist;

		for (int i = 0; i < SLOTS; i++)
		{
			var dir = Directions[i];
			float along = dir.Dot(toCenter);

			if (dist < reach)
			{
				// Inside the margin: anything with a component towards it is out.
				if (along > 0f)
					danger[i] = Mathf.Max(danger[i], Mathf.Clamp(dir.Dot(away) + 0.5f, 0f, 1f));
				continue;
			}

			if (along <= 0f)
				continue;
			float side = (toCenter - dir * along).Length();
			if (side >= reach)
				continue;

			// How far this direction goes before it touches.
			float contact = along - Mathf.Sqrt(reach * reach - side * side);
			float d = 1f - Mathf.Clamp(contact / profile.LookAhead, 0f, 1f);
			danger[i] = Mathf.Max(danger[i], d);
		}
	}
}

/// <summary>Standing trees: each trunk a circle (Forest).</summary>
public sealed class TreeSteeringSource : ISteeringSource
{
	public SteeringObstacle Kind => SteeringObstacle.Tree;

	private readonly List<ForestTree> _near = new();

	public void AddDanger(in SteeringQuery query, float[] danger)
	{
		var forest = Forest.Current;
		if (forest == null)
			return;

		var look = query.Profile.LookAhead + query.Profile.BodyRadius + query.Profile.Clearance + 2f;
		forest.Near(query.Position, look, _near);
		foreach (var tree in _near)
		{
			var p = tree.GlobalPosition;
			ContextSteering.AddCircle(query, new Vector3(p.X, 0, p.Z), tree.TrunkRadius, danger);
		}
	}
}

/// <summary>The tents and the fire of the villagers' camp: each a circle (Campsite).</summary>
public sealed class CampSteeringSource : ISteeringSource
{
	public SteeringObstacle Kind => SteeringObstacle.Camp;

	public void AddDanger(in SteeringQuery query, float[] danger)
	{
		var camp = Campsite.Current;
		if (camp == null)
			return;
		var obstacles = camp.Obstacles;
		for (int i = 0; i < obstacles.Count; i++)
			ContextSteering.AddCircle(query, obstacles[i].Center, obstacles[i].Radius, danger);
	}
}

/// <summary>
/// Cells of the pathfinding grid closed to the unit: each direction is walked in half-cell steps
/// up to the look-ahead (plus the body), and is dangerous by how soon it meets one.
/// </summary>
public sealed class BlockedCellSteeringSource : ISteeringSource
{
	public SteeringObstacle Kind => SteeringObstacle.BlockedCell;

	public void AddDanger(in SteeringQuery query, float[] danger)
	{
		var field = Main3d.Current?.Map?.PathField;
		if (field == null || !field.IsInitialized)
			return;

		// Standing in a closed cell already (something was built on top of it): let it walk out.
		if (!Passable(field, query.Position, query.Domain))
			return;

		var profile = query.Profile;
		float range = profile.LookAhead + profile.BodyRadius + profile.Clearance;
		float step = Mathf.Max(field.CellSize * 0.5f, 0.5f);

		for (int i = 0; i < ContextSteering.SLOTS; i++)
		{
			var dir = ContextSteering.Directions[i];
			for (float s = step; s <= range; s += step)
			{
				if (Passable(field, query.Position + dir * s, query.Domain))
					continue;
				float contact = Mathf.Max(0f, s - profile.BodyRadius - profile.Clearance);
				danger[i] = Mathf.Max(danger[i], 1f - Mathf.Clamp(contact / profile.LookAhead, 0f, 1f));
				break;
			}
		}
	}

	private static bool Passable(FlowFieldManager field, Vector3 p, MovementDomain domain) =>
		field.IsPassable(field.WorldToCell(new Vector2(p.X, p.Z)), domain);
}

/// <summary>
/// Other units on the ground. Each is a circle (<see cref="TeamEntity.SteeringRadius"/>) that may
/// be moving: a direction is dangerous if going that way at the unit's speed, against the other's
/// velocity, brings the two within reach before the look-ahead time runs out (a velocity obstacle
/// per direction). So a man walking ahead the same way is no danger, one coming the other way is,
/// and one standing still is just a circle. Left out: the unit itself, anyone aboard something
/// (a tank's commander, a gun's crew), hidden or dead men, men under a parachute, the crate the
/// unit drags, and whatever stands on its target (it is going there - to board it, say).
/// The units are put in a grid once a frame, with their velocities from where they were then.
/// </summary>
public sealed class UnitSteeringSource : ISteeringSource
{
	private const float CELL = 8f;
	/// <summary>Velocities are eased (rate per second): positions are written once per frame and jitter.</summary>
	private const float VELOCITY_EASE = 21f;
	/// <summary>Positions older than this (s) say nothing about how fast a unit is going now.</summary>
	private const double STALE = 0.5;
	/// <summary>Slower than this (m/s) a unit counts as standing.</summary>
	private const float STANDING = 0.3f;
	/// <summary>Over how much of the last stretch to the target standing units fade out (m).</summary>
	private const float ARRIVE_FADE = 1.5f;

	private struct Entry
	{
		public TeamEntity Unit;
		public Vector3 Position;   // flat
		public Vector3 Velocity;   // flat
		public float Radius;
	}

	public SteeringObstacle Kind => SteeringObstacle.Unit;

	private readonly Dictionary<Vector2I, List<Entry>> _grid = new();
	private readonly Dictionary<ulong, (Vector3 Position, Vector3 Velocity)> _last = new();
	private ulong _frame = ulong.MaxValue;
	private double _refreshedAt;
	private readonly HashSet<ulong> _seen = new();
	private static readonly StringName GroundUnit = EntityGroup.GROUND_UNIT;

	public void AddDanger(in SteeringQuery query, float[] danger)
	{
		var unit = query.Unit;
		if (unit == null || !unit.IsInsideTree())
			return;
		Refresh(unit);

		var profile = query.Profile;
		float speed = Mathf.Max(query.Speed, 0.1f);
		float horizon = profile.LookAhead / speed;
		float look = profile.LookAhead + profile.BodyRadius + profile.Clearance + 3f;
		var lo = CellOf(query.Position - new Vector3(look, 0, look));
		var hi = CellOf(query.Position + new Vector3(look, 0, look));

		for (int x = lo.X; x <= hi.X; x++)
		for (int y = lo.Y; y <= hi.Y; y++)
		{
			if (!_grid.TryGetValue(new Vector2I(x, y), out var list))
				continue;
			foreach (var other in list)
			{
				if (other.Unit == unit || (other.Unit is Crate crate && crate.Dragger == unit))
					continue;
				AddUnit(query, other, speed, horizon, danger);
			}
		}
	}

	private static void AddUnit(in SteeringQuery query, in Entry other, float speed, float horizon, float[] danger)
	{
		float reach = query.Profile.BodyRadius + other.Radius + query.Profile.Clearance;
		// What stands right on the target (a vehicle he is boarding) is left out.
		if (query.Target.DistanceTo(other.Position) < other.Radius)
			return;
		// Those standing still matter less and less over the last stretch to the target, so a tight
		// slot between men already there is still his to step into (brushing them at worst) rather
		// than waiting a step short of it for good. Anyone on the move is kept clear of all the way.
		float weight = 1f;
		if (other.Velocity.LengthSquared() < STANDING * STANDING)
			weight = Mathf.Clamp((query.Position.DistanceTo(query.Target) - 0.3f) / ARRIVE_FADE, 0f, 1f);
		if (weight <= 0f)
			return;
		var d = other.Position - query.Position;
		float dist = d.Length();
		if (dist - reach > query.Profile.LookAhead + other.Velocity.Length() * horizon)
			return;

		for (int i = 0; i < ContextSteering.SLOTS; i++)
		{
			var w = ContextSteering.Directions[i] * speed - other.Velocity;   // our motion relative to it
			float closing = w.Dot(d);

			if (dist < reach)
			{
				// Already too close: any direction that closes in further is out, by how directly.
				if (closing > 0f && dist > 0.0001f)
					danger[i] = Mathf.Max(danger[i], weight * Mathf.Clamp(closing / (w.Length() * dist) + 0.5f, 0f, 1f));
				continue;
			}

			float ww = w.LengthSquared();
			if (ww < 0.0001f || closing <= 0f)
				continue;
			float tClosest = closing / ww;
			float miss2 = (d - w * tClosest).LengthSquared();
			if (miss2 >= reach * reach)
				continue;

			float tContact = tClosest - Mathf.Sqrt((reach * reach - miss2) / ww);
			if (tContact > horizon)
				continue;
			danger[i] = Mathf.Max(danger[i], weight * (1f - Mathf.Clamp(tContact / horizon, 0f, 1f)));
		}
	}

	private void Refresh(Node asking)
	{
		ulong frame = Engine.GetProcessFrames();
		if (frame == _frame)
			return;
		_frame = frame;
		// What units moved by since the last refresh, a few frames ago when few are steering; a longer
		// gap (nobody steered for a while) gives no velocity.
		double since = ContextSteering.Clock - _refreshedAt;
		_refreshedAt = ContextSteering.Clock;
		float dt = since < STALE ? (float)since : 0f;
		float ease = 1f - Mathf.Exp(-VELOCITY_EASE * dt);
		var tree = asking.GetTree();

		foreach (var list in _grid.Values)
			list.Clear();

		_seen.Clear();
		foreach (var node in tree.GetNodesInGroup(GroundUnit))
		{
			if (node is not TeamEntity unit || !unit.IsVisibleInTree() || unit.IsInState(TeamEntityStates.BOARDED)
			    || (unit is Soldier soldier && soldier.IsAirborne))
				continue;

			var p = unit.GlobalPosition;
			var flat = new Vector3(p.X, 0, p.Z);
			ulong id = unit.GetInstanceId();
			_seen.Add(id);

			var velocity = Vector3.Zero;
			if (_last.TryGetValue(id, out var last))
			{
				var now3 = dt > 0.0001f ? (flat - last.Position) / dt : Vector3.Zero;
				// A jump (a port, boarding out) is no velocity.
				if (now3.LengthSquared() > 30f * 30f)
					now3 = Vector3.Zero;
				velocity = dt > 0f ? last.Velocity.Lerp(now3, ease) : Vector3.Zero;
			}
			_last[id] = (flat, velocity);

			var key = CellOf(flat);
			if (!_grid.TryGetValue(key, out var cell))
				_grid[key] = cell = new List<Entry>();
			cell.Add(new Entry { Unit = unit, Position = flat, Velocity = velocity, Radius = unit.SteeringRadius });
		}

		// Forget units gone from the ground (dead, aboard, freed).
		if (_last.Count > _seen.Count)
		{
			var gone = new List<ulong>();
			foreach (var id in _last.Keys)
				if (!_seen.Contains(id))
					gone.Add(id);
			foreach (var id in gone)
				_last.Remove(id);
		}
	}

	private static Vector2I CellOf(Vector3 p) => new(Mathf.FloorToInt(p.X / CELL), Mathf.FloorToInt(p.Z / CELL));
}
