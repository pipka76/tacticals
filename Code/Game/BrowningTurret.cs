using System.Collections.Generic;
using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// A heavy machine gun on a stand, put up on site out of a crate like <see cref="SmallTower"/>.
/// Nothing here drives the build - whoever is doing the work feeds progress in through
/// <see cref="AddProgress"/> - the turret only owns how far along it is and which parts that shows.
///
/// The stand is the half-built piece and stays put; at <see cref="FINISHED_AT"/> the gun is
/// mounted on it, bullets and all. The gun sits under its own pivot and traverses on the stand.
///
/// Once complete, one soldier of any team can man it while it stands empty; the turret then
/// belongs to his team until he is off it or dead. Unlike in the tower he stays in view, standing
/// behind the gun at its gunner spot, with nothing around him but the gun shield.
///
/// Manned, it fights on its own. The gunner only spots what is within <see cref="SPOT_HALF_ARC"/>
/// of where the gun points, but the gun goes all the way round, at <see cref="TURN_SPEED"/>, to
/// follow what it has spotted. Lined up, it fires a burst of <see cref="BURST_ROUNDS"/> that
/// always runs out: a target that drops mid-burst is swapped for the next one in view and the gun
/// swings onto it still firing - or keeps hosing where it points if there is none. Then it cools
/// down for <see cref="COOLDOWN"/> seconds. Ammo is unlimited.
///
/// The stand and gun are too thin to click reliably, so the scene carries a PickBody: a cylinder
/// over the whole turret on the click-only Picking layer, which nothing but the player's mouse
/// rays look at.
/// </summary>
public partial class BrowningTurret : TeamEntity, IBuildable, IPassengers, ILookout, IGarrison
{
    public const string SCENE_PATH = "res://Scenes/Structures/BrowningTurret.tscn";

    /// <summary>Progress at which the gun goes onto the stand. 0.8 == 80%, same as the tower.</summary>
    public const float FINISHED_AT = 0.8f;

    private const int CAPACITY = 1;

    /// <summary>How far it engages anything, on the ground or in the air, measured from the muzzle.</summary>
    private const float RANGE = 120f;
    /// <summary>How far the gunner makes out enemies himself. Beyond it, out to RANGE, his team has to be spotting the target.</summary>
    private const float SIGHT_RANGE = 110f;
    /// <summary>
    /// The barrel's elevation limits, in degrees above the stand's level. It never fires near
    /// straight up: a heli overhead has to be some way off (at flight level, about 23 m out across
    /// the ground) before the gun can take it.
    /// </summary>
    private const float MIN_PITCH = -15f;
    private const float MAX_PITCH = 60f;
    /// <summary>Where on a heli it aims: the middle of the cabin, above its skids.</summary>
    private const float HELI_AIM_HEIGHT = 1.9f;
    /// <summary>How far either side of the barrel the gunner spots new targets, in degrees.</summary>
    private const float SPOT_HALF_ARC = 15f;
    /// <summary>With nothing to aim at he searches the ground so far either side of where the turret was placed to face, in degrees.</summary>
    private const float SWEEP_HALF_ARC = 60f;
    /// <summary>How fast, in degrees per second: slowly, looking carefully.</summary>
    private const float SWEEP_SPEED = 8f;
    /// <summary>Seconds he looks at either end before he turns back.</summary>
    private const float SWEEP_HOLD = 2f;
    /// <summary>Seconds he keeps looking where the last target or spotted enemy was before he goes back to searching.</summary>
    private const float SWEEP_RESUME = 5f;
    private const float AWARE_CHECK_INTERVAL = 0.2f;
    /// <summary>Traverse speed in degrees per second. A target behind it takes two seconds to face.</summary>
    private const float TURN_SPEED = 90f;
    /// <summary>How close to the target the barrel has to point, in degrees, before a burst opens.</summary>
    private const float FIRE_ALIGN = 5f;
    private const int BURST_ROUNDS = 15;
    /// <summary>Seconds between rounds: 15 go in about two seconds. No faster than the belt feed animation.</summary>
    private const float ROUND_INTERVAL = 0.15f;
    /// <summary>Seconds after a burst before the next one may open.</summary>
    private const float COOLDOWN = 10f;
    /// <summary>
    /// Half the angle of the cone its rounds fall in: tighter than a rifle's, since it stands on a mount. At
    /// 100 m that is 1.4 m round the target, so most bursts hit a man in the open.
    /// </summary>
    private const float SHOT_SPREAD = 0.8f;
    private const int DAMAGE = 20;
    /// <summary>How far away its fire is heard, which gives the gunner away (Spotting.OnShot).</summary>
    private const float HEARD_RANGE = 150f;
    /// <summary>Same as everyone's: aim this far above a unit's feet.</summary>
    private const float AIM_HEIGHT = 1.2f;
    /// <summary>The middle of a standing man's body. Aimed any higher, half the rounds go over him.</summary>
    private const float BODY_HEIGHT = 0.75f;
    /// <summary>Placeholder until the gun has a sound of its own - see the library entry.</summary>
    private const string SHOT_SOUND = "mg_shot";
    private const string FEED_ANIMATION = "Shooting";
    private const string EJECT_ANIMATION = "BulletEmptyAction";

    /// <summary>Pivot over the stand's axis carrying the gun and its ammo belt - what will turn to aim.</summary>
    private Node3D _gun;
    /// <summary>Where the gunner stands, under the gun's pivot so he goes round with it.</summary>
    private Node3D _gunnerSpot;
    private Node3D _muzzle;
    /// <summary>Pulls the belt in, one round per shot.</summary>
    private AnimationPlayer _feed;
    /// <summary>Throws the spent case out, one per shot.</summary>
    private AnimationPlayer _ejector;
    /// <summary>The turret's own colliders - sight lines from the muzzle look through them.</summary>
    private readonly Godot.Collections.Array<Rid> _selfRids = new();
    private float _buildProgress;
    /// <summary>Stage last applied, so feeding progress every frame only touches the nodes on a change.</summary>
    private bool? _shownFinished;

    private float _footRadius = 1.5f;
    private bool _opened;

    private TeamEntity _target;
    /// <summary>The target is a man whose body is in the open, so that is where the gun aims; else at what shows over his cover.</summary>
    private bool _aimsAtBody;

    /// <summary>A teammate's spotted enemy the gun swings towards while it has no target of its own.</summary>

    private TeamEntity _alertTarget;
    /// <summary>
    /// Where that enemy is, or was when last spotted: the gun finishes its swing there even if it is
    /// out of sight again by then - a gun heard firing is spotted only for a moment.
    /// </summary>
    private Vector3? _alertSpot;
    /// <summary>The barrel's elevation, radians, nose up positive. The Elevation node shows it.</summary>
    private float _pitch;
    /// <summary>Tilts the barrel, belt and muzzle up and down; under the Gun so it goes round with it.</summary>
    private Node3D _elevation;
    /// <summary>The target's velocity as the gunner reads it, from its last positions - what he leads it by.</summary>
    private TeamEntity _tracked;
    private Vector3 _trackedAt;
    private Vector3 _trackedVelocity;
    private double _awareT;
    /// <summary>Which end of the sweep he is turning to: 1 left, -1 right.</summary>
    private int _sweepSide = 1;
    private double _sweepWait;
    /// <summary>Rounds still to go in the burst being fired; 0 when not firing.</summary>
    private int _roundsLeft;
    private double _roundT;
    private double _cooldownT;

    public BrowningTurret()
    {
        _maxPassengersCapacity = CAPACITY;
    }

    /// <summary>
    /// How far the build has got, 0..1. Assigning it mounts the gun as soon as it crosses
    /// <see cref="FINISHED_AT"/>. Exported so a turret placed by hand in a level can start built.
    /// </summary>
    [Export(PropertyHint.Range, "0,1")]
    public float BuildProgress
    {
        get => _buildProgress;
        set
        {
            _buildProgress = Mathf.Clamp(value, 0f, 1f);
            UpdateStage();
        }
    }

    /// <summary>The gun is showing. The build itself still runs on to 100%.</summary>
    public bool IsFinished => _buildProgress >= FINISHED_AT;

    public bool IsComplete => _buildProgress >= 1f;

    public bool IsBlueprint { get; set; }

    /// <summary>From its edge rather than its middle, and past the cells it blocks - nobody can stand closer.</summary>
    float IPassengers.BoardReach => (BuildSite.FindFrom(this)?.WorkReach ?? _footRadius) + 1f;

    /// <summary>The gunner stands out in the open behind the gun.</summary>
    bool IPassengers.HidesPassengers => false;

    private TeamEntity Gunner => _passengers.Count > 0 ? _passengers[0] : null;

    public override void _Ready()
    {
        _gun = GetNodeOrNull<Node3D>("Gun");
        _gunnerSpot = GetNodeOrNull<Node3D>("Gun/GunnerSpot");
        _elevation = GetNodeOrNull<Node3D>("Gun/Elevation");
        _muzzle = GetNodeOrNull<Node3D>("Gun/Elevation/Muzzle");
        _feed = FindAnimationPlayer("Gun/Elevation/TurretBulletsIn");
        _ejector = FindAnimationPlayer("Gun/Elevation/TurretBulletsOut");

        UpdateStage();

        if (IsBlueprint)
        {
            SetProcess(false);
            return;
        }

        // No body of its own: the model's colliders are what stop bullets and sight lines, and
        // selection finds the turret through them.
        CollisionLayer = 0;
        CollisionMask = 0;
        AddToGroup(EntityGroup.GARRISONS);
    }

    public override void _Process(double delta)
    {
        // Wrecked: it only stands there.
        if (!IsComplete || IsInState(TeamEntityStates.TERMINATED))
            return;

        if (!_opened)
            OpenForGunner();

        // Network client: the server runs the gun, we only show it.
        if (!IsSimulated)
        {
            ShowGun(delta);
            if (Gunner != null)
                ReportDebug();
            return;
        }

        DropFallen();

        // The turret never moves, so the only thing it is ever ordered to do is let people out.
        var next = GetNextState();
        if (next.Item1 == TeamEntityStates.EXITING && next.Item2 is Vector2 whereTo)
            Unload(whereTo);

        _cooldownT -= delta;

        if (Gunner == null)
        {
            CeaseFire();
            return;
        }

        StandAtGun(Gunner);
        ReportDebug();
        HandleGunnery(delta);
    }

    public IReadOnlyList<TeamEntity> Crew => _passengers;

    public void ShowCrew(IReadOnlyList<TeamEntity> crew)
    {
        _passengers.Clear();
        foreach (var man in crew)
            if (man != null)
                _passengers.Add(man);
    }

    /// <summary>Rounds fired since it was built, so a client plays the belt for each (GunPose).</summary>
    private int _roundsFired;
    /// <summary>Client: the pose the server last sent; null until the first.</summary>
    private Vector3? _wantedPose;
    /// <summary>Client: how fast the gun eases onto the pose, which comes in steps (BuildSite's sync interval).</summary>
    private const float POSE_STIFFNESS = 20f;

    public Vector3 GunPose
    {
        get => new(_gun?.Rotation.Y ?? 0f, _pitch, _roundsFired);
        set
        {
            if (_wantedPose is not { } last)
            {
                // First seen: it stands as it is, no swing and no rounds to catch up on.
                PointGun(value.X, value.Y);
                _roundsFired = (int)value.Z;
            }
            else if (value.Z > last.Z)
            {
                _roundsFired = (int)value.Z;
                Replay(_feed, FEED_ANIMATION);
                Replay(_ejector, EJECT_ANIMATION);
            }
            _wantedPose = value;
        }
    }

    private void ShowGun(double delta)
    {
        if (_wantedPose is not { } pose || _gun == null)
            return;
        float weight = 1f - Mathf.Exp(-POSE_STIFFNESS * (float)delta);
        PointGun(Mathf.LerpAngle(_gun.Rotation.Y, pose.X, weight), Mathf.Lerp(_pitch, pose.Y, weight));
    }

    private void PointGun(float yaw, float pitch)
    {
        _pitch = pitch;
        if (_gun != null)
            _gun.Rotation = new Vector3(0f, yaw, 0f);
        if (_elevation != null)
            _elevation.Rotation = new Vector3(pitch, 0f, 0f);
    }

    public void AddProgress(float amount)
    {
        BuildProgress = _buildProgress + amount;
    }

    /// <summary>Only a finished turret, and only soldiers. The team check is the base one: empty takes anyone.</summary>
    bool IPassengers.BoardPassenger(TeamEntity entity)
    {
        if (IsBlueprint || !IsComplete)
            return false;
        if (entity is not Soldier || entity.IsInState(TeamEntityStates.TERMINATED))
            return false;
        if (!BoardPassenger(entity))
            return false;

        StandAtGun(entity);
        return true;
    }

    /// <summary>
    /// Puts the gunner at the gunner spot, facing down the barrel. Every frame while he is on it,
    /// so he keeps behind the gun once it traverses.
    /// </summary>
    private void StandAtGun(TeamEntity gunner)
    {
        var spot = _gunnerSpot ?? _gun ?? this;
        gunner.GlobalPosition = spot.GlobalPosition;

        // Same convention as the units: yaw 0 faces -Z, and so does the barrel.
        var facing = (_gun ?? this).GlobalBasis.Orthonormalized() * Vector3.Forward;
        gunner.GlobalRotation = new Vector3(0f, Mathf.Atan2(-facing.X, -facing.Z), 0f);
    }

    private Vector3 Muzzle => (_muzzle ?? _gun ?? this).GlobalPosition;

    /// <summary>Where the barrel points, flattened.</summary>
    private Vector3 GunForward
    {
        get
        {
            var forward = (_gun ?? this).GlobalBasis * Vector3.Forward;
            forward.Y = 0f;
            return forward.LengthSquared() < 0.0001f ? Vector3.Forward : forward.Normalized();
        }
    }

    /// <summary>The gunner's view: the spotting arc off the barrel, out to SIGHT_RANGE.</summary>
    private void ReportDebug()
    {
        if (GameDebug.Current == null || !GameDebug.Current.IsEnabled)
            return;

        var exclude = new Godot.Collections.Array<Rid>(_selfRids) { Gunner.GetRid() };
        GameDebug.Current.RegisterSight(GetWorld3D().DirectSpaceState, Muzzle, GunForward, SPOT_HALF_ARC * 2f, SIGHT_RANGE, exclude);
    }

    private void HandleGunnery(double delta)
    {
        _awareT -= delta;
        if (_awareT <= 0.0)
        {
            _awareT = AWARE_CHECK_INTERVAL;
            if (!IsValidTarget(_target))
                _target = FindTarget();
            _aimsAtBody = _target is Soldier && InSight(_target, BODY_HEIGHT);
            // Nothing in its own sight: a teammate's spotted enemy in reach still swings the gun
            // round - the gunner can't know it is hidden from him - though he only fires at a target.
            _alertTarget = _target == null && !HoldFire
                ? Spotting.Current?.NearestSpotted(_teamMembership, Muzzle, _ => RANGE + Spotting.AlertMargin)
                : null;
            if (_target != null || HoldFire)
                _alertSpot = null;
        }

        Vector3? lead = null;
        if (_target != null)
        {
            Track(_target, delta);
            lead = LeadPoint(_target);
            TraverseTowards(lead.Value, delta);
            _sweepWait = SWEEP_RESUME;
        }
        else
        {
            bool spotted = _alertTarget != null && GodotObject.IsInstanceValid(_alertTarget);
            if (spotted)
                _alertSpot = _alertTarget.GlobalPosition + Vector3.Up * 1.2f;
            if (_alertSpot is Vector3 spot)
            {
                if (TraverseTowards(spot, delta) && !spotted)
                    _alertSpot = null;
                _sweepWait = SWEEP_RESUME;
            }
            else if (_roundsLeft == 0)
                Sweep(delta);
        }

        // A burst always runs out, target or not - it is only the aim that follows the target.
        if (_roundsLeft > 0)
        {
            _roundT -= delta;
            if (_roundT > 0.0)
                return;
            _roundT += ROUND_INTERVAL;

            FireRound();
            if (--_roundsLeft == 0)
                _cooldownT = COOLDOWN;
            return;
        }

        if (_cooldownT > 0.0 || _target == null || !lead.HasValue)
            return;
        var wanted = (lead.Value - Muzzle).Normalized();
        if (Mathf.RadToDeg(BarrelDirection.AngleTo(wanted)) > FIRE_ALIGN)
            return;

        Spotting.Current?.ShowTarget(_teamMembership, _target);
        _roundsLeft = BURST_ROUNDS;
        _roundT = 0.0;
    }

    /// <summary>Nothing to aim at: the gun goes slowly from one side to the other and back, levelled, the gunner's narrow view with it.</summary>
    private void Sweep(double delta)
    {
        if (_gun == null)
            return;
        _sweepWait -= delta;
        if (_sweepWait > 0.0)
            return;

        float step = Mathf.DegToRad(SWEEP_SPEED) * (float)delta;
        float end = Mathf.DegToRad(SWEEP_HALF_ARC) * _sweepSide;
        float yaw = Mathf.RotateToward(_gun.Rotation.Y, end, step);
        PointGun(yaw, Mathf.MoveToward(_pitch, 0f, step));
        if (Mathf.Abs(Mathf.AngleDifference(yaw, end)) < 0.001f)
        {
            _sweepSide = -_sweepSide;
            _sweepWait = SWEEP_HOLD;
        }
    }

    /// <summary>Nobody at the gun: it stops mid-burst and forgets what it was aiming at. The cooldown runs on.</summary>
    private void CeaseFire()
    {
        _target = null;
        _alertTarget = null;
        _alertSpot = null;
        _roundsLeft = 0;
    }

    /// <summary>
    /// Nearest enemy the gunner knows of: one he sees within the spotting arc off the barrel, or one
    /// his team is spotting right now (Spotting.IsSpotted) - the gun swings round onto it. Either
    /// way within the gun's range and in sight from the muzzle (IsValidTarget).
    /// </summary>
    private TeamEntity FindTarget()
    {
        if (HoldFire)
            return null;
        return Sight.FindNearest(this, Muzzle, RANGE, e =>
            e != this && e != Gunner
            && (InView(e) || (Spotting.Current?.IsSpotted(_teamMembership, e) ?? false))
            && IsValidTarget(e));
    }

    /// <summary>
    /// Still worth shooting at: alive, an enemy, something its rounds can hurt (not a tank, though
    /// its commander in the hatch is a target of his own), in range and in sight from the muzzle. Not tied
    /// to the arc - once spotted, the gun turns to follow.
    /// </summary>
    private bool IsValidTarget(TeamEntity target)
    {
        if (target == null || !GodotObject.IsInstanceValid(target) || target.IsInState(TeamEntityStates.TERMINATED))
            return false;
        if (target.IsMemberOf(TeamMembership.NEUTRAL) || target.IsMemberOf(_teamMembership))
            return false;
        // Already going down: not worth a round.
        if (target is Heli { IsCrashing: true })
            return false;
        if (!target.CanBeHurtBy(DAMAGE))
            return false;

        return WithinElevation(target) && InSight(target);
    }

    /// <summary>
    /// Whether the barrel can be raised (or lowered) far enough to reach where it would aim. Only
    /// for engaging: the gunner still sees, and spots, what is above the gun's reach.
    /// </summary>
    private bool WithinElevation(TeamEntity target)
    {
        var to = target.GlobalPosition + Vector3.Up * AimHeightOf(target) - Muzzle;
        float pitch = Mathf.RadToDeg(Mathf.Atan2(to.Y, new Vector2(to.X, to.Z).Length()));
        return pitch >= MIN_PITCH && pitch <= MAX_PITCH;
    }

    private static float AimHeightOf(TeamEntity target) => target is Heli ? HELI_AIM_HEIGHT : AIM_HEIGHT;

    /// <summary>
    /// In range and in sight from the muzzle, whatever the arc. Someone hidden inside something
    /// (a heli's crew in their seats) is never a target of his own: the gun aims at what he is in.
    /// </summary>
    private bool InSight(TeamEntity target) => InSight(target, AimHeightOf(target));

    private bool InSight(TeamEntity target, float height)
    {
        if (Gunner == null || !target.IsVisibleInTree())
            return false;

        var aim = target.GlobalPosition + Vector3.Up * height;
        var muzzle = Muzzle;
        if (muzzle.DistanceTo(aim) > RANGE)
            return false;

        var exclude = new Godot.Collections.Array<Rid>(_selfRids) { Gunner.GetRid() };
        return Sight.HasLineOfSight(this, muzzle, target, aim, exclude);
    }

    private bool InArc(Vector3 worldPos) => Mathf.Abs(Mathf.RadToDeg(YawOffTo(worldPos))) <= SPOT_HALF_ARC;

    /// <summary>In the gunner's own view, as far as he makes anything out. Line of sight is InSight's to check.</summary>
    private bool InView(TeamEntity target) =>
        InArc(target.GlobalPosition)
        && Muzzle.DistanceTo(target.GlobalPosition + Vector3.Up * AimHeightOf(target)) <= SIGHT_RANGE;

    public bool IsWatching => IsComplete && !IsInState(TeamEntityStates.TERMINATED)
        && Gunner is { } g && GodotObject.IsInstanceValid(g) && !g.IsInState(TeamEntityStates.TERMINATED);

    public IEnumerable<TeamEntity> Watchers { get { if (Gunner != null) yield return Gunner; } }

    /// <summary>What the gunner makes out: the spotting arc off the barrel, out to SIGHT_RANGE.</summary>
    public bool Sees(TeamEntity target) =>
        target != this && target != Gunner && InView(target) && InSight(target);

    /// <summary>A spot on the ground in the arc and in range, with no environment in the way.</summary>
    public void AddSightCones(List<SightCone> into)
    {
        into.Add(new SightCone(Muzzle, GunForward, SPOT_HALF_ARC * 2f, SIGHT_RANGE));
    }

    public bool SeesPoint(Vector3 point)
    {
        if (Gunner == null || !InArc(point) || Muzzle.DistanceTo(point) > SIGHT_RANGE)
            return false;
        var exclude = new Godot.Collections.Array<Rid>(_selfRids) { Gunner.GetRid() };
        return Sight.CanSeePoint(this, Muzzle, point, exclude);
    }

    /// <summary>
    /// Signed turn, in radians, from where the gun points to <paramref name="worldPos"/>, measured
    /// on the stand - so a turret stood on a slope still turns about its own axis.
    /// </summary>
    private float YawOffTo(Vector3 worldPos)
    {
        var local = GlobalTransform.AffineInverse() * worldPos;
        if (new Vector2(local.X, local.Z).LengthSquared() < 0.0001f)
            return 0f;

        // Same convention as the units: yaw 0 faces -Z.
        float wanted = Mathf.Atan2(-local.X, -local.Z);
        return Mathf.Wrap(wanted - (_gun?.Rotation.Y ?? 0f), -Mathf.Pi, Mathf.Pi);
    }

    /// <summary>Turns the gun round and tilts the barrel towards <paramref name="worldPos"/>, both at TURN_SPEED. True once it points there.</summary>
    private bool TraverseTowards(Vector3 worldPos, double delta)
    {
        if (_gun == null)
            return true;

        float step = Mathf.DegToRad(TURN_SPEED) * (float)delta;
        float off = YawOffTo(worldPos);
        _gun.Rotation = new Vector3(0f, _gun.Rotation.Y + Mathf.Clamp(off, -step, step), 0f);

        var to = worldPos - Muzzle;
        float wantedPitch = Mathf.Clamp(Mathf.Atan2(to.Y, new Vector2(to.X, to.Z).Length()),
            Mathf.DegToRad(MIN_PITCH), Mathf.DegToRad(MAX_PITCH));
        float tilt = wantedPitch - _pitch;
        _pitch += Mathf.Clamp(tilt, -step, step);
        if (_elevation != null)
            _elevation.Rotation = new Vector3(_pitch, 0f, 0f);
        return Mathf.Abs(off) <= step && Mathf.Abs(tilt) <= step;
    }

    /// <summary>Where the barrel points: round with the gun, up or down with its elevation.</summary>
    private Vector3 BarrelDirection => GunForward * Mathf.Cos(_pitch) + Vector3.Up * Mathf.Sin(_pitch);

    /// <summary>Reads how <paramref name="target"/> moves, from where it was last frame (smoothed, so a jolt doesn't throw the aim).</summary>
    private void Track(TeamEntity target, double delta)
    {
        var at = target.GlobalPosition;
        if (target != _tracked || delta <= 0.0)
        {
            _tracked = target;
            _trackedVelocity = Vector3.Zero;
        }
        else
        {
            var seen = (at - _trackedAt) / (float)delta;
            _trackedVelocity = _trackedVelocity.Lerp(seen, 0.2f);
        }
        _trackedAt = at;
    }

    /// <summary>
    /// Where to point so a round meets the target: ahead of it by its speed times the round's time
    /// of flight, and that much higher again for the drop on the way (ProjectileManager.GRAVITY).
    /// </summary>
    private Vector3 LeadPoint(TeamEntity target)
    {
        var aim = target.GlobalPosition + Vector3.Up * (_aimsAtBody ? BODY_HEIGHT : AimHeightOf(target));
        var muzzle = Muzzle;
        var meet = aim;
        float t = 0f;
        for (int i = 0; i < 3; i++)
        {
            t = muzzle.DistanceTo(meet) / Soldier.BULLET_SPEED;
            meet = aim + _trackedVelocity * t;
        }
        return meet - ProjectileManager.GRAVITY * (0.5f * t * t);
    }

    /// <summary>
    /// One round down the barrel, wherever it points (it leads the target - TraverseTowards), with
    /// the burst's spread. When the target is gone it keeps going the same way.
    /// </summary>
    private void FireRound()
    {
        var muzzle = Muzzle;
        var dir = Projectile.Scatter(BarrelDirection, SHOT_SPREAD);

        var gunner = Gunner;
        Main3d.Current?.Audio?.Play3D(SHOT_SOUND, muzzle);
        Main3d.Current?.Projectiles?.Spawn(new Projectile()
        {
            Shooter = gunner,
            Pos = muzzle,
            Vel = dir * Soldier.BULLET_SPEED,
            Mask = 0b1111,
            ShooterRid = gunner.GetRid(),
            Life = 1,
            Damage = DAMAGE
        });

        Spotting.Current?.OnShot(gunner, HEARD_RANGE);

        _roundsFired++;
        Replay(_feed, FEED_ANIMATION);
        Replay(_ejector, EJECT_ANIMATION);
    }

    /// <summary>Plays from the start even if the last round's is still running.</summary>
    private static void Replay(AnimationPlayer player, string animation)
    {
        if (player == null || !player.HasAnimation(animation))
            return;

        player.Play(animation);
        player.Seek(0, true);
    }

    private AnimationPlayer FindAnimationPlayer(string path)
    {
        var node = GetNodeOrNull(path);
        var players = node?.FindChildren("*", nameof(AnimationPlayer), true, false);
        return players != null && players.Count > 0 ? (AnimationPlayer)players[0] : null;
    }

    /// <summary>Hits on it, deadly or not: no sound yet. What a hit does is BreakAt / PierceAt.</summary>
    protected override void HitTaken(int pDamage, TeamEntity pShooter, Vector3 hitPos)
    {
    }

    /// <summary>Once built, an explosive close by wrecks it. A site still going up is left alone.</summary>
    protected override int BreakAt => IsComplete ? HEAVY_BREAK : int.MaxValue;

    public override float BlastSize => 1f;


    /// <summary>A gunner killed at the gun leaves it free again, for either side to take.</summary>
    private void DropFallen()
    {
        var gunner = Gunner;
        if (gunner == null || (GodotObject.IsInstanceValid(gunner) && !gunner.IsInState(TeamEntityStates.TERMINATED)))
            return;

        _passengers.Clear();
        _teamMembership = TeamMembership.NEUTRAL;
    }

    /// <summary>Steps the gunner off onto open ground on the <paramref name="whereTo"/> side of the turret.</summary>
    private void Unload(Vector2 whereTo)
    {
        var site = BuildSite.FindFrom(this);
        var center = new Vector2(GlobalPosition.X, GlobalPosition.Z);
        var toward = whereTo - center;
        if (toward.LengthSquared() < 0.0001f)
            toward = Vector2.Right;

        foreach (var p in ExitPassengers())
        {
            var from = center + toward;
            var spot = site?.WorkSpotFor(from) ?? from;

            p.GlobalPosition = new Vector3(spot.X, GlobalPosition.Y, spot.Y);
            p.SetVisible(true);
        }
    }

    /// <summary>First frame at 100%: a half-built turret cannot be selected, so the ring only comes now.</summary>
    private void OpenForGunner()
    {
        _opened = true;

        var radius = GameUtils.FlatRadius(this, this);
        if (radius > 0f) _footRadius = radius;
        _selectorObject = GameUtils.CreateSelectionRing(this, _footRadius);

        foreach (var node in FindChildren("*", nameof(CollisionObject3D), true, false))
            _selfRids.Add(((CollisionObject3D)node).GetRid());
    }

    /// <summary>
    /// The gun is visible and solid only once the build is far enough along. Hiding it does not
    /// stop its collider, so that has to be switched by hand - otherwise a bare stand would
    /// already give the cover of the gun shield.
    /// </summary>
    private void UpdateStage()
    {
        // BuildProgress can be assigned before the turret enters the tree - the build site sets it
        // up right after instancing - so until _Ready has run there is nothing to show yet.
        if (_gun == null)
            return;

        var finished = IsFinished;
        if (_shownFinished == finished)
            return;
        _shownFinished = finished;

        _gun.Visible = finished;
        SetSolid(_gun, finished);
    }

    private static void SetSolid(Node node, bool solid)
    {
        if (node is CollisionShape3D shape)
            shape.Disabled = !solid;

        foreach (var child in node.GetChildren())
            SetSolid(child, solid);
    }
}
