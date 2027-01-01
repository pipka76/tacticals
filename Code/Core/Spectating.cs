using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using tacticals.Code.Game;
using tacticals_api_server.Domain.Bots;

/// <summary>
/// Watching a battle without playing in it, to see what the bots are up to. From the menus: the
/// battle's owner picks Watch in BattleMenu, and the API's join ticket says so (ServerAuth). On a game
/// server started by hand a client that connects with <see cref="TICKET"/> is a spectator.
/// It gets what a player gets (BattleNetwork.ReadyViewers), but commands nothing, has no slot, and the
/// battle neither waits for its army nor ends when it leaves.
///
/// It looks through the eyes of one team at a time - its fog of war, marks and units - and may switch;
/// the server decides what that is, as for a player. While only bots play it also sets the speed and
/// pauses: the server really pauses (its tree), a spectator's client stops its clock (TimeScale 0),
/// so the camera, which goes by RealDelta, still flies.
///
/// Added by Main3d under itself on both sides, so the RPCs reach their counterpart. The client part
/// shows itself in SpectatorView; "-- --spectate[=host[:port]]" goes straight to a server started by hand.
/// </summary>
public partial class Spectating : Node
{
	/// <summary>Sent in place of a join ticket. The API never gives this one out, so its battles refuse it.</summary>
	public const string TICKET = "spectate";
	private const string SPECTATE_ARG = "--spectate";
	private const int DEFAULT_PORT = 20000;
	private const double RETRY_SECONDS = 2;
	/// <summary>The speeds a spectator can pick.</summary>
	public static readonly float[] SPEEDS = { 1f, 2f, 5f };

	public static Spectating Current { get; private set; }

	public override void _Ready()
	{
		Current = this;
		_startScale = Engine.TimeScale;
		if (!IsRequested || DisplayServer.GetName() == "headless")
			return;

		Multiplayer.ConnectionFailed += OnConnectionFailed;
		Multiplayer.ServerDisconnected += OnServerDisconnected;
		// Once Main3d and the menus are up.
		CallDeferred(nameof(Connect));
	}

	#region Server

	private class Viewer
	{
		public TeamMembership Team;
		public bool LevelReady;
	}

	private readonly Dictionary<long, Viewer> _viewers = new();
	/// <summary>The speed the server was started with (--time-scale).</summary>
	private double _startScale = 1;

	/// <summary>Server: how many are watching, their level built or not.</summary>
	public int Count => _viewers.Count;

	public IEnumerable<long> Peers => _viewers.Keys;

	public bool IsSpectator(long peer) => _viewers.ContainsKey(peer);

	/// <summary>Server: every spectator whose level is built, with the team they look through the eyes of.</summary>
	public IEnumerable<(long Peer, TeamMembership Team)> Ready()
	{
		foreach (var (peer, viewer) in _viewers)
			if (viewer.LevelReady)
				yield return (peer, viewer.Team);
	}

	public void Join(long peer)
	{
		_viewers[peer] = new Viewer();
		GD.Print($"Spectating: peer {peer} watches");
	}

	/// <summary>Server: the peer is gone; false if it was no spectator.</summary>
	public bool Leave(long peer)
	{
		if (!_viewers.Remove(peer))
			return false;
		GD.Print($"Spectating: peer {peer} stopped watching");
		// Nobody left to let it go on.
		if (_viewers.Count == 0)
			ResetTime();
		return true;
	}

	public void SetView(long peer, TeamMembership team) => _viewers[peer].Team = team;

	public bool OnLevelReady(long peer, out TeamMembership team)
	{
		team = TeamMembership.NEUTRAL;
		if (!_viewers.TryGetValue(peer, out var viewer))
			return false;
		viewer.LevelReady = true;
		team = viewer.Team;
		SendTime();
		return true;
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void RequestView(int team)
	{
		long peer = Multiplayer.GetRemoteSenderId();
		var picked = (TeamMembership)team;
		if (!Multiplayer.IsServer() || !_viewers.TryGetValue(peer, out var viewer) || !viewer.LevelReady
			|| BattleNetwork.Current.HostBases.All(b => b.Team != picked))
			return;

		viewer.Team = picked;
		// First, so that what the new team knows comes to a client that has forgotten the old one's.
		RpcId(peer, nameof(ReceiveView), team);
		BaseCapture.Current.TellAnew(peer, picked);
		Spotting.Current.SendNow(peer, picked);
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void RequestTime(float scale, bool paused)
	{
		if (!Multiplayer.IsServer() || !_viewers.ContainsKey(Multiplayer.GetRemoteSenderId())
			|| BattleNetwork.Current.HasPeople || !SPEEDS.Contains(scale))
			return;
		SetTime(scale, paused);
	}

	/// <summary>Server: back to the speed it was started with, running.</summary>
	public void ResetTime() => SetTime(_startScale, false);

	private void SetTime(double scale, bool paused)
	{
		if (Engine.TimeScale != scale || GetTree().Paused != paused)
			GD.Print($"Spectating: speed {scale}{(paused ? ", paused" : "")}");
		Engine.TimeScale = scale;
		GetTree().Paused = paused;
		SendTime();
	}

	private void SendTime()
	{
		foreach (var (peer, _) in Ready())
			RpcId(peer, nameof(ReceiveTime), (float)Engine.TimeScale, GetTree().Paused, !BattleNetwork.Current.HasPeople);
	}

	/// <summary>Server: a bot's order that was carried out, for those who look through its team's eyes.</summary>
	public void ShowOrder(TeamMembership team, BotOrder order)
	{
		if (_viewers.Count == 0 || Main3d.Current.Map == null)
			return;

		var units = order.Units.Select(BattleCommands.FindForBot).Where(u => u != null).ToList();
		// The whole team's order: it names no units.
		bool fire = order.Kind == BotOrderKind.Fire;
		if (units.Count == 0 && !fire)
			return;

		Vector2 spot;
		if (order.Kind is BotOrderKind.Board or BotOrderKind.Arm || order.Points.Count == 0)
		{
			if (BattleCommands.FindForBot(order.Target) is not { } target)
				return;
			spot = new Vector2(target.GlobalPosition.X, target.GlobalPosition.Z);
		}
		else
		{
			// Where a route ends; of the others, the one point that counts.
			var point = order.Kind is BotOrderKind.Move or BotOrderKind.Patrol ? order.Points[^1] : order.Points[0];
			spot = new Vector2(point.X, point.Y);
		}

		var who = fire ? "Artillery" : string.Join(", ", units.GroupBy(u => u is BrowningTurret ? "Turret" : Spotting.KindOf(u)?.ToString() ?? "Unit")
			.Select(g => g.Count() == 1 ? g.Key : $"{g.Count()} × {g.Key.ToLower()}"));
		var names = units.Select(u => u.Name.ToString()).ToArray();
		foreach (var (peer, seenAs) in Ready())
			if (seenAs == team)
				RpcId(peer, nameof(ReceiveOrder), (int)team, (int)order.Kind, who, names, spot);
	}

	/// <summary>Server: a team is out while the others fight on.</summary>
	public void ShowOut(TeamMembership team)
	{
		foreach (var (peer, _) in Ready())
			RpcId(peer, nameof(ReceiveOut), (int)team);
	}

	#endregion

	#region Client

	/// <summary>Started with --spectate: no login, no menus.</summary>
	public static bool IsRequested { get; } = SpectateArg() != null;

	/// <summary>This client is in a battle's level, watching.</summary>
	public static bool IsSpectating => Current?._team != null;

	private TeamMembership? _team;
	private SpectatorView _view;
	private ulong _frameAt;
	private double _frameSeconds;

	/// <summary>The team whose eyes we look through.</summary>
	public TeamMembership Team => _team ?? TeamMembership.NEUTRAL;
	public float Speed { get; private set; } = 1f;
	public bool IsPaused { get; private set; }
	/// <summary>Speed and pause are ours to set: only bots play.</summary>
	public bool MaySetTime { get; private set; }
	public bool ShowsOrders { get; private set; } = true;

	/// <summary>The mouse is over a line of the order feed: as over a notification, the view must not turn.</summary>
	public bool IsPointerOverFeed => IsSpectating && _view.IsPointerOverFeed;

	/// <summary>
	/// Seconds the frame really took, for what must not follow the battle's speed (the camera, the fog
	/// clearing after a switch): <paramref name="delta"/> itself unless spectating.
	/// </summary>
	public static double RealDelta(double delta) => IsSpectating ? Current._frameSeconds : delta;

	private static string SpectateArg() =>
		OS.GetCmdlineUserArgs().FirstOrDefault(a => a == SPECTATE_ARG || a.StartsWith(SPECTATE_ARG + "="));

	private void Connect()
	{
		if (_view == null)
		{
			Main3d.Current.HideMenus();
			AddView();
			BattleNetwork.Current.MapReceived += _ => _view.ShowStatus("Waiting for the battle to begin...");
		}

		var (host, port) = Address();
		_view.ShowStatus($"Connecting to {host}:{port}...");
		Main3d.Current.JoinServer(host, port, TICKET);
	}

	private void AddView()
	{
		_view = new SpectatorView { Name = "SpectatorView" };
		var layer = Main3d.Current.GetNode("CanvasLayer");
		layer.AddChild(_view);
		// Over the HUD, under the result.
		layer.MoveChild(_view, BattleHud.Current.GetIndex() + 1);
	}

	private static (string Host, int Port) Address()
	{
		var parts = SpectateArg().Substring(SPECTATE_ARG.Length).TrimStart('=').Split(':');
		return (parts[0].Length > 0 ? parts[0] : "127.0.0.1",
			parts.Length > 1 && int.TryParse(parts[1], out int port) ? port : DEFAULT_PORT);
	}

	/// <summary>The server may not be up yet: keeps trying.</summary>
	private void OnConnectionFailed()
	{
		Main3d.Current.LeaveServer();
		_view.ShowStatus("No battle to watch there yet, or it takes no spectators. Trying again...");
		GetTree().CreateTimer(RETRY_SECONDS).Timeout += Connect;
	}

	private void OnServerDisconnected()
	{
		// In the battle, BattleNetwork handles it.
		if (_team == null && _view.Visible)
			OnConnectionFailed();
	}

	/// <summary>Client: the level is built; before our Player goes into it.</summary>
	public void Begin(TeamMembership team)
	{
		_team = team;
		if (_view == null)
			AddView();
		_view.Begin();
	}

	/// <summary>Client: out of the battle.</summary>
	public void End()
	{
		if (_team == null)
			return;
		_team = null;
		Speed = 1f;
		IsPaused = MaySetTime = false;
		Engine.TimeScale = 1;
		_view.End();
	}

	public void PickTeam(TeamMembership team)
	{
		if (team != _team)
			RpcId(1, nameof(RequestView), (int)team);
	}

	public void PickSpeed(float speed) => AskTime(speed, false);

	public void TogglePause() => AskTime(SPEEDS.Contains(Speed) ? Speed : 1f, !IsPaused);

	private void AskTime(float speed, bool paused)
	{
		if (MaySetTime)
			RpcId(1, nameof(RequestTime), speed, paused);
	}

	public void ToggleOrders() => ShowsOrders = !ShowsOrders;

	public override void _Process(double delta)
	{
		var now = Time.GetTicksUsec();
		// A long hitch shouldn't fling the camera.
		_frameSeconds = Math.Min((now - _frameAt) / 1e6, 0.1);
		_frameAt = now;
	}

	public override void _UnhandledKeyInput(InputEvent @event)
	{
		if (!IsSpectating || BattleReferee.Current.CurrentPhase == BattleReferee.Phase.Over
			|| @event is not InputEventKey { Pressed: true, Echo: false } key)
			return;

		int speed = Array.IndexOf(SPEEDS, Speed);
		switch (key.PhysicalKeycode)
		{
			case Key.Key1 or Key.Key2 or Key.Key3 or Key.Key4:
				var teams = _view.Teams;
				int index = (int)(key.PhysicalKeycode - Key.Key1);
				if (index < teams.Count)
					PickTeam(teams[index]);
				break;
			case Key.Space:
				TogglePause();
				break;
			case Key.Comma:
				PickSpeed(SPEEDS[Math.Max(speed - 1, 0)]);
				break;
			case Key.Period:
				PickSpeed(SPEEDS[Math.Min(speed + 1, SPEEDS.Length - 1)]);
				break;
			case Key.O:
				ToggleOrders();
				break;
		}
	}

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void ReceiveView(int team)
	{
		if (!IsSpectating || Main3d.Current.Map is not Plains level)
			return;
		_team = (TeamMembership)team;
		BattleHud.Current.SetTeam(Team);
		FogOfWar.Current?.SetTeam(Team);
		// What the last team knew of the captures goes, off the flags too; the new one's follows.
		BaseCapture.Current.Reset();
		level.SetBases(level.Bases.ToList());
		_view.OnTeamChanged();
	}

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void ReceiveTime(float scale, bool paused, bool mayset)
	{
		if (!IsSpectating)
			return;
		Speed = scale;
		IsPaused = paused;
		MaySetTime = mayset;
		// Nothing is simulated here, but shots, effects and animations keep the battle's time.
		Engine.TimeScale = paused ? 0 : scale;
	}

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void ReceiveOrder(int team, int kind, string who, string[] units, Vector2 spot)
	{
		if (IsSpectating && (TeamMembership)team == _team)
			_view.OnOrder((BotOrderKind)kind, who, units, spot);
	}

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void ReceiveOut(int team)
	{
		if (IsSpectating)
			_view.OnOut((TeamMembership)team);
	}

	#endregion
}
