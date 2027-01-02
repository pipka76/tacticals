using System;
using System.Diagnostics;
using Godot;
using tacticals.Code.Game;

public partial class PlayerInput : MultiplayerSynchronizer
{
	private bool _processEnabled;
	private float _draggingBeginTime;
	private bool _possibleDragging;
	/// <summary>The left button went down on one of the HUD's controls (BattleHud.IsPointerOverControls): until it is let go, it isn't a battlefield click.</summary>
	private bool _pressOnHud;
	
	/// <summary>
	/// What zooming goes between: closest (0) to furthest (1). Heights are metres over the ground,
	/// pitches degrees, Notches the wheel steps from one end to the other.
	/// </summary>
	private readonly record struct ZoomRange(
		float NearFov, float FarFov, float NearHeight, float FarHeight, float NearPitch, float FarPitch, float Start, float Notches);

	// A player stays close, through one narrow lens (only the camera moves), for a toy-like look.
	private static readonly ZoomRange PLAYER_ZOOM = new(35f, 35f, 25f, 110f, -40f, -55f, 0.5f, 25f);
	// A spectator needs the whole battle in view.
	private static readonly ZoomRange SPECTATOR_ZOOM = new(5f, 120f, 5f, 300f, -15f, -60f, 0.39f, 57.5f);
	private const float YAW_SENSITIVITY = 0.005f; // radians per pixel
	private const float EDGE_YAW_PERCENT = 0.05f; // 5% of viewport width on each side
	private const float EDGE_YAW_SPEED   = 1.75f; // radians/sec at the extreme edge
	private float _groundLevel = 0;
	
	public Godot.Vector2 PlayerMove = Godot.Vector2.Zero;
	public bool IsSelecting;
	public bool IsMoveArmy;
	private bool _IsMoveArmyReleased;
	/// <summary>True once per release of "move_army"; reading it consumes the flag.</summary>
	public bool IsMoveArmyReleased
	{
		get
		{
			if (_IsMoveArmyReleased)
			{
				_IsMoveArmyReleased = false;
				return true;
			}

			return _IsMoveArmyReleased;
		}
	}
	public bool IsDragging;
	public bool IsBoarding;
	public bool IsExiting;
	public bool IsPatrolArmy;
	public bool IsBuilding;
	public bool IsFiring;
	public bool IsSmoking;
	private bool _IsCancelPressed;
	/// <summary>True once per right click / Esc; reading it consumes the flag. Backs out of placing a structure.</summary>
	public bool IsCancelPressed
	{
		get
		{
			if (_IsCancelPressed)
			{
				_IsCancelPressed = false;
				return true;
			}

			return _IsCancelPressed;
		}
	}
	private bool _IsPatrolArmyReleased;
    public bool IsPatrolArmyReleased 
	{ 
		get 
		{
			if (_IsPatrolArmyReleased)
			{
				_IsPatrolArmyReleased = false;
				return true;
            }

			return _IsPatrolArmyReleased;
        } 
	}
    public bool MapToggle;
	public bool DebugToggle;
	/// <summary>
	/// Which command the held modifier keys are aiming, independent of the confirm click.
	/// Derived state, so it is not replicated - see UpdateCommandMode.
	/// </summary>
	public CommandMode Mode = CommandMode.None;
	/// <summary>
	/// The command picked on the palette (number key or icon click) - Player arms and ends it.
	/// It stays the mode until ended, so clicks give it without holding anything. Local only.
	/// </summary>
	public CommandMode ArmedMode = CommandMode.None;
	/// <summary>
	/// Palette slot (0-based) picked this frame by a number key or an icon click, or -1. Player
	/// reads and resets it.
	/// </summary>
	public int PaletteSlotPressed = -1;
	/// <summary>World XZ the camera should look at (a clicked notification, a click on the corner map), or null. Player reads and resets it.</summary>
	public Vector2? LookAtRequest;
	/// <summary>A unit of ours to select (its icon on the UnitStrip was clicked), or null. Player reads and resets it.</summary>
	public TeamEntity SelectRequest;
	/// <summary>0 (closest) to 1 (furthest); null until first zoomed, the range's Start.</summary>
	private float? _zoom;
	private static ZoomRange Range => Spectating.IsSpectating ? SPECTATOR_ZOOM : PLAYER_ZOOM;
	private float Zoom => _zoom ?? Range.Start;
	public float CameraFov => Mathf.Lerp(Range.NearFov, Range.FarFov, Zoom);
	/// <summary>Camera pitch in radians, despite the name.</summary>
	public float CameraDegX => Mathf.DegToRad(Mathf.Lerp(Range.NearPitch, Range.FarPitch, Zoom));
	/// <summary>Squared, so zooming is finer close to the ground.</summary>
	public float CameraY => _groundLevel + Mathf.Lerp(Range.NearHeight, Range.FarHeight, Zoom * Zoom);
	public float CameraYaw = 0f;

	public static PlayerInput Current
	{
		get;
		internal set;
	}

	public float GroundLevel => _groundLevel;

	public void SetGroundLevel(float val)
	{
		_groundLevel = val;
	}

	public override void _Input(InputEvent @event)
	{
		if (!_processEnabled)
			return;

		// if (@event is InputEventMouseMotion mm)
		// {
		// 	// Positive mouse X => rotate right
		// 	//CameraYaw -= mm.Relative.X * YAW_SENSITIVITY;
		// 	var viewport = GetViewport();
		// 	float width = viewport.GetVisibleRect().Size.X;
		// 	float edge = width * 0.05f;
		// 	float mouseX = viewport.GetMousePosition().X;
		//
		// 	if (mouseX <= edge || mouseX >= (width - edge))
		// 	{
		// 		// Positive mouse X => rotate right
		// 		CameraYaw -= mm.Relative.X * YAW_SENSITIVITY;
		// 	}
		// 	return;
		// }

		// The big map has the mouse: no zooming the battlefield underneath.
		if (BattleHud.Current?.IsMapOpen == true)
			return;

		// Zoom handling (trackpad)
		if (@event is InputEventPanGesture pg)
		{
			AdjustZoom(pg.GetDelta().Y / 2f);
			return;
		}

		// Zoom handling (mouse wheel)
		if (@event is InputEventMouseButton mb && mb.Pressed)
		{
			switch (mb.ButtonIndex)
			{
				case MouseButton.WheelUp:
					AdjustZoom(-1f);
					break;
				case MouseButton.WheelDown:
					AdjustZoom(+1f);
					break;
			}
		}
	}
	
	/// <summary>Zooms by this many wheel notches, out when positive.</summary>
	private void AdjustZoom(float notches)
	{
		_zoom = Mathf.Clamp(Zoom + notches / Range.Notches, 0f, 1f);
	}
	
	public override void _Ready()
	{
		Current = this;
		// Only process for the local player
		_processEnabled = true;
		//_processEnabled = GetMultiplayerAuthority() == Multiplayer.GetUniqueId();
		//SetProcess(_processEnabled);
	}
	
	public override void _Process(double delta)
	{
		// Edge-based camera yaw: rotate left when cursor is near the left edge,
		// rotate right when cursor is near the right edge.
		// This is continuous (doesn't require mouse movement).
		var viewport = GetViewport();
		float width = viewport.GetVisibleRect().Size.X;
		bool mapOpen = BattleHud.Current?.IsMapOpen == true;
		// Nor while pointing at a notification or the corner map: they sit at that edge.
		if (width > 0f && !mapOpen && BattleHud.Current?.IsPointerOverFeed != true
			&& BattleHud.Current?.IsPointerOverCornerMap != true
			&& Spectating.Current?.IsPointerOverFeed != true)
		{
			float edge = width * EDGE_YAW_PERCENT;
			float mouseX = viewport.GetMousePosition().X;

			// strength in [-1, 1]
			float strength = 0f;
			if (mouseX <= edge)
			{
				// left edge: strength goes 1 at x=0 -> 0 at x=edge
				strength = 1f - Mathf.Clamp(mouseX / edge, 0f, 1f);
			}
			else if (mouseX >= (width - edge))
			{
				// right edge: strength goes 0 at x=width-edge -> 1 at x=width
				strength = -Mathf.Clamp((mouseX - (width - edge)) / edge, 0f, 1f);
			}

			// Match existing convention: decreasing CameraYaw rotates right.
			CameraYaw += strength * EDGE_YAW_SPEED * (float)Spectating.RealDelta(delta);
		}
		
		if (IsSelecting && !_possibleDragging && !IsDragging && Input.IsActionPressed("select_entity"))
		{
			_draggingBeginTime = Time.GetTicksMsec() / 1000f;
			_possibleDragging = true;
		}

		if (_possibleDragging && ((Time.GetTicksMsec() / 1000f - _draggingBeginTime) > 0.5f))
		{
			IsDragging = true;
			IsSelecting = false;
		}

		if (Input.IsActionJustReleased("map_toggle"))
            MapToggle = !MapToggle;

        if (IsDragging && !Input.IsActionPressed("select_entity"))
			IsDragging = false;
		
//		if (!IsDragging)
			// A click on the HUD's controls is theirs, not the battlefield's.
			if (Input.IsActionJustPressed("select_entity"))
				_pressOnHud = BattleHud.Current?.IsPointerOverControls == true;
			IsSelecting = Input.IsActionPressed("select_entity") && !_pressOnHud;
			IsMoveArmy = Input.IsActionPressed("move_army");
			IsBoarding = Input.IsActionPressed("board_entity");
			IsExiting = Input.IsActionPressed("exit_entity");
			IsPatrolArmy = Input.IsActionPressed("patrol_army");
			IsBuilding = Input.IsActionPressed("build_entity");
			IsFiring = Input.IsActionPressed("fire_entity");
			IsSmoking = Input.IsActionPressed("smoke_entity");

        for (int i = 0; i < CommandPalette.SlotCount; i++)
        {
            if (Input.IsActionJustPressed($"command_{i + 1}"))
                PaletteSlotPressed = i;
        }

        // A right click on a unit's icon or the corner map moves the camera, it cancels nothing.
        if ((Input.IsActionJustPressed("context_menu") && BattleHud.Current?.IsPointerOverUnits != true
                && BattleHud.Current?.IsPointerOverCornerMap != true)
            || Input.IsActionJustPressed("ui_cancel"))
            _IsCancelPressed = true;

        if (Input.IsActionJustReleased("patrol_army"))
            _IsPatrolArmyReleased = true;

        if (Input.IsActionJustReleased("move_army"))
            _IsMoveArmyReleased = true;

        //		else
        //			IsSelecting = false;

        // The big map has the mouse: selecting, moving and patrolling work on it (Player turns the
        // click into a map point), the commands that need the battlefield itself don't.
        if (mapOpen)
        {
            IsBoarding = IsExiting = IsBuilding = IsFiring = IsSmoking = false;
            IsDragging = _possibleDragging = false;
            _IsCancelPressed = false;
        }

        // Before the start, or after the end: look around and select, but the server takes no orders.
        // A spectator gives none at all.
        if (BattleReferee.Current?.AcceptsOrders == false || Spectating.IsSpectating)
        {
            IsMoveArmy = IsPatrolArmy = IsBoarding = IsExiting = IsBuilding = IsFiring = IsSmoking = false;
            _IsMoveArmyReleased = _IsPatrolArmyReleased = false;
            PaletteSlotPressed = -1;
            ArmedMode = CommandMode.None;
        }

        var move = Input.GetVector("cam_left", "cam_right", "cam_forward", "cam_backward");
		// Rotate movement by camera yaw so WASD is relative to where the camera is looking.
		var move3 = new Vector3(move.X, 0f, move.Y).Rotated(Vector3.Up, CameraYaw);
		PlayerMove = new Vector2(move3.X, move3.Z);

        if (Input.IsActionJustReleased("debug_toggle"))
            DebugToggle = !DebugToggle;

        UpdateCommandMode();
    }

	/// <summary>
	/// Resolves the held modifiers down to a single aimed command; held keys win over the
	/// palette's armed command. The priority order has to match
	/// the dispatch in Player._Process exactly: if the two disagreed, the marker would promise one
	/// command and the click would issue another.
	/// </summary>
	private void UpdateCommandMode()
	{
		if (IsMoveArmy) Mode = CommandMode.Move;
		else if (IsBoarding) Mode = CommandMode.Board;
		else if (IsExiting) Mode = CommandMode.Exit;
		else if (IsPatrolArmy) Mode = CommandMode.Patrol;
		else if (IsBuilding) Mode = CommandMode.Build;
		else if (IsFiring) Mode = CommandMode.Fire;
		else if (IsSmoking) Mode = CommandMode.Smoke;
		// The big map lets only route commands and waypoints through, like the held keys above.
		else if (ArmedMode != CommandMode.None
			&& (BattleHud.Current?.IsMapOpen != true || CommandPalette.WorksOnMap(ArmedMode)))
			Mode = ArmedMode;
		else if (IsSelecting) Mode = CommandMode.Select;
		else Mode = CommandMode.None;
	}
}
