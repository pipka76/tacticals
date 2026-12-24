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
/// At the bottom in the middle sits the command palette (CommandPalette) while units are selected
/// or any of our guns is manned (artillery Fire is team-wide):
/// every command in its fixed slot with its number key, the armed one lit, those not every
/// selected unit can take faded out, those without behaviour yet greyed. Player says what to show (SetCommands); a click on an icon picks it like its key.
/// Over the battlefield it floats the same icons over our units, and what a crate holds over each one
/// ours drags (OverheadIcons).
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
	/// <summary>A base (IGameMap.Bases): ours in FriendlyColor, a found enemy one in EnemyColor - under everything else.</summary>
	[Export] public Texture2D FlagIcon;
	/// <summary>The villagers' camp (IGameMap.Camp), known to everyone from the start: PrepareForBattleMenu shows it too.</summary>
	[Export] public Texture2D CampIcon;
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
	[Export] public Color FriendlyColor = new(0.2f, 0.6f, 1f);
	[Export] public Color EnemyColor = new(0.87f, 0.21f, 0.25f);
	[Export] public Color CampColor = new(1f, 0.85f, 0.5f);
	/// <summary>Our units that are selected (so they don't group with the unselected ones either).</summary>
	[Export] public Color SelectedColor = new(0.7f, 0.95f, 1f);
	/// <summary>Opacity of an enemy we lost sight of, at its last seen position.</summary>
	[Export] public float LostAlpha = 0.5f;
	/// <summary>Opacity of our own vehicles standing empty (or where we believe they stand).</summary>
	[Export] public float ParkedAlpha = 0.5f;

	private Control _cornerFrame;
	private MinimapView _cornerMap;
	private Control _bigMap;
	private MinimapView _bigMapView;
	private TeamMembership? _team;
	/// <summary>The local player's team, while in a level.</summary>
	public TeamMembership? Team => _team;
	/// <summary>Enemy bases our units have had in view, by position: they stay on the map.</summary>
	private readonly HashSet<Vector2> _foundBases = new();
	private const ulong BASE_BLINK_MS = 400;
	private readonly OverheadIcons _overhead = new();
	/// <summary>When each dead soldier was first seen dead (msec), by instance id.</summary>
	private readonly Dictionary<ulong, ulong> _deaths = new();
	private readonly HashSet<ulong> _seenDead = new();
	private readonly List<MinimapView.MapIcon> _icons = new();
	private Control _palette;
	private HBoxContainer _paletteSlots;
	/// <summary>What the palette shows now, so it is rebuilt only when that changes.</summary>
	private readonly HashSet<CommandMode> _paletteAvailable = new();
	private CommandMode _paletteArmed = CommandMode.None;
	private bool _paletteShown;
	/// <summary>Seconds left over the smoke icon, while nobody selected has one ready.</summary>
	private Label _smokeWait;
	private StyleBoxFlat _slotNormal, _slotHover, _slotArmed;

	/// <summary>The mouse is over the command palette: a click there is not a battlefield click.</summary>
	public bool IsPointerOverPalette => Visible && _palette.Visible
		&& _palette.GetGlobalRect().HasPoint(GetViewport().GetMousePosition());

	/// <summary>The big map is open: the mouse belongs to it, not to the battlefield.</summary>
	public bool IsMapOpen => Visible && _bigMap.Visible;

	/// <summary>The big map in the middle of the screen, for whatever reacts to clicks on it.</summary>
	public MinimapView BigMapView => _bigMapView;

	public override void _Ready()
	{
		Current = this;
		_cornerFrame = GetNode<Control>("MinimapArea/MinimapFrame");
		_cornerMap = GetNode<MinimapView>("MinimapArea/MinimapFrame/Margin/Minimap");
		_bigMap = GetNode<Control>("BigMap");
		_bigMapView = GetNode<MinimapView>("BigMap/BigMapArea/BigMapFrame/Margin/Map");
		_palette = GetNode<Control>("CommandPalette");
		_paletteSlots = GetNode<HBoxContainer>("CommandPalette/Slots");
		_slotNormal = SlotStyle(new Color(0.12f, 0.12f, 0.12f, 0.85f));
		_slotHover = SlotStyle(new Color(0.25f, 0.25f, 0.25f, 0.9f));
		_slotArmed = SlotStyle(new Color(FriendlyColor, 0.55f));
		_palette.Visible = false;
	}

	/// <summary>
	/// What the command palette shows: every command in its fixed slot (CommandPalette.ORDER), those
	/// in <paramref name="available"/> usable, <paramref name="armed"/> lit; nothing while
	/// <paramref name="show"/> is false (no unit selected). Called by Player every frame; only
	/// rebuilds on a change.
	/// </summary>
	public void SetCommands(bool show, IReadOnlySet<CommandMode> available, CommandMode armed)
	{
		if (show == _paletteShown && armed == _paletteArmed && _paletteAvailable.SetEquals(available))
			return;

		_paletteShown = show;
		_paletteArmed = armed;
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
		var normal = armed ? _slotArmed : _slotNormal;
		button.AddThemeStyleboxOverride("normal", normal);
		button.AddThemeStyleboxOverride("hover", armed ? _slotArmed : _slotHover);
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
			Modulate = !enabled ? dim : armed ? SelectedColor : FriendlyColor,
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

	private static StyleBoxFlat SlotStyle(Color background)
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

	/// <summary>The local player's team; only its units are drawn on the minimap.</summary>
	public void SetTeam(TeamMembership team)
	{
		_team = team;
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
	}

	public void Close()
	{
		Hide();
		SetMapOpen(false);
		_team = null;
		_deaths.Clear();
		_foundBases.Clear();
		_overhead.Clear();
		_cornerMap.Clear();
		_bigMapView.Clear();
		SetCommands(false, new HashSet<CommandMode>(), CommandMode.None);
	}

	public override void _Process(double delta)
	{
		if (!Visible)
			return;

		CollectIcons();
		UpdateOverheadIcons();
		var worldSize = Main3d.Current.Map?.WorldSize ?? Vector2.Zero;
		var view = _bigMap.Visible ? _bigMapView : _cornerMap;
		view.Draw(_icons, worldSize);
		view.SetFog(FogOfWar.Current?.Texture);
		// With the debug overlay on, the routes it draws on the battlefield show on the map too.
		var debug = GameDebug.Current;
		view.SetRoutes(debug != null && debug.IsEnabled ? debug.Paths() : null);
	}

	/// <summary>The icon of the villagers' camp at <paramref name="camp"/>, for any MinimapView.</summary>
	public MinimapView.MapIcon CampMark(Vector2 camp) =>
		new() { Texture = CampIcon, World = camp, Color = CampColor, Alpha = 1f };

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
			if (!ours && !_foundBases.Contains(b.Position))
				continue;

			var state = BaseCapture.Current.Of(i).State;
			bool attacked = ours && state is BaseCapture.State.Capturing or BaseCapture.State.Held;
			var color = state == BaseCapture.State.Captured ? DisabledColor
				: attacked && Time.GetTicksMsec() / BASE_BLINK_MS % 2 == 0 ? EnemyColor
				: ours ? FriendlyColor : EnemyColor;
			_icons.Add(new MinimapView.MapIcon { Texture = FlagIcon, World = b.Position, Color = color, Alpha = 1f });
		}

		if (map.Camp is { } camp)
			_icons.Add(CampMark(camp));

		foreach (var mark in Spotting.Current.MarksFor(_team.Value))
		{
			var icon = new MinimapView.MapIcon { World = mark.Position, Color = EnemyColor, MarkId = mark.Id };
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
					icon.Color = FriendlyColor;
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
				Color = FriendlyColor,
				Alpha = 1f,
			};
			if (entity is Soldier && entity.IsInState(TeamEntityStates.TERMINATED))
			{
				// A dead soldier stays in the tree, hidden: a skull marks the spot for a while.
				var id = entity.GetInstanceId();
				_seenDead.Add(id);
				var now = Time.GetTicksMsec();
				if (!_deaths.TryGetValue(id, out var diedAt))
					_deaths[id] = diedAt = now;
				float left = Spotting.DeadSeconds - (now - diedAt) / 1000f;
				if (left <= 0f)
					continue;
				icon.Texture = SkullIcon;
				icon.Alpha = FadeOut(left);
			}
			else
			{
				// Passengers hidden inside a vehicle or structure aren't drawn.
				if (!entity.IsVisibleInTree())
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

	/// <summary>The minimap icon floating over each of our units on the battlefield (OverheadIcons).</summary>
	private void UpdateOverheadIcons()
	{
		var map = Main3d.Current.Map;
		if (!_team.HasValue || map == null)
		{
			_overhead.Clear();
			return;
		}
		_overhead.Update(OverheadIconsOf(_team.Value, map), FriendlyColor, SelectedColor);
	}

	/// <summary>
	/// Our units with their kind's icon (and badge), and the crates ours drag with what they hold -
	/// or that our heli dropped, with the parachute badge while they come down.
	/// </summary>
	private IEnumerable<(TeamEntity, Texture2D, Texture2D)> OverheadIconsOf(TeamMembership team, IGameMap map)
	{
		foreach (var entity in map.GetEntities(team))
		{
			var kind = Spotting.KindOf(entity);
			if (kind.HasValue)
				yield return (entity, IconFor(kind.Value), BadgeFor(entity));
		}
		foreach (var node in GetTree().GetNodesInGroup(EntityGroup.GROUND_UNIT))
		{
			if (node is not Crate crate)
				continue;
			if (crate.FallingFor == team)
				yield return (crate, OverheadIcons.CrateIcon(crate.Content), ParachuteIcon);
			else if (crate.Dragger is { } dragger && IsInstanceValid(dragger) && dragger.IsMemberOf(team))
				yield return (crate, OverheadIcons.CrateIcon(crate.Content), null);
		}
	}

	/// <summary>The small extra icon beside a unit's own: a parachute while a soldier comes down under one.</summary>
	private Texture2D BadgeFor(TeamEntity entity) => entity is Soldier { IsAirborne: true } ? ParachuteIcon : null;

	private Texture2D IconFor(Spotting.MarkKind kind) => kind switch
	{
		Spotting.MarkKind.Soldier => SoldierIcon,
		Spotting.MarkKind.Tank => TankIcon,
		Spotting.MarkKind.Heli => HeliIcon,
		_ => ArtilleryIcon,
	};

	/// <summary>Full opacity until the last second of <paramref name="secondsLeft"/>, then fading to nothing.</summary>
	private static float FadeOut(float secondsLeft) => Mathf.Clamp(secondsLeft, 0f, 1f);
}
