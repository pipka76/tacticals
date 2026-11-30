using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using tacticals.Code.Game;
using tacticals.Code.Maps;
using tacticals_api_server.Domain;

/// <summary>
/// ENet RPCs between the game server and the players, from PrepareForBattle into the battle.
/// Same node path on both sides (Main3d/BattleNetwork), so RPCs reach their counterpart.
///
/// Server (StartHosting, headless): generates the battle's map once, builds the level from it
/// (it simulates every unit) and sends the map to every verified player as they connect. It
/// collects each player's army (SubmitDeploy). Once every player has deployed, it gives each one
/// a slot (team + start corner), spawns the armies through the level's MultiplayerSpawner and
/// tells each player to begin. A player's client builds the level and answers LevelReady; only
/// then do the units become visible to that player (synchronizer visibility), so spawns never
/// reach a client before the level they go into exists.
/// Client: receives the map and progress (events for PrepareForBattle), builds the level on
/// BeginBattle, and goes back to the lobby if the server drops mid-battle.
/// </summary>
public partial class BattleNetwork : Node
{
	private const string MAP_SCENE = "res://Scenes/Maps/Plains.tscn";
	private const int MAP_SIZE = 100;
	/// <summary>Start corners sit this many blocks in from the map edges.</summary>
	private const int SPAWN_INSET_BLOCKS = 10;
	private const float SOLDIER_SPACING = 2f;
	private const float VEHICLE_SPACING = 10f;
	/// <summary>Vehicles park this far from the soldiers, towards the middle of the map.</summary>
	private const float VEHICLE_OFFSET = 25f;
	private const string SYNCHRONIZER = "ServerSynchronizer";
	// Building the level blocks a client's main thread for ~10s, and ENet drops a peer that hasn't
	// acknowledged for 5s by default - so until the level is up both sides wait longer for each
	// other. Then back to ENet's defaults, so a server that dies mid-battle is noticed quickly.
	private const int ENET_TIMEOUT_LIMIT = 32;
	private const int ENET_LOADING_TIMEOUT_MIN_MS = 30000;
	private const int ENET_LOADING_TIMEOUT_MAX_MS = 60000;
	private const int ENET_TIMEOUT_MIN_MS = 5000;
	private const int ENET_TIMEOUT_MAX_MS = 30000;

	private static readonly TeamMembership[] Teams = { TeamMembership.BLUE, TeamMembership.RED, TeamMembership.GREEN };

	public static BattleNetwork Current { get; internal set; }

	/// <summary>Client: the map arrived from the game server.</summary>
	public event Action<MapBlock[][]> MapReceived;
	/// <summary>Client: how many players have deployed, out of how many.</summary>
	public event Action<int, int> DeployProgressChanged;

	// Client: the map we got from the game server, built into the level on BeginBattle.
	private MapBlock[][] _map;
	// Client: in a battle (level built), so losing the server means going back to the lobby.
	private bool _inBattle;

	/// <summary>Server: one player's place in the battle.</summary>
	private class PlayerSlot
	{
		public long Peer;
		public Guid? Profile;
		public TeamMembership Team;
		public Vector2 Spawn;
		public bool LevelReady;
	}

	// Server state.
	private MapBlock[][] _hostMap;
	private byte[] _packedMap;
	// Profiles in the battle, from the API; null when started by hand (wait for whoever is connected).
	private HashSet<Guid> _expectedPlayers;
	// The battle's profiles in the API's order, for a stable slot order. Empty when started by hand.
	private List<Guid> _profileOrder = new();
	// Profile behind each connected peer. Kept here because ServerAuth may forget a peer
	// before our PeerDisconnected handler runs. Missing when started by hand.
	private readonly Dictionary<long, Guid> _peerProfiles = new();
	// Deployed armies by ENet peer; a peer that disconnects is dropped from it.
	private readonly Dictionary<long, ArmySetup> _deployed = new();
	private bool _battleBegun;
	// Slots of connected players, by ENet peer.
	private readonly Dictionary<long, PlayerSlot> _slots = new();
	// Every slot handed out, by profile: a player reconnecting gets theirs back.
	private readonly Dictionary<Guid, PlayerSlot> _slotsByProfile = new();
	private int _slotCount;
	private int _unitCounter;

	public override void _Ready()
	{
		Current = this;
		Multiplayer.ServerDisconnected += OnServerDisconnected;
		Multiplayer.ConnectedToServer += () => SetLoadingTimeout(1, true);
	}

	private void SetLoadingTimeout(long peerId, bool loading)
	{
		if (Multiplayer.MultiplayerPeer is ENetMultiplayerPeer enet)
			enet.GetPeer((int)peerId)?.SetTimeout(ENET_TIMEOUT_LIMIT,
				loading ? ENET_LOADING_TIMEOUT_MIN_MS : ENET_TIMEOUT_MIN_MS,
				loading ? ENET_LOADING_TIMEOUT_MAX_MS : ENET_TIMEOUT_MAX_MS);
	}

	#region Server

	/// <summary>Dedicated server only (Main3d, before the ENet server starts).</summary>
	public void StartHosting()
	{
		_hostMap = new MapGenerator(MAP_SIZE, MAP_SIZE).GenerateMap(new FlowFieldManager());
		_packedMap = MapGenerator.Pack(_hostMap);
		GD.Print($"BattleNetwork: map generated ({_packedMap.Length / 1024} KiB packed)");

		// Deferred: we are inside Main3d._Ready. Still runs before Main3d's deferred StartServer,
		// so the level is up before the first player can connect.
		CallDeferred(nameof(BuildServerLevel));

		Multiplayer.PeerConnected += OnPeerConnected;
		Multiplayer.PeerDisconnected += OnPeerDisconnected;
		LoadExpectedPlayers();
	}

	private void BuildServerLevel()
	{
		Main3d.Current.StartGame(MAP_SCENE, _hostMap);
		GD.Print("BattleNetwork: level built");
	}

	private async void LoadExpectedPlayers()
	{
		var battleId = ServerLifecycle.Current?.BattleId ?? Guid.Empty;
		if (!ServerApi.IsConfigured || battleId == Guid.Empty)
			return;

		try
		{
			var result = await ServerApi.SendAsync(HttpMethod.Get, $"battle/get?id={battleId}", null);
			if (result.StatusCode != HttpStatusCode.OK)
			{
				GD.PrintErr($"BattleNetwork: battle/get failed: {result.StatusCode}");
				return;
			}

			var battle = await result.Content.ReadFromJsonAsync<Battle>(ServerApi.JsonOptions);
			_profileOrder = battle?.Peers.Select(p => p.Id).ToList() ?? new List<Guid>();
			_expectedPlayers = _profileOrder.ToHashSet();
			GD.Print($"BattleNetwork: expecting {_expectedPlayers.Count} players");
			CheckAllDeployed();
		}
		catch (Exception e)
		{
			// Fall back to waiting for whoever is connected.
			GD.PrintErr($"BattleNetwork: battle/get failed: {e.Message}");
		}
	}

	private void OnPeerConnected(long peerId)
	{
		SetLoadingTimeout(peerId, true);
		var identity = ServerAuth.Current?.GetIdentity(peerId);
		if (identity != null)
			_peerProfiles[peerId] = identity.ProfileId;

		RpcId(peerId, nameof(ReceiveMap), _packedMap);

		if (!_battleBegun)
		{
			BroadcastProgress();
			return;
		}

		// Joining a battle under way: back into their old slot, or a new one with no army.
		PlayerSlot slot = null;
		if (identity != null && _slotsByProfile.TryGetValue(identity.ProfileId, out slot))
			slot.Peer = peerId;
		else
			slot = NewSlot(peerId, identity?.ProfileId);

		slot.LevelReady = false;
		_slots[peerId] = slot;
		GD.Print($"BattleNetwork: peer {peerId} joins the battle under way as {slot.Team}");
		RpcId(peerId, nameof(BeginBattle), (int)slot.Team, slot.Spawn);
	}

	private void OnPeerDisconnected(long peerId)
	{
		// A player who left during PrepareForBattle no longer holds the others up.
		if (_peerProfiles.Remove(peerId, out var profileId) && !_battleBegun)
			_expectedPlayers?.Remove(profileId);

		_deployed.Remove(peerId);
		// Their units stay; the slot stays in _slotsByProfile for a reconnect.
		_slots.Remove(peerId);
		if (!_battleBegun)
		{
			BroadcastProgress();
			CheckAllDeployed();
		}
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void SubmitDeploy(string armySetup)
	{
		if (!Multiplayer.IsServer() || _battleBegun)
			return;

		var peerId = Multiplayer.GetRemoteSenderId();
		var army = JsonSerializer.Deserialize<ArmySetup>(armySetup);
		_deployed[peerId] = army;
		var name = ServerAuth.Current?.GetIdentity(peerId)?.Name ?? peerId.ToString();
		GD.Print($"BattleNetwork: {name} deployed {armySetup}");

		BroadcastProgress();
		CheckAllDeployed();
	}

	private (int Deployed, int Expected) GetProgress()
	{
		var connected = Multiplayer.GetPeers();
		if (_expectedPlayers == null)
			return (_deployed.Count, connected.Length);

		var deployedProfiles = _deployed.Keys
			.Where(_peerProfiles.ContainsKey)
			.Select(p => _peerProfiles[p])
			.Where(_expectedPlayers.Contains)
			.Distinct()
			.Count();
		return (deployedProfiles, _expectedPlayers.Count);
	}

	private void BroadcastProgress()
	{
		var (deployed, expected) = GetProgress();
		Rpc(nameof(DeployProgress), deployed, expected);
	}

	private void CheckAllDeployed()
	{
		var (deployed, expected) = GetProgress();
		if (_battleBegun || expected == 0 || deployed < expected)
			return;

		if (Main3d.Current.Map is not Plains)
		{
			GD.PrintErr("BattleNetwork: everyone deployed but the level isn't built");
			return;
		}

		_battleBegun = true;
		GD.Print($"BattleNetwork: all {expected} players deployed, beginning the battle");

		// Stable order: as the API lists the players, then by peer for anyone it doesn't.
		var order = _deployed.Keys
			.OrderBy(peer => _peerProfiles.TryGetValue(peer, out var profile) && _profileOrder.Contains(profile)
				? _profileOrder.IndexOf(profile)
				: int.MaxValue)
			.ThenBy(peer => peer)
			.ToList();

		foreach (var peer in order)
		{
			var slot = NewSlot(peer, _peerProfiles.TryGetValue(peer, out var profile) ? profile : null);
			_slots[peer] = slot;
			SpawnArmy(slot, _deployed[peer]);
			RpcId(peer, nameof(BeginBattle), (int)slot.Team, slot.Spawn);
		}
	}

	private PlayerSlot NewSlot(long peer, Guid? profile)
	{
		int index = _slotCount++;
		if (index >= Teams.Length)
			GD.PrintErr($"BattleNetwork: only {Teams.Length} teams, player {index + 1} shares one");

		var slot = new PlayerSlot
		{
			Peer = peer,
			Profile = profile,
			Team = Teams[index % Teams.Length],
			Spawn = SpawnPoint(index),
		};
		if (profile.HasValue)
			_slotsByProfile[profile.Value] = slot;

		GD.Print($"BattleNetwork: slot {index}: peer {peer} plays {slot.Team} from {slot.Spawn}");
		return slot;
	}

	/// <summary>A map corner per slot - opposite corners first - on ground units can stand on.</summary>
	private Vector2 SpawnPoint(int index)
	{
		float width = _hostMap.Length * MapConstants.BLOCK_SIZE;
		float height = _hostMap[0].Length * MapConstants.BLOCK_SIZE;
		float inset = SPAWN_INSET_BLOCKS * MapConstants.BLOCK_SIZE;
		var corners = new[]
		{
			new Vector2(inset, inset),
			new Vector2(width - inset, height - inset),
			new Vector2(width - inset, inset),
			new Vector2(inset, height - inset),
		};
		return NearestPassable(corners[index % corners.Length]);
	}

	/// <summary>Nearest cell ground units can stand on, not counting rivers (passable, but down in the riverbed).</summary>
	private Vector2 NearestPassable(Vector2 point)
	{
		var field = Main3d.Current.Map?.PathField;
		if (field == null)
			return point;

		var start = field.WorldToCell(point);
		const int MAX_RADIUS = 20;
		for (int r = 0; r <= MAX_RADIUS; r++)
		{
			for (int dx = -r; dx <= r; dx++)
			{
				for (int dy = -r; dy <= r; dy++)
				{
					// Only the ring at distance r; the inside was searched already.
					if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r)
						continue;

					var cell = new Vector2I(start.X + dx, start.Y + dy);
					if (!field.IsPassable(cell, MovementDomain.Ground))
						continue;

					var world = field.CellToWorldCenter(cell);
					int bx = (int)(world.X / MapConstants.BLOCK_SIZE), by = (int)(world.Y / MapConstants.BLOCK_SIZE);
					if (bx < 0 || by < 0 || bx >= _hostMap.Length || by >= _hostMap[0].Length || _hostMap[bx][by].BlockType == MapBlockType.RIVER)
						continue;

					return world;
				}
			}
		}

		return point;
	}

	private void SpawnArmy(PlayerSlot slot, ArmySetup army)
	{
		var level = (Plains)Main3d.Current.Map;

		foreach (var pos in GameUtils.BuildRingScatterSlots(slot.Spawn, army.SoldierCount, SOLDIER_SPACING))
			level.SpawnNetworkUnit(Plains.UNIT_SOLDIER, slot.Team, pos, NextUnitName());

		// Vehicles come empty, as offline: neutral until the player's soldiers get in, but owned by
		// the player's team (parked on its map, hostile to the others).
		var vehicles = Enumerable.Repeat(Plains.UNIT_TANK, army.TankCount)
			.Concat(Enumerable.Repeat(Plains.UNIT_HELI, army.HeliCount))
			.Concat(Enumerable.Repeat(Plains.UNIT_ARTILLERY, army.ArtiCount))
			.ToList();
		var middle = new Vector2(_hostMap.Length, _hostMap[0].Length) * MapConstants.BLOCK_SIZE / 2f;
		var park = NearestPassable(slot.Spawn + (middle - slot.Spawn).Normalized() * VEHICLE_OFFSET);
		var spots = GameUtils.BuildRingScatterSlots(park, vehicles.Count, VEHICLE_SPACING);
		for (int i = 0; i < vehicles.Count; i++)
			level.SpawnNetworkUnit(vehicles[i], TeamMembership.NEUTRAL, spots[i], NextUnitName(), slot.Team);

		if (army.MotoBikeCount > 0 || army.TruckCount > 0)
			GD.Print($"BattleNetwork: {army.MotoBikeCount} motorbikes and {army.TruckCount} trucks skipped - no such units yet");

		GD.Print($"BattleNetwork: spawned {army.SoldierCount} soldiers and {vehicles.Count} vehicles for {slot.Team}");
	}

	private string NextUnitName() => $"Unit{_unitCounter++}";

	/// <summary>
	/// Server: a unit is being spawned (Plains' spawn function, before it enters the tree). It is
	/// replicated only to players whose level is built - the rest get it on LevelReady.
	/// </summary>
	public void OnServerUnitCreated(TeamEntity unit)
	{
		var sync = unit.GetNodeOrNull<MultiplayerSynchronizer>(SYNCHRONIZER);
		if (sync == null)
			return;

		sync.PublicVisibility = false;
		foreach (var slot in _slots.Values.Where(s => s.LevelReady))
			sync.SetVisibilityFor((int)slot.Peer, true);
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void LevelReady()
	{
		if (!Multiplayer.IsServer())
			return;

		var peer = Multiplayer.GetRemoteSenderId();
		if (!_slots.TryGetValue(peer, out var slot))
			return;

		slot.LevelReady = true;
		SetLoadingTimeout(peer, false);
		var units = Main3d.Current.Map?.GetEntities() ?? Enumerable.Empty<TeamEntity>();
		int count = 0;
		foreach (var unit in units)
		{
			var sync = unit.GetNodeOrNull<MultiplayerSynchronizer>(SYNCHRONIZER);
			if (sync == null)
				continue;
			sync.SetVisibilityFor((int)peer, true);
			count++;
		}
		GD.Print($"BattleNetwork: peer {peer} has the level, sending {count} units");
	}

	/// <summary>Server: every player whose level is built, with the team they command.</summary>
	public IEnumerable<(long Peer, TeamMembership Team)> ReadyPlayers()
	{
		foreach (var slot in _slots.Values)
			if (slot.LevelReady)
				yield return (slot.Peer, slot.Team);
	}

	/// <summary>Server: the team ENet peer <paramref name="peer"/> commands, if they are in the battle.</summary>
	public bool TryGetTeam(long peer, out TeamMembership team)
	{
		if (_slots.TryGetValue(peer, out var slot))
		{
			team = slot.Team;
			return true;
		}

		team = TeamMembership.NEUTRAL;
		return false;
	}

	#endregion

	#region Client

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void ReceiveMap(byte[] packedMap)
	{
		_map = MapGenerator.Unpack(packedMap);
		GD.Print($"BattleNetwork: map received ({packedMap.Length / 1024} KiB packed)");
		MapReceived?.Invoke(_map);
	}

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void DeployProgress(int deployed, int expected)
	{
		DeployProgressChanged?.Invoke(deployed, expected);
	}

	/// <summary>Client: sends our army to the game server; the battle begins once everyone has.</summary>
	public void Deploy(ArmySetup army)
	{
		RpcId(1, nameof(SubmitDeploy), JsonSerializer.Serialize(army));
	}

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void BeginBattle(int team, Vector2 spawn)
	{
		if (_map == null)
		{
			GD.PrintErr("BattleNetwork: BeginBattle before the map arrived");
			return;
		}

		Main3d.Current.HideMenus();
		var started = Time.GetTicksMsec();
		var level = Main3d.Current.StartGame(MAP_SCENE, _map);
		GD.Print($"BattleNetwork: level built in {Time.GetTicksMsec() - started} ms");
		var player = level.SpawnPlayer(spawn, (TeamMembership)team);
		// The server doesn't run a Player: orders reach it through BattleCommands. Keep the
		// input to ourselves rather than syncing it to a node the server doesn't have.
		player.GetNode<MultiplayerSynchronizer>("PlayerInput").PublicVisibility = false;
		_inBattle = true;
		GD.Print($"BattleNetwork: battle begins, playing {(TeamMembership)team} from {spawn}");

		// Now the units have somewhere to go.
		SetLoadingTimeout(1, false);
		RpcId(1, nameof(LevelReady));
	}

	private void OnServerDisconnected()
	{
		// During PrepareForBattle the menu handles it.
		if (!_inBattle)
			return;

		_inBattle = false;
		_map = null;
		GD.Print("BattleNetwork: lost the game server mid-battle");
		Main3d.Current.EndGame();
		Main3d.Current.LeaveServer();
		Main3d.Current.Session.LeaveBattle();

		var context = new NavigateContext();
		context.Metadata.Add(LobbyMenu.MESSAGE_META, "Lost the connection to the game server.");
		Main3d.Current.NavigateTo(Main3d.NAVIGATE_TARGET.LOBBYMENU, context);
	}

	#endregion
}
