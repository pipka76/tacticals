using System.Collections.Generic;
using Godot;
using tacticals.Code.Game;

/// <summary>
/// The small row over the command palette (BattleHud): how many of our soldiers stand idle, then an
/// icon for each of our vehicles and guns with the men aboard. Left click selects (on the soldiers,
/// the next idle one), Shift adds; right click moves the camera there. Player does both, from
/// PlayerInput.SelectRequest / LookAtRequest.
/// Empty vehicles come from the team's Parked marks, not from the vehicles themselves, so one the
/// enemy took out of our sight stays here as it does on the map.
/// </summary>
public partial class UnitStrip : HBoxContainer
{
	[Export] public int SlotSize = 40;
	/// <summary>The number on a vehicle with fewer men than its crew.</summary>
	[Export] public Color ShortCrewColor = new(1f, 0.75f, 0.2f);

	private class Slot
	{
		public Button Button;
		public TextureRect Icon;
		public Label Number;
		public string Id;
		public Spotting.MarkKind Kind;
		/// <summary>Null while it stands empty: nobody in it to command.</summary>
		public TeamEntity Unit;
		public Vector2 Spot;
		public bool Seen;
		public int Shown = -1;
		public bool Lit;
	}

	/// <summary>By kind, then name, so one keeps its place when it empties or fills.</summary>
	private readonly List<Slot> _vehicles = new();
	private Slot _soldiers;
	private readonly List<TeamEntity> _idle = new();
	private TeamEntity _lastIdle;
	private StyleBoxFlat _normal, _hover, _lit;

	/// <summary>The mouse is over an icon: a click there is not a battlefield click.</summary>
	public bool IsPointerOver
	{
		get
		{
			if (!IsVisibleInTree())
				return false;
			var mouse = GetViewport().GetMousePosition();
			if (_soldiers.Button.Visible && _soldiers.Button.GetGlobalRect().HasPoint(mouse))
				return true;
			foreach (var slot in _vehicles)
				if (slot.Button.GetGlobalRect().HasPoint(mouse))
					return true;
			return false;
		}
	}

	public override void _Ready()
	{
		_normal = BattleHud.SlotStyle(new Color(0.12f, 0.12f, 0.12f, 0.75f));
		_hover = BattleHud.SlotStyle(new Color(0.25f, 0.25f, 0.25f, 0.9f));
		_lit = BattleHud.SlotStyle(new Color(0.2f, 0.6f, 1f, 0.55f));
		_soldiers = CreateSlot(Spotting.MarkKind.Soldier, null);
		_soldiers.Button.TooltipText = "Idle soldiers - click for the next one, right click to look at him";
		_soldiers.Button.Visible = false;
	}

	public void Clear()
	{
		for (int i = _vehicles.Count - 1; i >= 0; i--)
			Remove(i);
		_idle.Clear();
		_lastIdle = null;
		_soldiers.Button.Visible = false;
	}

	/// <summary>Called by BattleHud every frame.</summary>
	public void Update(BattleHud hud, TeamMembership team, IGameMap map)
	{
		foreach (var slot in _vehicles)
			slot.Seen = false;
		_idle.Clear();

		foreach (var entity in map.Entities)
		{
			if (!entity.IsMemberOf(team) || entity.IsInState(TeamEntityStates.TERMINATED) || Spotting.KindOf(entity) is not { } kind)
				continue;
			if (kind == Spotting.MarkKind.Soldier)
			{
				if (entity.IsInState(TeamEntityStates.IDLE))
					_idle.Add(entity);
				continue;
			}
			var slot = SlotOf(entity.NameText, kind);
			slot.Seen = true;
			slot.Unit = entity;
			slot.Spot = new Vector2(entity.GlobalPosition.X, entity.GlobalPosition.Z);
			ShowCrew(slot, entity);
			Paint(hud, slot, entity.IsSelected, 1f);
		}

		foreach (var mark in Spotting.Current.MarksFor(team))
		{
			if (mark.State != Spotting.MarkState.Parked)
				continue;
			var slot = SlotOf(mark.Id, mark.Kind);
			// Just boarded, and the mark not taken away yet.
			if (slot.Seen)
				continue;
			slot.Seen = true;
			slot.Unit = null;
			slot.Spot = mark.Position;
			if (slot.Shown != 0)
			{
				slot.Shown = 0;
				slot.Number.Text = "";
				slot.Button.TooltipText = $"{mark.Kind} - empty, right click to look at it";
			}
			Paint(hud, slot, false, hud.ParkedAlpha);
		}

		for (int i = _vehicles.Count - 1; i >= 0; i--)
			if (!_vehicles[i].Seen)
				Remove(i);

		_soldiers.Button.Visible = _idle.Count > 0;
		if (_soldiers.Shown != _idle.Count)
		{
			_soldiers.Shown = _idle.Count;
			_soldiers.Number.Text = _idle.Count.ToString();
		}
		Paint(hud, _soldiers, false, 1f);
	}

	private void ShowCrew(Slot slot, TeamEntity vehicle)
	{
		int aboard = vehicle.NetAboard;
		if (slot.Shown == aboard)
			return;
		slot.Shown = aboard;
		slot.Number.Text = $"{aboard}/{vehicle.Seats}";
		slot.Number.Modulate = aboard < vehicle.CrewSize ? ShortCrewColor : Colors.White;
		slot.Button.TooltipText = $"{slot.Kind} - {aboard} of {vehicle.Seats} aboard, crew {vehicle.CrewSize}";
	}

	private void Paint(BattleHud hud, Slot slot, bool lit, float alpha)
	{
		slot.Icon.Texture = hud.IconFor(slot.Kind);
		slot.Icon.Modulate = new Color(lit ? hud.SelectedColor : hud.FriendlyColor, alpha);
		if (slot.Lit == lit)
			return;
		slot.Lit = lit;
		slot.Button.AddThemeStyleboxOverride("normal", lit ? _lit : _normal);
		slot.Button.AddThemeStyleboxOverride("hover", lit ? _lit : _hover);
	}

	private Slot SlotOf(string id, Spotting.MarkKind kind)
	{
		foreach (var slot in _vehicles)
			if (slot.Id == id)
				return slot;

		int at = 0;
		while (at < _vehicles.Count && (_vehicles[at].Kind < kind
			|| (_vehicles[at].Kind == kind && string.CompareOrdinal(_vehicles[at].Id, id) < 0)))
			at++;
		var added = CreateSlot(kind, id);
		_vehicles.Insert(at, added);
		MoveChild(added.Button, at + 1);   // after the soldiers
		return added;
	}

	private void Remove(int index)
	{
		var button = _vehicles[index].Button;
		_vehicles.RemoveAt(index);
		RemoveChild(button);
		button.QueueFree();
	}

	private void OnClicked(Slot slot, bool look)
	{
		var input = PlayerInput.Current;
		if (input == null)
			return;

		var unit = slot == _soldiers ? PickIdle(look) : slot.Unit;
		if (!look)
			input.SelectRequest = unit;
		else if (slot != _soldiers)
			input.LookAtRequest = slot.Spot;
		else if (unit != null)
			input.LookAtRequest = new Vector2(unit.GlobalPosition.X, unit.GlobalPosition.Z);
	}

	/// <summary>The idle soldier last picked, while he is still idle; the next one once he is selected already.</summary>
	private TeamEntity PickIdle(bool look)
	{
		if (_idle.Count == 0)
			return null;
		int last = _idle.IndexOf(_lastIdle);
		bool stay = last >= 0 && (look || !_lastIdle.IsSelected);
		return _lastIdle = _idle[stay ? last : (last + 1) % _idle.Count];
	}

	private Slot CreateSlot(Spotting.MarkKind kind, string id)
	{
		var slot = new Slot { Id = id, Kind = kind };
		slot.Button = new Button
		{
			CustomMinimumSize = new Vector2(SlotSize, SlotSize),
			// Never takes keyboard focus: Space (move) would press it.
			FocusMode = FocusModeEnum.None,
		};
		slot.Button.AddThemeStyleboxOverride("normal", _normal);
		slot.Button.AddThemeStyleboxOverride("hover", _hover);
		slot.Button.AddThemeStyleboxOverride("pressed", _lit);
		// On the press, both buttons: the row can shift from under the mouse before the release.
		slot.Button.GuiInput += @event =>
		{
			if (@event is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left or MouseButton.Right } click)
				OnClicked(slot, click.ButtonIndex == MouseButton.Right);
		};

		slot.Icon = new TextureRect
		{
			ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
			StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
			MouseFilter = MouseFilterEnum.Ignore,
		};
		slot.Button.AddChild(slot.Icon);
		slot.Icon.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
		(slot.Icon.OffsetLeft, slot.Icon.OffsetTop, slot.Icon.OffsetRight, slot.Icon.OffsetBottom) = (5, 1, -5, -9);

		slot.Number = new Label
		{
			HorizontalAlignment = HorizontalAlignment.Center,
			VerticalAlignment = VerticalAlignment.Bottom,
			MouseFilter = MouseFilterEnum.Ignore,
		};
		slot.Number.AddThemeFontSizeOverride("font_size", 12);
		slot.Number.AddThemeConstantOverride("outline_size", 4);
		slot.Number.AddThemeColorOverride("font_outline_color", Colors.Black);
		slot.Button.AddChild(slot.Number);
		slot.Number.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

		AddChild(slot.Button);
		return slot;
	}
}
