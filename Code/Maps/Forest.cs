using System.Collections.Generic;
using Godot;
using tacticals.Code.Game;

namespace tacticals.Code.Maps;

/// <summary>
/// Every tree of the level (<see cref="ForestTree"/>), by id and by where it stands. Ids are the
/// order trees were added in, which is the same on the game server and the players since all build
/// the level from the same map, so a felled tree is sent by id alone.
/// What fells a tree runs on the server (or offline): a tank driving into it (<see cref="Crush"/>),
/// a blast close enough (<see cref="Blast"/>). <see cref="Fell"/> topples it here and, on the game
/// server, tells the players (BattleNetwork.SendTreesFelled).
/// </summary>
public partial class Forest : Node3D
{
    /// <summary>The punch (as TeamEntity.TakeHit) that fells a tree: grenade within ~1.2 m, tank shell ~3 m, artillery ~6 m.</summary>
    public const int TREE_BREAK = 80;

    /// <summary>Side of a lookup cell; larger than any reach asked about (tank hull, blast radius).</summary>
    private const float CELL = 10f;

    /// <summary>The forest of the level being played, null between levels.</summary>
    public static Forest Current { get; private set; }

    private readonly List<ForestTree> _trees = new();
    private readonly Dictionary<Vector2I, List<ForestTree>> _cells = new();
    /// <summary>Felled so far, with the way each fell: what a player whose level is built late is sent.</summary>
    private readonly List<(int Id, Vector3 Direction)> _felled = new();

    public IReadOnlyList<(int Id, Vector3 Direction)> Felled => _felled;

    public override void _EnterTree() => Current = this;

    public override void _ExitTree()
    {
        if (Current == this)
            Current = null;
    }

    /// <summary>Adds a tree (once it is placed); the order of calls gives the ids.</summary>
    public void Register(ForestTree tree)
    {
        tree.Id = _trees.Count;
        _trees.Add(tree);
        var key = CellOf(tree.GlobalPosition);
        if (!_cells.TryGetValue(key, out var list))
            _cells[key] = list = new List<ForestTree>();
        list.Add(tree);
    }

    /// <summary>
    /// Server/offline: fells every standing tree whose trunk reaches within <paramref name="radius"/>
    /// of <paramref name="center"/> (flat), toppling along <paramref name="direction"/>.
    /// </summary>
    public int Crush(Vector3 center, float radius, Vector3 direction)
    {
        var felled = new List<ForestTree>();
        foreach (var tree in Near(center, radius + 2f))
        {
            if (FlatDistance(tree, center) - tree.TrunkRadius <= radius)
                felled.Add(tree);
        }
        foreach (var tree in felled)
            Fell(tree, direction);
        return felled.Count;
    }

    /// <summary>
    /// Server/offline: a blast at <paramref name="center"/>. Each tree is judged like a target - the
    /// punch falls off from <paramref name="damage"/> to nothing at <paramref name="radius"/>,
    /// measured from the trunk - and falls away from the blast at <see cref="TREE_BREAK"/>.
    /// </summary>
    public void Blast(Vector3 center, int damage, float radius)
    {
        if (radius <= 0f || damage < TREE_BREAK)
            return;

        foreach (var tree in Near(center, radius))
        {
            float d = Mathf.Max(0f, FlatDistance(tree, center) - tree.TrunkRadius);
            if (d >= radius || damage * (1f - d / radius) < TREE_BREAK)
                continue;
            Fell(tree, tree.GlobalPosition - center);
        }
    }

    /// <summary>Topples the tree here (animated); on the game server, on every ready player too.</summary>
    public void Fell(ForestTree tree, Vector3 direction)
    {
        if (tree.IsFallen || tree.Id < 0)
            return;

        direction.Y = 0f;
        tree.Fall(direction);
        _felled.Add((tree.Id, direction));
        BattleNetwork.Current?.SendTreesFelled(new[] { tree.Id }, new[] { direction });
    }

    /// <summary>Player side: trees the game server felled.</summary>
    public void ApplyFelled(int[] ids, Vector3[] directions, bool instant)
    {
        for (int i = 0; i < ids.Length && i < directions.Length; i++)
        {
            if (ids[i] < 0 || ids[i] >= _trees.Count)
                continue;
            _trees[ids[i]].Fall(directions[i], instant);
        }
    }

    /// <summary>As the other Near, into a list to be used again (cleared first): for every frame.</summary>
    public void Near(Vector3 center, float radius, List<ForestTree> into)
    {
        into.Clear();
        var lo = CellOf(center - new Vector3(radius, 0, radius));
        var hi = CellOf(center + new Vector3(radius, 0, radius));
        for (int x = lo.X; x <= hi.X; x++)
        for (int y = lo.Y; y <= hi.Y; y++)
        {
            if (!_cells.TryGetValue(new Vector2I(x, y), out var list))
                continue;
            foreach (var tree in list)
                if (!tree.IsFallen)
                    into.Add(tree);
        }
    }

    /// <summary>Standing trees in the lookup cells round <paramref name="center"/> (flat); some may be a little further than <paramref name="radius"/>.</summary>
    public IEnumerable<ForestTree> Near(Vector3 center, float radius)
    {
        var lo = CellOf(center - new Vector3(radius, 0, radius));
        var hi = CellOf(center + new Vector3(radius, 0, radius));
        for (int x = lo.X; x <= hi.X; x++)
        for (int y = lo.Y; y <= hi.Y; y++)
        {
            if (!_cells.TryGetValue(new Vector2I(x, y), out var list))
                continue;
            foreach (var tree in list)
                if (!tree.IsFallen)
                    yield return tree;
        }
    }

    private static float FlatDistance(ForestTree tree, Vector3 point)
    {
        var p = tree.GlobalPosition;
        return new Vector2(p.X - point.X, p.Z - point.Z).Length();
    }

    private static Vector2I CellOf(Vector3 p) => new(Mathf.FloorToInt(p.X / CELL), Mathf.FloorToInt(p.Z / CELL));
}
