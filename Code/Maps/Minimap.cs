using System.Collections.Generic;
using Godot;
using System;
using tacticals.Code.Maps;
using static MapBlock;

/// <summary>
/// Renders the minimap picture of a map, in the flat low-poly look of the models: height as
/// terraced flat bands with a dark lip on each step's shadow side (like the tree tiers), forests
/// as rounded raised blobs terraced the same way in their own greens, rivers in the water's teal, and a sand + sea ring around the map like
/// the level's OceanBorder. Shown in PrepareForBattle and in the battle HUD (BattleHud).
/// </summary>
public static class Minimap
{
    /// <summary>Image pixels per map block.</summary>
    private const int BlockPixels = 8;
    /// <summary>Sea ring around the map, in pixels (sand beach included).</summary>
    private const int Margin = 16;
    private const int BeachPixels = 3;
    /// <summary>Height bands the map's height range is split into, here and on the level's ground (Plains).</summary>
    public const int Bands = 7;
    /// <summary>Width of the shadow lip on a step / of a forest's shadow, in pixels.</summary>
    private const int Lip = 2;

    // Sampled from the game's materials: ground, tree crowns (lit / tier underside),
    // water.gdshader shallow colour, OceanBorder sand, the sea as rendered.
    public static readonly Color[] BandColors =
    {
        new("#5c9e45"), new("#6ba64a"), new("#7eab52"), new("#93ae5c"),
        new("#a8ad68"), new("#b9aa7a"), new("#cbc2a6"),
    };
    // Forest by height band, low to high, around the tree crowns' green.
    private static readonly Color[] ForestColors =
    {
        new("#2f6236"), new("#386b3b"), new("#3e7340"), new("#4a7c45"),
        new("#56844a"), new("#638c50"), new("#719457"),
    };
    /// <summary>The crowns' shaded rim on the south-east edge of a forest.</summary>
    private const float ForestRimShade = 0.62f;
    private static readonly Color River = new(0.10f, 0.48f, 0.52f);
    private static readonly Color Stone = new("#7d7468");
    private static readonly Color Sand = new(0.76f, 0.70f, 0.52f);
    private static readonly Color Sea = new("#293d63");
    private const float StepShade = 0.75f;
    private const float ForestShadowOnGround = 0.8f;

    /// <summary>
    /// The map's own area starts this far into the image (as a fraction of the image size, both
    /// axes) and ends as far before its far edge; the rest is the sea ring.
    /// </summary>
    public static float MapInset(MapBlock[][] map) => (float)Margin / (map.Length * BlockPixels + 2 * Margin);

    /// <summary>
    /// Lowest and highest ground of the map: the range the height bands split. The level's ground
    /// shader (Plains) bands world heights by it, so the terrain matches the minimap.
    /// </summary>
    public static (float Min, float Max) HeightRange(MapBlock[][] map) => HeightRange(Heights(map));

    /// <summary>
    /// <see cref="BandColors"/> as a Bands×1 texture, for the ground and grass shaders
    /// (terrain_bands.gdshaderinc): texel i is band i.
    /// </summary>
    public static ImageTexture BandTexture()
    {
        var image = Image.CreateEmpty(Bands, 1, false, Image.Format.Rgb8);
        for (int i = 0; i < Bands; i++)
            image.SetPixel(i, 0, BandColors[i]);
        return ImageTexture.CreateFromImage(image);
    }

    /// <summary>Ground height of every sub-cell (BIOMEHEATMAPSCALE per block and axis).</summary>
    private static float[,] Heights(MapBlock[][] map)
    {
        const int s = MapConstants.BIOMEHEATMAPSCALE;
        var heights = new float[map.Length * s, map[0].Length * s];
        for (int i = 0; i < map.Length; i++)
            for (int j = 0; j < map[0].Length; j++)
                FillHeights(map[i][j], i, j, heights);
        return heights;
    }

    private static (float Min, float Max) HeightRange(float[,] heights)
    {
        float minH = float.MaxValue, maxH = float.MinValue;
        foreach (var height in heights)
        {
            minH = Math.Min(minH, height);
            maxH = Math.Max(maxH, height);
        }
        return (minH, maxH);
    }

    public static Image CreateImage(MapBlock[][] map)
    {
        const int s = MapConstants.BIOMEHEATMAPSCALE;
        int w = map.Length * s;
        int h = map[0].Length * s;

        var heights = Heights(map);
        var (minH, maxH) = HeightRange(heights);
        var forest = new float[w, h];
        var river = new float[w, h];

        for (int i = 0; i < map.Length; i++)
        {
            for (int j = 0; j < map[0].Length; j++)
            {
                var block = map[i][j];
                if (block.BlockType == MapBlockType.RIVER)
                {
                    for (int k = 0; k < s; k++)
                    for (int l = 0; l < s; l++)
                        river[i * s + k, j * s + l] = 1f;
                }

                if (block.BiomeInfo == null)
                    continue;

                // Trees are recorded with a -BLOCK_SIZE/2 offset and may stand in a neighbouring
                // block (see MapGenerator), so place them by world position.
                var origin = block.GlobalPosition;
                foreach (var bd in block.BiomeInfo)
                {
                    if (bd.Type == BiomeDataType.GROUND)
                        continue;
                    var world = origin + bd.LocalCoord;
                    int x = (int)Mathf.Floor(world.X / MapConstants.BLOCK_SIZE * s);
                    int y = (int)Mathf.Floor(world.Z / MapConstants.BLOCK_SIZE * s);
                    if (x >= 0 && x < w && y >= 0 && y < h)
                        forest[x, y] = 1f;
                }
            }
        }

        // Only part of the forest's spots hold a tree (MapConstants.FOREST_DENSITY), each shifted a
        // little, so the trees alone leave the forest full of holes. Closing the mask - grown by a
        // sub-cell, then shrunk back - fills the gaps between them and keeps the forest's outline.
        forest = Morph(Morph(forest, grow: true), grow: false);
        FillSmallHoles(forest, MaxHole);
        // Blurred masks, sampled bilinearly and thresholded, give rounded shapes instead of squares.
        forest = BoxBlur(forest);
        river = BoxBlur(river);
        float range = Math.Max(maxH - minH, 0.001f);

        int mapW = map.Length * BlockPixels;
        int mapH = map[0].Length * BlockPixels;
        float pxPerSub = (float)BlockPixels / s;

        // Per map pixel: band index (-1 water/stone), forest flag.
        var band = new int[mapW, mapH];
        var isForest = new bool[mapW, mapH];
        var flat = new Color[mapW, mapH];
        for (int x = 0; x < mapW; x++)
        {
            for (int y = 0; y < mapH; y++)
            {
                float u = (x + 0.5f) / pxPerSub - 0.5f;
                float v = (y + 0.5f) / pxPerSub - 0.5f;
                var type = map[x / BlockPixels][y / BlockPixels].BlockType;

                if (Sample(river, u, v) >= 0.5f)
                {
                    band[x, y] = -1;
                    flat[x, y] = River;
                    continue;
                }

                if (type != MapBlockType.PLAIN && type != MapBlockType.RIVER)
                {
                    band[x, y] = -1;
                    flat[x, y] = Stone;
                    continue;
                }

                float t = (Sample(heights, u, v) - minH) / range;
                band[x, y] = Math.Min((int)(t * Bands), Bands - 1);
                flat[x, y] = BandColors[band[x, y]];
                isForest[x, y] = Sample(forest, u, v) >= 0.4f;
            }
        }

        int imgW = mapW + 2 * Margin;
        int imgH = mapH + 2 * Margin;
        var data = new byte[imgW * imgH * 4];

        for (int ix = 0; ix < imgW; ix++)
        {
            for (int iy = 0; iy < imgH; iy++)
            {
                int x = ix - Margin, y = iy - Margin;
                Color color;
                if (x < 0 || y < 0 || x >= mapW || y >= mapH)
                {
                    int outside = Math.Max(Math.Max(-x, x - mapW + 1), Math.Max(-y, y - mapH + 1));
                    color = outside <= BeachPixels ? Sand : Sea;
                }
                else if (isForest[x, y])
                {
                    // Forests show the terrain's terraces too, in their own green ramp.
                    color = ForestColors[band[x, y]];
                    if (HigherTowardsLight(band, x, y))
                        color = Scale(color, StepShade);
                    // Raised crowns: the edge facing away from the light (south-east) is in shade.
                    if (!IsForestAt(isForest, x + Lip, y + Lip, mapW, mapH))
                        color = Scale(ForestColors[band[x, y]], ForestRimShade);
                }
                else
                {
                    color = flat[x, y];
                    // Step lip: the terrace one step up towards the light (north-west) shades us.
                    if (band[x, y] >= 0 && HigherTowardsLight(band, x, y))
                        color = Scale(color, StepShade);
                    // Forest shadow cast onto open ground.
                    if (IsForestAt(isForest, x - Lip, y - Lip, mapW, mapH))
                        color = Scale(color, ForestShadowOnGround);
                }

                int o = (iy * imgW + ix) * 4;
                data[o] = (byte)(color.R * 255);
                data[o + 1] = (byte)(color.G * 255);
                data[o + 2] = (byte)(color.B * 255);
                data[o + 3] = 255;
            }
        }

        return Image.CreateFromData(imgW, imgH, false, Image.Format.Rgba8, data);
    }

    private static bool HigherTowardsLight(int[,] band, int x, int y)
    {
        for (int d = 1; d <= Lip; d++)
        {
            int nx = x - d, ny = y - d;
            if (nx < 0 || ny < 0)
                return false;
            if (band[nx, ny] > band[x, y])
                return true;
        }
        return false;
    }

    private static bool IsForestAt(bool[,] forest, int x, int y, int w, int h)
    {
        if (x < 0 || y < 0 || x >= w || y >= h)
            return false;
        return forest[x, y];
    }

    private static Color Scale(Color c, float k) => new(c.R * k, c.G * k, c.B * k);

    /// <summary>Bilinear sample of a sub-cell grid at sub-cell coordinates (cell centres on integers).</summary>
    private static float Sample(float[,] grid, float u, float v)
    {
        int w = grid.GetLength(0), h = grid.GetLength(1);
        u = Mathf.Clamp(u, 0f, w - 1);
        v = Mathf.Clamp(v, 0f, h - 1);
        int x0 = (int)u, y0 = (int)v;
        int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        float fx = u - x0, fy = v - y0;
        float top = Mathf.Lerp(grid[x0, y0], grid[x1, y0], fx);
        float bottom = Mathf.Lerp(grid[x0, y1], grid[x1, y1], fx);
        return Mathf.Lerp(top, bottom, fy);
    }

    /// <summary>Largest empty patch inside a forest (in sub-cells) that is filled in rather than drawn as a clearing.</summary>
    private const int MaxHole = 6;

    /// <summary>
    /// Fills every empty patch of at most <paramref name="maxSize"/> cells that the mask encloses
    /// (touching neither the grid's edge nor more open ground).
    /// </summary>
    private static void FillSmallHoles(float[,] grid, int maxSize)
    {
        int w = grid.GetLength(0), h = grid.GetLength(1);
        var seen = new bool[w, h];
        var patch = new List<Vector2I>();
        var stack = new Stack<Vector2I>();
        for (int x = 0; x < w; x++)
        for (int y = 0; y < h; y++)
        {
            if (seen[x, y] || grid[x, y] >= 0.5f)
                continue;

            patch.Clear();
            bool open = false;
            seen[x, y] = true;
            stack.Push(new Vector2I(x, y));
            while (stack.Count > 0)
            {
                var c = stack.Pop();
                if (patch.Count <= maxSize)
                    patch.Add(c);
                else
                    open = true;
                foreach (var d in new[] { Vector2I.Left, Vector2I.Right, Vector2I.Up, Vector2I.Down })
                {
                    var n = c + d;
                    if (n.X < 0 || n.Y < 0 || n.X >= w || n.Y >= h)
                    {
                        open = true;
                        continue;
                    }
                    if (seen[n.X, n.Y] || grid[n.X, n.Y] >= 0.5f)
                        continue;
                    seen[n.X, n.Y] = true;
                    stack.Push(n);
                }
            }

            if (!open && patch.Count <= maxSize)
                foreach (var c in patch)
                    grid[c.X, c.Y] = 1f;
        }
    }

    /// <summary>3×3 max (<paramref name="grow"/>) or min of each cell; off the grid counts as nothing.</summary>
    private static float[,] Morph(float[,] grid, bool grow)
    {
        int w = grid.GetLength(0), h = grid.GetLength(1);
        var result = new float[w, h];
        for (int x = 0; x < w; x++)
        {
            for (int y = 0; y < h; y++)
            {
                float v = grow ? 0f : 1f;
                for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h)
                        continue;
                    v = grow ? Math.Max(v, grid[nx, ny]) : Math.Min(v, grid[nx, ny]);
                }
                result[x, y] = v;
            }
        }
        return result;
    }

    /// <summary>3×3 box blur.</summary>
    private static float[,] BoxBlur(float[,] grid)
    {
        int w = grid.GetLength(0), h = grid.GetLength(1);
        var result = new float[w, h];
        for (int x = 0; x < w; x++)
        {
            for (int y = 0; y < h; y++)
            {
                float sum = 0f;
                int count = 0;
                for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                {
                    int nx = x + dx, ny = y + dy;
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h)
                        continue;
                    sum += grid[nx, ny];
                    count++;
                }
                result[x, y] = sum / count;
            }
        }
        return result;
    }

    /// <summary>Writes the block's ground heights into its S×S sub-cells of the height grid.</summary>
    private static void FillHeights(MapBlock block, int i, int j, float[,] heights)
    {
        const int s = MapConstants.BIOMEHEATMAPSCALE;
        int count = 0;
        float sum = 0f;
        var filled = new bool[s, s];

        if (block.BiomeInfo != null)
        {
            foreach (var g in block.BiomeInfo)
            {
                if (g.Type != BiomeDataType.GROUND)
                    continue;
                count++;
                sum += g.LocalCoord.Y;
            }

            // Procedural maps store one GROUND point per sub-cell, indexed by LocalCoord.X/Z.
            if (count == s * s)
            {
                foreach (var g in block.BiomeInfo)
                {
                    if (g.Type != BiomeDataType.GROUND)
                        continue;
                    int k = (int)g.LocalCoord.X, l = (int)g.LocalCoord.Z;
                    if (k < 0 || k >= s || l < 0 || l >= s)
                        continue;
                    heights[i * s + k, j * s + l] = g.LocalCoord.Y;
                    filled[k, l] = true;
                }
            }
        }

        // Authored maps (one centre point) or anything incomplete: use the block average.
        float average = count > 0 ? sum / count : 0f;
        for (int k = 0; k < s; k++)
        for (int l = 0; l < s; l++)
            if (!filled[k, l])
                heights[i * s + k, j * s + l] = average;
    }
}
