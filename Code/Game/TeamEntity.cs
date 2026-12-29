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
        set
        {
            var old = _enityState;
            _enityState = (TeamEntityStates)value;
            // Killed or wrecked on the server: nothing to command here any more.
            if (_enityState == TeamEntityStates.TERMINATED)
                IsSelected = false;
            if (old != TeamEntityStates.TERMINATED && _enityState == TeamEntityStates.TERMINATED)
                OnTerminated();
        }
    }

    /// <summary>Team, synchronized like NetState - a vehicle changes hands when it is boarded.</summary>
    [Export]
    public int NetTeam
    {
        get => (int)_teamMembership;
        set
        {
            if (value == (int)_teamMembership)
                return;
            _teamMembership = (TeamMembership)value;
            // A villager recruited (VillagerRecruitment) gets his team's uniform.
            if (IsNodeReady())
                ApplyTeamColor();
        }
    }

    /// <summary>
    /// Whether this peer runs the entity's behaviour. Offline that's us (the offline peer is the
    /// server); in a network game only the game server does, clients render what it syncs.
    /// </summary>
    protected bool IsSimulated => Multiplayer.IsServer();

    /// <summary>Tints the model in its team's colour. Called from _Ready and again when SetMembership or the server (NetTeam) changes the team.</summary>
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
        if (IsNodeReady())
            ApplyTeamColor();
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

    /// <summary>Whether <paramref name="state"/> is among the orders waiting.</summary>
    protected bool IsPending(TeamEntityStates state)
    {
        foreach (var pending in _entityStateQueue)
            if (pending.Item1 == state)
                return true;
        return false;
    }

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

    private int _netAboard;

    /// <summary>
    /// How many men are aboard, on any peer: they are counted on the simulating one only, so the
    /// vehicles' ServerSynchronizer sends it to the clients.
    /// </summary>
    [Export]
    public int NetAboard
    {
        get => IsSimulated ? _passengers.Count : _netAboard;
        set => _netAboard = value;
    }

    /// <summary>How many it has room for.</summary>
    public int Seats => _maxPassengersCapacity;

    /// <summary>Seats taken: the passengers, and in a heli the crates it carries too.</summary>
    protected virtual int OccupiedSeats => _passengers.Count;

    public bool BoardPassenger(TeamEntity entity)
    {
        if (IsInState(TeamEntityStates.TERMINATED))
            return false;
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

    /// <summary>
    /// Off the ground (a heli): too high for grenades and shells, and riflemen shoot at it only when
    /// there is nobody else. Known only where it is simulated (server / offline).
    /// </summary>
    public virtual bool IsFlying => false;

    /// <summary>Where a rifleman aims at it, and checks his line of sight to: about its middle.</summary>
    public virtual Vector3 RifleAimPoint => GlobalPosition + Vector3.Up * 1.2f;

    /// <summary>
    /// Whether this unit is fighting <paramref name="enemy"/> and has it in the very line of sight it fires
    /// along. Spotting counts that as seen whatever the view cones say, so nobody is shot at from
    /// out of the fog of war. Simulating peer only.
    /// </summary>
    public virtual bool IsEngaging(TeamEntity enemy) => false;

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
        if (!IsInBoardReach(target, carrier))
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

    /// <summary>
    /// Close enough to get in: measured flat, so a slope between them doesn't shorten the reach;
    /// the height only keeps him out of a heli in the air.
    /// </summary>
    protected bool IsInBoardReach(TeamEntity target, IPassengers carrier)
    {
        var to = target.GlobalPosition - GlobalPosition;
        return new Vector2(to.X, to.Z).Length() <= carrier.BoardReach && Mathf.Abs(to.Y) <= carrier.BoardReach;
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
        var old = _enityState;
        _enityState = newState;
        if (old != TeamEntityStates.TERMINATED && newState == TeamEntityStates.TERMINATED)
            OnTerminated();
    }

    /// <summary>
    /// Never picks a target by itself - a dummy on the Campain Demo's target range. Orders still
    /// work; it just doesn't shoot back. Checked where each shooter looks for enemies.
    /// </summary>
    public bool HoldFire { get; set; }

    /// <summary>Whether it blows up and burns when wrecked: vehicles and structures, not soldiers.</summary>
    protected virtual bool BurnsWhenWrecked => this is not Soldier;

    /// <summary>Pause between the hit and the wreck going up, so it reads as its own blast.</summary>
    private const double WRECK_BLAST_DELAY = 0.3;
    private ulong _enteredFrame;

    public override void _EnterTree()
    {
        _enteredFrame = Engine.GetProcessFrames();
    }

    /// <summary>
    /// Just killed or wrecked, on every peer. On a client it can come from the spawn data, before the
    /// node is in the tree.
    /// </summary>
    protected virtual void OnTerminated() => ShowWreck();

    /// <summary>
    /// Just wrecked, seen on this peer (server/offline from SetNewState, a client from the synced
    /// NetState): a vehicle or structure blows up a moment after the hit and is left burning
    /// (<see cref="WreckFire"/>). Nothing on the headless server.
    /// </summary>
    private void ShowWreck()
    {
        if (!BurnsWhenWrecked || !IsInsideTree() || GameUtils.IsHeadless)
            return;

        // Spawned on a client already wrecked: the synced state comes while the node is still entering
        // the tree, when it can't take children yet. Once it is in, later this frame.
        if (!IsNodeReady())
        {
            CallDeferred(MethodName.ShowWreck);
            return;
        }

        WreckFire.Start(this, BlastSize * 0.6f);
        // Wrecked out of our sight: the fire is hidden with it until someone finds it.
        if (IsFogged)
            FogParts();

        // Already a wreck when it reached us (spawned to a late peer): it burns, the blast is long over.
        if (Engine.GetProcessFrames() - _enteredFrame < 30)
            return;
        GetTree().CreateTimer(WRECK_BLAST_DELAY).Timeout += () =>
        {
            if (!GodotObject.IsInstanceValid(this) || !IsInsideTree())
                return;
            float radius = Mathf.Max(BlastSize * 3f, 5f);
            var center = GlobalPosition + Vector3.Up * BlastSize * 0.5f;
            ExplosionEffect.Spawn(Main3d.Current.Projectiles, center, radius);
            CameraShake.Add(center, radius);
        };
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

        // A node kept for it rather than a space query: units ask every frame, and a query leaves
        // its parameters, exclude list and result dictionary behind for the garbage collector.
        // It never hits its parent, this entity.
        if (_groundRay == null)
        {
            _groundRay = new RayCast3D
            {
                Name = "GroundRay",
                Enabled = false,   // cast by hand below
                TopLevel = true,
                CollisionMask = 1,
                TargetPosition = Vector3.Down * VIEWDISTANCE * 1.5f,
            };
            foreach (var own in _ownTerrainColliders)
                _groundRay.AddExceptionRid(own);
            AddChild(_groundRay);
        }

        _groundRay.GlobalPosition = GlobalPosition + Vector3.Up * VIEWDISTANCE / 2;
        _groundRay.ForceRaycastUpdate();
        if (!_groundRay.IsColliding())
        {
            hitPos = default;
            hitNormal = default;
            return false;
        }

        hitPos = _groundRay.GetCollisionPoint();
        hitNormal = _groundRay.GetCollisionNormal();
        return true;
    }

    private RayCast3D _groundRay;

    private string _nameText;
    /// <summary>Its Name, which stays the same once it is in the level: asking the node makes a new string every time.</summary>
    public string NameText => _nameText ??= Name;

    private bool _bodyBoxLooked;
    private CollisionShape3D _bodyBox;
    private Vector3 _bodyBoxHalf;

    /// <summary>Whether its body (the box collider; its origin without one) reaches within <paramref name="radius"/> of <paramref name="point"/>.</summary>
    public bool IsBodyWithin(Vector3 point, float radius)
    {
        // The largest body reaches some 10 m from its origin.
        const float FURTHEST = 10f;
        float far = radius + FURTHEST;
        float d2 = GlobalPosition.DistanceSquaredTo(point);
        if (d2 > far * far)
            return false;
        if (d2 <= radius * radius)
            return true;

        if (!_bodyBoxLooked)
        {
            _bodyBoxLooked = true;
            foreach (var child in GetChildren())
                if (child is CollisionShape3D { Shape: BoxShape3D box } shape)
                {
                    _bodyBox = shape;
                    _bodyBoxHalf = box.Size / 2f;
                    break;
                }
        }
        if (_bodyBox == null)
            return false;
        var frame = _bodyBox.GlobalTransform;
        var nearest = frame * (frame.AffineInverse() * point).Clamp(-_bodyBoxHalf, _bodyBoxHalf);
        return nearest.DistanceSquaredTo(point) <= radius * radius;
    }

    /// <summary>Team of whoever hit this last - the killer's, once it is dead (Spotting credits kills with it).</summary>
    public TeamMembership? LastHitBy { get; protected set; }

    // Hits never add up: there are no hit points. Each hit is judged alone by its punch - the
    // projectile's Damage, an explosive's falling off with distance (ProjectileManager.Explode):
    // rifle and tower 10 < turret 20 < grenade 100, tank shell 140, artillery shell 200 at the middle.

    /// <summary>The punch one hit needs to kill or wreck this. Any hit kills a soldier.</summary>
    protected virtual int BreakAt => 1;

    /// <summary>
    /// The punch of a bullet that goes through without wrecking it and kills one of those inside
    /// (the turret through a tower). Never by default. A blast never pierces: one too far
    /// to wreck the thing leaves those inside alone.
    /// </summary>
    protected virtual int PierceAt => int.MaxValue;

    /// <summary>Punch it takes to wreck vehicles and structures: an explosive close by, never a bullet.</summary>
    public const int HEAVY_BREAK = 60;
    /// <summary>Punch a turret bullet has, and so what it takes to pierce a tower or stop a heli's engine.</summary>
    public const int PIERCE = 20;

    /// <summary>
    /// Rough half-size of the body: a blast is measured from its surface, not its middle, so a
    /// grenade on a tank's deck counts as close.
    /// </summary>
    public virtual float BlastSize => 0.5f;

    /// <summary>How wide others steer round it, from its middle (UnitSteeringSource).</summary>
    public virtual float SteeringRadius => 0.5f;

    /// <summary>
    /// Whether a bullet of this punch that hits <paramref name="part"/> (the collider the ray met)
    /// flies on through it without a verdict, to whatever is behind - a heli's hull, so the round
    /// finds the crew or the engine inside (ProjectileManager). Never by default.
    /// </summary>
    public virtual bool LetsThrough(int punch, Node part) => false;

    /// <summary>
    /// A bullet landed on <paramref name="part"/> (the collision shape it hit; walk up for its
    /// collider), a part of this one with a meaning of its own (a heli's engine, a soldier's
    /// helmet). Return true when that settles the hit; false judges it as usual.
    /// </summary>
    protected virtual bool HitPart(Node part, int punch, TeamEntity shooter) => false;

    /// <param name="blast">An explosion's punch rather than a bullet's: it can wreck, never pierce.</param>
    /// <param name="part">The collision shape a bullet hit, if known (see <see cref="HitPart"/>).</param>
    public void TakeHit(int pDamage, TeamEntity pShooter, Vector3 hitPos, bool blast = false, Node part = null)
    {
        if (IsInState(TeamEntityStates.TERMINATED) || IsQueuedForDeletion())
            return;
        if (pShooter != null && GodotObject.IsInstanceValid(pShooter))
            LastHitBy = pShooter.Team;
        HitTaken(pDamage, pShooter, hitPos);

        if (!blast && part != null && HitPart(part, pDamage, pShooter))
            return;

        if (pDamage >= BreakAt)
            Break(pShooter);
        else if (!blast && pDamage >= PierceAt)
            KillPassenger(pShooter);
    }

    /// <summary>Kills it outright, whatever it is - a passenger hit inside his carrier.</summary>
    public void Kill(TeamEntity shooter)
    {
        if (IsInState(TeamEntityStates.TERMINATED) || IsQueuedForDeletion())
            return;
        if (shooter != null && GodotObject.IsInstanceValid(shooter))
            LastHitBy = shooter.Team;
        Break(shooter);
    }

    /// <summary>Sounds and such on any hit, deadly or not. The outcome is TakeHit's.</summary>
    protected virtual void HitTaken(int pDamage, TeamEntity pShooter, Vector3 hitPos)
    {
    }

    /// <summary>
    /// A hit hard enough: by default the thing is wrecked - it stays where it is, dead (TERMINATED)
    /// and neutral, nobody can use it again. Who was hidden inside dies with it; who stood out in
    /// the open at it (a gun's crew) steps off, and the blast deals with him on its own.
    /// </summary>
    protected virtual void Break(TeamEntity shooter)
    {
        bool hides = this is not IPassengers carrier || carrier.HidesPassengers;
        var inside = new List<TeamEntity>(_passengers);
        _passengers.Clear();
        foreach (var p in inside)
        {
            if (!GodotObject.IsInstanceValid(p))
                continue;
            if (hides)
                p.Kill(shooter);
            else
            {
                p.SetNewState(TeamEntityStates.IDLE);
                p.SetVisible(true);
            }
        }

        _teamMembership = TeamMembership.NEUTRAL;
        ClearPendingStates();
        SetNewState(TeamEntityStates.TERMINATED);
        IsSelected = false;
    }

    /// <summary>One of those inside, picked at random, is killed; with nobody left it is up for grabs.</summary>
    protected void KillPassenger(TeamEntity shooter)
    {
        _passengers.RemoveAll(p => !GodotObject.IsInstanceValid(p) || p.IsInState(TeamEntityStates.TERMINATED));
        if (_passengers.Count == 0)
            return;

        var victim = _passengers[Random.Shared.Next(_passengers.Count)];
        _passengers.Remove(victim);
        if (_passengers.Count == 0)
            _teamMembership = TeamMembership.NEUTRAL;
        victim.Kill(shooter);
    }

    public bool IsMemberOf(TeamMembership memberOf)
    {
        return _teamMembership == memberOf;
    }

    public TeamMembership Team => _teamMembership;

    /// <summary>Who is aboard. Server / offline only, like everything about passengers.</summary>
    public IReadOnlyList<TeamEntity> Passengers => _passengers;

    /// <summary>
    /// Offline only: the local player's team doesn't see it (Spotting), so it isn't drawn and can't be
    /// clicked. In a network battle such a unit isn't on the player's machine at all.
    /// </summary>
    public bool IsFogged { get; private set; }

    /// <summary>What its parts' render layers were before the fog took them off.</summary>
    private readonly Dictionary<VisualInstance3D, uint> _foggedLayers = new();

    /// <summary>
    /// Hides or shows the model without touching Visible, which the game reads as "inside something":
    /// its parts go off every render layer, so neither they nor their shadows are drawn.
    /// </summary>
    public void SetFogged(bool fogged)
    {
        if (fogged == IsFogged)
            return;
        IsFogged = fogged;
        if (fogged)
        {
            FogParts();
            return;
        }
        foreach (var (part, layers) in _foggedLayers)
            if (GodotObject.IsInstanceValid(part))
                part.Layers = layers;
        _foggedLayers.Clear();
    }

    private void FogParts()
    {
        foreach (var node in FindChildren("*", nameof(VisualInstance3D), true, false))
        {
            if (node is not VisualInstance3D part || _foggedLayers.ContainsKey(part))
                continue;
            _foggedLayers[part] = part.Layers;
            part.Layers = 0;
        }
    }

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

    /// <summary>
    /// Whether one hit of this punch does anything to it: wrecks it, or goes through and kills one of
    /// those inside. A shooter doesn't waste fire on what it can't hurt (Soldier: a rifle against a
    /// tank or an empty vehicle). Server / offline only, like the passengers.
    /// </summary>
    public bool CanBeHurtBy(int punch) => punch >= BreakAt || (punch >= PierceAt && _passengers.Count > 0);

    /// <summary>
    /// Adds the orders this unit can take right now, for the command palette (CommandPalette):
    /// it shows only those every selected unit has.
    /// </summary>
    public virtual void AddCommands(HashSet<CommandMode> into)
    {
    }
}