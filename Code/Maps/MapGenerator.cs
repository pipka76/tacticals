using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Godot;
using Godot.Collections;
using tacticals.Code.Maps;
using tacticals.Code.Maps.Generators;
using static MapBlock;

public class MapGenerator
{
    private readonly int _mapWidth;
    private readonly int _mapHeight;
    
    public MapGenerator(int mapWidth, int mapHeight)
    {
        _mapWidth = mapWidth;
        _mapHeight = mapHeight;
    }

    // MapBlock keeps its data in public fields, so both directions need IncludeFields.
    private static readonly JsonSerializerOptions JsonOptions = new() { IncludeFields = true };

    public string ToJson(MapBlock[][] map)
    {
        return System.Text.Json.JsonSerializer.Serialize(map, JsonOptions);
    }

    public static MapBlock[][] FromJson(string json)
    {
        return System.Text.Json.JsonSerializer.Deserialize<MapBlock[][]>(json, JsonOptions);
    }

    /// <summary>Gzipped JSON, for sending a generated map from the game server to the players.</summary>
    public static byte[] Pack(MapBlock[][] map)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal))
            System.Text.Json.JsonSerializer.Serialize(gzip, map, JsonOptions);
        return output.ToArray();
    }

    public static MapBlock[][] Unpack(byte[] data)
    {
        using var gzip = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        return System.Text.Json.JsonSerializer.Deserialize<MapBlock[][]>(gzip, JsonOptions);
    }

    /// <summary>
    /// Fills the flow field for a map generated elsewhere (e.g. received from the game server),
    /// the same way GenerateMap does for a map it generates itself.
    /// </summary>
    public void PrepareFlowField(FlowFieldManager mgr, MapBlock[][] map)
    {
        InitializeFlowField(mgr);
        RegisterObstacles(map, mgr);
    }

    /// <param name="startPoints">Where the players start (<see cref="StartPoints"/>); the corners when null.</param>
    public MapBlock[][] GenerateMap(FlowFieldManager mgr, IReadOnlyList<Vector2> startPoints = null)
    {
        MapBlock[][] mm = new MapBlock[_mapWidth][];
        for (int i = 0; i < _mapWidth; i++)
            mm[i] = new MapBlock[_mapHeight];

        var biomes = ForestHeatmapGenerator.GenerateBiomes(new Vector2I(_mapWidth * MapConstants.BIOMEHEATMAPSCALE, _mapHeight * MapConstants.BIOMEHEATMAPSCALE));
        //biomes.SavePng("biometest.png");
        InitializeFlowField(mgr);

        // Ground heights come on their own now; the forest heatmap only places trees.
        var heights = HeightmapGenerator.Generate(
            new Vector2I(_mapWidth * MapConstants.BIOMEHEATMAPSCALE, _mapHeight * MapConstants.BIOMEHEATMAPSCALE),
            (float)MapConstants.BLOCK_SIZE / MapConstants.BIOMEHEATMAPSCALE);
        // Before the ground is laid: the bases and the camp level theirs.
        const float cellSize = (float)MapConstants.BLOCK_SIZE / MapConstants.BIOMEHEATMAPSCALE;
        startPoints ??= StartPoints(_mapWidth, _mapHeight, 0);
        foreach (var start in startPoints)
            HeightmapGenerator.Level(heights, cellSize, start, BASE_FLAT_RADIUS, BASE_BLEND_RADIUS);
        var camp = Campsite.Place(heights, cellSize, startPoints);
        InitUsingHeightmap(mm, heights);
        //var river = GenerateRiver();
        //river.Draw(mm);

        //var forestMap = new Image();
        //forestMap.Load("res://Assets/UI/TreeMap.png");

        GenerateForest(mm, biomes);
        Campsite.AddTo(mm, camp);

        // Everything that occupies ground is on the map by now - publish it to the flow field.
        RegisterObstacles(mm, mgr);

        return mm;
    }

    /// <summary>The ground is level this far round a start point (army, vehicles and capture zone), and blends into the hills by BASE_BLEND_RADIUS.</summary>
    private const float BASE_FLAT_RADIUS = 45f;
    private const float BASE_BLEND_RADIUS = 90f;

    /// <summary>
    /// Where <paramref name="players"/> players start on a map of this many blocks, SPAWN_INSET_BLOCKS in
    /// from the edges. Three get an even triangle round the middle, one of them halfway along a random
    /// side: all as far from the middle and from each other, nobody in a corner. Any other number (0: not
    /// known) gets the corners, opposite ones first.
    /// </summary>
    public static Vector2[] StartPoints(int mapWidth, int mapHeight, int players)
    {
        if (players != 3)
            return StartCorners(mapWidth, mapHeight);

        var middle = new Vector2(mapWidth, mapHeight) * MapConstants.BLOCK_SIZE / 2f;
        float radius = Mathf.Min(middle.X, middle.Y) - MapConstants.SPAWN_INSET_BLOCKS * MapConstants.BLOCK_SIZE;
        float turn = Random.Shared.Next(4) * Mathf.Pi / 2f;
        var points = new Vector2[players];
        for (int i = 0; i < players; i++)
            points[i] = middle + Vector2.FromAngle(turn + Mathf.Tau * i / players) * radius;
        return points;
    }

    /// <summary>The start points in the corners of a map of this many blocks, opposite ones first.</summary>
    public static Vector2[] StartCorners(int mapWidth, int mapHeight)
    {
        float width = mapWidth * MapConstants.BLOCK_SIZE;
        float height = mapHeight * MapConstants.BLOCK_SIZE;
        float inset = MapConstants.SPAWN_INSET_BLOCKS * MapConstants.BLOCK_SIZE;
        return new[]
        {
            new Vector2(inset, inset),
            new Vector2(width - inset, height - inset),
            new Vector2(width - inset, inset),
            new Vector2(inset, height - inset),
        };
    }

    /// <summary>
    /// Sizes the flow field grid so it covers the whole map in world units.
    /// The grid is PATHFIND_SCALE cells per map block, each BLOCK_SIZE / PATHFIND_SCALE units across,
    /// so total coverage is (_mapWidth * BLOCK_SIZE) x (_mapHeight * BLOCK_SIZE) - the map's real extent.
    /// Origin is world zero because map block (i,j) spans [i*BLOCK_SIZE, (i+1)*BLOCK_SIZE) - the same
    /// convention used by GetTerrainHeight, SpawnEntity and BuildHeightMapFromMeshes.
    /// </summary>
    private void InitializeFlowField(FlowFieldManager mgr)
    {
        const int s = MapConstants.PATHFIND_SCALE;

        mgr.InitializeMap(
            _mapWidth * s,
            _mapHeight * s,
            (float)MapConstants.BLOCK_SIZE / s,
            Vector2.Zero);
    }

    /// <summary>
    /// Publishes the map's *terrain* passability to the flow field. Passability is binary here -
    /// only two block types close anything off:
    ///   RESTRICTED - closed to everyone.
    ///   AIR_ONLY   - closed to ground units, open to air.
    /// Everything else, forest and river included, stays passable to ground units. Difficult
    /// terrain slows units down instead of diverting them, so that the player decides the route
    /// (see MapConstants.MOVE_FACTOR_* and FlowFieldManager.SetMoveFactor).
    /// This is generation-time state only. Structures are built during play by player commands and
    /// must register their own footprint against the live FlowFieldManager as they are placed.
    /// </summary>
    private void RegisterObstacles(MapBlock[][] map, FlowFieldManager mgr)
    {
        for (int i = 0; i < map.Length; i++)
        {
            for (int j = 0; j < map[i].Length; j++)
            {
                var block = map[i][j];

                switch (block.BlockType)
                {
                    case MapBlockType.RESTRICTED:
                        BlockWholeMapBlock(mgr, i, j, MovementDomain.All);
                        break;
                    case MapBlockType.AIR_ONLY:
                        BlockWholeMapBlock(mgr, i, j, MovementDomain.Ground);
                        break;
                    case MapBlockType.RIVER:
                        SetMoveFactorForMapBlock(mgr, i, j, MapConstants.MOVE_FACTOR_RIVER);
                        break;
                }

                // Trees no longer slow anyone down: tanks drive through them (Forest.Crush).
            }
        }
    }

    /// <summary>Applies a terrain speed factor to every pathfinding cell covered by map block (i,j).</summary>
    private void SetMoveFactorForMapBlock(FlowFieldManager mgr, int i, int j, float factor)
    {
        const int s = MapConstants.PATHFIND_SCALE;

        for (int k = 0; k < s; k++)
        {
            for (int l = 0; l < s; l++)
                mgr.SetMoveFactor(new Vector2I(i * s + k, j * s + l), factor);
        }
    }

    /// <summary>Closes every pathfinding cell covered by map block (i,j) to the given domains.</summary>
    private void BlockWholeMapBlock(FlowFieldManager mgr, int i, int j, MovementDomain domains)
    {
        const int s = MapConstants.PATHFIND_SCALE;

        for (int k = 0; k < s; k++)
        {
            for (int l = 0; l < s; l++)
                mgr.Block(new Vector2I(i * s + k, j * s + l), domains);
        }
    }

    private float[,] BuildHeightMapFromMeshes(Array<Node> surfaces)
    {
        // Height per map cell (i,j) in world units.
        // This is a fast, coarse pass: bins transformed mesh vertices into map cells and keeps the max Y.
        // If you need more accuracy (e.g., large triangles), follow up with a vertical raycast pass.
        var heights = new float[_mapWidth, _mapHeight];
        for (int i = 0; i < _mapWidth; i++)
            for (int j = 0; j < _mapHeight; j++)
                heights[i, j] = float.NegativeInfinity;

        foreach (var n in surfaces)
        {
            if (n is not MeshInstance3D mi)
                continue;
            
//            if (mi.Layers != 2)
//                continue;
            
            var mesh = mi.Mesh;
            if (mesh == null)
                continue;

            int surfaceCount = mesh.GetSurfaceCount();
            for (int s = 0; s < surfaceCount; s++)
            {
                var arrays = mesh.SurfaceGetArrays(s);
                if (arrays.Count == 0)
                    continue;

                // Vertex array
                var verts = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
                if (verts.Length == 0)
                    continue;

                // Transform vertices into world space
                var xform = mi.GlobalTransform;
                GD.Print($"inside={mi.IsInsideTree()} local={mi.Transform.Origin} global={mi.GlobalTransform.Origin}");
                for (int k = 0; k < verts.Length; k++)
                {
                    Vector3 w = xform * verts[k];

                    // Convert world XZ to map grid indices.
                    // Assumes map origin at (0,0) in world XZ and each block is MapConstants.BLOCK_SIZE wide.
                    int i = Mathf.FloorToInt(w.X / MapConstants.BLOCK_SIZE);
                    int j = Mathf.FloorToInt(w.Z / MapConstants.BLOCK_SIZE);

                    if (i < 0 || j < 0 || i >= _mapWidth || j >= _mapHeight)
                        continue;

                    if (w.Y > heights[i, j])
                        heights[i, j] = w.Y;
                }
            }
        }

        // Replace untouched cells with 0 height.
        for (int i = 0; i < _mapWidth; i++)
        {
            for (int j = 0; j < _mapHeight; j++)
            {
                if (float.IsNegativeInfinity(heights[i, j]))
                    heights[i, j] = 0f;
            }
        }

        return heights;
    }

    public MapBlock[][] MapExistingSurface(FlowFieldManager mgr, Array<Node> surfaces)
    {
        MapBlock[][] mm = new MapBlock[_mapWidth][];
        for (int i = 0; i < _mapWidth; i++)
            mm[i] = new MapBlock[_mapHeight];

        // Build a coarse height map from mesh vertices.
        // NOTE: This assumes your surface meshes are positioned in the same world XZ space as your map grid.
        var heights = BuildHeightMapFromMeshes(surfaces);

        // Flow field map init (same idea as GenerateMap)
        InitializeFlowField(mgr);

        // Fill map blocks.
        for (int i = 0; i < _mapWidth; i++)
        {
            for (int j = 0; j < _mapHeight; j++)
            {
                mm[i][j] = new MapBlock()
                {
                    BlockType = MapBlockType.PLAIN,
                    LayerIndex = 0,
                    Coordinates = new Vector2I(i, j),
                    BiomeInfo = new List<BiomeData>()
                };

                // Store ground height as a single BiomeData point centered in the block.
                // If you rely on BIOMEHEATMAPSCALE micro-vertices per block, expand this similarly.
                mm[i][j].BiomeInfo.Add(new BiomeData()
                {
                    Type = BiomeDataType.GROUND,
                    // LocalCoord is interpreted elsewhere as local block coords.
                    // Put height in Y; X/Z at block center.
                    LocalCoord = new Vector3(MapConstants.BLOCK_SIZE * 0.5f, heights[i, j], MapConstants.BLOCK_SIZE * 0.5f)
                });
            }
        }

        // No-op for the current authored map (it carries no structures or biome props), but keeps
        // both generation paths on the same contract. Obstacles for authored geometry still need
        // to be derived from its collision shapes - see note in CLAUDE.md.
        RegisterObstacles(mm, mgr);

        return mm;
    }

    private void GenerateForest(MapBlock[][] mm, Image forestMap)
    {
        const float threshold = 10f;
        int width = forestMap.GetWidth();
        int height = forestMap.GetHeight();
        Color treeMid = new Color("60ff00ff");

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                Color color = forestMap.GetPixel(x, y);

                float mapX = (float)x / MapConstants.BIOMEHEATMAPSCALE;
                float mapY = (float)y / MapConstants.BIOMEHEATMAPSCALE;

                if (mm[(int)mapX][(int)mapY].BlockType != MapBlockType.PLAIN)
                    continue;
                
                if (mm[(int)mapX][(int)mapY].BiomeInfo == null)
                    mm[(int)mapX][(int)mapY].BiomeInfo = new List<MapBlock.BiomeData>();

                if (ColorInRange(color, treeMid, 0.4f) && Random.Shared.NextSingle() < MapConstants.FOREST_DENSITY)
                {
                    // Off the heatmap's grid by up to FOREST_JITTER, so the forest doesn't stand in rows.
                    float treeShiftX = (Random.Shared.NextSingle() * 2f - 1f) * MapConstants.FOREST_JITTER;
                    float treeShiftY = (Random.Shared.NextSingle() * 2f - 1f) * MapConstants.FOREST_JITTER;
                    var bd = new MapBlock.BiomeData();
                    bd.LocalCoord = new Vector3(MapConstants.BLOCK_SIZE*(mapX % 1) - MapConstants.BLOCK_SIZE/2 + treeShiftX, 0, MapConstants.BLOCK_SIZE*(mapY % 1) - MapConstants.BLOCK_SIZE/2 + treeShiftY);
                    bd.Type = ChooseTree();

                    mm[(int)mapX][(int)mapY].BiomeInfo.Add(bd);
                }
            }
        }
    }
    private static BiomeDataType ChooseTree()
    {
        // The six conifers, C6 a little rarer.
        int r = Random.Shared.Next(0, 120);
        if (r <= 20) return BiomeDataType.TREEC1;
        if (r <= 40) return BiomeDataType.TREEC2;
        if (r <= 60) return BiomeDataType.TREEC3;
        if (r <= 80) return BiomeDataType.TREEC4;
        if (r <= 100) return BiomeDataType.TREEC5;
        return BiomeDataType.TREEC6;
    }

    private bool ColorInRange(Color color, Color Mid, float colorRange)
    {
        return (Math.Abs(color.R - Mid.R) + Math.Abs(color.G - Mid.G) + Math.Abs(color.B - Mid.B)) < colorRange;
    }

    private void AddHeat(MapBlock[][] map,int i, int j, int radius)
    {
        int iMax, jMax, iMin, jMin;
        iMax = i + radius;
        if (iMax >= map.Length) iMax = map.Length - 1;
        jMax = j + radius;
        if (jMax >= map[0].Length) jMax = map[0].Length - 1;
        iMin = i - radius;
        if (iMin < 0) iMin = 0;
        jMin = j - radius;
        if (jMin < 0) jMin = 0;

        for ( int x = iMin; x <= iMax; x++)
        {
            for ( int y = jMin; y <= jMax; y++) 
            {
                int a = x - i, b = y - j;

                if (a * a + b * b <= radius*radius)
                {
                    map[x][y].StructureHeat++;
                }
            }
        }
    }

    private River GenerateRiver()
    {
        River river = new River();
        Random rand = new Random();

        if (FlipCoin())
        {
            // river is starting on left side
            river.Start = new Vector2I(0, (int)(((float)rand.Next(300, 700) / 1000f) * _mapHeight));
            river.End = new Vector2I(_mapWidth - 1, (int)(((float)rand.Next(300, 700) / 1000f) * _mapHeight));
        }
        else
        {
            // river is starting on top side
            river.Start = new Vector2I((int)(((float)rand.Next(300, 700) / 1000f) * _mapWidth), 0);
            river.End = new Vector2I((int)(((float)rand.Next(300, 700) / 1000f) * _mapWidth), _mapHeight -1);
        }

        return river;
    }

    private float GetRandomProb()
    {
        Random r = new Random();

        return (float)r.NextDouble();
    }

    private bool FlipCoin()
    {
        var n = Random.Shared.Next(0, 100);
        return n < 50;
    }

    /// <summary>Fills every block with its GROUND samples, heights taken from <paramref name="heights"/> ([x, y] per sample cell).</summary>
    private void InitUsingHeightmap(MapBlock[][] mm, float[,] heights)
    {
        for (int i = 0; i < _mapWidth; i++)
        {
            for (int j = 0; j < _mapHeight; j++)
            {
                var bd = new List<BiomeData>();
                for (int k = 0; k < MapConstants.BIOMEHEATMAPSCALE; k++)
                {
                    for (int l = 0; l < MapConstants.BIOMEHEATMAPSCALE; l++)
                    {
                        float h = heights[i * MapConstants.BIOMEHEATMAPSCALE + k, j * MapConstants.BIOMEHEATMAPSCALE + l];
                        bd.Add(new BiomeData()
                        {
                            Type = BiomeDataType.GROUND,
                            LocalCoord = new Vector3(k, h, l)
                        });
                    }
                }

                mm[i][j] = new MapBlock()
                {
                    BlockType = MapBlockType.PLAIN,
                    LayerIndex = 0,
                    Coordinates = new Vector2I(i, j),
                    BiomeInfo = bd  
                };
            }
        }
    }
}