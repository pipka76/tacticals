using Godot;
using System.Collections.Generic;
using System.Linq;
using tacticals.Code.Game;
using tacticals_api_server.Domain.Bots;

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

	/// <summary>How near a loose crate a soldier has to be to be the one who pulls it to its site: as for boarding.</summary>
	public const float CRATE_REACH = 5f;
	/// <summary>Allowance on it when the order is carried out: they may have moved while the player was placing.</summary>
	private const float CRATE_REACH_SLACK = 5f;

	/// <summary>The most points a route (move, patrol) may have, a player's or a bot's.</summary>
	public const int MAX_ROUTE_POINTS = 64;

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

	/// <summary>Every unit goes round <paramref name="points"/>, over and over, until another order.</summary>
	public void Patrol(TeamMembership team, IReadOnlyList<TeamEntity> units, IReadOnlyList<Vector2> points)
	{
		var paths = PathsOf(units);
		var route = points.ToArray();
		if (IsLocal)
			DoPatrol(team, paths, route);
		else
			RpcId(1, nameof(PatrolRpc), paths, route);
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

	/// <summary>The nearest of <paramref name="units"/> that is ready throws smoke at <paramref name="target"/>, whatever it is doing.</summary>
	public void Smoke(TeamMembership team, IReadOnlyList<TeamEntity> units, Vector3 target)
	{
		var paths = PathsOf(units);
		if (IsLocal)
			DoSmoke(team, paths, target);
		else
			RpcId(1, nameof(SmokeRpc), paths, target);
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

	/// <summary>
	/// <paramref name="builders"/> put up what is in <paramref name="crate"/> at <paramref name="position"/>,
	/// turned by <paramref name="yaw"/>; one of them pulls the crate there, unless someone already has it in tow.
	/// </summary>
	public void PlaceBuild(TeamMembership team, IReadOnlyList<TeamEntity> builders, Crate crate, Vector3 position, float yaw)
	{
		var paths = PathsOf(builders);
		var cratePath = PathOf(crate);
		if (IsLocal)
			DoPlaceBuild(team, paths, cratePath, position, yaw);
		else
			RpcId(1, nameof(PlaceBuildRpc), paths, cratePath, position, yaw);
	}

	/// <summary><paramref name="builders"/> go and work on a site that isn't finished.</summary>
	public void WorkOn(TeamMembership team, IReadOnlyList<TeamEntity> builders, BuildSite site)
	{
		var paths = PathsOf(builders);
		var sitePath = PathOf(site);
		if (IsLocal)
			DoWorkOn(team, paths, sitePath);
		else
			RpcId(1, nameof(WorkOnRpc), paths, sitePath);
	}

	/// <summary><paramref name="soldiers"/> each take a grenade from a supply crate.</summary>
	public void Arm(TeamMembership team, IReadOnlyList<TeamEntity> soldiers, Crate crate)
	{
		var paths = PathsOf(soldiers);
		var cratePath = PathOf(crate);
		if (IsLocal)
			DoArm(team, paths, cratePath);
		else
			RpcId(1, nameof(ArmRpc), paths, cratePath);
	}

	#endregion

	#region RPCs (game server)

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void MoveRpc(string[] paths, Vector2[] legs, Vector2[] ends)
	{
		if (TryGetSenderTeam(out var team) && IsValidRoute(legs) && ends.All(p => p.IsFinite()))
			DoMove(team, paths, legs, ends);
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void PatrolRpc(string[] paths, Vector2[] points)
	{
		if (TryGetSenderTeam(out var team) && IsValidRoute(points))
			DoPatrol(team, paths, points);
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
	private void SmokeRpc(string[] paths, Vector3 target)
	{
		if (TryGetSenderTeam(out var team) && target.IsFinite())
			DoSmoke(team, paths, target);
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

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void PlaceBuildRpc(string[] paths, string cratePath, Vector3 position, float yaw)
	{
		if (!TryGetSenderTeam(out var team) || !position.IsFinite() || !float.IsFinite(yaw))
			return;

		// On the ground, whatever height the client says.
		position.Y = Main3d.Current.Map.GetTerrainHeight(new Vector2(position.X, position.Z));
		DoPlaceBuild(team, paths, cratePath, position, yaw);
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void WorkOnRpc(string[] paths, string sitePath)
	{
		if (TryGetSenderTeam(out var team))
			DoWorkOn(team, paths, sitePath);
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void ArmRpc(string[] paths, string cratePath)
	{
		if (TryGetSenderTeam(out var team))
			DoArm(team, paths, cratePath);
	}

	/// <summary>A route from a client: not endless, and real places.</summary>
	private static bool IsValidRoute(Vector2[] points) =>
		points.Length <= MAX_ROUTE_POINTS && points.All(p => p.IsFinite());

	private bool TryGetSenderTeam(out TeamMembership team)
	{
		team = TeamMembership.NEUTRAL;
		if (!Multiplayer.IsServer())
			return false;

		// Before everyone has loaded, or after the end.
		if (BattleReferee.Current?.AcceptsOrders == false)
			return false;

		var sender = Multiplayer.GetRemoteSenderId();
		if (BattleNetwork.Current != null && BattleNetwork.Current.TryGetTeam(sender, out team))
			// A team whose base fell may still have soldiers, but nobody commands them any more.
			return BattleReferee.Current?.IsOut(team) != true;

		GD.PrintErr($"BattleCommands: order from peer {sender}, who has no team - ignored");
		return false;
	}

	#endregion

	#region Bots (game server)

	/// <summary>Room between the units of a bot's group where they form up: on foot, and with a vehicle among them.</summary>
	private const float BOT_SPACING = 3f;
	private const float BOT_VEHICLE_SPACING = 10f;

	/// <summary>
	/// Game server: an order from the Bot server for <paramref name="team"/>, under the same rules as
	/// a player's: only while orders count, and only for its own units. False if it makes no sense or
	/// comes at the wrong time.
	/// </summary>
	public bool CarryOut(TeamMembership team, BotOrder order)
	{
		if (!Multiplayer.IsServer() || BattleReferee.Current?.AcceptsOrders == false || BattleReferee.Current?.IsOut(team) == true)
			return false;
		if (order?.Points == null || order.Units == null || order.Points.Count > MAX_ROUTE_POINTS)
			return false;

		var points = order.Points.Select(p => new Vector2(p.X, p.Y)).ToArray();
		var size = Main3d.Current.Map?.WorldSize ?? Vector2.Zero;
		if (points.Any(p => !p.IsFinite() || p.X < 0 || p.Y < 0 || p.X >= size.X || p.Y >= size.Y))
			return false;
		if (order.Kind is not (BotOrderKind.Board or BotOrderKind.Arm or BotOrderKind.Build) && points.Length == 0)
			return false;

		// Units may have died, or a vehicle emptied, while the bot was thinking: those just drop out.
		var units = order.Units.Select(id => FindOwned(team, BotPath(id))).Where(u => u != null).Distinct().ToList();
		var paths = PathsOf(units);
		switch (order.Kind)
		{
			case BotOrderKind.Move:
				float spacing = units.All(u => u is Soldier) ? BOT_SPACING : BOT_VEHICLE_SPACING;
				DoMove(team, paths, points[..^1], GameUtils.BuildRingScatterSlots(points[^1], paths.Length, spacing).ToArray());
				return true;
			case BotOrderKind.Patrol:
				DoPatrol(team, paths, points);
				return true;
			case BotOrderKind.Board:
				DoBoard(team, paths, BotPath(order.Target));
				return true;
			case BotOrderKind.Exit:
				DoExit(team, paths, points[0]);
				return true;
			case BotOrderKind.Fire:
				var spot = new Vector3(points[0].X, Main3d.Current.Map.GetTerrainHeight(points[0]), points[0].Y);
				if (order.Units.Count == 0)
					DoFire(team, spot);
				// A player's order is always the whole team's; a bot can tell each gun its own target.
				foreach (var gun in units.OfType<Artillery>())
					gun.FireAt(spot);
				return true;
			case BotOrderKind.Spot:
				DoSpot(team, paths, points[0]);
				return true;
			case BotOrderKind.Arm:
				DoArm(team, paths, BotPath(order.Target));
				return true;
			case BotOrderKind.Deploy:
				DoDeploy(team, paths, points[0]);
				return true;
			case BotOrderKind.Land:
				DoLand(team, paths, points[0]);
				return true;
			case BotOrderKind.Build:
				return CarryOutBuild(team, paths, order.Target, points);
			default:
				return false;
		}
	}

	/// <summary>
	/// A bot knows the ground only roughly, so its structure goes to the first spot near the one it
	/// picked where it can stand, one with an open view ahead if there is any.
	/// </summary>
	private bool CarryOutBuild(TeamMembership team, string[] paths, string target, Vector2[] points)
	{
		if (FindNode<BuildSite>(SitePath(target)) is { } site)
		{
			DoWorkOn(team, paths, PathOf(site));
			return true;
		}
		if (Find(BotPath(target)) is not Crate crate || crate.IsQueuedForDeletion() || Crate.ContentScenePath(crate.Content) == null
			|| points.Length < 2 || points[0].IsEqualApprox(points[1]))
			return false;

		var ahead = (points[1] - points[0]).Normalized();
		float yaw = Mathf.Atan2(-ahead.X, -ahead.Y);
		Vector3? spot = null;
		foreach (var slot in GameUtils.BuildRingScatterSlots(points[0], BOT_BUILD_TRIES, BOT_SPACING))
		{
			var at = OnGround(slot);
			if (!CanStandAt(crate, new Transform3D(new Basis(Vector3.Up, yaw), at)))
				continue;
			spot ??= at;
			if (!Sight.CanSeePoint(crate, at + Vector3.Up * BOT_VIEW_HEIGHT, OnGround(slot + ahead * BOT_BUILD_VIEW) + Vector3.Up * BOT_VIEW_HEIGHT,
				new Godot.Collections.Array<Rid>()))
				continue;
			spot = at;
			break;
		}
		if (spot is not { } position)
			return false;
		DoPlaceBuild(team, paths, PathOf(crate), position, yaw);
		return true;
	}

	/// <summary>Spots tried for a bot's structure, BOT_SPACING apart, and how far ahead of it the view should be open.</summary>
	private const int BOT_BUILD_TRIES = 19;
	private const float BOT_BUILD_VIEW = 40f;
	private const float BOT_VIEW_HEIGHT = 1.5f;

	private static Vector3 OnGround(Vector2 at) => new(at.X, Main3d.Current.Map.GetTerrainHeight(at), at.Y);

	/// <summary>
	/// A bot names units by their node name; they all stand under the level's Entities. A structure
	/// goes by the name of its site.
	/// </summary>
	private static string BotPath(string id)
	{
		var path = SitePath(id);
		return FindNode<BuildSite>(path)?.Structure is TeamEntity structure ? PathOf(structure) : path;
	}

	private static string SitePath(string id) =>
		string.IsNullOrEmpty(id) || !id.All(char.IsLetterOrDigit) ? string.Empty : $"Entities/{id}";

	/// <summary>What a bot calls this unit or structure (BotPath the other way round).</summary>
	public static string BotIdOf(TeamEntity entity) => (BuildSite.FindFrom(entity) ?? (Node)entity).Name;

	/// <summary>The unit, crate or structure a bot means by <paramref name="id"/>, or null.</summary>
	public static TeamEntity FindForBot(string id) => Find(BotPath(id));

	#endregion

	#region Carrying out

	private void DoMove(TeamMembership team, string[] paths, Vector2[] legs, Vector2[] ends)
	{
		if (paths.Length != ends.Length)
			return;

		for (int i = 0; i < paths.Length; i++)
		{
			if (FindMovable(team, paths[i]) is not { } unit)
				continue;

			var route = new List<Vector2>(legs) { ends[i] };
			unit.MoveAlong(route);
		}
	}

	private void DoPatrol(TeamMembership team, string[] paths, Vector2[] points)
	{
		foreach (var path in paths)
			FindMovable(team, path)?.Patrol(points);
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

	private void DoSmoke(TeamMembership team, string[] paths, Vector3 target)
	{
		// Picked here rather than by the player: two quick clicks must not both pick the same one.
		var units = paths.Select(p => FindOwned(team, p)).Where(u => u != null);
		var thrower = SmokeScreens.Current.NearestReady(units, target);
		if (thrower != null)
			SmokeScreens.Current.Throw(team, thrower, target);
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

	private void DoPlaceBuild(TeamMembership team, string[] paths, string cratePath, Vector3 position, float yaw)
	{
		if (Find(cratePath) is not Crate crate || crate.IsQueuedForDeletion() || crate.IsStowed || crate.FallingFor.HasValue
			|| Crate.ContentScenePath(crate.Content) == null)
			return;

		var builders = FindSoldiers(team, paths);

		// Someone has to pull the crate to the site: whoever already is, else the nearest of them.
		var carrier = crate.Dragger as Soldier;
		if (carrier == null)
		{
			float best = CRATE_REACH + CRATE_REACH_SLACK;
			foreach (var builder in builders)
			{
				float dist = builder.GlobalPosition.DistanceTo(crate.GlobalPosition);
				if (dist > best)
					continue;
				best = dist;
				carrier = builder;
			}
		}
		if (carrier == null || !carrier.IsMemberOf(team))
			return;

		var transform = new Transform3D(new Basis(Vector3.Up, yaw), position);
		if (!CanStandAt(crate, transform))
			return;

		if (crate.Dragger == null && !crate.BoardPassenger(carrier))
			return;
		if (!builders.Contains(carrier))
			builders.Add(carrier);

		BuildSite site;
		if (Main3d.Current.Map is Plains plains)
			site = plains.SpawnBuildSite(crate.Content, team, transform);
		else
		{
			site = BuildSite.Planned(crate.Content, team);
			crate.GetParent().AddChild(site, true);
			site.GlobalTransform = transform;
		}
		if (site == null)
			return;

		site.Assign(crate);
		foreach (var builder in builders)
			builder.Build(site);
	}

	/// <summary>The player's preview was checked on their machine; the server's own ground has the last word.</summary>
	private static bool CanStandAt(Crate crate, Transform3D transform)
	{
		var probe = BuildSite.Preview(crate);
		crate.GetParent().AddChild(probe);
		probe.GlobalTransform = transform;
		bool placeable = probe.IsPlaceable();
		probe.Free();
		return placeable;
	}

	private void DoWorkOn(TeamMembership team, string[] paths, string sitePath)
	{
		// A structure going up takes anyone's work; a plan is its own team's alone.
		var site = FindNode<BuildSite>(sitePath);
		if (site == null || !site.IsCommitted || site.IsComplete || (!site.IsUnpacked && site.Team != team))
			return;

		foreach (var builder in FindSoldiers(team, paths))
			builder.Build(site);
	}

	private void DoArm(TeamMembership team, string[] paths, string cratePath)
	{
		if (Find(cratePath) is not Crate { IsSupply: true } crate)
			return;

		foreach (var soldier in FindSoldiers(team, paths))
			soldier.Arm(crate);
	}

	/// <summary>The team's soldiers among <paramref name="paths"/> who are on their own feet (or under a parachute).</summary>
	private static List<Soldier> FindSoldiers(TeamMembership team, string[] paths)
	{
		return paths.Select(p => FindOwned(team, p)).OfType<Soldier>()
			.Where(s => !s.IsInState(TeamEntityStates.TERMINATED) && !s.IsInState(TeamEntityStates.BOARDED))
			.Distinct().ToList();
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

	private static TeamEntity Find(string path) => FindNode<TeamEntity>(path);

	private static T FindNode<T>(string path) where T : Node
	{
		// Only below the level: a path from a client must not reach out of it.
		var level = Level;
		if (level == null || string.IsNullOrEmpty(path) || path.StartsWith("/") || path.Contains(".."))
			return null;

		return level.GetNodeOrNull<T>(path);
	}

	/// <summary>
	/// The team's unit if it can be sent anywhere: not dead, nor inside something - it may have got
	/// in while the player was still laying the route.
	/// </summary>
	private static MovableTeamEntity FindMovable(TeamMembership team, string path)
	{
		return FindOwned(team, path) is MovableTeamEntity unit
			&& !unit.IsInState(TeamEntityStates.TERMINATED) && !unit.IsInState(TeamEntityStates.BOARDED) ? unit : null;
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
