using System.Collections.Generic;
using Godot;

namespace tacticals.Code.Maps;

/// <summary>
/// One tree of a forest (the root of Scenes/Biome/TreeC*.tscn). Its model's trunk and crown
/// surfaces each get a collider on the vegetation layer (<see cref="LAYER"/>, 4): a cylinder for the
/// trunk, the crown's convex hull. Nothing raycasts the ground through them (that is layer 1), but
/// sight lines and rounds stop at them. <see cref="Fall"/> takes the colliders away and topples it.
/// The level registers it with its <see cref="Forest"/>, which decides when it falls.
/// </summary>
public partial class ForestTree : Node3D
{
    /// <summary>Collision layer bit of trees: layer 4, "Vegetation".</summary>
    public const uint LAYER = 0b1000;

    private const string TRUNK = "Trunk";
    private const string CROWN = "Crown";
    private const float FALL_SECONDS = 1.6f;
    /// <summary>Not quite flat: the crown rests on the ground before the trunk does.</summary>
    private const float FALL_ANGLE = 84f;

    private struct Shapes
    {
        public float TrunkRadius, TrunkHeight;
        public ConvexPolygonShape3D Crown;
    }

    // Computed once per model, shared by every tree using it.
    private static readonly Dictionary<Mesh, Shapes> ShapeCache = new();

    /// <summary>Id in its <see cref="Forest"/> (registration order, the same on every peer).</summary>
    public int Id { get; set; } = -1;
    public bool IsFallen { get; private set; }
    /// <summary>Trunk radius, for "is this tree within reach" (tank hull, blast).</summary>
    public float TrunkRadius { get; private set; } = 0.7f;

    private readonly List<StaticBody3D> _bodies = new();

    public override void _Ready()
    {
        var model = FindMesh(this);
        if (model?.Mesh == null)
            return;

        var shapes = GetShapes(model.Mesh);
        TrunkRadius = shapes.TrunkRadius;
        var toModel = GlobalTransform.AffineInverse() * model.GlobalTransform;

        var trunk = new CylinderShape3D { Radius = shapes.TrunkRadius, Height = shapes.TrunkHeight };
        AddBody(TRUNK, trunk, toModel * new Transform3D(Basis.Identity, Vector3.Up * shapes.TrunkHeight / 2f));
        if (shapes.Crown != null)
            AddBody(CROWN, shapes.Crown, toModel);
    }

    /// <summary>Whether <paramref name="collider"/> is a tree's crown (explosives fly through it).</summary>
    public static bool IsCrown(Node collider) => collider.Name == CROWN && collider.GetParent() is ForestTree;

    /// <summary>
    /// Topples the tree away along <paramref name="direction"/> (flat; any if zero). Colliders go at
    /// once; the fall is animated unless <paramref name="instant"/> or there is nothing to see it.
    /// </summary>
    public void Fall(Vector3 direction, bool instant = false)
    {
        if (IsFallen)
            return;
        IsFallen = true;

        foreach (var body in _bodies)
            body.QueueFree();
        _bodies.Clear();

        direction.Y = 0f;
        if (direction.LengthSquared() < 0.0001f)
            direction = Vector3.Forward.Rotated(Vector3.Up, GD.Randf() * Mathf.Tau);
        direction = direction.Normalized();

        // Tipping towards the direction is a turn about the axis Up x direction.
        var axis = Vector3.Up.Cross(direction).Normalized();
        var start = Basis;
        var end = new Basis(axis, Mathf.DegToRad(FALL_ANGLE)) * start;

        if (instant || DisplayServer.GetName() == "headless")
        {
            Basis = end;
            return;
        }

        // Slow to start, quickening as it goes, like a tree.
        var tween = CreateTween();
        tween.TweenMethod(Callable.From<float>(t => Basis = start.Slerp(end, t).Orthonormalized()), 0f, 1f, FALL_SECONDS)
            .SetTrans(Tween.TransitionType.Quad).SetEase(Tween.EaseType.In);
    }

    private void AddBody(string name, Shape3D shape, Transform3D transform)
    {
        var body = new StaticBody3D { Name = name, CollisionLayer = LAYER, CollisionMask = 0 };
        body.AddChild(new CollisionShape3D { Shape = shape, Transform = transform });
        AddChild(body);
        _bodies.Add(body);
    }

    private static MeshInstance3D FindMesh(Node node)
    {
        if (node is MeshInstance3D mi)
            return mi;
        foreach (var child in node.GetChildren())
            if (FindMesh(child) is { } found)
                return found;
        return null;
    }

    /// <summary>
    /// Trunk (the wood surface): a cylinder as wide as its foot and as tall as it goes. Crown (the
    /// other surface): its convex hull. Both in the model's own space.
    /// </summary>
    private static Shapes GetShapes(Mesh mesh)
    {
        if (ShapeCache.TryGetValue(mesh, out var cached))
            return cached;

        var shapes = new Shapes { TrunkRadius = 0.7f, TrunkHeight = 10f };
        for (int s = 0; s < mesh.GetSurfaceCount(); s++)
        {
            var verts = mesh.SurfaceGetArrays(s)[(int)Mesh.ArrayType.Vertex].AsVector3Array();
            if (verts.Length == 0)
                continue;

            var material = mesh.SurfaceGetMaterial(s);
            var name = material?.ResourceName ?? "";
            bool isTrunk = name.Contains("Wood") || (s == 0 && !name.Contains("Leaf"));

            if (isTrunk)
            {
                float minY = float.MaxValue, maxY = float.MinValue;
                foreach (var v in verts)
                {
                    minY = Mathf.Min(minY, v.Y);
                    maxY = Mathf.Max(maxY, v.Y);
                }

                float radius = 0f;
                foreach (var v in verts)
                    if (v.Y < minY + 2f)
                        radius = Mathf.Max(radius, new Vector2(v.X, v.Z).Length());

                shapes.TrunkRadius = Mathf.Max(radius, 0.3f);
                shapes.TrunkHeight = Mathf.Max(maxY, 1f);
            }
            else
            {
                var unique = new HashSet<Vector3>(verts);
                shapes.Crown = new ConvexPolygonShape3D { Points = new List<Vector3>(unique).ToArray() };
            }
        }

        ShapeCache[mesh] = shapes;
        return shapes;
    }
}
