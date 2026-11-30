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
/// vehicles in faded blue where it believes they stand.
/// Icons of a kind that overlap are drawn as one with a count (MinimapView); on the big map they
/// can be clicked or boxed to select, and Space / P + click give move / patrol orders (Player).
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
	[Export] public Color FriendlyColor = new(0.2f, 0.6f, 1f);
	[Export] public Color EnemyColor = new(0.87f, 0.21f, 0.25f);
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
	/// <summary>When each dead soldier was first seen dead (msec), by instance id.</summary>
	private readonly Dictionary<ulong, ulong> _deaths = new();
	private readonly HashSet<ulong> _seenDead = new();
	private readonly List<MinimapView.MapIcon> _icons = new();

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
	}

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
		_cornerMap.Clear();
		_bigMapView.Clear();
	}

	public override void _Process(double delta)
	{
		if (!Visible)
			return;

		CollectIcons();
		var worldSize = Main3d.Current.Map?.WorldSize ?? Vector2.Zero;
		var view = _bigMap.Visible ? _bigMapView : _cornerMap;
		view.Draw(_icons, worldSize);
		// With the debug overlay on, the routes it draws on the battlefield show on the map too.
		var debug = GameDebug.Current;
		view.SetRoutes(debug != null && debug.IsEnabled ? debug.Paths() : null);
	}

	/// <summary>Everything the maps show this frame: enemy marks first, so our own units end up on top.</summary>
	private void CollectIcons()
	{
		_icons.Clear();
		_seenDead.Clear();
		var map = Main3d.Current.Map;
		if (!_team.HasValue || map == null)
			return;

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
