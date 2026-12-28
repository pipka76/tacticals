using System.Collections.Generic;
using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// A field gun worked by a crew of <see cref="CREW_SIZE"/> soldiers. It boards like a vehicle, but
/// the crew stays in view: each man stands at his own CrewSpot marker and goes along with the gun.
/// Whoever gets on first claims it for his team; it goes back to neutral once everyone is off.
///
/// It only moves with the full crew on it - short-handed it cannot be pushed, so move orders are
/// ignored. <see cref="FIRE_CREW"/> men are enough to fire it on a ground point (the player's Fire order): it turns the
/// barrel round onto it, lobs a shell that bursts where it lands, then needs time to reload.
/// Out of reach or with fewer men, the order is ignored.
///
/// Enemies go for the crew, never the gun: like the turret's, its colliders - the model's -col
/// meshes - stay on layer 1, which spotting does not look at, so only the soldiers working it get
/// it noticed. Bullets and sight lines still stop on it, so it is cover for them.
/// Layer 1 is also the terrain layer every unit raycasts to find the ground, so the gun lists its
/// colliders for its own ground ray to look through - otherwise it would stand on itself.
/// The box on the gun's own body is only there to make it easy to click: it sits on the
/// click-only Picking layer, which bullets and sight lines never look at.
/// </summary>
public partial class Artillery : MovableTeamEntity, IPassengers
{
    public const int CREW_SIZE = 3;
    /// <summary>Men it takes to aim and fire; moving it takes all of <see cref="CREW_SIZE"/>.</summary>
    public const int FIRE_CREW = 2;

    private const float MOVE_SPEED = 3f;
    /// <summary>How far past the crew spots the crew steps off when getting out.</summary>
    private const float EXIT_STEP = 3f;

    private const float SHELL_SPEED = 64f;
    private const float SHELL_FUSE = 12f;
    private const float SHELL_RADIUS = 10f;
    private const int SHELL_DAMAGE = 200;
    /// <summary>Shells land inside a disc of this share of the distance, never less than <see cref="MIN_SCATTER"/> metres.</summary>
    private const float SHELL_SCATTER = 0.03f;
    private const float MIN_SCATTER = 2f;
    /// <summary>Too close and the shell would burst on the crew; too far and it falls short.</summary>
    public const float MIN_RANGE = 25f;
    public const float MAX_RANGE = 400f;
    /// <summary>How far away its shot is heard, which gives it away (Spotting.OnShot).</summary>
    private const float HEARD_RANGE = 500f;
    private const float RELOAD_TIME = 15f;
    private const float TURN_SPEED = 40f; // deg per second
    private const float AIM_TOLERANCE = 2f; // deg
    private const float MUZZLE_AHEAD = 3.5f;
    private const float MUZZLE_HEIGHT = 1.8f;

    private readonly List<Node3D> _crewSpots = new();
    private Vector3 _fireTarget;
    private double _reloadT;

    public Artillery()
    {
        _maxPassengersCapacity = CREW_SIZE;
    }

    /// <summary>Reachable from anywhere around the trails, not only right at the axle.</summary>
    float IPassengers.BoardReach => 6f;

    /// <summary>The crew works the gun out in the open.</summary>
    bool IPassengers.HidesPassengers => false;

    private bool _netFullCrew;
    private bool _netManned;

    /// <summary>
    /// Whether the gun has its full crew, so it can move. Synced like <see cref="NetManned"/>.
    /// </summary>
    [Export]
    public bool NetFullCrew
    {
        get => IsSimulated ? _passengers.Count >= CREW_SIZE : _netFullCrew;
        set => _netFullCrew = value;
    }

    /// <summary>Enough men on it to move it, on any peer.</summary>
    public bool IsFullyCrewed => NetFullCrew;

    /// <summary>
    /// Whether the gun has men enough to fire (FIRE_CREW), synced by the ServerSynchronizer: the crew count lives on
    /// the simulating peer only, so a network client reads it from here.
    /// </summary>
    [Export]
    public bool NetManned
    {
        get => IsSimulated ? _passengers.Count >= FIRE_CREW : _netManned;
        set => _netManned = value;
    }

    /// <summary>Enough men on it to fire it, on any peer.</summary>
    public bool IsManned => NetManned;

    /// <summary>
    /// Moves only with the full crew. Fire is not offered here: it is a team-wide order that the
    /// palette lights up while any of the team's guns is manned, whatever is selected (Player.UpdatePalette).
    /// </summary>
    public override void AddCommands(HashSet<CommandMode> into)
    {
        if (IsFullyCrewed)
            base.AddCommands(into);
        into.Add(CommandMode.Exit);
    }

    public override void _Ready()
    {
        _selectorObject = GetNode<Node3D>("SelectionRing");
        _synchronizer = GetNodeOrNull<MultiplayerSynchronizer>("ServerSynchronizer");

        for (int i = 1; i <= CREW_SIZE; i++)
        {
            var spot = GetNodeOrNull<Node3D>($"CrewSpot{i}");
            if (spot != null)
                _crewSpots.Add(spot);
        }

        foreach (var node in GetNode("Model").FindChildren("*", nameof(CollisionObject3D), true, false))
        {
            var body = (CollisionObject3D)node;
            body.CollisionMask = 0;
            _ownTerrainColliders.Add(body.GetRid());
        }

        AddToGroup(EntityGroup.MACHINERY);
        AddToGroup(EntityGroup.GROUND_UNIT);
    }

    public override void _Process(double delta)
    {
        ReportDebugRoutes();

        // Network client: the server simulates, the synchronizer brings us the result.
        if (!IsSimulated)
            return;

        if (IsInState(TeamEntityStates.TERMINATED))
            return;

        DropFallen();
        if (_reloadT > 0.0)
            _reloadT -= delta;

        if (IsInState(TeamEntityStates.ATTACK))
        {
            HandleAttack(delta);
            StandCrewAtSpots();
            return;
        }

        if (IsInState(TeamEntityStates.ONTHEWAY))
        {
            HandleOnTheWay(delta);
            StandCrewAtSpots();
            return;
        }

        if (IsInState(TeamEntityStates.PATROL))
        {
            HandlePatrol(delta);
            StandCrewAtSpots();
            return;
        }

        if (IsInState(TeamEntityStates.EXITING))
        {
            HandleExiting();
            return;
        }

        HandleIdle();
        StandCrewAtSpots();
    }

    /// <summary>Only soldiers, and only into a free spot. The team check is the base one: empty takes anyone.</summary>
    bool IPassengers.BoardPassenger(TeamEntity entity)
    {
        if (entity is not Soldier || entity.IsInState(TeamEntityStates.TERMINATED))
            return false;
        if (!BoardPassenger(entity))
            return false;

        StandCrewAtSpots();
        return true;
    }

    /// <summary>Short-handed the gun stays where it is.</summary>
    public override void MoveAlong(IReadOnlyList<Vector2> waypoints)
    {
        if (!IsFullyCrewed)
            return;

        base.MoveAlong(waypoints);
    }

    /// <summary>As MoveAlong. It only goes round: it still fires on command alone, and that ends the patrol.</summary>
    public override void Patrol(IReadOnlyList<Vector2> points)
    {
        if (!IsFullyCrewed)
            return;

        base.Patrol(points);
    }

    /// <summary>Whether a ground point is one the gun can shell from where it stands.</summary>
    public bool InRange(Vector3 target)
    {
        float d = new Vector2(target.X - GlobalPosition.X, target.Z - GlobalPosition.Z).Length();
        return d >= MIN_RANGE && d <= MAX_RANGE;
    }

    /// <summary>
    /// Fire order on a ground point. A direct player order, so whatever was queued is dropped.
    /// With fewer than FIRE_CREW men or out of range it does nothing, and a gun on the move stops first.
    /// </summary>
    public void FireAt(Vector3 target)
    {
        if (!IsManned || !InRange(target))
            return;

        // Already aiming: just swing onto the new spot instead of firing at the old one first.
        if (IsInState(TeamEntityStates.ATTACK))
        {
            ClearPendingStates();
            _fireTarget = target;
            return;
        }

        EnqueueState(TeamEntityStates.ATTACK, target, true);
        if (IsInState(TeamEntityStates.ONTHEWAY) || IsInState(TeamEntityStates.PATROL))
            SetNewState(TeamEntityStates.IDLE);
    }

    /// <summary>Getting out is a direct order: the crew drops the aim (and the reload wait) rather than queue behind it.</summary>
    public override void OrderExit(Vector2 whereTo)
    {
        if (IsInState(TeamEntityStates.ATTACK))
        {
            ClearPendingStates();
            SetNewState(TeamEntityStates.IDLE);
        }

        base.OrderExit(whereTo);
    }

    /// <summary>Turns onto the target, fires once the barrel is on it and the gun is loaded, then carries on.</summary>
    private void HandleAttack(double delta)
    {
        if (!IsManned || !InRange(_fireTarget))
        {
            ClearPendingStates();
            SetNewState(TeamEntityStates.IDLE);
            return;
        }

        var facing = GlobalBasis.Orthonormalized() * Vector3.Forward;
        var current = Mathf.Atan2(-facing.X, -facing.Z);
        var wanted = Mathf.Atan2(-(_fireTarget.X - GlobalPosition.X), -(_fireTarget.Z - GlobalPosition.Z));
        var diff = Mathf.AngleDifference(current, wanted);

        float step = Mathf.DegToRad(TURN_SPEED) * (float)delta;
        var turn = Mathf.Abs(diff) <= step ? diff : Mathf.Sign(diff) * step;
        if (Mathf.Abs(turn) > 0f && RaycastToTerrain(out _, out var n))
        {
            var yaw = current + turn;
            var dir = new Vector3(-Mathf.Sin(yaw), 0f, -Mathf.Cos(yaw));
            // Tilt the heading into the ground plane ourselves. Left horizontal, RotateMatchPlane
            // would project it and swing its heading a little on a slope; the next frame would
            // measure from there and the error would add up until the barrel could not reach
            // the target at all.
            var nn = n.Normalized();
            if (nn.Y > 0.01f)
                dir.Y = -(dir.X * nn.X + dir.Z * nn.Z) / nn.Y;
            GlobalTransform = new Transform3D(new Basis(RotateMatchPlane(dir.Normalized(), nn, 1f)), GlobalTransform.Origin);
        }

        if (Mathf.Abs(diff) > step + Mathf.DegToRad(AIM_TOLERANCE) || _reloadT > 0.0)
            return;

        Fire();
        TransitionToNextState();
    }

    private void Fire()
    {
        _reloadT = RELOAD_TIME;
        Main3d.Current.Audio.Play3D("artillery_fire", GlobalPosition);
        Spotting.Current?.OnShot(this, HEARD_RANGE);

        var forward = GlobalBasis.Orthonormalized() * Vector3.Forward;
        var muzzle = GlobalPosition + forward * MUZZLE_AHEAD + Vector3.Up * MUZZLE_HEIGHT;

        var distance = new Vector2(_fireTarget.X - muzzle.X, _fireTarget.Z - muzzle.Z).Length();
        var scatter = Mathf.Max(MIN_SCATTER, distance * SHELL_SCATTER);
        var off = scatter * Mathf.Sqrt(System.Random.Shared.NextSingle());
        var around = System.Random.Shared.NextSingle() * Mathf.Tau;
        var landing = _fireTarget + new Vector3(Mathf.Cos(around) * off, 0, Mathf.Sin(around) * off);

        Main3d.Current.Projectiles.Spawn(new Projectile()
        {
            Shooter = this,
            Pos = muzzle,
            Vel = Projectile.Lob(muzzle, landing, SHELL_SPEED),
            Mask = 0b1111,
            ShooterRid = GetRid(),
            ExtraExclude = _ownTerrainColliders,
            Life = SHELL_FUSE,
            Damage = SHELL_DAMAGE,
            BlastRadius = SHELL_RADIUS,
            Model = ProjectileModel.Shell,
            ImpactSound = "artillery_shell_impact"
        });
    }

    public override void PortTo(Vector2 coords)
    {
        base.PortTo(coords);
        StandCrewAtSpots();
    }

    /// <summary>
    /// Puts each crewman at his spot, facing where the barrel points. Every frame, so the crew
    /// keeps its places while the gun moves and tilts over the ground.
    /// </summary>
    private void StandCrewAtSpots()
    {
        // Same convention as the units: yaw 0 faces -Z, and so does the barrel.
        var facing = GlobalBasis.Orthonormalized() * Vector3.Forward;
        var yaw = Mathf.Atan2(-facing.X, -facing.Z);

        for (int i = 0; i < _passengers.Count; i++)
        {
            var p = _passengers[i];
            p.GlobalPosition = i < _crewSpots.Count ? _crewSpots[i].GlobalPosition : GlobalPosition;
            p.GlobalRotation = new Vector3(0f, yaw, 0f);
        }
    }

    /// <summary>A crewman killed at the gun frees his spot. With nobody left it is up for grabs again.</summary>
    private void DropFallen()
    {
        int dropped = _passengers.RemoveAll(p => !GodotObject.IsInstanceValid(p) || p.IsInState(TeamEntityStates.TERMINATED));
        if (dropped > 0 && _passengers.Count == 0)
            _teamMembership = TeamMembership.NEUTRAL;
    }

    /// <summary>The crew steps off away from the gun, towards where they were sent.</summary>
    private void HandleExiting()
    {
        var exitDir = new Vector3(_moveToCoords.X, GlobalPosition.Y, _moveToCoords.Y) - GlobalPosition;
        exitDir.Y = 0f;
        exitDir = exitDir.LengthSquared() < 0.0001f ? Vector3.Zero : exitDir.Normalized();

        foreach (var p in ExitPassengers())
        {
            p.GlobalPosition += exitDir * EXIT_STEP;
            p.SetVisible(true);
        }

        TransitionToNextState();
    }

    private void TransitionToNextState()
    {
        var nextState = GetNextState();
        if (nextState.Item1 == TeamEntityStates.ONTHEWAY || nextState.Item1 == TeamEntityStates.EXITING)
            _moveToCoords = (Vector2)nextState.Item2;
        if (nextState.Item1 == TeamEntityStates.ATTACK)
            _fireTarget = (Vector3)nextState.Item2;
        SetNewState(nextState.Item1);
    }

    private void HandleOnTheWay(double delta)
    {
        // Losing a man on the way stops the gun where it is.
        if (!IsFullyCrewed)
        {
            ClearPendingStates();
            SetNewState(TeamEntityStates.IDLE);
            return;
        }

        var globalPositionFlat = new Vector3(GlobalPosition.X, 0, GlobalPosition.Z);
        if ((MoveToCoordinates - globalPositionFlat).Length() > 1f)
        {
            PushTowards(MoveToCoordinates, delta);
            return;
        }

        TransitionToNextState();
    }

    /// <summary>One frame of pushing the gun towards a flat point, the carriage laid over the slope it is on.</summary>
    private void PushTowards(Vector3 target, double delta)
    {
        if (StepTowards(target, delta, MOVE_SPEED, out var steer, out var n) == StepResult.Moved)
            GlobalTransform = new Transform3D(new Basis(RotateMatchPlane(steer, n, (float)(1.0 - Mathf.Exp(-12f * delta)))), GlobalTransform.Origin);
    }

    /// <summary>Round the circuit while the crew is complete. A lone checkpoint is a move there.</summary>
    private void HandlePatrol(double delta)
    {
        if (IsFullyCrewed && TryGetPatrolTarget(VEHICLE_CHECKPOINT_REACH, out var target))
        {
            PushTowards(target, delta);
            return;
        }

        ClearPendingStates();
        SetNewState(TeamEntityStates.IDLE);
    }

    private void HandleIdle()
    {
        if (RaycastToTerrain(out var gnd, out var n))
        {
            GlobalTransform = new Transform3D(new Basis(RotateMatchPlane(-GlobalTransform.Basis.Z.Normalized(), n, 1f)), GlobalTransform.Origin);
            GlobalPosition = new Vector3(GlobalPosition.X, gnd.Y, GlobalPosition.Z);
        }

        TransitionToNextState();
    }

    /// <summary>
    /// An explosive close by wrecks it; bullets, however many, only ping off the steel. The crew
    /// stands out in the open: it steps off, and the blast deals with each of them on its own.
    /// </summary>
    protected override int BreakAt => HEAVY_BREAK;

    public override float BlastSize => 2f;
    protected override SteeringProfile Steering => SteeringProfile.Gun;

    protected override void HitTaken(int pDamage, TeamEntity pShooter, Vector3 hitPos)
    {
        if (pDamage < 50)
            Main3d.Current.Audio.Play3D("metal_ricochet", GlobalPosition);
        else
            Main3d.Current.Audio.Play3D("metal_hit_heavy", GlobalPosition);
    }
}
