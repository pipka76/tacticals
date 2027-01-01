using System.Collections.Generic;
using Godot;
using tacticals.Code.Game;

/// <summary>
/// In-battle GUI, under Main3d's CanvasLayer (so NavigateTo/HideMenus hide it with the menus).
/// Two drawings of the minimap (MinimapView): a small one in the top-right corner, a square 20% of
/// the window wide (MinimapArea's anchors), and a big one in the middle of the screen that the map
/// key opens (BigMap) - the corner one hides while it is open, and the world takes no commands.
/// Both show an icon for each visible unit of the local player's team, a skull for a while where
/// one of its soldiers died, and the enemies its team spotted (Spotting): red while in sight,
/// half-faded where last seen, a red skull where it saw one die or killed it - and its own empty
/// vehicles in faded blue where it believes they stand. Under them all, a flag on our own base
/// (IGameMap.Bases), blinking while it is being captured, and on each enemy base our units have seen.
/// Icons of a kind that overlap are drawn as one with a count (MinimapView); on the big map they
/// can be clicked or boxed to select, and Space / P + click give move / patrol orders (Player).
/// At the bottom in the middle sits the command palette (CommandPalette), always there in a
/// level (waypoints need no selection, and artillery Fire is team-wide):
/// every command in its fixed slot with its number key, the armed one lit, those not every
/// selected unit can take faded out, those without behaviour yet greyed. Player says what to show (SetCommands); a click on an icon picks it like its key.
/// Under the corner map runs the notification feed (NotificationFeed): enemies newly spotted, enemies killed and our vehicles lost.
/// Over the palette runs the row of our idle soldiers and vehicles (UnitStrip), while no big map is open.
/// Over the battlefield it floats the same icons over our units, and what a crate holds over each one
/// we can see (OverheadIcons). The player's waypoints stand on it and on the maps (WaypointMarkers).
/// Layout, icon template and icon textures live in BattleHud.tscn / MinimapView.tscn.
/// </summary>
public partial class BattleHud : Control
{
	public static BattleHud Current { get; private set; }

	[Export] public Texture2D SoldierIcon;
	[Export] public Texture2D TankIcon;
	[Export] public Texture2D HeliIcon;
	[Export] public Texture2D ArtilleryIcon;
	/// <summary>Shown where a soldier died (ours, or an enemy we saw die / killed) for Spotting.DeadSeconds.</summary>
	[Export] public Texture2D SkullIcon;
	/// <summary>Badge beside a soldier of ours coming down under a parachute, on the maps and over him.</summary>
	[Export] public Texture2D ParachuteIcon;
	/// <summary>A base (IGameMap.Bases): in its team's colour (TeamColor), an enemy one once found - under everything else.</summary>
	[Export] public Texture2D FlagIcon;
	/// <summary>The villagers' camp (IGameMap.Camp), known to everyone from the start: PrepareForBattleMenu shows it too.</summary>
	[Export] public Texture2D CampIcon;
	/// <summary>A waypoint the player pinned, on the maps and the battlefield, and the palette button for it.</summary>
	[Export] public Texture2D WaypointIcon;
	[ExportGroup("Command palette")]
	[Export] public Texture2D MoveIcon;
	[Export] public Texture2D PatrolIcon;
	[Export] public Texture2D BoardIcon;
	[Export] public Texture2D ExitIcon;
	[Export] public Texture2D SpotIcon;
	[Export] public Texture2D FireIcon;
	[Export] public Texture2D LandIcon;
	[Export] public Texture2D DeployIcon;
	[Export] public Texture2D BuildIcon;
	[Export] public Texture2D SmokeIcon;
	[Export] public int PaletteSlotSize = 56;
	/// <summary>Commands that have no behaviour yet.</summary>
	[Export] public Color DisabledColor = new(0.6f, 0.6f, 0.6f, 0.45f);
	/// <summary>Commands not every selected unit can take: still in their slot, barely there.</summary>
	[Export] public Color UnavailableColor = new(0.6f, 0.6f, 0.6f, 0.15f);
	[ExportGroup("")]
	/// <summary>Our flag blinks in it while attacked.</summary>
	[Export] public Color AlertColor = new(1f, 1f, 1f);
	[Export] public Color CampColor = new(1f, 0.85f, 0.5f);
	/// <summary>Icon over a crate lying about; one being pulled is in its team's colour.</summary>
	[Export] public Color CrateColor = new(1f, 1f, 1f);
	/// <summary>How far towards white our units' colour goes while they are selected (so they don't group with the unselected ones either).</summary>
	[Export] public float SelectedLightness = 0.65f;
	/// <summary>Opacity of an enemy we lost sight of, at its last seen position.</summary>
	[Export] public float LostAlpha = 0.5f;
	/// <summary>Opacity of our own vehicles standing empty (or where we believe they stand).</summary>
	[Export] public float ParkedAlpha = 0.5f;

	private Control _cornerFrame;
	private MinimapView _cornerMap;
	private NotificationFeed _feed;
	private UnitStrip _units;
	/// <summary>Enemies already announced as spotted, by mark id, for as long as they have a mark.</summary>
	private readonly HashSet<string> _announced = new();
	private readonly HashSet<string> _marked = new();
	/// <summary>Enemies already announced as killed, by mark id, while their skull stands.</summary>
	private readonly HashSet<string> _announcedKills = new();
	private readonly HashSet<string> _killMarks = new();
	/// <summary>Our working vehicles, empty ones too, by instance id, to notice when one is lost.</summary>
	private readonly Dictionary<ulong, TeamEntity> _ours = new();
	private readonly HashSet<string> _parked = new();
	/// <summary>A copy of _ours to go through while taking out of it.</summary>
	private readonly List<KeyValuePair<ulong, TeamEntity>> _oursNow = new();
	private Control _bigMap;
	private MinimapView _bigMapView;
	private TeamMembership? _team;
	/// <summary>A spectator just switched teams: until then (msec) whatever turns up was known already.</summary>
	private ulong _quietUntil;
	private const ulong SWITCH_QUIET_MS = 1000;
	private bool IsQuiet => Time.GetTicksMsec() < _quietUntil;
	/// <summary>The local player's team, while in a level.</summary>
	public TeamMembership? Team => _team;
	/// <summary>A team's colour on the maps, icons and notifications; the same for everyone looking.</summary>
	public Color TeamColor(TeamMembership team) =>
		team == TeamMembership.NEUTRAL ? CrateColor : Soldier.TeamColor(team);

	/// <summary>The palette and the two kinds of waypoint, whatever team we are.</summary>
	private static Color BlueColor => Soldier.TeamColor(TeamMembership.BLUE);
	private static Color RedColor => Soldier.TeamColor(TeamMembership.RED);

	/// <summary>The colour of our own units (for a spectator, of the team watched).</summary>
	public Color OwnColor => TeamColor(_team ?? TeamMembership.BLUE);

	/// <summary>The colour of our own units that are selected.</summary>
	public Color SelectedColor => OwnColor.Lerp(Colors.White, SelectedLightness);

	/// <summary>Enemy bases our units have had in view, by position: they stay on the map.</summary>
	private readonly HashSet<Vector2> _foundBases = new();
	/// <summary>The player's own pins, known to nobody else.</summary>
	private readonly List<(Vector3 World, bool Red)> _waypoints = new();
	private readonly WaypointMarkers _markers = new();
	private const ulong BASE_BLINK_MS = 400;
	private readonly OverheadIcons _overhead = new();
	/// <summary>When each dead soldier was first seen dead (msec), by instance id.</summary>
	private readonly Dictionary<ulong, ulong> _deaths = new();
	private readonly HashSet<ulong> _seenDead = new();
	private readonly List<MinimapView.MapIcon> _icons = new();
	/// <summary>The structures our soldiers man this frame, each drawn with its own icon in place of theirs.</summary>
	private readonly List<TeamEntity> _posts = new();
	private Control _palette;
	private HBoxContainer _paletteSlots;
	/// <summary>What the palette shows now, so it is rebuilt only when that changes.</summary>
	private readonly HashSet<CommandMode> _paletteAvailable = new();
	private CommandMode _paletteArmed = CommandMode.None;
	private bool _paletteShown;
	private bool _paletteWaypointRed;
	/// <summary>Seconds left over the smoke icon, while nobody selected has one ready.</summary>
	private Label _smokeWait;
	private StyleBoxFlat _slotNormal, _slotHover, _slotArmed, _slotArmedRed;

	/// <summary>The mouse is over the command palette, a unit's icon, a notification or the corner map: a click there is not a battlefield click.</summary>
	public bool IsPointerOverControls => IsPointerOverFeed || IsPointerOverUnits || IsPointerOverCornerMap || (Visible && _palette.Visible
		&& _palette.GetGlobalRect().HasPoint(GetViewport().GetMousePosition()));

	/// <summary>The mouse is over a notification under the corner map.</summary>
	public bool IsPointerOverFeed => _feed.IsPointerOver;

	/// <summary>The mouse is over an icon of the unit strip.</summary>
	public bool IsPointerOverUnits => _units.IsPointerOver;

	/// <summary>The mouse is over the corner map, its frame included.</summary>
	public bool IsPointerOverCornerMap => _cornerFrame.IsVisibleInTree()
		&& _cornerFrame.GetGlobalRect().HasPoint(GetViewport().GetMousePosition());

	/// <summary>The big map is open: the mouse belongs to it, not to the battlefield.</summary>
	public bool IsMapOpen => Visible && _bigMap.Visible;

	/// <summary>The big map in the middle of the screen, for whatever reacts to clicks on it.</summary>
	public MinimapView BigMapView => _bigMapView;

	public override void _Ready()
	{
		Current = this;
		_cornerFrame = GetNode<Control>("MinimapArea/MinimapFrame");
		_cornerMap = GetNode<MinimapView>("MinimapArea/MinimapFrame/Margin/Minimap");
		_feed = GetNode<NotificationFeed>("Notifications");
		_units = GetNode<UnitStrip>("Units");
		_cornerFrame.ItemRectChanged += PlaceFeed;
		_cornerMap.GuiInput += OnCornerMapInput;
		_bigMap = GetNode<Control>("BigMap");
		_bigMapView = GetNode<MinimapView>("BigMap/BigMapArea/BigMapFrame/Margin/Map");
		_palette = GetNode<Control>("CommandPalette");
		_paletteSlots = GetNode<HBoxContainer>("CommandPalette/Slots");
		_slotNormal = SlotStyle(new Color(0.12f, 0.12f, 0.12f, 0.85f));
		_slotHover = SlotStyle(new Color(0.25f, 0.25f, 0.25f, 0.9f));
		_slotArmed = SlotStyle(new Color(BlueColor, 0.55f));
		_slotArmedRed = SlotStyle(new Color(RedColor, 0.7f));
		_palette.Visible = false;
	}

	/// <summary>
	/// What the command palette shows: every command in its fixed slot (CommandPalette.ORDER), those
	/// in <paramref name="available"/> usable, <paramref name="armed"/> lit; nothing while
	/// <paramref name="show"/> is false (no level). An armed waypoint button is lit in
	/// the colour of its next pin (<paramref name="waypointRed"/>). Called by Player every frame; only
	/// rebuilds on a change.
	/// </summary>
	public void SetCommands(bool show, IReadOnlySet<CommandMode> available, CommandMode armed, bool waypointRed = false)
	{
		if (show == _paletteShown && armed == _paletteArmed && waypointRed == _paletteWaypointRed && _paletteAvailable.SetEquals(available))
			return;

		_paletteShown = show;
		_paletteArmed = armed;
		_paletteWaypointRed = waypointRed;
		_paletteAvailable.Clear();
		_paletteAvailable.UnionWith(available);

		// Out of the box now, not at the end of the frame, or they'd still count for its size.
		foreach (var child in _paletteSlots.GetChildren())
		{
			_paletteSlots.RemoveChild(child);
			child.QueueFree();
		}
		if (show)
		{
			for (int i = 0; i < CommandPalette.ORDER.Length; i++)
			{
				var mode = CommandPalette.ORDER[i];
				_paletteSlots.AddChild(CreateSlot(i, mode, mode == armed, available.Contains(mode)));
			}
		}
		_palette.Visible = show;
		// The containers settle their minimum sizes later in the frame.
		Callable.From(FitPalette).CallDeferred();
	}

	/// <summary>Counts down on the smoke slot until the selected units can throw again; nothing at 0. Called by Player every frame, after SetCommands.</summary>
	public void SetSmokeWait(float seconds)
	{
		if (_smokeWait != null && IsInstanceValid(_smokeWait))
			_smokeWait.Text = seconds > 0f ? Mathf.CeilToInt(seconds).ToString() : "";
	}

	/// <summary>Shrinks or grows the palette round its slots, back in the bottom middle.</summary>
	private void FitPalette()
	{
		_palette.ResetSize();
		_palette.SetAnchorsAndOffsetsPreset(LayoutPreset.CenterBottom, LayoutPresetMode.Minsize, 16);
	}

	/// <summary>One palette slot: the command's icon, its number key in the corner.</summary>
	private Button CreateSlot(int slot, CommandMode mode, bool armed, bool available)
	{
		bool implemented = CommandPalette.IsImplemented(mode);
		bool enabled = implemented && available;
		var key = CommandPalette.HeldKey(mode);
		// Not for these units at all, or for them but with no behaviour yet: dimmed differently.
		var dim = available ? DisabledColor : UnavailableColor;
		var button = new Button
		{
			CustomMinimumSize = new Vector2(PaletteSlotSize, PaletteSlotSize),
			// Never takes keyboard focus: Space (move) would press it.
			FocusMode = FocusModeEnum.None,
			TooltipText = mode + (key != null ? $" ({CommandPalette.KeyOf(slot)} / {key})" : $" ({CommandPalette.KeyOf(slot)})")
				+ (!implemented ? " - not available yet" : !available ? " - not for the selected units" : ""),
		};
		var lit = mode == CommandMode.Waypoint && _paletteWaypointRed ? _slotArmedRed : _slotArmed;
		if (mode == CommandMode.Waypoint)
			button.TooltipText = $"Waypoint ({CommandPalette.KeyOf(slot)}) - blue, again for red, again to stop. "
				+ "Click the ground or the map (M) to pin one, click a pin to remove it";
		var normal = armed ? lit : _slotNormal;
		button.AddThemeStyleboxOverride("normal", normal);
		button.AddThemeStyleboxOverride("hover", armed ? lit : _slotHover);
		button.AddThemeStyleboxOverride("pressed", _slotArmed);
		button.AddThemeStyleboxOverride("disabled", _slotNormal);
		button.Disabled = !enabled;
		button.Pressed += () =>
		{
			if (PlayerInput.Current != null)
				PlayerInput.Current.PaletteSlotPressed = slot;
		};

		var icon = new TextureRect
		{
			Texture = CommandIcon(mode),
			ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
			StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
			MouseFilter = MouseFilterEnum.Ignore,
			Modulate = !enabled ? dim : armed ? BlueColor.Lerp(Colors.White, SelectedLightness) : BlueColor,
		};
		icon.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
		const int pad = 8;
		icon.OffsetLeft = icon.OffsetTop = pad;
		icon.OffsetRight = icon.OffsetBottom = -pad;
		button.AddChild(icon);

		var number = new Label
		{
			Text = CommandPalette.KeyOf(slot),
			Position = new Vector2(4, 1),
			MouseFilter = MouseFilterEnum.Ignore,
			Modulate = enabled ? Colors.White : dim,
		};
		number.AddThemeFontSizeOverride("font_size", 12);
		number.AddThemeConstantOverride("outline_size", 4);
		number.AddThemeColorOverride("font_outline_color", Colors.Black);
		button.AddChild(number);

		if (mode == CommandMode.Smoke)
		{
			_smokeWait = new Label
			{
				HorizontalAlignment = HorizontalAlignment.Center,
				VerticalAlignment = VerticalAlignment.Center,
				MouseFilter = MouseFilterEnum.Ignore,
			};
			_smokeWait.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
			_smokeWait.AddThemeFontSizeOverride("font_size", 20);
			_smokeWait.AddThemeConstantOverride("outline_size", 6);
			_smokeWait.AddThemeColorOverride("font_outline_color", Colors.Black);
			button.AddChild(_smokeWait);
		}
		return button;
	}

	internal static StyleBoxFlat SlotStyle(Color background)
	{
		var style = new StyleBoxFlat { BgColor = background };
		style.SetCornerRadiusAll(3);
		return style;
	}

	private Texture2D CommandIcon(CommandMode mode) => mode switch
	{
		CommandMode.Move => MoveIcon,
		CommandMode.Patrol => PatrolIcon,
		CommandMode.Board => BoardIcon,
		CommandMode.Exit => ExitIcon,
		CommandMode.Spot => SpotIcon,
		CommandMode.Fire => FireIcon,
		CommandMode.Land => LandIcon,
		CommandMode.Deploy => DeployIcon,
		CommandMode.Build => BuildIcon,
		CommandMode.Smoke => SmokeIcon,
		CommandMode.Waypoint => WaypointIcon,
		_ => null,
	};

	/// <summary>Shows the HUD for a level built from this map (in multiplayer, the one the game server sent).</summary>
	public void Open(MapBlock[][] map)
	{
		var picture = map != null ? ImageTexture.CreateFromImage(Minimap.CreateImage(map)) : null;
		float inset = map != null ? Minimap.MapInset(map) : 0f;
		_cornerMap.SetMap(picture, inset);
		_bigMapView.SetMap(picture, inset);
		SetMapOpen(false);
		Show();
	}

	/// <summary>Keeps the feed right under the corner map, whose height follows the window's width.</summary>
	private void PlaceFeed()
	{
		_feed.OffsetTop = _cornerFrame.GetGlobalRect().End.Y - GlobalPosition.Y + 8f;
		_feed.SetMapWidth(_cornerFrame.Size.X);
	}

	/// <summary>
	/// The local player's team; only its units are drawn on the minimap. A spectator may switch it
	/// (Spectating): what the last team knew is forgotten, and what the new one knows already is no news.
	/// </summary>
	public void SetTeam(TeamMembership team)
	{
		_team = team;
		if (!Spectating.IsSpectating)
			return;

		ForgetTeam();
		_feed.Clear();
		_quietUntil = Time.GetTicksMsec() + SWITCH_QUIET_MS;
	}

	/// <summary>What we have seen and announced as the team we are.</summary>
	private void ForgetTeam()
	{
		_deaths.Clear();
		_foundBases.Clear();
		_announced.Clear();
		_announcedKills.Clear();
		_ours.Clear();
	}

	/// <summary>
	/// A click with the waypoint command, on the big map if it is open, else on the battlefield: takes
	/// away the pin under the mouse, or else pins a new one at <paramref name="world"/> (null for no ground there).
	/// </summary>
	public void ClickWaypoint(Vector2 screen, Vector3? world, bool red)
	{
		if (IsMapOpen ? RemovePinOnMap(screen) : RemovePinOnGround(screen))
			return;
		// The sea round the map is no place for one: the maps couldn't show it.
		var size = Main3d.Current.Map?.WorldSize ?? Vector2.Zero;
		if (world is { } at && new Rect2(Vector2.Zero, size).HasPoint(new Vector2(at.X, at.Z)))
			_waypoints.Add((at, red));
	}

	/// <summary>The colour of a blue or red waypoint.</summary>
	public Color WaypointColor(bool red) => red ? RedColor : BlueColor;

	private bool RemovePinOnGround(Vector2 screen)
	{
		var camera = GetViewport().GetCamera3D();
		int index = camera != null ? WaypointMarkers.IndexAt(camera, _waypoints, screen) : -1;
		if (index >= 0)
			_waypoints.RemoveAt(index);
		return index >= 0;
	}

	private bool RemovePinOnMap(Vector2 screen)
	{
		var local = _bigMapView.ScreenToLocal(screen);
		for (int i = _bigMapView.DrawnIcons.Count - 1; i >= 0; i--)
		{
			var icon = _bigMapView.DrawnIcons[i];
			if (!icon.Members[0].Pin || !icon.Rect.HasPoint(local))
				continue;
			_waypoints.RemoveAll(w => new Vector2(w.World.X, w.World.Z) == icon.Members[0].World);
			return true;
		}
		return false;
	}

	/// <summary>A click on the corner map, with either button, moves the camera to that spot; off the map's own area (the sea ring) it does nothing.</summary>
	private void OnCornerMapInput(InputEvent @event)
	{
		if (@event is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left or MouseButton.Right } click
			&& PlayerInput.Current != null && _cornerMap.MapRect().HasPoint(click.Position))
			PlayerInput.Current.LookAtRequest = _cornerMap.LocalToWorld(click.Position);
	}

	/// <summary>The map key: opens or closes the big map.</summary>
	public void ToggleMap()
	{
		SetMapOpen(!_bigMap.Visible);
	}

	private void SetMapOpen(bool open)
	{
		// The one going out of use keeps nothing on it.
		(open ? _cornerMap : _bigMapView).SetRoutes(null);
		_bigMap.Visible = open;
		_cornerFrame.Visible = !open;
		_feed.Visible = !open;
		_units.Visible = !open;
	}

	public void Close()
	{
		Hide();
		SetMapOpen(false);
		_team = null;
		ForgetTeam();
		_waypoints.Clear();
		_markers.Clear();
		_feed.Clear();
		_units.Clear();
		_overhead.Clear();
		_cornerMap.Clear();
		_bigMapView.Clear();
		SetCommands(false, new HashSet<CommandMode>(), CommandMode.None);
	}

	public override void _Process(double delta)
	{
		if (!Visible)
			return;

		CollectPosts();
		CollectIcons();
		AnnounceEnemies();
		AnnounceLosses();
		UpdateOverheadIcons();
		// Someone watching only has nothing to select.
		if (_team.HasValue && Main3d.Current.Map is { } level && !Spectating.IsSpectating)
			_units.Update(this, _team.Value, level);
		_markers.Update(_waypoints, WaypointIcon, WaypointColor(false), WaypointColor(true));
		var worldSize = Main3d.Current.Map?.WorldSize ?? Vector2.Zero;
		var view = _bigMap.Visible ? _bigMapView : _cornerMap;
		view.Draw(_icons, worldSize);
		view.SetFog(FogOfWar.Current?.Texture);
		// With the debug overlay on, the routes it draws on the battlefield show on the map too.
		var debug = GameDebug.Current;
		view.SetRoutes(debug != null && debug.IsEnabled ? debug.Paths()
			: Spectating.IsSpectating ? SpectatorView.Current.Routes : null);
	}

	/// <summary>The icon of the villagers' camp at <paramref name="camp"/>, for any MinimapView.</summary>
	public MinimapView.MapIcon CampMark(Vector2 camp) =>
		new() { Texture = CampIcon, World = camp, Color = CampColor, Alpha = 1f };

	private void CollectPosts()
	{
		_posts.Clear();
		if (!_team.HasValue)
			return;
		foreach (var node in GetTree().GetNodesInGroup(EntityGroup.GARRISONS))
			if (node is TeamEntity post && post.IsMemberOf(_team.Value) && !post.IsInState(TeamEntityStates.TERMINATED))
				_posts.Add(post);
	}

	/// <summary>Everything the maps show this frame: enemy marks first, so our own units end up on top.</summary>
	private void CollectIcons()
	{
		_icons.Clear();
		_seenDead.Clear();
		var map = Main3d.Current.Map;
		if (!_team.HasValue || map == null)
			return;

		// The enemy's bases have to be found on the battlefield first.
		for (int i = 0; i < map.Bases.Count; i++)
		{
			var b = map.Bases[i];
			bool ours = b.Team == _team.Value;
			if (!ours && FogOfWar.Current?.IsSeen(b.Position) == true)
				_foundBases.Add(b.Position);
			// A spectator watches bots, and those are told where the bases are.
			if (!ours && !_foundBases.Contains(b.Position) && !Spectating.IsSpectating)
				continue;

			var state = BaseCapture.Current.Of(i).State;
			bool attacked = ours && state is BaseCapture.State.Capturing or BaseCapture.State.Held;
			var color = state == BaseCapture.State.Captured ? DisabledColor
				: attacked && Time.GetTicksMsec() / BASE_BLINK_MS % 2 == 0 ? AlertColor
				: TeamColor(b.Team);
			_icons.Add(new MinimapView.MapIcon { Texture = FlagIcon, World = b.Position, Color = color, Alpha = 1f });
		}

		if (map.Camp is { } camp)
			_icons.Add(CampMark(camp));

		// Under the units, so a pin never keeps one from being clicked.
		foreach (var (world, red) in _waypoints)
			_icons.Add(new MinimapView.MapIcon
			{
				Texture = WaypointIcon, World = new Vector2(world.X, world.Z), Color = WaypointColor(red), Alpha = 1f, Pin = true,
			});

		foreach (var mark in Spotting.Current.MarksFor(_team.Value))
		{
			var icon = new MinimapView.MapIcon { World = mark.Position, Color = TeamColor(mark.Team), MarkId = mark.Id };
			switch (mark.State)
			{
				case Spotting.MarkState.Spotted:
					icon.Texture = IconFor(mark.Kind);
					icon.Alpha = 1f;
					break;
				case Spotting.MarkState.Lost:
					icon.Texture = IconFor(mark.Kind);
					icon.Alpha = LostAlpha * FadeOut(Spotting.LostSeconds - mark.Age);
					break;
				case Spotting.MarkState.Dead:
					icon.Texture = SkullIcon;
					icon.Alpha = FadeOut(Spotting.DeadSeconds - mark.Age);
					break;
				case Spotting.MarkState.Parked:
					// Ours, empty: not selectable from the map (nobody in it to command).
					icon.Texture = IconFor(mark.Kind);
					icon.Alpha = ParkedAlpha;
					break;
			}
			_icons.Add(icon);
		}

		foreach (var entity in map.GetEntities(_team.Value))
		{
			var icon = new MinimapView.MapIcon
			{
				World = new Vector2(entity.GlobalPosition.X, entity.GlobalPosition.Z),
				Color = OwnColor,
				Alpha = 1f,
			};
			if (entity is Soldier && entity.IsInState(TeamEntityStates.TERMINATED))
			{
				// A dead soldier stays in the tree, hidden: a skull marks the spot for a while.
				var id = entity.GetInstanceId();
				_seenDead.Add(id);
				var now = Time.GetTicksMsec();
				if (!_deaths.TryGetValue(id, out var diedAt))
					_deaths[id] = diedAt = IsQuiet ? 0 : now;
				float left = Spotting.DeadSeconds - (now - diedAt) / 1000f;
				if (left <= 0f)
					continue;
				icon.Texture = SkullIcon;
				icon.Alpha = FadeOut(left);
			}
			else
			{
				// Whoever is in a vehicle or structure isn't drawn, hidden inside or not: its own icon stands for him.
				if (!entity.IsVisibleInTree() || entity.IsInState(TeamEntityStates.BOARDED))
					continue;
				var kind = Spotting.KindOf(entity);
				if (!kind.HasValue)
					continue;
				icon.Texture = IconFor(kind.Value);
				icon.Badge = BadgeFor(entity);
				icon.Entity = entity;
				if (entity.IsSelected)
					icon.Color = SelectedColor;
			}
			_icons.Add(icon);
		}

		foreach (var post in _posts)
			_icons.Add(new MinimapView.MapIcon
			{
				Texture = PostIcon(post),
				World = new Vector2(post.GlobalPosition.X, post.GlobalPosition.Z),
				Color = IsPostSelected(post) ? SelectedColor : OwnColor,
				Alpha = 1f,
				Entity = post,
			});

		// Forget the dead that are gone from the level.
		if (_deaths.Count > _seenDead.Count)
		{
			var gone = new List<ulong>();
			foreach (var id in _deaths.Keys)
				if (!_seenDead.Contains(id))
					gone.Add(id);
			foreach (var id in gone)
				_deaths.Remove(id);
		}
	}

	/// <summary>
	/// A notification for each enemy that comes into view, and for each the team killed or saw die. One
	/// lost and seen again while its mark still stands is no news; once the mark has expired, it is.
	/// </summary>
	private void AnnounceEnemies()
	{
		if (!_team.HasValue || Main3d.Current.Map == null)
			return;

		_marked.Clear();
		_killMarks.Clear();
		foreach (var mark in Spotting.Current.MarksFor(_team.Value))
		{
			if (mark.State == Spotting.MarkState.Dead)
			{
				_killMarks.Add(mark.Id);
				if (_announcedKills.Add(mark.Id) && !IsQuiet)
					_feed.Push(SkullIcon, mark.Kind == Spotting.MarkKind.Soldier ? "Enemy soldier killed"
						: $"Enemy {mark.Kind.ToString().ToLower()} destroyed", TeamColor(mark.Team), mark.Position);
				continue;
			}
			if (mark.State is not (Spotting.MarkState.Spotted or Spotting.MarkState.Lost))
				continue;
			_marked.Add(mark.Id);
			if (mark.State == Spotting.MarkState.Spotted && _announced.Add(mark.Id) && !IsQuiet)
				_feed.Push(IconFor(mark.Kind), $"{mark.Kind} spotted", TeamColor(mark.Team), mark.Position);
		}
		_announced.IntersectWith(_marked);
		_announcedKills.IntersectWith(_killMarks);
	}

	/// <summary>
	/// A notification for each vehicle of ours that is wrecked, empty ones too - not for soldiers, whose
	/// skulls on the map are enough. A wreck goes neutral, so
	/// they are remembered from while they were alive; one the enemy got into is no longer ours to lose.
	/// </summary>
	private void AnnounceLosses()
	{
		var map = Main3d.Current.Map;
		if (!_team.HasValue || map == null)
			return;

		_parked.Clear();
		foreach (var mark in Spotting.Current.MarksFor(_team.Value))
			if (mark.State == Spotting.MarkState.Parked)
				_parked.Add(mark.Id);

		foreach (var entity in map.Entities)
		{
			if (entity is Soldier || !Spotting.KindOf(entity).HasValue || entity.IsInState(TeamEntityStates.TERMINATED))
				continue;
			if (entity.IsMemberOf(_team.Value)
				|| (entity.IsMemberOf(TeamMembership.NEUTRAL) && _parked.Contains(entity.NameText)))
				_ours[entity.GetInstanceId()] = entity;
		}

		_oursNow.Clear();
		foreach (var ours in _ours)
			_oursNow.Add(ours);
		foreach (var (id, entity) in _oursNow)
		{
			if (!IsInstanceValid(entity) || entity.IsQueuedForDeletion())
			{
				_ours.Remove(id);
			}
			else if (entity.IsInState(TeamEntityStates.TERMINATED))
			{
				_ours.Remove(id);
				_feed.Push(SkullIcon, $"{Spotting.KindOf(entity)} lost", OwnColor,
					new Vector2(entity.GlobalPosition.X, entity.GlobalPosition.Z));
			}
			else if (!entity.IsMemberOf(_team.Value) && !entity.IsMemberOf(TeamMembership.NEUTRAL))
			{
				_ours.Remove(id);
			}
		}
	}

	/// <summary>The minimap icon floating over each of our units on the battlefield (OverheadIcons).</summary>
	private void UpdateOverheadIcons()
	{
		var map = Main3d.Current.Map;
		if (!_team.HasValue || map == null)
		{
			_overhead.Clear();
			return;
		}
		_overhead.Update(OverheadIconsOf(_team.Value, map), OwnColor, SelectedColor);
	}

	/// <summary>
	/// Our units with their kind's icon (and badge) but those aboard something, the structures they man, and every crate the fog of war lets us see with what
	/// it holds: in the colour of who pulls it or whose heli dropped it (with the parachute badge while
	/// it comes down), CrateColor while it just lies there.
	/// </summary>
	private IEnumerable<(TeamEntity, Texture2D, Texture2D, Color?)> OverheadIconsOf(TeamMembership team, IGameMap map)
	{
		foreach (var entity in map.GetEntities(team))
		{
			var kind = Spotting.KindOf(entity);
			if (kind.HasValue && !entity.IsInState(TeamEntityStates.BOARDED))
				yield return (entity, IconFor(kind.Value), BadgeFor(entity), null);
		}
		foreach (var post in _posts)
			yield return (post, PostIcon(post), null, IsPostSelected(post) ? SelectedColor : OwnColor);
		foreach (var node in GetTree().GetNodesInGroup(EntityGroup.GROUND_UNIT))
		{
			// Online one out of sight isn't here at all; offline it is only fogged.
			if (node is not Crate crate || crate.IsFogged)
				continue;
			var holder = crate.FallingFor
				?? (crate.Dragger is { } dragger && IsInstanceValid(dragger) ? dragger.Team : null);
			Color? color = holder is not { } by ? CrateColor : by == team ? null : TeamColor(by);
			yield return (crate, OverheadIcons.CrateIcon(crate.Content), crate.FallingFor.HasValue ? ParachuteIcon : null, color);
		}
	}

	/// <summary>The small extra icon beside a unit's own: a parachute while a soldier comes down under one, else the rocket he carries.</summary>
	private Texture2D BadgeFor(TeamEntity entity) => entity switch
	{
		Soldier { IsAirborne: true } => ParachuteIcon,
		Soldier { NetRocket: true } => OverheadIcons.CrateIcon(CrateContent.ROCKETS),
		_ => null,
	};

	/// <summary>A structure has the icon of the crate it came in.</summary>
	private static Texture2D PostIcon(TeamEntity post) => post switch
	{
		SmallTower => OverheadIcons.CrateIcon(CrateContent.SMALL_TOWER),
		BrowningTurret => OverheadIcons.CrateIcon(CrateContent.BROWNING_TURRET),
		Trench => OverheadIcons.CrateIcon(CrateContent.TRENCH),
		_ => null,
	};

	/// <summary>Selected itself, or one of those manning it: they have no icon of their own to show it.</summary>
	private static bool IsPostSelected(TeamEntity post)
	{
		if (post.IsSelected)
			return true;
		foreach (var man in post.Passengers)
			if (IsInstanceValid(man) && man.IsSelected)
				return true;
		return false;
	}

	internal Texture2D IconFor(Spotting.MarkKind kind) => kind switch
	{
		Spotting.MarkKind.Soldier => SoldierIcon,
		Spotting.MarkKind.Tank => TankIcon,
		Spotting.MarkKind.Heli => HeliIcon,
		Spotting.MarkKind.Turret => OverheadIcons.CrateIcon(CrateContent.BROWNING_TURRET),
		_ => ArtilleryIcon,
	};

	/// <summary>Full opacity until the last second of <paramref name="secondsLeft"/>, then fading to nothing.</summary>
	private static float FadeOut(float secondsLeft) => Mathf.Clamp(secondsLeft, 0f, 1f);
}
