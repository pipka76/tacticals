namespace tacticals.Code.Game;

/// <summary>
/// What a crate unpacks into once it is built. The crate carries its payload with it, so no call
/// site has to assume what is inside.
/// </summary>
public enum CrateContent
{
    SMALL_TOWER,
    BROWNING_TURRET,
    /// <summary>Not a structure: a soldier who works the crate is handed a grenade, a few times over (see <see cref="Crate.Charges"/>).</summary>
    GRENADES,
    /// <summary>Short sandbag walls: one crate puts up <see cref="Crate.Charges"/> of them, one site at a time.</summary>
    SANDBAGS,
    /// <summary>Trenches, dug slowly: one crate is <see cref="Crate.Charges"/> of them, one site at a time.</summary>
    TRENCH,
    /// <summary>Not a structure: a single rocket, for the soldier who works the crate, against a tank or a heli.</summary>
    ROCKETS
}
