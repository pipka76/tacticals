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
/// a slot (team + start point), spawns the armies through the level's MultiplayerSpawner and
/// tells each player to begin. A player's client builds the level and answers LevelReady; only
/// then do the units become visible to that player (synchronizer visibility), so spawns never
/// reach a client before the level they go into exists.
/// Client: receives the map and progress (events for PrepareForBattle), builds the level on
/// BeginBattle, and goes back to the lobby if the server drops mid-battle.
/// </summary>
public partial class BattleNetwork : Node
{
	private const string MAP_SCENE = "res://Scenes/Maps/Plains.tscn";
	/// <summary>Blocks along each side of a battle's map, unless the server is started with --map-size=N.</summary>
	private const int MAP_SIZE = 100;
	private const string MAP_SIZE_ARG = "--map-size=";
	/// <summary>Smaller than this the bases (MapConstants.SPAWN_INSET_BLOCKS in from the edges) get too close together.</summary>
	private const int MIN_MAP_SIZE = 40;
	private const int MAX_MAP_SIZE = 100;
	/// <summary>How many will play: the map is made, bases and all, before anyone connects (MapGenerator.StartPoints). The API passes it.</summary>
	private const string PLAYERS_ARG = "--players=";
	private const string BOTS_ARG = "--bots=";
	/// <summary>Started by hand: the battle waits for someone to watch it (Spectating).</summary>
	private const string WAIT_SPECTATOR_ARG = "--wait-spectator";
	public const string SYNCHRONIZER = "ServerSynchronizer";
	// Building the level and drawing its first frame block a client's main thread for ~10s, much longer
	// on a slow machine (as long as BattleReferee.LOAD_TIMEOUT waits for it), and ENet drops a peer that hasn't
	// acknowledged for 5s by default - so until the level is up both sides wait longer for each
	// other. Then back to ENet's defaults, so a server that dies mid-battle is noticed quickly.
	private const int ENET_TIMEOUT_LIMIT = 32;
	private const int ENET_LOADING_TIMEOUT_MIN_MS = 90000;
	private const int ENET_LOADING_TIMEOUT_MAX_MS = 120000;
	private const int ENET_TIMEOUT_MIN_MS = 5000;
	private const int ENET_TIMEOUT_MAX_MS = 30000;
	/// <summary>Frames of the new level a client gets through before it says it is ready.</summary>
	private const int LEVEL_READY_FRAMES = 3;

	private static readonly TeamMembership[] Teams = { TeamMembership.BLUE, TeamMembership.RED, TeamMembership.GREEN, TeamMembership.YELLOW };

	public static BattleNetwork Current { get; internal set; }

	/// <summary>Client: the map arrived from the game server.</summary>
	public event Action<MapBlock[][]> MapReceived;
	/// <summary>Client: how many players have deployed, out of how many.</summary>
	public event Action<int, int> DeployProgressChanged;

	// Client: the map we got from the game server, built into the level on BeginBattle.
	private MapBlock[][] _map;
	// Client: in a battle (level built), so losing the server means going back to the lobby.
	private bool _inBattle;
	// Client: the players' bases as the server last sent them (ReceiveBases), flagged on the level.
	private readonly List<TeamBase> _bases = new();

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
	private Vector2[] _startPoints;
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
	/// <summary>The battle's bots by profile id (BotClient plays them), with their army once they have one.</summary>
	private readonly Dictionary<Guid, ArmySetup> _bots = new();
	private bool _battleBegun;
	/// <summary>Server: the bots wait until someone is here to watch them.</summary>
	private bool _waitForSpectator;
	// Slots of connected players, by ENet peer.
	private readonly Dictionary<long, PlayerSlot> _slots = new();
	// Bots' slots, by profile. Apart from the players': they have no peer, so nothing is ever sent to them.
	private readonly Dictionary<Guid, PlayerSlot> _botSlots = new();
	// Every slot handed out, by profile: a player reconnecting gets theirs back.
	private readonly Dictionary<Guid, PlayerSlot> _slotsByProfile = new();
	private int _slotCount;
	private int _unitCounter;
	// Server: every base handed out with a slot, in order; a reconnecting player keeps theirs.
	private readonly List<TeamBase> _hostBases = new();

	/// <summary>Server: every player's base, in the order the players have them (IGameMap.Bases).</summary>
	public IReadOnlyList<TeamBase> HostBases => _hostBases;

	/// <summary>Server: the battle's map.</summary>
	public MapBlock[][] HostMap => _hostMap;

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
		int size = HostMapSize();
		int players = HostPlayerCount();
		_startPoints = MapGenerator.StartPoints(size, size, players);
		_hostMap = new MapGenerator(size, size).GenerateMap(new FlowFieldManager(), _startPoints);
		_packedMap = MapGenerator.Pack(_hostMap);
		GD.Print($"BattleNetwork: map generated ({size}x{size} blocks, {(players > 0 ? $"{players} players" : "players not known")}, {_packedMap.Length / 1024} KiB packed)");

		// Deferred: we are inside Main3d._Ready. Still runs before Main3d's deferred StartServer,
		// so the level is up before the first player can connect.
		CallDeferred(nameof(BuildServerLevel));

		Multiplayer.PeerConnected += OnPeerConnected;
		Multiplayer.PeerDisconnected += OnPeerDisconnected;
		AddLocalBots();
		LoadExpectedPlayers();
	}

	private static int HostMapSize()
	{
		var arg = OS.GetCmdlineUserArgs().FirstOrDefault(a => a.StartsWith(MAP_SIZE_ARG));
		return int.TryParse(arg?.Substring(MAP_SIZE_ARG.Length), out int size)
			? Math.Clamp(size, MIN_MAP_SIZE, MAX_MAP_SIZE)
			: MAP_SIZE;
	}

	/// <summary>How many the battle is for, from --players= or else --bots= (one alone waits for a player); 0 if neither says.</summary>
	private static int HostPlayerCount()
	{
		int ofArg(string name) =>
			int.TryParse(OS.GetCmdlineUserArgs().FirstOrDefault(a => a.StartsWith(name))?.Substring(name.Length), out int n) ? n : 0;
		int players = ofArg(PLAYERS_ARG), bots = ofArg(BOTS_ARG);
		return players > 0 ? players : bots > 0 ? Math.Clamp(bots, 2, Teams.Length) : 0;
	}

	/// <summary>Where slot <paramref name="index"/> starts. One more than the map was made for gets the corner furthest from everyone.</summary>
	private Vector2 StartPointOf(int index)
	{
		if (index < _startPoints.Length)
			return _startPoints[index];
		GD.PrintErr($"BattleNetwork: the map was made for {_startPoints.Length} players, this is player {index + 1}");
		return MapGenerator.StartCorners(_hostMap.Length, _hostMap[0].Length)
			.MaxBy(corner => _hostBases.Min(b => b.Position.DistanceTo(corner)));
	}

	/// <summary>A server started by hand gets its bots from --bots=N; two or more play without waiting for anyone.</summary>
	private void AddLocalBots()
	{
		var arg = OS.GetCmdlineUserArgs().FirstOrDefault(a => a.StartsWith(BOTS_ARG));
		_waitForSpectator = !ServerApi.IsConfigured && OS.GetCmdlineUserArgs().Contains(WAIT_SPECTATOR_ARG);
		if (ServerApi.IsConfigured || !int.TryParse(arg?.Substring(BOTS_ARG.Length), out int count))
			return;
		for (int i = 1; i <= Math.Min(count, Teams.Length); i++)
			AddBot(Guid.NewGuid(), $"Bot {i}");
	}

	private void AddBot(Guid id, string name)
	{
		_bots[id] = null;
		BotClient.Current.AddBot(id, name);
	}

	/// <summary>Server: a bot's army, allowed by ArmyLimits (BotClient).</summary>
	public void DeployBot(Guid id, string name, ArmySetup army)
	{
		if (_battleBegun || !_bots.ContainsKey(id))
			return;
		_bots[id] = army;
		GD.Print($"BattleNetwork: {name} deployed {JsonSerializer.Serialize(army)}");
		BroadcastProgress();
		CheckAllDeployed();
	}

	/// <summary>Server: the team a bot commands, once the battle has begun.</summary>
	public bool TryGetBotTeam(Guid id, out TeamMembership team)
	{
		bool playing = _botSlots.TryGetValue(id, out var slot);
		team = playing ? slot.Team : TeamMembership.NEUTRAL;
		return playing;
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
			// Those who only watch have no army and no slot.
			_profileOrder = battle?.Peers.Where(p => !p.IsSpectator).Select(p => p.Id).ToList() ?? new List<Guid>();
			_waitForSpectator = battle?.Peers.Any(p => p.IsSpectator) == true;
			_expectedPlayers = _profileOrder.ToHashSet();
			foreach (var peer in battle?.Peers.Where(p => p.IsBot) ?? Enumerable.Empty<Peer>())
				AddBot(peer.Id, peer.Name);
			GD.Print($"BattleNetwork: expecting {_expectedPlayers.Count} players, {_bots.Count} of them bots{(_waitForSpectator ? ", and someone to watch" : "")}");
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
		{
			DropOtherConnections(peerId, identity.ProfileId);
			_peerProfiles[peerId] = identity.ProfileId;
		}

		RpcId(peerId, nameof(ReceiveMap), _packedMap);

		if (ServerAuth.Current?.IsSpectator(peerId) == true)
		{
			Spectating.Current.Join(peerId);
			if (_battleBegun)
			{
				SendBases();
				BeginSpectating(peerId);
			}
			else
				CheckAllDeployed();
			return;
		}
		// Speed and pause are for watching bots, not for someone playing.
		Spectating.Current.ResetTime();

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
		// Before BeginBattle (same channel, in order): the level comes up with its flags.
		SendBases();
		RpcId(peerId, nameof(BeginBattle), (int)slot.Team, slot.Spawn, false);
	}

	/// <summary>
	/// One connection per player, the newest: the API gives a player as many join tickets as they ask
	/// for, and each connection would otherwise bring its own army. The old one is forgotten at once,
	/// so its disconnecting doesn't count as the player leaving.
	/// </summary>
	private void DropOtherConnections(long peerId, Guid profileId)
	{
		foreach (var old in _peerProfiles.Where(p => p.Value == profileId && p.Key != peerId).Select(p => p.Key).ToList())
		{
			GD.Print($"BattleNetwork: peer {old} dropped, the player is back as peer {peerId}");
			_peerProfiles.Remove(old);
			_deployed.Remove(old);
			_slots.Remove(old);
			Kick(old);
		}
	}

	/// <summary>
	/// Through the ENet peer, not SceneMultiplayer.DisconnectPeer: that one forgets the peer first and
	/// never raises PeerDisconnected for it.
	/// </summary>
	private void Kick(long peerId) => Multiplayer.MultiplayerPeer.DisconnectPeer((int)peerId);

	/// <summary>Server: a spectator builds the level like a player, seeing it as the first team until they pick another.</summary>
	private void BeginSpectating(long peerId)
	{
		var first = _hostBases[0];
		Spectating.Current.SetView(peerId, first.Team);
		RpcId(peerId, nameof(BeginBattle), (int)first.Team, first.Position, true);
	}

	private void OnPeerDisconnected(long peerId)
	{
		if (Spectating.Current.Leave(peerId))
		{
			_peerProfiles.Remove(peerId);
			return;
		}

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
		// A connection just dropped (DropOtherConnections) may still have this on its way.
		if (ServerApi.IsConfigured && !_peerProfiles.ContainsKey(peerId))
			return;
		if (Spectating.Current.IsSpectator(peerId))
			return;

		var name = ServerAuth.Current?.GetIdentity(peerId)?.Name ?? peerId.ToString();
		var army = ParseArmy(armySetup, out var violation);
		if (army == null)
		{
			// Our own client can't send this. Out, so the others don't wait for them.
			GD.PrintErr($"BattleNetwork: {name} kicked, army not allowed: {violation}");
			_deployed.Remove(peerId);
			Kick(peerId);
			return;
		}

		_deployed[peerId] = army;
		GD.Print($"BattleNetwork: {name} deployed {armySetup}");

		BroadcastProgress();
		CheckAllDeployed();
	}

	/// <summary>The army a player sent, or null and why if it can't be read or is over ArmyLimits.</summary>
	private static ArmySetup ParseArmy(string json, out string violation)
	{
		ArmySetup army;
		try
		{
			army = JsonSerializer.Deserialize<ArmySetup>(json);
		}
		catch (JsonException)
		{
			violation = "unreadable";
			return null;
		}

		violation = ArmyLimits.Violation(army);
		return violation == null ? army : null;
	}

	private (int Deployed, int Expected) GetProgress()
	{
		int botsDeployed = _bots.Values.Count(army => army != null);
		if (_expectedPlayers == null)
		{
			int expected = Multiplayer.GetPeers().Length - Spectating.Current.Count + _bots.Count;
			// A bot alone has nobody to fight: it waits for the first player.
			return (_deployed.Count + botsDeployed, _bots.Count > 0 ? Math.Max(expected, 2) : expected);
		}

		var deployedProfiles = _deployed.Keys
			.Where(_peerProfiles.ContainsKey)
			.Select(p => _peerProfiles[p])
			.Where(_expectedPlayers.Contains)
			.Distinct()
			.Count();
		return (deployedProfiles + botsDeployed, _expectedPlayers.Count);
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
		if (_waitForSpectator && Spectating.Current.Count == 0)
			return;

		if (Main3d.Current.Map is not Plains)
		{
			GD.PrintErr("BattleNetwork: everyone deployed but the level isn't built");
			return;
		}

		_battleBegun = true;
		GD.Print($"BattleNetwork: all {expected} players deployed, beginning the battle");

		// Stable order: as the API lists the players, then by peer for anyone it doesn't.
		var players = _deployed.Select(d => (Peer: d.Key, Profile: _peerProfiles.TryGetValue(d.Key, out var profile) ? profile : (Guid?)null, Army: d.Value, IsBot: false));
		var bots = _bots.Select(b => (Peer: 0L, Profile: (Guid?)b.Key, Army: b.Value, IsBot: true));
		var order = players.Concat(bots)
			.OrderBy(p => p.Profile is { } id && _profileOrder.Contains(id) ? _profileOrder.IndexOf(id) : int.MaxValue)
			.ThenBy(p => p.IsBot)
			.ThenBy(p => p.Peer)
			.Select(p => (Slot: NewSlot(p.Peer, p.Profile), p.Army, p.IsBot))
			.ToList();

		foreach (var (slot, _, isBot) in order)
		{
			if (isBot)
				_botSlots[slot.Profile.Value] = slot;
			else
				_slots[slot.Peer] = slot;
		}

		// Every base before anyone's BeginBattle (same channel, in order): the level comes up with its flags.
		SendBases();
		foreach (var (slot, army, isBot) in order)
		{
			SpawnArmy(slot, army);
			if (!isBot)
				RpcId(slot.Peer, nameof(BeginBattle), (int)slot.Team, slot.Spawn, false);
		}
		foreach (var peer in Spectating.Current.Peers)
			BeginSpectating(peer);
		((Plains)Main3d.Current.Map).SpawnVillagers(NextUnitName);
		BattleReferee.Current.BeginStart(order.Select(p => p.Slot.Team).Distinct());
	}

	/// <summary>Server: how many of those connected to the battle, spectators too, have built the level; bots need none.</summary>
	public (int Ready, int Expected) LoadProgress() =>
		(_slots.Values.Count(s => s.LevelReady) + _botSlots.Count + Spectating.Current.Ready().Count(),
			_slots.Count + _botSlots.Count + Spectating.Current.Count);

	/// <summary>Server: someone who isn't just watching is connected.</summary>
	public bool HasPeople => Multiplayer.GetPeers().Length > Spectating.Current.Count;

	/// <summary>Server: someone playing <paramref name="team"/> is connected, or a bot whose server answers.</summary>
	public bool HasPlayer(TeamMembership team) => _slots.Values.Any(s => s.Team == team)
		|| _botSlots.Any(b => b.Value.Team == team && BotClient.Current.IsResponding(b.Key));

	/// <summary>Server: profiles that played <paramref name="team"/>, connected or not. Empty when started by hand.</summary>
	public List<Guid> ProfilesOf(TeamMembership team) =>
		_slotsByProfile.Where(p => p.Value.Team == team).Select(p => p.Key).ToList();

	private PlayerSlot NewSlot(long peer, Guid? profile)
	{
		int index = _slotCount++;
		if (index >= Teams.Length)
			GD.PrintErr($"BattleNetwork: only {Teams.Length} teams, player {index + 1} shares one");

		var level = (Plains)Main3d.Current.Map;
		var slot = new PlayerSlot
		{
			Peer = peer,
			Profile = profile,
			Team = Teams[index % Teams.Length],
			Spawn = level.NearestPassable(StartPointOf(index)),
		};
		_hostBases.Add(new TeamBase(slot.Team, level.BaseFlagPoint(slot.Spawn)));
		if (profile.HasValue)
			_slotsByProfile[profile.Value] = slot;

		GD.Print($"BattleNetwork: slot {index}: peer {peer} plays {slot.Team} from {slot.Spawn}");
		return slot;
	}

	/// <summary>Server: every base so far to every player (ReceiveBases); those in the battle re-flag their level.</summary>
	private void SendBases()
	{
		var teams = _hostBases.Select(b => (int)b.Team).ToArray();
		var positions = _hostBases.Select(b => b.Position).ToArray();
		Rpc(nameof(ReceiveBases), teams, positions);
	}

	private void SpawnArmy(PlayerSlot slot, ArmySetup army)
	{
		((Plains)Main3d.Current.Map).SpawnArmy(slot.Team, slot.Spawn, army, NextUnitName);
	}

	private string NextUnitName() => $"Unit{_unitCounter++}";

	/// <summary>
	/// Server: a unit is being spawned (Plains' spawn function, before it enters the tree). It is
	/// replicated to nobody yet: Spotting shows it to the players whose team sees it (ShowUnits).
	/// </summary>
	public void OnServerUnitCreated(Node unit)
	{
		var sync = unit.GetNodeOrNull<MultiplayerSynchronizer>(SYNCHRONIZER);
		if (sync == null)
			return;

		sync.PublicVisibility = false;
	}

	/// <summary>
	/// Server: puts exactly the units <paramref name="shown"/> accepts on a player's machine. The
	/// spawner follows the synchronizer's visibility, so a unit that goes out of sight is despawned
	/// there and spawned again when seen - a player never holds what their team doesn't see. Units and
	/// build sites alike.
	/// </summary>
	public void ShowUnits<T>(long peer, IEnumerable<T> units, Func<T, bool> shown) where T : Node
	{
		foreach (var unit in units)
		{
			var sync = unit.GetNodeOrNull<MultiplayerSynchronizer>(SYNCHRONIZER);
			if (sync == null)
				continue;
			bool show = shown(unit);
			if (sync.GetVisibilityFor((int)peer) != show)
				sync.SetVisibilityFor((int)peer, show);
		}
	}

	[Rpc(MultiplayerApi.RpcMode.AnyPeer)]
	private void LevelReady()
	{
		if (!Multiplayer.IsServer())
			return;

		var peer = Multiplayer.GetRemoteSenderId();
		TeamMembership team;
		if (_slots.TryGetValue(peer, out var slot))
		{
			slot.LevelReady = true;
			team = slot.Team;
		}
		else if (!Spectating.Current.OnLevelReady(peer, out team))
			return;

		SetLoadingTimeout(peer, false);
		// Their units, and the enemies in sight, follow with Spotting's next tick (ShowUnits).
		GD.Print($"BattleNetwork: peer {peer} has the level");

		// Trees felled before this player's level was built go down at once.
		var felled = Forest.Current?.Felled;
		if (felled != null && felled.Count > 0)
			RpcId(peer, nameof(TreesFelled), felled.Select(f => f.Id).ToArray(), felled.Select(f => f.Direction).ToArray(), true);

		SmokeScreens.Current?.SendAllTo(peer, team);

		BattleReferee.Current.OnLevelReady(peer, team);
	}

	/// <summary>Server: trees felled (Forest.Fell), sent to every player whose level is built. Does nothing offline.</summary>
	public void SendTreesFelled(int[] ids, Vector3[] directions)
	{
		if (Multiplayer.MultiplayerPeer is OfflineMultiplayerPeer || !Multiplayer.IsServer())
			return;
		foreach (var (peer, _) in ReadyViewers())
			RpcId(peer, nameof(TreesFelled), ids, directions, false);
	}

	/// <summary>Server: every player whose level is built, with the team they command.</summary>
	public IEnumerable<(long Peer, TeamMembership Team)> ReadyPlayers()
	{
		foreach (var slot in _slots.Values)
			if (slot.LevelReady)
				yield return (slot.Peer, slot.Team);
	}

	/// <summary>
	/// Server: everyone who sees the battle - the ready players, and the ready spectators with the team
	/// they look through the eyes of. What the server shows goes to these; what it decides, to ReadyPlayers.
	/// </summary>
	public IEnumerable<(long Peer, TeamMembership Team)> ReadyViewers() => ReadyPlayers().Concat(Spectating.Current.Ready());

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
		// A new battle: its bases come with BeginBattle.
		_bases.Clear();
		GD.Print($"BattleNetwork: map received ({packedMap.Length / 1024} KiB packed)");
		MapReceived?.Invoke(_map);
	}

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void TreesFelled(int[] ids, Vector3[] directions, bool instant)
	{
		Forest.Current?.ApplyFelled(ids, directions, instant);
	}

	[Rpc(MultiplayerApi.RpcMode.Authority)]
	private void ReceiveBases(int[] teams, Vector2[] positions)
	{
		_bases.Clear();
		for (int i = 0; i < Math.Min(teams.Length, positions.Length); i++)
			_bases.Add(new TeamBase((TeamMembership)teams[i], positions[i]));
		if (_inBattle && Main3d.Current.Map is Plains level)
			level.SetBases(_bases);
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
	private void BeginBattle(int team, Vector2 spawn, bool spectating)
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
		if (level is Plains plains)
			plains.SetBases(_bases);
		if (spectating)
			Spectating.Current.Begin((TeamMembership)team);
		var player = level.SpawnPlayer(spawn, (TeamMembership)team);
		// The server doesn't run a Player: orders reach it through BattleCommands. Keep the
		// input to ourselves rather than syncing it to a node the server doesn't have.
		player.GetNode<MultiplayerSynchronizer>("PlayerInput").PublicVisibility = false;
		_inBattle = true;
		// No orders until everyone has the level.
		BattleReferee.Current.WaitForStart();
		GD.Print($"BattleNetwork: battle begins, {(spectating ? "watching" : "playing")} {(TeamMembership)team} from {spawn}");

		SendLevelReady();
	}

	/// <summary>
	/// Client: tells the server we have the level, once it is really on screen. The first frame of a new
	/// level can take seconds more (shaders, buffers); answered before it, the server would go back to its
	/// short timeout and drop a slow machine, and count it as ready while it still shows nothing.
	/// </summary>
	private async void SendLevelReady()
	{
		var level = Main3d.Current.Map;
		for (int i = 0; i < LEVEL_READY_FRAMES; i++)
			await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
		// Left, or lost the server, meanwhile.
		if (!_inBattle || Main3d.Current.Map != level)
			return;

		// Now the units have somewhere to go.
		SetLoadingTimeout(1, false);
		RpcId(1, nameof(LevelReady));
	}

	private void OnServerDisconnected()
	{
		// During PrepareForBattle the menu handles it.
		if (!_inBattle)
			return;

		// The server closes once the battle is decided. The result stays up, over the menu background,
		// until the player leaves it (LeaveBattle).
		bool decided = BattleReferee.Current.CurrentPhase == BattleReferee.Phase.Over;
		CloseBattle();
		if (decided)
			return;

		GD.Print("BattleNetwork: lost the game server mid-battle");
		if (Spectating.IsRequested)
		{
			Main3d.Current.NavigateTo(Main3d.NAVIGATE_TARGET.STARTMENU);
			return;
		}
		var context = new NavigateContext();
		context.Metadata.Add(LobbyMenu.MESSAGE_META, "Lost the connection to the game server.");
		Main3d.Current.NavigateTo(Main3d.NAVIGATE_TARGET.LOBBYMENU, context);
	}

	/// <summary>Client: out of the battle, or its result, and back to the lobby; one started with --spectate may have no login for it.</summary>
	public void LeaveBattle()
	{
		CloseBattle();
		Main3d.Current.NavigateTo(Spectating.IsRequested ? Main3d.NAVIGATE_TARGET.STARTMENU : Main3d.NAVIGATE_TARGET.LOBBYMENU);
	}

	/// <summary>Client: takes the level down and drops the server. Does nothing more if that is done already.</summary>
	private void CloseBattle()
	{
		if (!_inBattle)
			return;

		_inBattle = false;
		_map = null;
		Spectating.Current.End();
		_bases.Clear();
		Main3d.Current.EndGame();
		Main3d.Current.LeaveServer();
		Main3d.Current.Session.LeaveBattle();
		BattleReferee.Current.Reset();
	}

	#endregion
}
