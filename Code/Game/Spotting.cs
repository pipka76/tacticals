using System.Collections.Generic;
using Godot;
using tacticals.Code.Game;

/// <summary>
/// What each team knows about its enemies, for the minimap (War Thunder style). The game server
/// (or the offline game) decides it, so a client never learns more than its team saw:
/// - Spotted: some unit of the team has the enemy in its view cone, range and line of sight; the
///   mark follows it. Nobody sees all round: a vehicle looks ahead of its nose (FovOf / RangeOf), a
///   soldier in the cone he looks for enemies with (Soldier.SightCovers), and on a Spot order instead
///   in his binoculars' cone, narrower and much further.
///   A manned tower or turret (ILookout) spots with its own view - slits or barrel arc, its range -
///   in place of the soldier manning it. Whoever is fighting an enemy sees it (TeamEntity.IsEngaging). A tank, gun, turret or rifle that fires is heard (OnShot) and
///   Spotted for HeardSeconds, seen or not.
/// - Lost: no one sees it any more; the mark stays frozen where it was last seen, for LostSeconds.
///   If the enemy dies out of sight, nothing changes - the team couldn't know.
/// - Dead: the team saw it die, or landed the killing hit (TeamEntity.LastHitBy); a skull for
///   DeadSeconds.
/// - Parked: one of the team's own vehicles standing empty (TeamEntity.Owner). Where the team
///   believes it is: if the enemy takes it out of sight, the mark stays put as a ghost until one of
///   the team's units looks at that spot again (or sees the vehicle elsewhere, as an enemy).
/// Hostility is by ownership (TeamEntity.IsHostileTo), not crew: an enemy's empty vehicle is
/// spotted, lost and killed like a manned one - nobody can tell a decoy from afar.
/// It also decides what each team's players have on their battlefield at all (UpdateShown), the fog of
/// war: the server spawns a unit only to those (BattleNetwork.ShowUnits), offline it is just not drawn
/// (TeamEntity.SetFogged). FogOfWar draws the fog on the ground from the same view cones.
/// The server sends every player the marks of their team every tick. Added by Main3d under itself
/// on both sides, so the RPC reaches its counterpart.
/// </summary>
public partial class Spotting : Node
{
	public static Spotting Current { get; private set; }

	public const float LostSeconds = 60f;
	public const float DeadSeconds = 6f;
	/// <summary>How long a shot heard keeps whoever fired it Spotted; after that the mark is Lost as usual.</summary>
	public const float HeardSeconds = 1f;
	/// <summary>How far beyond its own reach a unit is still alerted by a spotted enemy: it turns towards it, ready for when it comes near.</summary>
	public const float AlertMargin = 20f;
	private const float TickSeconds = 0.25f;
	private const float EyeHeight = 1.5f;
	private const float AimHeight = 1.2f;
	/// <summary>
	/// How long an enemy out of sight is still shown on the battlefield (its mark is Lost at once):
	/// the view cones sweep, and it would flicker otherwise.
	/// </summary>
	public const float ShownLinger = 2f;
	/// <summary>
	/// Anything this close to a unit is shown to its player, whichever way it looks - the fog of war is
	/// clear there too - but not through smoke. Only shown: it is not Spotted, so nobody turns to it or fires.
	/// </summary>
	public const float NearRadius = 20f;

	/// <summary>Turret is only ever a mark's: the soldier at a turret's gun (KindOf still calls him a Soldier).</summary>
	public enum MarkKind { Soldier, Tank, Heli, Artillery, Turret }
	public enum MarkState { Spotted, Lost, Dead, Parked }

	public struct EnemyMark
	{
		public string Id;
		public MarkKind Kind;
		/// <summary>Whose it was when last seen: the team manning it, an empty vehicle's owner.</summary>
		public TeamMembership Team;
		public Vector2 Position;
		public MarkState State;
		/// <summary>Seconds since the mark entered its state.</summary>
		public float Age;
		/// <summary>In the air when last seen. Server / offline only: clients aren't sent it.</summary>
		public bool IsFlying;
	}

	private class TeamKnowledge
	{
		public readonly Dictionary<ulong, EnemyMark> Marks = new();
		/// <summary>Dead enemies already decided on, so a death is judged once.</summary>
		public readonly HashSet<ulong> HandledDead = new();
		/// <summary>What the team's players have on their battlefield, by seconds since it was last seen.</summary>
		public readonly Dictionary<ulong, float> Shown = new();
		/// <summary>
		/// Things that don't move by themselves (crates, wrecks, structures) stay shown once seen, for
		/// as long as they are where they were seen: this is where.
		/// </summary>
		public readonly Dictionary<ulong, Vector2> Remembered = new();
		/// <summary>Enemies heard firing, by seconds they stay Spotted for it.</summary>
		public readonly Dictionary<ulong, float> Heard = new();
	}

	private static readonly TeamMembership[] Teams = { TeamMembership.BLUE, TeamMembership.RED, TeamMembership.GREEN, TeamMembership.YELLOW };

	// Server / offline.
	private readonly Dictionary<TeamMembership, TeamKnowledge> _knowledge = new();
	private double _tick;
	/// <summary>Who fired since the last tick, and how far it is heard.</summary>
	private readonly Dictionary<ulong, float> _shots = new();
	// Filled anew every tick; kept so that they aren't garbage every tick.
	private readonly List<TeamEntity> _units = new();
	/// <summary>Everyone at a turret's gun this tick: his mark is the turret's.</summary>
	private readonly HashSet<TeamEntity> _gunners = new();
	private readonly HashSet<TeamEntity> _hideable = new();
	private static readonly HashSet<ulong> Present = new();
	private static readonly List<TeamEntity> SeenNow = new();
	private static readonly List<ulong> Ids = new();

	/// <summary>A copy to go through while the original is changed; good until the next one is asked for.</summary>
	private static List<ulong> CopyOf<T>(Dictionary<ulong, T>.KeyCollection keys)
	{
		Ids.Clear();
		foreach (var id in keys)
			Ids.Add(id);
		return Ids;
	}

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

		// At the battle's speed: a spectator may have it paused.
		float since = (Time.GetTicksMsec() - _receivedAt) / 1000f * (float)Engine.TimeScale;
		foreach (var mark in _received)
		{
			var m = mark;
			m.Age += since;
			_view.Add(m);
		}
		return _view;
	}

	/// <summary>Server / offline: whether <paramref name="team"/>'s players have this on their battlefield (the fog of war).</summary>
	public bool IsShown(TeamMembership team, TeamEntity entity) =>
		_knowledge.TryGetValue(team, out var known) && known.Shown.ContainsKey(entity.GetInstanceId());

	/// <summary>The same for a build site: a plan shows to its own team only.</summary>
	public bool IsShown(TeamMembership team, BuildSite site) =>
		_knowledge.TryGetValue(team, out var known) && ShowsSite(team, known, site);

	/// <summary>
	/// Server / offline: a unit of <paramref name="team"/> fires at <paramref name="enemy"/>, which it has in
	/// sight: its players get to see the enemy at once, not with the next tick, so no shot goes at something the
	/// fog of war still hides (someone stepping out of cover just then). It lingers for ShownLinger as usual.
	/// </summary>
	public void ShowTarget(TeamMembership team, TeamEntity enemy)
	{
		if (!Multiplayer.IsServer())
			return;
		if (!KnowledgeOf(team).Shown.TryAdd(enemy.GetInstanceId(), 0f))
			return;

		if (Multiplayer.MultiplayerPeer is ENetMultiplayerPeer && BattleNetwork.Current != null)
		{
			foreach (var (peer, seenAs) in BattleNetwork.Current.ReadyViewers())
				if (seenAs == team)
					BattleNetwork.Current.ShowUnits(peer, new[] { enemy }, _ => true);
		}
		else if (FogOfWar.Current?.Team == team)
			enemy.SetFogged(false);
	}

	/// <summary>Forgets everything, when the level goes away.</summary>
	public void Clear()
	{
		_knowledge.Clear();
		_shots.Clear();
		_received.Clear();
		_tick = 0;
	}

	/// <summary>
	/// Server / offline: <paramref name="shooter"/> fired, heard <paramref name="range"/> metres around:
	/// with the next tick every enemy team with a unit that near has it Spotted for HeardSeconds. It
	/// stays hidden on the battlefield (IsInView), and who fires at it still needs a line of sight.
	/// </summary>
	public void OnShot(TeamEntity shooter, float range)
	{
		if (Multiplayer.IsServer())
			_shots[shooter.GetInstanceId()] = range;
	}

	public override void _PhysicsProcess(double delta)
	{
		if (!Multiplayer.IsServer() || Main3d.Current.Map == null)
			return;

		_tick -= delta;
		if (_tick > 0)
			return;
		_tick = TickSeconds;

		var units = _units;
		units.Clear();
		foreach (var entity in Main3d.Current.Map.Entities)
			if (KindOf(entity).HasValue)
				units.Add(entity);

		_gunners.Clear();
		foreach (var node in GetTree().GetNodesInGroup(EntityGroup.GARRISONS))
			if (node is BrowningTurret turret)
				foreach (var man in turret.Crew)
					_gunners.Add(man);

		var hideable = FindHideable();

		foreach (var team in Teams)
		{
			var known = KnowledgeOf(team);
			var (spotters, posts) = LookoutsOf(GetTree(), team, units);
			Listen(known, units, spotters, posts);
			Update(team, known, units, spotters, posts);
			UpdateShown(team, known, hideable, spotters, posts);
		}
		_shots.Clear();

		if (Multiplayer.MultiplayerPeer is ENetMultiplayerPeer && BattleNetwork.Current != null)
		{
			var sites = FindSites();
			foreach (var (peer, team) in BattleNetwork.Current.ReadyViewers())
				SendTo(peer, team, hideable, sites);
		}
		else if (FogOfWar.Current?.Team is { } mine && _knowledge.TryGetValue(mine, out var ours))
		{
			foreach (var entity in hideable)
				entity.SetFogged(!ours.Shown.ContainsKey(entity.GetInstanceId()));
		}
	}

	/// <summary>Everything the fog of war can hide: crates and structures too.</summary>
	private HashSet<TeamEntity> FindHideable()
	{
		_hideable.Clear();
		foreach (var entity in Main3d.Current.Map.Entities)
			_hideable.Add(entity);
		foreach (var node in GetTree().GetNodesInGroup(EntityGroup.GARRISONS))
			if (node is TeamEntity structure)
				_hideable.Add(structure);
		return _hideable;
	}

	private List<BuildSite> FindSites()
	{
		var sites = new List<BuildSite>();
		foreach (var node in GetTree().GetNodesInGroup(EntityGroup.BUILD_SITES))
			if (node is BuildSite { IsCommitted: true } site)
				sites.Add(site);
		return sites;
	}

	/// <summary>Server: puts what <paramref name="team"/> knows and sees, no more, on a peer's machine.</summary>
	private void SendTo(long peer, TeamMembership team, HashSet<TeamEntity> hideable, List<BuildSite> sites)
	{
		var known = KnowledgeOf(team);
		SendMarks(peer, known);
		BattleNetwork.Current.ShowUnits(peer, hideable, e => known.Shown.ContainsKey(e.GetInstanceId()));
		BattleNetwork.Current.ShowUnits(peer, sites, s => ShowsSite(team, known, s));
	}

	/// <summary>Server: the same at once, not with the next tick - there is none while the battle is paused (Spectating).</summary>
	public void SendNow(long peer, TeamMembership team)
	{
		if (Main3d.Current.Map != null)
			SendTo(peer, team, FindHideable(), FindSites());
	}

	/// <summary>
	/// A plan is its own team's business; once something stands there it shows as that does. Sandbags
	/// are no TeamEntity: the fog leaves them alone, as offline.
	/// </summary>
	private static bool ShowsSite(TeamMembership team, TeamKnowledge known, BuildSite site)
	{
		if (!site.IsUnpacked)
			return site.Team == team;
		return site.Structure is not TeamEntity structure || known.Shown.ContainsKey(structure.GetInstanceId());
	}

	private TeamKnowledge KnowledgeOf(TeamMembership team)
	{
		if (!_knowledge.TryGetValue(team, out var known))
			_knowledge[team] = known = new TeamKnowledge();
		return known;
	}

	/// <summary>Server / offline: <paramref name="team"/> knows where this lies without having looked - a crate its army brought.</summary>
	public void Reveal(TeamMembership team, TeamEntity entity)
	{
		KnowledgeOf(team).Remembered[entity.GetInstanceId()] = Flat(entity);
	}

	/// <summary>
	/// Who looks out for <paramref name="team"/>: its units that can see, and its manned posts, which
	/// see in place of the men in them. Works on a client too (FogOfWar).
	/// </summary>
	public static (List<TeamEntity> Spotters, List<ILookout> Posts) LookoutsOf(SceneTree tree, TeamMembership team, IEnumerable<TeamEntity> units)
	{
		// Posts look out with their own view; whoever mans one sees only through it.
		var posts = new List<ILookout>();
		var watchers = new HashSet<TeamEntity>();
		foreach (var node in tree.GetNodesInGroup(EntityGroup.GARRISONS))
		{
			if (node is not ILookout post || node is not TeamEntity entity || !entity.IsMemberOf(team) || !post.IsWatching)
				continue;
			posts.Add(post);
			watchers.UnionWith(post.Watchers);
		}

		var spotters = new List<TeamEntity>();
		foreach (var unit in units)
			if (KindOf(unit).HasValue && unit.IsMemberOf(team) && IsAlive(unit) && unit.IsVisibleInTree() && !watchers.Contains(unit))
				spotters.Add(unit);
		return (spotters, posts);
	}

	/// <summary>Adds the view cones <paramref name="spotter"/> sees with (what Covers judges by), for the fog of war.</summary>
	public static void AddSightCones(TeamEntity spotter, List<SightCone> into)
	{
		switch (spotter)
		{
			case Soldier soldier:
				soldier.AddSightCones(into);
				break;
			case Tank tank:
				tank.AddSightCones(into);
				break;
			default:
				var eye = spotter is Heli ? spotter.GlobalPosition : spotter.GlobalPosition + Vector3.Up * EyeHeight;
				into.Add(new SightCone(eye, -spotter.GlobalBasis.Z, FovOf(spotter), RangeOf(spotter)));
				break;
		}
	}

	/// <summary>
	/// What the team's players get to see on the battlefield (TeamKnowledge.Shown): their own, whatever
	/// is in view or right beside a unit of theirs (NearRadius), for ShownLinger after that, and things
	/// that lie still where they were last seen.
	/// </summary>
	private static void UpdateShown(TeamMembership team, TeamKnowledge known, HashSet<TeamEntity> entities,
		List<TeamEntity> spotters, List<ILookout> posts)
	{
		var present = Present;
		var seenNow = SeenNow;
		present.Clear();
		seenNow.Clear();
		foreach (var entity in entities)
		{
			var id = entity.GetInstanceId();
			present.Add(id);
			var at = Flat(entity);
			bool ours = entity.IsMemberOf(team) || (entity.IsMemberOf(TeamMembership.NEUTRAL) && entity.Owner == team);
			bool still = !KindOf(entity).HasValue || !IsAlive(entity) || !entity.IsHostileTo(team);

			// Moved, or taken inside something, since it was seen: no longer known to be there.
			if (known.Remembered.TryGetValue(id, out var was) && (!still || !entity.IsVisibleInTree() || was.DistanceTo(at) > 1f))
				known.Remembered.Remove(id);
			bool remembered = known.Remembered.ContainsKey(id);

			if (ours || remembered || (entity.IsVisibleInTree() && IsInView(known, entity, spotters, posts)))
			{
				known.Shown[id] = 0f;
				seenNow.Add(entity);
				if (still && !ours)
					known.Remembered[id] = at;
			}
			else if (known.Shown.TryGetValue(id, out var age))
			{
				if (age + TickSeconds > ShownLinger)
					known.Shown.Remove(id);
				else
					known.Shown[id] = age + TickSeconds;
			}
		}

		// Whoever stands out in the open on something shown (a commander in his hatch, a gun's crew) shows with it.
		foreach (var carrier in seenNow)
		{
			foreach (var man in carrier is ILookout post ? post.Watchers : carrier.Passengers)
				if (GodotObject.IsInstanceValid(man) && man.IsVisibleInTree())
					known.Shown[man.GetInstanceId()] = 0f;
		}

		foreach (var id in CopyOf(known.Shown.Keys))
			if (!present.Contains(id))
				known.Shown.Remove(id);
		foreach (var id in CopyOf(known.Remembered.Keys))
			if (!present.Contains(id))
				known.Remembered.Remove(id);
	}

	private static bool IsInView(TeamKnowledge known, TeamEntity entity, List<TeamEntity> spotters, List<ILookout> posts)
	{
		var at = Flat(entity);
		foreach (var spotter in spotters)
			if (IsNear(spotter))
				return true;
		foreach (var post in posts)
			if (post is TeamEntity structure && IsNear(structure))
				return true;

		// Whatever stands between them - but not through smoke.
		bool IsNear(TeamEntity ours) => Flat(ours).DistanceSquaredTo(at) <= NearRadius * NearRadius
			&& !SmokeScreens.Blocks(ours.GlobalPosition + Vector3.Up * EyeHeight, entity.GlobalPosition + Vector3.Up * AimHeight);

		// A living enemy unit was looked for just now, for its mark - unless that is there for its noise.
		if (!known.Heard.ContainsKey(entity.GetInstanceId()) && known.Marks.TryGetValue(entity.GetInstanceId(), out var mark) && mark.State == MarkState.Spotted)
			return true;
		// A crate is lower than the aim point, so the look goes just over it.
		if (entity is Crate)
			return LooksAt(spotters, posts, entity.GlobalPosition + Vector3.Up * AimHeight);
		return IsSeenBy(spotters, posts, entity);
	}

	private static Vector2 Flat(TeamEntity entity) => new(entity.GlobalPosition.X, entity.GlobalPosition.Z);

	/// <summary>Who of those that fired since the last tick the team hears, whichever side they are on (Update looks at that).</summary>
	private void Listen(TeamKnowledge known, List<TeamEntity> units, List<TeamEntity> spotters, List<ILookout> posts)
	{
		foreach (var id in CopyOf(known.Heard.Keys))
		{
			float left = known.Heard[id] - TickSeconds;
			if (left > 0f)
				known.Heard[id] = left;
			else
				known.Heard.Remove(id);
		}

		if (_shots.Count == 0)
			return;
		foreach (var unit in units)
			if (_shots.TryGetValue(unit.GetInstanceId(), out var range) && IsHeard(Flat(unit), range, spotters, posts))
				known.Heard[unit.GetInstanceId()] = HeardSeconds;
	}

	private static bool IsHeard(Vector2 at, float range, List<TeamEntity> spotters, List<ILookout> posts)
	{
		foreach (var spotter in spotters)
			if (Flat(spotter).DistanceSquaredTo(at) <= range * range)
				return true;
		foreach (var post in posts)
			if (post is TeamEntity structure && Flat(structure).DistanceSquaredTo(at) <= range * range)
				return true;
		return false;
	}

	private void Update(TeamMembership team, TeamKnowledge known, List<TeamEntity> units,
		List<TeamEntity> spotters, List<ILookout> posts)
	{
		// Age what we have; expired marks go.
		foreach (var id in CopyOf(known.Marks.Keys))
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
				known.Marks[id] = new EnemyMark { Id = enemy.NameText, Kind = KindOf(enemy).Value, Team = team, Position = position, State = MarkState.Parked };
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
						known.Marks[id] = new EnemyMark { Id = enemy.NameText, Kind = KindOf(enemy).Value, Team = TeamOf(enemy), Position = position, State = MarkState.Dead };
						continue;
					}
				}
				if (ghost && LooksAtSpot(spotters, posts, mark.Position))
					known.Marks.Remove(id);
				continue;
			}

			// Revived / reused node: judge its next death afresh.
			known.HandledDead.Remove(id);

			// Heard counts for one hidden inside something too: the man firing from a tower.
			if (known.Heard.ContainsKey(id) || (enemy.IsVisibleInTree() && IsSeenBy(spotters, posts, enemy)))
			{
				known.Marks[id] = new EnemyMark
				{
					Id = enemy.NameText,
					Kind = _gunners.Contains(enemy) ? MarkKind.Turret : KindOf(enemy).Value,
					Team = TeamOf(enemy),
					Position = position,
					State = MarkState.Spotted,
					Age = hasMark && mark.State == MarkState.Spotted ? mark.Age : 0f,
					IsFlying = enemy.IsFlying,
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

	/// <summary>Whose an enemy is: the team manning it, or the owner of an empty or wrecked one.</summary>
	private static TeamMembership TeamOf(TeamEntity enemy) =>
		enemy.IsMemberOf(TeamMembership.NEUTRAL) ? enemy.Owner ?? TeamMembership.NEUTRAL : enemy.Team;

	/// <summary>Whether a unit of the team has <paramref name="spot"/> in range and in view.</summary>
	private static bool LooksAtSpot(List<TeamEntity> spotters, List<ILookout> posts, Vector2 spot)
	{
		var map = Main3d.Current.Map;
		return LooksAt(spotters, posts, new Vector3(spot.X, map.GetTerrainHeight(spot) + AimHeight, spot.Y));
	}

	private static bool LooksAt(List<TeamEntity> spotters, List<ILookout> posts, Vector3 aim)
	{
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
		Artillery => 70f,
		_ => 70f, // soldiers and tanks have their own cones: Soldier.SightCovers, Tank.SightCovers
	};

	/// <summary>Full width (degrees) of a vehicle's view cone, centred on its nose (-Z).</summary>
	private static float FovOf(TeamEntity spotter) => spotter switch
	{
		Heli => 150f,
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
			// Whoever fights it sees it, by the sight line he fires along.
			if (spotter.IsEngaging(enemy))
				return true;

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
		var teams = new int[n];
		var positions = new Vector2[n];
		var states = new int[n];
		var ages = new float[n];
		int i = 0;
		foreach (var mark in known.Marks.Values)
		{
			ids[i] = mark.Id;
			kinds[i] = (int)mark.Kind;
			teams[i] = (int)mark.Team;
			positions[i] = mark.Position;
			states[i] = (int)mark.State;
			ages[i] = mark.Age;
			i++;
		}
		RpcId(peer, nameof(ReceiveMarks), ids, kinds, teams, positions, states, ages);
	}

	[Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
	private void ReceiveMarks(string[] ids, int[] kinds, int[] teams, Vector2[] positions, int[] states, float[] ages)
	{
		_received.Clear();
		for (int i = 0; i < ids.Length; i++)
		{
			_received.Add(new EnemyMark
			{
				Id = ids[i],
				Kind = (MarkKind)kinds[i],
				Team = (TeamMembership)teams[i],
				Position = positions[i],
				State = (MarkState)states[i],
				Age = ages[i],
			});
		}
		_receivedAt = Time.GetTicksMsec();
	}
}
