using System.Collections.Generic;
using System.Linq;
using Godot;
using tacticals.Code.Game;

/// <summary>
/// The icon floating over each unit of the local player's team - its minimap icon, billboarded and
/// tinted like on the map - and over each crate the player can see, showing what is inside
/// (Assets/UI/Crates). Run by <see cref="BattleHud"/>, so never on a headless server and never over
/// enemies; a unit leaving the team (an emptied or captured vehicle) loses its icon.
/// </summary>
public class OverheadIcons
{
	/// <summary>World width per texture pixel: the 64 px icons come out ~1.9 m wide.</summary>
	private const float PIXEL_SIZE = 0.03f;
	/// <summary>Gap between the top of the unit's model and the icon's centre, in metres.</summary>
	private const float CLEARANCE = 1.6f;
	/// <summary>Size of a badge (a parachute) beside the icon, as a share of the icon.</summary>
	private const float BADGE_SCALE = 0.6f;

	private struct Badge
	{
		public TeamEntity Unit;
		public Sprite3D Sprite;
		/// <summary>Icon height above the unit's origin, measured once from its model.</summary>
		public float Height;
		/// <summary>The badge beside the icon, made the first time the unit has one.</summary>
		public Sprite3D BadgeSprite;
	}

	private readonly Dictionary<ulong, Badge> _badges = new();
	private readonly HashSet<ulong> _seen = new();
	private readonly List<ulong> _gone = new();

	/// <summary>Places and tints this frame's icons (in <c>color</c>, or a unit of ours by whether it is selected); anything not listed has its icon hidden.</summary>
	public void Update(IEnumerable<(TeamEntity unit, Texture2D icon, Texture2D badge, Color? color)> units, Color friendly, Color selected)
	{
		_seen.Clear();
		var camera = Main3d.Current?.GetViewport()?.GetCamera3D();
		foreach (var (unit, texture, badgeTexture, tint) in units)
		{
			if (texture == null || unit.IsInState(TeamEntityStates.TERMINATED) || !unit.IsVisibleInTree())
				continue;

			var id = unit.GetInstanceId();
			if (!_badges.TryGetValue(id, out var badge))
				_badges[id] = badge = Create(unit, texture);
			_seen.Add(id);

			var color = tint ?? (unit.IsSelected ? selected : friendly);
			badge.Sprite.Texture = texture;
			badge.Sprite.Modulate = color;
			badge.Sprite.GlobalPosition = unit.GlobalPosition + Vector3.Up * badge.Height;
			badge.Sprite.Visible = true;
			// Our own man in a cloud of smoke: we still know where he is.
			badge.Sprite.NoDepthTest = SmokeScreens.Covers(unit.GlobalPosition + Vector3.Up);

			if (badgeTexture != null && badge.BadgeSprite == null)
			{
				badge.BadgeSprite = CreateSprite(unit, badgeTexture, "OverheadBadge");
				badge.BadgeSprite.PixelSize = PIXEL_SIZE * BADGE_SCALE;
				_badges[id] = badge;
			}
			if (badge.BadgeSprite != null && GodotObject.IsInstanceValid(badge.BadgeSprite))
			{
				badge.BadgeSprite.Visible = badgeTexture != null;
				if (badgeTexture != null)
				{
					// To the left of the icon as seen from the camera, its top level with the icon's.
					float iconWidth = texture.GetWidth() * PIXEL_SIZE;
					float badgeWidth = badgeTexture.GetWidth() * PIXEL_SIZE * BADGE_SCALE;
					var left = camera != null ? -camera.GlobalBasis.X : Vector3.Left;
					badge.BadgeSprite.Texture = badgeTexture;
					badge.BadgeSprite.Modulate = color;
					badge.BadgeSprite.GlobalPosition = badge.Sprite.GlobalPosition
						+ left * (iconWidth + badgeWidth) * 0.5f
						+ Vector3.Up * (iconWidth - badgeWidth) * 0.5f;
				}
			}
		}

		_gone.Clear();
		foreach (var (id, badge) in _badges)
		{
			if (_seen.Contains(id))
				continue;
			if (!GodotObject.IsInstanceValid(badge.Unit) || !GodotObject.IsInstanceValid(badge.Sprite))
				_gone.Add(id);
			else
			{
				badge.Sprite.Visible = false;
				if (badge.BadgeSprite != null && GodotObject.IsInstanceValid(badge.BadgeSprite))
					badge.BadgeSprite.Visible = false;
			}
		}
		foreach (var id in _gone)
		{
			Free(_badges[id]);
			_badges.Remove(id);
		}
	}

	private static readonly Dictionary<CrateContent, Texture2D> CrateIcons = new();

	/// <summary>The icon of what a crate holds: Assets/UI/Crates/SmallTower.svg for SMALL_TOWER.</summary>
	public static Texture2D CrateIcon(CrateContent content)
	{
		if (CrateIcons.TryGetValue(content, out var icon))
			return icon;
		var name = string.Concat(content.ToString().Split('_')
			.Select(w => w[..1] + w[1..].ToLowerInvariant()));
		icon = ResourceLoader.Exists($"res://Assets/UI/Crates/{name}.svg")
			? GD.Load<Texture2D>($"res://Assets/UI/Crates/{name}.svg")
			: null;
		CrateIcons[content] = icon;
		return icon;
	}

	/// <summary>Removes every icon, when the battle ends.</summary>
	public void Clear()
	{
		foreach (var badge in _badges.Values)
			Free(badge);
		_badges.Clear();
	}

	private static void Free(Badge badge)
	{
		if (GodotObject.IsInstanceValid(badge.Sprite))
			badge.Sprite.QueueFree();
		if (badge.BadgeSprite != null && GodotObject.IsInstanceValid(badge.BadgeSprite))
			badge.BadgeSprite.QueueFree();
	}

	private static Badge Create(TeamEntity unit, Texture2D texture)
	{
		var sprite = CreateSprite(unit, texture, "OverheadIcon");
		return new Badge { Unit = unit, Sprite = sprite, Height = ModelTop(unit) + CLEARANCE };
	}

	private static Sprite3D CreateSprite(TeamEntity unit, Texture2D texture, string name)
	{
		var sprite = new Sprite3D
		{
			Name = name,
			Texture = texture,
			PixelSize = PIXEL_SIZE,
			Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			Shaded = false,
			// Positioned in world space, so the unit's scale and tilt don't touch it.
			TopLevel = true,
		};
		unit.AddChild(sprite);
		return sprite;
	}

	/// <summary>How far the unit's visible meshes reach above its origin, in world metres.</summary>
	private static float ModelTop(TeamEntity unit)
	{
		float top = 0f;
		bool any = false;
		var stack = new Stack<Node>();
		stack.Push(unit);
		while (stack.Count > 0)
		{
			var node = stack.Pop();
			// Hidden parts (a soldier's folded-away parachute) don't count.
			if (node != unit && node is Node3D { Visible: false })
				continue;
			foreach (var child in node.GetChildren())
				stack.Push(child);
			if (node is not MeshInstance3D mesh || mesh.Mesh == null)
				continue;
			var box = mesh.GlobalTransform * mesh.GetAabb();
			float y = box.End.Y - unit.GlobalPosition.Y;
			top = any ? Mathf.Max(top, y) : y;
			any = true;
		}
		return any ? top : 2f;
	}
}
