using System.Collections.Generic;
using System.Linq;
using Godot;
using tacticals.Code.Maps;

namespace tacticals.Code.Game;

/// <summary>What an explosive looks like in flight.</summary>
public enum ProjectileModel
{
    Grenade,
    Shell,
    /// <summary>A smoke canister: hurts nobody, opens a cloud where it lands (SmokeScreens).</summary>
    Smoke,
    /// <summary>
    /// A rocket: flies straight while its motor burns (ProjectileManager.ROCKET_BURN), then drops like
    /// anything else. So one that misses goes on, and bursts on whatever it comes down on.
    /// </summary>
    Rocket
}

public struct Projectile
{
    public Vector3 Pos;
    public Vector3 Vel;
    public float Life;
    public int Damage;
    public int DirectDamage;        // > 0: an explosive's punch for the one target it strikes itself (a rocket's shaped charge); Damage is the blast around
    public float BlastRadius;  // > 0: explodes (fuse end or impact) and damages everything in range
    public uint Mask;
    public Rid ShooterRid;     // for exclude
    public Godot.Collections.Array<Rid>? ExtraExclude; // optional: more bodies the shot flies through (the shooter's own colliders)
    public TeamEntity Shooter; // optional: for attribution

    public Node3D? Visual;          // optional: something to see while it flies, moved with it and freed when it ends
    public ProjectileModel Model;   // the model an explosive (BlastRadius > 0) flies as
    public string? ImpactSound;     // optional: sound id (SoundLibrary) played where an explosive goes off

    // Network: the game server numbers each shot and sends it to the players, who fly a cosmetic
    // copy (no hits, no damage) until the server tells them where it ended.
    public int Id;
    public bool Cosmetic;

    public TeamEntity? Target;      // optional: what it was fired at (a rocket: see ProjectileManager.IsRocketOnWay)

    /// <summary>Seconds it has been flying.</summary>
    public float Age;

    /// <summary>Its motor carries it: nothing pulls it down yet.</summary>
    public readonly bool IsPowered => Model == ProjectileModel.Rocket && Age < ProjectileManager.ROCKET_BURN;

    /// <summary>Thrown or fired as a thing one can see, rather than a bullet: an explosive or a smoke canister.</summary>
    public readonly bool HasModel => BlastRadius > 0f || Model == ProjectileModel.Smoke;

    // Debug trail (optional)
    public Vector3[]? Trail;
    public int TrailCount;
    public int TrailHead;

    /// <summary>
    /// Velocity of the given <paramref name="speed"/> that lobs a projectile from <paramref name="from"/> onto
    /// <paramref name="to"/> under <see cref="ProjectileManager.GRAVITY"/>, taking the flatter of the two
    /// arcs. Out of range it falls back to a 45 degree throw, which flies as far as the speed allows.
    /// </summary>
    public static Vector3 Lob(Vector3 from, Vector3 to, float speed)
    {
        float g = -ProjectileManager.GRAVITY.Y;
        var delta = to - from;
        var flat = new Vector3(delta.X, 0, delta.Z);
        float d = flat.Length();
        float h = delta.Y;
        if (d < 0.001f)
            return Vector3.Up * speed;

        float v2 = speed * speed;
        float disc = v2 * v2 - g * (g * d * d + 2f * h * v2);
        float tan = disc >= 0f ? (v2 - Mathf.Sqrt(disc)) / (g * d) : 1f;
        float angle = Mathf.Atan(tan);
        return (flat / d * Mathf.Cos(angle) + Vector3.Up * Mathf.Sin(angle)) * speed;
    }

    /// <summary>
    /// Turns an aim <paramref name="direction"/> into where the shot actually goes: anywhere inside
    /// a cone of <paramref name="halfAngle"/> degrees around it, evenly over its cross-section, so
    /// a miss is as likely high or low as it is wide, and grows with distance.
    /// </summary>
    public static Vector3 Scatter(Vector3 direction, float halfAngle)
    {
        direction = direction.Normalized();
        var side = direction.Cross(Vector3.Up);
        if (side.LengthSquared() < 0.000001f)
            side = direction.Cross(Vector3.Right);   // shooting straight up or down
        side = side.Normalized();
        var up = side.Cross(direction);

        // Square root spreads the hits evenly over the cone's disc rather than bunching them in the middle.
        float off = Mathf.Tan(Mathf.DegToRad(halfAngle) * Mathf.Sqrt(System.Random.Shared.NextSingle()));
        float around = System.Random.Shared.NextSingle() * Mathf.Tau;
        return (direction + (side * Mathf.Cos(around) + up * Mathf.Sin(around)) * off).Normalized();
    }
}

public partial class ProjectileManager : Node3D
{
    public static readonly Vector3 GRAVITY = new Vector3(0, -9.81f, 0);
    /// <summary>
    /// Seconds a rocket's motor burns, on the server and in the players' copies alike. At a rocket's
    /// speed (Soldier.ROCKET_SPEED) it flies straight for 150 m, further than anyone fires one.
    /// </summary>
    public const float ROCKET_BURN = 3f;
    private readonly List<Projectile> _projs = new();

    [Export] public bool DebugDrawProjectiles = false;
    [Export(PropertyHint.Range, "2,256,1")] public int DebugTrailPoints = 32;

    private MeshInstance3D? _debugMeshInstance;
    private ImmediateMesh? _debugMesh;
    private Material? _debugMaterial;

    private int _nextId;

    // In a network battle shots are simulated on the headless game server only. It sends each one
    // to the players (RemoteSpawn) and where it ended (RemoteEnd / RemoteExplode); they draw it.
    private bool IsNetworkServer => Multiplayer.MultiplayerPeer is not OfflineMultiplayerPeer && Multiplayer.IsServer();

    private bool DrawTrails => DebugDrawProjectiles && !IsNetworkServer;

    public void Spawn(Projectile p)
    {
        if (IsNetworkServer)
        {
            p.Id = ++_nextId;
            _projs.Add(p);
            foreach (var (peer, _) in BattleNetwork.Current.ReadyViewers())
                RpcId(peer, nameof(RemoteSpawn), p.Id, p.Pos, p.Vel, p.Life, p.BlastRadius, (int)p.Model);
            return;
        }

        AddLocal(p);
    }

    private void AddLocal(Projectile p)
    {
        if (DrawTrails)
            EnsureTrailInitialized(ref p);
        if (p.HasModel)
            p.Visual = CreateVisual(p.Model, p.Pos, p.Vel);
        _projs.Add(p);
    }

    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    private void RemoteSpawn(int id, Vector3 pos, Vector3 vel, float life, float blastRadius, int model)
    {
        AddLocal(new Projectile
        {
            Id = id,
            Cosmetic = true,
            Pos = pos,
            Vel = vel,
            Life = life,
            BlastRadius = blastRadius,
            Model = (ProjectileModel)model
        });
    }

    /// <summary>A shot (not an explosive) ended on the server: stop its copy where it did.</summary>
    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.UnreliableOrdered)]
    private void RemoteEnd(int id, Vector3 at)
    {
        EndCosmetic(id, at);
    }

    /// <summary>An explosive went off on the server. Reliable: a blast is never lost, even if its flight was.</summary>
    [Rpc(MultiplayerApi.RpcMode.Authority, TransferMode = MultiplayerPeer.TransferModeEnum.Reliable)]
    private void RemoteExplode(int id, Vector3 at, float radius)
    {
        EndCosmetic(id, at);
        SpawnExplosionEffect(at, radius);
    }

    private void EndCosmetic(int id, Vector3 at)
    {
        for (int i = _projs.Count - 1; i >= 0; i--)
        {
            if (!_projs[i].Cosmetic || _projs[i].Id != id) continue;
            var p = _projs[i];
            PushTrailPoint(ref p, at);
            _projs[i] = p;
            RemoveProjectile(i);
            return;
        }
    }

    /// <summary>Server: tells the players where a shot (not an explosive) ended.</summary>
    private void NotifyEnd(in Projectile p, Vector3 at)
    {
        if (!IsNetworkServer || p.BlastRadius > 0f) return;
        foreach (var (peer, _) in BattleNetwork.Current.ReadyViewers())
            RpcId(peer, nameof(RemoteEnd), p.Id, at);
    }

    private const string GRENADE_BODY_SCENE = "res://Assets/Game/GranadeBody-col.glb";
    private const string GRENADE_PIN_SCENE = "res://Assets/Game/GranadePinOff.glb";
    private const string SHELL_SCENE = "res://Assets/Game/Shell-col.glb";
    /// <summary>The shell model stands on its base; this brings its middle onto the projectile's point.</summary>
    private const float SHELL_CENTER = 0.28f;
    /// <summary>How fast a thrown grenade tumbles, radians per second.</summary>
    private const float GRENADE_SPIN = 12f;

    private const string SMOKE_BODY_SCENE = "res://Assets/Game/SmokeGBody.glb";
    private const string SMOKE_PIN_SCENE = "res://Assets/Game/SmokeGPinOff.glb";

    private PackedScene? _grenadeBody, _grenadePin, _shell, _smokeBody, _smokePin;

    /// <summary>Look of an explosive in flight: a thrown grenade (pin out) or a shell, nose along its flight.</summary>
    private Node3D CreateVisual(ProjectileModel model, Vector3 pos, Vector3 vel)
    {
        var visual = model == ProjectileModel.Rocket ? RocketEffect.CreateFlying() : new Node3D();
        if (model == ProjectileModel.Rocket)
        {
            // Complete as it is.
        }
        else if (model == ProjectileModel.Shell)
        {
            _shell ??= GD.Load<PackedScene>(SHELL_SCENE);
            var shell = _shell.Instantiate<Node3D>();
            shell.Position = Vector3.Down * SHELL_CENTER;
            visual.AddChild(shell);
        }
        else if (model == ProjectileModel.Smoke)
        {
            _smokeBody ??= GD.Load<PackedScene>(SMOKE_BODY_SCENE);
            _smokePin ??= GD.Load<PackedScene>(SMOKE_PIN_SCENE);
            visual.AddChild(_smokeBody.Instantiate());
            visual.AddChild(_smokePin.Instantiate());
        }
        else
        {
            _grenadeBody ??= GD.Load<PackedScene>(GRENADE_BODY_SCENE);
            _grenadePin ??= GD.Load<PackedScene>(GRENADE_PIN_SCENE);
            visual.AddChild(_grenadeBody.Instantiate());
            visual.AddChild(_grenadePin.Instantiate());
        }
        AddChild(visual);
        visual.GlobalPosition = pos;
        if (model is ProjectileModel.Shell or ProjectileModel.Rocket)
            PointAlong(visual, vel);
        return visual;
    }

    /// <summary>Moves an explosive's model to <paramref name="to"/>: a shell or a rocket keeps its nose on the flight path, a grenade tumbles.</summary>
    private static void MoveVisual(in Projectile p, Vector3 to, float dt)
    {
        if (p.Visual == null) return;
        p.Visual.GlobalPosition = to;
        if (p.Model is ProjectileModel.Shell or ProjectileModel.Rocket)
        {
            if (p.Model == ProjectileModel.Rocket && !p.IsPowered)
                RocketEffect.BurnOut(p.Visual);
            PointAlong(p.Visual, p.Vel);
            return;
        }
        var axis = p.Vel.Cross(Vector3.Up);
        if (axis.LengthSquared() > 0.0001f)
            p.Visual.Rotate(axis.Normalized(), GRENADE_SPIN * dt);
    }

    /// <summary>Turns the model's up axis (the shell's nose) along <paramref name="dir"/>.</summary>
    private static void PointAlong(Node3D visual, Vector3 dir)
    {
        if (dir.LengthSquared() < 0.0001f) return;
        dir = dir.Normalized();
        var side = dir.Cross(Vector3.Up);
        if (side.LengthSquared() < 0.0001f) side = Vector3.Right;
        side = side.Normalized();
        visual.GlobalBasis = new Basis(side, dir, side.Cross(dir));
    }

    private void RemoveProjectile(int i)
    {
        var visual = _projs[i].Visual;
        if (visual != null && GodotObject.IsInstanceValid(visual))
        {
            if (_projs[i].Model == ProjectileModel.Rocket)
                RocketEffect.LeaveTrail(visual, this);
            visual.QueueFree();
        }
        _projs.RemoveAt(i);
    }

    public override void _Ready()
    {
        // Create a simple line renderer for optional debug visualization.
        _debugMesh = new ImmediateMesh();
        _debugMeshInstance = new MeshInstance3D { Mesh = _debugMesh };
        // ImmediateMesh has a dynamic AABB; give it generous culling margin so it doesn't disappear.
        _debugMeshInstance.ExtraCullMargin = 1000f;
        _debugMeshInstance.CastShadow = GeometryInstance3D.ShadowCastingSetting.Off;
        
        var mat = new OrmMaterial3D()
        {
            ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
            AlbedoColor = Colors.White
        };
        _debugMaterial = mat;
        _debugMeshInstance.MaterialOverride = _debugMaterial;
        AddChild(_debugMeshInstance);

        // Start hidden; it will be shown when DebugDrawProjectiles is enabled.
        _debugMeshInstance.Visible = DebugDrawProjectiles;
    }

    public override void _PhysicsProcess(double delta)
    {
        float dt = (float)delta;
        if (_projs.Count == 0)
        {
            // On a client the server's word (EndCosmetic) removes the last round between two steps:
            // its line would otherwise stay in the air until the next shot.
            ClearDebugLines();
            return;
        }

        var space = GetWorld3D().DirectSpaceState;

        bool drawTrails = DrawTrails;

        // Keep the debug renderer visibility in sync with the toggle.
        if (_debugMeshInstance != null)
            _debugMeshInstance.Visible = drawTrails;

        for (int i = _projs.Count - 1; i >= 0; i--)
        {
            var p = _projs[i];
            p.Life -= dt;
            if (p.Life <= 0f)
            {
                // A cosmetic copy never explodes by itself: the blast comes from the server.
                if (!p.Cosmetic)
                {
                    if (p.BlastRadius > 0f) Explode(p.Pos, p);
                    else NotifyEnd(p, p.Pos);
                    if (p.Model == ProjectileModel.Smoke) SmokeScreens.Current?.Open(p.Pos);
                }
                RemoveProjectile(i);
                continue;
            }

            Vector3 from = p.Pos;
            p.Age += dt;
            if (!p.IsPowered)
                p.Vel += GRAVITY * dt;
            Vector3 to   = p.Pos + p.Vel * dt;

            if (drawTrails)
                EnsureTrailInitialized(ref p);

            if (p.Cosmetic)
            {
                // Flies on until the server says where it ended (RemoteEnd / RemoteExplode).
                if (drawTrails)
                    PushTrailPoint(ref p, to);
                p.Pos = to;
                MoveVisual(p, to, dt);
                _projs[i] = p;
                continue;
            }

            var q = new PhysicsRayQueryParameters3D
            {
                From = from,
                To = to,
                CollisionMask = p.Mask,
                CollideWithBodies = true,
                CollideWithAreas = true,
            };

            q.Exclude = p.ExtraExclude != null
                ? new Godot.Collections.Array<Rid>(p.ExtraExclude) { p.ShooterRid }
                : new Godot.Collections.Array<Rid> { p.ShooterRid };

            var hit = space.IntersectRay(q);

            // What lets this round through (TeamEntity.LetsThrough: a heli's hull; a tree's crown for
            // an explosive) doesn't stop it: it flies on, and keeps ignoring that collider, to
            // whatever is behind.
            for (int pass = 0; pass < 4 && hit.Count > 0 && FliesThrough(p, hit, out var through); pass++)
            {
                // Its own copy: the shooter may share one list among all its rounds.
                p.ExtraExclude = p.ExtraExclude != null
                    ? new Godot.Collections.Array<Rid>(p.ExtraExclude) { through }
                    : new Godot.Collections.Array<Rid> { through };
                q.Exclude = new Godot.Collections.Array<Rid>(p.ExtraExclude) { p.ShooterRid };
                q.From = (Vector3)hit["position"];
                hit = space.IntersectRay(q);
            }

            if (hit.Count > 0)
            {
                if (drawTrails && hit.TryGetValue("position", out var hp))
                    PushTrailPoint(ref p, (Vector3)hp);

                HandleHit(p, hit);
                RemoveProjectile(i);
                continue;
            }

            if (drawTrails)
                PushTrailPoint(ref p, to);

            p.Pos = to;
            MoveVisual(p, to, dt);
            _projs[i] = p;
        }

        if (drawTrails)
            RebuildDebugLines();
        else
            ClearDebugLines();
    }

    private void EnsureTrailInitialized(ref Projectile p)
    {
        if (DebugTrailPoints < 2) DebugTrailPoints = 2;

        if (p.Trail == null || p.Trail.Length != DebugTrailPoints)
        {
            p.Trail = new Vector3[DebugTrailPoints];
            p.TrailCount = 0;
            p.TrailHead = 0;
            // Seed with the current position so the first segment draws correctly.
            PushTrailPoint(ref p, p.Pos);
        }
    }

    private void PushTrailPoint(ref Projectile p, Vector3 pos)
    {
        if (p.Trail == null) return;

        p.Trail[p.TrailHead] = pos;
        p.TrailHead = (p.TrailHead + 1) % p.Trail.Length;
        p.TrailCount = Mathf.Min(p.TrailCount + 1, p.Trail.Length);
    }

    private void ClearDebugLines()
    {
        _debugMesh?.ClearSurfaces();
    }

    private void RebuildDebugLines()
    {
        if (_debugMesh == null) return;

        _debugMesh.ClearSurfaces();
        if (_projs.Count == 0) return;

        bool any = false;
        Vector3 min = default;
        Vector3 max = default;

        for (int i = 0; i < _projs.Count; i++)
        {
            var p = _projs[i];
            if (p.Trail == null || p.TrailCount < 2) continue;

            // Oldest point is (TrailHead - TrailCount)
            int n = p.TrailCount;
            int len = p.Trail.Length;
            int start = (p.TrailHead - n + len) % len;

            Vector3 prev = p.Trail[start];
            for (int k = 1; k < n; k++)
            {
                int idx = (start + k) % len;
                Vector3 cur = p.Trail[idx];

                if (!any)
                {
                    // Begun by the first line: ending an empty surface is an error.
                    _debugMesh.SurfaceBegin(Mesh.PrimitiveType.Lines, _debugMaterial);
                    any = true;
                    min = prev;
                    max = prev;
                }

                min = min.Min(prev);
                min = min.Min(cur);
                max = max.Max(prev);
                max = max.Max(cur);

                _debugMesh.SurfaceAddVertex(prev);
                _debugMesh.SurfaceAddVertex(cur);

                prev = cur;
            }
        }

        if (any)
            _debugMesh.SurfaceEnd();

        if (_debugMeshInstance != null)
        {
            if (any)
            {
                // Slightly expand so thin lines aren't culled at the edges.
                var size = (max - min) + new Vector3(0.2f, 0.2f, 0.2f);
                _debugMeshInstance.CustomAabb = new Aabb(min - new Vector3(0.1f, 0.1f, 0.1f), size);
            }
            else
            {
                _debugMeshInstance.CustomAabb = new Aabb(Vector3.Zero, Vector3.One);
            }
        }
    }

    /// <summary>Whether the entity <paramref name="hit"/> belongs to lets this round on through that collider.</summary>
    private static bool FliesThrough(Projectile p, Godot.Collections.Dictionary hit, out Rid rid)
    {
        rid = default;
        if (!hit.TryGetValue("collider", out var cv) || cv.AsGodotObject() is not Node part)
            return false;

        // A shell or grenade goes through the leaves and bursts on the trunk or the ground below,
        // not up in the treetops where it would hurt nobody; so does smoke. Bullets stop in the crown.
        if (p.HasModel)
        {
            if (!ForestTree.IsCrown(part))
                return false;
            rid = (Rid)hit["rid"];
            return true;
        }

        for (Node t = part; t != null; t = t.GetParent())
        {
            if (t is not TeamEntity entity)
                continue;
            if (!entity.LetsThrough(p.Damage, part))
                return false;
            rid = (Rid)hit["rid"];
            return true;
        }
        return false;
    }

    /// <summary>
    /// What a shaped charge went off against: the entity whose collider <paramref name="hit"/> met -
    /// the vehicle, when that was somebody sitting hidden inside it. Null for the ground, a trunk...
    /// </summary>
    private static TeamEntity? Struck(Godot.Collections.Dictionary hit)
    {
        TeamEntity? struck = null;
        if (hit.TryGetValue("collider", out var cv))
            for (var n = cv.AsGodotObject() as Node; n != null && struck == null; n = n.GetParent())
                struck = n as TeamEntity;
        if (struck == null || struck.Visible)
            return struck;
        foreach (var entity in Sight.Targets)
            if (entity.Passengers.Contains(struck))
                return entity;
        return struck;
    }

    /// <summary>
    /// Server / offline: whether a rocket of <paramref name="team"/>'s is flying at <paramref name="target"/>
    /// and hasn't passed it yet. Men with one each wait for it to land rather than all fire at the same tank.
    /// </summary>
    public bool IsRocketOnWay(TeamMembership team, TeamEntity target)
    {
        foreach (var p in _projs)
            if (p.Model == ProjectileModel.Rocket && p.Target == target && GodotObject.IsInstanceValid(p.Shooter)
                && p.Shooter.IsMemberOf(team) && p.Vel.Dot(target.GlobalPosition - p.Pos) > 0f)
                return true;
        return false;
    }

    private void HandleHit(Projectile p, Godot.Collections.Dictionary hit)
    {
        var hitPos = (Vector3)hit["position"];

        if (p.BlastRadius > 0f)
        {
            // Before the blast: what it struck takes the full punch, wherever on it that was.
            if (p.DirectDamage > 0)
                Struck(hit)?.TakeHit(p.DirectDamage, p.Shooter, hitPos, blast: true);
            Explode(hitPos, p);
            return;
        }

        NotifyEnd(p, hitPos);

        if (p.Model == ProjectileModel.Smoke)
        {
            SmokeScreens.Current?.Open(hitPos);
            return;
        }

        // Find root entity (same parent-walk you already use)
        if (hit.TryGetValue("collider", out var cv) && cv.AsGodotObject() is Node n)
        {
            TeamEntity? target = null;
            for (Node t = n; t != null; t = t.GetParent())
                if (t is TeamEntity te) { target = te; break; }

            // The part is the very collision shape the ray met, when it knows one (a soldier's
            // helmet is a shape of his body); what has no meaning of its own walks up to its owner.
            Node part = n;
            if (n is CollisionObject3D co && hit.TryGetValue("shape", out var sv))
            {
                var owner = co.ShapeFindOwner((int)sv);
                if (owner >= 0 && co.ShapeOwnerGetOwner(owner) is Node shape)
                    part = shape;
            }

            if (target != null)
                target.TakeHit(p.Damage, p.Shooter, hitPos, part: part);
        }

        // spawn impact VFX/SFX here
    }

    private void Explode(Vector3 center, Projectile p)
    {
        // The punch falls off from the full Damage at the middle to nothing at BlastRadius, measured
        // from each target's surface (BlastSize). One target, one verdict (TeamEntity.TakeHit):
        // anyone in the open dies anywhere in the radius, a vehicle or structure only close in.
        // Who sits hidden inside something is left to it - he dies if it is wrecked or pierced.
        // Who is sheltered (in a trench, the blast outside it) is not reached at all.
        var sheltered = new HashSet<TeamEntity>();
        foreach (var node in GetTree().GetNodesInGroup(EntityGroup.GARRISONS))
            if (node is IBlastShelter shelter)
                shelter.AddSheltered(center, sheltered);

        foreach (var group in new[] { EntityGroup.GROUND_UNIT, EntityGroup.AIR_UNIT, EntityGroup.GARRISONS })
        {
            foreach (var node in GetTree().GetNodesInGroup(group))
            {
                if (node is not TeamEntity target || !target.IsVisibleInTree() || sheltered.Contains(target)) continue;

                float d = Mathf.Max(0f, target.GlobalPosition.DistanceTo(center) - target.BlastSize);
                if (d >= p.BlastRadius) continue;

                int dmg = Mathf.RoundToInt(p.Damage * (1f - d / p.BlastRadius));
                if (dmg > 0)
                    target.TakeHit(dmg, p.Shooter, center, blast: true);
            }
        }

        // Trees close enough fall away from it.
        Forest.Current?.Blast(center, p.Damage, p.BlastRadius);

        // On the network server Play3D sends the one-shot on to the players.
        if (!string.IsNullOrEmpty(p.ImpactSound))
            Main3d.Current?.Audio?.Play3D(p.ImpactSound, center);

        if (IsNetworkServer)
        {
            foreach (var (peer, _) in BattleNetwork.Current.ReadyViewers())
                RpcId(peer, nameof(RemoteExplode), p.Id, center, p.BlastRadius);
        }
        else
            SpawnExplosionEffect(center, p.BlastRadius);
    }

    /// <summary>The blast players see and feel: <see cref="ExplosionEffect"/> and a <see cref="CameraShake"/>.</summary>
    private void SpawnExplosionEffect(Vector3 center, float radius)
    {
        ExplosionEffect.Spawn(this, center, radius);
        CameraShake.Add(center, radius);
    }
}
