using System;
using System.Collections.Generic;
using Godot;

namespace tacticals.Code.Game;

public partial class Crate : TeamEntity, IPassengers
{
    /// <summary>Rope length - how far behind the soldier the crate settles once it is being pulled.</summary>
    private const float DRAG_DISTANCE = 1.8f;

    /// <summary>How fast the crate catches up with the rope. Higher = stiffer rope, less swing.</summary>
    private const float DRAG_STIFFNESS = 10f;

    /// <summary>How fast the crate turns onto the drag direction / the slope under it.</summary>
    private const float TURN_STIFFNESS = 6f;

    private TeamEntity _owner;

    /// <summary>
    /// What this crate builds into. Exported so it can be picked per instance in the editor and
    /// set on the crate when it is spawned.
    /// </summary>
    [Export]
    public CrateContent Content { get; set; } = CrateContent.SMALL_TOWER;

    /// <summary>
    /// How many times a supply crate (<see cref="IsSupply"/>) can still be worked for
    /// its goods, or how many structures a crate that holds several (<see cref="HoldsSeveral"/>) can
    /// still put up. The crate is gone once the last one is taken. A crate of ROCKETS holds just the one.
    /// </summary>
    [Export]
    public int Charges { get; set; } = 3;

    /// <summary>A crate of goods handed out to soldiers, as opposed to one that builds a structure.</summary>
    public bool IsSupply => Content is CrateContent.GRENADES or CrateContent.ROCKETS;

    /// <summary>
    /// A crate of several structures: each placed and unpacked takes one <see cref="Charges"/>, and
    /// the crate stays (still pulled by whoever pulls it) to be placed again until the last.
    /// </summary>
    public bool HoldsSeveral => Content is CrateContent.SANDBAGS or CrateContent.TRENCH;

    /// <summary>
    /// The soldier pulling the crate, or null when it lies on its own. On a network client also null
    /// when he isn't on this machine (out of our sight).
    /// </summary>
    public TeamEntity Dragger => _owner ?? (_draggerName.Length > 0
        ? GetParent()?.GetNodeOrNull<TeamEntity>(_draggerName) : null);

    /// <summary>Client: the name the server sent (NetDragger). Always empty where the crate is simulated.</summary>
    private string _draggerName = string.Empty;

    /// <summary>Name of the soldier pulling it, empty for nobody. Synced (ServerSynchronizer).</summary>
    [Export]
    public string NetDragger
    {
        get => _owner != null && IsInstanceValid(_owner) ? _owner.Name.ToString() : _draggerName;
        set => _draggerName = value ?? string.Empty;
    }

    /// <summary>
    /// Where the player has planned to build this crate's content. Planning it again replaces the
    /// old site, which notices and removes itself.
    /// </summary>
    public BuildSite Site { get; set; }

    /// <summary>How fast it comes down under its parachute, m/s - as a soldier does.</summary>
    private const float FALL_SPEED = Soldier.PARACHUTE_FALL_SPEED;
    /// <summary>How fast it drifts sideways onto its landing spot, m/s.</summary>
    private const float DRIFT_SPEED = 2f;

    private Node3D _parachute;
    /// <summary>Team whose colour the parachute has now, so it is tinted once per drop.</summary>
    private int _tintedFor = -1;
    /// <summary>Landing spot while it comes down under its parachute (server / offline).</summary>
    private Vector2? _landAt;
    private int _fallingFor = -1;

    /// <summary>
    /// The team whose heli dropped it, while it comes down under the parachute; -1 otherwise.
    /// Synced (ServerSynchronizer), so every peer shows the canopy and the dropping team's HUD its badge.
    /// </summary>
    [Export]
    public int NetFallingFor
    {
        get => _fallingFor;
        set => _fallingFor = value;
    }

    /// <summary>Whose heli dropped it, while it comes down under the parachute; null otherwise.</summary>
    public TeamMembership? FallingFor => _fallingFor >= 0 ? (TeamMembership)_fallingFor : null;

    /// <summary>In a heli's hold: hidden, no colliders, nobody pulling it.</summary>
    public bool IsStowed { get; private set; }

    public override void _Ready()
    {
        _owner = null;
        if (Content == CrateContent.ROCKETS)
            Charges = 1;
        _parachute = GetNodeOrNull<Node3D>("Parachute");
        AddToGroup(EntityGroup.GROUND_UNIT);
    }
    
    // Called every frame. 'delta' is the elapsed time since the previous frame.
    public override void _Process(double delta)
    {
        // Before the client early-out: from synced state, so every peer shows it.
        UpdateParachute();

        // Players get where it is from the server (ServerSynchronizer).
        if (!IsSimulated)
            return;

        if (_landAt.HasValue)
        {
            HandleFall(delta);
            return;
        }

        if (_owner == null)
            return;

        HandleMovement(delta);
    }

    /// <summary>
    /// Into a heli's hold (Heli.LoadCrate): whoever pulled it lets go, and it is hidden with its
    /// colliders off - they sit on the terrain layer, where the heli would take it for the ground.
    /// </summary>
    public void Stow()
    {
        ExitPassengers();
        _landAt = null;
        _fallingFor = -1;
        IsStowed = true;
        Visible = false;
        SetColliders(false);
    }

    /// <summary>Out of the hold onto the ground at <paramref name="at"/> (a landed heli's Exit).</summary>
    public void Unload(Vector2 at)
    {
        IsStowed = false;
        var height = Main3d.Current?.Map?.GetTerrainHeight(at) ?? GlobalPosition.Y;
        GlobalPosition = new Vector3(at.X, height, at.Y);
        Visible = true;
        SetColliders(true);
    }

    /// <summary>
    /// Out of a flying heli (its Deploy): starts at <paramref name="from"/> and comes down under a
    /// parachute in <paramref name="team"/>'s colour onto <paramref name="landAt"/>.
    /// </summary>
    public void Parachute(Vector3 from, Vector2 landAt, TeamMembership team)
    {
        IsStowed = false;
        _fallingFor = (int)team;
        _landAt = landAt;
        GlobalPosition = from;
        Rotation = Vector3.Zero;
        Visible = true;
        // Colliders stay off on the way down: its own would be the ground its fall looks for.
    }

    private void HandleFall(double delta)
    {
        var landAt = _landAt.Value;
        var flat = new Vector2(GlobalPosition.X, GlobalPosition.Z);
        var toLand = landAt - flat;
        float drift = DRIFT_SPEED * (float)delta;
        flat = toLand.Length() > drift ? flat + toLand.Normalized() * drift : landAt;
        float y = GlobalPosition.Y - FALL_SPEED * (float)delta;

        if (RaycastToTerrain(out var gnd, out var n) && y <= gnd.Y)
        {
            _landAt = null;
            _fallingFor = -1;
            GlobalTransform = new Transform3D(new Basis(RotateMatchPlane(-GlobalBasis.Z, n.Normalized(), 1f)),
                new Vector3(flat.X, gnd.Y, flat.Y));
            SetColliders(true);
            return;
        }

        GlobalPosition = new Vector3(flat.X, y, flat.Y);
    }

    /// <summary>Canopy shown, in the dropping team's colour, only while it comes down.</summary>
    private void UpdateParachute()
    {
        if (_parachute == null)
            return;
        _parachute.Visible = _fallingFor >= 0;
        if (_fallingFor >= 0 && _fallingFor != _tintedFor)
        {
            _tintedFor = _fallingFor;
            Soldier.TintTeamColour(_parachute, Soldier.TeamColor((TeamMembership)_fallingFor));
        }
    }

    private void SetColliders(bool on)
    {
        foreach (var node in FindChildren("*", nameof(CollisionShape3D), true, false))
            if (node is CollisionShape3D shape)
                shape.SetDeferred(CollisionShape3D.PropertyName.Disabled, !on);
    }

    /// <summary>
    /// Drags the crate behind <see cref="_owner"/>. The soldier is never put into BOARDED, it walks
    /// under its own steam - the crate just chases it, so all the movement logic lives here.
    /// </summary>
    private void HandleMovement(double delta)
    {
        // The soldier can be freed or killed while still holding the crate; drop it rather than
        // trailing a corpse around.
        if (!GodotObject.IsInstanceValid(_owner) || _owner.IsInState(TeamEntityStates.TERMINATED))
        {
            _owner = null;
            return;
        }

        var ownerFlat = new Vector3(_owner.GlobalPosition.X, 0, _owner.GlobalPosition.Z);
        var crateFlat = new Vector3(GlobalPosition.X, 0, GlobalPosition.Z);

        var toOwner = ownerFlat - crateFlat;
        var dist = toOwner.Length();
        if (dist < 0.0001f)
            return;                          // standing on top of us - no drag direction to work with

        var dragDirection = toOwner / dist;

        // Rope constraint: nothing happens until the soldier walks further out than the rope is
        // long. That slack is what makes the crate trail behind instead of gliding along at a
        // fixed offset, and it lets the crate swing in behind the soldier when he turns.
        if (dist > DRAG_DISTANCE)
        {
            var target = ownerFlat - dragDirection * DRAG_DISTANCE;
            // Framerate independent easing, same form as the tank hull uses for its slope match.
            crateFlat = crateFlat.Lerp(target, (float)(1.0 - Math.Exp(-DRAG_STIFFNESS * delta)));
        }

        // Nothing resolves collisions for us - entities write their transform directly - so the
        // terrain raycast is what keeps the crate on the ground. One frame stale, like StepTowards.
        if (!RaycastToTerrain(out var gnd, out var n))
            return;

        // Face the pull and lie over the slope in one go: -Z points at the soldier, Y at the normal.
        var rotation = RotateMatchPlane(dragDirection, n.Normalized(), (float)(1.0 - Math.Exp(-TURN_STIFFNESS * delta)));

        GlobalTransform = new Transform3D(new Basis(rotation), new Vector3(crateFlat.X, gnd.Y, crateFlat.Z));
    }

    /// <summary>Takes one of the supply goods. False when there is none left; the crate goes with the last one.</summary>
    public bool TakeCharge()
    {
        if (Charges <= 0 || IsQueuedForDeletion())
            return false;

        Charges--;
        if (Charges == 0)
        {
            ExitPassengers();
            QueueFree();
        }

        return true;
    }

    /// <summary>The scene a given content type unpacks into.</summary>
    public static string ContentScenePath(CrateContent content)
    {
        return content switch
        {
            CrateContent.SMALL_TOWER => SmallTower.SCENE_PATH,
            CrateContent.BROWNING_TURRET => BrowningTurret.SCENE_PATH,
            CrateContent.SANDBAGS => Sandbags.SCENE_PATH,
            CrateContent.TRENCH => Trench.SCENE_PATH,
            _ => null
        };
    }

    /// <summary>Node name of every structure under its site: the same on each peer, so orders find it by path.</summary>
    public const string STRUCTURE_NAME = "Structure";

    /// <summary>A new structure of this content, not in the tree yet; null if there is no scene behind it.</summary>
    public static Node3D CreateStructure(CrateContent content)
    {
        var path = ContentScenePath(content);
        var structure = path == null ? null : GD.Load<PackedScene>(path)?.Instantiate<Node3D>();
        if (structure != null)
            structure.Name = STRUCTURE_NAME;
        return structure;
    }

    /// <summary>
    /// Unpacks the crate into <paramref name="site"/>: the structure it carries goes in as the
    /// site's child, so it stands exactly where and how the player placed it, at zero build
    /// progress. Lets go of whoever was dragging it and takes the crate out of the world - unless
    /// it <see cref="HoldsSeveral"/> and has more left, when it only spends one and stays.
    /// Returns the new structure, or null if the content has no scene behind it.
    /// </summary>
    public Node3D BuildContent(Node3D site)
    {
        var structure = CreateStructure(Content);
        if (structure == null)
            return null;

        site.AddChild(structure);

        if (HoldsSeveral && --Charges > 0)
        {
            // Free to be planned again; the dragger keeps pulling it on to the next one.
            Site = null;
            return structure;
        }

        ExitPassengers();
        QueueFree();

        return structure;
    }

    public bool HidesPassengers => false;

    /// <summary>
    /// Sturdy, so a stray blast is no nuisance: only an explosive right at it crushes it - a
    /// grenade has to land on it, a shell within a few metres.
    /// </summary>
    protected override int BreakAt => CRATE_BREAK;

    public const int CRATE_BREAK = 85;

    public override float BlastSize => 0.6f;

    /// <summary>Crushed: whoever pulled it lets go, and it is gone with what it carried.</summary>
    protected override void Break(TeamEntity shooter)
    {
        ExitPassengers();
        QueueFree();
    }

    public bool BoardPassenger(TeamEntity entity)
    {
        // Nobody can hook up a crate in the hold or in the air.
        if (_owner != null || IsStowed || _landAt.HasValue)
            return false;

        if (entity is not Soldier soldier)
            return false;
        
        _owner = soldier;
        return true;
    }
    
    public IReadOnlyList<TeamEntity> ExitPassengers()
    {
        if (_owner == null)
            return new List<TeamEntity>();
        
        var result = new List<TeamEntity>() { _owner };
        _owner = null;
        return result;
    }

    public void UpdatePassengersPosition(Vector3 pos)
    {
    }
}