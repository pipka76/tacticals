using System.Collections.Generic;
using System;
using Godot;
using tacticals.Code.Maps;

namespace tacticals.Code.Game;

public partial class Tank : MovableTeamEntity, IPassengers
{
    private const float MOVE_SPEED = 5f;
    /// <summary>Reach of each of the two hull circles that snap trees (CrushTrees): the hull is 3.2 m wide, 4.9 long.</summary>
    private const float CRUSH_RADIUS = 1.8f;
    /// <summary>How far ahead of the middle the nose circle sits.</summary>
    private const float CRUSH_NOSE = 1.6f;
    private Vector3 _lastCrushPos;
    /// <summary>Share of its speed each tree it fells costs the tank.</summary>
    private const float FELL_DRAG = 0.4f;
    /// <summary>Most of its speed felling can take: it always ploughs on at 30% at least.</summary>
    private const float MAX_FELL_DRAG = 0.7f;
    /// <summary>How fast the speed comes back once no more trees go down (share per second).</summary>
    private const float FELL_RECOVER = 0.1f;
    /// <summary>Speed lost to felling trees right now (0 = none): see CrushTrees.</summary>
    private float _fellDrag;

    /// <summary>One of ours is manned (an empty one goes neutral), so there is someone to get out.</summary>
    public override void AddCommands(HashSet<CommandMode> into)
    {
        base.AddCommands(into);
        into.Add(CommandMode.Exit);
        into.Add(CommandMode.Deploy);
    }

    /// <summary>
    /// The crew: the first three aboard (with all three the commander looks about, HasLookout).
    /// A fourth seat carries an extra man, whom Deploy lets out.
    /// </summary>
    public override int CrewSize => 3;

    /// <summary>Men it takes to fire the gun. One alone only drives.</summary>
    private const int FIRE_CREW = 2;

    /// <summary>Simulating peer only: the men aboard are counted there.</summary>
    private bool CanFire => _passengers.Count >= FIRE_CREW;

    /// <summary>Crew plus one extra man.</summary>
    private const int CAPACITY = 4;

    /// <summary>Drives to <paramref name="at"/> and lets out everyone beyond the crew there. A direct order: the queue is dropped.</summary>
    public override void OrderDeploy(Vector2 at)
    {
        if (IsMemberOf(TeamMembership.NEUTRAL))
            return;

        MoveAlong(new[] { at });
        EnqueueState(TeamEntityStates.DEPLOYING, at);
    }
    private AnimationPlayer _animPlayer;
    private SoundHandle? _sfxSound;
    private const float AWARE_CHECK_INTERVAL = 0.2f;
    private double _awareT = 0.0;
    private TeamEntity _enemyTarget;
    /// <summary>An enemy a teammate spots near (Spotting.NearestSpotted) that the idle tank turns towards.</summary>
    private TeamEntity _alertTarget;
    /// <summary>
    /// Where that enemy is, or was when last spotted: the idle tank finishes its turn there even if it
    /// is out of sight again by then - a gun heard firing is spotted only for a moment.
    /// </summary>
    private Vector3? _alertSpot;
    /// <summary>Reload countdown: the gun fires again once it is down to zero.</summary>
    private double _attackT = 0.0;
	private const float TURRET_SPEED = 40.0f; // deg per second

    // Main gun: a slow, high-lobbed shell, between the soldier's grenade and the field gun.
    // Deliberately slow and never led, so units that keep moving can get out from under it.
    private const float SHELL_SPEED = 30f;
    private const float SHELL_FUSE = 8f;
    private const float SHELL_RADIUS = 7f;
    private const int SHELL_DAMAGE = 140;
    /// <summary>Shells land inside a disc of this share of the distance, never less than <see cref="MIN_SCATTER"/> metres.</summary>
    private const float SHELL_SCATTER = 0.06f;
    private const float MIN_SCATTER = 1.5f;
    /// <summary>Closer than this the shell would burst on the tank itself.</summary>
    private const float MIN_RANGE = 12f;
    private const float MAX_RANGE = 70f;
    /// <summary>How far away its shot is heard, which gives it away (Spotting.OnShot).</summary>
    private const float HEARD_RANGE = 200f;
    private const float AWARE_RADIUS = MAX_RANGE;
    private const float RELOAD_TIME = 8f;
    private const float AIM_TOLERANCE = 3f; // deg
    private const float MUZZLE_AHEAD = 3f;
    private const float MUZZLE_HEIGHT = 2f;

    // What the crew sees (Spotting): a narrow cone always off the nose (the driver/gunner), and a
    // wider, longer one where the commander is looking - only with the full crew of CrewSize aboard.
    private const float FORWARD_RANGE = 70f;
    private const float FORWARD_FOV = 30f;
    public const float SCAN_RANGE = 100f;
    public const float SCAN_FOV = 60f;

    // The commander looks about like a person: a while looking ahead, then a round of the hull in
    // head turns of SCAN_STEP, holding each look a moment, then ahead again.
    private const float SCAN_STEP = 60f;          // deg per head turn (one cone width: no gaps)
    private const float SCAN_TURN_SPEED = 45f;    // deg per second while turning his head
    private const float SCAN_HOLD_MIN = 1.5f, SCAN_HOLD_MAX = 3f;   // seconds per look
    private const float SCAN_REST_MIN = 10f, SCAN_REST_MAX = 20f;   // seconds looking ahead between rounds

    /// <summary>Where the looking-around cone points now, off the hull's nose (radians).</summary>
    private float ScanAngle => _scanAngle;
    private float _scanAngle;
    private float _scanTarget;
    private int _scanDir = 1;
    private int _scanStepsLeft;
    private double _scanWait = SCAN_REST_MIN * Random.Shared.NextDouble(); // out of step with other tanks

    private static double RandomBetween(double a, double b) => a + (b - a) * Random.Shared.NextDouble();

    /// <summary>Moves the commander's look on (simulating peer only; Spotting reads ScanAngle there).</summary>
    private void UpdateScan(double delta)
    {
        if (!HasLookout)
        {
            // Nobody to look about: when the crew is full again, he starts with a rest.
            _scanAngle = _scanTarget = 0f;
            _scanStepsLeft = 0;
            _scanWait = RandomBetween(SCAN_HOLD_MIN, SCAN_REST_MIN);
            return;
        }

        float turn = Mathf.DegToRad(SCAN_TURN_SPEED) * (float)delta;
        float off = _scanTarget - _scanAngle;
        if (Mathf.Abs(off) > 0.0001f)
        {
            _scanAngle += Mathf.Clamp(off, -turn, turn);
            return;
        }

        _scanWait -= delta;
        if (_scanWait > 0.0)
            return;

        if (_scanStepsLeft > 0)
        {
            _scanStepsLeft--;
            _scanTarget += _scanDir * Mathf.DegToRad(SCAN_STEP);
            _scanWait = _scanStepsLeft > 0 ? RandomBetween(SCAN_HOLD_MIN, SCAN_HOLD_MAX) : 0.0;
            return;
        }

        if (Mathf.Abs(Mathf.Wrap(_scanAngle, -Mathf.Pi, Mathf.Pi)) > 0.01f)
        {
            // Round done: back to looking ahead the short way, and rest.
            _scanAngle = Mathf.Wrap(_scanAngle, -Mathf.Pi, Mathf.Pi);
            _scanTarget = 0f;
            _scanWait = RandomBetween(SCAN_REST_MIN, SCAN_REST_MAX);
            return;
        }

        // Rested: another round, this way or that.
        _scanAngle = _scanTarget = 0f;
        _scanDir = Random.Shared.Next(2) == 0 ? -1 : 1;
        _scanStepsLeft = (int)Mathf.Round(360f / SCAN_STEP) - 1; // the last look before ahead again
        _scanWait = 0.0;
    }

    /// <summary>The whole crew is aboard, so the commander has his hands free to look about.</summary>
    private bool HasLookout => _passengers.Count >= CrewSize;

    // The commander (the CrewSize-th man aboard) stands up in the hatch on top of the turret while
    // he looks about: chest and helmet out, in the open - bullets and blasts reach him like anyone
    // standing there. The others (and the extra man) stay hidden inside.
    private const float HATCH_DEPTH = 1.0f;     // feet this far below the turret top (like a trench's men)
    private static readonly Vector3 HATCH_FALLBACK = new(0f, 2.84f, -0.14f); // top of the hull box
    /// <summary>The top of the turret, in the tank's frame - found from its mesh in _Ready.</summary>
    private Vector3 _hatch = HATCH_FALLBACK;

    /// <summary>Who stands in the hatch: the commander, with the full crew aboard; else nobody.</summary>
    private TeamEntity Commander => HasLookout ? _passengers[CrewSize - 1] : null;

    /// <summary>Finds the turret top on the model (a node named like "turret"); keeps the fallback without one.</summary>
    private void FindHatch()
    {
        var mesh = GetNodeOrNull<Node3D>("TankMesh");
        if (mesh == null)
            return;

        bool found = false;
        Aabb box = default;
        foreach (var node in FindTurretMeshes(mesh))
        {
            // The mesh's box, corners taken into the tank's frame.
            var local = GlobalTransform.AffineInverse() * node.GlobalTransform;
            var aabb = node.GetAabb();
            for (int i = 0; i < 8; i++)
            {
                var corner = local * aabb.GetEndpoint(i);
                if (!found) { box = new Aabb(corner, Vector3.Zero); found = true; }
                else box = box.Expand(corner);
            }
        }
        if (found)
            _hatch = new Vector3(box.GetCenter().X, box.End.Y, box.GetCenter().Z);
    }

    private static IEnumerable<MeshInstance3D> FindTurretMeshes(Node root, bool inTurret = false)
    {
        foreach (Node child in root.GetChildren())
        {
            bool turret = inTurret || child.Name.ToString().Contains("turret", StringComparison.OrdinalIgnoreCase);
            if (turret && child is MeshInstance3D mesh)
                yield return mesh;
            foreach (var found in FindTurretMeshes(child, turret))
                yield return found;
        }
    }

    /// <summary>
    /// Every frame: drops the fallen, stands the commander in the hatch facing where he looks
    /// (ScanAngle) and keeps everyone else hidden inside, at the tank. If the commander is killed
    /// the extra man, if there is one, takes his place; otherwise the tank sees only ahead.
    /// </summary>
    private void PlaceCrew()
    {
        _passengers.RemoveAll(p => !GodotObject.IsInstanceValid(p) || p.IsInState(TeamEntityStates.TERMINATED));
        if (_passengers.Count == 0)
        {
            if (!IsMemberOf(TeamMembership.NEUTRAL))
                _teamMembership = TeamMembership.NEUTRAL;
            return;
        }

        var commander = Commander;
        foreach (var p in _passengers)
        {
            if (p is Soldier soldier)
                soldier.SetCommanding(p == commander);
            if (p == commander)
            {
                p.GlobalPosition = GlobalTransform * (_hatch + Vector3.Down * HATCH_DEPTH);
                var nose = -GlobalBasis.Z;
                float yaw = Mathf.Atan2(-nose.X, -nose.Z) + ScanAngle;
                p.GlobalRotation = new Vector3(0f, yaw, 0f);
                if (!p.Visible)
                    p.SetVisible(true);
            }
            else
            {
                p.GlobalPosition = GlobalPosition;
                if (p.Visible)
                    p.SetVisible(false);
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="point"/> lies in one of the crew's view cones: FORWARD_FOV ahead
    /// within FORWARD_RANGE, or (full crew only) SCAN_FOV where the sweep is, within SCAN_RANGE.
    /// Line of sight is Spotting's to check.
    /// </summary>
    public bool SightCovers(Vector3 point)
    {
        var to = new Vector2(point.X - GlobalPosition.X, point.Z - GlobalPosition.Z);
        float d2 = to.LengthSquared();
        if (d2 < 0.01f)
            return true;

        var dir = to.Normalized();
        var nose = -GlobalBasis.Z;
        var forward = new Vector2(nose.X, nose.Z);
        if (forward.LengthSquared() < 1e-6f)
            return true;
        forward = forward.Normalized();

        if (d2 <= FORWARD_RANGE * FORWARD_RANGE && forward.Dot(dir) >= Mathf.Cos(Mathf.DegToRad(FORWARD_FOV / 2)))
            return true;
        if (!HasLookout || d2 > SCAN_RANGE * SCAN_RANGE)
            return false;
        // Rotating the nose by the sweep: same sense as yaw (Y up), yaw 0 facing -Z.
        var scan = ScanDirection(forward);
        return scan.Dot(dir) >= Mathf.Cos(Mathf.DegToRad(SCAN_FOV / 2));
    }

    /// <summary>The driver's view ahead, for the fog of war; the commander brings the sweep himself (Soldier.AddSightCones).</summary>
    public void AddSightCones(List<SightCone> into)
    {
        into.Add(new SightCone(GlobalPosition + Vector3.Up * 1.5f, -GlobalBasis.Z, FORWARD_FOV, FORWARD_RANGE));
    }

    private Vector2 ScanDirection(Vector2 forward)
    {
        float a = ScanAngle;
        // A yaw of a turns (x, z) to (x cos a + z sin a, -x sin a + z cos a).
        return new Vector2(forward.X * Mathf.Cos(a) + forward.Y * Mathf.Sin(a),
                           -forward.X * Mathf.Sin(a) + forward.Y * Mathf.Cos(a));
    }

    /// <summary>Debug overlay: both view cones (the sweep is the simulating peer's).</summary>
    private void RegisterSight()
    {
        if (GameDebug.Current == null || !GameDebug.Current.IsEnabled)
            return;
        var nose = -GlobalBasis.Z;
        var forward = new Vector2(nose.X, nose.Z);
        if (forward.LengthSquared() < 1e-6f)
            return;
        forward = forward.Normalized();
        var scan = ScanDirection(forward);
        var space = GetWorld3D().DirectSpaceState;
        var eye = GlobalPosition + Vector3.Up * 1.5f;
        var exclude = new Godot.Collections.Array<Rid> { GetRid() };
        GameDebug.Current.RegisterSight(space, eye, new Vector3(forward.X, 0, forward.Y), FORWARD_FOV, FORWARD_RANGE, exclude);
        if (HasLookout)
            GameDebug.Current.RegisterSight(space, eye, new Vector3(scan.X, 0, scan.Y), SCAN_FOV, SCAN_RANGE, exclude);
    }
    
    public Tank()
    {
        _sfxSound = null;
        _maxPassengersCapacity = CAPACITY;
    }

    public override void _Ready()
    {
        _selectorObject = GetNode<Node3D>("SelectionRing");
        _synchronizer = GetNode<MultiplayerSynchronizer>("ServerSynchronizer");
        _animPlayer = GetNode<AnimationPlayer>("AnimationPlayer");
        FindHatch();
        AddToGroup(EntityGroup.MACHINERY);
        AddToGroup(EntityGroup.GROUND_UNIT);
    }
    
    // Called every frame. 'delta' is the elapsed time since the previous frame.
    public override void _Process(double delta)
    {
        ReportDebugRoutes();

        // Network client: the server simulates, the synchronizer brings us the result.
        if (!IsSimulated)
        {
            UpdateClientLoop(IsInState(TeamEntityStates.ONTHEWAY) || IsInState(TeamEntityStates.PATROL) ? "tank_driving" : null);
            return;
        }

        // Wrecked: it only stands there.
        if (IsInState(TeamEntityStates.TERMINATED))
            return;

        UpdateScan(delta);
        RegisterSight();
        HandleAnimation();

        if (_attackT > 0.0)
            _attackT -= delta;

        HandleState(delta);
        CrushTrees(delta);
        // After the move, so the man in the hatch rides with the tank this very frame.
        PlaceCrew();
    }

    /// <summary>
    /// Server/offline: the tank drives straight through a forest, snapping every tree its hull
    /// meets (Forest.Crush) - a circle round the middle and one round the nose - so they fall the
    /// way it is going. Every tree it fells costs it <see cref="FELL_DRAG"/> of its speed, coming
    /// back at <see cref="FELL_RECOVER"/> a second, so ploughing through a forest is slower than
    /// going round it.
    /// </summary>
    private void CrushTrees(double delta)
    {
        _fellDrag = Mathf.Max(0f, _fellDrag - FELL_RECOVER * (float)delta);
        var forest = Forest.Current;
        var moved = GlobalPosition - _lastCrushPos;
        moved.Y = 0f;
        if (forest == null || moved.LengthSquared() < 0.0004f)
            return;
        _lastCrushPos = GlobalPosition;

        var nose = -GlobalBasis.Z;
        nose.Y = 0f;
        nose = nose.Normalized();
        int felled = forest.Crush(GlobalPosition, CRUSH_RADIUS, moved)
                   + forest.Crush(GlobalPosition + nose * CRUSH_NOSE, CRUSH_RADIUS, moved);
        if (felled > 0)
            _fellDrag = Mathf.Min(MAX_FELL_DRAG, _fellDrag + FELL_DRAG * felled);
    }

    private void HandleState(double delta)
    {
        if (IsInState(TeamEntityStates.ONTHEWAY))
        {
            HandleOnTheWay(delta);
            return;
        }

        if (IsInState(TeamEntityStates.PATROL))
        {
            HandlePatrol(delta);
            return;
        }
        
        if (IsInState(TeamEntityStates.ATTACK))
        {
	        HandleAttack(delta);
	        return;
        }

        if (IsInState(TeamEntityStates.EXITING))
        {
            HandleExiting(delta);
            return;
        }

        if (IsInState(TeamEntityStates.DEPLOYING))
        {
            HandleDeploying();
            return;
        }

        HandleIdle(delta);
    }

    /// <summary>
    /// Swings the hull onto the spotted enemy and lobs a shell at it every <see cref="RELOAD_TIME"/>,
    /// for as long as it stays in reach and in sight. A player order waiting in the queue wins.
    /// </summary>
    private void HandleAttack(double delta)
    {
        // Target can disappear (freed) or be unset; short of FIRE_CREW there is nobody to fire it.
        if (_enemyTarget == null || !GodotObject.IsInstanceValid(_enemyTarget) || _enemyTarget.IsInState(TeamEntityStates.TERMINATED)
            || _enemyTarget.IsMemberOf(TeamMembership.NEUTRAL) || IsMemberOf(TeamMembership.NEUTRAL) || !CanFire || HasPendingStates
            || _enemyTarget.IsFlying || !InRange(_enemyTarget.GlobalPosition))
        {
            DropTarget();
            return;
        }

        _awareT -= delta;
        if (_awareT <= 0.0)
        {
            _awareT = AWARE_CHECK_INTERVAL;
            if (!HasLineOfSight(GetWorld3D().DirectSpaceState, GlobalPosition + Vector3.Up * 1.4f, _enemyTarget, _enemyTarget.GlobalPosition + Vector3.Up * 1.2f))
            {
                DropTarget();
                return;
            }
        }

        var target = _enemyTarget.GlobalPosition;
        float diff = TurnTowards(target, delta, out float step);

        if (Mathf.Abs(diff) > step + Mathf.DegToRad(AIM_TOLERANCE) || _attackT > 0.0)
            return;

        Spotting.Current?.ShowTarget(_teamMembership, _enemyTarget);
        FireShell(target);
        _attackT = RELOAD_TIME;
    }

    public override bool IsEngaging(TeamEntity enemy) =>
        IsInState(TeamEntityStates.ATTACK) && _enemyTarget == enemy && InRange(enemy.GlobalPosition)
        && HasLineOfSight(GetWorld3D().DirectSpaceState, GlobalPosition + Vector3.Up * 1.4f, enemy, enemy.GlobalPosition + Vector3.Up * 1.2f);

    /// <summary>
    /// Swings the hull towards <paramref name="target"/> at TURRET_SPEED, laid on the slope. Returns
    /// how far it was off before this step (radians, signed) and the step it may take.
    /// </summary>
    private float TurnTowards(Vector3 target, double delta, out float step)
    {
        var facing = GlobalBasis.Orthonormalized() * Vector3.Forward;
        var current = Mathf.Atan2(-facing.X, -facing.Z);
        var wanted = Mathf.Atan2(-(target.X - GlobalPosition.X), -(target.Z - GlobalPosition.Z));
        var diff = Mathf.AngleDifference(current, wanted);

        step = Mathf.DegToRad(TURRET_SPEED) * (float)delta;
        var turn = Mathf.Abs(diff) <= step ? diff : Mathf.Sign(diff) * step;
        if (Mathf.Abs(turn) > 0f && RaycastToTerrain(out _, out var n))
        {
            var yaw = current + turn;
            var dir = new Vector3(-Mathf.Sin(yaw), 0f, -Mathf.Cos(yaw));
            // Tilt the heading into the ground plane ourselves (see Artillery.HandleAttack): left
            // horizontal, RotateMatchPlane would swing it a little on a slope and the error would add up.
            var nn = n.Normalized();
            if (nn.Y > 0.01f)
                dir.Y = -(dir.X * nn.X + dir.Z * nn.Z) / nn.Y;
            GlobalTransform = new Transform3D(new Basis(RotateMatchPlane(dir.Normalized(), nn, 1f)), GlobalTransform.Origin);
        }
        return diff;
    }

    private void DropTarget()
    {
        _enemyTarget = null;
        // An order waiting wins over going on with the patrol.
        if (_patrolAfterAttack && !HasPendingStates)
        {
            SetNewState(TeamEntityStates.PATROL);
            return;
        }
        TransitionToNextState();
    }

    /// <summary>Whether a point is far enough not to splash the tank and near enough for the gun.</summary>
    private bool InRange(Vector3 target)
    {
        float d = new Vector2(target.X - GlobalPosition.X, target.Z - GlobalPosition.Z).Length();
        return d >= MIN_RANGE && d <= MAX_RANGE;
    }

    private void FireShell(Vector3 target)
    {
        Main3d.Current.Audio.Play3D("metal_hit_heavy", GlobalPosition);   // placeholder until there is a cannon sound
        Spotting.Current?.OnShot(this, HEARD_RANGE);

        var forward = GlobalBasis.Orthonormalized() * Vector3.Forward;
        var muzzle = GlobalPosition + forward * MUZZLE_AHEAD + Vector3.Up * MUZZLE_HEIGHT;

        var distance = new Vector2(target.X - muzzle.X, target.Z - muzzle.Z).Length();
        var scatter = Mathf.Max(MIN_SCATTER, distance * SHELL_SCATTER);
        var off = scatter * Mathf.Sqrt(System.Random.Shared.NextSingle());
        var around = System.Random.Shared.NextSingle() * Mathf.Tau;
        var landing = target + new Vector3(Mathf.Cos(around) * off, 0, Mathf.Sin(around) * off);

        Main3d.Current.Projectiles.Spawn(new Projectile()
        {
            Shooter = this,
            Pos = muzzle,
            Vel = Projectile.Lob(muzzle, landing, SHELL_SPEED),
            Mask = 0b1111,
            ShooterRid = GetRid(),
            Life = SHELL_FUSE,
            Damage = SHELL_DAMAGE,
            BlastRadius = SHELL_RADIUS,
            Model = ProjectileModel.Shell
        });
    }

    private Node3D? FindVisibleEnemy(float radius)
	{
		var space = GetWorld3D().DirectSpaceState;

		Node3D? best = null;
		float bestD2 = float.PositiveInfinity;

		var myEye = GlobalPosition + Vector3.Up * 1.4f; // “eye” height

		foreach (var entity in Sight.Targets)
		{
			if (entity == this) 
				continue;
			
			if (entity.IsInState(TeamEntityStates.TERMINATED))
				continue;

			// Filter enemies
			if (entity.IsMemberOf(_teamMembership) || entity.IsMemberOf(TeamMembership.NEUTRAL))
				continue;

			// The gun can't be raised at a heli in the air.
			if (entity.IsFlying || !Sight.IsInRange(entity, GlobalPosition, radius))
				continue;

			// Too close for the gun: the shell would burst on the tank too.
			if (!InRange(entity.GlobalPosition))
				continue;

			// Only what it knows of: in the crew's cones (front, or the commander's sweep with the
			// full crew), or spotted right now by a teammate - within the gun's reach (InRange above).
			// Once picked, it keeps the target while it turns onto it (HandleAttack drops it on lost sight).
			if (!SightCovers(entity.GlobalPosition) && !(Spotting.Current?.IsSpotted(_teamMembership, entity) ?? false))
				continue;

			// Approx aim point: enemy center-ish
			var enemyPos = entity.GlobalPosition + Vector3.Up * 1.2f;
			var d2 = myEye.DistanceSquaredTo(enemyPos);
			if (d2 >= bestD2)
				continue;

			if (!HasLineOfSight(space, myEye, entity, enemyPos))
				continue;

			best = entity;
			bestD2 = d2;
		}

		return best;
	}
	
	private bool HasLineOfSight(PhysicsDirectSpaceState3D space, Vector3 from, Node3D enemyRoot, Vector3 enemyAim)
	{
		if (SmokeScreens.Blocks(from, enemyAim))
			return false;

		var ray = new PhysicsRayQueryParameters3D
		{
			From = from,
			To = enemyAim,
			CollideWithAreas = true,
			CollideWithBodies = true,
			CollisionMask = 0b1111 // include obstacles + units; tune
		};

		// Don’t let self-block
		ray.Exclude = new Godot.Collections.Array<Rid> { GetRid() };

		var res = space.IntersectRay(ray);
		if (!res.TryGetValue("collider", out var cv))
			return false;

		if (cv.AsGodotObject() is not Node hitNode)
			return false;

		// If the ray hits anything belonging to the enemy entity, we consider it visible
		for (Node n = hitNode; n != null; n = n.GetParent())
			if (n == enemyRoot)
				return true;

		return false;
	}


    private void HandleExiting(double delta)
    {
        var passengers = ExitPassengers();
        var exitDir = (new Vector3(_moveToCoords.X, GlobalPosition.Y, _moveToCoords.Y) - GlobalPosition).Normalized();
        foreach (var p in passengers)
        {
            p.GlobalPosition = GlobalPosition + exitDir * 5f;
            p.SetVisible(true);
        }

        TransitionToNextState();
    }

    /// <summary>Everyone beyond the crew gets out in a row behind the tank.</summary>
    private void HandleDeploying()
    {
        var leaving = ExitPassengersButCrew();
        var back = (GlobalBasis.Orthonormalized() * Vector3.Back) with { Y = 0 };
        back = back.LengthSquared() > 0.001f ? back.Normalized() : Vector3.Back;
        var side = back.Cross(Vector3.Up);
        for (int i = 0; i < leaving.Count; i++)
        {
            float across = (i - (leaving.Count - 1) / 2f) * 1.5f;
            leaving[i].GlobalPosition = GlobalPosition + back * 5f + side * across;
            leaving[i].SetVisible(true);
        }

        TransitionToNextState();
    }

    private void TransitionToNextState(bool ignoreIdle = false, bool stopSound = true)
    {
        var nextState = GetNextState();
        if (ignoreIdle && (nextState.Item1 == TeamEntityStates.IDLE))
            return;
        if (nextState.Item1 == TeamEntityStates.ONTHEWAY || nextState.Item1 == TeamEntityStates.EXITING
            || nextState.Item1 == TeamEntityStates.DEPLOYING)
            _moveToCoords = (Vector2)nextState.Item2;
        SetNewState(nextState.Item1);

        if (stopSound && _sfxSound.HasValue)
        {
            Main3d.Current.Audio.Stop(_sfxSound.Value);
            _sfxSound = null;
        }
    }

    private void HandleOnTheWay(double delta)
    {
        var globalPositionFlat = new Vector3(GlobalPosition.X, 0, GlobalPosition.Z);
        if ((MoveToCoordinates - globalPositionFlat).Length() > 1f)
        {
            DriveTowards(MoveToCoordinates, delta);
            return;
        }

        TransitionToNextState();
    }

    /// <summary>One frame of driving towards a flat point, the hull laid over the slope it is on.</summary>
    private void DriveTowards(Vector3 target, double delta)
    {
        _alertSpot = null;
        var step = StepTowards(target, delta, MOVE_SPEED * (1f - _fellDrag), out var steer, out var n);
        if (step == StepResult.Degenerate)
            return;

        if (step == StepResult.Moved)
            GlobalTransform = new Transform3D(new Basis(RotateMatchPlane(steer, n,(float)(1.0 - Math.Exp(-12f * GetProcessDeltaTime())))), GlobalTransform.Origin);

        if (!_sfxSound.HasValue)
            _sfxSound = Main3d.Current.Audio.Play3D("tank_driving", GlobalPosition, true);
    }

    /// <summary>The target now engaged was met on patrol: once it is dealt with, the tank drives on.</summary>
    private bool _patrolAfterAttack;

    /// <summary>
    /// Round the circuit. Like a soldier it stops to fight what it meets and then goes on. A lone
    /// checkpoint is a drive there; it stands by once it has arrived.
    /// </summary>
    private void HandlePatrol(double delta)
    {
        if (IsMemberOf(TeamMembership.NEUTRAL) || !TryGetPatrolTarget(VEHICLE_CHECKPOINT_REACH, out var target))
        {
            TransitionToNextState();
            return;
        }

        if (LookForTarget(delta))
        {
            _patrolAfterAttack = true;
            if (_sfxSound.HasValue)
            {
                Main3d.Current.Audio.Stop(_sfxSound.Value);
                _sfxSound = null;
            }
            return;
        }

        DriveTowards(target, delta);
    }

    /// <summary>Every AWARE_CHECK_INTERVAL: an enemy it can fire at puts it in ATTACK (true).</summary>
    private bool LookForTarget(double delta)
    {
	    // Only a manned tank looks for targets; an empty (neutral) one would take every team for an enemy.
	    _awareT -= delta;
	    if (_awareT > 0.0 || IsMemberOf(TeamMembership.NEUTRAL) || HoldFire)
		    return false;
	    _awareT = AWARE_CHECK_INTERVAL;

	    // A lone driver has nobody at the gun: he only turns towards what is spotted, below.
	    var enemy = CanFire ? FindVisibleEnemy(AWARE_RADIUS) : null;
	    if (enemy != null)
	    {
		    _alertTarget = null;
		    _alertSpot = null;
		    _enemyTarget = enemy as TeamEntity;
		    SetNewState(TeamEntityStates.ATTACK);
		    return true;
	    }

	    // Spotted by a teammate but not in our own sight (a hill or a house between): the crew
	    // turns that way when idle - they can't know it is hidden - but there is nothing to shoot.
	    _alertTarget = Spotting.Current?.NearestSpotted(_teamMembership, GlobalPosition, e => e.IsFlying ? 0f : MAX_RANGE + Spotting.AlertMargin);
	    return false;
    }

    private void HandleIdle(double delta)
    {
	    if (LookForTarget(delta))
	    {
		    _patrolAfterAttack = false;
		    return;
	    }
	    if (IsMemberOf(TeamMembership.NEUTRAL) || HoldFire)
	    {
		    _alertTarget = null;
		    _alertSpot = null;
	    }

	    bool spotted = _alertTarget != null && GodotObject.IsInstanceValid(_alertTarget);
	    if (spotted)
		    _alertSpot = _alertTarget.GlobalPosition;
	    if (_alertSpot is Vector3 spot && !HasPendingStates)
	    {
		    float diff = TurnTowards(spot, delta, out float step);
		    if (!spotted && Mathf.Abs(diff) <= step)
			    _alertSpot = null;
	    }

	    TransitionToNextState();
    }

    
    /// <summary>Only an explosive close by wrecks it, with its crew. Bullets, the turret's too, ping off.</summary>
    protected override int BreakAt => HEAVY_BREAK;

    public override float BlastSize => 2.5f;
    protected override SteeringProfile Steering => SteeringProfile.Tank;

    protected override void Break(TeamEntity shooter)
    {
        if (_sfxSound.HasValue)
        {
            Main3d.Current.Audio.Stop(_sfxSound.Value);
            _sfxSound = null;
        }
        _enemyTarget = null;
        base.Break(shooter);
    }

    protected override void HitTaken(int pDamage, TeamEntity pShooter, Vector3 hitPos)
    {
        if (pDamage < 50)
            Main3d.Current.Audio.Play3D("metal_ricochet", GlobalPosition);
        else
            Main3d.Current.Audio.Play3D("metal_hit_heavy", GlobalPosition);
    }

    private void HandleAnimation()
    {
        if (IsInState(TeamEntityStates.ONTHEWAY))
        {
        //    if (_animPlayer.CurrentAnimation != "Moving")
          //      _animPlayer.Play("Moving");
        }
        if (IsInState(TeamEntityStates.IDLE))
        {
            if (_sfxSound.HasValue)
            {
                Main3d.Current.Audio.Stop(_sfxSound.Value);
                _sfxSound = null;
            }

            //if (_animPlayer.CurrentAnimation != "Idle")
              //  _animPlayer.Play("Idle");
              if (RaycastToTerrain(out var gnd, out var n))
              {
                  GlobalTransform =
                      new Transform3D(
                          new Basis(RotateMatchPlane(-GlobalTransform.Basis.Z.Normalized(), n, 1f)), GlobalTransform.Origin);
                  GlobalPosition = new Vector3(GlobalPosition.X, gnd.Y, GlobalPosition.Z);
              }

        }
    }

}