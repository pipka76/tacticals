using System.Collections.Generic;
using Godot;

namespace tacticals.Code.Game;

public partial class Heli : MovableTeamEntity, IPassengers
{
    private const float MOVE_SPEED = 10f;
    private const float FLIGHT_LEVEL = 100f;
    private const float CLIMB_SPEED = 15f;
    private float _aboveGround;
    private AnimationPlayer _animPlayer;  
    private SoundHandle? _sfxSound;

    /// <summary>One of ours is manned (an empty one goes neutral), so there is someone to get out.</summary>
    public override void AddCommands(HashSet<CommandMode> into)
    {
        base.AddCommands(into);
        into.Add(CommandMode.Exit);
        into.Add(CommandMode.Land);
        into.Add(CommandMode.Deploy);
    }

    /// <summary>Just the pilot: everyone else jumps on Deploy.</summary>
    public override int CrewSize => 1;

    /// <summary>How far from the Deploy point the jumpers land, at most.</summary>
    private const float DROP_SPREAD = 5f;

    /// <summary>
    /// Flies over <paramref name="at"/> (taking off first if it is down), drops everyone but the
    /// pilot there by parachute and hovers on. A direct order: the queue is dropped.
    /// </summary>
    public override void OrderDeploy(Vector2 at)
    {
        if (IsMemberOf(TeamMembership.NEUTRAL))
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

    public Heli()
    {
        _maxPassengersCapacity = 4;
        _aboveGround = 0;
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
        // Take-off and engine-off are one-shots the server sends; the loops are ours to keep.
        if (!IsSimulated)
        {
            StringName loop = null;
            if (IsInState(TeamEntityStates.ONTHEWAY))
                loop = "heli_flight";
            else if (IsInState(TeamEntityStates.HOVER) || IsInState(TeamEntityStates.LANDING))
                loop = "heli_hover";
            UpdateClientLoop(loop);
            return;
        }

        HandleAnimation();
        
        if (RaycastToTerrain(out var gnd, out _))
            GlobalPosition = new Vector3(GlobalPosition.X, gnd.Y + _aboveGround, GlobalPosition.Z);

        if (IsInState(TeamEntityStates.ONTHEWAY))
        {
            UpdatePassengersPosition(GlobalPosition);
            HandleOnTheWay(delta);
            return;
        }

        if (IsInState(TeamEntityStates.LANDING))
        {
            UpdatePassengersPosition(GlobalPosition);
            HandleLanding(delta);
            return;
        }

        if (IsInState(TeamEntityStates.EXITING))
        {
            UpdatePassengersPosition(GlobalPosition);
            HandleExiting(delta);
            return;
        }

        if (IsInState(TeamEntityStates.TAKEOFF))
        {
            UpdatePassengersPosition(GlobalPosition);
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
            UpdatePassengersPosition(GlobalPosition);
            HandleDeploying();
            return;
        }
        
        HandleIdle();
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
            if (RaycastToTerrain(out var gnd, out _))
            {
                var direction = (MoveToCoordinates - globalPositionFlat).Normalized();
                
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

            return;
        }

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
                p.GlobalPosition = p.GlobalPosition + exitDir * 5f;
                p.SetVisible(true);
            }
        }

        TransitionToNextState();
    }

    /// <summary>Everyone but the pilot jumps; each comes down on his own spot around the Deploy point.</summary>
    private void HandleDeploying()
    {
        var jumpers = ExitPassengersButCrew();
        float turn = GD.Randf() * Mathf.Tau;
        for (int i = 0; i < jumpers.Count; i++)
        {
            float angle = turn + i * Mathf.Tau / jumpers.Count;
            float reach = jumpers.Count == 1 ? 0f : DROP_SPREAD * (0.6f + 0.4f * GD.Randf());
            var landAt = _moveToCoords + new Vector2(Mathf.Cos(angle), Mathf.Sin(angle)) * reach;
            // Out of the door one after another, a little below and beside the cabin.
            var from = GlobalPosition + new Vector3(Mathf.Cos(angle), -2f, Mathf.Sin(angle)) * 1.5f;

            if (jumpers[i] is Soldier soldier)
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
        if (waypoints == null || waypoints.Count == 0)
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