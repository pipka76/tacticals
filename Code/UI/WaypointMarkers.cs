using System.Collections.Generic;
using Godot;

/// <summary>
/// The player's waypoints (BattleHud) on the battlefield: the map pin's icon, facing the camera with
/// its tip on the ground, seen through hills and trees. It is always the same size on screen, so one
/// across the map can still be found and clicked.
/// </summary>
public class WaypointMarkers
{
	/// <summary>Height on screen, as a share of the screen's height.</summary>
	private const float SCREEN_SHARE = 0.05f;
	/// <summary>Where the tip is in the 64 px icon (Tools/minimap_icons.py), from its middle.</summary>
	private const float TIP_SHARE = 30f / 64f;

	private readonly List<Sprite3D> _sprites = new();

	/// <summary>Places this frame's pins, one sprite each.</summary>
	public void Update(IReadOnlyList<(Vector3 World, bool Red)> waypoints, Texture2D icon, Color blue, Color red)
	{
		var camera = Main3d.Current.GetViewport().GetCamera3D();
		while (_sprites.Count > waypoints.Count || (_sprites.Count > 0 && camera == null))
		{
			_sprites[^1].QueueFree();
			_sprites.RemoveAt(_sprites.Count - 1);
		}
		if (camera == null || icon == null)
			return;

		for (int i = 0; i < waypoints.Count; i++)
		{
			if (i == _sprites.Count)
				_sprites.Add(Create(icon));
			var sprite = _sprites[i];
			sprite.GlobalPosition = waypoints[i].World;
			sprite.Modulate = waypoints[i].Red ? red : blue;
			sprite.PixelSize = HeightOf(camera, waypoints[i].World) / icon.GetHeight();
		}
	}

	/// <summary>The waypoint whose pin is drawn at this point of the screen, or -1; the nearest one if several are.</summary>
	public static int IndexAt(Camera3D camera, IReadOnlyList<(Vector3 World, bool Red)> waypoints, Vector2 screen)
	{
		int best = -1;
		float bestDepth = float.PositiveInfinity;
		for (int i = 0; i < waypoints.Count; i++)
		{
			var world = waypoints[i].World;
			float depth = DepthOf(camera, world);
			if (depth <= camera.Near || depth >= bestDepth)
				continue;
			float size = camera.GetViewport().GetVisibleRect().Size.Y * SCREEN_SHARE;
			var tip = camera.UnprojectPosition(world);
			if (!new Rect2(tip.X - size / 2f, tip.Y - size, size, size).HasPoint(screen))
				continue;
			best = i;
			bestDepth = depth;
		}
		return best;
	}

	public void Clear()
	{
		foreach (var sprite in _sprites)
			sprite.QueueFree();
		_sprites.Clear();
	}

	private static float DepthOf(Camera3D camera, Vector3 world) => (world - camera.GlobalPosition).Dot(-camera.GlobalBasis.Z);

	/// <summary>Metres the screen is high at this depth.</summary>
	private static float ViewHeight(Camera3D camera, float depth) => 2f * depth * Mathf.Tan(Mathf.DegToRad(camera.Fov) / 2f);

	/// <summary>Metres the pin has to be high there to look its size.</summary>
	private static float HeightOf(Camera3D camera, Vector3 world) =>
		ViewHeight(camera, Mathf.Max(DepthOf(camera, world), camera.Near)) * SCREEN_SHARE;

	private static Sprite3D Create(Texture2D icon)
	{
		var sprite = new Sprite3D
		{
			Name = "Waypoint",
			Texture = icon,
			Offset = new Vector2(0f, icon.GetHeight() * TIP_SHARE),
			Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			Shaded = false,
			NoDepthTest = true,
			RenderPriority = 10,
		};
		// Beside the explosions: outside the level, freed by Clear when the battle ends.
		Main3d.Current.Projectiles.AddChild(sprite);
		return sprite;
	}
}
