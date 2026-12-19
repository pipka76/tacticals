using System.Collections.Generic;
using Godot;

namespace tacticals.Code.Maps;

/// <summary>
/// Holes in the level's ground where something is sunk into it (a trench), cut by the ground and
/// grass shaders (ground_holes.gdshaderinc) rather than in the terrain mesh. The level hands over
/// its materials with <see cref="SetMaterials"/>; whatever is sunk in adds its hole and removes it
/// when it goes. Looks only: the ground's collider stays whole.
/// </summary>
public static class GroundHoles
{
    /// <summary>Same as MAX_GROUND_HOLES in the shader; holes past it are not cut.</summary>
    public const int MAX = 32;

    public struct Hole
    {
        /// <summary>Middle of the opening, world space.</summary>
        public Vector3 Center;
        /// <summary>Turn about Y, radians (as Node3D.GlobalRotation.Y).</summary>
        public float Yaw;
        /// <summary>Half the opening along the hole's own X and Z.</summary>
        public Vector2 HalfSize;
        /// <summary>How far below and above <see cref="Center"/> the ground is cut.</summary>
        public float Below, Above;
    }

    private static readonly Dictionary<ulong, Hole> Holes = new();
    private static readonly List<ShaderMaterial> Materials = new();

    /// <summary>The materials of the level now built (ground, grass); replaces the last level's.</summary>
    public static void SetMaterials(params ShaderMaterial[] materials)
    {
        Materials.Clear();
        foreach (var m in materials)
            if (m != null)
                Materials.Add(m);
        Push();
    }

    /// <summary>Cuts (or moves) the hole kept for <paramref name="owner"/>.</summary>
    public static void Set(GodotObject owner, Hole hole)
    {
        Holes[owner.GetInstanceId()] = hole;
        Push();
    }

    public static void Remove(GodotObject owner)
    {
        if (Holes.Remove(owner.GetInstanceId()))
            Push();
    }

    private static void Push()
    {
        var at = new Vector4[MAX];
        var size = new Vector4[MAX];
        int n = 0;
        foreach (var hole in Holes.Values)
        {
            if (n == MAX)
                break;
            at[n] = new Vector4(hole.Center.X, hole.Center.Y, hole.Center.Z, hole.Yaw);
            size[n] = new Vector4(hole.HalfSize.X, hole.HalfSize.Y, hole.Below, hole.Above);
            n++;
        }

        foreach (var material in Materials)
        {
            if (!GodotObject.IsInstanceValid(material))
                continue;
            material.SetShaderParameter("hole_count", n);
            material.SetShaderParameter("hole_at", at);
            material.SetShaderParameter("hole_size", size);
        }
    }
}
