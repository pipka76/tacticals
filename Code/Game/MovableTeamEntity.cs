using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using tacticals.Code.Game;

public partial class MovableTeamEntity : TeamEntity
{
    protected const float ARRIVE_SLOW_RADIUS = 2.0f;    // start slowing down near slot
    protected const float MIN_SPEED_FACTOR = 0.25f;     // never fully stop while moving
    protected Vector2 _moveToCoords;
    // Flat (height 0), like every distance measured to them.
    protected List<Vector3> _patrolCheckpoints = new List<Vector3>();
    private int _patrolCheckpointsIndex = 0;

    public Vector3 MoveToCoordinates => new Vector3(_moveToCoords.X, 0, _moveToCoords.Y);

    // What a network client got from the server for the two below.
    private Vector3[] _syncedMovePath = Array.Empty<Vector3>();
    private Vector3[] _syncedPatrolPath = Array.Empty<Vector3>();

    // The simulating peer reads its own state; a client reads what the synchronizer brought.
    // Guarded for outside the tree (no Multiplayer there), e.g. when the spawner reads spawn state.
    private bool ReadsOwnState => !IsInsideTree() || IsSimulated;

    /// <summary>
    /// Where the unit is headed: the current leg's target, then every leg still queued. Empty
    /// unless it is on the way. Synchronized to clients for the debug overlay.
    /// </summary>
    [Export]
    public Vector3[] NetMovePath
    {
        get
        {
            if (!ReadsOwnState)
                return _syncedMovePath;
            if (!IsInState(TeamEntityStates.ONTHEWAY))
                return Array.Empty<Vector3>();

            var path = new List<Vector3> { MoveToCoordinates };
            foreach (var leg in GetPlannedRoutes())
                path.Add(new Vector3(leg.X, 0, leg.Y));
            return path.ToArray();
        }
        set => _syncedMovePath = value ?? Array.Empty<Vector3>();
    }

    /// <summary>The patrol circuit while patrolling, otherwise empty. Synchronized like NetMovePath.</summary>
    [Export]
    public Vector3[] NetPatrolPath
    {
        get
        {
            if (!ReadsOwnState)
                return _syncedPatrolPath;
            return IsInState(TeamEntityStates.PATROL) ? _patrolCheckpoints.ToArray() : Array.Empty<Vector3>();
        }
        set => _syncedPatrolPath = value ?? Array.Empty<Vector3>();
    }

    // Network client: the engine loop we play for this unit, from its synced state.
    private SoundHandle? _clientLoop;
    private StringName _clientLoopId;

    /// <summary>
    /// Network client only: plays <paramref name="id"/> as a loop that follows the unit (null for
    /// silence). Call every frame with whatever the unit's synced state calls for - the server
    /// doesn't send loops, since it would also have to say when they stop.
    /// </summary>
    protected void UpdateClientLoop(StringName id)
    {
        var audio = Main3d.Current?.Audio;
        if (audio == null)
            return;

        if (id == _clientLoopId)
        {
            if (_clientLoop.HasValue)
                audio.MoveTo(_clientLoop.Value, GlobalPosition);
            return;
        }

        StopClientLoop();
        _clientLoopId = id;
        if (id != null)
            _clientLoop = audio.Play3D(id, GlobalPosition, true);
    }

    private void StopClientLoop()
    {
        if (_clientLoop.HasValue)
            Main3d.Current?.Audio?.Stop(_clientLoop.Value);
        _clientLoop = null;
        _clientLoopId = null;
    }

    public override void AddCommands(HashSet<CommandMode> into)
    {
        into.Add(CommandMode.Move);
        into.Add(CommandMode.Patrol);
    }

    public override void _ExitTree()
    {
        // A despawned vehicle (or the level going away) must not leave its engine running.
        StopClientLoop();
    }

    /// <summary>
    /// Draws the unit's route and patrol circuit on the debug overlay. Call every frame, before the
    /// IsSimulated early-out: it works from the synced paths, so network clients get it too.
    /// </summary>
    protected void ReportDebugRoutes()
    {
        var debug = GameDebug.Current;
        if (debug == null || !debug.IsEnabled)
            return;

        var move = NetMovePath;
        if (move.Length > 0)
        {
            var path = new Vector3[move.Length + 1];
            path[0] = GlobalPosition;
            move.CopyTo(path, 1);
            debug.RegisterPath(path, false);
        }

        var patrol = NetPatrolPath;
        if (patrol.Length > 1)
        {
            // The circuit is flat; draw it on the ground.
            var map = Main3d.Current?.Map;
            var path = new Vector3[patrol.Length];
            for (int i = 0; i < patrol.Length; i++)
                path[i] = patrol[i] with { Y = map?.GetTerrainHeight(new Vector2(patrol[i].X, patrol[i].Z)) ?? 0f };
            debug.RegisterPatrolPath(path);
        }
    }

    /// <summary>Outcome of a single StepTowards call. Callers treat the two failures differently.</summary>
    protected enum StepResult
    {
        /// <summary>Position was updated.</summary>
        Moved,

        /// <summary>No terrain underneath the unit. Nothing moved, but the caller carries on.</summary>
        NoGround,

        /// <summary>Standing on the target already. Caller bails out entirely.</summary>
        Degenerate
    }

    /// <summary>
    /// Shared ground steering for one frame: heads towards <paramref name="targetFlat"/>, bent round
    /// trees, closed cells and other units (ContextSteering), eases off on arrival, applies the
    /// terrain speed penalty and writes the position back down onto the terrain.
    /// The arrival test, state transitions, sound and rotation stay with the caller; they differ per unit.
    /// </summary>
    protected StepResult StepTowards(
        Vector3 targetFlat,
        double delta,
        float moveSpeed,
        out Vector3 steer,
        out Vector3 groundNormal)
    {
        steer = Vector3.Zero;
        groundNormal = Vector3.Up;

        if (!RaycastToTerrain(out var gnd, out var n))
            return StepResult.NoGround;

        groundNormal = n.Normalized();

        var globalPositionFlat = new Vector3(GlobalPosition.X, 0, GlobalPosition.Z);

        // Desired direction to our assigned slot/target
        var toTarget = (targetFlat - globalPositionFlat);
        float dist = toTarget.Length();
        var desired = dist > 0.0001f ? (toTarget / dist) : Vector3.Zero;

        if (desired == Vector3.Zero)
            return StepResult.Degenerate;

        // Bent round what stands in the way: trees, closed cells, other units (ContextSteering).
        var query = new SteeringQuery(globalPositionFlat, targetFlat, Steering, Domain, this, moveSpeed);
        steer = _steering.Choose(query, desired, (float)delta, out float danger);

        // Arrival: slow down near target to avoid jitter/pile-ups
        float speedFactor = 1.0f;
        if (dist < ARRIVE_SLOW_RADIUS)
        {
            speedFactor = Mathf.Clamp(dist / ARRIVE_SLOW_RADIUS, MIN_SPEED_FACTOR, 1.0f);
        }
        // Squeezing past something close: ease off, and all but stop where every way is blocked
        // (a press of men coming the other way) - wait for a gap rather than push through.
        danger = Mathf.Clamp(danger, 0f, 1f);
        speedFactor *= 1f - 0.9f * danger * danger;

        var move = GlobalPosition + steer * (float)delta * (moveSpeed * speedFactor * TerrainSpeedFactor());
        move = ClampMoveToPassable(GlobalPosition, move);
        move.Y = gnd.Y;
        GlobalPosition = move;

        return StepResult.Moved;
    }

    private readonly ContextSteering _steering = new();
    /// <summary>Made once: a string turned into a StringName is garbage every frame.</summary>
    private static readonly StringName AirUnit = EntityGroup.AIR_UNIT;

    /// <summary>How this unit type steers round obstacles (ContextSteering): body, look-ahead, what it minds.</summary>
    protected virtual SteeringProfile Steering => SteeringProfile.Infantry;

    public override float SteeringRadius => Steering.BodyRadius;

    /// <summary>The direction the unit last moved in (flat, unit length), zero before it has.</summary>
    protected Vector3 SteeringHeading => _steering.Heading;

    /// <summary>Which passability layer this unit is bound by.</summary>
    protected virtual MovementDomain Domain => MovementDomain.Ground;

    /// <summary>
    /// Grid analogue of MoveAndSlide: refuses a step that would land the unit in a cell closed to
    /// its domain, sliding along the blocked face rather than stopping dead.
    /// Nothing else enforces this - entities write GlobalPosition directly and no physics
    /// resolution runs - so this is the only thing keeping units out of towers and bunkers.
    /// </summary>
    private Vector3 ClampMoveToPassable(Vector3 from, Vector3 to)
    {
        var pathField = Main3d.Current?.Map?.PathField;
        if (pathField == null)
            return to;                       // menus, or a client whose grid was never built

        var domain = Domain;

        if (pathField.IsPassable(pathField.WorldToCell(new Vector2(to.X, to.Z)), domain))
            return to;

        // Already standing in a blocked cell - a structure went up on top of us. Let the unit
        // move freely so it can walk out; trapping it inside is worse than the brief overlap.
        if (!pathField.IsPassable(pathField.WorldToCell(new Vector2(from.X, from.Z)), domain))
            return to;

        // Slide along whichever axis stays clear.
        var slideX = new Vector3(to.X, to.Y, from.Z);
        if (pathField.IsPassable(pathField.WorldToCell(new Vector2(slideX.X, slideX.Z)), domain))
            return slideX;

        var slideZ = new Vector3(from.X, to.Y, to.Z);
        if (pathField.IsPassable(pathField.WorldToCell(new Vector2(slideZ.X, slideZ.Z)), domain))
            return slideZ;

        return from;                         // inside corner - hold position
    }

    /// <summary>
    /// Terrain speed multiplier at the unit's current position, 1.0 on open ground.
    /// Air units are exempt - a Heli at flight level ignores what is underneath it.
    /// </summary>
    protected virtual float TerrainSpeedFactor()
    {
        if (IsInGroup(AirUnit))
            return 1f;

        var pathField = Main3d.Current?.Map?.PathField;
        return pathField?.GetMoveFactorWorld(new Vector2(GlobalPosition.X, GlobalPosition.Z)) ?? 1f;
    }

    public virtual void PortTo(Vector2 coords)
    {
        if (_teamMembership == TeamMembership.NEUTRAL)
            return;
            
        if (RaycastToTerrain(out var gnd, out _))
            GlobalPosition = new Vector3(coords.X, gnd.Y, coords.Y);
    }

    public virtual void MoveTo(Vector2 coords)
    {
        MoveAlong(new[] { coords });
    }

    /// <summary>
    /// Walks the unit through <paramref name="waypoints"/> in order and stops at the last one.
    /// Same idea as patrol, but traversed once instead of looping.
    /// This is a direct player order, so anything still queued is discarded first.
    /// Legs after the first ride on the existing state queue: arriving at one ONTHEWAY target
    /// dequeues the next, which TransitionToNextState already unpacks into _moveToCoords.
    /// </summary>
    public virtual void MoveAlong(IReadOnlyList<Vector2> waypoints)
    {
        if (_teamMembership == TeamMembership.NEUTRAL)
            return;
        if (waypoints == null || waypoints.Count == 0)
            return;

        ClearPendingStates();

        for (int i = 1; i < waypoints.Count; i++)
            EnqueueState(TeamEntityStates.ONTHEWAY, waypoints[i]);

        SetNewState(TeamEntityStates.ONTHEWAY);
        _moveToCoords = waypoints[0];
        RotateTowards(new Vector3(waypoints[0].X, 0, waypoints[0].Y));
    }

    /// <summary>
    /// Sends the unit round <paramref name="points"/>, over and over, until another order. A direct
    /// player order: anything still queued is discarded. No points, no order - it carries on.
    /// </summary>
    public virtual void Patrol(IReadOnlyList<Vector2> points)
    {
        if (_teamMembership == TeamMembership.NEUTRAL || points == null || points.Count == 0)
            return;

        ClearPendingStates();
        SetPatrolRoute(points);
        SetNewState(TeamEntityStates.PATROL);
    }

    protected void SetPatrolRoute(IReadOnlyList<Vector2> points)
    {
        _patrolCheckpointsIndex = 0;
        _patrolCheckpoints.Clear();
        foreach (var point in points)
            _patrolCheckpoints.Add(new Vector3(point.X, 0, point.Y));
    }

    /// <summary>
    /// How near a checkpoint a vehicle turns to the next: loose, so several on the same circuit
    /// don't jam over the exact spot.
    /// </summary>
    protected const float VEHICLE_CHECKPOINT_REACH = 4f;

    /// <summary>
    /// The checkpoint to head for now, past any within <paramref name="reach"/> already. False when
    /// all of them are (a lone checkpoint reached, or several bunched together): nowhere to go.
    /// </summary>
    protected bool TryGetPatrolTarget(float reach, out Vector3 target)
    {
        var here = new Vector3(GlobalPosition.X, 0, GlobalPosition.Z);
        for (int i = 0; i < _patrolCheckpoints.Count; i++)
        {
            target = _patrolCheckpoints[_patrolCheckpointsIndex];
            if ((target - here).Length() > reach)
                return true;
            _patrolCheckpointsIndex = (_patrolCheckpointsIndex + 1) % _patrolCheckpoints.Count;
        }

        target = here;
        return false;
    }

    /// <summary>A patrol never ends by itself, so getting out ends it rather than waiting behind it.</summary>
    public override void OrderExit(Vector2 whereTo)
    {
        if (IsInState(TeamEntityStates.PATROL))
        {
            ClearPendingStates();
            SetNewState(TeamEntityStates.IDLE);
        }
        else if (IsPending(TeamEntityStates.PATROL))
            // A heli still climbing to its patrol.
            ClearPendingStates();

        base.OrderExit(whereTo);
    }
}
