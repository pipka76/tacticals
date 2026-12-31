using System.Collections.Generic;
using Godot;
using tacticals.Code.Game;

namespace tacticals.Code.Maps;

/// <summary>
/// A row of red targets along the south edge of the Campain Demo, for trying out weapons, wrecks
/// and their effects: every kind of vehicle and structure, crewed and empty, and a few soldiers.
/// None of them ever shoots back (<see cref="TeamEntity.HoldFire"/>) and none moves unless
/// ordered. Offline only, like the rest of the demo's units.
/// </summary>
public static class TargetRange
{
    /// <summary>The row runs west to east along this line.</summary>
    private const float ROW_Z = 225f;
    /// <summary>Crews get in once the vehicles and structures have settled in the level.</summary>
    private const double CREW_DELAY = 0.5;
    /// <summary>How far from the row the rocket crate lies: within a rocket's range, beyond where a soldier sees.</summary>
    private const float ROCKETS_AWAY = 80f;

    private const string TANK = "res://Scenes/Game/Tank.tscn";
    private const string HELI = "res://Scenes/Game/Heli.tscn";
    private const string ARTILLERY = "res://Scenes/Game/Artillery.tscn";
    private const string SOLDIER = "res://Scenes/Game/Soldier.tscn";
    private const string CRATE = "res://Scenes/Structures/Crate.tscn";

    private const TeamMembership TEAM = TeamMembership.RED;

    public static void Build(CampainDemo demo)
    {
        var crews = new List<(TeamEntity carrier, int count)>();

        var tank = Spawn<TeamEntity>(demo, TANK, 25f);
        crews.Add((tank, 3));

        // Empty but red: the enemy's parked vehicle, a decoy for spotting and fair game for a shell.
        var emptyTank = Spawn<TeamEntity>(demo, TANK, 48f);
        emptyTank.SetMembership(TeamMembership.NEUTRAL);

        var heli = Spawn<TeamEntity>(demo, HELI, 73f);
        crews.Add((heli, 2));

        var artillery = Spawn<TeamEntity>(demo, ARTILLERY, 100f);
        crews.Add((artillery, 3));

        var tower = SpawnStructure(demo, SmallTower.SCENE_PATH, 125f);
        crews.Add((tower, 1));

        var turret = SpawnStructure(demo, BrowningTurret.SCENE_PATH, 148f);
        crews.Add((turret, 1));

        var crate = GD.Load<PackedScene>(CRATE).Instantiate<Crate>();
        crate.Content = CrateContent.GRENADES;
        demo.SpawnEntity(crate, new Vector2(168f, ROW_Z));

        // North of the row, for whoever comes to shoot at it.
        var rockets = GD.Load<PackedScene>(CRATE).Instantiate<Crate>();
        rockets.Content = CrateContent.ROCKETS;
        demo.SpawnEntity(rockets, new Vector2(48f, ROW_Z - ROCKETS_AWAY));

        for (int i = 0; i < 3; i++)
        {
            var soldier = Spawn<TeamEntity>(demo, SOLDIER, 184f + i * 4f);
            soldier.RotationDegrees = new Vector3(0, 180, 0);
        }

        // Dug and manned; its sandbag front (its -Z) faces north, towards the rest of the demo.
        var trench = SpawnStructure(demo, Trench.SCENE_PATH, 210f);
        crews.Add((trench, 3));

        demo.GetTree().CreateTimer(CREW_DELAY).Timeout += () =>
        {
            foreach (var (carrier, count) in crews)
                Man(demo, carrier, count);
        };
    }

    private static T Spawn<T>(CampainDemo demo, string scene, float x) where T : TeamEntity
    {
        var unit = GD.Load<PackedScene>(scene).Instantiate<T>();
        // Before AddChild: the team colour is applied in _Ready.
        unit.SetMembership(TEAM, true);
        unit.HoldFire = true;
        demo.SpawnEntity(unit, new Vector2(x, ROW_Z));
        return unit;
    }

    /// <summary>A finished structure standing on its own, without the build site a crate would leave.</summary>
    private static TeamEntity SpawnStructure(CampainDemo demo, string scene, float x)
    {
        var structure = Spawn<TeamEntity>(demo, scene, x);
        // After AddChild: the stages it swaps between are found in _Ready. Set outright - AddProgress
        // is scaled by how fast it builds (a trench would only be a few percent dug).
        ((IBuildable)structure).BuildProgress = 1f;
        return structure;
    }

    /// <summary>Red soldiers who hold their fire get into <paramref name="carrier"/>.</summary>
    private static void Man(CampainDemo demo, TeamEntity carrier, int count)
    {
        if (!GodotObject.IsInstanceValid(carrier))
            return;
        var soldierScene = GD.Load<PackedScene>(SOLDIER);
        var at = new Vector2(carrier.GlobalPosition.X, carrier.GlobalPosition.Z);
        for (int i = 0; i < count; i++)
        {
            var soldier = soldierScene.Instantiate<TeamEntity>();
            soldier.SetMembership(TEAM, true);
            soldier.HoldFire = true;
            demo.SpawnEntity(soldier, at);
            if (!soldier.TryBoard(carrier))
            {
                GD.PushWarning($"TargetRange: a soldier could not get into {carrier.Name}");
                soldier.QueueFree();
            }
        }
    }

}
