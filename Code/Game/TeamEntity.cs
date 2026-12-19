using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using tacticals.Code.Game;

public partial class TeamEntity : CharacterBody3D
{
    private TeamObjectType objectType;
    protected Node3D _selectorObject;
    protected TeamEntityStates _enityState;
    protected MultiplayerSynchronizer _synchronizer;
    protected List<TeamEntity> _passengers;
    protected int _maxPassengersCapacity;
    private Queue<Tuple<TeamEntityStates, object>> _entityStateQueue;
    protected TeamMembership _teamMembership;
    protected int _damageTaken;
    /// <summary>
    /// Colliders of the entity's own that sit on the terrain layer, for RaycastToTerrain to look
    /// through - otherwise a unit whose model collides there would find itself as the ground.
    /// </summary>
    protected readonly Godot.Collections.Array<Rid> _ownTerrainColliders = new();

    protected TeamEntity()
    {
        _passengers = new List<TeamEntity>();
        _entityStateQueue = new Queue<Tuple<TeamEntityStates, object>>(5);
        _maxPassengersCapacity = 0;
        _damageTaken = 0;
        _teamMembership = TeamMembership.NEUTRAL;
    }

    /// <summary>
    /// Current state, synchronized to clients by the unit's ServerSynchronizer. In a network game
    /// only the server runs the state machine; clients just show it (animation, hiding the dead).
    /// </summary>
    [Export]
    public int NetState
    {
        get => (int)_enityState;
        set => _enityState = (TeamEntityStates)value;
    }

    /// <summary>Team, synchronized like NetState - a vehicle changes hands when it is boarded.</summary>
    [Export]
    public int NetTeam
    {
        get => (int)_teamMembership;
        set => _teamMembership = (TeamMembership)value;
    }

    /// <summary>
    /// Whether this peer runs the entity's behaviour. Offline that's us (the offline peer is the
    /// server); in a network game only the game server does, clients render what it syncs.
    /// </summary>
    protected bool IsSimulated => Multiplayer.IsServer();

    /// <summary>Tints the model in its team's colour. Called from _Ready, so set the team before adding the entity.</summary>
    protected virtual void ApplyTeamColor()
    {
    }

    public void SetMembership(TeamMembership team, bool enemyTeam = false)
    {
        _teamMembership = team;
        if (team != TeamMembership.NEUTRAL)
            Owner = team;
        if (enemyTeam)
            AddToGroup(EntityGroup.ENEMY);
    }
    
    public void EnqueueState(TeamEntityStates state, object arg = null, bool cleanFirst = false)
    {
        if (cleanFirst)
            _entityStateQueue.Clear();
        _entityStateQueue.Enqueue(new Tuple<TeamEntityStates, object>(state, arg));
    }

    public IReadOnlyList<Vector2> GetPlannedRoutes()
    {
        var routes = new List<Vector2>();

        foreach (var state in _entityStateQueue)
        {
            if(state.Item1 != TeamEntityStates.ONTHEWAY)
                continue;

            if (state.Item2 is Vector2 t)
                routes.Add(t);
        }
        
        return routes;
    }

    /// <summary>Exit order for a carrier: by default the passengers get out once what is under way is done.</summary>
    public virtual void OrderExit(Vector2 whereTo)
    {
        EnqueueState(TeamEntityStates.EXITING, whereTo);
    }

    /// <summary>Drops everything still queued, without touching the state the entity is in right now.</summary>
    protected void ClearPendingStates()
    {
        _entityStateQueue.Clear();
    }

    /// <summary>Whether an order is waiting behind the current state.</summary>
    protected bool HasPendingStates => _entityStateQueue.Count > 0;

    protected Tuple<TeamEntityStates, object> GetNextState()
    {
        if (_entityStateQueue.Count == 0)
            return new Tuple<TeamEntityStates, object>(TeamEntityStates.IDLE, null);
            
        return _entityStateQueue.Dequeue();
    }

    public bool IsSelected {
        set
        {
            if(_selectorObject == null)
                return;
            
            _selectorObject.Visible = value;
        }
        get
        {
            if(_selectorObject == null)
                return false;
            
            return _selectorObject.Visible;
        }
    }

    /// <summary>Seats taken: the passengers, and in a heli the crates it carries too.</summary>
    protected virtual int OccupiedSeats => _passengers.Count;

    public bool BoardPassenger(TeamEntity entity)
    {
        if (_maxPassengersCapacity <= OccupiedSeats)
            return false;

        if (_teamMembership != TeamMembership.NEUTRAL && !entity.IsMemberOf(_teamMembership))
            return false;
        _teamMembership = entity.Team;
        Owner = entity.Team;
        entity.SetNewState(TeamEntityStates.BOARDED);
        
        _passengers.Add(entity);
        return true;
    }

    public IReadOnlyList<TeamEntity> ExitPassengers()
    {
        var result = new List<TeamEntity>();
        if (_passengers.Count == 0)
            return result;

        result.AddRange(_passengers.ToArray());

        _passengers.Clear();
        _teamMembership = TeamMembership.NEUTRAL;

        foreach (var e in result)
            e.SetNewState(TeamEntityStates.IDLE);
        
        return result;
    }

    /// <summary>
    /// How many have to stay in for the vehicle to work (the first ones who got in). Deploy lets
    /// out only those beyond them, so the vehicle stays manned and keeps its team.
    /// </summary>
    public virtual int CrewSize => 0;

    /// <summary>Lets out everyone beyond the first <see cref="CrewSize"/> passengers; the vehicle keeps its team.</summary>
    protected IReadOnlyList<TeamEntity> ExitPassengersButCrew()
    {
        var result = new List<TeamEntity>();
        int crew = Math.Max(CrewSize, 0);
        if (_passengers.Count <= crew)
            return result;

        result.AddRange(_passengers.GetRange(crew, _passengers.Count - crew));
        _passengers.RemoveRange(crew, _passengers.Count - crew);

        foreach (var e in result)
            e.SetNewState(TeamEntityStates.IDLE);

        return result;
    }

    /// <summary>
    /// Gets into <paramref name="target"/> if it is within its reach and takes him. Hidden inside,
    /// he brings the crate he was dragging into a heli's hold, if a seat is left; anything else he
    /// gets into, he lets go of it at the door.
    /// </summary>
    public bool TryBoard(TeamEntity target)
    {
        if (target == null || target == this || target is not IPassengers carrier)
            return false;
        if ((GlobalPosition - target.GlobalPosition).Length() > carrier.BoardReach)
            return false;
        if (!carrier.BoardPassenger(this))
            return false;

        if (carrier.HidesPassengers)
        {
            SetVisible(false);

            var dragged = CrateDraggedBy(this);
            if (dragged != null && !(target is Heli heli && heli.LoadCrate(dragged)))
                dragged.ExitPassengers();
        }

        return true;
    }

    private Crate CrateDraggedBy(TeamEntity unit)
    {
        foreach (var node in GetTree().GetNodesInGroup(EntityGroup.GROUND_UNIT))
            if (node is Crate crate && crate.Dragger == unit)
                return crate;
        return null;
    }

    /// <summary>Deploy order: go to <paramref name="at"/> and let out everyone not needed to run the vehicle there.</summary>
    public virtual void OrderDeploy(Vector2 at)
    {
    }

    /// <summary>Land order: an aircraft flies to <paramref name="at"/> and sets down there, everyone staying in.</summary>
    public virtual void OrderLand(Vector2 at)
    {
    }

    public void UpdatePassengersPosition(Vector3 pos)
    {
        foreach (var p in _passengers)
        {
            p.GlobalPosition = pos;
        }
    }

    protected void RotateTowards(Vector3 location)
    {
        // Get current position, ignore Y difference
        Vector3 direction = location - GlobalPosition;
        direction.Y = 0; // Ignore Y axis

        if (direction.LengthSquared() == 0)
            return; // Avoid errors when target is directly above or below

        direction = direction.Normalized();

        // Calculate rotation angle on Y-axis
        float targetAngle = Mathf.Atan2(-direction.X, -direction.Z);

        Rotation = new Vector3(0, targetAngle, 0);
    }
    
    public bool IsInState(TeamEntityStates state)
    {
        return (_enityState == state);
    }

    public void SetNewState(TeamEntityStates newState)
    {
        _enityState = newState;
    }

    public void Command(TeamEntityCommands cmd, bool valid, TeamEntityCommandParameters parameters = null)
    {
        switch (cmd)
        {
            case TeamEntityCommands.MOVETO:
                if (this is not MovableTeamEntity)
                    return;
                if (parameters != null && parameters.Coords != null)
                (this as MovableTeamEntity).MoveTo(parameters.Coords.Value);
                break;
        }
    }

    public virtual TeamObjectType GetTeamObjectType()
    {
        return objectType;
    }
    
    protected Quaternion RotateMatchPlane(Vector3 direction, Vector3 n, float weight)
    {
        var forwardOnPlane = direction - n * direction.Dot(n);
        forwardOnPlane = forwardOnPlane.Normalized();

        // Build an orthonormal basis: X = right, Y = up(normal), Z = -forward
        var right = forwardOnPlane.Cross(n).Normalized();
        var desiredBasis = new Basis(right, n, -forwardOnPlane).Orthonormalized();

        // Smooth rotation (optional). For instant snap, just assign the basis.
        var current = GlobalTransform;
        var target = new Transform3D(desiredBasis, current.Origin);

        // Slerp via quaternions for smoothness:
        var qCurrent = current.Basis.GetRotationQuaternion();
        var qTarget = desiredBasis.GetRotationQuaternion();
        //var t = (float)(1.0 - Math.Exp(-12f * GetProcessDeltaTime()));

        if (weight == 1f)
            return qTarget;
        
        return qCurrent.Slerp(qTarget, weight);
    }
    
    protected bool RaycastToTerrain(out Vector3 hitPos, out Vector3 hitNormal)
    {
        const float VIEWDISTANCE = 200f;

        var from = GlobalPosition + Vector3.Up * VIEWDISTANCE/2;
        var to   = GlobalPosition - Vector3.Up * VIEWDISTANCE;

        var space = GetWorld3D().DirectSpaceState;

        var query = new PhysicsRayQueryParameters3D
        {
            From = from,
            To = to,
            CollisionMask = 1,
            // Optional but recommended if you're raycasting from the entity itself
            Exclude = new Godot.Collections.Array<Rid>(_ownTerrainColliders) { GetRid() }
        };

        var result = space.IntersectRay(query);

        if (result.Count == 0)
        {
            hitPos = default;
            hitNormal = default;
            return false;
        }

        hitPos = (Vector3)result["position"];
        hitNormal = (Vector3)result["normal"];
        return true;
    }

    /// <summary>Team of whoever hit this last - the killer's, once it is dead (Spotting credits kills with it).</summary>
    public TeamMembership? LastHitBy { get; private set; }

    public void TakeHit(int pDamage, TeamEntity pShooter, Vector3 hitPos)
    {
        _damageTaken += pDamage;
        if (pShooter != null && GodotObject.IsInstanceValid(pShooter))
            LastHitBy = pShooter.Team;
        HitTaken(pDamage, pShooter, hitPos);
    }
    
    protected virtual void HitTaken(int pDamage, TeamEntity pShooter, Vector3 hitPos)
    {
    }

    public bool IsMemberOf(TeamMembership memberOf)
    {
        return _teamMembership == memberOf;
    }

    public TeamMembership Team => _teamMembership;

    /// <summary>
    /// Whose it is: the team that deployed it or last got in. An emptied vehicle goes NEUTRAL (anyone
    /// may get in) but stays its last crew's - for the enemy it is still a hostile vehicle, a decoy
    /// it can't tell from a manned one. Null for something nobody ever had. Server / offline only.
    /// </summary>
    public TeamMembership? Owner { get; set; }

    /// <summary>
    /// An enemy of <paramref name="team"/>: manned by another team, or empty and last owned by one.
    /// </summary>
    public bool IsHostileTo(TeamMembership team)
    {
        if (_teamMembership == team)
            return false;
        if (_teamMembership != TeamMembership.NEUTRAL)
            return true;
        return Owner.HasValue && Owner.Value != team && Owner.Value != TeamMembership.NEUTRAL;
    }

    /// <summary>Armour rifle fire can't hurt: only a grenade is worth throwing at it (Soldier).</summary>
    public virtual bool IsArmored => false;

    /// <summary>
    /// Adds the orders this unit can take right now, for the command palette (CommandPalette):
    /// it shows only those every selected unit has.
    /// </summary>
    public virtual void AddCommands(HashSet<CommandMode> into)
    {
    }
}