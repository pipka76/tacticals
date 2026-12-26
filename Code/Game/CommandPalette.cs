namespace tacticals.Code.Game;

/// <summary>
/// The order bar at the bottom of the battle screen (drawn by BattleHud, run by Player). Every
/// command always has its own slot and number key, in the fixed order below, so a key never
/// changes meaning; those not every selected unit can take (TeamEntity.AddCommands) are dimmed.
/// Fire is the exception: a team-wide artillery order, lit while any of the team's guns is manned
/// whatever is selected (Player.UpdatePalette). So is Smoke: lit while any selected unit has one ready.
/// Waypoint is no order at all: always lit, it puts blue or red pins on the ground or the big map.
/// </summary>
public static class CommandPalette
{
    /// <summary>Most used first. Slot i is number key i+1, the tenth 0, the eleventh T (KeyOf).</summary>
    public static readonly CommandMode[] ORDER =
    {
        CommandMode.Move,
        CommandMode.Patrol,
        CommandMode.Board,
        CommandMode.Exit,
        CommandMode.Spot,
        CommandMode.Fire,
        CommandMode.Land,
        CommandMode.Deploy,
        CommandMode.Build,
        CommandMode.Smoke,
        CommandMode.Waypoint,
    };

    /// <summary>The keys command_1..command_N; one per entry of ORDER.</summary>
    public static int SlotCount => ORDER.Length;

    /// <summary>The key of a slot, as written on it.</summary>
    public static string KeyOf(int slot) => slot == 10 ? "T" : ((slot + 1) % 10).ToString();

    /// <summary>
    /// Shown greyed out and can't be armed until it has behaviour. Every command has some now;
    /// a new palette-only command goes here until it does.
    /// </summary>
    public static bool IsImplemented(CommandMode mode)
    {
        return true;
    }

    /// <summary>The key that gives the command while held, for the tooltip.</summary>
    public static string HeldKey(CommandMode mode)
    {
        return mode switch
        {
            CommandMode.Move => "Space",
            CommandMode.Patrol => "P",
            CommandMode.Board => "B",
            CommandMode.Exit => "X",
            CommandMode.Fire => "F",
            CommandMode.Build => "C",
            CommandMode.Smoke => "Q",
            _ => null,
        };
    }

    /// <summary>What can be given on the big map; the others need the battlefield itself.</summary>
    public static bool WorksOnMap(CommandMode mode) => IsRoute(mode) || mode == CommandMode.Waypoint;

    /// <summary>Move and Patrol collect clicks into a route and are sent when the command ends.</summary>
    public static bool IsRoute(CommandMode mode)
    {
        return mode is CommandMode.Move or CommandMode.Patrol;
    }
}
