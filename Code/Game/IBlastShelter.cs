using System.Collections.Generic;
using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// Something that keeps a blast off those in it although they are out in the open - a trench. Asked
/// by every explosion before it judges anyone (ProjectileManager.Explode).
/// </summary>
public interface IBlastShelter
{
    /// <summary>Adds to <paramref name="into"/> whoever in it a blast at <paramref name="center"/> does not reach.</summary>
    void AddSheltered(Vector3 center, HashSet<TeamEntity> into);
}
