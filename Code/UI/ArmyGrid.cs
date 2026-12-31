using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using tacticals.Code.Game;

/// <summary>
/// The army setup grid with its unit catalog: pick a unit or crate, click a cell to place it,
/// right click a placed one to take it away. Drawn with the in-game icons (the minimap's unit
/// icons, the crates' content icons) in the command palette's style.
/// Used by StartMenu and PrepareForBattle; the layout moves between them as a string (GetLayout/SetLayout).
/// </summary>
public partial class ArmyGrid : VBoxContainer
{
    private const int ARMY_GRID_ROWS = ArmyLimits.GRID_ROWS;
    private const int ARMY_GRID_COLS = ArmyLimits.GRID_COLS;

    // Low byte is the number of grid cells the unit takes: 1 = 1x1, 2 = 2x1, 4 = 2x2.
    // The values are what saved layouts carry: never renumber them.
    private enum UnitType
    {
        NONE = 0,
        SOLDIER = 0x0100 | ArmyLimits.SOLDIER_CELLS,
        TANK = 0x0200 | ArmyLimits.TANK_CELLS,
        MOTORCYCLE = 0x0302,
        TRUCK = 0x0404,
        HELICOPTER = 0x0500 | ArmyLimits.HELI_CELLS,
        ARTILERY = 0x0600 | ArmyLimits.ARTILLERY_CELLS,
        TRASH = 0x0700,
        CRATE_TOWER = 0x0800 | ArmyLimits.CRATE_CELLS,
        CRATE_TURRET = 0x0900 | ArmyLimits.CRATE_CELLS,
        CRATE_GRENADES = 0x0A00 | ArmyLimits.CRATE_CELLS,
        CRATE_SANDBAGS = 0x0B00 | ArmyLimits.CRATE_CELLS,
        CRATE_TRENCH = 0x0C00 | ArmyLimits.CRATE_CELLS,
        CRATE_ROCKETS = 0x0D00 | ArmyLimits.ROCKET_CRATE_CELLS,
    }

    /// <summary>One entry of the catalog: what it places, its name and its in-game icon.</summary>
    private record CatalogEntry(UnitType Unit, string Name, string IconPath, bool IsCrate);

    /// <summary>What can be picked, in catalog order. A layout's units not listed here are dropped.</summary>
    private static readonly CatalogEntry[] Catalog =
    {
        new(UnitType.SOLDIER, "Soldier", "res://Assets/UI/Minimap/Soldier.svg", false),
        new(UnitType.TANK, "Tank", "res://Assets/UI/Minimap/Tank.svg", false),
        new(UnitType.HELICOPTER, "Helicopter", "res://Assets/UI/Minimap/Heli.svg", false),
        new(UnitType.ARTILERY, "Artillery", "res://Assets/UI/Minimap/Artillery.svg", false),
        new(UnitType.CRATE_TOWER, "Tower crate", "res://Assets/UI/Crates/SmallTower.svg", true),
        new(UnitType.CRATE_TURRET, "Turret crate", "res://Assets/UI/Crates/BrowningTurret.svg", true),
        new(UnitType.CRATE_GRENADES, "Grenade crate", "res://Assets/UI/Crates/Grenades.svg", true),
        new(UnitType.CRATE_SANDBAGS, "Sandbag crate", "res://Assets/UI/Crates/Sandbags.svg", true),
        new(UnitType.CRATE_TRENCH, "Trench crate", "res://Assets/UI/Crates/Trench.svg", true),
        new(UnitType.CRATE_ROCKETS, "Rocket crate", "res://Assets/UI/Crates/Rockets.svg", true),
    };

    // Same defaults as BattleHud's palette, so the menu and the battle look alike.
    [Export] public Color FriendlyColor = new(0.2f, 0.6f, 1f);
    [Export] public Color CrateColor = new(0.95f, 0.78f, 0.35f);
    [Export] public Color SelectedColor = new(0.7f, 0.95f, 1f);
    [Export] public Color CellColor = new(0f, 0f, 0f, 0.35f);
    [Export] public Color LineColor = new(1f, 1f, 1f, 0.08f);
    [Export] public Color PlaceOkColor = new(0.4f, 1f, 0.5f, 0.35f);
    [Export] public Color PlaceBadColor = new(1f, 0.3f, 0.3f, 0.35f);
    [Export] public int CatalogSlotSize = 72;

    // Boxes: catalog slots, placed units and the grid itself. The defaults are the battle HUD's dark
    // look; the menus (Field Tabs theme) set olive units, ochre crates, square corners and a stripe.
    [Export] public Color SlotColor = new(0, 0, 0, 0.55f);
    [Export] public Color CrateSlotColor = new(0, 0, 0, 0.55f);
    [Export] public Color SlotArmedColor = new(0.1f, 0.3f, 0.5f, 0.85f);
    [Export] public Color UnitBoxColor = new(0.05f, 0.08f, 0.12f, 0.85f);
    [Export] public Color CrateBoxColor = new(0.05f, 0.08f, 0.12f, 0.85f);
    [Export] public Color GridColor = new(0, 0, 0, 0.25f);
    /// <summary>Left-edge stripe of the catalog slots; none when StripeWidth is 0.</summary>
    [Export] public Color StripeColor = new(0, 0, 0, 0);
    [Export] public int StripeWidth = 0;
    [Export] public int CornerRadius = 3;

    private record UnitPlacement
    {
        public UnitType Unit;
        public int Id;
    }

    // One placed unit, anchored at its top-left cell; what GetLayout/SetLayout carry.
    private record PlacedUnit(UnitType Unit, int Row, int Col);

    /// <summary>The player placed or removed a unit (not raised by SetLayout).</summary>
    public event Action LayoutChanged;

    private bool _editable = true;

    /// <summary>False once the army is sent (Deploy): the grid is shown but can't be changed.</summary>
    public bool Editable
    {
        get => _editable;
        set
        {
            _editable = value;
            if (!value)
                _selectedUnit = UnitType.NONE;
            foreach (var (button, _, _) in _slots.Values)
                button.Disabled = !value;
            _hoverCell = new Vector2I(-1, -1);
            if (IsNodeReady())
                Refresh();
        }
    }

    private UnitPlacement[][] _army;
    private Panel _gridPanel;
    private HBoxContainer _catalogSlots;
    private UnitType _selectedUnit;
    private int _unitId;
    /// <summary>The cell under the mouse, or (-1, -1) when it is off the grid.</summary>
    private Vector2I _hoverCell = new(-1, -1);
    private readonly Dictionary<UnitType, Texture2D> _icons = new();
    private readonly Dictionary<UnitType, (Button Button, TextureRect Icon, Label Count)> _slots = new();
    private StyleBoxFlat _slotNormal, _slotHover, _crateSlotNormal, _crateSlotHover, _slotArmed, _unitBox, _unitBoxHover, _crateBox, _crateBoxHover;

    public override void _Ready()
    {
        _gridPanel = GetNode<Panel>("GridPanel");
        _catalogSlots = GetNode<HBoxContainer>("Catalog/Slots");

        _slotNormal = SlotStyle(SlotColor, true);
        _slotHover = SlotStyle(Hovered(SlotColor), true);
        _crateSlotNormal = SlotStyle(CrateSlotColor, true);
        _crateSlotHover = SlotStyle(Hovered(CrateSlotColor), true);
        _slotArmed = SlotStyle(SlotArmedColor, true);
        _unitBox = SlotStyle(UnitBoxColor, false);
        _unitBoxHover = SlotStyle(Hovered(UnitBoxColor), false);
        _crateBox = SlotStyle(CrateBoxColor, false);
        _crateBoxHover = SlotStyle(Hovered(CrateBoxColor), false);

        foreach (var entry in Catalog)
            _icons[entry.Unit] = GD.Load<Texture2D>(entry.IconPath);

        _gridPanel.AddThemeStyleboxOverride("panel", SlotStyle(GridColor, false));
        _gridPanel.Draw += DrawGrid;
        _gridPanel.GuiInput += OnGridPanelInput;
        _gridPanel.MouseExited += () => SetHoverCell(new Vector2I(-1, -1));

        BuildCatalog();
        ArmyGridInit();
        Refresh();
    }

    private void ArmyGridInit()
    {
        _unitId = 0;
        _army = new UnitPlacement[ARMY_GRID_ROWS][];
        for (int r = 0; r < ARMY_GRID_ROWS; r++)
        {
            _army[r] = new UnitPlacement[ARMY_GRID_COLS];
            for (int c = 0; c < ARMY_GRID_COLS; c++)
                _army[r][c] = new UnitPlacement { Unit = UnitType.NONE, Id = 0 };
        }
    }

    /// <summary>Placed units as a string, to hand to another ArmyGrid with SetLayout.</summary>
    public string GetLayout()
    {
        var units = PlacedUnits().Select(p => new PlacedUnit(p.Unit, p.Row, p.Col)).ToList();
        return System.Text.Json.JsonSerializer.Serialize(units);
    }

    public void SetLayout(string layout)
    {
        ArmyGridInit();
        if (!String.IsNullOrEmpty(layout))
        {
            var units = System.Text.Json.JsonSerializer.Deserialize<List<PlacedUnit>>(layout);
            foreach (var u in units)
            {
                // Units the catalog no longer offers (motorcycle, truck) are dropped.
                if (!Catalog.Any(e => e.Unit == u.Unit))
                    continue;
                var coords = new Vector2I(u.Col, u.Row);
                if (IsEnoughSpaceForUnit(coords, u.Unit))
                    PlaceUnit(coords, u.Unit);
            }
        }

        Refresh();
    }

    public ArmySetup ToArmySetup()
    {
        ArmySetup aSetup = new ArmySetup();

        foreach (var (unit, _, _) in PlacedUnits())
        {
            switch (unit)
            {
                case UnitType.SOLDIER:
                    aSetup.SoldierCount++;
                    break;
                case UnitType.TANK:
                    aSetup.TankCount++;
                    break;
                case UnitType.HELICOPTER:
                    aSetup.HeliCount++;
                    break;
                case UnitType.ARTILERY:
                    aSetup.ArtiCount++;
                    break;
                case UnitType.CRATE_TOWER:
                    aSetup.TowerCrateCount++;
                    break;
                case UnitType.CRATE_TURRET:
                    aSetup.TurretCrateCount++;
                    break;
                case UnitType.CRATE_GRENADES:
                    aSetup.GrenadeCrateCount++;
                    break;
                case UnitType.CRATE_SANDBAGS:
                    aSetup.SandbagCrateCount++;
                    break;
                case UnitType.CRATE_TRENCH:
                    aSetup.TrenchCrateCount++;
                    break;
                case UnitType.CRATE_ROCKETS:
                    aSetup.RocketCrateCount++;
                    break;
            }
        }

        return aSetup;
    }

    /// <summary>Every placed unit once, at its top-left cell (row-major order reaches it first).</summary>
    private IEnumerable<(UnitType Unit, int Row, int Col)> PlacedUnits()
    {
        var seen = new HashSet<int>();
        for (int r = 0; r < ARMY_GRID_ROWS; r++)
            for (int c = 0; c < ARMY_GRID_COLS; c++)
            {
                var placement = _army[r][c];
                if (placement.Unit != UnitType.NONE && seen.Add(placement.Id))
                    yield return (placement.Unit, r, c);
            }
    }

    #region Catalog

    private void BuildCatalog()
    {
        foreach (Node child in _catalogSlots.GetChildren())
            child.QueueFree();
        _slots.Clear();

        bool cratesStarted = false;
        foreach (var entry in Catalog)
        {
            if (entry.IsCrate && !cratesStarted)
            {
                cratesStarted = true;
                _catalogSlots.AddChild(new VSeparator { CustomMinimumSize = new Vector2(12, 0) });
            }
            _catalogSlots.AddChild(CreateSlot(entry));
        }
    }

    /// <summary>One catalog slot, like a command palette slot: the icon, its size, how many are placed.</summary>
    private Button CreateSlot(CatalogEntry entry)
    {
        var (w, h) = Footprint(entry.Unit);
        var button = new Button
        {
            CustomMinimumSize = new Vector2(CatalogSlotSize, CatalogSlotSize),
            FocusMode = FocusModeEnum.None,
            TooltipText = $"{entry.Name} ({w}x{h})",
        };
        var (normal, hover) = SlotStyles(entry);
        button.AddThemeStyleboxOverride("normal", normal);
        button.AddThemeStyleboxOverride("hover", hover);
        button.AddThemeStyleboxOverride("pressed", _slotArmed);
        button.AddThemeStyleboxOverride("disabled", normal);
        button.AddThemeStyleboxOverride("focus", new StyleBoxEmpty());
        button.Pressed += () => SelectUnit(_selectedUnit == entry.Unit ? UnitType.NONE : entry.Unit);

        var icon = new TextureRect
        {
            Texture = _icons[entry.Unit],
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        icon.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        const int pad = 10;
        icon.OffsetLeft = icon.OffsetTop = pad;
        icon.OffsetRight = icon.OffsetBottom = -pad;
        button.AddChild(icon);

        var size = OutlinedLabel($"{w}x{h}", 13);
        size.Position = new Vector2(4, 1);
        button.AddChild(size);

        var count = OutlinedLabel("", 13);
        count.HorizontalAlignment = HorizontalAlignment.Right;
        count.SetAnchorsAndOffsetsPreset(LayoutPreset.BottomRight);
        count.GrowHorizontal = GrowDirection.Begin;
        count.GrowVertical = GrowDirection.Begin;
        count.OffsetRight = -4;
        count.OffsetBottom = -1;
        button.AddChild(count);

        _slots[entry.Unit] = (button, icon, count);
        return button;
    }

    private void SelectUnit(UnitType unit)
    {
        _selectedUnit = unit;
        Refresh();
    }

    private static Label OutlinedLabel(string text, int fontSize)
    {
        var label = new Label { Text = text, MouseFilter = MouseFilterEnum.Ignore };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        label.AddThemeConstantOverride("outline_size", 4);
        label.AddThemeColorOverride("font_outline_color", Colors.Black);
        return label;
    }

    #endregion

    /// <summary>Redraws the grid and brings the catalog (armed slot, counts) and the summary up to date.</summary>
    private void Refresh()
    {
        var counts = PlacedUnits().GroupBy(p => p.Unit).ToDictionary(g => g.Key, g => g.Count());
        foreach (var entry in Catalog)
        {
            var (button, icon, count) = _slots[entry.Unit];
            bool armed = entry.Unit == _selectedUnit;
            var (normal, hover) = SlotStyles(entry);
            button.AddThemeStyleboxOverride("normal", armed ? _slotArmed : normal);
            button.AddThemeStyleboxOverride("hover", armed ? _slotArmed : hover);
            icon.Modulate = armed ? SelectedColor : ColorOf(entry.Unit);
            count.Text = counts.TryGetValue(entry.Unit, out var n) ? $"×{n}" : "";
        }

        _gridPanel.QueueRedraw();
    }

    #region Grid

    private void DrawGrid()
    {
        var cell = CellSize();
        const float gap = 2f;

        for (int r = 0; r < ARMY_GRID_ROWS; r++)
            for (int c = 0; c < ARMY_GRID_COLS; c++)
                if (_army[r][c].Unit == UnitType.NONE)
                    _gridPanel.DrawRect(new Rect2(new Vector2(c, r) * cell + Vector2.One * gap, cell - Vector2.One * gap * 2), CellColor);

        for (int c = 1; c < ARMY_GRID_COLS; c++)
            _gridPanel.DrawLine(new Vector2(c * cell.X, 0), new Vector2(c * cell.X, _gridPanel.Size.Y), LineColor);
        for (int r = 1; r < ARMY_GRID_ROWS; r++)
            _gridPanel.DrawLine(new Vector2(0, r * cell.Y), new Vector2(_gridPanel.Size.X, r * cell.Y), LineColor);

        foreach (var (unit, row, col) in PlacedUnits())
        {
            var (w, h) = Footprint(unit);
            var rect = new Rect2(new Vector2(col, row) * cell + Vector2.One * gap, new Vector2(w, h) * cell - Vector2.One * gap * 2);
            bool hovered = _hoverCell.X >= 0 && _army[_hoverCell.Y][_hoverCell.X].Id == _army[row][col].Id;
            bool crate = IsCrate(unit);
            _gridPanel.DrawStyleBox(crate ? (hovered ? _crateBoxHover : _crateBox) : (hovered ? _unitBoxHover : _unitBox), rect);
            DrawIcon(unit, rect, ColorOf(unit));
        }

        // Where the armed unit would go, green if it fits.
        if (_hoverCell.X >= 0 && _selectedUnit != UnitType.NONE)
        {
            var (w, h) = Footprint(_selectedUnit);
            bool fits = IsEnoughSpaceForUnit(_hoverCell, _selectedUnit);
            var size = new Vector2(Math.Min(w, ARMY_GRID_COLS - _hoverCell.X), Math.Min(h, ARMY_GRID_ROWS - _hoverCell.Y));
            var rect = new Rect2(new Vector2(_hoverCell.X, _hoverCell.Y) * cell + Vector2.One * gap, size * cell - Vector2.One * gap * 2);
            _gridPanel.DrawRect(rect, fits ? PlaceOkColor : PlaceBadColor);
            if (fits)
                DrawIcon(_selectedUnit, rect, new Color(SelectedColor, 0.5f));
        }

    }

    /// <summary>The unit's icon, centred in <paramref name="rect"/> at its aspect, with some margin.</summary>
    private void DrawIcon(UnitType unit, Rect2 rect, Color color)
    {
        if (!_icons.TryGetValue(unit, out var texture) || texture == null)
            return;
        var side = Math.Min(rect.Size.X, rect.Size.Y) * 0.8f;
        var texSize = texture.GetSize();
        var scale = side / Math.Max(texSize.X, texSize.Y);
        var size = texSize * scale;
        _gridPanel.DrawTextureRect(texture, new Rect2(rect.GetCenter() - size / 2, size), false, color);
    }

    private Color ColorOf(UnitType unit) => IsCrate(unit) ? CrateColor : FriendlyColor;

    private static bool IsCrate(UnitType unit) => Catalog.FirstOrDefault(e => e.Unit == unit)?.IsCrate == true;

    private (StyleBoxFlat Normal, StyleBoxFlat Hover) SlotStyles(CatalogEntry entry) =>
        entry.IsCrate ? (_crateSlotNormal, _crateSlotHover) : (_slotNormal, _slotHover);

    /// <summary>A box colour under the mouse: a little lighter, and opaque-er when see-through.</summary>
    private static Color Hovered(Color c) => new(c.Lightened(0.12f), Math.Min(1f, c.A + 0.2f));

    private Vector2 CellSize() => new(_gridPanel.Size.X / ARMY_GRID_COLS, _gridPanel.Size.Y / ARMY_GRID_ROWS);

    private Vector2I CellAt(Vector2 local)
    {
        var cell = CellSize();
        if (local.X < 0 || local.Y < 0 || local.X >= _gridPanel.Size.X || local.Y >= _gridPanel.Size.Y)
            return new Vector2I(-1, -1);
        return new Vector2I(
            Mathf.Clamp((int)(local.X / cell.X), 0, ARMY_GRID_COLS - 1),
            Mathf.Clamp((int)(local.Y / cell.Y), 0, ARMY_GRID_ROWS - 1));
    }

    private void SetHoverCell(Vector2I cell)
    {
        if (cell == _hoverCell)
            return;
        _hoverCell = cell;
        _gridPanel.QueueRedraw();
    }

    private void OnGridPanelInput(InputEvent @event)
    {
        if (!_editable)
            return;

        if (@event is InputEventMouseMotion motion)
            SetHoverCell(CellAt(motion.Position));

        if (@event is InputEventMouseButton mb && mb.Pressed)
        {
            var coords = CellAt(mb.Position);
            if (coords.X < 0)
                return;

            if (mb.ButtonIndex == MouseButton.Right)
                RemoveUnit(coords);
            else if (mb.ButtonIndex == MouseButton.Left)
            {
                if (_selectedUnit == UnitType.NONE)
                    return;
                if (!IsEnoughSpaceForUnit(coords, _selectedUnit))
                    return;
                PlaceUnit(coords, _selectedUnit);
            }
            else
                return;
            Refresh();
            LayoutChanged?.Invoke();
        }
    }

    #endregion

    /// <summary>Width and height in cells, from the low byte of the unit type.</summary>
    private static (int W, int H) Footprint(UnitType uType) => ((int)uType & 0xFF) switch
    {
        2 => (2, 1),
        4 => (2, 2),
        _ => (1, 1),
    };

    private bool IsEnoughSpaceForUnit(Vector2I coords, UnitType uType)
    {
        if (uType == UnitType.NONE || uType == UnitType.TRASH)
            return false;

        var (w, h) = Footprint(uType);
        if (coords.X < 0 || coords.Y < 0 || coords.X + w > ARMY_GRID_COLS || coords.Y + h > ARMY_GRID_ROWS)
            return false;

        for (int r = coords.Y; r < coords.Y + h; r++)
            for (int c = coords.X; c < coords.X + w; c++)
                if (_army[r][c].Unit != UnitType.NONE)
                    return false;
        return true;
    }

    private void RemoveUnit(Vector2I coords)
    {
        int delId = _army[coords.Y][coords.X].Id;
        if (delId == 0)
            return;

        foreach (var row in _army)
            foreach (var placement in row)
                if (placement.Id == delId)
                {
                    placement.Unit = UnitType.NONE;
                    placement.Id = 0;
                }
    }

    private void PlaceUnit(Vector2I coords, UnitType uType)
    {
        _unitId++;
        var (w, h) = Footprint(uType);
        for (int r = coords.Y; r < coords.Y + h; r++)
            for (int c = coords.X; c < coords.X + w; c++)
            {
                _army[r][c].Unit = uType;
                _army[r][c].Id = _unitId;
            }
    }

    /// <param name="slot">A catalog slot (a control): gets the stripe on its left edge.</param>
    private StyleBoxFlat SlotStyle(Color background, bool slot)
    {
        var style = new StyleBoxFlat { BgColor = background };
        style.SetCornerRadiusAll(CornerRadius);
        if (slot && StripeWidth > 0)
        {
            style.BorderWidthLeft = StripeWidth;
            style.BorderColor = StripeColor;
        }
        return style;
    }
}
