using Godot;
using System.Collections.Generic;
using System.Linq;
using tacticals.Code.Game;

/// <summary>
/// The player's orders to their units. Offline (and on the game server) an order is carried out
/// right away; on a network client it goes to the game server, which simulates every unit, as an
/// RPC. The server only carries out an order for units of the sender's team (BattleNetwork knows
/// which team each peer plays).
///
/// Units are named by their path from the level root. Network units get the same name on every
/// peer (Plains.SpawnNetworkUnit), so the path finds the same unit on the server.
/// Added by Main3d under itself on both sides, so the RPCs reach their counterpart.
/// </summary>
public partial class BattleCommands : Node
{
	public static BattleCommands Current { get; private set; }

	public override void _Ready()
	{
		Current = this;
	}

	// Offline the local peer is the server too.
	private bool IsLocal => Multiplayer.IsServer();

	#region Orders

	/// <summary>Each unit walks <paramref name="sharedLegs"/>, then on to its own slot (same index as the unit).</summary>
	public void Move(TeamMembership team, IReadOnlyList<TeamEntity> units, IReadOnlyList<Vector2> sharedLegs, IReadOnlyList<Vector2> slots)
	{
		var paths = PathsOf(units);
		var legs = sharedLegs.ToArray();
		var ends = slots.ToArray();
		if (IsLocal)
			DoMove(team, paths, legs, ends);
		else
			RpcId(1, nameof(MoveRpc), paths, legs, ends);
	}

	public void AddPatrolCheckpoint(TeamMembership team, IReadOnlyList<TeamEntity> units, Vector3 point)
	{
		var paths = PathsOf(units);
		if (IsLocal)
			DoAddPatrolCheckpoint(team, paths, point);
		else
			RpcId(1, nameof(AddPatrolCheckpointRpc), paths, point);
	}

	public void BeginPatrol(TeamMembership team, IReadOnlyList<TeamEntity> units)
	{
		var paths = PathsOf(units);
		if (IsLocal)
			DoBeginPatrol(team, paths);
		else
			RpcId(1, nameof(BeginPatrolRpc), paths);
	}

	/// <summary>
	/// <paramref name="units"/> get into <paramref name="target"/>: soldiers walk up to it first if
	/// it is out of reach, anything else only from within reach.
	/// </summary>
	public void Board(TeamMembership team, IReadOnlyList<TeamEntity> units, TeamEntity target)
	{
		var paths = PathsOf(units);
		var targetPath = PathOf(target);
		if (IsLocal)
			DoBoard(team, paths, targetPath);
		else
			RpcId(1, nameof(BoardRpc), paths, targetPath);
	}

	/// <summary>Whoever is inside <paramref name="carriers"/> gets out towards <paramref name="whereTo"/>.</summary>
	public void Exit(TeamMembership team, IReadOnlyList<TeamEntity> carriers, Vector2 whereTo)
	{
		var paths = PathsOf(carriers);
		if (IsLocal)
			DoExit(team, paths, whereTo);
		else
			RpcId(1, nameof(ExitRpc), paths, whereTo);
	}

	/// <summary>Every crewed gun of the team in range shells <paramref name="target"/>.</summary>
	public void Fire(TeamMembership team, Vector3 target)
	{
		if (IsLocal)
			DoFire(team, target);
		else
			RpcId(1, nameof(FireRpc), target);
	}

	/// <summary>The soldiers of <paramref name="units"/> stop and watch towards <paramref name="point"/>.</summary>
	public void Spot(TeamMembership team, IReadOnlyList<TeamEntity> units, Vector2 point)
	{
		var paths = PathsOf(units);
		if (IsLocal)
			DoSpot(team, paths, point);
		else
			RpcId(1, nameof(SpotRpc), paths, point);
	}

	/// <summary>The vehicles of <paramref name="units"/> go to <paramref name="point"/> and let out everyone beyond their crew.</summary>
	public void Deploy(TeamMembership team, IReadOnlyList<TeamEntity> units, Vector2 point)
	{
		var paths = PathsOf(units);
		if (IsLocal)
			DoDeploy(team, paths, point);
		else
			RpcId(1, nameof(DeployRpc), paths, point);
	}

	/// <summary>The aircraft of <paramref name="units"/> fly to <paramref name="point"/> and land there, everyone staying in.</summary>
	public void Land(TeamMembership team, IReadOnlyList<TeamEntity> units, Vector2 point)
	{
		var paths = PathsOf(units);
		if (IsLocal)
			DoLand(team, paths, point);
		else
			RpcId(1, nameof(LandRpc), paths, point);
	}

	#endregion

	#region RPCs (game server)

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void MoveRpc(string[] paths, Vector2[] legs, Vector2[] ends)
	{
		if (TryGetSenderTeam(out var team))
			DoMove(team, paths, legs, ends);
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void AddPatrolCheckpointRpc(string[] paths, Vector3 point)
	{
		if (TryGetSenderTeam(out var team))
			DoAddPatrolCheckpoint(team, paths, point);
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void BeginPatrolRpc(string[] paths)
	{
		if (TryGetSenderTeam(out var team))
			DoBeginPatrol(team, paths);
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void BoardRpc(string[] paths, string targetPath)
	{
		if (TryGetSenderTeam(out var team))
			DoBoard(team, paths, targetPath);
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void ExitRpc(string[] paths, Vector2 whereTo)
	{
		if (TryGetSenderTeam(out var team))
			DoExit(team, paths, whereTo);
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void FireRpc(Vector3 target)
	{
		if (TryGetSenderTeam(out var team))
			DoFire(team, target);
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void SpotRpc(string[] paths, Vector2 point)
	{
		if (TryGetSenderTeam(out var team))
			DoSpot(team, paths, point);
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void DeployRpc(string[] paths, Vector2 point)
	{
		if (TryGetSenderTeam(out var team))
			DoDeploy(team, paths, point);
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void LandRpc(string[] paths, Vector2 point)
	{
		if (TryGetSenderTeam(out var team))
			DoLand(team, paths, point);
	}

	private bool TryGetSenderTeam(out TeamMembership team)
	{
		team = TeamMembership.NEUTRAL;
		if (!Multiplayer.IsServer())
			return false;

		var sender = Multiplayer.GetRemoteSenderId();
		if (BattleNetwork.Current != null && BattleNetwork.Current.TryGetTeam(sender, out team))
			return true;

		GD.PrintErr($"BattleCommands: order from peer {sender}, who has no team - ignored");
		return false;
	}

	#endregion

	#region Carrying out

	private void DoMove(TeamMembership team, string[] paths, Vector2[] legs, Vector2[] ends)
	{
		if (paths.Length != ends.Length)
			return;

		for (int i = 0; i < paths.Length; i++)
		{
			if (FindOwned(team, paths[i]) is not MovableTeamEntity unit)
				continue;

			var route = new List<Vector2>(legs) { ends[i] };
			unit.MoveAlong(route);
		}
	}

	private void DoAddPatrolCheckpoint(TeamMembership team, string[] paths, Vector3 point)
	{
		foreach (var path in paths)
			(FindOwned(team, path) as MovableTeamEntity)?.AddPatrolCheckpoint(point);
	}

	private void DoBeginPatrol(TeamMembership team, string[] paths)
	{
		foreach (var path in paths)
			(FindOwned(team, path) as MovableTeamEntity)?.OnBeginPatrol();
	}

	private void DoBoard(TeamMembership team, string[] paths, string targetPath)
	{
		// Any team's: an empty vehicle takes anyone, BoardPassenger turns away the rest.
		var target = Find(targetPath);
		if (target is not IPassengers)
			return;

		foreach (var path in paths)
		{
			var unit = FindOwned(team, path);
			if (unit == null || unit == target)
				continue;

			if (unit is Soldier soldier)
				soldier.GetInto(target);
			else
				unit.TryBoard(target);
		}
	}

	private void DoExit(TeamMembership team, string[] paths, Vector2 whereTo)
	{
		foreach (var path in paths)
		{
			var carrier = FindOwned(team, path);
			if (carrier is IPassengers)
				carrier.OrderExit(whereTo);
		}
	}

	private void DoFire(TeamMembership team, Vector3 target)
	{
		var map = Main3d.Current?.Map;
		if (map == null)
			return;

		foreach (var entity in map.GetEntities(team))
		{
			if (entity is Artillery gun)
				gun.FireAt(target);
		}
	}

	private void DoSpot(TeamMembership team, string[] paths, Vector2 point)
	{
		foreach (var path in paths)
			(FindOwned(team, path) as Soldier)?.SpotAt(point);
	}

	private void DoDeploy(TeamMembership team, string[] paths, Vector2 point)
	{
		foreach (var path in paths)
			FindOwned(team, path)?.OrderDeploy(point);
	}

	private void DoLand(TeamMembership team, string[] paths, Vector2 point)
	{
		foreach (var path in paths)
			FindOwned(team, path)?.OrderLand(point);
	}

	#endregion

	#region Naming units

	private static Node Level => Main3d.Current?.Map as Node;

	private static string PathOf(Node node)
	{
		var level = Level;
		return level == null || node == null ? string.Empty : level.GetPathTo(node).ToString();
	}

	private static string[] PathsOf(IEnumerable<TeamEntity> units)
	{
		return units.Select(PathOf).Where(p => p.Length > 0).ToArray();
	}

	private static TeamEntity Find(string path)
	{
		// Only below the level: a path from a client must not reach out of it.
		var level = Level;
		if (level == null || string.IsNullOrEmpty(path) || path.StartsWith("/") || path.Contains(".."))
			return null;

		return level.GetNodeOrNull<TeamEntity>(path);
	}

	private static TeamEntity FindOwned(TeamMembership team, string path)
	{
		var unit = Find(path);
		if (unit == null || !unit.IsMemberOf(team))
			return null;
		return unit;
	}

	#endregion
}
