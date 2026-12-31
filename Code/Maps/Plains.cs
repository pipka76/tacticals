using Godot;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using tacticals.Code.Game;
using tacticals.Code.Maps;
using static MapBlock;

public partial class Plains : Node3D, IGameMap
{
	private PackedScene _playerScene = GD.Load<PackedScene>("res://Scenes/Game/Player.tscn");
	private PackedScene _teamflag, _tank, _tower, _bunker, _treeC1, _treeC2, _treeC3, _treeC4, _treeC5, _treeC6;
	private Mesh _grass3;
	private Node _entities;
	private MapBlock[][] _map;
	private PackedScene _grassP, _riverS, _riverT;
	private FlowFieldManager _mgr = new FlowFieldManager();
	/// <summary>The ground of every plain block: the minimap's height bands (BandedMaterials).</summary>
	private ShaderMaterial _groundMaterial;
	/// <summary>The grass tufts' material with the same bands switched on.</summary>
	private ShaderMaterial _grassMaterial;
	private static readonly Shader GroundShader = GD.Load<Shader>("res://Assets/Maps/Nature/terrain_bands.gdshader");

	public FlowFieldManager PathField => _mgr;

	/// <summary>Unit kinds the game server can spawn (BattleNetwork), by the key it sends.</summary>
	public static readonly IReadOnlyDictionary<string, string> UnitScenes = new Dictionary<string, string>
	{
		[UNIT_SOLDIER] = "res://Scenes/Game/Soldier.tscn",
		[UNIT_TANK] = "res://Scenes/Game/Tank.tscn",
		[UNIT_HELI] = "res://Scenes/Game/Heli.tscn",
		[UNIT_ARTILLERY] = "res://Scenes/Game/Artillery.tscn",
		[UNIT_CRATE] = "res://Scenes/Structures/Crate.tscn",
	};
	public const string UNIT_SOLDIER = "soldier";
	public const string UNIT_TANK = "tank";
	public const string UNIT_HELI = "heli";
	public const string UNIT_ARTILLERY = "artillery";
	/// <summary>A crate; its content goes in the spawn data (SpawnNetworkCrate).</summary>
	public const string UNIT_CRATE = "crate";

	/// <summary>A build site (SpawnBuildSite); its content, place and turn go in the spawn data.</summary>
	private const string KIND_BUILD_SITE = "build-site";
	/// <summary>Sites so far, for their names.</summary>
	private int _siteCounter;

	// Replicates units the game server creates to every player, under Entities.
	private MultiplayerSpawner _spawner;

	public override void _Ready()
	{
		_entities = GetNode<Node>("Entities");
		_entityList = new EntityList(_entities);

		// Sibling of Entities, not inside it: GetEntities treats every child there as a unit.
		_spawner = new MultiplayerSpawner { Name = "UnitSpawner" };
		AddChild(_spawner);
		_spawner.SpawnPath = _spawner.GetPathTo(_entities);
		_spawner.SpawnFunction = Callable.From<Variant, Node>(CreateUnit);
	}

	/// <summary>
	/// Game server only: creates a unit and replicates it to the players. <paramref name="name"/>
	/// must be unique - it is how commands find the unit on every peer.
	/// </summary>
	/// <param name="owner">Whose an empty vehicle is (TeamEntity.Owner); a manned unit is its team's.</param>
	public TeamEntity SpawnNetworkUnit(string kind, TeamMembership team, Vector2 globalFlatPosition, string name, TeamMembership? owner = null)
	{
		var data = new Godot.Collections.Dictionary
		{
			["kind"] = kind,
			["team"] = (int)team,
			["owner"] = owner.HasValue ? (int)owner.Value : -1,
			["x"] = globalFlatPosition.X,
			["z"] = globalFlatPosition.Y,
			["name"] = name,
		};
		return _spawner.Spawn(data) as TeamEntity;
	}

	/// <summary>Game server only: a neutral crate holding <paramref name="content"/>, replicated like a unit.</summary>
	public Crate SpawnNetworkCrate(CrateContent content, Vector2 globalFlatPosition, string name)
	{
		var data = new Godot.Collections.Dictionary
		{
			["kind"] = UNIT_CRATE,
			["team"] = (int)TeamMembership.NEUTRAL,
			["owner"] = -1,
			["content"] = (int)content,
			["x"] = globalFlatPosition.X,
			["z"] = globalFlatPosition.Y,
			["name"] = name,
		};
		return _spawner.Spawn(data) as Crate;
	}

	/// <summary>Game server / offline: a planned build site of <paramref name="team"/>'s, replicated like a unit.</summary>
	public BuildSite SpawnBuildSite(CrateContent content, TeamMembership team, Transform3D transform)
	{
		var data = new Godot.Collections.Dictionary
		{
			["kind"] = KIND_BUILD_SITE,
			["team"] = (int)team,
			["content"] = (int)content,
			["transform"] = transform,
			["name"] = $"Site{_siteCounter++}",
		};
		return _spawner.Spawn(data) as BuildSite;
	}

	private const float SOLDIER_SPACING = 2f;
	private const float VEHICLE_SPACING = 10f;
	/// <summary>Vehicles park this far from the soldiers, towards the middle of the map.</summary>
	private const float VEHICLE_OFFSET = 25f;
	/// <summary>How far behind the soldiers (away from the middle of the map) the crates lie.</summary>
	private const float CRATE_OFFSET = 8f;
	private const float CRATE_SPACING = 3f;
	/// <summary>How far to the side of the spawn point (across the way to the middle) a base's flag stands, clear of the army.</summary>
	private const float FLAG_OFFSET = 12f;
	private readonly PackedScene _flagScene = GD.Load<PackedScene>("res://Assets/Game/TeamFlag-col.glb");

	private readonly List<TeamBase> _bases = new();
	private readonly List<Node3D> _flags = new();

	public IReadOnlyList<TeamBase> Bases => _bases;

	/// <summary>Where the flag of a base whose army starts at <paramref name="spawn"/> stands: beside it, on ground units can reach.</summary>
	public Vector2 BaseFlagPoint(Vector2 spawn)
	{
		var middle = new Vector2(_map.Length, _map[0].Length) * MapConstants.BLOCK_SIZE / 2f;
		var side = (middle - spawn).Normalized().Orthogonal();
		return NearestPassable(spawn + side * FLAG_OFFSET);
	}

	/// <summary>
	/// The players' bases (in multiplayer, as the game server sends them): a flag in the team's colour
	/// stands at each, and the minimap shows them (Bases). Replaces the ones there were.
	/// </summary>
	public void SetBases(IEnumerable<TeamBase> bases)
	{
		foreach (var flag in _flags)
			flag.QueueFree();
		_flags.Clear();
		_bases.Clear();
		_bases.AddRange(bases);

		foreach (var b in _bases)
		{
			var flag = _flagScene.Instantiate<Node3D>();
			flag.Name = $"BaseFlag{b.Team}";
			AddChild(flag);
			flag.Position = new Vector3(b.Position.X, GetTerrainHeight(b.Position), b.Position.Y);
			Soldier.TintTeamColour(flag, Soldier.TeamColor(b.Team));
			// Captured in a network battle only (BaseCapture): elsewhere the zone would mean nothing.
			if (Multiplayer.MultiplayerPeer is not OfflineMultiplayerPeer)
				flag.AddChild(CaptureZone(Soldier.TeamColor(b.Team)));
			_flags.Add(flag);
			if (BaseCapture.Current.Of(_flags.Count - 1).State == BaseCapture.State.Captured)
				ShowBaseCaptured(_flags.Count - 1);
		}
	}

	/// <summary>A fallen base: its flag and zone turn grey. Nobody's colour, as nobody gains it.</summary>
	public void ShowBaseCaptured(int index)
	{
		if (index >= _flags.Count)
			return;
		Soldier.TintTeamColour(_flags[index], CAPTURED_COLOR);
		if (_flags[index].GetNodeOrNull<Decal>(CAPTURE_ZONE) is { } zone)
			zone.Modulate = CAPTURED_COLOR;
	}

	private const string CAPTURE_ZONE = "CaptureZone";
	/// <summary>Extra render layer of the ground blocks alone, for decals that must not paint trees and units.</summary>
	private const uint GROUND_RENDER_LAYER = 1u << 9;
	private static readonly Color CAPTURED_COLOR = new(0.5f, 0.5f, 0.5f);

	/// <summary>The ring on the ground round a base's flag within which soldiers capture it.</summary>
	private static Decal CaptureZone(Color color)
	{
		const float edge = 0.97f;
		var gradient = new Gradient
		{
			InterpolationMode = Gradient.InterpolationModeEnum.Constant,
			Offsets = new[] { 0f, edge, 1f },
			Colors = new[] { new Color(1f, 1f, 1f, 0.06f), new Color(1f, 1f, 1f, 0.9f), new Color(1f, 1f, 1f, 0f) },
		};
		return new Decal
		{
			Name = CAPTURE_ZONE,
			TextureAlbedo = new GradientTexture2D
			{
				Gradient = gradient,
				Width = 512,
				Height = 512,
				Fill = GradientTexture2D.FillEnum.Radial,
				FillFrom = new Vector2(0.5f, 0.5f),
				FillTo = new Vector2(1f, 0.5f),
			},
			Modulate = color,
			CullMask = GROUND_RENDER_LAYER,
			// Tall enough for the slopes in it.
			Size = new Vector3(BaseCapture.ZONE_RADIUS * 2f, 40f, BaseCapture.ZONE_RADIUS * 2f),
		};
	}

	/// <summary>A map corner per slot - opposite corners first - on ground units can stand on.</summary>
	public Vector2 SpawnPoint(int index)
	{
		var corners = MapGenerator.StartCorners(_map.Length, _map[0].Length);
		return NearestPassable(corners[index % corners.Length]);
	}

	/// <summary>Nearest cell ground units can stand on, not counting rivers (passable, but down in the riverbed).</summary>
	public Vector2 NearestPassable(Vector2 point)
	{
		var field = _mgr;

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
					if (bx < 0 || by < 0 || bx >= _map.Length || by >= _map[0].Length || _map[bx][by].BlockType == MapBlockType.RIVER)
						continue;

					return world;
				}
			}
		}

		return point;
	}

	/// <summary>
	/// Spawns <paramref name="army"/> for <paramref name="team"/> around <paramref name="spawn"/>
	/// through the unit spawner: soldiers on the spot, vehicles empty towards the middle of the map,
	/// crates just behind. The game server for each player (BattleNetwork), and offline the Demo.
	/// </summary>
	/// <param name="nextName">Unique unit names (see SpawnNetworkUnit).</param>
	public void SpawnArmy(TeamMembership team, Vector2 spawn, ArmySetup army, Func<string> nextName)
	{
		foreach (var pos in GameUtils.BuildRingScatterSlots(spawn, army.SoldierCount, SOLDIER_SPACING))
			SpawnNetworkUnit(UNIT_SOLDIER, team, pos, nextName());

		// Vehicles come empty, as offline: neutral until the player's soldiers get in, but owned by
		// the player's team (parked on its map, hostile to the others).
		var vehicles = Enumerable.Repeat(UNIT_TANK, army.TankCount)
			.Concat(Enumerable.Repeat(UNIT_HELI, army.HeliCount))
			.Concat(Enumerable.Repeat(UNIT_ARTILLERY, army.ArtiCount))
			.ToList();
		var middle = new Vector2(_map.Length, _map[0].Length) * MapConstants.BLOCK_SIZE / 2f;
		var park = NearestPassable(spawn + (middle - spawn).Normalized() * VEHICLE_OFFSET);
		var spots = GameUtils.BuildRingScatterSlots(park, vehicles.Count, VEHICLE_SPACING);
		for (int i = 0; i < vehicles.Count; i++)
			SpawnNetworkUnit(vehicles[i], TeamMembership.NEUTRAL, spots[i], nextName(), team);

		// Crates lie in a ring just beyond the soldiers, ready to be dragged off.
		var crates = Enumerable.Repeat(CrateContent.SMALL_TOWER, army.TowerCrateCount)
			.Concat(Enumerable.Repeat(CrateContent.BROWNING_TURRET, army.TurretCrateCount))
			.Concat(Enumerable.Repeat(CrateContent.GRENADES, army.GrenadeCrateCount))
			.Concat(Enumerable.Repeat(CrateContent.SANDBAGS, army.SandbagCrateCount))
			.Concat(Enumerable.Repeat(CrateContent.TRENCH, army.TrenchCrateCount))
			.Concat(Enumerable.Repeat(CrateContent.ROCKETS, army.RocketCrateCount))
			.ToList();
		var stack = NearestPassable(spawn - (middle - spawn).Normalized() * CRATE_OFFSET);
		var crateSpots = GameUtils.BuildRingScatterSlots(stack, crates.Count, CRATE_SPACING);
		for (int i = 0; i < crates.Count; i++)
		{
			var crate = SpawnNetworkCrate(crates[i], crateSpots[i], nextName());
			// Behind the soldiers, where none of them looks: the army still knows what it brought.
			if (crate != null)
				Spotting.Current?.Reveal(team, crate);
		}

		if (army.MotoBikeCount > 0 || army.TruckCount > 0)
			GD.Print($"Plains: {army.MotoBikeCount} motorbikes and {army.TruckCount} trucks skipped - no such units yet");

		GD.Print($"Plains: spawned {army.SoldierCount} soldiers, {vehicles.Count} vehicles and {crates.Count} crates for {team}");
	}

	private const int VILLAGERS = 6;
	/// <summary>How far from the campfire they stand (between it and the tents), and by how much that varies.</summary>
	private const float VILLAGER_DISTANCE = 4.2f;
	private const float VILLAGER_SCATTER = 0.8f;
	private Campsite _camp;

	public Vector2? Camp => _camp?.Center;

	/// <summary>
	/// Game server / offline, once per battle: the villagers round their campfire, neutral soldiers
	/// whoever gets to them can recruit (VillagerRecruitment).
	/// </summary>
	public void SpawnVillagers(Func<string> nextName)
	{
		if (_camp == null)
			return;
		float turn = Random.Shared.NextSingle() * Mathf.Tau;
		for (int i = 0; i < VILLAGERS; i++)
		{
			var outward = Vector2.FromAngle(turn + Mathf.Tau * i / VILLAGERS);
			float distance = VILLAGER_DISTANCE + (Random.Shared.NextSingle() * 2f - 1f) * VILLAGER_SCATTER;
			var villager = SpawnNetworkUnit(UNIT_SOLDIER, TeamMembership.NEUTRAL, _camp.Center + outward * distance, nextName());
			// Facing the fire (forward is -Z).
			if (villager != null)
				villager.Rotation = new Vector3(0, Mathf.Atan2(outward.X, outward.Y), 0);
		}
		GD.Print($"Plains: {VILLAGERS} villagers camp at {_camp.Center}");
	}

	/// <summary>The spawner's custom spawn: runs on the server and, from the same data, on every player.</summary>
	private Node CreateUnit(Variant data)
	{
		var d = data.AsGodotDictionary();
		var kind = d["kind"].AsString();
		if (kind == KIND_BUILD_SITE)
			return CreateBuildSite(d);
		if (!UnitScenes.TryGetValue(kind, out var path))
		{
			GD.PrintErr($"Plains: unknown unit kind '{kind}'");
			return null;
		}

		var unit = GD.Load<PackedScene>(path).Instantiate<TeamEntity>();
		unit.Name = d["name"].AsString();
		var team = (TeamMembership)d["team"].AsInt32();
		// Before it enters the tree: _Ready tints it by team.
		if (team != TeamMembership.NEUTRAL)
			unit.SetMembership(team);
		// Only the server judges ownership (Spotting, targeting); players get it in the data anyway.
		if (d.TryGetValue("owner", out var owner) && owner.AsInt32() >= 0)
			unit.Owner = (TeamMembership)owner.AsInt32();
		if (unit is Crate crate && d.TryGetValue("content", out var content))
			crate.Content = (CrateContent)content.AsInt32();

		var flat = new Vector2(d["x"].AsSingle(), d["z"].AsSingle());
		// Entities is a plain Node, so the local position is the global one. Units settle onto
		// the terrain themselves once they run.
		unit.Position = new Vector3(flat.X, GetTerrainHeight(flat), flat.Y);

		if (Multiplayer.IsServer())
			BattleNetwork.Current?.OnServerUnitCreated(unit);
		return unit;
	}

	private BuildSite CreateBuildSite(Godot.Collections.Dictionary d)
	{
		var site = BuildSite.Planned((CrateContent)d["content"].AsInt32(), (TeamMembership)d["team"].AsInt32());
		site.Name = d["name"].AsString();
		// Entities is a plain Node, so the local transform is the global one.
		site.Transform = d["transform"].AsTransform3D();
		site.AddSynchronizer(BattleNetwork.SYNCHRONIZER);
		if (Multiplayer.IsServer())
			BattleNetwork.Current?.OnServerUnitCreated(site);
		return site;
	}

    private void LoadResources()
    {
        _teamflag = GD.Load<PackedScene>("res://Scenes/Structures/TeamFlag.tscn");
        _tank = GD.Load<PackedScene>("res://Scenes/Game/Tank.tscn");
        _tower = GD.Load<PackedScene>("res://Scenes/Structures/Tower.tscn");
        _bunker = GD.Load<PackedScene>("res://Scenes/Structures/Bunker.tscn");
        _treeC1 = GD.Load<PackedScene>("res://Scenes/Biome/TreeC1.tscn");
        _treeC2 = GD.Load<PackedScene>("res://Scenes/Biome/TreeC2.tscn");
        _treeC3 = GD.Load<PackedScene>("res://Scenes/Biome/TreeC3.tscn");
        _treeC4 = GD.Load<PackedScene>("res://Scenes/Biome/TreeC4.tscn");
        _treeC5 = GD.Load<PackedScene>("res://Scenes/Biome/TreeC5.tscn");
        _treeC6 = GD.Load<PackedScene>("res://Scenes/Biome/TreeC6.tscn");
        _grassP = GD.Load<PackedScene>("res://Scenes/Terrains/GrassPlain.tscn");
        _riverS = GD.Load<PackedScene>("res://Scenes/Terrains/RiverStraight.tscn");
        _riverT = GD.Load<PackedScene>("res://Scenes/Terrains/RiverTurn.tscn");
        
        _grass3 = GD.Load<Mesh>("res://Assets/Maps/Nature/grass_type1_mesh.res");
	}

    public void SpawnEntity(Node3D entity, Vector2 globalFlatPosition)
	{
		var b = new Vector2I((int)(globalFlatPosition.X / MapConstants.BLOCK_SIZE),(int)(globalFlatPosition.Y/MapConstants.BLOCK_SIZE));
		_entities.AddChild(entity);
		entity.GlobalPosition = new Vector3(globalFlatPosition.X, _map[b.X][b.Y].GlobalPosition.Y, globalFlatPosition.Y);
	}

    private EntityList _entityList;
    public TeamEntity[] Entities => _entityList.All;

    public IEnumerable<TeamEntity> GetEntities(TeamMembership? memberOf = null)
    {
	    return memberOf is { } team ? Entities.Where(te => te.IsMemberOf(team)) : Entities;
    }
    
	public string MusicDir => "res://Assets/Sounds/themes/ingame/plains";

	public void GenerateLevel()
	{
		var mm = new MapGenerator(100, 100);
		_map = mm.GenerateMap(_mgr);

        LoadResources();
		GenerateSceneObjects(_map);
		AddOcean(_map);
		
		OpenHud();
	}

	public void ToggleMinimap()
	{
		BattleHud.Current?.ToggleMap();
	}

	private void OpenHud()
	{
		// The headless game server has no GUI.
		if (DisplayServer.GetName() == "headless")
			return;
		BattleHud.Current?.Open(_map);
		AddChild(FogOfWar.Create(_map));
	}

    public void LoadLevel(MapBlock[][] map)
	{
		_map = map;
		new MapGenerator(map.Length, map[0].Length).PrepareFlowField(_mgr, _map);

		LoadResources();
		GenerateSceneObjects(_map);
		AddOcean(_map);

		OpenHud();
	}

	/// <summary>
	/// Sea all round the map, out to the horizon - scenery only (see OceanBorder). The water stands
	/// just below the lowest point of the map's edge. Not built on the headless server.
	/// </summary>
	private void AddOcean(MapBlock[][] map)
	{
		if (DisplayServer.GetName() == "headless")
			return;

		int w = map.Length, h = map[0].Length;
		float edge = float.PositiveInfinity;
		for (int i = 0; i < w; i++)
		{
			for (int j = 0; j < h; j++)
			{
				if (i != 0 && j != 0 && i != w - 1 && j != h - 1)
					continue;
				if (map[i][j].BiomeInfo == null)
					continue;
				foreach (var g in map[i][j].BiomeInfo)
				{
					if (g.Type == BiomeDataType.GROUND && g.LocalCoord.Y < edge)
						edge = g.LocalCoord.Y;
				}
			}
		}

		if (float.IsPositiveInfinity(edge))
			edge = 0f;

		AddChild(OceanBorder.Create(w * MapConstants.BLOCK_SIZE, h * MapConstants.BLOCK_SIZE, edge));
	}

    /// <inheritdoc />
    public Vector2 WorldSize => _map == null || _map.Length == 0
        ? Vector2.Zero
        : new Vector2(_map.Length * MapConstants.BLOCK_SIZE, _map[0].Length * MapConstants.BLOCK_SIZE);

    public float GetTerrainHeight(Vector2 coords)
    {
	    if (coords.X < 0 || coords.X >= (_map.Length * MapConstants.BLOCK_SIZE))
		    return 0f;
	    if (coords.Y < 0 || coords.Y >= (_map[0].Length * MapConstants.BLOCK_SIZE))
		    return 0f;

	    var mx = (int)(coords.X / MapConstants.BLOCK_SIZE);
	    var my = (int)(coords.Y / MapConstants.BLOCK_SIZE);
	    var mapBlock = _map[mx][my];
	    
	    float height = 0f;
	    if (mapBlock.BiomeInfo != null)
	    {
		    var k = 1f / (float)MapConstants.BIOMEHEATMAPSCALE;
		    var kx = (int)(((coords.X / MapConstants.BLOCK_SIZE) - mx) / k);
		    var ky = (int)(((coords.Y / MapConstants.BLOCK_SIZE) - my) / k);
		    var g = mapBlock.BiomeInfo.FirstOrDefault(bi => bi.Type == BiomeDataType.GROUND && (int)bi.LocalCoord.X == kx && (int)bi.LocalCoord.Z == ky);
		    if (g != null)
		    {
			    return g.LocalCoord.Y;
		    }
	    }
	    
	    return 0;
    }

    private PackedScene TreeScene(BiomeDataType type) => type switch
    {
        BiomeDataType.TREEC1 => _treeC1,
        BiomeDataType.TREEC2 => _treeC2,
        BiomeDataType.TREEC3 => _treeC3,
        BiomeDataType.TREEC4 => _treeC4,
        BiomeDataType.TREEC5 => _treeC5,
        BiomeDataType.TREEC6 => _treeC6,
        _ => null
    };

    private void GenerateSceneObjects(MapBlock[][] map)
	{
		// Grass goes into a MultiMesh per GRASS_CHUNK_BLOCKS x GRASS_CHUNK_BLOCKS blocks: one for the
		// whole map is never culled (10 million tufts drawn every frame), one per block is 10k draw calls.
		// The strip of chunks being filled, by its index along j. The headless game server draws none.
		var grassStrip = DisplayServer.GetName() == "headless" ? null : new List<Transform3D>[(map[0].Length - 1) / GRASS_CHUNK_BLOCKS + 1];
		for (int c = 0; c < grassStrip?.Length; c++)
			grassStrip[c] = new List<Transform3D>();
		var grass = new Node3D { Name = "Grass" };
		AddChild(grass);
		BandedMaterials(map);

		// Trees go under the forest, which numbers them in map order - the same on every peer.
		var forest = new Forest { Name = "Forest" };
		AddChild(forest);

		for (int i = 0; i < map.Length; i++)
		{
			for (int j = 0; j < map[0].Length; j++)
			{
				switch (map[i][j].BlockType)
				{
					case MapBlockType.PLAIN:
						//var pb = PreparePlainBlock(map, i, j);
						//if(pb != null)
							//this.AddChild(pb);
						var pbList = PrepareDetailedPlainBlocks(map, i, j, grassStrip?[j / GRASS_CHUNK_BLOCKS]);
						foreach (var pb in pbList)
						{
							this.AddChild(pb);
						}
						break;
					case MapBlockType.RIVER:
						var rb = PrepareRiverBlock(map, i, j);
						if(rb != null)
							this.AddChild(rb);
						break;
					default:
						break;
				}

				// switch (map[i][j].StructureType)
				// {
				// 	case MapBlockStructureType.BASE:
    //                     var tf = (Node3D)_teamflag.Instantiate();
    //                     tf.Position = map[i][j].GlobalPosition;
    //                     if (tf != null)
    //                         this.AddChild(tf);
    //                     break;
				// 	case MapBlockStructureType.TANK:
    //                     var t = (Node3D)_tank.Instantiate();
    //                     t.Position = map[i][j].GlobalPosition;
    //                     if (t != null)
    //                         this.AddChild(t);
    //                     break;
    //                 case MapBlockStructureType.TOWER:
    //                     var to = (Node3D)_tower.Instantiate();
    //                     to.Position = map[i][j].GlobalPosition;
    //                     if (to != null)
    //                         this.AddChild(to);
    //                     break;
    //                 case MapBlockStructureType.BUNKER:
    //                     var b = (Node3D)_bunker.Instantiate();
    //                     b.Position = map[i][j].GlobalPosition;
    //                     if (b != null)
    //                         this.AddChild(b);
    //                     break;
    //             }
				
				// generate biomes
				if (map[i][j].BiomeInfo != null)
				{
					foreach (var bd in map[i][j].BiomeInfo)
					{
						var scene = TreeScene(bd.Type);
						if (scene == null)
							continue;

						var tree = (ForestTree)scene.Instantiate();
						tree.Position = map[i][j].GlobalPosition + bd.LocalCoord;
						forest.AddChild(tree);
						forest.Register(tree);
					}
				}
			}

			// The strip is full: into MultiMeshes with it, so the tufts of the whole map are never in memory at once.
			if (grassStrip != null && ((i + 1) % GRASS_CHUNK_BLOCKS == 0 || i == map.Length - 1))
			{
				foreach (var tufts in grassStrip)
				{
					if (tufts.Count > 0)
						grass.AddChild(BuildGrassChunk(tufts));
					tufts.Clear();
				}
			}
		}

		_camp = Campsite.Create(map, GetTerrainHeight);
		if (_camp != null)
			AddChild(_camp);
	}

	/// <summary>
	/// The ground and grass coloured by height like the minimap (Minimap.HeightRange / BandColors,
	/// terrain_bands.gdshaderinc), so the map on the HUD and the level look alike.
	/// </summary>
	private void BandedMaterials(MapBlock[][] map)
	{
		var (minH, maxH) = Minimap.HeightRange(map);
		var bands = Minimap.BandTexture();

		void SetBands(ShaderMaterial material)
		{
			material.SetShaderParameter("band_colors", bands);
			material.SetShaderParameter("band_count", (float)Minimap.Bands);
			material.SetShaderParameter("height_min", minH);
			material.SetShaderParameter("height_range", maxH - minH);
		}

		_groundMaterial = new ShaderMaterial { Shader = GroundShader };
		_groundMaterial.SetShaderParameter("ground_color", Colors.DarkGreen);
		SetBands(_groundMaterial);

		// A copy: the menu background draws the same grass mesh with the bands off.
		_grassMaterial = (_grass3.SurfaceGetMaterial(0) as ShaderMaterial)?.Duplicate() as ShaderMaterial;
		if (_grassMaterial != null)
		{
			SetBands(_grassMaterial);
			_grassMaterial.SetShaderParameter("band_strength", 1f);
			_grassMaterial.SetShaderParameter("fade_start", GRASS_FADE_START);
			_grassMaterial.SetShaderParameter("fade_end", GRASS_FADE_END);
		}

		// Trenches cut their hole into both.
		GroundHoles.SetMaterials(_groundMaterial, _grassMaterial);
	}

	/// <summary>Map blocks along one side of a grass chunk (45 m).</summary>
	private const int GRASS_CHUNK_BLOCKS = 3;
	/// <summary>Tufts shrink into the ground between these distances from the camera (m); chunks wholly beyond aren't drawn.</summary>
	private const float GRASS_FADE_START = 170f;
	private const float GRASS_FADE_END = 250f;

	/// <summary>One chunk's tufts (world space) as a MultiMesh, culled off screen and beyond GRASS_FADE_END.</summary>
	private MultiMeshInstance3D BuildGrassChunk(List<Transform3D> tufts)
	{
		// The whole buffer at once: a call per tuft is millions of them. Each is the 3x4 matrix, row by row.
		var buffer = new float[tufts.Count * 12];
		var min = tufts[0].Origin;
		var max = min;
		for (int k = 0; k < tufts.Count; k++)
		{
			var origin = tufts[k].Origin;
			var basis = tufts[k].Basis;
			for (int row = 0; row < 3; row++)
			{
				int at = k * 12 + row * 4;
				buffer[at] = basis[0][row];
				buffer[at + 1] = basis[1][row];
				buffer[at + 2] = basis[2][row];
				buffer[at + 3] = origin[row];
			}
			min = min.Min(origin);
			max = max.Max(origin);
		}

		// Tufts are in world space and the node sits at the origin, so the AABB is world space too.
		// Padded by a tuft's size since the bounds above only cover their origins.
		const float tuftExtent = 1.5f;
		var bounds = new Aabb(
			min - new Vector3(tuftExtent, 0f, tuftExtent),
			(max - min) + new Vector3(tuftExtent * 2f, tuftExtent, tuftExtent * 2f));

		return new MultiMeshInstance3D
		{
			Multimesh = new MultiMesh
			{
				TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
				Mesh = _grass3,
				InstanceCount = tufts.Count,
				Buffer = buffer,
				CustomAabb = bounds,
			},
			MaterialOverride = _grassMaterial,
			CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
			// Measured to the middle of the chunk: its nearest tufts have to be gone by then as well.
			VisibilityRangeEnd = GRASS_FADE_END + bounds.Size.Length() / 2f,
		};
	}

	private Node3D PreparePlainBlock(MapBlock[][] map, int i, int j)
	{
        var r = (Node3D)_grassP.Instantiate();
        r.Translate(map[i][j].GlobalPosition);
        return r;
    }

	private IList<Node3D> PrepareDetailedPlainBlocks(MapBlock[][] map, int i, int j, List<Transform3D> grassInstances)
	{
		const int s = MapConstants.BIOMEHEATMAPSCALE;
		var subBlockSize = (float)MapConstants.BLOCK_SIZE / s;
		IList<Node3D> result = new List<Node3D>();

		// Build a single, smooth terrain mesh for this map block from the height-field samples.
		// We create a (s+1)x(s+1) vertex grid by averaging the surrounding cell heights at each corner.
		if (map[i][j].BiomeInfo == null)
			return result;

		var grounds = map[i][j].BiomeInfo.Where(bi => bi.Type == BiomeDataType.GROUND).ToList();
		if (grounds.Count == 0)
			return result;

		// We need boundary vertices to match neighboring blocks.
		// Instead of using only this block's (s x s) samples, sample heights in *global cell space*
		// so both adjacent blocks compute the exact same height for shared corners.
		var hcellCache = new Dictionary<Vector2I, float[,]>();

		float[,] GetHCellForBlock(int bi, int bj)
		{
			var key = new Vector2I(bi, bj);
			if (hcellCache.TryGetValue(key, out var cached))
				return cached;

			var arr = new float[s, s];
			if (bi >= 0 && bi < map.Length && bj >= 0 && bj < map[0].Length && map[bi][bj].BiomeInfo != null)
			{
				foreach (var g in map[bi][bj].BiomeInfo.Where(bi2 => bi2.Type == BiomeDataType.GROUND))
				{
					var ix = Mathf.Clamp((int)g.LocalCoord.X, 0, s - 1);
					var iz = Mathf.Clamp((int)g.LocalCoord.Z, 0, s - 1);
					arr[ix, iz] = g.LocalCoord.Y;
				}
			}

			hcellCache[key] = arr;
			return arr;
		}

		float CellHeightGlobal(int globalCellX, int globalCellZ)
		{
			// Map cell indices -> block indices + local cell indices
			if (globalCellX < 0 || globalCellZ < 0)
				return 0f;

			int bi = globalCellX / s;
			int bj = globalCellZ / s;
			if (bi < 0 || bi >= map.Length || bj < 0 || bj >= map[0].Length)
				return 0f;

			int lx = globalCellX - (bi * s);
			int lz = globalCellZ - (bj * s);
			var hc = GetHCellForBlock(bi, bj);
			return hc[lx, lz];
		}

		float CornerHeight(int cx, int cz)
		{
			// Corner (cx,cz) is shared by up to 4 adjacent cells.
			// Sample those cells in global space so seams line up between blocks.
			int baseGX = i * s + cx;
			int baseGZ = j * s + cz;

			float sum = 0f;
			int count = 0;
			for (int dx = -1; dx <= 0; dx++)
			{
				for (int dz = -1; dz <= 0; dz++)
				{
					int cellGX = baseGX + dx;
					int cellGZ = baseGZ + dz;
					// Only include valid cells (within overall map)
					if (cellGX >= 0 && cellGZ >= 0)
					{
						int bi = cellGX / s;
						int bj = cellGZ / s;
						if (bi >= 0 && bi < map.Length && bj >= 0 && bj < map[0].Length)
						{
							sum += CellHeightGlobal(cellGX, cellGZ);
							count++;
						}
					}
				}
			}

			// Fallback shouldn't happen if your height is never 0 and data is complete,
			// but keep it safe.
			return count > 0 ? (sum / count) : 0f;
		}

		// Build mesh
		var st = new SurfaceTool();
		st.Begin(Mesh.PrimitiveType.Triangles);
		st.SetMaterial(_groundMaterial);

		// Cache vertices for indexing
		var verts = new Vector3[s + 1, s + 1];
		var uvs = new Vector2[s + 1, s + 1];

		var originX = map[i][j].Coordinates.X * MapConstants.BLOCK_SIZE;
		var originZ = map[i][j].Coordinates.Y * MapConstants.BLOCK_SIZE;

		for (int x = 0; x <= s; x++)
		{
			for (int z = 0; z <= s; z++)
			{
				var h = CornerHeight(x, z);
				verts[x, z] = new Vector3(originX + x * subBlockSize, h, originZ + z * subBlockSize);
				uvs[x, z] = new Vector2((float)x / s, (float)z / s);
			}
		}

		// Triangulate grid: (s x s) quads -> 2 triangles each
		for (int x = 0; x < s; x++)
		{
			for (int z = 0; z < s; z++)
			{
				// Quad corners
				var v00 = verts[x, z];
				var v10 = verts[x + 1, z];
				var v01 = verts[x, z + 1];
				var v11 = verts[x + 1, z + 1];

				var uv00 = uvs[x, z];
				var uv10 = uvs[x + 1, z];
				var uv01 = uvs[x, z + 1];
				var uv11 = uvs[x + 1, z + 1];

				// Triangle 1: v00, v10, v01
				st.SetUV(uv00);
				st.AddVertex(v00);
				st.SetUV(uv10);
				st.AddVertex(v10);
				st.SetUV(uv01);
				st.AddVertex(v01);

				// Triangle 2: v10, v11, v01
				st.SetUV(uv10);
				st.AddVertex(v10);
				st.SetUV(uv11);
				st.AddVertex(v11);
				st.SetUV(uv01);
				st.AddVertex(v01);
			}
		}

		st.GenerateNormals();
		var mesh = st.Commit();

		var terrain = new MeshInstance3D();
		terrain.Layers |= GROUND_RENDER_LAYER;
		terrain.Mesh = mesh;
		terrain.CreateConvexCollision();

		// Scatter this block's grass tufts into its chunk's list, which becomes a MultiMesh in
		// BuildGrassChunk() once the chunk's blocks have all been visited.
		// Seeded from the block coordinates so every peer builds the identical level.
		const int grassPerSubBlock = 256;
		if (grassInstances == null)
		{
			result.Add(terrain);
			return result;
		}

		var rng = new RandomNumberGenerator();
		rng.Seed = (ulong)((long)map[i][j].Coordinates.X * 73856093 ^ (long)map[i][j].Coordinates.Y * 19349663);

		for (int x = 0; x < s; x++)
		{
			for (int z = 0; z < s; z++)
			{
				for (int n = 0; n < grassPerSubBlock; n++)
				{
					var fx = rng.Randf();
					var fz = rng.Randf();

					// Sample the height off the same two triangles the terrain mesh is built
					// from (diagonal runs v10 -> v01), not a bilinear average - on sloped
					// blocks the two disagree by more than a tuft is tall and grass sinks.
					float h;
					if (fx + fz < 1f)
						h = verts[x, z].Y
							+ fx * (verts[x + 1, z].Y - verts[x, z].Y)
							+ fz * (verts[x, z + 1].Y - verts[x, z].Y);
					else
						h = verts[x + 1, z + 1].Y
							+ (1f - fx) * (verts[x, z + 1].Y - verts[x + 1, z + 1].Y)
							+ (1f - fz) * (verts[x + 1, z].Y - verts[x + 1, z + 1].Y);

					var pos = new Vector3(
						originX + (x + fx) * subBlockSize,
						h,
						originZ + (z + fz) * subBlockSize);

					// Build the basis separately - Transform3D.Rotated() pivots on the world origin
					var basis = Basis.Identity
						.Rotated(Vector3.Up, rng.RandfRange(0f, Mathf.Tau))
						.Scaled(Vector3.One * rng.RandfRange(0.8f, 1.4f));

					grassInstances.Add(new Transform3D(basis, pos));
				}
			}
		}

		result.Add(terrain);
		return result;
	}
	
	

	/*	private IList<Node3D> PrepareDetailedPlainBlocks(MapBlock[][] map, int i, int j)
	   {
	   const float subBlockSize = (float)MapConstants.BLOCK_SIZE / (float)MapConstants.BIOMEHEATMAPSCALE;
	   IList<Node3D> result = new List<Node3D>();
	   
	   var grass = new StandardMaterial3D() { AlbedoColor = Colors.DarkGreen };
	   
	   //var r = (Node3D)_grassP.Instantiate();
	   if (map[i][j].BiomeInfo != null)
	   {
	   var grounds = map[i][j].BiomeInfo.Where(bi => bi.Type == BiomeDataType.GROUND);
	   foreach (var g in grounds)
	   {
	   var box = new MeshInstance3D();
	   box.Mesh = new BoxMesh();
	   ((BoxMesh)box.Mesh).Size = new Vector3(subBlockSize, g.LocalCoord.Y, subBlockSize);
	   box.Position = new(map[i][j].Coordinates.X * MapConstants.BLOCK_SIZE + g.LocalCoord.X * subBlockSize + subBlockSize/2, g.LocalCoord.Y/2, map[i][j].Coordinates.Y * MapConstants.BLOCK_SIZE + g.LocalCoord.Z * subBlockSize + subBlockSize/2);
	   ((BoxMesh)box.Mesh).SetMaterial(grass);
	   result.Add(box);
	   }
	   }
	   
	   return result;
	   }
	 */
	
	private Node3D PrepareRiverBlock(MapBlock[][] map, int i, int j)
	{
		if (((i - 1) >= 0 && map[i - 1][j].BlockType == MapBlockType.RIVER) &&
		    ((i + 1) < map.Length && map[i + 1][j].BlockType == MapBlockType.RIVER))
		{
			var r = (Node3D)_riverS.Instantiate();
            r.Position = (new Vector3(i * MapConstants.BLOCK_SIZE, 0, j * MapConstants.BLOCK_SIZE));
            return r;
		}

		if (((j - 1) >= 0 && map[i][j - 1].BlockType == MapBlockType.RIVER) && ((j + 1) < map.Length && map[i][j + 1].BlockType == MapBlockType.RIVER))
		{
			var r = (Node3D)_riverS.Instantiate();
			r.RotateY((float)Math.PI / 2);
            r.Position = (new Vector3(i * MapConstants.BLOCK_SIZE, 0, j * MapConstants.BLOCK_SIZE));
            return r;
		}

		if (((i - 1) >= 0 && map[i - 1][j].BlockType == MapBlockType.RIVER) &&
		    ((j - 1) >= 0 && map[i][j - 1].BlockType == MapBlockType.RIVER))
		{
			var r = (Node3D)_riverT.Instantiate();
            r.Position = (new Vector3(i * MapConstants.BLOCK_SIZE, 0, j * MapConstants.BLOCK_SIZE));
            return r;
		}

		if (((i - 1) >= 0 && map[i - 1][j].BlockType == MapBlockType.RIVER) && ((j + 1) < map.Length && map[i][j + 1].BlockType == MapBlockType.RIVER))
		{
			var r = (Node3D)_riverT.Instantiate();
            r.RotateY((float)Math.PI / 2);
            r.Position = (new Vector3(i * MapConstants.BLOCK_SIZE, 0, j * MapConstants.BLOCK_SIZE));
            return r;
		}

		if (((i + 1) < map.Length && map[i + 1][j].BlockType == MapBlockType.RIVER) && ((j + 1) < map.Length && map[i][j + 1].BlockType == MapBlockType.RIVER))
		{
			var r = (Node3D)_riverT.Instantiate();
            r.RotateY((float)Math.PI);
            r.Position = (new Vector3(i * MapConstants.BLOCK_SIZE, 0, j * MapConstants.BLOCK_SIZE));
            return r;
		}

		if (((i + 1) < map.Length && map[i + 1][j].BlockType == MapBlockType.RIVER) && ((j - 1) >= 0 && map[i][j - 1].BlockType == MapBlockType.RIVER))
		{
			var r = (Node3D)_riverT.Instantiate();
            r.RotateY((float)(3 * Math.PI / 2));

            r.Position = (new Vector3(i * MapConstants.BLOCK_SIZE, 0, j * MapConstants.BLOCK_SIZE));
            return r;
		}
        if (((i - 1) >= 0 && map[i - 1][j].BlockType == MapBlockType.RIVER) ||
            ((i + 1) < map.Length && map[i + 1][j].BlockType == MapBlockType.RIVER))
        {
            var r = (Node3D)_riverS.Instantiate();
            r.Position = (new Vector3(i * MapConstants.BLOCK_SIZE, 0, j * MapConstants.BLOCK_SIZE));
            return r;
        }
        if (((j - 1) >= 0 && map[i][j - 1].BlockType == MapBlockType.RIVER) || ((j + 1) < map.Length && map[i][j + 1].BlockType == MapBlockType.RIVER))
        {
            var r = (Node3D)_riverS.Instantiate();
            r.RotateY((float)Math.PI / 2);
            r.Position = (new Vector3(i * MapConstants.BLOCK_SIZE, 0, j * MapConstants.BLOCK_SIZE));
            return r;
        }

        return null;
	}

	public Player SpawnPlayer(Vector2 globalFlatPosition, TeamMembership team = TeamMembership.BLUE)
	{
		var player = (Player)_playerScene.Instantiate();
		// Before AddChild: Player._Ready checks whether we own its input.
		player.PlayerId = Multiplayer.GetUniqueId();
		player.Team = team;
		GetNode<Node>("Players").AddChild(player);
		player.GlobalPosition = new Vector3(globalFlatPosition.X, 0, globalFlatPosition.Y);
		return player;
	}
}
