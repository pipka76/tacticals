using System.Collections.Generic;
using Godot;
using tacticals.Code.Maps;

namespace tacticals.Code.Game;

/// <summary>
/// A trench dug out of a crate (<see cref="CrateContent.TRENCH"/>, a few per crate). It is sunk into
/// the ground: the root stands at ground level, the model hangs below it, and the ground's look is
/// cut away over the opening (<see cref="GroundHoles"/>) - the terrain mesh and its collider stay as
/// they are. Digging is slow; the pit gets deeper with the progress.
///
/// Once dug, up to three soldiers of one team get in, each at his own post along the parapet. Like
/// the tower it is a fixed post: they look and shoot only forward (where the placement arrow
/// pointed, the sandbag side), each picking his own target. They stand in the open, chest and
/// helmet over the rim, so they are hit one by one. A blast outside spares them (<see cref="IBlastShelter"/>),
/// one in the trench is judged as in the open - it kills them. A shell close enough (tank, artillery;
/// never a grenade) caves it in: they are buried with it, and it is a mound (TrenchBurried) from then on.
/// </summary>
public partial class Trench : TeamEntity, IBuildable, IPassengers, ILookout, IBlastShelter, IGarrison
{
    public const string SCENE_PATH = "res://Scenes/Structures/Trench.tscn";
    private const string BURIED_SCENE_PATH = "res://Scenes/Structures/TrenchBurried.tscn";

    /// <summary>
    /// The punch that caves it in: over a grenade's 100, so only a shell does - a tank's within about
    /// 1.5 m of its edge, an artillery shell's within about 4.5 m.
    /// </summary>
    private const int COLLAPSE_AT = 110;
    /// <summary>A blast this far past the opening's edge (or above the rim) still went off in the trench.</summary>
    private const float INSIDE_MARGIN = 0.4f;
    /// <summary>
    /// How high over the rim a blast still counts as in the trench. The ground's collider covers the
    /// opening, so a grenade thrown in goes off on it, at ground level.
    /// </summary>
    private const float INSIDE_ABOVE = 0.8f;

    /// <summary>Slow work: one soldier digs it out in 100 s (Soldier BUILD_RATE is 1/20 per second).</summary>
    private const float BUILD_SPEED = 0.2f;
    /// <summary>From the rim to the floor of the finished trench.</summary>
    private const float DEPTH = 1.2f;
    /// <summary>How deep the pit is right at the start, of the full depth.</summary>
    private const float START_DEPTH = 0.08f;
    /// <summary>
    /// Half the opening cut into the ground, along the trench and across it: a touch inside the
    /// walls (2.5 x 1), so the ground overlaps the rim instead of leaving a seam.
    /// </summary>
    private static readonly Vector2 HOLE_HALF = new(2.45f, 0.95f);
    /// <summary>How far above the rim the ground is still cut, for a trench dug into a slope.</summary>
    private const float HOLE_ABOVE = 1.5f;

    private const int CAPACITY = 3;
    /// <summary>Where the men stand along the trench (its X), clear of the ladder at the -X end.</summary>
    private static readonly float[] POSTS_X = { -1.4f, 0.1f, 1.6f };
    /// <summary>Up against the front wall (forward is -Z).</summary>
    private const float POST_Z = -0.55f;
    /// <summary>Their feet below the rim: chest and helmet show over it, and their eyes clear the sandbags.</summary>
    private const float FEET = -1.0f;
    /// <summary>A soldier's eye above his feet, as Soldier's own.</summary>
    private const float EYE_HEIGHT = 1.4f;
    /// <summary>How far off straight ahead they see and shoot, either side.</summary>
    private const float HALF_ARC = 70f;
    private const float AWARE_CHECK_INTERVAL = 0.2f;
    /// <summary>Same as a soldier on foot.</summary>
    private const float ATTACK_INTERVAL = 3.0f;
    private const float FIRST_SHOT_DELAY = 1.5f;
    private const int RIFLE_DAMAGE = 10;

    /// <summary>One place along the parapet and the man standing there.</summary>
    private class Post
    {
        public float X;
        public TeamEntity Man;
        public TeamEntity Target;
        public double AwareT;
        public double AttackT;
    }

    private readonly Post[] _posts = new Post[CAPACITY];
    private Node3D _model;
    private float _buildProgress;
    /// <summary>Stage last applied: the colliders only change when the trench is done.</summary>
    private bool? _shownComplete;
    private bool _opened;
    private bool _holeCut;
    private float _footRadius = 3f;

    public Trench()
    {
        _maxPassengersCapacity = CAPACITY;
        for (int i = 0; i < CAPACITY; i++)
            _posts[i] = new Post { X = POSTS_X[i] };
    }

    public float BuildProgress
    {
        get => _buildProgress;
        set
        {
            _buildProgress = Mathf.Clamp(value, 0f, 1f);
            UpdateStage();
        }
    }

    public bool IsComplete => _buildProgress >= 1f;

    public bool IsBlueprint { get; set; }

    public void AddProgress(float amount)
    {
        BuildProgress = _buildProgress + amount * BUILD_SPEED;
    }

    public override void AddCommands(HashSet<CommandMode> into)
    {
        into.Add(CommandMode.Exit);
    }

    /// <summary>From its edge rather than its middle, and past the cells it blocks - nobody can stand closer.</summary>
    float IPassengers.BoardReach => (BuildSite.FindFrom(this)?.WorkReach ?? _footRadius) + 1f;

    /// <summary>They stand in it out in the open, hit one by one.</summary>
    bool IPassengers.HidesPassengers => false;

    public override void _Ready()
    {
        _model = GetNodeOrNull<Node3D>("TrenchCol");
        _shownComplete = null;
        UpdateStage();

        if (IsBlueprint)
        {
            // The plan lies under the ground: drawn through it, or nobody would see it.
            CallDeferred(MethodName.SeeThroughGround);
            SetProcess(false);
            return;
        }

        // No body of its own: the model's colliders (walls, parapet) stop bullets and sight lines,
        // the pick box lets a click find it.
        CollisionLayer = 0;
        CollisionMask = 0;
        AddToGroup(EntityGroup.GARRISONS);
        CutHole();
        // Moved after all (set down by code after entering the tree): the hole follows.
        SetNotifyTransform(true);
    }

    public override void _Notification(int what)
    {
        if (what == NotificationTransformChanged && _holeCut)
            CutHole();
    }

    public override void _ExitTree()
    {
        if (_holeCut)
            GroundHoles.Remove(this);
        _holeCut = false;
    }

    /// <summary>From the first spade on, the ground over the opening is gone.</summary>
    private void CutHole()
    {
        _holeCut = true;
        GroundHoles.Set(this, new GroundHoles.Hole
        {
            Center = GlobalPosition,
            Yaw = GlobalRotation.Y,
            HalfSize = HOLE_HALF,
            Below = DEPTH + 1f,
            Above = HOLE_ABOVE
        });
    }

    /// <summary>The build site has just put its see-through material on the blueprint's meshes.</summary>
    private void SeeThroughGround()
    {
        foreach (var node in FindChildren("*", nameof(MeshInstance3D), true, false))
            if (((MeshInstance3D)node).MaterialOverride is BaseMaterial3D material)
                material.NoDepthTest = true;
    }

    public override void _Process(double delta)
    {
        // Network client: wrecked on the server, so it caves in here too.
        if (!IsSimulated && IsInState(TeamEntityStates.TERMINATED) && !_cavedIn)
            ShowCaveIn();

        if (!IsComplete || IsInState(TeamEntityStates.TERMINATED))
            return;

        if (!_opened)
            OpenForGarrison();

        // Network client: the server runs the garrison, ShowCrew keeps us up to date.
        if (!IsSimulated)
        {
            ReportDebug();
            return;
        }

        DropFallen();

        // It never moves, so the only thing it is ever ordered to do is let people out.
        var next = GetNextState();
        if (next.Item1 == TeamEntityStates.EXITING && next.Item2 is Vector2 whereTo)
            Unload(whereTo);

        foreach (var post in _posts)
            if (post.Man != null)
                HandleCombat(post, delta);

        ReportDebug();
    }

    public IReadOnlyList<TeamEntity> Crew => System.Array.ConvertAll(_posts, post => post.Man);

    public void ShowCrew(IReadOnlyList<TeamEntity> crew)
    {
        _passengers.Clear();
        for (int i = 0; i < _posts.Length; i++)
        {
            _posts[i].Man = i < crew.Count ? crew[i] : null;
            if (_posts[i].Man != null)
                _passengers.Add(_posts[i].Man);
        }
    }

    /// <summary>
    /// The pit deepens with the progress, its rim always at ground level; the colliders (walls,
    /// parapet, pick box) are on only once it is dug, so a half-dug trench gives no cover.
    /// </summary>
    private void UpdateStage()
    {
        // BuildProgress can be assigned before the trench enters the tree.
        if (_model == null)
            return;

        float depth = Mathf.Lerp(START_DEPTH, 1f, _buildProgress);
        _model.Scale = new Vector3(1f, depth, 1f);
        _model.Position = new Vector3(0f, -DEPTH * depth, 0f);

        if (IsBlueprint || _shownComplete == IsComplete)
            return;
        _shownComplete = IsComplete;

        foreach (var node in _model.FindChildren("*", nameof(CollisionShape3D), true, false))
            ((CollisionShape3D)node).SetDeferred(CollisionShape3D.PropertyName.Disabled, !IsComplete);
        foreach (var node in GetNode("PickBody").FindChildren("*", nameof(CollisionShape3D), true, false))
            ((CollisionShape3D)node).SetDeferred(CollisionShape3D.PropertyName.Disabled, !IsComplete);

        // The parapet goes on when the digging is done.
        foreach (var node in _model.FindChildren("*", nameof(MeshInstance3D), true, false))
        {
            var mesh = (MeshInstance3D)node;
            for (int i = 0; i < mesh.GetSurfaceOverrideMaterialCount(); i++)
                if (mesh.Mesh.SurfaceGetMaterial(i)?.ResourceName == SANDBAG_MATERIAL)
                    mesh.SetSurfaceOverrideMaterial(i, IsComplete ? null : Hidden);
        }
    }

    /// <summary>The model's material for the sandbags of the parapet.</summary>
    private const string SANDBAG_MATERIAL = "SandBag";

    /// <summary>Draws nothing: what is not there yet.</summary>
    private static readonly StandardMaterial3D Hidden = new()
    {
        Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        AlbedoColor = new Color(0f, 0f, 0f, 0f),
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded
    };

    /// <summary>First frame dug out: a trench going in cannot be selected, so the ring only comes now.</summary>
    private void OpenForGarrison()
    {
        _opened = true;
        if (_model != null)
        {
            var radius = GameUtils.FlatRadius(_model, this);
            if (radius > 0f) _footRadius = radius;
        }
        _selectorObject = GameUtils.CreateSelectionRing(this, _footRadius);
    }

    /// <summary>Only a dug trench, and only soldiers. The team check is the base one: empty takes anyone.</summary>
    bool IPassengers.BoardPassenger(TeamEntity entity)
    {
        if (IsBlueprint || !IsComplete)
            return false;
        if (entity is not Soldier || entity.IsInState(TeamEntityStates.TERMINATED))
            return false;

        Post free = null;
        foreach (var post in _posts)
            if (post.Man == null) { free = post; break; }
        if (free == null || !BoardPassenger(entity))
            return false;

        free.Man = entity;
        free.Target = null;
        free.AwareT = 0.0;
        StandAt(free, Vector3.Forward);
        return true;
    }

    /// <summary>Stands the man at his post, feet down in the trench, turned to <paramref name="facing"/> (placed frame).</summary>
    private void StandAt(Post post, Vector3 facing)
    {
        post.Man.GlobalPosition = GlobalTransform * new Vector3(post.X, FEET, POST_Z);

        // Same convention as the units: yaw 0 faces -Z.
        var world = GlobalBasis.Orthonormalized() * facing;
        post.Man.GlobalRotation = new Vector3(0f, Mathf.Atan2(-world.X, -world.Z), 0f);
    }

    private Vector3 EyeOf(Post post) => GlobalTransform * new Vector3(post.X, FEET + EYE_HEIGHT, POST_Z);

    /// <summary>Straight ahead of the trench, flat.</summary>
    private Vector3 Front
    {
        get
        {
            var front = -GlobalBasis.Z;
            front.Y = 0f;
            return front.Normalized();
        }
    }

    /// <summary>A man killed in it, or gone some other way, frees his post; with nobody left it is up for grabs.</summary>
    private void DropFallen()
    {
        foreach (var post in _posts)
        {
            var man = post.Man;
            if (man == null)
                continue;
            if (GodotObject.IsInstanceValid(man) && !man.IsInState(TeamEntityStates.TERMINATED) && _passengers.Contains(man))
                continue;

            _passengers.Remove(man);
            post.Man = null;
            post.Target = null;
        }

        if (_passengers.Count == 0)
            _teamMembership = TeamMembership.NEUTRAL;
    }

    /// <summary>Puts everyone back on open ground on the <paramref name="whereTo"/> side of the trench.</summary>
    private void Unload(Vector2 whereTo)
    {
        var site = BuildSite.FindFrom(this);
        var center = new Vector2(GlobalPosition.X, GlobalPosition.Z);
        var toward = whereTo - center;
        if (toward.LengthSquared() < 0.0001f)
            toward = Vector2.Right;

        foreach (var post in _posts)
        {
            post.Man = null;
            post.Target = null;
        }

        foreach (var p in ExitPassengers())
        {
            var from = new Vector2(p.GlobalPosition.X, p.GlobalPosition.Z) + toward.Normalized() * 3f;
            var spot = site?.WorkSpotFor(from) ?? from;
            var height = Main3d.Current?.Map?.GetTerrainHeight(spot) ?? GlobalPosition.Y;
            p.GlobalPosition = new Vector3(spot.X, height, spot.Y);
            p.SetVisible(true);
        }
    }

    private void HandleCombat(Post post, double delta)
    {
        post.AwareT -= delta;
        if (post.AwareT <= 0.0)
        {
            post.AwareT = AWARE_CHECK_INTERVAL;
            // A heli overhead only keeps him busy while there is nobody else.
            bool valid = IsValidTarget(post, post.Target);
            if (!valid || post.Target.IsFlying)
            {
                var found = FindVisibleEnemy(post);
                if (found != null && found != post.Target)
                    post.AttackT = FIRST_SHOT_DELAY;
                post.Target = found;
            }
        }

        if (post.Target == null)
        {
            StandAt(post, Vector3.Forward);
            return;
        }

        // Turned to his target, within the arc he looks over.
        var toTarget = GlobalBasis.Orthonormalized().Inverse() * (post.Target.GlobalPosition - EyeOf(post));
        toTarget.Y = 0f;
        if (toTarget.LengthSquared() > 0.0001f)
            StandAt(post, toTarget.Normalized());

        post.AttackT -= delta;
        if (post.AttackT > 0.0)
            return;
        post.AttackT = ATTACK_INTERVAL;

        if (!IsValidTarget(post, post.Target))
        {
            post.Target = null;
            return;
        }

        Spotting.Current?.ShowTarget(_teamMembership, post.Target);
        FireOnTarget(post.Man, EyeOf(post), post.Target.RifleAimPoint);
    }

    private bool IsValidTarget(Post post, TeamEntity target)
    {
        if (target == null || !GodotObject.IsInstanceValid(target) || target.IsInState(TeamEntityStates.TERMINATED))
            return false;
        if (target == this || IsOccupant(target) || !target.IsHostileTo(_teamMembership))
            return false;
        // As on foot: never at what a rifle can't hurt.
        if (!target.CanBeHurtBy(RIFLE_DAMAGE))
            return false;

        // He sees further than he shoots.
        return post.Man != null && EyeOf(post).DistanceTo(target.RifleAimPoint) <= Soldier.RIFLE_RANGE && SeesFrom(post, target);
    }

    /// <summary>Nearest enemy this man can see over the parapet, one in the air only when there is no other.</summary>
    private TeamEntity FindVisibleEnemy(Post post)
    {
        if (HoldFire)
            return null;
        return Sight.FindNearest(this, EyeOf(post), Soldier.RIFLE_RANGE, e => !e.IsFlying && IsValidTarget(post, e))
            ?? Sight.FindNearest(this, EyeOf(post), Soldier.RIFLE_RANGE, e => e.IsFlying && IsValidTarget(post, e));
    }

    private bool IsOccupant(TeamEntity unit)
    {
        foreach (var post in _posts)
            if (post.Man == unit)
                return true;
        return false;
    }

    /// <summary>The men in it are looked past: they don't block each other's view or shots.</summary>
    private Godot.Collections.Array<Rid> CrewRids()
    {
        var rids = new Godot.Collections.Array<Rid>();
        foreach (var post in _posts)
            if (post.Man != null && GodotObject.IsInstanceValid(post.Man))
                rids.Add(post.Man.GetRid());
        return rids;
    }

    private bool InArc(Vector3 eye, Vector3 point)
    {
        var to = point - eye;
        to.Y = 0f;
        if (to.LengthSquared() < 0.0001f)
            return false;
        return Front.Dot(to.Normalized()) >= Mathf.Cos(Mathf.DegToRad(HALF_ARC));
    }

    /// <summary>In range, in the arc ahead and in sight from this man's eye, the parapet left in.</summary>
    private bool SeesFrom(Post post, TeamEntity target)
    {
        if (post.Man == null)
            return false;

        var eye = EyeOf(post);
        var aim = target.RifleAimPoint;
        if (eye.DistanceTo(aim) > Soldier.SIGHT_RANGE || !InArc(eye, aim))
            return false;

        return Sight.HasLineOfSight(this, eye, target, aim, CrewRids());
    }

    public bool IsWatching => IsComplete && !IsInState(TeamEntityStates.TERMINATED) && Watchers.GetEnumerator().MoveNext();

    public IEnumerable<TeamEntity> Watchers
    {
        get
        {
            foreach (var post in _posts)
                if (post.Man != null && GodotObject.IsInstanceValid(post.Man) && !post.Man.IsInState(TeamEntityStates.TERMINATED))
                    yield return post.Man;
        }
    }

    /// <summary>What any of the men makes out over the parapet.</summary>
    public bool Sees(TeamEntity target)
    {
        if (target == this || IsOccupant(target))
            return false;

        foreach (var post in _posts)
            if (SeesFrom(post, target))
                return true;
        return false;
    }

    /// <summary>A spot on the ground, looked at by any of the men: in range, in the arc ahead, no environment in the way.</summary>
    public void AddSightCones(List<SightCone> into)
    {
        foreach (var post in _posts)
            if (post.Man != null)
                into.Add(new SightCone(EyeOf(post), Front, HALF_ARC * 2f, Soldier.SIGHT_RANGE));
    }

    public bool SeesPoint(Vector3 point)
    {
        var crew = CrewRids();
        foreach (var post in _posts)
        {
            if (post.Man == null)
                continue;
            var eye = EyeOf(post);
            if (eye.DistanceTo(point) <= Soldier.SIGHT_RANGE && InArc(eye, point) && Sight.CanSeePoint(this, eye, point, crew))
                return true;
        }
        return false;
    }

    /// <summary>Fired by the man from his eye over the parapet: same aim, same rifle as on foot.</summary>
    private void FireOnTarget(TeamEntity shooter, Vector3 muzzle, Vector3 target)
    {
        var dir = Projectile.Scatter(target - muzzle, Soldier.SHOT_SPREAD);

        Main3d.Current.Audio.Play3D("handgun_shot", muzzle);
        Spotting.Current?.OnShot(shooter, Soldier.SHOT_HEARD_RANGE);
        Main3d.Current.Projectiles.Spawn(new Projectile()
        {
            Shooter = shooter,
            Pos = muzzle,
            Vel = dir * Soldier.BULLET_SPEED,
            Mask = 0b1111,
            ShooterRid = shooter.GetRid(),
            Life = 1,
            Damage = RIFLE_DAMAGE
        });
    }

    /// <summary>Each man's view over the parapet.</summary>
    private void ReportDebug()
    {
        if (GameDebug.Current == null || !GameDebug.Current.IsEnabled)
            return;

        var space = GetWorld3D().DirectSpaceState;
        var crew = CrewRids();
        foreach (var post in _posts)
            if (post.Man != null)
                GameDebug.Current.RegisterSight(space, EyeOf(post), Front, HALF_ARC * 2f, Soldier.SIGHT_RANGE, crew);
    }

    /// <summary>Hits on it, deadly or not: no sound yet. What a hit does is BreakAt.</summary>
    protected override void HitTaken(int pDamage, TeamEntity pShooter, Vector3 hitPos)
    {
    }

    /// <summary>Only a dug trench caves in; one still being dug is left alone, as a tower going up is.</summary>
    protected override int BreakAt => IsComplete ? COLLAPSE_AT : int.MaxValue;

    /// <summary>Bullets go into the earth: they never reach the men through it.</summary>
    protected override int PierceAt => int.MaxValue;

    /// <summary>From its middle to about its long walls: the blast is measured from there.</summary>
    public override float BlastSize => 1.5f;

    /// <summary>Earth: it caves in, it does not blow up and burn.</summary>
    protected override bool BurnsWhenWrecked => false;

    /// <summary>The model's material for the trench's earth walls and floor.</summary>
    private const string DIRT_MATERIAL = "Dirt";

    private static void DrawBothSides(Node root)
    {
        foreach (var node in root.FindChildren("*", nameof(MeshInstance3D), true, false))
        {
            var mesh = (MeshInstance3D)node;
            for (int i = 0; i < mesh.GetSurfaceOverrideMaterialCount(); i++)
                mesh.SetSurfaceOverrideMaterial(i, BothSides(mesh.Mesh.SurfaceGetMaterial(i)));
        }
    }

    /// <summary>A copy of <paramref name="material"/> drawn from both sides; anything else as it is.</summary>
    private static Material BothSides(Material material)
    {
        if (material is not BaseMaterial3D standard)
            return material;
        var copy = (BaseMaterial3D)standard.Duplicate();
        copy.CullMode = BaseMaterial3D.CullModeEnum.Disabled;
        return copy;
    }

    /// <summary>Whether a blast at <paramref name="center"/> went off in the trench rather than outside it.</summary>
    private bool IsInside(Vector3 center)
    {
        var local = GlobalTransform.AffineInverse() * center;
        return Mathf.Abs(local.X) <= HOLE_HALF.X + INSIDE_MARGIN
            && Mathf.Abs(local.Z) <= HOLE_HALF.Y + INSIDE_MARGIN
            && local.Y >= -DEPTH - INSIDE_MARGIN && local.Y <= INSIDE_ABOVE;
    }

    /// <summary>A blast outside does not reach the men in it; one in it is judged as in the open.</summary>
    public void AddSheltered(Vector3 center, HashSet<TeamEntity> into)
    {
        if (!IsComplete || IsInState(TeamEntityStates.TERMINATED) || IsInside(center))
            return;
        foreach (var man in Watchers)
            into.Add(man);
    }

    /// <summary>
    /// Caved in by a shell: everyone in it is buried, and the trench is a mound of earth from then
    /// on - TERMINATED and neutral like any wreck, nobody can get in again.
    /// </summary>
    protected override void Break(TeamEntity shooter)
    {
        foreach (var man in new List<TeamEntity>(Watchers))
            man.Kill(shooter);
        foreach (var post in _posts)
        {
            post.Man = null;
            post.Target = null;
        }
        _passengers.Clear();

        ShowCaveIn();

        _teamMembership = TeamMembership.NEUTRAL;
        ClearPendingStates();
        SetNewState(TeamEntityStates.TERMINATED);
        IsSelected = false;
    }

    private bool _cavedIn;

    /// <summary>The look and the colliders of a trench caved in, on every peer.</summary>
    private void ShowCaveIn()
    {
        _cavedIn = true;
        var transform = _model?.Transform ?? Transform3D.Identity;
        foreach (var node in GetNode("PickBody").FindChildren("*", nameof(CollisionShape3D), true, false))
            ((CollisionShape3D)node).SetDeferred(CollisionShape3D.PropertyName.Disabled, true);

        // Of the trench only its earth walls stay, lining the opening down to the fill - the rounded
        // heap of the cave-in leaves gaps at the corners otherwise. Its colliders go: the heap has its own.
        if (_model != null)
        {
            foreach (var node in _model.FindChildren("*", nameof(CollisionShape3D), true, false))
                ((CollisionShape3D)node).SetDeferred(CollisionShape3D.PropertyName.Disabled, true);
            foreach (var node in _model.FindChildren("*", nameof(MeshInstance3D), true, false))
            {
                var mesh = (MeshInstance3D)node;
                for (int i = 0; i < mesh.GetSurfaceOverrideMaterialCount(); i++)
                {
                    var material = mesh.Mesh.SurfaceGetMaterial(i);
                    mesh.SetSurfaceOverrideMaterial(i, material?.ResourceName == DIRT_MATERIAL ? BothSides(material) : Hidden);
                }
            }
        }

        // Same frame as the trench's model, in the same hole: the earth fills it up to about the
        // ground, debris sticking out. Drawn from both sides: one looks past the fill at the back of
        // its far edge.
        var buried = GD.Load<PackedScene>(BURIED_SCENE_PATH)?.Instantiate<Node3D>();
        if (buried != null)
        {
            buried.Name = "TrenchBurried";
            buried.Transform = new Transform3D(transform.Basis.Orthonormalized(), new Vector3(0f, -DEPTH, 0f));
            AddChild(buried);
            DrawBothSides(buried);
        }
    }
}
