using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using tacticals.Code.Game;
using tacticals_api_server.Domain.Bots;

/// <summary>
/// What someone watching a battle has on screen besides the HUD (Spectating, which adds it): the bar
/// at the bottom (whose eyes, speed, order lines), the feed of the bot's orders on the left, and the
/// orders drawn over the battlefield. The lines are what each unit still has ahead of it, from its
/// synced route, not what it was once told: one that arrived, or gave up, has none. BattleHud draws
/// the same routes on the map (<see cref="Routes"/>).
/// </summary>
public partial class SpectatorView : Control
{
	private static readonly Color MoveColor = Colors.Cyan;
	private static readonly Color PatrolColor = new(0.8f, 0.3f, 1f);
	private static readonly Color BoardColor = new(1f, 0.85f, 0.3f);
	private static readonly Color FireColor = new(1f, 0.35f, 0.15f);
	private const float LINE_WIDTH = 2f;
	private const float LINE_ALPHA = 0.7f;
	/// <summary>A long leg gets a point on the ground this often, metres, so it follows the hills.</summary>
	private const float GROUND_STEP = 30f;
	/// <summary>Nearer than this to its circuit a patrolling unit is on it, metres.</summary>
	private const float OFF_CIRCUIT = 5f;
	private const float FIRE_MARK_SECONDS = 10f;
	private const float FIRE_MARK_RADIUS = 10f;
	private const int FEED_LINES = 12;

	private PanelContainer _bar;
	private HBoxContainer _teamButtons;
	private readonly List<(TeamMembership Team, Button Button)> _teams = new();
	private Button _pause;
	private readonly List<(float Speed, Button Button)> _speeds = new();
	private Button _ordersButton;
	private PanelContainer _statusPanel;
	private Label _status;
	private NotificationFeed _feed;
	private Control _lines;

	private readonly List<(Vector3[] Points, bool Loop)> _routes = new();
	/// <summary>Where the soldiers told to board something go, by name.</summary>
	private readonly Dictionary<string, Vector2> _boarding = new();
	private readonly List<(Vector2 Spot, float Left)> _fire = new();

	/// <summary>The teams in the battle, in the order of their buttons.</summary>
	public IReadOnlyList<TeamMembership> Teams => _teams.Select(t => t.Team).ToList();

	public bool IsPointerOverFeed => _feed.IsPointerOver;

	/// <summary>The routes of the watched team's units, as they are now; none while the order lines are off.</summary>
	public IReadOnlyList<(Vector3[] Points, bool Loop)> Routes => _routes;

	public static SpectatorView Current { get; private set; }

	public override void _Ready()
	{
		Current = this;
		SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
		MouseFilter = MouseFilterEnum.Ignore;

		_lines = new Control { Name = "Lines", MouseFilter = MouseFilterEnum.Ignore };
		AddChild(_lines);
		_lines.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
		_lines.Draw += DrawOrders;

		// Under the banner's place, clear of the left edge that turns the camera.
		_feed = new NotificationFeed
		{
			Name = "Orders", MaxLines = FEED_LINES, AlignLeft = true, Silent = true, MouseFilter = MouseFilterEnum.Ignore,
		};
		AddChild(_feed);
		_feed.Position = new Vector2(16f, 16f);

		_statusPanel = Panel("Status");
		_status = new Label { HorizontalAlignment = HorizontalAlignment.Center };
		_statusPanel.AddChild(_status);
		_statusPanel.SetAnchorsAndOffsetsPreset(LayoutPreset.Center);

		_bar = Panel("Bar");
		var row = new HBoxContainer();
		row.AddThemeConstantOverride("separation", 6);
		_bar.AddChild(row);
		_teamButtons = new HBoxContainer();
		row.AddChild(_teamButtons);
		row.AddChild(new VSeparator());
		_pause = AddButton(row, "Pause", "Space", () => Spectating.Current.TogglePause());
		foreach (var speed in Spectating.SPEEDS)
			_speeds.Add((speed, AddButton(row, $"{speed:0}x", ", slower  . faster", () => Spectating.Current.PickSpeed(speed))));
		row.AddChild(new VSeparator());
		_ordersButton = AddButton(row, "Orders", "O", () => Spectating.Current.ToggleOrders());
		row.AddChild(new VSeparator());
		AddButton(row, "Leave", "", () => BattleNetwork.Current.LeaveBattle()).ToggleMode = false;
		_bar.Hide();
	}

	private PanelContainer Panel(string name)
	{
		var panel = new PanelContainer
		{
			// The menus' look for the panels only: the feed keeps the HUD's, like the other one.
			Name = name, Theme = GD.Load<Theme>("res://Assets/UI/Theme/FieldTabs.tres"), ThemeTypeVariation = "GlassPanel",
			GrowHorizontal = GrowDirection.Both, GrowVertical = GrowDirection.Begin,
		};
		AddChild(panel);
		return panel;
	}

	private static Button AddButton(Container into, string text, string keys, Action pressed)
	{
		var button = new Button
		{
			Text = text, TooltipText = keys, ToggleMode = true, ThemeTypeVariation = "TabButton",
			// Never takes keyboard focus: Space (pause) would press it.
			FocusMode = FocusModeEnum.None,
		};
		button.Pressed += pressed;
		into.AddChild(button);
		return button;
	}

	/// <summary>Before the battle: what we are waiting for, in the middle of the screen.</summary>
	public void ShowStatus(string text)
	{
		_status.Text = text;
		_statusPanel.Show();
		Show();
	}

	public void Begin()
	{
		_statusPanel.Hide();
		foreach (var (_, button) in _teams)
			button.QueueFree();
		_teams.Clear();
		foreach (var team in Main3d.Current.Map.Bases.Select(b => b.Team).Distinct())
		{
			var name = team.ToString();
			_teams.Add((team, AddButton(_teamButtons, name[..1] + name[1..].ToLower(), $"{_teams.Count + 1}",
				() => Spectating.Current.PickTeam(team))));
		}
		_bar.Show();
		_bar.ResetSize();
		_bar.SetAnchorsAndOffsetsPreset(LayoutPreset.CenterBottom, LayoutPresetMode.Minsize, 16);
		Show();
	}

	public void End()
	{
		OnTeamChanged();
		_bar.Hide();
		Hide();
	}

	/// <summary>The orders shown were another bot's.</summary>
	public void OnTeamChanged()
	{
		_feed.Clear();
		_boarding.Clear();
		_fire.Clear();
		_routes.Clear();
	}

	public void OnOrder(BotOrderKind kind, string who, string[] units, Vector2 spot)
	{
		foreach (var unit in units)
			_boarding.Remove(unit);
		if (kind == BotOrderKind.Board)
			foreach (var unit in units)
				_boarding[unit] = spot;
		else if (kind == BotOrderKind.Fire)
			_fire.Add((spot, FIRE_MARK_SECONDS));

		var hud = BattleHud.Current;
		var (icon, color) = kind switch
		{
			BotOrderKind.Move => (hud.MoveIcon, MoveColor),
			BotOrderKind.Patrol => (hud.PatrolIcon, PatrolColor),
			BotOrderKind.Board => (hud.BoardIcon, BoardColor),
			BotOrderKind.Exit => (hud.ExitIcon, BoardColor),
			BotOrderKind.Fire => (hud.FireIcon, FireColor),
			BotOrderKind.Deploy => (hud.DeployIcon, MoveColor),
			BotOrderKind.Land => (hud.LandIcon, MoveColor),
			BotOrderKind.Arm or BotOrderKind.Build => (hud.BuildIcon, BoardColor),
			_ => (hud.SpotIcon, Colors.White),
		};
		_feed.Push(icon, $"{who}: {kind.ToString().ToLower()}", color, spot);
	}

	public void OnOut(TeamMembership team) =>
		_feed.Push(BattleHud.Current.SkullIcon, $"{team} is out", BattleHud.Current.TeamColor(team));

	public override void _Process(double delta)
	{
		_routes.Clear();
		var spectating = Spectating.Current;
		if (!Visible || !Spectating.IsSpectating)
			return;

		foreach (var (team, button) in _teams)
			button.SetPressedNoSignal(team == spectating.Team);
		_pause.Text = spectating.IsPaused ? "Paused" : "Pause";
		_pause.SetPressedNoSignal(spectating.IsPaused);
		_pause.Disabled = !spectating.MaySetTime;
		foreach (var (speed, button) in _speeds)
		{
			button.SetPressedNoSignal(speed == spectating.Speed);
			button.Disabled = !spectating.MaySetTime;
		}
		_ordersButton.SetPressedNoSignal(spectating.ShowsOrders);
		_feed.Visible = spectating.ShowsOrders;

		for (int i = _fire.Count - 1; i >= 0; i--)
		{
			_fire[i] = _fire[i] with { Left = _fire[i].Left - (float)delta };
			if (_fire[i].Left <= 0f)
				_fire.RemoveAt(i);
		}

		if (spectating.ShowsOrders)
			CollectRoutes(spectating.Team);
		_lines.QueueRedraw();
	}

	private void CollectRoutes(TeamMembership team)
	{
		var map = Main3d.Current.Map;
		if (map == null)
			return;
		foreach (var entity in map.Entities)
		{
			if (entity is not MovableTeamEntity unit || !unit.IsMemberOf(team) || !unit.IsVisibleInTree()
				|| unit.IsInState(TeamEntityStates.TERMINATED))
				continue;

			var at = unit.GlobalPosition;
			var move = unit.NetMovePath;
			var patrol = unit.NetPatrolPath;
			if (move.Length > 0)
				_routes.Add((move.Prepend(at).Select(p => OnGround(map, p)).ToArray(), false));
			else if (patrol.Length > 0)
			{
				// The way onto the circuit too: it says whose it is. Nothing to see once he is on it.
				var near = NearestOn(patrol, at);
				if (new Vector2(near.X - at.X, near.Z - at.Z).Length() > OFF_CIRCUIT)
					_routes.Add((new[] { OnGround(map, at), OnGround(map, near) }, false));
				if (patrol.Length > 1)
					_routes.Add((patrol.Select(p => OnGround(map, p)).ToArray(), true));
			}
			else if (unit.IsInState(TeamEntityStates.BOARDING) && _boarding.TryGetValue(unit.NameText, out var target))
				_routes.Add((new[] { OnGround(map, at), OnGround(map, new Vector3(target.X, 0f, target.Y)) }, false));
		}
	}

	private static Vector3 OnGround(IGameMap map, Vector3 p) => p with { Y = map.GetTerrainHeight(new Vector2(p.X, p.Z)) };

	private static Vector3 NearestOn(Vector3[] circuit, Vector3 to)
	{
		to.Y = 0f;
		var best = circuit[0];
		for (int i = 0; i < circuit.Length; i++)
		{
			var p = Geometry3D.GetClosestPointToSegment(to, circuit[i], circuit[(i + 1) % circuit.Length]);
			if (p.DistanceSquaredTo(to) < best.DistanceSquaredTo(to))
				best = p;
		}
		return best;
	}

	private void DrawOrders()
	{
		var map = Main3d.Current.Map;
		var camera = GetViewport().GetCamera3D();
		// The big map draws them itself.
		if (map == null || camera == null || !Spectating.Current.ShowsOrders || BattleHud.Current.IsMapOpen)
			return;

		foreach (var (points, loop) in _routes)
		{
			var color = new Color(loop ? PatrolColor : MoveColor, LINE_ALPHA);
			for (int i = 0; i < (loop ? points.Length : points.Length - 1); i++)
				DrawLeg(map, camera, points[i], points[(i + 1) % points.Length], color);
			if (!loop && !camera.IsPositionBehind(points[^1]))
				_lines.DrawCircle(camera.UnprojectPosition(points[^1]), LINE_WIDTH * 2f, color);
		}

		foreach (var (spot, left) in _fire)
		{
			var color = new Color(FireColor, Mathf.Min(left, 1f));
			const int sides = 24;
			for (int i = 0; i < sides; i++)
				DrawLeg(map, camera, Around(i), Around(i + 1), color);

			Vector3 Around(int i)
			{
				var p = spot + Vector2.FromAngle(i * Mathf.Tau / sides) * FIRE_MARK_RADIUS;
				return new Vector3(p.X, map.GetTerrainHeight(p), p.Y);
			}
		}
	}

	private void DrawLeg(IGameMap map, Camera3D camera, Vector3 from, Vector3 to, Color color)
	{
		int steps = Math.Max(1, Mathf.CeilToInt(from.DistanceTo(to) / GROUND_STEP));
		var last = from;
		for (int i = 1; i <= steps; i++)
		{
			var next = i == steps ? to : OnGround(map, from.Lerp(to, i / (float)steps));
			// One half behind the camera would come out mirrored; a short step is no loss.
			if (!camera.IsPositionBehind(last) && !camera.IsPositionBehind(next))
				_lines.DrawLine(camera.UnprojectPosition(last), camera.UnprojectPosition(next), color, LINE_WIDTH, true);
			last = next;
		}
	}
}
