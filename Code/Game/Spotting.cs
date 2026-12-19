using System.Collections.Generic;
using Godot;
using tacticals.Code.Game;

/// <summary>
/// What each team knows about its enemies, for the minimap (War Thunder style). The game server
/// (or the offline game) decides it, so a client never learns more than its team saw:
/// - Spotted: some unit of the team has the enemy in its view cone, range and line of sight; the
///   mark follows it. Nobody sees all round: a vehicle looks ahead of its nose (FovOf / RangeOf), a
///   soldier in the cone he looks for enemies with (Soldier.SightCovers), and on a Spot order much
///   further, inside his binoculars' cone.
///   A manned tower or turret (ILookout) spots with its own view - slits or barrel arc, its range -
///   in place of the soldier manning it.
/// - Lost: no one sees it any more; the mark stays frozen where it was last seen, for LostSeconds.
///   If the enemy dies out of sight, nothing changes - the team couldn't know.
/// - Dead: the team saw it die, or landed the killing hit (TeamEntity.LastHitBy); a skull for
///   DeadSeconds.
/// - Parked: one of the team's own vehicles standing empty (TeamEntity.Owner). Where the team
///   believes it is: if the enemy takes it out of sight, the mark stays put as a ghost until one of
///   the team's units looks at that spot again (or sees the vehicle elsewhere, as an enemy).
/// Hostility is by ownership (TeamEntity.IsHostileTo), not crew: an enemy's empty vehicle is
/// spotted, lost and killed like a manned one - nobody can tell a decoy from afar.
/// The server sends every player the marks of their team every tick. Added by Main3d under itself
/// on both sides, so the RPC reaches its counterpart.
/// </summary>
public partial class Spotting : Node
{
	public static Spotting Current { get; private set; }

	public const float LostSeconds = 60f;
	public const float DeadSeconds = 6f;
	private const float TickSeconds = 0.25f;
	private const float EyeHeight = 1.5f;
	private const float AimHeight = 1.2f;

	public enum MarkKind { Soldier, Tank, Heli, Artillery }
	public enum MarkState { Spotted, Lost, Dead, Parked }

	public struct EnemyMark
	{
		public string Id;
		public MarkKind Kind;
		public Vector2 Position;
		public MarkState State;
		/// <summary>Seconds since the mark entered its state.</summary>
		public float Age;
	}

	private class TeamKnowledge
	{
		public readonly Dictionary<ulong, EnemyMark> Marks = new();
		/// <summary>Dead enemies already decided on, so a death is judged once.</summary>
		public readonly HashSet<ulong> HandledDead = new();
	}

	private static readonly TeamMembership[] Teams = { TeamMembership.BLUE, TeamMembership.RED, TeamMembership.GREEN };

	// Server / offline.
	private readonly Dictionary<TeamMembership, TeamKnowledge> _knowledge = new();
	private double _tick;

	// Network client: the marks of our team, as last received.
	private readonly List<EnemyMark> _received = new();
	private ulong _receivedAt;
	private readonly List<EnemyMark> _view = new();

	public override void _Ready()
	{
		Current = this;
	}

	/// <summary>Which mark kind (and icon) an entity has; null for anything that isn't a unit.</summary>
	public static MarkKind? KindOf(TeamEntity entity) => entity switch
	{
		Soldier => MarkKind.Soldier,
		Tank => MarkKind.Tank,
		Heli => MarkKind.Heli,
		Artillery => MarkKind.Artillery,
		_ => null,
	};

	/// <summary>
	/// Whether someone of <paramref name="team"/> is seeing <paramref name="enemy"/> right now (a live
	/// Spotted mark, not a Lost one). Server / offline only - where units pick their targets. Lets a
	/// unit go for an enemy it can't see itself (behind it) but a teammate does, within its own radius.
	/// </summary>
	public bool IsSpotted(TeamMembership team, TeamEntity enemy)
	{
		return enemy != null
			&& _knowledge.TryGetValue(team, out var known)
			&& known.Marks.TryGetValue(enemy.GetInstanceId(), out var mark)
			&& mark.State == MarkState.Spotted;
	}

	/// <summary>
	/// The nearest enemy someone of <paramref name="team"/> is seeing right now (a live Spotted mark)
	/// within <paramref name="radiusOf"/>(enemy) of <paramref name="from"/>, or null. Server / offline
	/// only. A unit may turn towards it without seeing it itself - it can't tell whether it would be
	/// in its own sight - but it fires only at what it sees (or at a spotted enemy in its own sight).
	/// </summary>
	public TeamEntity NearestSpotted(TeamMembership team, Vector3 from, System.Func<TeamEntity, float> radiusOf)
	{
		if (!_knowledge.TryGetValue(team, out var known))
			return null;

		TeamEntity best = null;
		float bestD2 = float.PositiveInfinity;
		foreach (var (id, mark) in known.Marks)
		{
			if (mark.State != MarkState.Spotted)
				continue;
			if (GodotObject.InstanceFromId(id) is not TeamEntity enemy || !GodotObject.IsInstanceValid(enemy))
				continue;
			float d2 = from.DistanceSquaredTo(enemy.GlobalPosition);
			float r = radiusOf(enemy);
			if (d2 > r * r || d2 >= bestD2)
				continue;
			best = enemy;
			bestD2 = d2;
		}
		return best;
	}

	/// <summary>The enemy marks <paramref name="team"/> knows of, with ages up to date.</summary>
	public IReadOnlyList<EnemyMark> MarksFor(TeamMembership team)
	{
		_view.Clear();
		if (Multiplayer.IsServer())
		{
			if (_knowledge.TryGetValue(team, out var known))
				_view.AddRange(known.Marks.Values);
			return _view;
		}

		float since = (Time.GetTicksMsec() - _receivedAt) / 1000f;
		foreach (var mark in _received)
		{
			var m = mark;
			m.Age += since;
			_view.Add(m);
		}
		return _view;
	}

	/// <summary>Forgets everything, when the level goes away.</summary>
	public void Clear()
	{
		_knowledge.Clear();
		_received.Clear();
		_tick = 0;
	}

	public override void _PhysicsProcess(double delta)
	{
		if (!Multiplayer.IsServer() || Main3d.Current.Map == null)
			return;

		_tick -= delta;
		if (_tick > 0)
			return;
		_tick = TickSeconds;

		var units = new List<TeamEntity>();
		foreach (var entity in Main3d.Current.Map.GetEntities())
			if (KindOf(entity).HasValue)
				units.Add(entity);

		foreach (var team in Teams)
		{
			if (!_knowledge.TryGetValue(team, out var known))
				_knowledge[team] = known = new TeamKnowledge();
			Update(team, known, units);
		}

		if (Multiplayer.MultiplayerPeer is ENetMultiplayerPeer && BattleNetwork.Current != null)
			foreach (var (peer, team) in BattleNetwork.Current.ReadyPlayers())
				SendMarks(peer, _knowledge[team]);
	}

	private void Update(TeamMembership team, TeamKnowledge known, List<TeamEntity> units)
	{
		// Posts look out with their own view; whoever mans one sees only through it.
		var posts = new List<ILookout>();
		var watchers = new HashSet<TeamEntity>();
		foreach (var node in GetTree().GetNodesInGroup(EntityGroup.GARRISONS))
		{
			if (node is not ILookout post || node is not TeamEntity entity || !entity.IsMemberOf(team) || !post.IsWatching)
				continue;
			posts.Add(post);
			watchers.UnionWith(post.Watchers);
		}

		var spotters = new List<TeamEntity>();
		foreach (var unit in units)
			if (unit.IsMemberOf(team) && IsAlive(unit) && unit.IsVisibleInTree() && !watchers.Contains(unit))
				spotters.Add(unit);

		// Age what we have; expired marks go.
		var ids = new List<ulong>(known.Marks.Keys);
		foreach (var id in ids)
		{
			var mark = known.Marks[id];
			mark.Age += TickSeconds;
			if ((mark.State == MarkState.Lost && mark.Age >= LostSeconds) || (mark.State == MarkState.Dead && mark.Age >= DeadSeconds))
				known.Marks.Remove(id);
			else
				known.Marks[id] = mark;
		}

		foreach (var enemy in units)
		{
			var id = enemy.GetInstanceId();
			bool hasMark = known.Marks.TryGetValue(id, out var mark);
			var position = new Vector2(enemy.GlobalPosition.X, enemy.GlobalPosition.Z);

			// Our own vehicle, standing empty: we know where we left it.
			if (enemy.IsMemberOf(TeamMembership.NEUTRAL) && enemy.Owner == team && IsAlive(enemy))
			{
				known.HandledDead.Remove(id);
				known.Marks[id] = new EnemyMark { Id = enemy.Name, Kind = KindOf(enemy).Value, Position = position, State = MarkState.Parked };
				continue;
			}

			// Manned by us: drawn live as ours, no mark needed.
			if (!enemy.IsHostileTo(team))
			{
				if (hasMark && mark.State != MarkState.Dead)
					known.Marks.Remove(id);
				continue;
			}

			bool ghost = hasMark && mark.State == MarkState.Parked;

			if (!IsAlive(enemy))
			{
				if (known.HandledDead.Add(id))
				{
					bool sawIt = hasMark && mark.State == MarkState.Spotted;
					bool ourKill = enemy.LastHitBy == team;
					if (sawIt || ourKill)
					{
						known.Marks[id] = new EnemyMark { Id = enemy.Name, Kind = KindOf(enemy).Value, Position = position, State = MarkState.Dead };
						continue;
					}
				}
				if (ghost && LooksAtSpot(spotters, posts, mark.Position))
					known.Marks.Remove(id);
				continue;
			}

			// Revived / reused node: judge its next death afresh.
			known.HandledDead.Remove(id);

			if (enemy.IsVisibleInTree() && IsSeenBy(spotters, posts, enemy))
			{
				known.Marks[id] = new EnemyMark
				{
					Id = enemy.Name,
					Kind = KindOf(enemy).Value,
					Position = position,
					State = MarkState.Spotted,
					Age = hasMark && mark.State == MarkState.Spotted ? mark.Age : 0f,
				};
			}
			else if (hasMark && mark.State == MarkState.Spotted)
			{
				// Out of sight: freeze where it was last seen.
				mark.State = MarkState.Lost;
				mark.Age = 0f;
				known.Marks[id] = mark;
			}
			else if (ghost && LooksAtSpot(spotters, posts, mark.Position))
			{
				// Taken while nobody watched: we only find out when we look where we left it.
				known.Marks.Remove(id);
			}
		}
	}

	/// <summary>Whether a unit of the team has <paramref name="spot"/> in range and in view.</summary>
	private static bool LooksAtSpot(List<TeamEntity> spotters, List<ILookout> posts, Vector2 spot)
	{
		var map = Main3d.Current.Map;
		var aim = new Vector3(spot.X, map.GetTerrainHeight(spot) + AimHeight, spot.Y);
		foreach (var post in posts)
			if (post.SeesPoint(aim))
				return true;
		foreach (var spotter in spotters)
		{
			var from = spotter.GlobalPosition;
			if (!Covers(spotter, aim))
				continue;
			var eye = spotter is Heli ? from : from + Vector3.Up * EyeHeight;
			var exclude = new Godot.Collections.Array<Rid> { spotter.GetRid() };
			if (Sight.CanSeePoint(spotter, eye, aim, exclude))
				return true;
		}
		return false;
	}

	private static bool IsAlive(TeamEntity entity) => !entity.IsInState(TeamEntityStates.TERMINATED);

	private static float RangeOf(TeamEntity spotter) => spotter switch
	{
		Heli => 150f,
		Artillery => 50f,
		_ => 60f, // soldiers and tanks have their own cones: Soldier.SightCovers, Tank.SightCovers
	};

	/// <summary>Full width (degrees) of a vehicle's view cone, centred on its nose (-Z).</summary>
	private static float FovOf(TeamEntity spotter) => spotter switch
	{
		Heli => 180f,
		_ => 90f, // artillery
	};

	/// <summary>
	/// Whether <paramref name="point"/> is where <paramref name="spotter"/> can make it out - nobody
	/// sees all round: a soldier in the cone he is looking with (Soldier.SightCovers - eyes, or
	/// binoculars on a Spot order), a tank in its two (Tank.SightCovers), a heli or gun in its forward cone (FovOf) out to its range (RangeOf).
	/// </summary>
	private static bool Covers(TeamEntity spotter, Vector3 point)
	{
		if (spotter is Soldier soldier)
			return soldier.SightCovers(point);
		if (spotter is Tank tank)
			return tank.SightCovers(point);

		var from = spotter.GlobalPosition;
		var to = new Vector2(point.X - from.X, point.Z - from.Z);
		float range = RangeOf(spotter);
		if (to.LengthSquared() > range * range)
			return false;
		if (to.LengthSquared() < 0.01f)
			return true;

		var nose = -spotter.GlobalBasis.Z;
		var forward = new Vector2(nose.X, nose.Z);
		if (forward.LengthSquared() < 1e-6f) // pointing straight up or down: no facing to go by
			return true;
		return forward.Normalized().Dot(to.Normalized()) >= Mathf.Cos(Mathf.DegToRad(FovOf(spotter) / 2));
	}

	private static bool IsSeenBy(List<TeamEntity> spotters, List<ILookout> posts, TeamEntity enemy)
	{
		foreach (var post in posts)
			if (post.Sees(enemy))
				return true;

		var target = enemy.GlobalPosition;
		var aim = target + Vector3.Up * AimHeight;
		foreach (var spotter in spotters)
		{
			var from = spotter.GlobalPosition;
			if (!Covers(spotter, target))
				continue;

			var eye = spotter is Heli ? from : from + Vector3.Up * EyeHeight;
			var exclude = new Godot.Collections.Array<Rid> { spotter.GetRid() };
			if (Sight.HasLineOfSight(spotter, eye, enemy, aim, exclude))
				return true;
		}
		return false;
	}

	private void SendMarks(long peer, TeamKnowledge known)
	{
		int n = known.Marks.Count;
		var ids = new string[n];
		var kinds = new int[n];
		var positions = new Vector2[n];
		var states = new int[n];
		var ages = new float[n];
		int i = 0;
		foreach (var mark in known.Marks.Values)
		{
			ids[i] = mark.Id;
			kinds[i] = (int)mark.Kind;
			positions[i] = mark.Position;
			states[i] = (int)mark.State;
			ages[i] = mark.Age;
			i++;
		}
		RpcId(peer, nameof(ReceiveMarks), ids, kinds, positions, states, ages);
	}

	[Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
	private void ReceiveMarks(string[] ids, int[] kinds, Vector2[] positions, int[] states, float[] ages)
	{
		_received.Clear();
		for (int i = 0; i < ids.Length; i++)
		{
			_received.Add(new EnemyMark
			{
				Id = ids[i],
				Kind = (MarkKind)kinds[i],
				Position = positions[i],
				State = (MarkState)states[i],
				Age = ages[i],
			});
		}
		_receivedAt = Time.GetTicksMsec();
	}
}
