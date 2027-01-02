using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using Godot.NativeInterop;
using tacticals.Code.Game;

public partial class Player : Node3D
{
	// Player synchronized input.
	private PlayerInput _inputs;
	private Camera3D _godCamera;
	private float _moveToCooldown;
	/// <summary>A plain select press is held; on release it becomes a click or, past the drag threshold, a box.</summary>
	private bool _selectPressed;
	private bool _selectBoxing;
	private bool _wasSelecting;
	private Vector2 _selectStart;
	private ColorRect _selectBoxFill;
	private ReferenceRect _selectBoxBorder;
	private float _patrolCmdCooldown;
	/// <summary>Waypoints collected while "move_army" is held, committed on release.</summary>
	private readonly List<Vector3> _moveWaypoints = new List<Vector3>();
	private readonly List<Vector3> _patrolWaypoints = new List<Vector3>();
	private CommandCursor _commandCursor;
	private bool _explosionPrewarmed;
	/// <summary>While the waypoint command is armed: the next pin is red, not blue.</summary>
	private bool _waypointRed;
	/// <summary>The commands every selected unit can take; the palette dims the others.</summary>
	private readonly HashSet<CommandMode> _paletteCommon = new HashSet<CommandMode>();
	private readonly HashSet<CommandMode> _unitCommands = new HashSet<CommandMode>();
	/// <summary>This frame's ground pick, shared by every command handler and the marker.</summary>
	private bool _hasHover;
	private Vector3 _hoverPos;
	private Vector3 _hoverNormal = Vector3.Up;
	/// <summary>
	/// The structure being placed, between clicking a crate in build mode and confirming where it
	/// stands. While set, the mouse belongs to the placement and no other command is dispatched.
	/// </summary>
	private BuildSite _placement;
	private Crate _placementCrate;
	private readonly List<Soldier> _placementBuilders = new List<Soldier>();
	private Vector3 _placementPos;
	private Vector3 _placementNormal = Vector3.Up;
	private float _placementYaw;
	private bool _placementPlaceable;
	/// <summary>The click that picked the crate has been let go, so the next press is a fresh one.</summary>
	private bool _placementArmed;
	/// <summary>Position is pinned by a press; dragging from here aims the structure.</summary>
	private bool _placementAnchored;
    private Vector3 _homeBaseCoords;
	private TeamMembership _myTeam = TeamMembership.BLUE;

	/// <summary>The team this player commands. Set before the player enters the tree (IGameMap.SpawnPlayer).</summary>
	public TeamMembership Team
	{
		get => _myTeam;
		set => _myTeam = value;
	}
	
	#region MouseCursors
	private Texture2D _mouse_cursor_board;
	private Texture2D _mouse_cursor_moveto;
	private Texture2D _mouse_cursor_select;
	#endregion
	
	private const float CAM_MOVE_SPEED = 50f;
	/// <summary>Seconds a jump of the camera (the maps, a notification, a unit's icon) takes, however far.</summary>
	private const float GLIDE_SECONDS = 0.2f;
	private const float VIEW_DISTANCE = 1000f;
	private const float CLICK_COOLDOWN = 0.2f;
	private const float FORMATION_SPACING = 2f;   // distance between soldiers (XZ)
	private const float FORMATION_JITTER = 0.35f;   // random jitter factor (0..1)
	private const float PLACEMENT_MIN_DRAG = 0.5f;  // shorter drags keep the previous heading
	private const float BOX_MIN_DRAG = 6f;          // pixels; a shorter drag is still a click
	/// <summary>How far past the map edge the camera's look point may go, in metres.</summary>
	private const float VIEW_EDGE_MARGIN = 40f;
	/// <summary>
	/// Layer 5, "Picking": click-only colliders, for structures whose real colliders are too thin
	/// to hit with the mouse. Only the click rays here look at it - bullets and sight lines don't.
	/// </summary>
	private const uint PICK_LAYER = 0b10000;
	
	// Set by the authority, synchronized on spawn.
	[Export]
	public int PlayerId
	{
		get => _playerId;
		set
		{
			_playerId = value;
			// Give authority over the player input to the appropriate peer.
			GetNode("PlayerInput").SetMultiplayerAuthority(value);
		}
	}

	[Export]
	public Vector3 HomeBaseCoordinates
	{
		get => _homeBaseCoords;
		set
		{
			_homeBaseCoords = value;
		}
	}

	private int _playerId = 1;	
	// Called when the node enters the scene tree for the first time.
	public override void _Ready()
	{
		_inputs = GetNode<PlayerInput>("PlayerInput");
		_godCamera = GetNode<Camera3D>("GodCamera");
		_mouse_cursor_board = GD.Load<Texture2D>("res://Assets/UI/mouse_cursor_board.png");
		_mouse_cursor_moveto = GD.Load<Texture2D>("res://Assets/UI/mouse_cursor_moveto.png");
		_mouse_cursor_select = GD.Load<Texture2D>("res://Assets/UI/mouse_cursor_select.png");
		DeployArmy();

		_godCamera.SetCurrent(true);
		// The camera sits up to 300 units out; the default 0.05 near plane spends its depth
		// precision on the first hand-span in front of the lens and leaves ground overlays
		// shimmering against the terrain.
		_godCamera.Near = 1f;

		// Local player only - the marker is aiming feedback for whoever is holding the mouse.
		// TopLevel matters: _Process pans this node to move the camera, and the marker works in
		// world space.
		if (GetNode("PlayerInput").GetMultiplayerAuthority() == Multiplayer.GetUniqueId())
		{
			_commandCursor = new CommandCursor { Name = "CommandCursor", TopLevel = true };
			AddChild(_commandCursor);
			CreateSelectionBox();
			BattleHud.Current?.SetTeam(_myTeam);
			FogOfWar.Current?.SetTeam(_myTeam);
		}

		//Input.SetCustomMouseCursor(_mouse_cursor_select, Input.CursorShape.Arrow, new Vector2(0, 8));
		//Input.SetCustomMouseCursor(_mouse_cursor_moveto, Input.CursorShape.Cross, new Vector2(8, 10));
		//Input.SetCustomMouseCursor(_mouse_cursor_board, Input.CursorShape.PointingHand, new Vector2(8, 100));
		//Input.SetDefaultCursorShape(Input.CursorShape.Arrow);
	}

	private void DeployArmy()
	{
		// Offline sandbox only. In a network battle the game server spawns everybody's army.
		if (Multiplayer.MultiplayerPeer is not OfflineMultiplayerPeer)
			return;

		// just test
		var map = GetParent().GetParent() as IGameMap;
		if (map != null)
		{
			// Rect2 takes a SIZE, not an opposite corner: 7x5 box centred on (25, 50).
			var army = new List<TeamEntity>();
			var soldier = GD.Load<PackedScene>("res://Scenes/Game/Soldier.tscn");
			// The Demo spawns the army picked in PrepareForBattle instead (Plains.SpawnArmy).
			int ownSoldiers = Main3d.Current.Session.DemoArmyPicked ? 0 : 3;
			for (int i = 0; i < ownSoldiers; i++)
			{
				var s = (TeamEntity)soldier.Instantiate();
				s.SetMembership(_myTeam);
				map.SpawnEntity(s, new Vector2(200, 200));
				army.Add(s);
			}

			// testing the enemy soldier
			for (int i = 0; i < 4; i++)
			{
				var enemySoldier = (TeamEntity)soldier.Instantiate();
				// Tinted red by Soldier._Ready.
				enemySoldier.SetMembership(TeamMembership.RED, true);
				map.SpawnEntity(enemySoldier, new Vector2(133 - i*18, 76 + i*30));
				// Two of them round the same circuit from its other half.
				var circuit = new Vector2[]
				{
					new(135, 75), new(80, 75), new(76.3f, 115), new(76.3f, 167), new(120, 167), new(120, 125), new(135, 125),
				};
				int first = i == 2 || i == 1 ? 0 : 4;
				((Soldier)enemySoldier).Patrol(circuit.Skip(first).Concat(circuit.Take(first)).ToArray());
			}

            // var tank = GD.Load<PackedScene>("res://Scenes/Game/Tank.tscn");
            // var t = (TeamEntity)tank.Instantiate();
            // map.SpawnEntity(t);
            // _myArmy.Add(t); 
            //
            // var heli = GD.Load<PackedScene>("res://Scenes/Game/Heli.tscn");
            // var h = (TeamEntity)heli.Instantiate();
            // map.SpawnEntity(h);
            // _myArmy.Add(h); 

            var dest = GetMyBasePosition();
			// Build ring-scatter slots around the destination
			var slots = GameUtils.BuildRingScatterSlots(dest, 12, FORMATION_SPACING, FORMATION_JITTER);

			// Sort units by their current angle around the group's centroid,
			// and slots by their angle around the destination. This reduces crossing.
			var selected = army.Where(e => e is MovableTeamEntity).Cast<MovableTeamEntity>().ToList();
			Vector2 srcCentroid = ComputeCentroidXZ(selected);
			selected.Sort((a, b) =>
			{
				float aa = AngleOf(new Vector2(a.GlobalPosition.X, a.GlobalPosition.Z) - srcCentroid);
				float ab = AngleOf(new Vector2(b.GlobalPosition.X, b.GlobalPosition.Z) - srcCentroid);
				return aa.CompareTo(ab);
			});

			slots.Sort((p, q) =>
			{
				float ap = AngleOf(p - dest);
				float aq = AngleOf(q - dest);
				return ap.CompareTo(aq);
			});
			
			for (int i = 0; i < selected.Count; i++)
			{
				selected[i].PortTo(slots[i]);
			}

			/*
			var red = GD.Load<Material>("res://Assets/Game/red-team.tres");

			int i = 0;
			var aUnit = GameUtils.GenerateGrid(Godot.Vector2.Zero, 3,3, 1f);
			foreach (var au in aUnit)
			{
				var s = (Node3D)soldier.Instantiate();
				var mesh = s.GetNode<Node3D>("SoldierLevel1");
				var body = (MeshInstance3D)mesh.GetChild(1);
				body.MaterialOverride = red;
				s.Name = $"{Multiplayer.GetUniqueId()}-{i++}";
				map.SpawnEntity(s);
				((MovableTeamEntity)s).MoveTo(new Vector2(au.X, au.Y));
				_myArmy.Add((TeamEntity)s);
			}*/
		}
	}

	private Vector2 GetMyBasePosition()
	{
		// TODO
		// for testing only
		return new Vector2(20, 20);
	}

	/// <param name="skipBoarded">
	/// Look past units sitting inside something: they are hidden but keep their collider, so a click
	/// on a tower or vehicle would otherwise pick the soldier in it instead.
	/// </param>
	private Node MouseRaycastToEntity(uint collisionMask, bool skipBoarded = false)
	{
		var mousePos = GetViewport().GetMousePosition();
		var from = _godCamera.ProjectRayOrigin(mousePos);
		var to = from + _godCamera.ProjectRayNormal(mousePos) * VIEW_DISTANCE;
		var space = GetWorld3D().DirectSpaceState;
		var rayQuery = new PhysicsRayQueryParameters3D();
		rayQuery.From = from;
		rayQuery.To = to;
		rayQuery.CollisionMask = collisionMask;
		var skipped = new Godot.Collections.Array<Rid>();

		// Bounded: each pass excludes one more boarded unit.
		for (int i = 0; i < 8; i++)
		{
			rayQuery.Exclude = skipped;
			var result = space.IntersectRay(rayQuery);
			if (!result.TryGetValue("collider", out Variant collider) || collider.Obj == null)
				return null;

			if (skipBoarded && collider.Obj is TeamEntity te && te.IsInState(TeamEntityStates.BOARDED))
			{
				skipped.Add(te.GetRid());
				continue;
			}

			return collider.Obj as Node;
		}

		return null;
	}

	private TeamEntity MouseRaycastToTeamEntity()
	{
		var mousePos = GetViewport().GetMousePosition();
		var from = _godCamera.ProjectRayOrigin(mousePos);
		var to = from + _godCamera.ProjectRayNormal(mousePos) * VIEW_DISTANCE;
		var space = GetWorld3D().DirectSpaceState;
		var rayQuery = new PhysicsRayQueryParameters3D();
		rayQuery.From = from;
		rayQuery.To = to;
		rayQuery.CollisionMask = 0b011 | PICK_LAYER;
		
		var result = space.IntersectRay(rayQuery);
		if (result.TryGetValue("collider", out var v))
		{
			if (v.AsGodotObject() is Node hit)
			{
				var team = hit.GetParentOrNull<TeamEntity>();
				if (team != null) return team.IsFogged ? null : team;

				// If collider might be deeper than one level:
				for (Node n = hit; n != null; n = n.GetParent())
					if (n is TeamEntity t) return t.IsFogged ? null : t;
			}
		}
		
		return null;
	}

	/// <summary>
	/// Where the mouse is pointing on the ground, and the surface normal there. Called once per
	/// frame into _hoverPos/_hoverNormal - every command handler and the ground marker read those
	/// fields rather than raycasting for themselves, so what the player aims at and what a click
	/// resolves to can never be a frame apart.
	/// </summary>
	private bool MouseRaycastToTerrain(out Vector3 hitPos, out Vector3 hitNormal)
	{
		var mousePos = GetViewport().GetMousePosition();
		var from = _godCamera.ProjectRayOrigin(mousePos);
		var to = from + _godCamera.ProjectRayNormal(mousePos) * VIEW_DISTANCE;
		var space = GetWorld3D().DirectSpaceState;
		var rayQuery = new PhysicsRayQueryParameters3D();
		rayQuery.From = from;
		rayQuery.To = to;
		rayQuery.CollisionMask = 1;

		var result = space.IntersectRay(rayQuery);
		if (result.TryGetValue("position", out var posVar))
		{
			hitPos = posVar.AsVector3();
			hitNormal = result.TryGetValue("normal", out var normalVar) ? normalVar.AsVector3() : Vector3.Up;
			return true;
		}

		hitPos = Vector3.Inf;
		hitNormal = Vector3.Up;
		return false;
	}

	/// <summary><paramref name="xz"/> pulled into the map rectangle grown by <paramref name="margin"/> metres.</summary>
	private static Vector2 ClampToMap(IGameMap map, Vector2 xz, float margin)
	{
		var size = map.WorldSize;
		if (size == Vector2.Zero)
			return xz;

		return new Vector2(Mathf.Clamp(xz.X, -margin, size.X + margin), Mathf.Clamp(xz.Y, -margin, size.Y + margin));
	}

	/// <summary>Ground height at the point of the map nearest to <paramref name="xz"/> - off the map, that of its edge.</summary>
	private static float GroundHeightNear(IGameMap map, Vector2 xz)
	{
		// A hair inside: the height lookup counts the far edge itself as off the map.
		const float INSET = 0.01f;
		var size = map.WorldSize;
		if (size != Vector2.Zero)
			xz = new Vector2(Mathf.Clamp(xz.X, INSET, size.X - INSET), Mathf.Clamp(xz.Y, INSET, size.Y - INSET));

		return map.GetTerrainHeight(xz);
	}

	/// <summary>
	/// Keeps the point the camera looks at (screen centre on the ground) within
	/// <see cref="VIEW_EDGE_MARGIN"/> of the map, by sliding the whole rig back. It is the look point
	/// that is held, not the camera: the camera itself may hang out over the sea, so a unit on the
	/// edge can be brought to the middle of the screen from any side and at any zoom.
	/// </summary>
	private void KeepViewOnMap(IGameMap map)
	{
		if (map.WorldSize == Vector2.Zero)
			return;

		var cam = _godCamera.GlobalPosition;
		var forward = -_godCamera.GlobalBasis.Z;
		var cam2 = new Vector2(cam.X, cam.Z);

		// Looking almost level the look point runs off to the horizon - hold the camera itself then.
		var look = cam2;
		if (forward.Y < -0.05f)
		{
			float ground = GroundHeightNear(map, cam2);
			float t = (ground - cam.Y) / forward.Y;
			if (t > 0f)
				look = cam2 + new Vector2(forward.X, forward.Z) * t;
		}

		var shift = ClampToMap(map, look, VIEW_EDGE_MARGIN) - look;
		if (shift != Vector2.Zero)
			this.Position += new Vector3(shift.X, 0f, shift.Y);
	}

	/// <summary>
	/// Slides the rig so the camera looks at this ground point, keeping zoom and yaw. The camera rides
	/// at a height over the ground under the rig, which changes with the move, so it closes in by half steps (whole ones swing to and fro on a slope).
	/// </summary>
	private void LookAtGround(IGameMap map, Vector3 target)
	{
		for (int i = 0; i < 24; i++)
		{
			_inputs.SetGroundLevel(GroundHeightNear(map, new Vector2(this.GlobalPosition.X, this.GlobalPosition.Z)));
			_godCamera.Position = new Vector3(_godCamera.Position.X, _inputs.CameraY, _godCamera.Position.Z);
			var cam = _godCamera.GlobalPosition;
			var forward = -_godCamera.GlobalBasis.Z;
			// The pitch stays between -15 and -60 degrees (PlayerInput), so forward.Y is never 0.
			var look = cam + forward * ((target.Y - cam.Y) / forward.Y);
			this.Position += new Vector3(target.X - look.X, 0f, target.Z - look.Z) * 0.5f;
		}
	}

	/// <summary>A jump of the camera under way: the ground point it goes to, and where the rig and the ground under it were at the start.</summary>
	private sealed record Glide(Vector3 Target, Vector3 From, float FromGround)
	{
		public float Seconds;
	}
	private Glide _glide;

	/// <summary>Sends the camera gliding to look at this ground point. Another one on the way goes on from where it is.</summary>
	private void GlideTo(Vector3 target) => _glide = new Glide(target, this.Position, _inputs.GroundLevel);

	/// <summary>
	/// One frame of the glide. Where it ends is worked out anew each time, so zooming or turning on the
	/// way still ends on the spot. The height eases along too, instead of riding over every hill passed.
	/// </summary>
	private void UpdateGlide(IGameMap map, double delta)
	{
		// A long frame (ground drawn for the first time) must not skip the glide.
		_glide.Seconds += Mathf.Min((float)Spectating.RealDelta(delta), 1f / 30f);
		float t = Mathf.SmoothStep(0f, 1f, _glide.Seconds / GLIDE_SECONDS);

		LookAtGround(map, _glide.Target);
		KeepViewOnMap(map);
		if (t >= 1f)
		{
			_glide = null;
			return;
		}

		float ground = GroundHeightNear(map, new Vector2(this.GlobalPosition.X, this.GlobalPosition.Z));
		this.Position = _glide.From.Lerp(this.Position, t);
		_inputs.SetGroundLevel(Mathf.Lerp(_glide.FromGround, ground, t));
		// LookAtGround left the camera at the height of the end.
		_godCamera.Position = new Vector3(_godCamera.Position.X, _inputs.CameraY, _godCamera.Position.Z);
	}

	// Called every frame. 'delta' is the elapsed time since the previous frame.
	/// <summary>
	/// Draws a blast once just behind the ground in the middle of the view, hidden by it, so the
	/// first real explosion does not stall a frame compiling its shaders. Waits until the camera
	/// looks at some ground.
	/// </summary>
	private void PrewarmExplosion()
	{
		var from = _godCamera.GlobalPosition;
		var forward = -_godCamera.GlobalBasis.Z;
		var query = PhysicsRayQueryParameters3D.Create(from, from + forward * VIEW_DISTANCE, 1);
		var hit = GetWorld3D().DirectSpaceState.IntersectRay(query);
		if (hit.Count == 0) return;
		_explosionPrewarmed = true;
		ExplosionEffect.Prewarm(Main3d.Current.Projectiles, (Vector3)hit["position"] + forward * 25f);
		SmokeEffect.Prewarm(Main3d.Current.Projectiles, (Vector3)hit["position"] + forward * 25f);
		RocketEffect.Prewarm(Main3d.Current.Projectiles, (Vector3)hit["position"] + forward * 25f);
	}

	public override void _Process(double delta)
	{
		var map = GetParent().GetParent() as IGameMap;
		if (map != null)
		{
			// Height of the ground the camera rides over. Sampled at the nearest point of the map, so
			// over the sea round it the camera keeps the edge's height instead of dropping to 0.
			// A glide eases it itself.
			if (_glide == null)
				PlayerInput.Current.SetGroundLevel(GroundHeightNear(map, new Vector2(this.GlobalPosition.X, this.GlobalPosition.Z)));

			// Ground truth of what is actually closed off; no-ops unless the debug overlay is on.
			GameDebug.Current?.RegisterBlockedCells(map.PathField, MovementDomain.Ground);
		}

		_godCamera.Fov = _inputs.CameraFov;
		_godCamera.Rotation = new Vector3(_inputs.CameraDegX, _inputs.CameraYaw, 0) + CameraShake.Sample((float)delta);
		_godCamera.Position = new Vector3(_godCamera.Position.X, _inputs.CameraY, _godCamera.Position.Z);
		if (!_explosionPrewarmed && _commandCursor != null)
			PrewarmExplosion();

		// One ground pick for the whole frame, taken after the camera has been moved into this
		// frame's pose so the marker does not trail the view while panning or zooming.
		// With the big map open, the mouse points at the map instead: the spot it shows is the hover.
		var bigMap = BattleHud.Current?.IsMapOpen == true ? BattleHud.Current.BigMapView : null;
		if (bigMap != null)
		{
			_hasHover = map != null && MapViewToGround(bigMap, map, out _hoverPos);
			_hoverNormal = Vector3.Up;
		}
		else
			_hasHover = MouseRaycastToTerrain(out _hoverPos, out _hoverNormal);

		// Someone watching only has the camera.
		if (!Spectating.IsSpectating)
			HandleCommands(map, bigMap != null);

		if (_inputs.MapToggle)
		{
			if (map != null)
			{
				map.ToggleMinimap();
				_inputs.MapToggle = false;
            }
        }
		
		if (_glide == null)
			this.Position += new Vector3(_inputs.PlayerMove.X, 0,  _inputs.PlayerMove.Y) * (float)Spectating.RealDelta(delta) * CAM_MOVE_SPEED;
		// Right click on the big map: look at that spot and close the map.
		if (bigMap != null && _hasHover && Input.IsActionJustPressed("context_menu"))
		{
			GlideTo(_hoverPos);
			// Deferred: PlayerInput runs after this and, with the map already closed, would take the
			// same right click for a cancel.
			Callable.From(map.ToggleMinimap).CallDeferred();
		}
		// A clicked notification, unit icon or spot on the corner map: the same glide.
		if (map != null && _inputs.LookAtRequest is { } spot)
			GlideTo(new Vector3(spot.X, GroundHeightNear(map, spot), spot.Y));
		_inputs.LookAtRequest = null;
		if (map != null && _glide != null)
			UpdateGlide(map, delta);
		else if (map != null)
			KeepViewOnMap(map);

		// Last, so a route committed on this frame is already cleared when the marker is drawn.
		if (_placement != null)
			_commandCursor?.RenderPlacement(_placementPos, _placementNormal, _placementYaw, _placement.Radius, _placementPlaceable);
		else
			_commandCursor?.Render(bigMap != null || Spectating.IsSpectating ? CommandMode.None : _inputs.Mode, _hasHover, _hoverPos, _hoverNormal,
				_hasHover ? _godCamera.GlobalPosition.DistanceTo(_hoverPos) : 0f,
				!_hasHover || _inputs.Mode switch
				{
					CommandMode.Fire => AnyGunCanFireAt(_hoverPos),
					CommandMode.Smoke => SmokeScreens.Current.NearestReady(SelectedUnits(map), _hoverPos) is { } thrower
						&& SmokeScreens.FlatDistance(thrower.GlobalPosition, _hoverPos) <= SmokeScreens.RANGE,
					_ => true,
				}, BattleHud.Current?.WaypointColor(_waypointRed) ?? default);
	}

	/// <summary>Everything the player orders and selects this frame, by the palette, keys and clicks.</summary>
	private void HandleCommands(IGameMap map, bool mapOpen)
	{
		// Read every frame so a stray right click is not left over for the next placement.
		bool cancel = _inputs.IsCancelPressed;

		// Right click / Esc backs out of placing a structure first; only otherwise does it end the
		// palette's armed command.
		UpdatePalette(map, cancel && _placement == null);

		// The mode says which command is being aimed; the click confirms it.
		if (_placement != null)
		{
			// Placing a structure needs the battlefield: it waits while the big map is open.
			if (!mapOpen)
				HandlePlacement(cancel);
		}
		else if (_inputs.IsSelecting)
		{
			// PlayerInput lets only move, patrol, waypoint and select through while the big map is open.
			bool issued = false;
			switch (_inputs.Mode)
			{
				case CommandMode.Move: HandleMoveToCommand(); break;
				case CommandMode.Board: issued = HandleBoardCommand(); break;
				case CommandMode.Exit: issued = HandleExitCommand(); break;
				case CommandMode.Patrol: HandlePatrolCommand(); break;
				case CommandMode.Build: HandleBuildCommand(); break;
				case CommandMode.Fire: issued = HandleFireCommand(); break;
				case CommandMode.Spot: issued = HandleSpotCommand(); break;
				case CommandMode.Smoke: issued = HandleSmokeCommand(); break;
				case CommandMode.Deploy: issued = HandleDeployCommand(); break;
				case CommandMode.Land: issued = HandleLandCommand(); break;
				// On the press only: held, it would put pins and take them away again.
				case CommandMode.Waypoint when !_wasSelecting:
					BattleHud.Current?.ClickWaypoint(GetViewport().GetMousePosition(),
						_hasHover ? _hoverPos : null, _waypointRed);
					break;
			}

			// A one-click command from the palette is done once its click gave the order: the button
			// pops back up. Move and Patrol collect clicks and go out when the button is let go.
			if (issued && _inputs.ArmedMode == _inputs.Mode && !CommandPalette.IsRoute(_inputs.Mode))
				Disarm();
		}

		if (!_inputs.IsSelecting)
			_smokeThrown = false;

		// Plain clicks and drag boxes; looks at press and release itself, so it runs every frame.
		UpdateSelection();
		SelectRequested();

		if (_inputs.IsPatrolArmyReleased)
        {
            HandlePatrolMode();
        }

        if (_inputs.IsMoveArmyReleased)
        {
            HandleMoveMode();
        }

        // Show the route being laid down while the button is held (debug overlay only).
        if ((_inputs.IsMoveArmy || _inputs.ArmedMode == CommandMode.Move) && _moveWaypoints.Count > 0)
	        GameDebug.Current?.RegisterPath(_moveWaypoints.ToArray(), false);
        if ((_inputs.IsPatrolArmy || _inputs.ArmedMode == CommandMode.Patrol) && _patrolWaypoints.Count > 0)
	        GameDebug.Current?.RegisterPatrolPath(_patrolWaypoints.ToArray());
	}

	/// <summary>
	/// Works out the command palette for the current selection - the commands all selected units
	/// share (units that take no orders at all, such as a crate, are left out of it); every slot is
	/// always shown, the rest dimmed - and arms or ends the command picked on it by a number key or
	/// an icon click.
	/// </summary>
	private void UpdatePalette(IGameMap map, bool cancel)
	{
		_paletteCommon.Clear();
		bool any = false;
		// Seconds until the first of the selected can throw smoke; infinite when none of them ever can.
		float smokeWait = float.PositiveInfinity;
		foreach (var entity in SelectedUnits(map))
		{
			if (SmokeScreens.CanThrow(entity))
				smokeWait = Mathf.Min(smokeWait, SmokeScreens.Current.CooldownOf(entity));
			_unitCommands.Clear();
			entity.AddCommands(_unitCommands);
			if (_unitCommands.Count == 0)
				continue;
			if (any)
				_paletteCommon.IntersectWith(_unitCommands);
			else
				_paletteCommon.UnionWith(_unitCommands);
			any = true;
		}

		// Artillery fire is a team-wide order: offered while any of our guns is manned, whatever
		// is selected (or nothing), and the palette shows for it even with no selection.
		bool canFire = map != null && map.GetEntities(_myTeam).Any(e => e is Artillery { IsManned: true }
			&& !e.IsInState(TeamEntityStates.TERMINATED));
		if (canFire)
			_paletteCommon.Add(CommandMode.Fire);

		// One throws at a time, so it takes only one of them being ready.
		if (smokeWait <= 0f)
			_paletteCommon.Add(CommandMode.Smoke);

		// Waypoints are the player's own notes, whatever is selected (or nothing).
		if (map != null)
			_paletteCommon.Add(CommandMode.Waypoint);

		int slot = _inputs.PaletteSlotPressed;
		_inputs.PaletteSlotPressed = -1;
		var armed = _inputs.ArmedMode;

		// Ended by the cancel key, or the selection no longer has the command at all.
		if (armed != CommandMode.None && (cancel || !_paletteCommon.Contains(armed)))
			Disarm();
		else if (slot >= 0 && slot < CommandPalette.ORDER.Length)
		{
			// Slots are fixed: a key whose command these units can't take does nothing. Any other
			// pick ends the armed command; the same one again just ends it.
			var picked = CommandPalette.ORDER[slot];
			if (picked == CommandMode.Waypoint && armed == picked && !_waypointRed)
			{
				// Blue first, the same key again red, once more off.
				_waypointRed = true;
			}
			else if (_paletteCommon.Contains(picked) && CommandPalette.IsImplemented(picked))
			{
				Disarm();
				_waypointRed = false;
				if (picked != armed)
					_inputs.ArmedMode = picked;
			}
		}

		BattleHud.Current?.SetCommands(map != null, _paletteCommon, _inputs.ArmedMode, _waypointRed);
		BattleHud.Current?.SetSmokeWait(float.IsFinite(smokeWait) ? smokeWait : 0f);
	}

	/// <summary>Everything of mine that is selected, structures too.</summary>
	private IEnumerable<TeamEntity> SelectedUnits(IGameMap map)
	{
		return (map != null ? map.GetEntities(_myTeam) : Enumerable.Empty<TeamEntity>())
			.Concat(GetGarrisons().Where(g => g.IsMemberOf(_myTeam)))
			.Where(e => e.IsSelected);
	}

	/// <summary>
	/// Ends the palette's armed command. A route collected while it was armed is sent now, as
	/// letting go of Space / P does for the held keys.
	/// </summary>
	private void Disarm()
	{
		var mode = _inputs.ArmedMode;
		_inputs.ArmedMode = CommandMode.None;
		if (mode == CommandMode.Move)
			HandleMoveMode();
		else if (mode == CommandMode.Patrol)
			HandlePatrolMode();
	}

	/// <summary>
	/// Fired when "patrol_army" is released (or the armed command ends): sends the selected units
	/// round the collected points. Without a click there is no order.
	/// </summary>
	private void HandlePatrolMode()
	{
		if (_patrolWaypoints.Count == 0)
			return;

		var points = _patrolWaypoints.Select(p => new Vector2(p.X, p.Z)).ToArray();
		_patrolWaypoints.Clear();

		if (GetParent().GetParent() is not IGameMap map)
			return;

		var selected = map.GetEntities(_myTeam).Where(e => e.IsSelected && e is MovableTeamEntity).ToList();
		if (selected.Count > 0)
			BattleCommands.Current.Patrol(_myTeam, selected, points);
	}

	private void HandlePatrolCommand()
	{
		if ((Time.GetTicksMsec() / 1000f - _patrolCmdCooldown) <= CLICK_COOLDOWN)
			return;

		if (!_hasHover || _patrolWaypoints.Count >= BattleCommands.MAX_ROUTE_POINTS)
			return;

		_patrolCmdCooldown = Time.GetTicksMsec() / 1000f;
		_patrolWaypoints.Add(_hoverPos);
	}

	/// <summary>
	/// Plain select clicks, worked on press and release rather than every held frame: a press
	/// starts a selection, dragging past <see cref="BOX_MIN_DRAG"/> pixels turns it into a box,
	/// and letting go applies it. A click picks the one unit under the mouse (on nothing it clears
	/// the selection); a box picks every unit of mine inside it. Shift adds to the selection
	/// instead - a Shift-click on a selected unit takes it back out.
	/// Only a press that starts with no command key held counts, so command clicks never select.
	/// </summary>
	private void UpdateSelection()
	{
		bool pressedNow = _inputs.IsSelecting && !_wasSelecting;
		_wasSelecting = _inputs.IsSelecting;
		var mouse = GetViewport().GetMousePosition();

		if (!_selectPressed)
		{
			if (pressedNow && _placement == null && _inputs.Mode == CommandMode.Select)
			{
				_selectPressed = true;
				_selectBoxing = false;
				_selectStart = mouse;
			}
			return;
		}

		if (!_selectBoxing && (mouse - _selectStart).Length() >= BOX_MIN_DRAG)
			_selectBoxing = true;

		if (_inputs.IsSelecting)
		{
			if (_selectBoxing)
				ShowSelectionBox(new Rect2(_selectStart, Vector2.Zero).Expand(mouse));
			return;
		}

		_selectPressed = false;
		HideSelectionBox();
		if (_placement != null)
			return;

		bool additive = Input.IsKeyPressed(Key.Shift);
		var bigMap = BattleHud.Current?.IsMapOpen == true ? BattleHud.Current.BigMapView : null;
		if (bigMap != null)
		{
			if (_selectBoxing)
				SelectInMapBox(bigMap, new Rect2(_selectStart, Vector2.Zero).Expand(mouse), additive);
			else
				SelectMapIcon(bigMap, mouse, additive);
		}
		else if (_selectBoxing)
			SelectInBox(new Rect2(_selectStart, Vector2.Zero).Expand(mouse), additive);
		else
			SelectClicked(additive);
	}

	/// <summary>
	/// The ground at the spot of the map the mouse is over on <paramref name="view"/> (the big
	/// map); false off the map's own area.
	/// </summary>
	private bool MapViewToGround(MinimapView view, IGameMap map, out Vector3 ground)
	{
		var local = view.ScreenToLocal(GetViewport().GetMousePosition());
		if (!view.MapRect().HasPoint(local))
		{
			ground = Vector3.Inf;
			return false;
		}

		var xz = view.LocalToWorld(local);
		ground = new Vector3(xz.X, GroundHeightNear(map, xz), xz.Y);
		return true;
	}

	/// <summary>
	/// A click on the big map: picks the units of the icon under the mouse - all of a grouped
	/// icon's. On no icon of mine it clears the selection. Shift adds them instead, or takes them
	/// back out if they are all selected already.
	/// </summary>
	private void SelectMapIcon(MinimapView view, Vector2 screen, bool additive)
	{
		var units = new List<TeamEntity>();
		var icon = view.IconAt(view.ScreenToLocal(screen));
		if (icon != null)
			AddSelectable(icon, units);
		SelectUnits(units, additive);
	}

	/// <summary>
	/// A unit's icon clicked on the UnitStrip. A route being laid down belongs to the units selected
	/// now: the palette's is sent to them first, and while Space / P is held the click does nothing.
	/// </summary>
	private void SelectRequested()
	{
		var unit = _inputs.SelectRequest;
		_inputs.SelectRequest = null;
		if (unit == null || _placement != null || !IsInstanceValid(unit) || !unit.IsMemberOf(_myTeam)
			|| unit.IsInState(TeamEntityStates.TERMINATED))
			return;

		Disarm();
		if (_moveWaypoints.Count == 0 && _patrolWaypoints.Count == 0)
			SelectUnits(new List<TeamEntity> { unit }, Input.IsKeyPressed(Key.Shift));
	}

	/// <summary>Selects these alone; additive adds them, or takes them back out if they are all selected already.</summary>
	private void SelectUnits(List<TeamEntity> units, bool additive)
	{
		if (additive)
		{
			bool allSelected = units.All(u => u.IsSelected);
			foreach (var unit in units)
				unit.IsSelected = !allSelected;
			return;
		}

		DeselectAllEntities();
		foreach (var unit in units)
			unit.IsSelected = true;
	}

	/// <summary>A drag box on the big map: every unit of mine whose icon it touches.</summary>
	private void SelectInMapBox(MinimapView view, Rect2 screenBox, bool additive)
	{
		if (!additive)
			DeselectAllEntities();

		var box = new Rect2(view.ScreenToLocal(screenBox.Position), Vector2.Zero).Expand(view.ScreenToLocal(screenBox.End));
		var units = new List<TeamEntity>();
		foreach (var icon in view.DrawnIcons)
			if (box.Intersects(icon.Rect))
				AddSelectable(icon, units);
		foreach (var unit in units)
			unit.IsSelected = true;
	}

	/// <summary>The live units of mine an icon stands for (skulls and enemy marks have none).</summary>
	private void AddSelectable(MinimapView.IconGroup icon, List<TeamEntity> units)
	{
		foreach (var member in icon.Members)
		{
			var unit = member.Entity;
			if (unit != null && IsInstanceValid(unit) && unit.IsMemberOf(_myTeam)
				&& !unit.IsInState(TeamEntityStates.TERMINATED))
				units.Add(unit);
		}
	}

	private void SelectClicked(bool additive)
	{
		// A unit whose colliders are its model's (the artillery) is hit on a child body, not on
		// itself, so walk up to whoever owns what was hit.
		TeamEntity entity = null;
		for (Node n = MouseRaycastToEntity(0b1110 | PICK_LAYER, skipBoarded: true); n != null && entity == null; n = n.GetParent())
			entity = n as TeamEntity;
		entity ??= MouseRaycastToGarrison();
		// A wreck or a body: nothing to command.
		if (entity != null && entity.IsInState(TeamEntityStates.TERMINATED))
			entity = null;

		if (additive)
		{
			if (entity != null)
				entity.IsSelected = !entity.IsSelected;
			return;
		}

		DeselectAllEntities();
		if (entity != null)
			entity.IsSelected = true;
	}

	/// <summary>Every unit of mine standing inside the screen rectangle. Units inside something are left out - they go with their carrier.</summary>
	private void SelectInBox(Rect2 box, bool additive)
	{
		if (!additive)
			DeselectAllEntities();

		if (GetParent()?.GetParent() is not IGameMap map)
			return;

		foreach (var entity in map.GetEntities(_myTeam))
		{
			if (!entity.IsVisibleInTree()
				|| entity.IsInState(TeamEntityStates.BOARDED)
				|| entity.IsInState(TeamEntityStates.TERMINATED))
				continue;

			var pos = entity.GlobalPosition;
			if (_godCamera.IsPositionBehind(pos))
				continue;
			if (box.HasPoint(_godCamera.UnprojectPosition(pos)))
				entity.IsSelected = true;
		}
	}

	/// <summary>The drag rectangle: a faint fill with a border, on its own canvas layer above the 3D view.</summary>
	private void CreateSelectionBox()
	{
		// Above the HUD (layer 1), so a box dragged on the big map shows over it.
		var layer = new CanvasLayer { Name = "SelectionBoxLayer", Layer = 2 };
		AddChild(layer);

		_selectBoxFill = new ColorRect
		{
			Color = new Color(0.4f, 0.9f, 0.4f, 0.12f),
			MouseFilter = Control.MouseFilterEnum.Ignore,
			Visible = false
		};
		layer.AddChild(_selectBoxFill);

		_selectBoxBorder = new ReferenceRect
		{
			BorderColor = new Color(0.4f, 0.9f, 0.4f, 0.9f),
			BorderWidth = 1.5f,
			EditorOnly = false,
			MouseFilter = Control.MouseFilterEnum.Ignore,
			Visible = false
		};
		layer.AddChild(_selectBoxBorder);
	}

	private void ShowSelectionBox(Rect2 box)
	{
		if (_selectBoxFill == null)
			return;

		foreach (Control c in new Control[] { _selectBoxFill, _selectBoxBorder })
		{
			c.Position = box.Position;
			c.Size = box.Size;
			c.Visible = true;
		}
	}

	private void HideSelectionBox()
	{
		if (_selectBoxFill == null)
			return;

		_selectBoxFill.Visible = false;
		_selectBoxBorder.Visible = false;
	}

	private static float AngleOf(Vector2 v)
	{
		return Mathf.Atan2(v.Y, v.X);
	}

	private static Vector2 ComputeCentroidXZ(List<MovableTeamEntity> units)
	{
		if (units.Count == 0) return Vector2.Zero;
		Vector2 sum = Vector2.Zero;
		foreach (var u in units)
			sum += new Vector2(u.GlobalPosition.X, u.GlobalPosition.Z);
		return sum / units.Count;
	}

	/// <summary>
	/// Records one waypoint per click while "move_army" is held. Nothing is issued to the units
	/// until the button is released - see HandleMoveMode.
	/// </summary>
	private void HandleMoveToCommand()
	{
		if ((Time.GetTicksMsec() / 1000f - _moveToCooldown) <= CLICK_COOLDOWN)
			return;

		if (!_hasHover || _moveWaypoints.Count >= BattleCommands.MAX_ROUTE_POINTS)
			return;

		_moveToCooldown = Time.GetTicksMsec() / 1000f;

		_moveWaypoints.Add(_hoverPos);
	}

	/// <summary>
	/// Fired when "move_army" is released: sends the selected units through the collected
	/// waypoints in order, once. Intermediate waypoints are shared by the whole group; only the
	/// final one is spread into formation slots, so the group travels together and forms up on arrival.
	/// </summary>
	private void HandleMoveMode()
	{
		if (_moveWaypoints.Count == 0)
			return;

		// Collect selected movable entities
		var map = GetParent().GetParent() as IGameMap;
		var selected = new List<MovableTeamEntity>();
		if (map != null)
		{
			foreach (var entity in map.GetEntities(_myTeam))
			{
				if (!entity.IsSelected)
					continue;
				if (entity is MovableTeamEntity m)
					selected.Add(m);
			}
		}

		if (selected.Count == 0)
		{
			// Nothing to command - drop the waypoints rather than leaking them into the next order.
			_moveWaypoints.Clear();
			return;
		}

        var last = _moveWaypoints[_moveWaypoints.Count - 1];
		Vector2 dest = new Vector2(last.X, last.Z);

		// Build ring-scatter slots around the destination
		var slots = GameUtils.BuildRingScatterSlots(dest, selected.Count, FORMATION_SPACING, FORMATION_JITTER);

		// Sort units by their current angle around the group's centroid,
		// and slots by their angle around the destination. This reduces crossing.
		Vector2 srcCentroid = ComputeCentroidXZ(selected);
		selected.Sort((a, b) =>
		{
			float aa = AngleOf(new Vector2(a.GlobalPosition.X, a.GlobalPosition.Z) - srcCentroid);
			float ab = AngleOf(new Vector2(b.GlobalPosition.X, b.GlobalPosition.Z) - srcCentroid);
			return aa.CompareTo(ab);
		});

		slots.Sort((p, q) =>
		{
			float ap = AngleOf(p - dest);
			float aq = AngleOf(q - dest);
			return ap.CompareTo(aq);
		});

		// Legs shared by everyone: every waypoint except the last.
		var sharedLegs = new List<Vector2>(_moveWaypoints.Count);
		for (int i = 0; i < _moveWaypoints.Count - 1; i++)
			sharedLegs.Add(new Vector2(_moveWaypoints[i].X, _moveWaypoints[i].Z));

		BattleCommands.Current.Move(_myTeam, selected, sharedLegs, slots.GetRange(0, selected.Count));

		_moveWaypoints.Clear();
	}

	private void DeselectAllEntities()
	{
		var map = GetParent().GetParent() as IGameMap;
		if (map != null)
		{
			foreach (var p in map.GetEntities())
				p.IsSelected = false;
		}

		foreach (var g in GetGarrisons())
			g.IsSelected = false;
	}

	/// <summary>
	/// A tower has no body on the unit layers - one there would block the sight lines into its
	/// windows - so a click on it is found through its model's colliders, or its pick collider.
	/// </summary>
	private TeamEntity MouseRaycastToGarrison()
	{
		for (Node n = MouseRaycastToEntity(0b1 | PICK_LAYER); n != null; n = n.GetParent())
		{
			if (n is TeamEntity entity)
				return entity.IsInGroup(EntityGroup.GARRISONS) && !entity.IsFogged ? entity : null;
		}

		return null;
	}

	/// <summary>Structures soldiers can get into - outside the map's entity list, so asked for separately.</summary>
	private IEnumerable<TeamEntity> GetGarrisons()
	{
		return GetTree().GetNodesInGroup(EntityGroup.GARRISONS).OfType<TeamEntity>();
	}

	private bool HandleBoardCommand()
	{
		if ((Time.GetTicksMsec() / 1000f - _moveToCooldown) > CLICK_COOLDOWN)
		{
			var interactWith = MouseRaycastToTeamEntity();
			if (interactWith == null)
				return false;
			if (interactWith is IPassengers)
			{
				_moveToCooldown = Time.GetTicksMsec() / 1000f;
				var map = GetParent().GetParent() as IGameMap;
				var boarding = map.GetEntities(_myTeam).Where(p => p.IsSelected).ToList();
				BattleCommands.Current.Board(_myTeam, boarding, interactWith);

				// Boarding hides the soldiers inside the vehicle, so their selection goes with them.
				// Hooking up a crate leaves them on foot, likely to be ordered on straight away.
				if (interactWith is not Crate)
					DeselectAllEntities();
				return true;
			}
		}
		return false;
	}
	/// <summary>Fire mode click: every gun of mine with men enough to fire in range shells the clicked spot, selected or not.</summary>
	private bool HandleFireCommand()
	{
		if ((Time.GetTicksMsec() / 1000f - _moveToCooldown) <= CLICK_COOLDOWN || !_hasHover)
			return false;

		_moveToCooldown = Time.GetTicksMsec() / 1000f;
		BattleCommands.Current.Fire(_myTeam, _hoverPos);
		return true;
	}

	/// <summary>This press of the button has thrown its smoke: holding it on doesn't throw another.</summary>
	private bool _smokeThrown;

	/// <summary>Smoke mode click: the nearest selected unit that is ready throws one at the clicked spot; click again for the next.</summary>
	private bool HandleSmokeCommand()
	{
		if (_smokeThrown || !_hasHover || GetParent()?.GetParent() is not IGameMap map)
			return false;

		var units = SelectedUnits(map).ToList();
		if (SmokeScreens.Current.NearestReady(units, _hoverPos) == null)
			return false;

		_smokeThrown = true;
		BattleCommands.Current.Smoke(_myTeam, units, _hoverPos);
		return true;
	}

	/// <summary>Spot mode click: the selected soldiers stop and watch the clicked spot through their binoculars.</summary>
	private bool HandleSpotCommand()
	{
		if ((Time.GetTicksMsec() / 1000f - _moveToCooldown) <= CLICK_COOLDOWN || !_hasHover)
			return false;
		if (GetParent()?.GetParent() is not IGameMap map)
			return false;

		var spotters = map.GetEntities(_myTeam).Where(p => p.IsSelected && p is Soldier).ToList();
		if (spotters.Count == 0)
			return false;

		_moveToCooldown = Time.GetTicksMsec() / 1000f;
		BattleCommands.Current.Spot(_myTeam, spotters, new Vector2(_hoverPos.X, _hoverPos.Z));
		return true;
	}

	/// <summary>Deploy mode click: the selected vehicles go there and let out everyone beyond their crew (a heli by parachute).</summary>
	private bool HandleDeployCommand()
	{
		if ((Time.GetTicksMsec() / 1000f - _moveToCooldown) <= CLICK_COOLDOWN || !_hasHover)
			return false;
		if (GetParent()?.GetParent() is not IGameMap map)
			return false;

		var carriers = map.GetEntities(_myTeam).Where(p => p.IsSelected && p is IPassengers).ToList();
		if (carriers.Count == 0)
			return false;

		_moveToCooldown = Time.GetTicksMsec() / 1000f;
		BattleCommands.Current.Deploy(_myTeam, carriers, new Vector2(_hoverPos.X, _hoverPos.Z));
		return true;
	}

	/// <summary>Land mode click: the selected helis fly there and set down, nobody getting out.</summary>
	private bool HandleLandCommand()
	{
		if ((Time.GetTicksMsec() / 1000f - _moveToCooldown) <= CLICK_COOLDOWN || !_hasHover)
			return false;
		if (GetParent()?.GetParent() is not IGameMap map)
			return false;

		var aircraft = map.GetEntities(_myTeam).Where(p => p.IsSelected && p is Heli).ToList();
		if (aircraft.Count == 0)
			return false;

		_moveToCooldown = Time.GetTicksMsec() / 1000f;
		BattleCommands.Current.Land(_myTeam, aircraft, new Vector2(_hoverPos.X, _hoverPos.Z));
		return true;
	}

	/// <summary>Whether any of my crewed guns could shell the spot under the cursor.</summary>
	private bool AnyGunCanFireAt(Vector3 target)
	{
		if (GetParent()?.GetParent() is not IGameMap map)
			return false;
		foreach (var entity in map.GetEntities(_myTeam))
		{
			if (entity is Artillery gun && gun.IsManned && gun.InRange(target))
				return true;
		}
		return false;
	}

	private bool HandleExitCommand()
	{
		if ((Time.GetTicksMsec() / 1000f - _moveToCooldown) > CLICK_COOLDOWN)
		{
			if (_hasHover)
			{
				var whereTo = _hoverPos;
				_moveToCooldown = Time.GetTicksMsec() / 1000f;
				var map = GetParent().GetParent() as IGameMap;
				var exiting = map.GetEntities(_myTeam).Concat(GetGarrisons())
					.Where(e => e.IsSelected && e.IsMemberOf(_myTeam) && e is IPassengers)
					.ToList();
				BattleCommands.Current.Exit(_myTeam, exiting, new Vector2(whereTo.X, whereTo.Z));
				return true;
			}
		}
		return false;
	}

	/// <summary>
	/// Build mode click. On a crate it starts placing the crate's content; on a structure that is
	/// still going up it sends the selected soldiers back to work on it.
	/// </summary>
	private void HandleBuildCommand()
	{
		if ((Time.GetTicksMsec() / 1000f - _moveToCooldown) <= CLICK_COOLDOWN)
			return;

		var target = MouseRaycastToBuildTarget() ?? GroundPickBuildSite();
		if (target == null)
			return;
		_moveToCooldown = Time.GetTicksMsec() / 1000f;

		var builders = GetSelectedSoldiers();
		if (builders.Count == 0)
			return;

		if (target is Crate crate)
		{
			// Supply crates are worked where they lie - nothing to place.
			if (crate.IsSupply)
			{
				BattleCommands.Current.Arm(_myTeam, builders, crate);
				DeselectAllEntities();
				return;
			}

			// Content with nothing built behind it yet (trench): no blueprint to place.
			if (Crate.ContentScenePath(crate.Content) == null)
				return;

			BeginPlacement(crate, builders);
			return;
		}

		if (target is BuildSite site && !site.IsComplete)
		{
			BattleCommands.Current.WorkOn(_myTeam, builders, site);
			DeselectAllEntities();
		}
	}

	private void BeginPlacement(Crate crate, List<Soldier> builders)
	{
		// Someone has to pull the crate to the site: whoever already is, else the nearest
		// selected soldier in reach of it. Only checked here - the order picks him again (DoPlaceBuild).
		var carrier = crate.Dragger as Soldier;
		if (carrier == null)
		{
			float best = BattleCommands.CRATE_REACH;
			foreach (var builder in builders)
			{
				float dist = builder.GlobalPosition.DistanceTo(crate.GlobalPosition);
				if (dist <= best)
				{
					best = dist;
					carrier = builder;
				}
			}
		}

		if (carrier == null || carrier.Team != _myTeam)
			return;

		_placementCrate = crate;
		_placementBuilders.Clear();
		_placementBuilders.AddRange(builders);

		_placementPos = crate.GlobalPosition;
		_placementNormal = Vector3.Up;
		// Front towards the camera, so the player sees the side they are lining up.
		_placementYaw = _inputs.CameraYaw + Mathf.Pi;
		_placementArmed = false;
		_placementAnchored = false;

		_placement = BuildSite.Preview(crate);
		crate.GetParent().AddChild(_placement);
		UpdatePlacementTransform();
	}

	/// <summary>
	/// The blueprint follows the mouse until a press pins it; dragging from the pinned spot turns
	/// it to face the mouse, and letting go confirms. Right click / Esc backs out.
	/// </summary>
	private void HandlePlacement(bool cancel)
	{
		if (cancel || !GodotObject.IsInstanceValid(_placementCrate) || _placementCrate.IsQueuedForDeletion())
		{
			CancelPlacement();
			return;
		}

		// The click that picked the crate may still be held - wait for it to come up first.
		if (!_placementArmed && !_inputs.IsSelecting)
			_placementArmed = true;

		if (!_placementAnchored)
		{
			if (_hasHover)
			{
				_placementPos = _hoverPos;
				_placementNormal = _hoverNormal;
				if (_placementArmed && _inputs.IsSelecting)
					_placementAnchored = true;
			}
		}
		else
		{
			if (_hasHover)
			{
				var drag = new Vector2(_hoverPos.X - _placementPos.X, _hoverPos.Z - _placementPos.Z);
				if (drag.Length() > PLACEMENT_MIN_DRAG)
					_placementYaw = Mathf.Atan2(-drag.X, -drag.Y);
			}

			if (!_inputs.IsSelecting)
			{
				if (_placementPlaceable)
				{
					ConfirmPlacement();
					return;
				}

				// Can't stand there - pick it back up and let the player try another spot.
				_placementAnchored = false;
			}
		}

		UpdatePlacementTransform();
	}

	private void UpdatePlacementTransform()
	{
		_placement.GlobalTransform = new Transform3D(new Basis(Vector3.Up, _placementYaw), _placementPos);
		_placementPlaceable = _placement.IsPlaceable();
		_placement.ShowPlaceable(_placementPlaceable);
	}

	/// <summary>The preview goes; the site itself comes from whoever simulates the battle.</summary>
	private void ConfirmPlacement()
	{
		var builders = _placementBuilders.Where(b => IsInstanceValid(b) && !b.IsInState(TeamEntityStates.TERMINATED)).ToList();
		BattleCommands.Current.PlaceBuild(_myTeam, builders, _placementCrate, _placementPos, _placementYaw);

		DeselectAllEntities();
		CancelPlacement();
	}

	private void CancelPlacement()
	{
		_placement.QueueFree();
		ClearPlacement();
	}

	private void ClearPlacement()
	{
		_placement = null;
		_placementCrate = null;
		_placementBuilders.Clear();
	}

	private List<Soldier> GetSelectedSoldiers()
	{
		var soldiers = new List<Soldier>();
		var map = GetParent().GetParent() as IGameMap;
		if (map == null)
			return soldiers;

		foreach (var entity in map.GetEntities(_myTeam))
		{
			if (entity.IsSelected && entity is Soldier soldier && !soldier.IsInState(TeamEntityStates.TERMINATED))
				soldiers.Add(soldier);
		}

		return soldiers;
	}

	/// <summary>
	/// Fallback for clicks that pass between a scaffold's legs and hit the ground: a click
	/// anywhere inside a site's footprint counts as clicking the site.
	/// </summary>
	private BuildSite GroundPickBuildSite()
	{
		if (!_hasHover)
			return null;

		foreach (var node in GetTree().GetNodesInGroup(EntityGroup.BUILD_SITES))
		{
			if (node is BuildSite site && site.IsCommitted && !site.IsComplete && site.ContainsGroundPoint(_hoverPos))
				return site;
		}

		return null;
	}

	/// <summary>
	/// What the mouse points at that the build command can act on: a crate, or a structure going up
	/// (found by walking up from its collider to the site that holds it).
	/// </summary>
	private Node3D MouseRaycastToBuildTarget()
	{
		var mousePos = GetViewport().GetMousePosition();
		var from = _godCamera.ProjectRayOrigin(mousePos);
		var to = from + _godCamera.ProjectRayNormal(mousePos) * VIEW_DISTANCE;
		var space = GetWorld3D().DirectSpaceState;
		var rayQuery = new PhysicsRayQueryParameters3D();
		rayQuery.From = from;
		rayQuery.To = to;
		rayQuery.CollisionMask = 0b011 | PICK_LAYER;

		var result = space.IntersectRay(rayQuery);
		if (result.TryGetValue("collider", out var v) && v.AsGodotObject() is Node hit)
		{
			for (Node n = hit; n != null; n = n.GetParent())
			{
				if (n is Crate crate) return crate.IsFogged ? null : crate;
				if (n is BuildSite site) return site;
			}
		}

		return null;
	}
}
