using System;

/// <summary>
/// Client-side state of the battle the player is heading into, shared by the menus from
/// StartMenu through PrepareForBattle (Main3d.Current.Session).
/// </summary>
public class ClientSession
{
	/// <summary>Battle we created or joined; Guid.Empty while not in one.</summary>
	public Guid BattleId { get; set; }

	/// <summary>We registered the battle, so we're the one who starts it.</summary>
	public bool IsOwner { get; set; }

	/// <summary>We only watch the bots fight (BattleMenu's Watch): no army to pick.</summary>
	public bool IsSpectator { get; set; }

	/// <summary>The last army picked in PrepareForBattle, pre-filled there next time (ArmyGrid.GetLayout).</summary>
	public string ArmyLayout { get; set; }

	/// <summary>
	/// The offline Demo is being started with an army picked in PrepareForBattle: Player skips its
	/// test soldiers (the enemies still come). Set only while the Demo's player is spawned.
	/// </summary>
	public bool DemoArmyPicked { get; set; }

	public void LeaveBattle()
	{
		BattleId = Guid.Empty;
		IsOwner = false;
		IsSpectator = false;
	}
}
