using System;
using System.Collections.Generic;
using Godot;
using tacticals.Code.Game;
using tacticals.Code.Maps;

/// <summary>
/// The fog of war as the local player sees it, in three flat shades with angular edges
/// (fog_shades.gdshaderinc): watched ground clear - every enemy there not behind cover is shown -
/// known ground (round the units, or watched a while ago) a little dimmed, the rest darker. Drawn on
/// the battlefield (a full-screen quad, fog_of_war.gdshader) and on the minimap (MinimapView.SetFog).
/// Looks only - which enemies are there at all is Spotting's to decide, on the server.
///
/// A grid of cells over the map: every tick a fan of rays goes out along each view cone of the team
/// (Spotting.LookoutsOf / AddSightCones, from synced state, so clients work it out themselves) over the
/// map's heights, and hills throw shadows. Trees don't: a single one would only speckle the ground.
/// A cell stays watched as long as Spotting goes on showing an enemy last seen there, which evens out
/// the sweeping cones.
/// Put under the level by the level itself; never on the headless server.
/// </summary>
public partial class FogOfWar : Node3D
{
    public static FogOfWar Current { get; private set; }

    /// <summary>Size of a cell, in metres.</summary>
    private const float CELL = 5f;
    private const float RAY_STEP = CELL / 2f;
    private const double TICK = 0.2;
    private const float CLEAR_SECONDS = 0.35f;
    private const float FADE_SECONDS = 0.6f;
    /// <summary>Ground this near a unit (hills aside) is known whichever way it looks: people glance about.</summary>
    private const float KNOWN_RADIUS = 50f;
    /// <summary>How long ground stays known once nobody watches it.</summary>
    private const float KNOWN_SECONDS = 25f;
    /// <summary>A spot counts as seen when something this tall on it would be: a man, as in Spotting.</summary>
    private const float TARGET_HEIGHT = 1.2f;

    private float[,] _heights;
    private const float HEIGHT_CELL = (float)MapConstants.BLOCK_SIZE / MapConstants.BIOMEHEATMAPSCALE;
    private int _width, _height;
    /// <summary>In view / near a unit at the last look.</summary>
    private bool[] _seen, _near;
    /// <summary>Seconds since the cell was last in view.</summary>
    private float[] _unseenFor;
    /// <summary>How far each cell has turned watched / known, 0..1: eased, so an edge slides rather than jumps.</summary>
    private float[] _watched, _known;
    private byte[] _pixels;
    private Image _image;
    private ImageTexture _texture;
    private double _tick;
    private readonly List<SightCone> _cones = new();

    /// <summary>The local player's team, once there is one (Player._Ready).</summary>
    public TeamMembership? Team { get; private set; }

    /// <summary>Red: 1 where watched, green: 1 where known; spans the map, X across and Z down like the minimap.</summary>
    public Texture2D Texture => Team.HasValue ? _texture : null;

    public static FogOfWar Create(MapBlock[][] map)
    {
        var fog = new FogOfWar
        {
            Name = "FogOfWar",
            _heights = Minimap.Heights(map),
            _width = Mathf.CeilToInt(map.Length * MapConstants.BLOCK_SIZE / CELL),
            _height = Mathf.CeilToInt(map[0].Length * MapConstants.BLOCK_SIZE / CELL),
        };
        int cells = fog._width * fog._height;
        fog._seen = new bool[cells];
        fog._near = new bool[cells];
        fog._unseenFor = new float[cells];
        Array.Fill(fog._unseenFor, float.PositiveInfinity);
        fog._watched = new float[cells];
        fog._known = new float[cells];
        fog._pixels = new byte[cells * 2];
        fog._image = Image.CreateFromData(fog._width, fog._height, false, Image.Format.Rg8, fog._pixels);
        fog._texture = ImageTexture.CreateFromImage(fog._image);
        return fog;
    }

    /// <summary>A spectator may switch it (Spectating): the ground the last team knew goes dark.</summary>
    public void SetTeam(TeamMembership team)
    {
        Team = team;
        _tick = 0;
        Array.Clear(_seen);
        Array.Clear(_near);
        Array.Fill(_unseenFor, float.PositiveInfinity);
    }

    /// <summary>Whether the team has this spot in view right now (or stands right by it).</summary>
    public bool IsSeen(Vector2 at)
    {
        int x = (int)(at.X / CELL), y = (int)(at.Y / CELL);
        return x >= 0 && y >= 0 && x < _width && y < _height && _seen[y * _width + x];
    }

    public override void _Ready()
    {
        Current = this;

        var material = new ShaderMaterial
        {
            Shader = GD.Load<Shader>("res://Assets/Maps/Nature/fog_of_war.gdshader"),
            RenderPriority = (int)Material.RenderPriorityMin,
        };
        material.SetShaderParameter("seen", _texture);
        material.SetShaderParameter("map_size", new Vector2(_width, _height) * CELL);
        AddChild(new MeshInstance3D
        {
            Name = "Screen",
            Mesh = new QuadMesh { Size = Vector2.One * 2f },
            MaterialOverride = material,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            // The shader puts it over the screen wherever the camera is, so it must never be culled.
            CustomAabb = new Aabb(Vector3.One * -100000f, Vector3.One * 200000f),
        });
    }

    public override void _ExitTree()
    {
        if (Current == this)
            Current = null;
    }

    public override void _Process(double delta)
    {
        if (!Team.HasValue || Main3d.Current?.Map == null)
            return;

        // What was seen ages with the battle; the looks of it go on while a spectator has it paused.
        double real = Spectating.RealDelta(delta);
        _tick -= real;
        if (_tick <= 0)
        {
            _tick = TICK;
            Look(Team.Value);
        }

        float up = (float)real / CLEAR_SECONDS, down = (float)real / FADE_SECONDS;
        bool changed = false;
        for (int i = 0; i < _seen.Length; i++)
        {
            float unseen = _unseenFor[i] = _seen[i] ? 0f : _unseenFor[i] + (float)delta;
            changed |= Ease(_watched, i, unseen <= Spotting.ShownLinger, up, down, 0);
            changed |= Ease(_known, i, _near[i] || unseen <= KNOWN_SECONDS, up, down, 1);
        }
        if (!changed)
            return;
        _image.SetData(_width, _height, false, Image.Format.Rg8, _pixels);
        _texture.Update(_image);
    }

    /// <summary>Moves a cell of <paramref name="values"/> towards on or off and into its colour channel; false if it was there already.</summary>
    private bool Ease(float[] values, int i, bool on, float up, float down, int channel)
    {
        float was = values[i];
        float now = on ? Math.Min(1f, was + up) : Math.Max(0f, was - down);
        if (now == was)
            return false;
        values[i] = now;
        _pixels[i * 2 + channel] = (byte)(now * 255f);
        return true;
    }

    /// <summary>Marks every cell the team has in view, or near one of its units, right now.</summary>
    private void Look(TeamMembership team)
    {
        Array.Clear(_seen);
        Array.Clear(_near);
        var (spotters, posts) = Spotting.LookoutsOf(GetTree(), team, Main3d.Current.Map.GetEntities(team));

        _cones.Clear();
        foreach (var spotter in spotters)
        {
            LookAround(spotter.GlobalPosition);
            Spotting.AddSightCones(spotter, _cones);
        }
        foreach (var post in posts)
        {
            LookAround(((TeamEntity)post).GlobalPosition);
            post.AddSightCones(_cones);
        }
        foreach (var cone in _cones)
            Look(cone, _seen, smoke: true);
    }

    private void LookAround(Vector3 at)
    {
        ClearAround(at);
        Look(new SightCone(at + Vector3.Up * 1.5f, new Vector2(1f, 0f), 360f, KNOWN_RADIUS), _near);
    }

    /// <summary>Right around a unit the ground is always clear: Spotting shows whatever is there, too.</summary>
    private void ClearAround(Vector3 at)
    {
        const float r = Spotting.NearRadius;
        int x0 = Math.Max(0, (int)((at.X - r) / CELL)), x1 = Math.Min(_width - 1, (int)((at.X + r) / CELL));
        int y0 = Math.Max(0, (int)((at.Z - r) / CELL)), y1 = Math.Min(_height - 1, (int)((at.Z + r) / CELL));
        for (int y = y0; y <= y1; y++)
        for (int x = x0; x <= x1; x++)
        {
            float dx = (x + 0.5f) * CELL - at.X, dy = (y + 0.5f) * CELL - at.Z;
            if (dx * dx + dy * dy <= r * r && !InSmoke(at + Vector3.Up * 1.5f, (x + 0.5f) * CELL, (y + 0.5f) * CELL))
                _seen[y * _width + x] = true;
        }
    }

    /// <summary>Whether smoke hides someone standing at this spot from <paramref name="eye"/>.</summary>
    private bool InSmoke(Vector3 eye, float x, float z) =>
        SmokeScreens.Blocks(eye, new Vector3(x, HeightAt(x, z) + TARGET_HEIGHT, z));

    /// <summary>
    /// Sets every cell of <paramref name="into"/> that the cone covers and no hill hides, nor
    /// <paramref name="smoke"/> if it counts (it does for what is watched, not for what is just known).
    /// </summary>
    private void Look(SightCone cone, bool[] into, bool smoke = false)
    {
        if (cone.Direction == Vector2.Zero)
            return;

        float half = Mathf.DegToRad(cone.Fov / 2f);
        // Close enough together that no cell falls between two rays at the far end.
        int rays = Mathf.CeilToInt(2f * half * cone.Range / RAY_STEP) + 1;
        float middle = Mathf.Atan2(cone.Direction.Y, cone.Direction.X);
        for (int i = 0; i < rays; i++)
        {
            float a = middle - half + 2f * half * i / Math.Max(1, rays - 1);
            float dx = Mathf.Cos(a), dz = Mathf.Sin(a);
            // The steepest ground so far: what doesn't rise above that line is behind it.
            float horizon = float.NegativeInfinity;
            for (float d = RAY_STEP; d <= cone.Range; d += RAY_STEP)
            {
                float x = cone.Eye.X + dx * d, z = cone.Eye.Z + dz * d;
                int cx = Mathf.FloorToInt(x / CELL), cy = Mathf.FloorToInt(z / CELL);
                if (cx < 0 || cy < 0 || cx >= _width || cy >= _height)
                    break;
                float ground = HeightAt(x, z) - cone.Eye.Y;
                if ((ground + TARGET_HEIGHT) / d >= horizon && !(smoke && InSmoke(cone.Eye, x, z)))
                    into[cy * _width + cx] = true;
                horizon = Math.Max(horizon, ground / d);
            }
        }
    }

    /// <summary>Ground height, eased between the map's height samples.</summary>
    private float HeightAt(float x, float z)
    {
        float fx = Math.Clamp(x / HEIGHT_CELL - 0.5f, 0f, _heights.GetLength(0) - 1.001f);
        float fz = Math.Clamp(z / HEIGHT_CELL - 0.5f, 0f, _heights.GetLength(1) - 1.001f);
        int ix = (int)fx, iz = (int)fz;
        float tx = fx - ix, tz = fz - iz;
        float near = _heights[ix, iz] * (1f - tx) + _heights[ix + 1, iz] * tx;
        float far = _heights[ix, iz + 1] * (1f - tx) + _heights[ix + 1, iz + 1] * tx;
        return near * (1f - tz) + far * tz;
    }
}
