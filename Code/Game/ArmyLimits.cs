using System.Linq;

/// <summary>
/// How big an army a player may bring: what fits the army grid. The one place for the numbers - the
/// grid (ArmyGrid) is built from them, and the game server checks every army it is sent against them
/// (BattleNetwork.SubmitDeploy), since a modified client can send anything.
/// </summary>
public static class ArmyLimits
{
	public const int GRID_ROWS = 3;
	public const int GRID_COLS = 10;

	// Grid cells each takes: 1 = 1x1, 2 = 2x1 (lying), 4 = 2x2.
	public const int SOLDIER_CELLS = 1;
	public const int CRATE_CELLS = 1;
	/// <summary>The rocket in it takes out a tank or a heli by itself, so it costs more room than other crates.</summary>
	public const int ROCKET_CRATE_CELLS = 2;
	public const int HELI_CELLS = 2;
	public const int TANK_CELLS = 4;
	public const int ARTILLERY_CELLS = 4;

	/// <summary>2x2 units that fit side by side and on top of each other, whatever else is brought.</summary>
	private const int MAX_BIG_UNITS = (GRID_ROWS / 2) * (GRID_COLS / 2);

	/// <summary>
	/// Why no army grid could have produced <paramref name="army"/>, or null if it is allowed. The
	/// cells alone aren't enough: 7 tanks take 28 of the 30, but only 5 can be placed. With the big ones
	/// side by side everything smaller can fill the rest, so these two checks are exact.
	/// </summary>
	public static string Violation(ArmySetup army)
	{
		if (army == null)
			return "no army";

		int[] crates =
		{
			army.TowerCrateCount, army.TurretCrateCount, army.GrenadeCrateCount,
			army.SandbagCrateCount, army.TrenchCrateCount,
		};
		int[] units =
		{
			army.SoldierCount, army.TankCount, army.HeliCount, army.ArtiCount, army.RocketCrateCount,
		};
		// Before adding up: a negative count would make room for more of something else.
		if (units.Concat(crates).Any(count => count < 0))
			return "a negative count";
		if (army.MotoBikeCount != 0 || army.TruckCount != 0)
			return "units that can't be picked";

		// Long: the counts can be anything up to int.MaxValue.
		long big = (long)army.TankCount + army.ArtiCount;
		if (big > MAX_BIG_UNITS)
			return $"{big} tanks and artillery, at most {MAX_BIG_UNITS} fit";

		long cells = (long)army.SoldierCount * SOLDIER_CELLS
			+ (long)army.TankCount * TANK_CELLS
			+ (long)army.HeliCount * HELI_CELLS
			+ (long)army.ArtiCount * ARTILLERY_CELLS
			+ (long)army.RocketCrateCount * ROCKET_CRATE_CELLS
			+ crates.Sum(count => (long)count * CRATE_CELLS);
		if (cells > GRID_ROWS * GRID_COLS)
			return $"{cells} cells, at most {GRID_ROWS * GRID_COLS} fit";

		return null;
	}
}
