using System;
using System.Collections.Generic;
using Godot;

/// <summary>
/// The sea around a procedural map - scenery only. It has no colliders, nothing paths over it and
/// the minimap does not know it: the playable map ends at its edge exactly as before.
///
/// Two meshes in world space, both a grid around the map with the map's own rectangle left out
/// (so the water never floods dips inside the map): a water surface just below the map's edge
/// level (water.gdshader), and a sandy seabed that starts at the edge level and falls away, so
/// the shore is a narrow beach right outside the map and the water deepens out to sea.
/// The grid is fine near the map, where waves and the shoreline are seen, and coarse far out.
/// </summary>
public partial class OceanBorder : Node3D
{
    /// <summary>Fine grid reaches this far out from the map edge, in metres.</summary>
    private const float NEAR = 600f;
    /// <summary>The sea ends this far out - past the camera's far plane in practice.</summary>
    private const float FAR = 6000f;
    private const float STEP = 15f;
    /// <summary>How far below the map's edge the water stands.</summary>
    private const float WATER_BELOW_EDGE = 0.6f;
    /// <summary>The seabed falls <see cref="SEABED_DEPTH"/> over this distance from the edge.</summary>
    private const float SHORE_WIDTH = 150f;
    private const float SEABED_DEPTH = 25f;

    /// <param name="sizeX">Map extent along X, metres (the map spans 0..sizeX).</param>
    /// <param name="sizeZ">Map extent along Z, metres.</param>
    /// <param name="edgeHeight">Ground height along the map edge.</param>
    public static OceanBorder Create(float sizeX, float sizeZ, float edgeHeight)
    {
        var ocean = new OceanBorder { Name = "OceanBorder" };
        var xs = Breakpoints(sizeX);
        var zs = Breakpoints(sizeZ);

        float level = edgeHeight - WATER_BELOW_EDGE;
        var seabed = new MeshInstance3D
        {
            Name = "Seabed",
            Mesh = BuildGrid(xs, zs, sizeX, sizeZ,
                (x, z) => edgeHeight - SEABED_DEPTH * Mathf.SmoothStep(0f, SHORE_WIDTH, OutsideDistance(x, z, sizeX, sizeZ))),
            MaterialOverride = new StandardMaterial3D
            {
                AlbedoColor = new Color(0.76f, 0.70f, 0.52f),
                Roughness = 1f
            }
        };
        ocean.AddChild(seabed);

        var water = new MeshInstance3D
        {
            Name = "Water",
            Mesh = BuildGrid(xs, zs, sizeX, sizeZ, (_, _) => level),
            MaterialOverride = WaterMaterial(),
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
        ocean.AddChild(water);

        return ocean;
    }

    /// <summary>Distance from (x, z) to the map rectangle; 0 on or inside it.</summary>
    private static float OutsideDistance(float x, float z, float sizeX, float sizeZ)
    {
        float dx = Mathf.Max(0f, Mathf.Max(-x, x - sizeX));
        float dz = Mathf.Max(0f, Mathf.Max(-z, z - sizeZ));
        return Mathf.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>
    /// Grid lines along one axis: every <see cref="STEP"/> metres from NEAR before the map to NEAR
    /// past it (exactly on 0 and size, so the hole matches the map), then widening out to FAR.
    /// </summary>
    private static List<float> Breakpoints(float size)
    {
        var points = new List<float>();
        for (float d = FAR; d > NEAR; d /= 1.6f)
            points.Add(-d);
        for (float v = -NEAR; v < 0f; v += STEP)
            points.Add(v);
        points.Add(0f);
        for (float v = STEP; v < size; v += STEP)
            points.Add(v);
        points.Add(size);
        for (float v = size + STEP; v <= size + NEAR; v += STEP)
            points.Add(v);
        var outer = new List<float>();
        for (float d = FAR; d > NEAR; d /= 1.6f)
            outer.Add(size + d);
        outer.Reverse();
        points.AddRange(outer);
        return points;
    }

    /// <summary>A height-field grid over the breakpoints, leaving out every quad inside the map.</summary>
    private static ArrayMesh BuildGrid(List<float> xs, List<float> zs, float sizeX, float sizeZ, Func<float, float, float> height)
    {
        int nx = xs.Count, nz = zs.Count;
        var verts = new Vector3[nx * nz];
        var normals = new Vector3[nx * nz];

        for (int i = 0; i < nx; i++)
        {
            for (int j = 0; j < nz; j++)
            {
                float x = xs[i], z = zs[j];
                verts[i * nz + j] = new Vector3(x, height(x, z), z);

                const float e = 1f;
                var n = new Vector3(height(x - e, z) - height(x + e, z), 2f * e, height(x, z - e) - height(x, z + e));
                normals[i * nz + j] = n.Normalized();
            }
        }

        var indices = new List<int>();
        for (int i = 0; i < nx - 1; i++)
        {
            for (int j = 0; j < nz - 1; j++)
            {
                bool insideMap = xs[i] >= 0f && xs[i + 1] <= sizeX && zs[j] >= 0f && zs[j + 1] <= sizeZ;
                if (insideMap)
                    continue;

                int v00 = i * nz + j, v10 = (i + 1) * nz + j, v01 = i * nz + j + 1, v11 = (i + 1) * nz + j + 1;
                // Same winding as the terrain blocks (Plains.PrepareDetailedPlainBlocks).
                indices.Add(v00); indices.Add(v10); indices.Add(v01);
                indices.Add(v10); indices.Add(v11); indices.Add(v01);
            }
        }

        var arrays = new Godot.Collections.Array();
        arrays.Resize((int)Mesh.ArrayType.Max);
        arrays[(int)Mesh.ArrayType.Vertex] = verts;
        arrays[(int)Mesh.ArrayType.Normal] = normals;
        arrays[(int)Mesh.ArrayType.Index] = indices.ToArray();

        var mesh = new ArrayMesh();
        mesh.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        return mesh;
    }

    private static ShaderMaterial WaterMaterial()
    {
        var material = new ShaderMaterial { Shader = GD.Load<Shader>("res://Assets/Maps/Nature/water.gdshader") };
        material.SetShaderParameter("normal_a", RippleTexture(1));
        material.SetShaderParameter("normal_b", RippleTexture(2));
        return material;
    }

    /// <summary>A tiling normal map of soft noise for the ripples.</summary>
    private static NoiseTexture2D RippleTexture(int seed)
    {
        return new NoiseTexture2D
        {
            Width = 512,
            Height = 512,
            Seamless = true,
            AsNormalMap = true,
            BumpStrength = 6f,
            GenerateMipmaps = true,
            Noise = new FastNoiseLite
            {
                Seed = seed,
                NoiseType = FastNoiseLite.NoiseTypeEnum.Simplex,
                Frequency = 0.012f,
                FractalOctaves = 3
            }
        };
    }
}
