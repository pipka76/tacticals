using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// A fixed post that looks out for its team - the tower through its slits, the turret along its
/// barrel. Spotting asks the post instead of the soldier manning it, so the minimap shows what the
/// post really sees: its own range, arc and eye, the same view its gunnery uses.
/// </summary>
public interface ILookout
{
    /// <summary>Finished, not wrecked, and manned by someone alive: it is looking out.</summary>
    bool IsWatching { get; }

    /// <summary>Who mans it. He spots through the post, never on his own as well.</summary>
    TeamEntity Watcher { get; }

    /// <summary>Whether <paramref name="target"/> is in range, in the arc and in sight. Team is not judged here.</summary>
    bool Sees(TeamEntity target);

    /// <summary>Whether a spot on the ground is in range, in the arc and not hidden by the environment.</summary>
    bool SeesPoint(Vector3 point);
}
