using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using tacticals.Code.Game;

public partial class MovableTeamEntity : TeamEntity
{
    private const float NEIGHBOR_RADIUS = 2f;      // meters-ish; tune
    protected const float SEPARATION_WEIGHT = 2.0f;     // tune
    protected const float ARRIVE_SLOW_RADIUS = 2.0f;    // start slowing down near slot
    protected const float MIN_SPEED_FACTOR = 0.25f;     // never fully stop while moving
    protected Vector2 _moveToCoords;
    protected List<Vector3> _preparePatrolCheckpoints = new List<Vector3>();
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
            debug.RegisterPatrolPath(patrol);
    }

    protected Vector3 ComputeSeparation(Vector3 myPosFlat, string group)
    {
        // With <= 20 soldiers, a simple O(n) scan is fine.
        Vector3 sep = Vector3.Zero;
        foreach (var node in GetTree().GetNodesInGroup(group))
        {
            if (node is not MovableTeamEntity other || other == this)
                continue;
            // Optional: only separate from units on the move
            if (!other.IsInState(TeamEntityStates.ONTHEWAY))
                continue;

            var oPos = other.GlobalPosition;
            var oFlat = new Vector3(oPos.X, 0, oPos.Z);
            var delta = myPosFlat - oFlat;
            float d2 = delta.LengthSquared();
            if (d2 < 0.000001f)
                continue;
            if (d2 > NEIGHBOR_RADIUS * NEIGHBOR_RADIUS)
                continue;

            // Inverse-square push: stronger when very close, weaker farther away
            sep += delta / d2;
        }

        sep.Y = 0;

        // Clamp before returning. Unbounded, the inverse-square term dwarfs the unit-length
        // navigation direction at close range - two units 0.2 apart produce a push 10x stronger -
        // so in a crowd steering would be entirely separation and navigation would be ignored.
        // That only shows up at chokepoints, which is exactly where navigation has to win.
        return sep.LimitLength(1f);
    }

    /// <summary>Outcome of a single StepTowards call. Callers treat the two failures differently.</summary>
    protected enum StepResult
    {
        /// <summary>Position was updated.</summary>
        Moved,

        /// <summary>No terrain underneath the unit. Nothing moved, but the caller carries on.</summary>
        NoGround,

        /// <summary>Steering collapsed (target reached / separation cancelled out). Caller bails out entirely.</summary>
        Degenerate
    }

    /// <summary>
    /// Shared ground steering for one frame: heads towards <paramref name="targetFlat"/>, blends in
    /// crowd separation, eases off on arrival, applies the terrain speed penalty and writes the
    /// position back down onto the terrain.
    /// The arrival test, state transitions, sound and rotation stay with the caller; they differ per unit.
    /// </summary>
    protected StepResult StepTowards(
        Vector3 targetFlat,
        double delta,
        float moveSpeed,
        out Vector3 steer,
        out Vector3 groundNormal,
        string separationGroup = EntityGroup.GROUND_UNIT)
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

        // Local steering to keep a loose crowd spacing
        var separation = ComputeSeparation(globalPositionFlat, separationGroup);
        steer = desired + separation * SEPARATION_WEIGHT;
        steer.Y = 0;
        if (steer.LengthSquared() < 0.000001f)
            return StepResult.Degenerate;
        steer = steer.Normalized();

        // Arrival: slow down near target to avoid jitter/pile-ups
        float speedFactor = 1.0f;
        if (dist < ARRIVE_SLOW_RADIUS)
        {
            speedFactor = Mathf.Clamp(dist / ARRIVE_SLOW_RADIUS, MIN_SPEED_FACTOR, 1.0f);
        }

        var move = GlobalPosition + steer * (float)delta * (moveSpeed * speedFactor * TerrainSpeedFactor());
        move = ClampMoveToPassable(GlobalPosition, move);
        move.Y = gnd.Y;
        GlobalPosition = move;

        return StepResult.Moved;
    }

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
        if (IsInGroup(EntityGroup.AIR_UNIT))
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

    public virtual void AddPatrolCheckpoint(Vector3 point)
    {
        _preparePatrolCheckpoints.Add(point);
    }

    public virtual void OnBeginPatrol()
    {
        TakePreparedPatrol();
        SetNewState(TeamEntityStates.PATROL);
    }

    /// <summary>The checkpoints collected with AddPatrolCheckpoint become the patrol route.</summary>
    protected void TakePreparedPatrol()
    {
        _patrolCheckpointsIndex = 0;
        _patrolCheckpoints.Clear();
        _patrolCheckpoints.AddRange(_preparePatrolCheckpoints);
        _preparePatrolCheckpoints.Clear();
    }

    protected Vector3? GetPatrolCheckpoint(bool next = false)
    {
        if (_patrolCheckpoints.Count == 0) return null;

        // Advance first, then wrap. Wrapping before the increment let the last checkpoint step
        // the index to Count and index past the end of the list.
        if (next) _patrolCheckpointsIndex++;
        if (_patrolCheckpointsIndex >= _patrolCheckpoints.Count)
            _patrolCheckpointsIndex = 0;

        return _patrolCheckpoints[_patrolCheckpointsIndex];
    }
}