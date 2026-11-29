using System;
using Godot;

namespace tacticals.Code.Maps.Generators;

/// <summary>
/// Ground heights for a procedural map, one per biome sample cell (BIOMEHEATMAPSCALE per block edge).
///
/// The interior is fractal noise around a base level, so it rises into hills and drops into dips at
/// random; a band along every map edge is held flat at the base level and blends into the noise
/// further in. Heights are metres and never below zero (off the map counts as height 0).
/// A new seed every call - the game server generates once and sends the result to the players.
/// </summary>
public static class HeightmapGenerator
{
    /// <summary>Largest rise or dip from the base level, in metres.</summary>
    private const float AMPLITUDE = 40f;
    /// <summary>The level the edges sit at; equal to AMPLITUDE so the deepest dip stays at or above 0.</summary>
    private const float BASE_LEVEL = AMPLITUDE;
    /// <summary>Fully flat band along each edge, in metres.</summary>
    private const float FLAT_BAND = 5 * MapConstants.BLOCK_SIZE;
    /// <summary>Width over which the flat band blends into the full relief, in metres.</summary>
    private const float BLEND_BAND = 10 * MapConstants.BLOCK_SIZE;
    /// <summary>Typical size of a hill or valley, in metres; varied a little per map.</summary>
    private const float FEATURE_SIZE = 400f;
    private const float FEATURE_SIZE_VARIATION = 0.3f;
    private const int OCTAVES = 5;

    /// <param name="resolution">Sample cells across the map (blocks x BIOMEHEATMAPSCALE).</param>
    /// <param name="cellSize">Size of one sample cell in metres.</param>
    /// <returns>Heights indexed [x, y].</returns>
    public static float[,] Generate(Vector2I resolution, float cellSize)
    {
        var rnd = Random.Shared;
        float featureSize = FEATURE_SIZE * (1f + FEATURE_SIZE_VARIATION * (2f * rnd.NextSingle() - 1f));

        var noise = new FastNoiseLite
        {
            Seed = rnd.Next(),
            NoiseType = FastNoiseLite.NoiseTypeEnum.SimplexSmooth,
            FractalType = FastNoiseLite.FractalTypeEnum.Fbm,
            FractalOctaves = OCTAVES,
            Frequency = 1f / featureSize
        };

        float sizeX = resolution.X * cellSize;
        float sizeY = resolution.Y * cellSize;
        var heights = new float[resolution.X, resolution.Y];

        for (int x = 0; x < resolution.X; x++)
        {
            for (int y = 0; y < resolution.Y; y++)
            {
                // Sample at the cell centre, in world metres.
                float wx = (x + 0.5f) * cellSize;
                float wy = (y + 0.5f) * cellSize;

                float toEdge = Mathf.Min(Mathf.Min(wx, sizeX - wx), Mathf.Min(wy, sizeY - wy));
                float mask = Mathf.SmoothStep(FLAT_BAND, FLAT_BAND + BLEND_BAND, toEdge);

                float relief = Mathf.Clamp(noise.GetNoise2D(wx, wy), -1f, 1f) * AMPLITUDE;
                heights[x, y] = BASE_LEVEL + mask * relief;
            }
        }

        return heights;
    }
}
