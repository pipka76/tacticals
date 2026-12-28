using System.Collections.Generic;
using Godot;

namespace tacticals.Code.Game;

public partial class Heli : MovableTeamEntity, IPassengers
{
    private const float MOVE_SPEED = 10f;
    private const float FLIGHT_LEVEL = 40f;
    private const float CLIMB_SPEED = 15f;
    private float _aboveGround;
    private AnimationPlayer _animPlayer;  
    private SoundHandle? _sfxSound;

    /// <summary>One of ours is manned (an empty one goes neutral), so there is someone to get out.</summary>
    public override void AddCommands(HashSet<CommandMode> into)
    {
        // Going down: nothing anyone can order any more.
        if (IsCrashing)
            return;
        base.AddCommands(into);
        into.Add(CommandMode.Exit);
        into.Add(CommandMode.Land);
        into.Add(CommandMode.Deploy);
    }

    /// <summary>Just the pilot: everyone else jumps on Deploy.</summary>
    public override int CrewSize => 1;

    /// <summary>How far from the Deploy point the jumpers land, at most.</summary>
    private const float DROP_SPREAD = 5f;

    /// <summary>Crates in the hold. Each takes a seat; none of them ever flies the heli.</summary>
    private readonly List<Crate> _cargo = new();

    protected override int OccupiedSeats => base.OccupiedSeats + _cargo.Count;

    /// <summary>
    /// Takes <paramref name="crate"/> into the hold, if there is a free seat: it is hidden until an
    /// Exit sets it down or a Deploy drops it by parachute.
    /// </summary>
    public bool LoadCrate(Crate crate)
    {
        if (crate == null || crate.IsStowed || _cargo.Contains(crate) || OccupiedSeats >= _maxPassengersCapacity)
            return false;

        crate.Stow();
        _cargo.Add(crate);
        return true;
    }

    /// <summary>Takes everything out of the hold, forgetting crates that are gone meanwhile.</summary>
    private List<Crate> TakeCargo()
    {
        var cargo = new List<Crate>();
        foreach (var crate in _cargo)
            if (GodotObject.IsInstanceValid(crate) && !crate.IsQueuedForDeletion())
                cargo.Add(crate);
        _cargo.Clear();
        return cargo;
    }

    /// <summary>
    /// Flies over <paramref name="at"/> (taking off first if it is down), drops everyone but the
    /// pilot there by parachute and hovers on. A direct order: the queue is dropped.
    /// </summary>
    public override void OrderDeploy(Vector2 at)
    {
        if (IsMemberOf(TeamMembership.NEUTRAL) || IsCrashing)
            return;

        ClearPendingStates();
        _moveToCoords = at;

        bool grounded = _aboveGround != FLIGHT_LEVEL;
        if (grounded)
            EnqueueState(TeamEntityStates.ONTHEWAY, at);
        EnqueueState(TeamEntityStates.DEPLOYING, at);
        EnqueueState(TeamEntityStates.HOVER, null);

        SetNewState(grounded ? TeamEntityStates.TAKEOFF : TeamEntityStates.ONTHEWAY);
    }

    /// <summary>
    /// Flies to <paramref name="at"/> (taking off first if it is down) and lands there; nobody
    /// gets out. A direct order: the queue is dropped.
    /// </summary>
    public override void OrderLand(Vector2 at)
    {
        if (IsMemberOf(TeamMembership.NEUTRAL) || IsCrashing)
            return;

        ClearPendingStates();
        _moveToCoords = at;

        bool grounded = _aboveGround != FLIGHT_LEVEL;
        if (grounded)
            EnqueueState(TeamEntityStates.ONTHEWAY, at);
        EnqueueState(TeamEntityStates.LANDING, null);

        SetNewState(grounded ? TeamEntityStates.TAKEOFF : TeamEntityStates.ONTHEWAY);
    }

    public Heli()
    {
        // The pilot in front and five in the back - a seat each under Seats in Heli.tscn.
        _maxPassengersCapacity = 6;
        _aboveGround = 0;
    }

    public override void _Ready()
    {
        _selectorObject = GetNode<Node3D>("SelectionRing");
        _synchronizer = GetNode<MultiplayerSynchronizer>("ServerSynchronizer");
        _animPlayer = GetNode<AnimationPlayer>("AnimationPlayer");
        _engine = GetNodeOrNull<Node>("Engine");
        var seats = GetNodeOrNull<Node>("Seats");
        if (seats != null)
            foreach (var seat in seats.GetChildren())
                if (seat is Node3D marker)
                    _seats.Add(marker);
        AddToGroup(EntityGroup.MACHINERY);
        AddToGroup(EntityGroup.GROUND_UNIT);
    }

    // Called every frame. 'delta' is the elapsed time since the previous frame.
    public override void _Process(double delta)
    {
        ReportDebugRoutes();

        // Network client: the server simulates, the synchronizer brings us the result.
        // Take-off and engine-off are one-shots the server sends; the loops are ours to keep.
        if (!IsSimulated)
        {
            StringName loop = null;
            if (IsInState(TeamEntityStates.ONTHEWAY) || IsInState(TeamEntityStates.PATROL) || IsInState(TeamEntityStates.CRASHING))
                loop = "heli_flight";
            else if (IsInState(TeamEntityStates.HOVER) || IsInState(TeamEntityStates.LANDING))
                loop = "heli_hover";
            UpdateClientLoop(loop);
            return;
        }

        if (IsInState(TeamEntityStates.TERMINATED))
        {
            HandleWreckFall(delta);
            return;
        }

        HandleAnimation();

        if (IsInState(TeamEntityStates.CRASHING))
        {
            HandleCrash(delta);
            SeatPassengers();
            return;
        }

        if (RaycastToTerrain(out var gnd, out _))
            GlobalPosition = new Vector3(GlobalPosition.X, gnd.Y + _aboveGround, GlobalPosition.Z);

        TendCrew();
        if (IsCrashing)
            return;

        SeatPassengers();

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

        if (IsInState(TeamEntityStates.LANDING))
        {
            HandleLanding(delta);
            return;
        }

        if (IsInState(TeamEntityStates.EXITING))
        {
            HandleExiting(delta);
            return;
        }

        if (IsInState(TeamEntityStates.TAKEOFF))
        {
            HandleTakeOff(delta);
            return;
        }

        if (IsInState(TeamEntityStates.HOVER))
        {
            HandleHover();
            return;
        }

        if (IsInState(TeamEntityStates.DEPLOYING))
        {
            HandleDeploying();
            return;
        }
        
        HandleIdle();
    }

    /// <summary>Wrecked: drops out of the sky onto the ground and stays there.</summary>
    private void HandleWreckFall(double delta)
    {
        if (_aboveGround <= 0f)
            return;

        _aboveGround = Mathf.Max(0f, _aboveGround - WRECK_FALL_SPEED * (float)delta);
        if (RaycastToTerrain(out var gnd, out _))
            GlobalPosition = new Vector3(GlobalPosition.X, gnd.Y + _aboveGround, GlobalPosition.Z);
        if (_aboveGround <= 0f)
        {
            RemoveFromGroup(EntityGroup.AIR_UNIT);
            AddToGroup(EntityGroup.GROUND_UNIT);
        }
    }

    private const float WRECK_FALL_SPEED = 25f;

    /// <summary>An explosive close by wrecks it, with everyone and everything inside.</summary>
    protected override int BreakAt => HEAVY_BREAK;

    /// <summary>
    /// Any bullet can go through the hull: it kills whoever's seat it flies into (his own body, placed
    /// there by SeatPassengers). The turret's (PIERCE) always does, and also stops the engine; a rifle's
    /// is mostly caught by the floor and frame (HULL_STOPS) and glances off the engine.
    /// </summary>
    protected override int PierceAt => 1;

    /// <summary>Share of rifle rounds the hull stops.</summary>
    private const float HULL_STOPS = 2f / 3f;

    public override bool IsFlying => _aboveGround > 0f;

    /// <summary>Half the height of a man's body, from his seat up.</summary>
    private const float SEATED_AIM_HEIGHT = 0.7f;

    /// <summary>The one flying it, in his seat: the hull lets the bullet through to him.</summary>
    public override Vector3 RifleAimPoint
    {
        get
        {
            foreach (var p in _passengers)
                if (GodotObject.IsInstanceValid(p) && !p.IsInState(TeamEntityStates.TERMINATED))
                    return p.GlobalPosition + GlobalBasis.Y.Normalized() * SEATED_AIM_HEIGHT;
            return base.RifleAimPoint;
        }
    }

    public override float BlastSize => 3f;
    /// <summary>Landed, units keep clear of its body (the rotor turns above head height).</summary>
    public override float SteeringRadius => 2.5f;

    /// <summary>
    /// The hull only: what is inside (crew, engine) is what such a round is judged by. Asked once per
    /// round (ProjectileManager), so the draw for a rifle's is made here.
    /// </summary>
    public override bool LetsThrough(int punch, Node part) =>
        part == this && !IsInState(TeamEntityStates.TERMINATED)
        && (punch >= PIERCE || System.Random.Shared.NextSingle() >= HULL_STOPS);

    protected override bool HitPart(Node part, int punch, TeamEntity shooter)
    {
        if (_engine == null)
            return false;
        for (Node n = part; n != null && n != this; n = n.GetParent())
        {
            if (n != _engine)
                continue;
            if (punch >= PIERCE)
                StartCrash(shooter);
            return true;
        }
        // Stopped by the hull: nobody inside is hurt.
        return punch < PIERCE;
    }

    protected override void Break(TeamEntity shooter)
    {
        if (_sfxSound.HasValue)
        {
            Main3d.Current.Audio.Stop(_sfxSound.Value);
            _sfxSound = null;
        }
        foreach (var crate in TakeCargo())
            crate.Kill(shooter);
        var aboard = new List<TeamEntity>(_passengers);
        base.Break(shooter);
        // They die with it; their bodies must not stay behind as invisible cover (in the sky, too).
        foreach (var p in aboard)
            Unbody(p);
    }

    // ---- Seats, crew and the crash ----

    /// <summary>Where each one aboard sits, in boarding order: the first is the pilot's seat.</summary>
    private readonly List<Node3D> _seats = new();

    /// <summary>The engine's hit-box: a turret's round in it brings the heli down.</summary>
    private Node _engine;

    private TeamEntity _crashCause;
    private float _fallSpeed;
    private float _crashDrift;
    private float _crashSpin;

    private const float CRASH_GRAVITY = 9.81f;
    private const float CRASH_MAX_FALL = 35f;
    /// <summary>Turn rate of the spin on the way down, radians a second.</summary>
    private const float CRASH_SPIN = 2.5f;

    public bool IsCrashing => IsInState(TeamEntityStates.CRASHING);

    /// <summary>
    /// Everyone aboard at his seat, turned with the heli, so a round through the cabin finds his
    /// body there. The first one aboard flies it and sits in the pilot's seat.
    /// </summary>
    private void SeatPassengers()
    {
        if (_seats.Count == 0)
        {
            UpdatePassengersPosition(GlobalPosition);
            return;
        }

        for (int i = 0; i < _passengers.Count; i++)
        {
            var p = _passengers[i];
            if (!GodotObject.IsInstanceValid(p))
                continue;
            var seat = _seats[Mathf.Min(i, _seats.Count - 1)];
            p.GlobalPosition = seat.GlobalPosition;
            p.GlobalRotation = GlobalRotation;
        }
    }

    /// <summary>
    /// Clears out who was shot in his seat. The pilot's place passes to the next one aboard, who
    /// flies on; with nobody left the heli goes down out of control (on the ground it just stands
    /// empty, for anyone to take).
    /// </summary>
    private void TendCrew()
    {
        TeamEntity lastDead = null;
        for (int i = _passengers.Count - 1; i >= 0; i--)
        {
            var p = _passengers[i];
            if (GodotObject.IsInstanceValid(p) && !p.IsInState(TeamEntityStates.TERMINATED))
                continue;
            _passengers.RemoveAt(i);
            if (GodotObject.IsInstanceValid(p))
            {
                Unbody(p);
                lastDead = p;
            }
        }

        if (lastDead == null || _passengers.Count > 0)
            return;

        _teamMembership = TeamMembership.NEUTRAL;
        if (lastDead.LastHitBy.HasValue)
            LastHitBy = lastDead.LastHitBy;
        if (_aboveGround > 0f)
            StartCrash(null);
        else
        {
            ClearPendingStates();
            SetNewState(TeamEntityStates.IDLE);
        }
    }

    /// <summary>A dead man's body: hidden already, and now no longer in the way of anything.</summary>
    private static void Unbody(TeamEntity dead)
    {
        if (GodotObject.IsInstanceValid(dead))
            dead.CollisionLayer = 0;
    }

    /// <summary>Engine shot, or nobody left to fly it: it goes down, nobody gets out, no order is taken.</summary>
    private void StartCrash(TeamEntity shooter)
    {
        if (IsCrashing || IsInState(TeamEntityStates.TERMINATED))
            return;

        _crashCause = shooter;
        _fallSpeed = 0f;
        _crashDrift = IsInState(TeamEntityStates.ONTHEWAY) || IsInState(TeamEntityStates.PATROL) ? MOVE_SPEED : 0f;
        _crashSpin = GD.Randf() < 0.5f ? -CRASH_SPIN : CRASH_SPIN;
        ClearPendingStates();
        SetNewState(TeamEntityStates.CRASHING);

        if (_sfxSound.HasValue)
            Main3d.Current.Audio.Stop(_sfxSound.Value);
        _sfxSound = Main3d.Current.Audio.Play3D("heli_flight", GlobalPosition, true);
    }

    /// <summary>Falls faster and faster, spinning and sliding on; on the ground it is a wreck, and so is everyone in it.</summary>
    private void HandleCrash(double delta)
    {
        float dt = (float)delta;
        _fallSpeed = Mathf.Min(_fallSpeed + CRASH_GRAVITY * dt, CRASH_MAX_FALL);
        _aboveGround = Mathf.Max(0f, _aboveGround - _fallSpeed * dt);
        _crashDrift = Mathf.MoveToward(_crashDrift, 0f, 2f * dt);

        var forward = -GlobalBasis.Z;
        forward.Y = 0f;
        var pos = GlobalPosition + (forward.LengthSquared() > 0.0001f ? forward.Normalized() : Vector3.Zero) * _crashDrift * dt;
        RotateY(_crashSpin * dt);

        if (RaycastToTerrain(out var gnd, out _))
            pos.Y = gnd.Y + _aboveGround;
        else
            pos.Y -= _fallSpeed * dt;   // no ground found under it (off the map's edge): it still comes down
        GlobalPosition = pos;

        if (_aboveGround > 0f)
            return;

        RemoveFromGroup(EntityGroup.AIR_UNIT);
        AddToGroup(EntityGroup.GROUND_UNIT);
        Break(_crashCause);
    }

    private void HandleIdle()
    {
        TransitionToNextState();
    }

    private void HandleOnTheWay(double delta)
    {
        var globalPositionFlat = new Vector3(GlobalPosition.X, 0, GlobalPosition.Z);
        if ((MoveToCoordinates - globalPositionFlat).Length() > 1f)
        {
            FlyTowards(MoveToCoordinates, delta);
            return;
        }

        TransitionToNextState();
    }

    /// <summary>One frame of flight towards a flat point it isn't at yet, leaning into it.</summary>
    private void FlyTowards(Vector3 target, double delta)
    {
        var globalPositionFlat = new Vector3(GlobalPosition.X, 0, GlobalPosition.Z);
        if (RaycastToTerrain(out var gnd, out _))
        {
            var direction = (target - globalPositionFlat).Normalized();
            
            // 1) Face the move direction (Godot forward is -Z, so this makes -Z point to dir)
            Basis face = Basis.LookingAt(direction, Vector3.Up);
            // 2) Additional rotation (lean / match plane). This must return a rotation (Basis or Quaternion)
            Basis extra = new Basis(
                RotateMatchPlane(
                    Vector3.Forward,
                    Vector3.Up.Rotated(Vector3.Left, 0.35f),
                    1f
                )
            );
            // 3) Combine them
            Basis finalBasis = face * extra; // local-space “extra” tilt
            
            //_rayCast.GlobalPosition = GlobalPosition;
            //_rayCast.TargetPosition = GlobalPosition + direction * 30f;
            //if(!_rayCast.IsColliding())
            
            var moveXZ = GlobalPosition + direction * (float)delta * MOVE_SPEED;
            moveXZ.Y = gnd.Y + _aboveGround;
            GlobalPosition = moveXZ;
            GlobalTransform = new Transform3D(finalBasis, GlobalTransform.Origin);
        }

        if (!_sfxSound.HasValue)
            _sfxSound = Main3d.Current.Audio.Play3D("heli_flight", GlobalPosition, true);
    }

    /// <summary>Round the circuit without stopping. A lone checkpoint is a flight there; it hovers over it.</summary>
    private void HandlePatrol(double delta)
    {
        if (TryGetPatrolTarget(VEHICLE_CHECKPOINT_REACH, out var target))
        {
            FlyTowards(target, delta);
            return;
        }

        EnqueueState(TeamEntityStates.HOVER);
        TransitionToNextState();
    }

    private void HandleHover()
    {
        if (!_sfxSound.HasValue)
            _sfxSound = Main3d.Current.Audio.Play3D("heli_hover", GlobalPosition, true);

        TransitionToNextState(true);
    }

    private void HandleTakeOff(double delta)
    {
        if (_aboveGround < FLIGHT_LEVEL)
        {
            if (!_sfxSound.HasValue)
                _sfxSound = Main3d.Current.Audio.Play3D("heli_take_off", GlobalPosition);
            
            _aboveGround += (float)delta * CLIMB_SPEED;
        }
        
        if (_aboveGround >= FLIGHT_LEVEL)
        {
            RemoveFromGroup(EntityGroup.GROUND_UNIT);
            AddToGroup(EntityGroup.AIR_UNIT);

            _aboveGround = FLIGHT_LEVEL;
            TransitionToNextState();
        }
    }

    private void HandleLanding(double delta)
    {
        if (_aboveGround > 0)
        {
            if (!_sfxSound.HasValue)
                _sfxSound = Main3d.Current.Audio.Play3D("heli_hover", GlobalPosition, true);
            
            _aboveGround -= (float)delta * CLIMB_SPEED;
            if (_aboveGround <= 0)
            {
                _aboveGround = 0;
            }
        }

        if (_aboveGround == 0)
        {
            RemoveFromGroup(EntityGroup.AIR_UNIT);
            AddToGroup(EntityGroup.GROUND_UNIT);
            
            if (RaycastToTerrain(out var gnd, out var n))
            {
                GlobalTransform =
                    new Transform3D(
                        new Basis(RotateMatchPlane(-GlobalTransform.Basis.Z.Normalized(), n, 1f)), GlobalTransform.Origin);
                GlobalPosition = new Vector3(GlobalPosition.X, gnd.Y, GlobalPosition.Z);
            }
         
            if (_sfxSound.HasValue)
            {
                Main3d.Current.Audio.Stop(_sfxSound.Value);
            }
            Main3d.Current.Audio.Play3D("heli_off", GlobalPosition);
            
            TransitionToNextState();
        }
    }
    
    private void HandleExiting(double delta)
    {
        if (_aboveGround > 0)
        {
            EnqueueState(TeamEntityStates.ONTHEWAY, _moveToCoords);
            EnqueueState(TeamEntityStates.LANDING);
            EnqueueState(TeamEntityStates.EXITING, _moveToCoords);
        }

        if (_aboveGround == 0)
        {
            var passengers = ExitPassengers();
            var exitDir = (new Vector3(_moveToCoords.X, GlobalPosition.Y, _moveToCoords.Y) - GlobalPosition).Normalized();
            foreach (var p in passengers)
            {
                // Out of his seat, down onto the ground beside the heli, standing upright again.
                var seat = p.GlobalPosition;
                p.GlobalPosition = new Vector3(seat.X, GlobalPosition.Y, seat.Z) + exitDir * 5f;
                p.GlobalRotation = new Vector3(0f, GlobalRotation.Y, 0f);
                p.SetVisible(true);
            }

            // The crates go down beside them, in a row across the way out.
            var cargo = TakeCargo();
            var flatOut = new Vector2(exitDir.X, exitDir.Z);
            if (flatOut.LengthSquared() < 0.001f)
                flatOut = Vector2.Right;
            flatOut = flatOut.Normalized();
            var across = new Vector2(-flatOut.Y, flatOut.X);
            var here = new Vector2(GlobalPosition.X, GlobalPosition.Z);
            for (int i = 0; i < cargo.Count; i++)
                cargo[i].Unload(here + flatOut * 7f + across * ((i - (cargo.Count - 1) / 2f) * 2.5f));
        }

        TransitionToNextState();
    }

    /// <summary>
    /// Everyone but the pilot jumps, and every crate in the hold goes out with its own parachute;
    /// each comes down on its own spot around the Deploy point.
    /// </summary>
    private void HandleDeploying()
    {
        var jumpers = ExitPassengersButCrew();
        var cargo = TakeCargo();
        int count = jumpers.Count + cargo.Count;
        float turn = GD.Randf() * Mathf.Tau;
        for (int i = 0; i < count; i++)
        {
            float angle = turn + i * Mathf.Tau / count;
            float reach = count == 1 ? 0f : DROP_SPREAD * (0.6f + 0.4f * GD.Randf());
            var landAt = _moveToCoords + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * reach;
            // Out of the door one after another, a little below and beside the cabin.
            var from = GlobalPosition + new Vector3(Mathf.Cos(angle), -2f, Mathf.Sin(angle)) * 1.5f;

            if (i < jumpers.Count)
                jumpers[i].GlobalRotation = new Vector3(0f, GlobalRotation.Y, 0f);

            if (i >= jumpers.Count)
                cargo[i - jumpers.Count].Parachute(from, landAt, _teamMembership);
            else if (jumpers[i] is Soldier soldier)
                soldier.Parachute(from, landAt);
            else
            {
                jumpers[i].GlobalPosition = from;
                jumpers[i].SetVisible(true);
            }
        }

        TransitionToNextState(false, false);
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

    /// <summary>Helis fly: only RESTRICTED stops them, not ground obstacles.</summary>
    protected override MovementDomain Domain => MovementDomain.Air;

    public override void MoveAlong(IReadOnlyList<Vector2> waypoints)
    {
        if (waypoints == null || waypoints.Count == 0 || IsCrashing)
            return;

        // this is command from player directly, so forget everything and listen!
        ClearPendingStates();
        _moveToCoords = waypoints[0];

        // Grounded, the first leg has to wait behind the climb, so it gets queued with the rest.
        // Already at altitude, the first leg starts immediately and only the rest are queued.
        bool grounded = _aboveGround != FLIGHT_LEVEL;

        for (int i = grounded ? 0 : 1; i < waypoints.Count; i++)
            EnqueueState(TeamEntityStates.ONTHEWAY, waypoints[i]);

        // Settle into a hover once the last leg is done, rather than dropping straight to IDLE.
        EnqueueState(TeamEntityStates.HOVER, null);

        SetNewState(grounded ? TeamEntityStates.TAKEOFF : TeamEntityStates.ONTHEWAY);
    }

    /// <summary>As MoveAlong: up to flight level first if it isn't there.</summary>
    public override void Patrol(IReadOnlyList<Vector2> points)
    {
        if (IsMemberOf(TeamMembership.NEUTRAL) || points == null || points.Count == 0 || IsCrashing)
            return;

        ClearPendingStates();
        SetPatrolRoute(points);

        bool grounded = _aboveGround != FLIGHT_LEVEL;
        if (grounded)
            EnqueueState(TeamEntityStates.PATROL);
        SetNewState(grounded ? TeamEntityStates.TAKEOFF : TeamEntityStates.PATROL);
    }

    private void HandleAnimation()
    {
        if (IsInState(TeamEntityStates.ONTHEWAY))
        {
        }

        if (IsInState(TeamEntityStates.TAKEOFF))
        {
        }

        if (IsInState(TeamEntityStates.IDLE))
        {
        }
    }
}