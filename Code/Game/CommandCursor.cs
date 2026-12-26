using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// The ground marker that replaces the mouse cursor shape as command-mode feedback. It sits on
/// the exact point the pending command will use, so the player can see where an order lands
/// before committing it, and is coloured per mode so which mode is active is readable at a glance.
///
/// The marker is three parts, all of which exist because the god camera often looks along the
/// ground rather than down at it: a filled disc reads the spot from above, an outline sharpens
/// its edge, and a vertical post stays visible when the flat parts foreshorten away at a grazing
/// angle. The whole thing scales with camera distance so a far-off waypoint does not shrink to
/// nothing.
/// </summary>
public partial class CommandCursor : Node3D
{
    private const float BASE_RADIUS = 1.5f;
    private const float REF_DISTANCE = 60f;     // distance at which the marker is drawn at base size
    private const float MAX_SCALE = 3f;
    private const float POST_HEIGHT_FACTOR = 2.5f;
    private const float FILL_ALPHA = 0.22f;
    private const float OUTLINE_ALPHA = 0.9f;

    private static readonly Color MOVE_COLOR = new Color(0.30f, 0.90f, 0.40f);
    private static readonly Color PATROL_COLOR = new Color(0.70f, 0.45f, 1.00f);
    private static readonly Color BOARD_COLOR = new Color(0.35f, 0.70f, 1.00f);
    private static readonly Color EXIT_COLOR = new Color(1.00f, 0.70f, 0.25f);
    private static readonly Color BUILD_COLOR = new Color(1.00f, 0.90f, 0.35f);
    private static readonly Color FIRE_COLOR = new Color(1.00f, 0.30f, 0.25f);
    private static readonly Color DEPLOY_COLOR = new Color(0.45f, 0.85f, 0.45f);
    private static readonly Color LAND_COLOR = new Color(0.35f, 0.85f, 0.85f);
    private static readonly Color SPOT_COLOR = new Color(0.95f, 0.85f, 0.30f);
    private static readonly Color SMOKE_COLOR = new Color(0.90f, 0.92f, 0.95f);
    private static readonly Color NO_FIRE_COLOR = new Color(0.55f, 0.55f, 0.55f);
    private static readonly Color BLOCKED_COLOR = new Color(1.00f, 0.25f, 0.20f);
    private static readonly Color SLOW_COLOR = new Color(1.00f, 0.80f, 0.30f);

    private GroundOverlay _overlay;

    public override void _Ready()
    {
        _overlay = new GroundOverlay { Name = "GroundOverlay" };
        AddChild(_overlay);
    }

    /// <summary>
    /// Redraws the marker for this frame. Pass the same terrain hit the command handlers use, so
    /// what the player aims at and what the click resolves to cannot drift apart.
    /// </summary>
    public void Render(CommandMode mode, bool hasHover, Vector3 hitPos, Vector3 hitNormal, float cameraDistance, bool canFire = true, Color waypointColor = default)
    {
        if (_overlay == null)
            return;

        _overlay.Begin();

        if (hasHover && (TryGetModeColor(mode, out var color) || mode == CommandMode.Waypoint))
        {
            float radius = BASE_RADIUS * Mathf.Clamp(cameraDistance / REF_DISTANCE, 1f, MAX_SCALE);
            // Fire and Smoke are not about walking there: greyed out when nobody can reach the spot.
            // Nor is a waypoint: always in the colour of the pin to come.
            color = mode == CommandMode.Waypoint ? waypointColor
                : mode is CommandMode.Fire or CommandMode.Smoke
                ? (canFire ? color : NO_FIRE_COLOR)
                : TintByTerrain(color, new Vector2(hitPos.X, hitPos.Z));

            _overlay.DiscAt(hitPos, hitNormal, radius, new Color(color, FILL_ALPHA));
            _overlay.CircleOutlineAt(hitPos, hitNormal, radius, new Color(color, OUTLINE_ALPHA));
            _overlay.PostAt(hitPos, hitNormal, radius * POST_HEIGHT_FACTOR, new Color(color, OUTLINE_ALPHA));

            switch (mode)
            {
                // A second, wider ring: patrol is the one mode that keeps accepting clicks, so it
                // wants to look different from move at a glance.
                case CommandMode.Patrol:
                    _overlay.CircleOutlineAt(hitPos, hitNormal, radius * 1.6f, new Color(color, OUTLINE_ALPHA * 0.6f));
                    break;

                // The ground the cloud will cover, at its real size.
                case CommandMode.Smoke:
                    _overlay.CircleOutlineAt(hitPos, hitNormal, SmokeScreens.RADIUS, new Color(color, OUTLINE_ALPHA));
                    break;

                // Fire marks the impact area: a wider ring and a cross.
                case CommandMode.Fire:
                    _overlay.CircleOutlineAt(hitPos, hitNormal, radius * 1.6f, new Color(color, OUTLINE_ALPHA * 0.6f));
                    _overlay.CrossAt(hitPos, hitNormal, radius * 0.7f, new Color(color, OUTLINE_ALPHA));
                    break;

                // Exit drops passengers on a spot rather than travelling to it - mark the spot.
                // Spot is looked at, not walked to: the same cross. Land sets down on the spot: the cross too.
                // Deploy drops its load around the spot: a wider ring, like patrol, and the cross.
                case CommandMode.Deploy:
                    _overlay.CircleOutlineAt(hitPos, hitNormal, radius * 1.6f, new Color(color, OUTLINE_ALPHA * 0.6f));
                    _overlay.CrossAt(hitPos, hitNormal, radius * 0.7f, new Color(color, OUTLINE_ALPHA));
                    break;

                case CommandMode.Exit:
                case CommandMode.Spot:
                case CommandMode.Land:
                    _overlay.CrossAt(hitPos, hitNormal, radius * 0.7f, new Color(color, OUTLINE_ALPHA));
                    break;
            }
        }

        _overlay.End();
    }

    /// <summary>
    /// Replaces the mode marker while a structure is being placed: a ring around its footprint
    /// and an arrow out of its middle showing which way it will face.
    /// </summary>
    public void RenderPlacement(Vector3 pos, Vector3 normal, float yaw, float radius, bool placeable)
    {
        if (_overlay == null)
            return;

        var color = placeable ? BUILD_COLOR : BLOCKED_COLOR;
        // Same convention as the units: yaw 0 faces -Z.
        var facing = new Vector3(-Mathf.Sin(yaw), 0f, -Mathf.Cos(yaw));

        _overlay.Begin();
        _overlay.CircleOutlineAt(pos, normal, radius, new Color(color, OUTLINE_ALPHA));
        _overlay.ArrowAt(pos, normal, facing, radius + 2f, new Color(color, OUTLINE_ALPHA));
        _overlay.End();
    }

    private static bool TryGetModeColor(CommandMode mode, out Color color)
    {
        switch (mode)
        {
            case CommandMode.Move: color = MOVE_COLOR; return true;
            case CommandMode.Patrol: color = PATROL_COLOR; return true;
            case CommandMode.Board: color = BOARD_COLOR; return true;
            case CommandMode.Exit: color = EXIT_COLOR; return true;
            case CommandMode.Build: color = BUILD_COLOR; return true;
            case CommandMode.Fire: color = FIRE_COLOR; return true;
            case CommandMode.Spot: color = SPOT_COLOR; return true;
            case CommandMode.Deploy: color = DEPLOY_COLOR; return true;
            case CommandMode.Smoke: color = SMOKE_COLOR; return true;
            case CommandMode.Land: color = LAND_COLOR; return true;
            // Plain selection is a click on a unit, not on the ground - a ground marker would only
            // be noise.
            default: color = default; return false;
        }
    }

    /// <summary>
    /// Warns about the destination itself: red where the grid is closed to ground units, amber
    /// where terrain will slow them down. Both are invisible to the player otherwise.
    /// </summary>
    private static Color TintByTerrain(Color color, Vector2 worldXZ)
    {
        var pathField = Main3d.Current?.Map?.PathField;
        if (pathField == null || !pathField.IsInitialized)
            return color;

        if (!pathField.IsPassable(pathField.WorldToCell(worldXZ), MovementDomain.Ground))
            return BLOCKED_COLOR;

        float moveFactor = pathField.GetMoveFactorWorld(worldXZ);
        if (moveFactor < 1f)
            return color.Lerp(SLOW_COLOR, Mathf.Clamp(1f - moveFactor, 0f, 1f));

        return color;
    }
}
