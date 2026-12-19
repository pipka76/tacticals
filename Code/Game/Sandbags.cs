using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// A short sandbag wall put up out of a crate (<see cref="CrateContent.SANDBAGS"/>; one crate holds
/// <see cref="Crate.Charges"/> of them). Nothing here drives the build - builders feed progress in
/// through <see cref="AddProgress"/> - the wall only shows how far along it is: the bags pile up
/// from a low heap to full height, and it is solid once complete.
///
/// Not a <see cref="TeamEntity"/>: it belongs to nobody and nothing targets it. Its collider sits on
/// the Environment layer like the terrain and other buildings, so it stops bullets and blocks sight
/// lines, and the build site keeps ground units off its footprint.
/// </summary>
public partial class Sandbags : StaticBody3D, IBuildable
{
    public const string SCENE_PATH = "res://Scenes/Structures/SandBarrier.tscn";

    /// <summary>Faster than a tower: one soldier piles up a wall in 10 s.</summary>
    private const float BUILD_SPEED = 2f;

    /// <summary>How high the heap stands at the very start, of its full height.</summary>
    private const float START_HEIGHT = 0.2f;

    private Node3D _model;
    private float _buildProgress;

    public float BuildProgress
    {
        get => _buildProgress;
        set
        {
            _buildProgress = Mathf.Clamp(value, 0f, 1f);
            UpdateStage();
        }
    }

    public bool IsComplete => _buildProgress >= 1f;

    public bool IsBlueprint { get; set; }

    public override void _Ready()
    {
        _model = GetNodeOrNull<Node3D>("Model");
        UpdateStage();
    }

    public void AddProgress(float amount)
    {
        BuildProgress = _buildProgress + amount * BUILD_SPEED;
    }

    /// <summary>
    /// The bags rise with the progress; the collider is on only once the wall is complete, so a
    /// half-built heap gives no cover. The blueprint's colliders are stripped by the build site.
    /// </summary>
    private void UpdateStage()
    {
        // BuildProgress can be assigned before the wall enters the tree.
        if (_model == null)
            return;

        var scale = _model.Scale;
        scale.Y = Mathf.Lerp(START_HEIGHT, 1f, _buildProgress);
        _model.Scale = scale;

        if (IsBlueprint)
            return;

        foreach (var node in FindChildren("*", nameof(CollisionShape3D), true, false))
            ((CollisionShape3D)node).SetDeferred(CollisionShape3D.PropertyName.Disabled, !IsComplete);
    }
}
