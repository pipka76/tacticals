using System.Collections.Generic;
using System;
using Godot;

namespace tacticals.Code.Game;

public partial class Tank : MovableTeamEntity, IPassengers
{
    private const float MOVE_SPEED = 5f;

    /// <summary>One of ours is manned (an empty one goes neutral), so there is someone to get out.</summary>
    public override void AddCommands(HashSet<CommandMode> into)
    {
        base.AddCommands(into);
        into.Add(CommandMode.Exit);
        into.Add(CommandMode.Deploy);
    }

    /// <summary>It takes all three to run it: with a full tank Deploy lets nobody out.</summary>
    public override int CrewSize => 3;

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
    private const float AWARE_RADIUS = MAX_RANGE;
    private const float RELOAD_TIME = 6f;
    private const float AIM_TOLERANCE = 3f; // deg
    private const float MUZZLE_AHEAD = 3f;
    private const float MUZZLE_HEIGHT = 2f;

    // What the crew sees (Spotting): a narrow cone always off the nose (the driver/gunner), and a
    // wider, longer one that keeps turning all the way round the hull - the commander looking
    // about, so only with the full crew of CrewSize aboard.
    private const float FORWARD_RANGE = 70f;
    private const float FORWARD_FOV = 30f;
    private const float SCAN_RANGE = 100f;
    private const float SCAN_FOV = 60f;
    private const float SCAN_PERIOD = 4f; // seconds for one full turn

    /// <summary>Where the looking-around cone points now, off the hull's nose (radians).</summary>
    private float ScanAngle
    {
        get
        {
            // Each tank sweeps out of step with the others.
            double phase = (GetInstanceId() % 1000) / 1000.0;
            double t = Time.GetTicksMsec() / 1000.0 / SCAN_PERIOD + phase;
            return (float)((t - Math.Floor(t)) * Math.Tau);
        }
    }

    /// <summary>The whole crew is aboard, so the commander has his hands free to look about.</summary>
    private bool HasLookout => _passengers.Count >= CrewSize;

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
        _maxPassengersCapacity = 3;
    }

    public override void _Ready()
    {
        _selectorObject = GetNode<Node3D>("SelectionRing");
        _synchronizer = GetNode<MultiplayerSynchronizer>("ServerSynchronizer");
        _animPlayer = GetNode<AnimationPlayer>("AnimationPlayer");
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
            UpdateClientLoop(IsInState(TeamEntityStates.ONTHEWAY) ? "tank_driving" : null);
            return;
        }

        // Wrecked: it only stands there.
        if (IsInState(TeamEntityStates.TERMINATED))
            return;

        RegisterSight();
        HandleAnimation();

        if (_attackT > 0.0)
            _attackT -= delta;

        if (IsInState(TeamEntityStates.ONTHEWAY))
        {
            UpdatePassengersPosition(GlobalPosition);
            HandleOnTheWay(delta);
            return;
        }
        
        if (IsInState(TeamEntityStates.ATTACK))
        {
	        HandleAttack(delta);
	        return;
        }

        if (IsInState(TeamEntityStates.EXITING))
        {
            UpdatePassengersPosition(GlobalPosition);
            HandleExiting(delta);
            return;
        }

        if (IsInState(TeamEntityStates.DEPLOYING))
        {
            UpdatePassengersPosition(GlobalPosition);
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
        // Target can disappear (freed) or be unset; an emptied tank has nobody to fire it.
        if (_enemyTarget == null || !GodotObject.IsInstanceValid(_enemyTarget) || _enemyTarget.IsInState(TeamEntityStates.TERMINATED)
            || _enemyTarget.IsMemberOf(TeamMembership.NEUTRAL) || IsMemberOf(TeamMembership.NEUTRAL) || HasPendingStates
            || !InRange(_enemyTarget.GlobalPosition))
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

        FireShell(target);
        _attackT = RELOAD_TIME;
    }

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
            Mask = 0b111,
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

		// Broad phase: overlap sphere
		var sphere = new SphereShape3D { Radius = radius };

		var shapeQuery = new PhysicsShapeQueryParameters3D
		{
			Shape = sphere,
			Transform = new Transform3D(Basis.Identity, GlobalPosition),
			// Set to whatever layers your "units" exist on
			CollisionMask = 0b0110, 
			CollideWithAreas = true,
			CollideWithBodies = true
		};

		// Increase if needed; 32 is fine for your scale
		var hits = space.IntersectShape(shapeQuery, 32);

		Node3D? best = null;
		float bestD2 = float.PositiveInfinity;

		var myEye = GlobalPosition + Vector3.Up * 1.4f; // “eye” height

		foreach (var h in hits)
		{
			if (!h.TryGetValue("collider", out var cv))
				continue;

			if (cv.AsGodotObject() is not Node hitNode)
				continue;

			// Walk up to your root entity type
			TeamEntity? entity = null;
			for (Node n = hitNode; n != null; n = n.GetParent())
			{
				if (n is TeamEntity te) { entity = te; break; }
			}
			if (entity == null)
				continue;

			if (entity == this) 
				continue;
			
			if (entity.IsInState(TeamEntityStates.TERMINATED))
				continue;

			// Too close for the gun: the shell would burst on the tank too.
			if (!InRange(entity.GlobalPosition))
				continue;

			// Only what it knows of: in the crew's cones (front, or the commander's sweep with the
			// full crew), or spotted right now by a teammate - within the gun's reach (InRange above).
			// Once picked, it keeps the target while it turns onto it (HandleAttack drops it on lost sight).
			if (!SightCovers(entity.GlobalPosition) && !(Spotting.Current?.IsSpotted(_teamMembership, entity) ?? false))
				continue;

			// Filter enemies
			if (entity.IsMemberOf(_teamMembership) || entity.IsMemberOf(TeamMembership.NEUTRAL))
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
            p.GlobalPosition = p.GlobalPosition + exitDir * 5f;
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
            var step = StepTowards(MoveToCoordinates, delta, MOVE_SPEED, out var steer, out var n);
            if (step == StepResult.Degenerate)
                return;

            if (step == StepResult.Moved)
            {
                // Lay the hull over the slope it is standing on.
                GlobalTransform = new Transform3D(new Basis(RotateMatchPlane(steer, n,(float)(1.0 - Math.Exp(-12f * GetProcessDeltaTime())))), GlobalTransform.Origin);
            }

            if (!_sfxSound.HasValue)
                _sfxSound = Main3d.Current.Audio.Play3D("tank_driving", GlobalPosition, true);

            return;
        }

        TransitionToNextState();
    }

    private void HandleIdle(double delta)
    {
	    // Only a manned tank looks for targets; an empty (neutral) one would take every team for an enemy.
	    _awareT -= delta;
	    if (_awareT <= 0.0 && !IsMemberOf(TeamMembership.NEUTRAL) && !HoldFire)
	    {
		    _awareT = AWARE_CHECK_INTERVAL;

		    var enemy = FindVisibleEnemy(AWARE_RADIUS);
		    if (enemy != null)
		    {
			    _alertTarget = null;
			    _enemyTarget = enemy as TeamEntity;
			    SetNewState(TeamEntityStates.ATTACK);
			    return;
		    }

		    // Spotted by a teammate but not in our own sight (a hill or a house between): the crew
		    // turns that way anyway - they can't know it is hidden - but there is nothing to shoot.
		    _alertTarget = Spotting.Current?.NearestSpotted(_teamMembership, GlobalPosition, _ => MAX_RANGE);
	    }
	    if (IsMemberOf(TeamMembership.NEUTRAL) || HoldFire)
		    _alertTarget = null;

	    if (_alertTarget != null && GodotObject.IsInstanceValid(_alertTarget) && !HasPendingStates)
		    TurnTowards(_alertTarget.GlobalPosition, delta, out _);

	    TransitionToNextState();
    }

    
    /// <summary>Only an explosive close by wrecks it, with its crew. Bullets, the turret's too, ping off.</summary>
    protected override int BreakAt => HEAVY_BREAK;

    public override float BlastSize => 2.5f;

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