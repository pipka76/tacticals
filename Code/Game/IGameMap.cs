using System.Collections.Generic;
using Godot;
using tacticals.Code.Game;

/// <summary>A player's base: where their army started, marked by a flag in their team's colour.</summary>
public readonly record struct TeamBase(TeamMembership Team, Vector2 Position);

public interface IGameMap
{
    /// <summary>
    /// The level's pathfinding grid: cell passability per MovementDomain, plus the per-cell
    /// terrain speed factor. Populated during GenerateLevel.
    /// </summary>
    FlowFieldManager PathField { get; }

    IEnumerable<TeamEntity> GetEntities(TeamMembership? memberOf = null);
    /// <summary>All of them, without anything made anew (EntityList): for what runs every frame.</summary>
    TeamEntity[] Entities { get; }
    /// <summary>Spawns the local player, owned by this peer (1 when offline).</summary>
    Player SpawnPlayer(Vector2 globalFlatPosition, TeamMembership team = TeamMembership.BLUE);
    public void SpawnEntity(Node3D entity, Vector2 globalFlatPosition);
    void GenerateLevel();
    /// <summary>Like GenerateLevel, but builds the level from a map generated elsewhere (the game server).</summary>
    void LoadLevel(MapBlock[][] map);
    void ToggleMinimap();
    float GetTerrainHeight(Vector2 coords);
    /// <summary>The playable area in world XZ: the map spans 0..WorldSize. Zero before a level is built.</summary>
    Vector2 WorldSize { get; }
    /// <summary>The players' bases, flagged on the level and on the minimap (BattleHud). Empty on maps without them.</summary>
    IReadOnlyList<TeamBase> Bases => System.Array.Empty<TeamBase>();
    /// <summary>Where the villagers' camp is (Campsite), or null on maps without one.</summary>
    Vector2? Camp => null;
    /// <summary>Folder of the music played while this level is on (MusicPlayer); null keeps the menu music.</summary>
    string MusicDir => null;
}