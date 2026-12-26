using System.Collections.Generic;
using Godot;

/// <summary>
/// One drawing of the minimap: the map picture (Minimap.CreateImage) with icons over it, placed by
/// world position. BattleHud uses two - the small one in the corner and the big one in the middle
/// of the screen - and gives both the same icons each frame.
///
/// Icons of the same kind that would overlap here are drawn as one, at their average position,
/// with how many it stands for in its corner (MinimapUnitIcon.tscn's Count). The grouping is per
/// view, so the big map splits up what the corner one lumps together.
///
/// Made to be interactive: every drawn icon keeps the MapIcons it stands for (with their units),
/// and WorldToLocal / LocalToWorld convert between the battlefield and this control, so clicks on
/// the map or on an icon can be turned into orders (Player does, on the big map).
/// </summary>
public partial class MinimapView : TextureRect
{
	/// <summary>Something to draw on the map.</summary>
	public struct MapIcon
	{
		public Texture2D Texture;
		/// <summary>World XZ position.</summary>
		public Vector2 World;
		public Color Color;
		public float Alpha;
		/// <summary>Our own unit this icon stands for; null for enemy marks and skulls.</summary>
		public TeamEntity Entity;
		/// <summary>Spotting mark id for an enemy mark; null otherwise.</summary>
		public string MarkId;
		/// <summary>A small extra icon at the top-left (a soldier's parachute); null for none.</summary>
		public Texture2D Badge;
		/// <summary>A pin (waypoint): its tip at the bottom stands on the spot, and it never groups with others.</summary>
		public bool Pin;
	}

	/// <summary>One drawn icon: one or more MapIcons of a kind, close enough here to share it.</summary>
	public class IconGroup
	{
		public readonly List<MapIcon> Members = new();
		/// <summary>Centre of the drawn icon, in this control's local pixels.</summary>
		public Vector2 Local;
		/// <summary>The drawn icon's rectangle, in this control's local pixels.</summary>
		public Rect2 Rect;
	}

	/// <summary>One icon (MinimapUnitIcon.tscn), pooled under Icons.</summary>
	[Export] public PackedScene IconScene;
	/// <summary>Icon size as a fraction of the drawn map's width.</summary>
	[Export] public float IconSize = 0.06f;
	/// <summary>Icons of a kind closer than this (in icon sizes) are drawn as one, with a count.</summary>
	[Export] public float GroupDistance = 0.7f;
	/// <summary>Whether the icons take mouse input (the big map) or let it through (the corner).</summary>
	[Export] public bool InteractiveIcons;

	private Control _icons;
	/// <summary>The fog of war over the map area, under routes and icons (minimap_fog.gdshader).</summary>
	private TextureRect _fog;
	/// <summary>Under the icons: debug routes (SetRoutes), drawn through its draw signal.</summary>
	private Control _routes;
	private readonly List<(Vector3[] Points, bool Loop)> _routeList = new();
	private static readonly Color MoveColor = Colors.Cyan;
	private static readonly Color PatrolColor = new(0.8f, 0.3f, 1f);
	/// <summary>Fraction of the picture taken by the sea ring on each side (Minimap.MapInset).</summary>
	private float _mapInset;
	private Vector2 _worldSize;
	private readonly List<IconGroup> _drawn = new();
	private readonly List<IconGroup> _spare = new();

	/// <summary>What each visible icon shows, in drawing order (later ones on top).</summary>
	public IReadOnlyList<IconGroup> DrawnIcons => _drawn;

	public override void _Ready()
	{
		_icons = GetNode<Control>("Icons");
		_routes = GetNode<Control>("Routes");
		_fog = GetNode<TextureRect>("Fog");
		_routes.Draw += DrawRoutes;
	}

	/// <summary>
	/// Move routes and patrol circuits to draw under the icons (the debug overlay's, GameDebug.Paths),
	/// in the overlay's colours: cyan to the last waypoint, purple round a closed circuit.
	/// </summary>
	public void SetRoutes(IEnumerable<(Vector3[] Points, bool Loop)> routes)
	{
		int before = _routeList.Count;
		_routeList.Clear();
		if (routes != null)
			_routeList.AddRange(routes);
		if (before > 0 || _routeList.Count > 0)
			_routes.QueueRedraw();
	}

	private void DrawRoutes()
	{
		if (Texture == null || _worldSize == Vector2.Zero)
			return;

		float width = Mathf.Max(1f, MapRect().Size.X / 400f);
		foreach (var (points, loop) in _routeList)
		{
			if (points == null || points.Length < 2)
				continue;
			var color = loop ? PatrolColor : MoveColor;
			var line = new Vector2[loop ? points.Length + 1 : points.Length];
			for (int i = 0; i < points.Length; i++)
				line[i] = WorldToLocal(new Vector2(points[i].X, points[i].Z));
			if (loop)
				line[^1] = line[0];
			_routes.DrawPolyline(line, color, width, true);

			// A dot on each point the player clicked (a move route starts at the unit itself).
			for (int i = loop ? 0 : 1; i < points.Length; i++)
				_routes.DrawCircle(line[i], width * 1.5f, color);
		}
	}

	public void SetMap(Texture2D picture, float mapInset)
	{
		Texture = picture;
		_mapInset = mapInset;
	}

	public void Clear()
	{
		Texture = null;
		_drawn.Clear();
		SetRoutes(null);
		SetFog(null);
		foreach (var icon in _icons.GetChildren())
			icon.QueueFree();
		_iconParts.Clear();
	}

	/// <summary>Dims what no unit of ours sees (FogOfWar.Texture, laid over the map area); null for none.</summary>
	public void SetFog(Texture2D fog)
	{
		_fog.Visible = fog != null && Texture != null;
		if (!_fog.Visible)
			return;
		var rect = MapRect();
		_fog.Texture = fog;
		_fog.Position = rect.Position;
		_fog.Size = rect.Size;
	}

	/// <summary>The map area inside this control, in local pixels (the picture without its sea ring).</summary>
	public Rect2 MapRect()
	{
		if (Texture == null)
			return new Rect2();

		// The picture is drawn aspect-kept and centred.
		var textureSize = Texture.GetSize();
		float scale = Mathf.Min(Size.X / textureSize.X, Size.Y / textureSize.Y);
		var drawn = textureSize * scale;
		var offset = (Size - drawn) / 2f;
		return new Rect2(offset + drawn * _mapInset, drawn * (1f - 2f * _mapInset));
	}

	public Vector2 WorldToLocal(Vector2 world)
	{
		var rect = MapRect();
		return _worldSize == Vector2.Zero ? Vector2.Zero : rect.Position + world / _worldSize * rect.Size;
	}

	public Vector2 LocalToWorld(Vector2 local)
	{
		var rect = MapRect();
		return rect.Size == Vector2.Zero ? Vector2.Zero : (local - rect.Position) / rect.Size * _worldSize;
	}

	/// <summary>A point on screen (viewport / canvas coordinates) in this control's local pixels.</summary>
	public Vector2 ScreenToLocal(Vector2 screen) => GetGlobalTransformWithCanvas().AffineInverse() * screen;

	/// <summary>The topmost drawn icon under this local point, or null.</summary>
	public IconGroup IconAt(Vector2 local)
	{
		for (int i = _drawn.Count - 1; i >= 0; i--)
			if (_drawn[i].Rect.HasPoint(local))
				return _drawn[i];
		return null;
	}

	/// <summary>Draws these icons, replacing last frame's.</summary>
	public void Draw(IReadOnlyList<MapIcon> icons, Vector2 worldSize)
	{
		_worldSize = worldSize;
		_spare.AddRange(_drawn);
		_drawn.Clear();
		var size = Vector2.One * (IconSize * MapRect().Size.X);

		if (Texture != null && worldSize != Vector2.Zero)
			Group(icons, size.X * GroupDistance);

		for (int i = 0; i < _drawn.Count; i++)
		{
			var group = _drawn[i];
			var first = group.Members[0];
			float alpha = 0f;
			foreach (var member in group.Members)
				alpha = Mathf.Max(alpha, member.Alpha);

			var parts = GetIcon(i);
			var icon = parts.Icon;
			icon.Texture = first.Texture;
			// Self-modulate only, so the count stays white.
			icon.SelfModulate = new Color(first.Color, alpha);
			icon.Size = size;
			icon.Position = group.Local - (first.Pin ? new Vector2(size.X / 2f, size.Y) : size / 2f);
			icon.MouseFilter = InteractiveIcons ? MouseFilterEnum.Stop : MouseFilterEnum.Ignore;
			icon.Visible = true;
			group.Rect = new Rect2(icon.Position, size);

			// Same badge for the whole group: grouping keeps icons with different badges apart.
			var badge = parts.Badge;
			badge.Visible = first.Badge != null;
			if (badge.Visible)
			{
				badge.Texture = first.Badge;
				badge.SelfModulate = new Color(first.Color, alpha);
				badge.Size = size * 0.6f;
				badge.Position = new Vector2(-size.X * 0.45f, -size.Y * 0.35f);
			}

			var count = parts.Count;
			count.Visible = group.Members.Count > 1;
			if (count.Visible)
			{
				if (parts.Shown != group.Members.Count)
				{
					parts.Shown = group.Members.Count;
					count.Text = parts.Shown.ToString();
				}
				count.Modulate = new Color(1f, 1f, 1f, alpha);
				if (parts.SizedFor != size.X)
				{
					parts.SizedFor = size.X;
					count.AddThemeFontSizeOverride("font_size", Mathf.Max(9, Mathf.RoundToInt(size.X * 0.5f)));
					count.AddThemeConstantOverride("outline_size", Mathf.Max(2, Mathf.RoundToInt(size.X * 0.12f)));
				}
			}
		}

		for (int i = _drawn.Count; i < _iconParts.Count; i++)
			_iconParts[i].Icon.Visible = false;
	}

	/// <summary>
	/// Greedy clustering: each icon joins the first group of its kind (same texture, colour and
	/// badge, and both fully shown or both faded) whose centre is within <paramref name="distance"/>
	/// pixels, which then moves to its members' average.
	/// </summary>
	private void Group(IReadOnlyList<MapIcon> icons, float distance)
	{
		foreach (var item in icons)
		{
			if (item.Texture == null)
				continue;
			var local = WorldToLocal(item.World);

			IconGroup into = null;
			foreach (var group in _drawn)
			{
				var first = group.Members[0];
				if (!item.Pin && first.Texture == item.Texture && first.Color == item.Color && first.Badge == item.Badge
					&& Mathf.Abs(first.Alpha - item.Alpha) < 0.3f
					&& group.Local.DistanceTo(local) <= distance)
				{
					into = group;
					break;
				}
			}

			if (into == null)
			{
				into = TakeGroup();
				into.Local = local;
				_drawn.Add(into);
			}
			else
			{
				int n = into.Members.Count;
				into.Local = (into.Local * n + local) / (n + 1);
			}
			into.Members.Add(item);
		}
	}

	private IconGroup TakeGroup()
	{
		if (_spare.Count == 0)
			return new IconGroup();
		var group = _spare[^1];
		_spare.RemoveAt(_spare.Count - 1);
		group.Members.Clear();
		return group;
	}

	/// <summary>One icon's nodes, and what its count was last set to: setting it again every frame is work and garbage.</summary>
	private class IconParts
	{
		public TextureRect Icon, Badge;
		public Label Count;
		public int Shown;
		public float SizedFor;
	}

	private readonly List<IconParts> _iconParts = new();

	private IconParts GetIcon(int index)
	{
		if (index < _iconParts.Count)
			return _iconParts[index];

		var icon = IconScene.Instantiate<TextureRect>();
		_icons.AddChild(icon);
		var parts = new IconParts { Icon = icon, Badge = icon.GetNode<TextureRect>("Badge"), Count = icon.GetNode<Label>("Count") };
		_iconParts.Add(parts);
		return parts;
	}
}
