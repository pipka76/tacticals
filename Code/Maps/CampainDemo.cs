using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using tacticals.Code.Game;
using tacticals.Code.Maps;

public partial class CampainDemo :  Node3D, IGameMap
{
    private PackedScene _playerScene = GD.Load<PackedScene>("res://Scenes/Game/Player.tscn");
    //private PackedScene _teamflag, _tank, _tower, _bunker, _treeB1, _treeB2, _treeC1, _treeC2, _treeC3, _treeC4, _treeC5, _treeC6;
    private Node _entities;
    private MapBlock[][] _map;
    private PackedScene _grassP, _riverS, _riverT;
    private FlowFieldManager _mgr = new FlowFieldManager();

    public FlowFieldManager PathField => _mgr;

    public override void _Ready()
    {
        _entities = GetNode<Node>("Entities");
        _entityList = new EntityList(_entities);
    }

    public void GenerateLevel()
    {
        var mm = new MapGenerator(100, 100);
        var gm = GetNode<Node3D>("TestingFlatGround");
        var meshes = gm.FindChildren("*", "MeshInstance3D", recursive: true, owned: false);
        _map = mm.MapExistingSurface(_mgr, meshes);

        LoadResources();

        // The hand-placed trees, so tanks and blasts can fell them.
        var forest = new Forest { Name = "Forest" };
        AddChild(forest);
        foreach (var tree in GetNode("Trees").FindChildren("*", "", recursive: true, owned: false).OfType<ForestTree>())
            forest.Register(tree);

        // Offline sandbox: a row of targets that never shoot back, for trying weapons out on.
        if (Multiplayer.MultiplayerPeer is OfflineMultiplayerPeer)
            TargetRange.Build(this);
		
        if (_map != null && DisplayServer.GetName() != "headless")
        {
            BattleHud.Current?.Open(_map);
            AddChild(FogOfWar.Create(_map));
        }
    }

    public void ToggleMinimap()
    {
        BattleHud.Current?.ToggleMap();
    }
    
    private void LoadResources()
    {
    }

    private EntityList _entityList;
    public TeamEntity[] Entities => _entityList.All;

    public IEnumerable<TeamEntity> GetEntities(TeamMembership? memberOf = null)
    {
        return memberOf is { } team ? Entities.Where(te => te.IsMemberOf(team)) : Entities;
    }
    
    public Player SpawnPlayer(Vector2 globalFlatPosition, TeamMembership team = TeamMembership.BLUE)
    {
        var player = (Player)_playerScene.Instantiate();
        // Before AddChild: Player._Ready checks whether we own its input.
        player.PlayerId = Multiplayer.GetUniqueId();
        player.Team = team;
        GetNode<Node>("Players").AddChild(player);
        player.GlobalPosition = new Vector3(globalFlatPosition.X, 0, globalFlatPosition.Y);
        // The empty vehicles and crates standing about are there for the player: known from the start.
        foreach (var entity in GetEntities(TeamMembership.NEUTRAL))
            if (!entity.IsHostileTo(team))
                Spotting.Current?.Reveal(team, entity);
        return player;
    }

    public void SpawnEntity(Node3D entity, Vector2 globalFlatPosition)
    {
        var b = new Vector2I((int)(globalFlatPosition.X / MapConstants.BLOCK_SIZE),(int)(globalFlatPosition.Y/MapConstants.BLOCK_SIZE));
        _entities.AddChild(entity);
        entity.GlobalPosition = new Vector3(globalFlatPosition.X, _map[b.X][b.Y].GlobalPosition.Y, globalFlatPosition.Y);
    }

    public void LoadLevel(MapBlock[][] map)
    {
        // Authored level; there is no generated map to load.
        GenerateLevel();
    }


    /// <inheritdoc />
    public Vector2 WorldSize => _map == null || _map.Length == 0
        ? Vector2.Zero
        : new Vector2(_map.Length * MapConstants.BLOCK_SIZE, _map[0].Length * MapConstants.BLOCK_SIZE);

    public float GetTerrainHeight(Vector2 coords)
    {
        return 0;
    }

}
