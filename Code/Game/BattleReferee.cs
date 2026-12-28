using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using tacticals.Code.Game;

/// <summary>
/// Runs a network battle from "everyone deployed" to its result; decided on the game server only.
///
/// Start: the armies stand on the map but nobody's orders count until every player has built the
/// level (a faster machine must not get a head start), then a short countdown. A player who takes
/// longer than LOAD_TIMEOUT doesn't hold the others up any more.
/// End: a team is out once it has no living soldier (vehicles don't count, they are nothing without
/// a crew), its base has been captured (BaseCapture) or all its players have been gone for
/// RECONNECT_GRACE. Soldiers it still has stay and defend themselves, but take no orders. The last team left wins; if the
/// last ones go together it is a draw. The result goes to the players and, through
/// ServerLifecycle.FinishBattle, to the API. A battle only one team began is never decided.
///
/// Added by Main3d under itself on both sides, so the RPCs reach their counterpart. A client only
/// holds what the server told it and shows it (BattleOverlay). Offline it stays in Phase.None.
/// </summary>
public partial class BattleReferee : Node
{
	public enum Phase
	{
		/// <summary>No network battle.</summary>
		None,
		/// <summary>Players are still building the level, or the countdown is on: no orders yet.</summary>
		Starting,
		Running,
		/// <summary>Decided (server), or our own team has its result (client).</summary>
		Over,
	}

	public enum Outcome
	{
		Defeat,
		Victory,
		Draw,
		/// <summary>For a spectator: only who won.</summary>
		Watched,
	}

	/// <summary>Why a team is out.</summary>
	public enum OutReason
	{
		NoSoldiers,
		BaseCaptured,
		PlayersLeft,
	}

	private const double LOAD_TIMEOUT = 90;
	private const int COUNTDOWN_SECONDS = 3;
	private const double RECONNECT_GRACE = 60;
	private const double CHECK_INTERVAL = 0.5;
	/// <summary>How long the server stays up after the result, so it reaches everyone.</summary>
	private const double RESULT_LINGER = 5;

	public static BattleReferee Current { get; private set; }

	/// <summary>Client: players with the level built, out of how many, and the seconds left of the countdown (0 while waiting for players).</summary>
	public event Action<int, int, int> StartProgress;
	/// <summary>Client: the battle is on, orders count from now.</summary>
	public event Action Started;
	/// <summary>Client: our team's result, who won (NEUTRAL: nobody, or not decided yet) and, unless we won, why we are out.</summary>
	public event Action<Outcome, TeamMembership, OutReason> ResultReceived;

	public Phase CurrentPhase { get; private set; } = Phase.None;

	/// <summary>Whether players may command their units now. Always offline.</summary>
	public bool AcceptsOrders => CurrentPhase is Phase.None or Phase.Running;

	// Server state.
	/// <summary>Teams that began the battle and are still in it, and for how long all their players have been gone.</summary>
	private readonly Dictionary<TeamMembership, double> _standing = new();
	private readonly Dictionary<TeamMembership, OutReason> _out = new();
	private bool _contested;
	private double _phaseTime;
	private double _checkT;
	/// <summary>Seconds of the countdown left; null until it runs.</summary>
	private double? _countdown;
	private (int Ready, int Expected, int Seconds) _sentProgress;

	public override void _Ready()
	{
		Current = this;
	}

	/// <summary>Server: the team began the battle and isn't out.</summary>
	public bool IsStanding(TeamMembership team) => _standing.ContainsKey(team);

	/// <summary>Server: the team began the battle and has lost it.</summary>
	public bool IsOut(TeamMembership team) => _out.ContainsKey(team);

	#region Server

	/// <summary>Server: every army is on the map and the players are building the level.</summary>
	public void BeginStart(IEnumerable<TeamMembership> teams)
	{
		_standing.Clear();
		_out.Clear();
		foreach (var team in teams)
			_standing[team] = 0;
		_contested = _standing.Count > 1;
		_countdown = null;
		_sentProgress = default;
		BaseCapture.Current.Reset();
		SetPhase(Phase.Starting);
	}

	/// <summary>Server: a player's level is built. Catches up one who came late or came back.</summary>
	public void OnLevelReady(long peer, TeamMembership team)
	{
		if (CurrentPhase == Phase.Starting)
			_sentProgress = default; // Told again to everyone, this one included.
		else if (Spectating.Current.IsSpectator(peer))
		{
			if (CurrentPhase == Phase.Running)
				RpcId(peer, nameof(ReceiveStarted));
		}
		else if (_out.TryGetValue(team, out var reason))
			RpcId(peer, nameof(ReceiveResult), (int)Outcome.Defeat, (int)TeamMembership.NEUTRAL, (int)reason);
		else if (CurrentPhase == Phase.Running)
			RpcId(peer, nameof(ReceiveStarted));
	}

	public override void _Process(double delta)
	{
		// A client's phase is only what the server told it.
		if (CurrentPhase is not (Phase.Starting or Phase.Running) || !Multiplayer.IsServer())
			return;

		_phaseTime += delta;
		if (CurrentPhase == Phase.Starting)
			UpdateStart(delta);
		else
			UpdateRunning(delta);
	}

	private void UpdateStart(double delta)
	{
		var (ready, expected) = BattleNetwork.Current.LoadProgress();
		if (_countdown == null)
		{
			bool late = _phaseTime >= LOAD_TIMEOUT;
			if (ready > 0 && (ready >= expected || late))
			{
				GD.Print($"BattleReferee: {ready}/{expected} players have the level{(late ? ", not waiting any longer" : "")}");
				_countdown = COUNTDOWN_SECONDS;
			}
		}
		else
			_countdown -= delta;

		if (_countdown <= 0)
		{
			SetPhase(Phase.Running);
			GD.Print($"BattleReferee: the battle is on ({string.Join(", ", _standing.Keys)})");
			Rpc(nameof(ReceiveStarted));
			return;
		}

		var progress = (ready, expected, _countdown.HasValue ? (int)Math.Ceiling(_countdown.Value) : 0);
		if (progress == _sentProgress)
			return;
		_sentProgress = progress;
		Rpc(nameof(ReceiveStartProgress), progress.Item1, progress.Item2, progress.Item3);
	}

	private void UpdateRunning(double delta)
	{
		_checkT += delta;
		if (_checkT < CHECK_INTERVAL || !_contested)
			return;
		double passed = _checkT;
		_checkT = 0;

		var map = Main3d.Current.Map;
		if (map == null)
			return;

		var fallen = new List<TeamMembership>();
		foreach (var team in _standing.Keys.ToList())
		{
			_standing[team] = BattleNetwork.Current.HasPlayer(team) ? 0 : _standing[team] + passed;
			// Those inside a vehicle, tower or trench are still among the entities, with their team.
			bool alive = map.GetEntities(team).Any(e => e is Soldier && !e.IsInState(TeamEntityStates.TERMINATED));
			OutReason reason;
			if (!alive)
				reason = OutReason.NoSoldiers;
			else if (BaseCapture.Current.HasLostBase(team))
				reason = OutReason.BaseCaptured;
			else if (_standing[team] >= RECONNECT_GRACE)
				reason = OutReason.PlayersLeft;
			else
				continue;
			GD.Print($"BattleReferee: {team} is out ({reason})");
			fallen.Add(team);
			_out[team] = reason;
		}
		if (fallen.Count == 0)
			return;

		foreach (var team in fallen)
			_standing.Remove(team);

		if (_standing.Count > 1)
		{
			// The others fight on; these have their result already.
			foreach (var team in fallen)
			{
				SendResult(team, Outcome.Defeat, TeamMembership.NEUTRAL);
				Spectating.Current.ShowOut(team);
			}
			return;
		}

		Decide(fallen);
	}

	/// <param name="lastFallen">The teams that went out just now: they drew if nobody is left standing.</param>
	private void Decide(List<TeamMembership> lastFallen)
	{
		double duration = _phaseTime;
		SetPhase(Phase.Over);
		bool draw = _standing.Count == 0;
		var winner = draw ? TeamMembership.NEUTRAL : _standing.Keys.First();
		GD.Print($"BattleReferee: {(draw ? "draw" : $"{winner} wins")} after {duration:0} s");

		foreach (var team in _standing.Keys)
			SendResult(team, Outcome.Victory, winner);
		foreach (var team in _out.Keys)
			SendResult(team, draw && lastFallen.Contains(team) ? Outcome.Draw : Outcome.Defeat, winner);

		foreach (var (peer, _) in Spectating.Current.Ready())
			RpcId(peer, nameof(ReceiveResult), (int)Outcome.Watched, (int)winner, (int)default(OutReason));

		var statistics = JsonSerializer.Serialize(new
		{
			Winner = draw ? null : winner.ToString(),
			Winners = BattleNetwork.Current.ProfilesOf(winner),
			DurationSeconds = (int)duration,
		});
		ServerLifecycle.Current?.FinishBattle(statistics, RESULT_LINGER);
	}

	private void SendResult(TeamMembership team, Outcome outcome, TeamMembership winner)
	{
		foreach (var (peer, peerTeam) in BattleNetwork.Current.ReadyPlayers())
			if (peerTeam == team)
				RpcId(peer, nameof(ReceiveResult), (int)outcome, (int)winner, (int)_out.GetValueOrDefault(team));
	}

	#endregion

	#region Client

	/// <summary>Client: our level is up; the server says when the battle starts.</summary>
	public void WaitForStart()
	{
		BaseCapture.Current.Reset();
		SetPhase(Phase.Starting);
		StartProgress?.Invoke(0, 0, 0);
	}

	/// <summary>Client: out of the battle.</summary>
	public void Reset()
	{
		BaseCapture.Current.Reset();
		SetPhase(Phase.None);
	}

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void ReceiveStartProgress(int ready, int expected, int seconds)
	{
		if (CurrentPhase == Phase.Starting)
			StartProgress?.Invoke(ready, expected, seconds);
	}

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void ReceiveStarted()
	{
		if (CurrentPhase != Phase.Starting)
			return;
		SetPhase(Phase.Running);
		Started?.Invoke();
	}

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void ReceiveResult(int outcome, int winner, int reason)
	{
		// Comes twice to a team that went out before the end: its defeat, then who won.
		if (CurrentPhase == Phase.None)
			return;
		SetPhase(Phase.Over);
		GD.Print($"BattleReferee: {(Outcome)outcome}, winner {(TeamMembership)winner}");
		ResultReceived?.Invoke((Outcome)outcome, (TeamMembership)winner, (OutReason)reason);
	}

	#endregion

	private void SetPhase(Phase phase)
	{
		CurrentPhase = phase;
		_phaseTime = 0;
		_checkT = 0;
	}
}
