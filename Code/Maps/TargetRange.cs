using System.Collections.Generic;
using Godot;
using tacticals.Code.Game;

namespace tacticals.Code.Maps;

/// <summary>
/// A row of red targets along the south edge of the Campain Demo, for trying out weapons, wrecks
/// and their effects: every kind of vehicle and structure, crewed and empty, and a few soldiers.
/// None of them ever shoots back (<see cref="TeamEntity.HoldFire"/>) and none moves unless
/// ordered. Each has a label naming what it is. Offline only, like the rest of the demo's units.
/// </summary>
public static class TargetRange
{
    /// <summary>The row runs west to east along this line.</summary>
    private const float ROW_Z = 225f;
    private const float LABEL_HEIGHT = 7f;
    /// <summary>Crews get in once the vehicles and structures have settled in the level.</summary>
    private const double CREW_DELAY = 0.5;

    private const string TANK = "res://Scenes/Game/Tank.tscn";
    private const string HELI = "res://Scenes/Game/Heli.tscn";
    private const string ARTILLERY = "res://Scenes/Game/Artillery.tscn";
    private const string SOLDIER = "res://Scenes/Game/Soldier.tscn";
    private const string CRATE = "res://Scenes/Structures/Crate.tscn";

    private const TeamMembership TEAM = TeamMembership.RED;

    public static void Build(CampainDemo demo)
    {
        var labels = new Node3D { Name = "TargetRangeLabels" };
        demo.AddChild(labels);
        var crews = new List<(TeamEntity carrier, int count)>();

        var tank = Spawn<TeamEntity>(demo, labels, TANK, 25f, "Tank, 3 crew");
        crews.Add((tank, 3));

        // Empty but red: the enemy's parked vehicle, a decoy for spotting and fair game for a shell.
        var emptyTank = Spawn<TeamEntity>(demo, labels, TANK, 48f, "Tank, empty");
        emptyTank.SetMembership(TeamMembership.NEUTRAL);

        var heli = Spawn<TeamEntity>(demo, labels, HELI, 73f, "Heli, 2 aboard");
        crews.Add((heli, 2));

        var artillery = Spawn<TeamEntity>(demo, labels, ARTILLERY, 100f, "Artillery, crewed");
        crews.Add((artillery, 3));

        var tower = SpawnStructure(demo, labels, SmallTower.SCENE_PATH, 125f, "Tower, 1 inside");
        crews.Add((tower, 1));

        var turret = SpawnStructure(demo, labels, BrowningTurret.SCENE_PATH, 148f, "Turret, gunner");
        crews.Add((turret, 1));

        var crate = GD.Load<PackedScene>(CRATE).Instantiate<Crate>();
        crate.Content = CrateContent.GRENADES;
        demo.SpawnEntity(crate, new Vector2(168f, ROW_Z));
        Label(labels, crate, "Crate");

        for (int i = 0; i < 3; i++)
        {
            var soldier = Spawn<TeamEntity>(demo, labels, SOLDIER, 184f + i * 4f, i == 1 ? "Soldiers" : null);
            soldier.RotationDegrees = new Vector3(0, 180, 0);
        }

        demo.GetTree().CreateTimer(CREW_DELAY).Timeout += () =>
        {
            foreach (var (carrier, count) in crews)
                Man(demo, carrier, count);
        };
    }

    private static T Spawn<T>(CampainDemo demo, Node3D labels, string scene, float x, string label) where T : TeamEntity
    {
        var unit = GD.Load<PackedScene>(scene).Instantiate<T>();
        // Before AddChild: the team colour is applied in _Ready.
        unit.SetMembership(TEAM, true);
        unit.HoldFire = true;
        demo.SpawnEntity(unit, new Vector2(x, ROW_Z));
        if (label != null)
            Label(labels, unit, label);
        return unit;
    }

    /// <summary>A finished structure standing on its own, without the build site a crate would leave.</summary>
    private static TeamEntity SpawnStructure(CampainDemo demo, Node3D labels, string scene, float x, string label)
    {
        var structure = Spawn<TeamEntity>(demo, labels, scene, x, label);
        // After AddChild: the stages it swaps between are found in _Ready.
        ((IBuildable)structure).AddProgress(1f);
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

    private static void Label(Node3D labels, Node3D unit, string text)
    {
        var label = new Label3D
        {
            Text = text,
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            FontSize = 64,
            OutlineSize = 12,
            PixelSize = 0.04f,
            Modulate = new Color(1f, 0.85f, 0.8f),
            NoDepthTest = true,
        };
        labels.AddChild(label);
        label.GlobalPosition = unit.GlobalPosition + Vector3.Up * LABEL_HEIGHT;
    }
}
