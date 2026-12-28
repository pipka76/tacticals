using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using tacticals.Code.Game;

/// <summary>
/// Capturing the players' bases in a network battle (added by Main3d on both sides). Enemy soldiers
/// on foot within ZONE_RADIUS of a base's flag capture it: one takes CAPTURE_SECONDS, up to
/// MAX_CAPTURERS of them share the work. It doesn't matter whose they are - different teams' add up,
/// and nobody gets anything for it: all that counts is that the base fell, which puts its team out
/// (BattleReferee). One living defender in the zone, on foot or in anything on the ground, holds the
/// capture where it is; with no attacker there it drains in DRAIN_SECONDS.
///
/// The server counts. A player is told about their own base, and about another one only while they
/// have a soldier capturing it. That it has fallen, its owner and those who took it know; anyone else
/// finds out once a soldier of theirs gets there. Shown by BattleOverlay (bar), BattleHud (minimap flags) and Plains (zone, flag).
/// </summary>
public partial class BaseCapture : Node
{
	public enum State
	{
		/// <summary>Nothing going on, or nothing this player knows of.</summary>
		Quiet,
		Capturing,
		/// <summary>Attackers and defenders both there: it stands still.</summary>
		Held,
		/// <summary>The attackers are gone and it goes back down.</summary>
		Draining,
		Captured,
	}

	public const float ZONE_RADIUS = 25f;
	private const float CAPTURE_SECONDS = 60f;
	private const int MAX_CAPTURERS = 3;
	private const float DRAIN_SECONDS = 30f;
	private const double TICK = 0.25;
	/// <summary>Higher over the ground than this he is flying over the zone, not in it.</summary>
	private const float MAX_HEIGHT = 6f;

	public static BaseCapture Current { get; private set; }

	/// <summary>Each base's capture, in the order of IGameMap.Bases. On the server the truth, on a client what it was told.</summary>
	private readonly List<(State State, float Progress)> _bases = new();
	/// <summary>Server: what each player was told last, so only changes go out.</summary>
	private readonly Dictionary<long, (int[] States, int[] Percents)> _sent = new();
	/// <summary>Server: the teams that know a fallen base has fallen, by base.</summary>
	private readonly Dictionary<int, HashSet<TeamMembership>> _knowFallen = new();
	/// <summary>Server: the teams with a soldier capturing each base, as of the last tick.</summary>
	private HashSet<TeamMembership>[] _capturing = Array.Empty<HashSet<TeamMembership>>();
	private double _tick;

	public override void _Ready()
	{
		Current = this;
	}

	/// <summary>A new battle, or out of it.</summary>
	public void Reset()
	{
		_bases.Clear();
		_sent.Clear();
		_knowFallen.Clear();
		_capturing = Array.Empty<HashSet<TeamMembership>>();
		_tick = 0;
	}

	/// <summary>Capture of base <paramref name="index"/> of IGameMap.Bases: how it goes and how far it is (0-1).</summary>
	public (State State, float Progress) Of(int index) => index < _bases.Count ? _bases[index] : default;

	/// <summary>Server: the team had a base and has lost it (all of them, if players share the team).</summary>
	public bool HasLostBase(TeamMembership team)
	{
		bool any = false;
		var bases = BattleNetwork.Current.HostBases;
		for (int i = 0; i < bases.Count; i++)
		{
			if (bases[i].Team != team)
				continue;
			if (Of(i).State != State.Captured)
				return false;
			any = true;
		}
		return any;
	}

	#region Server

	public override void _Process(double delta)
	{
		var referee = BattleReferee.Current;
		if (referee?.CurrentPhase is not (BattleReferee.Phase.Running or BattleReferee.Phase.Over) || !Multiplayer.IsServer())
			return;

		_tick += delta;
		if (_tick < TICK)
			return;
		float passed = (float)_tick;
		_tick = 0;

		var map = Main3d.Current.Map;
		if (map == null)
			return;

		var bases = BattleNetwork.Current.HostBases;
		while (_bases.Count < bases.Count)
			_bases.Add(default);

		var soldiers = SoldiersOnGround(map);
		var capturing = new HashSet<TeamMembership>[bases.Count];
		for (int i = 0; i < bases.Count; i++)
		{
			capturing[i] = new HashSet<TeamMembership>();
			var home = bases[i];
			if (_knowFallen.TryGetValue(i, out var know))
				know.UnionWith(soldiers.Where(s => s.Position.DistanceTo(home.Position) <= ZONE_RADIUS).Select(s => s.Team));
			// A team that is out neither loses its base again nor takes anyone's.
			if (_bases[i].State == State.Captured || referee.CurrentPhase != BattleReferee.Phase.Running || !referee.IsStanding(home.Team))
				continue;

			int attackers = 0;
			bool defended = false;
			foreach (var (team, position, onFoot) in soldiers)
			{
				if (position.DistanceTo(home.Position) > ZONE_RADIUS)
					continue;
				if (team == home.Team)
					defended = true;
				else if (onFoot && referee.IsStanding(team))
				{
					attackers++;
					capturing[i].Add(team);
				}
			}
			_bases[i] = Advance(_bases[i].Progress, attackers, defended, passed);
			if (_bases[i].State == State.Captured)
			{
				GD.Print($"BaseCapture: the {home.Team} base has fallen");
				_knowFallen[i] = new HashSet<TeamMembership>(capturing[i]) { home.Team };
			}
		}

		_capturing = capturing;
		foreach (var (peer, team) in BattleNetwork.Current.ReadyViewers())
			Tell(peer, team, bases);
	}

	private static (State, float) Advance(float progress, int attackers, bool defended, float passed)
	{
		if (attackers == 0)
		{
			progress = Math.Max(0f, progress - passed / DRAIN_SECONDS);
			return (progress > 0f ? State.Draining : State.Quiet, progress);
		}
		if (defended)
			return (State.Held, progress);

		progress += Math.Min(attackers, MAX_CAPTURERS) * passed / CAPTURE_SECONDS;
		return progress >= 1f ? (State.Captured, 1f) : (State.Capturing, progress);
	}

	/// <summary>Every living soldier not in the air: his team, where he is, and whether he is on his own feet.</summary>
	private static List<(TeamMembership Team, Vector2 Position, bool OnFoot)> SoldiersOnGround(IGameMap map)
	{
		var entities = map.GetEntities().ToList();
		// Those inside something are where it is.
		var carriers = new Dictionary<TeamEntity, TeamEntity>();
		foreach (var carrier in entities)
			foreach (var passenger in carrier.Passengers)
				carriers[passenger] = carrier;

		var result = new List<(TeamMembership, Vector2, bool)>();
		foreach (var entity in entities)
		{
			if (entity is not Soldier || entity.IsInState(TeamEntityStates.TERMINATED) || entity.IsInState(TeamEntityStates.PARACHUTE))
				continue;
			var at = carriers.GetValueOrDefault(entity, entity).GlobalPosition;
			var flat = new Vector2(at.X, at.Z);
			if (at.Y - map.GetTerrainHeight(flat) > MAX_HEIGHT)
				continue;
			result.Add((entity.Team, flat, !entity.IsInState(TeamEntityStates.BOARDED)));
		}
		return result;
	}

	/// <summary>Server: what <paramref name="team"/> may know of a base's capture; Quiet when it knows of none.</summary>
	public (State State, float Progress) KnownTo(TeamMembership team, int index)
	{
		var capture = Of(index);
		bool knows = capture.State == State.Captured
			? _knowFallen.TryGetValue(index, out var know) && know.Contains(team)
			: BattleNetwork.Current.HostBases[index].Team == team || (index < _capturing.Length && _capturing[index].Contains(team));
		return knows ? capture : default;
	}

	/// <summary>Server: a spectator looks through another team's eyes now; their client has forgotten what the last one knew.</summary>
	public void TellAnew(long peer, TeamMembership team)
	{
		_sent.Remove(peer);
		Tell(peer, team, BattleNetwork.Current.HostBases);
	}

	private void Tell(long peer, TeamMembership team, IReadOnlyList<TeamBase> bases)
	{
		var states = new int[bases.Count];
		var percents = new int[bases.Count];
		for (int i = 0; i < bases.Count; i++)
		{
			var (state, progress) = KnownTo(team, i);
			states[i] = (int)state;
			percents[i] = (int)(progress * 100f);
		}
		if (_sent.TryGetValue(peer, out var last) && last.States.SequenceEqual(states) && last.Percents.SequenceEqual(percents))
			return;
		_sent[peer] = (states, percents);
		RpcId(peer, nameof(ReceiveCaptures), states, percents);
	}

	#endregion

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void ReceiveCaptures(int[] states, int[] percents)
	{
		for (int i = 0; i < Math.Min(states.Length, percents.Length); i++)
		{
			var state = (State)states[i];
			bool fell = state == State.Captured && Of(i).State != State.Captured;
			while (_bases.Count <= i)
				_bases.Add(default);
			_bases[i] = (state, percents[i] / 100f);
			if (fell)
				(Main3d.Current.Map as Plains)?.ShowBaseCaptured(i);
		}
	}
}
