using System.Collections.Generic;
using Godot;

/// <summary>
/// The list of what just happened, under the corner minimap (BattleHud): a line with an icon per
/// event, newest on top, gone after LifeSeconds. A line with a spot is clickable and brings the
/// camera there (PlayerInput.LookAtRequest). The same thing happening again close by soon after
/// is counted on its line instead of getting another. A new line makes a sound (SOUND).
/// It knows nothing of the events themselves: whoever learns of one calls Push.
/// </summary>
public partial class NotificationFeed : VBoxContainer
{
	[Export] public int MaxLines = 6;
	[Export] public float LifeSeconds = 20f;
	/// <summary>Icon and text size as shares of the corner map's width, so the feed grows with the window as the map does.</summary>
	[Export] public float IconShare = 0.11f;
	[Export] public float FontShare = 0.07f;
	/// <summary>The same event within this time and distance of a line's last one is added to it.</summary>
	[Export] public float MergeSeconds = 5f;
	[Export] public float MergeRadius = 40f;

	/// <summary>Lines at the left edge, not the right.</summary>
	[Export] public bool AlignLeft;
	/// <summary>No sound with a new line.</summary>
	[Export] public bool Silent;

	private static readonly StringName SOUND = "notification";

	private class Line
	{
		public Button Button;
		public Texture2D Icon;
		public string Text;
		public Color Color;
		public Vector2? Spot;
		public int Count = 1;
		public float Age;
	}

	/// <summary>Newest first, as shown.</summary>
	private readonly List<Line> _lines = new();
	private StyleBoxFlat _normal, _hover;
	private float _mapWidth = 320f;

	/// <summary>The mouse is over a line: a click there is not a battlefield click.</summary>
	public bool IsPointerOver
	{
		get
		{
			if (!IsVisibleInTree())
				return false;
			var mouse = GetViewport().GetMousePosition();
			foreach (var line in _lines)
				if (line.Button.GetGlobalRect().HasPoint(mouse))
					return true;
			return false;
		}
	}

	public override void _Ready()
	{
		_normal = LineStyle(new Color(0.12f, 0.12f, 0.12f, 0.75f));
		_hover = LineStyle(new Color(0.25f, 0.25f, 0.25f, 0.9f));
	}

	/// <summary>Sizes the lines for a corner map this wide.</summary>
	public void SetMapWidth(float width)
	{
		if (width <= 0f || Mathf.IsEqualApprox(width, _mapWidth))
			return;
		_mapWidth = width;
		foreach (var line in _lines)
			ApplySize(line.Button);
	}

	private void ApplySize(Button button)
	{
		button.AddThemeConstantOverride("icon_max_width", Mathf.RoundToInt(_mapWidth * IconShare));
		button.AddThemeFontSizeOverride("font_size", Mathf.Max(Mathf.RoundToInt(_mapWidth * FontShare), 14));
	}

	/// <summary>Adds an event; <paramref name="spot"/> is the world XZ a click shows, null for none.</summary>
	public void Push(Texture2D icon, string text, Color color, Vector2? spot = null)
	{
		foreach (var line in _lines)
		{
			if (line.Icon != icon || line.Text != text || line.Color != color || line.Age > MergeSeconds || !IsNear(line.Spot, spot))
				continue;
			line.Count++;
			line.Age = 0f;
			line.Spot = spot;
			line.Button.Text = $"{text} ×{line.Count}";
			return;
		}

		var added = new Line { Icon = icon, Text = text, Color = color, Spot = spot };
		added.Button = CreateButton(added, color);
		_lines.Insert(0, added);
		AddChild(added.Button);
		MoveChild(added.Button, 0);
		while (_lines.Count > MaxLines)
			RemoveLine(_lines.Count - 1);
		if (!Silent)
			Main3d.Current.Audio?.PlayUi(SOUND);
	}

	public void Clear()
	{
		while (_lines.Count > 0)
			RemoveLine(_lines.Count - 1);
	}

	public override void _Process(double delta)
	{
		for (int i = _lines.Count - 1; i >= 0; i--)
		{
			var line = _lines[i];
			// Not from under the mouse that is about to click it.
			if (line.Button.IsHovered())
				line.Age = Mathf.Min(line.Age, LifeSeconds - 1f);
			else
				line.Age += (float)delta;

			if (line.Age >= LifeSeconds)
				RemoveLine(i);
			else
				line.Button.Modulate = new Color(1f, 1f, 1f, Mathf.Min(LifeSeconds - line.Age, 1f));
		}
	}

	private bool IsNear(Vector2? a, Vector2? b) =>
		a.HasValue == b.HasValue && (!a.HasValue || a.Value.DistanceTo(b.Value) <= MergeRadius);

	private void RemoveLine(int index)
	{
		var button = _lines[index].Button;
		_lines.RemoveAt(index);
		RemoveChild(button);
		button.QueueFree();
	}

	private Button CreateButton(Line line, Color color)
	{
		var button = new Button
		{
			Text = line.Text,
			Icon = line.Icon,
			SizeFlagsHorizontal = AlignLeft ? SizeFlags.ShrinkBegin : SizeFlags.ShrinkEnd,
			// Never takes keyboard focus: Space (move) would press it.
			FocusMode = FocusModeEnum.None,
			// On the press: a new line could push this one from under the mouse before the release.
			ActionMode = BaseButton.ActionModeEnum.Press,
			MouseDefaultCursorShape = line.Spot.HasValue ? CursorShape.PointingHand : CursorShape.Arrow,
		};
		ApplySize(button);
		foreach (var state in new[] { "icon_normal_color", "icon_hover_color", "icon_pressed_color", "icon_hover_pressed_color" })
			button.AddThemeColorOverride(state, color);
		button.AddThemeStyleboxOverride("normal", _normal);
		button.AddThemeStyleboxOverride("hover", line.Spot.HasValue ? _hover : _normal);
		button.AddThemeStyleboxOverride("pressed", line.Spot.HasValue ? _hover : _normal);
		button.Pressed += () =>
		{
			if (line.Spot.HasValue && PlayerInput.Current != null)
				PlayerInput.Current.LookAtRequest = line.Spot;
		};
		return button;
	}

	private static StyleBoxFlat LineStyle(Color background)
	{
		var style = new StyleBoxFlat { BgColor = background };
		style.SetCornerRadiusAll(2);
		style.ContentMarginLeft = style.ContentMarginRight = 8;
		style.ContentMarginTop = style.ContentMarginBottom = 3;
		return style;
	}
}
