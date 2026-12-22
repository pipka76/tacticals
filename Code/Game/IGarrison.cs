using System.Collections.Generic;
using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// A built structure soldiers man (tower, turret, trench), as its <see cref="BuildSite"/> replicates
/// it: the game server reads who stands where and how the gun points, a player's copy is shown the same.
/// </summary>
public interface IGarrison
{
    /// <summary>Who mans it, by place: a trench's posts in order, null where nobody stands.</summary>
    IReadOnlyList<TeamEntity> Crew { get; }

    /// <summary>
    /// Player's copy only: those manning it now, by place; null where nobody stands or where the man
    /// isn't on this machine (out of our sight).
    /// </summary>
    void ShowCrew(IReadOnlyList<TeamEntity> crew);

    /// <summary>The gun's pose, if it has one: turn and elevation in radians, then the rounds fired so far.</summary>
    Vector3 GunPose { get => Vector3.Zero; set { } }
}
