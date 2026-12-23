using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using static MapBlock;

namespace tacticals.Code.Maps;

/// <summary>
/// The villagers' camp: tents round a campfire on a levelled clearing, at a random spot of a
/// procedural map that is about as far from every start corner (<see cref="Place"/>). It travels with
/// the map as BiomeData (CAMPFIRE, TENT), so every peer builds the same one (<see cref="Create"/>).
/// The villagers themselves are neutral soldiers the server spawns (Plains.SpawnVillagers) and
/// VillagerRecruitment hands over.
///
/// Tents and fire stop bullets and sight like trees do and can't be stood on; units steer round them
/// (CampSteeringSource). Nothing destroys them.
/// </summary>
public partial class Campsite : Node3D
{
    /// <summary>The nearest start corner is at least this share of the furthest one's distance away: nobody has it at their doorstep.</summary>
    private const float MIN_FAIRNESS = 0.7f;
    private const int PLACE_TRIES = 300;
    /// <summary>A spot whose ground varies by no more than this (metres) is level enough to take at once.</summary>
    private const float GOOD_RELIEF = 3f;
    /// <summary>The ground is made level this far round the fire, and blends into the hills by BLEND_RADIUS.</summary>
    private const float FLAT_RADIUS = 22f;
    private const float BLEND_RADIUS = 45f;
    /// <summary>No trees this close to the fire.</summary>
    private const float CLEARING_RADIUS = 18f;
    private const int TENTS = 4;
    private const float TENT_DISTANCE = 8f;
    /// <summary>How far, at most, a tent stands off its even place round the fire (radians).</summary>
    private const float TENT_JITTER = 0.25f;

    private const float TENT_RADIUS = 1.4f;
    private const float FIRE_RADIUS = 1.2f;

    /// <summary>The camp of the level that is up, or null.</summary>
    public static Campsite Current { get; private set; }

    /// <summary>What units steer round: each tent and the fire (flat).</summary>
    public IReadOnlyList<(Vector3 Center, float Radius)> Obstacles => _obstacles;
    private readonly List<(Vector3, float)> _obstacles = new();

    /// <summary>Where the fire is.</summary>
    public Vector2 Center { get; private set; }

    #region Generation

    /// <summary>
    /// Picks the camp's spot at random and levels <paramref name="heights"/> there (one per sample
    /// cell of <paramref name="cellSize"/> metres). Of the spots tried, the first one level enough by
    /// itself, else the most level.
    /// </summary>
    public static Vector2 Place(float[,] heights, float cellSize, IReadOnlyList<Vector2> startCorners)
    {
        var size = new Vector2(heights.GetLength(0), heights.GetLength(1)) * cellSize;
        // The middle is as fair as it gets, should no random spot do.
        var best = size / 2f;
        float bestRelief = float.PositiveInfinity;
        for (int i = 0; i < PLACE_TRIES && bestRelief > GOOD_RELIEF; i++)
        {
            var spot = new Vector2(Random.Shared.NextSingle(), Random.Shared.NextSingle()) * size;
            if (startCorners.Min(c => c.DistanceTo(spot)) < MIN_FAIRNESS * startCorners.Max(c => c.DistanceTo(spot)))
                continue;

            float min = float.PositiveInfinity, max = float.NegativeInfinity;
            foreach (var (x, y, _) in CellsNear(heights, cellSize, spot, FLAT_RADIUS))
            {
                min = Mathf.Min(min, heights[x, y]);
                max = Mathf.Max(max, heights[x, y]);
            }
            if (max - min < bestRelief)
            {
                bestRelief = max - min;
                best = spot;
            }
        }

        Level(heights, cellSize, best);
        return best;
    }

    private static void Level(float[,] heights, float cellSize, Vector2 center)
    {
        float level = CellsNear(heights, cellSize, center, FLAT_RADIUS).Average(c => heights[c.X, c.Y]);
        foreach (var (x, y, distance) in CellsNear(heights, cellSize, center, BLEND_RADIUS))
            heights[x, y] = Mathf.Lerp(level, heights[x, y], Mathf.SmoothStep(FLAT_RADIUS, BLEND_RADIUS, distance));
    }

    /// <summary>The sample cells with their middle within <paramref name="radius"/> of <paramref name="center"/>, and how far it is.</summary>
    private static IEnumerable<(int X, int Y, float Distance)> CellsNear(float[,] heights, float cellSize, Vector2 center, float radius)
    {
        int x0 = Math.Max(0, (int)((center.X - radius) / cellSize)), x1 = Math.Min(heights.GetLength(0) - 1, (int)((center.X + radius) / cellSize));
        int y0 = Math.Max(0, (int)((center.Y - radius) / cellSize)), y1 = Math.Min(heights.GetLength(1) - 1, (int)((center.Y + radius) / cellSize));
        for (int x = x0; x <= x1; x++)
        {
            for (int y = y0; y <= y1; y++)
            {
                float distance = center.DistanceTo(new Vector2(x + 0.5f, y + 0.5f) * cellSize);
                if (distance <= radius)
                    yield return (x, y, distance);
            }
        }
    }

    /// <summary>Clears the trees round <paramref name="center"/> and puts the fire and the tents on the map.</summary>
    public static void AddTo(MapBlock[][] map, Vector2 center)
    {
        foreach (var block in map.SelectMany(column => column))
        {
            var origin = block.GlobalPosition;
            // A tree may stand in the block next to the one that holds it, so by where it really is.
            for (int i = block.BiomeInfo.Count - 1; i >= 0; i--)
            {
                var at = origin + block.BiomeInfo[i].LocalCoord;
                if (IsTree(block.BiomeInfo[i].Type) && new Vector2(at.X, at.Z).DistanceTo(center) < CLEARING_RADIUS)
                    block.BiomeInfo.RemoveAt(i);
            }
        }

        AddProp(map, BiomeDataType.CAMPFIRE, center);
        float turn = Random.Shared.NextSingle() * Mathf.Tau;
        for (int i = 0; i < TENTS; i++)
        {
            float angle = turn + Mathf.Tau * i / TENTS + (Random.Shared.NextSingle() * 2f - 1f) * TENT_JITTER;
            AddProp(map, BiomeDataType.TENT, center + Vector2.FromAngle(angle) * TENT_DISTANCE);
        }
    }

    private static void AddProp(MapBlock[][] map, BiomeDataType type, Vector2 at)
    {
        int i = (int)(at.X / MapConstants.BLOCK_SIZE), j = (int)(at.Y / MapConstants.BLOCK_SIZE);
        map[i][j].BiomeInfo.Add(new BiomeData
        {
            Type = type,
            LocalCoord = new Vector3(at.X - i * MapConstants.BLOCK_SIZE, 0, at.Y - j * MapConstants.BLOCK_SIZE),
        });
    }

    #endregion

    #region Level

    /// <summary>Where the camp of <paramref name="map"/> is (its fire), or null: for a map with no level built from it yet.</summary>
    public static Vector2? CenterOf(MapBlock[][] map)
    {
        foreach (var (type, at) in PropsOf(map))
            if (type == BiomeDataType.CAMPFIRE)
                return at;
        return null;
    }

    private static List<(BiomeDataType Type, Vector2 At)> PropsOf(MapBlock[][] map)
    {
        var props = new List<(BiomeDataType Type, Vector2 At)>();
        foreach (var block in map.SelectMany(column => column))
        {
            if (block.BiomeInfo == null)
                continue;
            foreach (var bd in block.BiomeInfo)
                if (bd.Type is BiomeDataType.CAMPFIRE or BiomeDataType.TENT)
                    props.Add((bd.Type, (Vector2)block.Coordinates * MapConstants.BLOCK_SIZE + new Vector2(bd.LocalCoord.X, bd.LocalCoord.Z)));
        }
        return props;
    }

    /// <summary>The camp <paramref name="map"/> has, ready to add to the level, or null.</summary>
    public static Campsite Create(MapBlock[][] map, Func<Vector2, float> terrainHeight)
    {
        var props = PropsOf(map);
        if (!props.Any(p => p.Type == BiomeDataType.CAMPFIRE))
            return null;

        var camp = new Campsite { Name = "Campsite", Center = props.First(p => p.Type == BiomeDataType.CAMPFIRE).At };
        var tent = GD.Load<PackedScene>("res://Assets/Game/Tent.glb");
        var fire = GD.Load<PackedScene>("res://Assets/Game/Campfire.glb");
        foreach (var (type, at) in props)
        {
            bool isTent = type == BiomeDataType.TENT;
            var prop = (isTent ? tent : fire).Instantiate<Node3D>();
            prop.Position = new Vector3(at.X, terrainHeight(at), at.Y);
            // The tent is open at both ends, along its Z: one towards the fire.
            var toFire = camp.Center - at;
            if (isTent)
                prop.Rotation = new Vector3(0, Mathf.Atan2(toFire.X, toFire.Y), 0);
            // The models' own colliders are on the ground's layer, where units would climb them.
            foreach (var node in prop.FindChildren("*", nameof(CollisionObject3D), true, false))
            {
                var body = (CollisionObject3D)node;
                body.CollisionLayer = ForestTree.LAYER;
                body.CollisionMask = 0;
            }
            camp.AddChild(prop);
            camp._obstacles.Add((new Vector3(at.X, 0, at.Y), isTent ? TENT_RADIUS : FIRE_RADIUS));
        }
        return camp;
    }

    public override void _EnterTree()
    {
        Current = this;
    }

    public override void _ExitTree()
    {
        if (Current == this)
            Current = null;
    }

    #endregion
}
