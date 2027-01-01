using System.Collections.Generic;
using Godot;
using System;

namespace tacticals.Code.Game;

public enum SoldierWeapon
{
	HANDGUN,
	GRENADE,
	/// <summary>One shot at a tank or a heli, out to ROCKET_RANGE.</summary>
	ROCKET,
	/// <summary>Not for attacking: held to his face while he spots, or commands a tank from its hatch.</summary>
	BINOCULARS
}

public partial class Soldier : MovableTeamEntity
{
	private const float SOLDIER_FOV = 60f;
    private const float MOVE_SPEED = 2.5f;
	private RayCast3D _rayCast;
	private AnimationPlayer _animPlayer;
	private SoundHandle? _sfxSound;
	/// <summary>How far he makes out enemies with his own eyes, in the SOLDIER_FOV cone - from a tower or a trench too.</summary>
	public const float SIGHT_RANGE = 70f;
	/// <summary>How far he fires his rifle - from a tower or a trench too. Less than he sees.</summary>
	public const float RIFLE_RANGE = 50f;
	/// <summary>
	/// Alert radius: an enemy someone of his team is spotting right now (a live Spotted mark, not a Lost one) this close makes him turn
	/// to face it (idle: he turns; on patrol: he walks on, looking that way), so his own SOLDIER_FOV cone gets to check whether he can shoot it.
	/// </summary>
	private const float ALERT_RADIUS = RIFLE_RANGE + Spotting.AlertMargin;
	private Vector2? _alertAt;
	/// <summary>How long he keeps looking where that enemy was once nobody spots it any more, seconds (a shot heard is spotted only for a moment).</summary>
	private const float ALERT_HOLD = 2f;
	private double _alertHoldT;
	private double _alertT;
	private ulong _alertFrame;
	private const float AWARE_CHECK_INTERVAL = 0.2f;
	private const float LOOKOUT_INTERVAL = 15f;
	/// <summary>One look around, 90 degrees to either side and back, seconds.</summary>
	private const float LOOKOUT_DURATION = 16f;
	/// <summary>The same through binoculars on a Spot order: slowly, searching the ground.</summary>
	private const float SPOT_LOOKOUT_DURATION = 45f;
	/// <summary>How fast he turns to an enemy his team spots, degrees per second.</summary>
	private const float ALERT_TURN_SPEED = 90f;
	/// <summary>How fast he turns to where a Spot order sends his binoculars, degrees per second.</summary>
	private const float SPOT_TURN_SPEED = 30f;
	private double _awareT = 0.0;
	private TeamEntity _enemyTarget;
	private const float ATTACK_INTERVAL = 3.0f;
	/// <summary>
	/// Half-angle of the cone a soldier's shots land in, degrees. At 30m that is about 0.8m either
	/// way - a man in the open is hit most of the time, one behind a firing slit rarely.
	/// </summary>
	public const float SHOT_SPREAD = 1.5f;
	public const float BULLET_SPEED = 300f;
	/// <summary>How far away a rifle shot is heard, which gives him away (Spotting.OnShot) - from a tower or a trench too.</summary>
	public const float SHOT_HEARD_RANGE = 70f;
	private const float GRENADE_SPEED = 22f;
	/// <summary>Seconds in the air before a grenade goes off if it has not hit anything.</summary>
	private const float GRENADE_FUSE = 4f;
	private const float GRENADE_RADIUS = 6f;
	private const int GRENADE_DAMAGE = 100;
	/// <summary>A rifle bullet's punch: kills anyone in the open, never hurts a vehicle or a tower.</summary>
	private const int RIFLE_DAMAGE = 10;
	/// <summary>Furthest he throws; beyond it he keeps the grenade and shoots.</summary>
	private const float GRENADE_RANGE = 35f;
	/// <summary>Radius of the disc the grenade lands in, as a share of the throw distance, never less than <see cref="GRENADE_MIN_SCATTER"/> metres.</summary>
	private const float GRENADE_SCATTER = 0.05f;
	private const float GRENADE_MIN_SCATTER = 1f;
	private bool _hasGrenade;
	/// <summary>How far he fires a rocket, m. He sees to SIGHT_RANGE himself; beyond it someone of his team has to be spotting the target.</summary>
	public const float ROCKET_RANGE = 120f;
	/// <summary>Slow enough that a heli (10 m/s) can turn out of its way from afar: it doesn't home in.</summary>
	private const float ROCKET_SPEED = 50f;
	/// <summary>Half-angle of the cone his rockets go off in, degrees: up to 2 m either way at ROCKET_RANGE.</summary>
	private const float ROCKET_SPREAD = 1f;
	/// <summary>Punch for what it strikes: as a grenade's, wrecks any vehicle but caves no trench in (Trench.COLLAPSE_AT).</summary>
	private const int ROCKET_DAMAGE = 100;
	/// <summary>A shaped charge: all but nothing goes sideways. Under HEAVY_BREAK, so a near miss never hurts a vehicle.</summary>
	private const int ROCKET_BLAST = 50;
	private const float ROCKET_BLAST_RADIUS = 1.5f;
	/// <summary>Seconds after which a rocket that hit nothing blows itself up. Long after its fall to the ground.</summary>
	private const float ROCKET_LIFE = 20f;
	private const float ROCKET_HEARD_RANGE = 150f;
	/// <summary>How quickly the target's velocity he leads by follows its real one, per second.</summary>
	private const float TRACK_RATE = 5f;
	private TeamEntity _tracked;
	private Vector3 _trackedAt;
	private Vector3 _trackedVelocity;
	/// <summary>The tube on his shoulder, shown by UpdateTube.</summary>
	private Node3D _tube;
	/// <summary>Where the middle of the tube is, right above its grip, from his feet, in metres; he faces -Z.</summary>
	private static readonly Vector3 TubeAt = new(0.43f, 1.17f, -0.2f);
	/// <summary>How far ahead of there the rocket starts, m.</summary>
	private const float TUBE_MUZZLE = 0.5f;
	private const double EMPTY_TUBE_SECONDS = 1.5;
	private double _emptyTubeT;

	/// <summary>Whether he carries a rocket, in the tube on his shoulder for all to see. Synchronized.</summary>
	[Export]
	public bool NetRocket { get; set; }

	/// <summary>How far up he points the tube while he attacks, radians. Synchronized.</summary>
	[Export]
	public float NetTubePitch { get; set; }
	private const float TUBE_PITCH_STEP = 0.05f;
	private double _attackT = 0.0;
	private double _eyeAngle = 0.0;

	/// <summary>Where he is looking relative to his body (the lookout sweep). Synchronized for the debug sight cone.</summary>
	[Export]
	public float NetEyeAngle
	{
		get => (float)_eyeAngle;
		set => _eyeAngle = value;
	}
	private double _lookoutT = 0.0;
	/// <summary>Seconds into the look around.</summary>
	private double _lookoutD = 0.0;
	/// <summary>Build progress one soldier adds per second - a lone soldier puts up a tower in 20s.</summary>
	private const float BUILD_RATE = 1f / 20f;
	private BuildSite _buildSite;
	/// <summary>Seconds it takes to work a supply crate for a grenade.</summary>
	private const float ARM_TIME = 1.5f;
	/// <summary>How close to the crate he has to be to work it.</summary>
	private const float ARM_REACH = 2.5f;
	private Crate _armCrate;
	private double _armT;
	/// <summary>How far he makes out enemies through his binoculars on a Spot order, for the minimap (Spotting).</summary>
	public const float SPOT_RANGE = 110f;
	/// <summary>Total angle of the binoculars' view, degrees.</summary>
	public const float SPOT_FOV = 30f;
	/// <summary>Where he looks while spotting.</summary>
	private Vector2 _spotAt;
	/// <summary>How fast he comes down under the parachute, m/s: ~7 s from a heli at 40 m.</summary>
	public const float PARACHUTE_FALL_SPEED = 6f;
	/// <summary>How fast he steers sideways towards his landing spot, m/s.</summary>
	private const float PARACHUTE_DRIFT_SPEED = 2f;
	/// <summary>Where he comes down.</summary>
	private Vector2 _landAt;
	/// <summary>The canopy on his back (Assets/Game/Parashute.glb), shown only while he comes down.</summary>
	private Node3D _parachute;
	/// <summary>The binoculars (Assets/Game/Binoculars.glb, on his head bone), shown while NetBinoculars.</summary>
	private Node3D _binoculars;
	/// <summary>Set every frame by the tank whose hatch he stands in (Tank.PlaceCrew); simulating peer only.</summary>
	private bool _commanding;

	/// <summary>
	/// Whether he holds the binoculars to his face: spotting, or the commander of a tank. Decided by the
	/// simulating peer and synchronized - clients can't tell a tank commander from the rest of the crew.
	/// </summary>
	[Export]
	public bool NetBinoculars { get; set; }
	/// <summary>What he is walking up to get into (BOARDING).</summary>
	private TeamEntity _boardTarget;
	/// <summary>Where he stood last frame, so BOARDING walks only while he actually moves (synced position, so every peer agrees).</summary>
	private Vector3 _animLastPos;
	/// <summary>Uniform blue of the model, for the blue team's parachute (whose own colour is a neutral grey).</summary>
	private static readonly Color BlueTeamColor = new(0.093f, 0.18f, 0.397f);

	/// <summary>Clothes of a villager not recruited yet.</summary>
	private static readonly Color VillagerColor = new(0.45f, 0.33f, 0.18f);

	/// <summary>
	/// A villager of the camp (Campsite) nobody has recruited yet: a soldier of no team, who watches
	/// but never fights. VillagerRecruitment gives him a team, and he is a soldier like any other.
	/// </summary>
	public bool IsVillager => _teamMembership == TeamMembership.NEUTRAL;

	/// <summary>How far he is recruited, 0-1, and for whom. Server / offline only (VillagerRecruitment).</summary>
	public float RecruitProgress { get; private set; }
	public TeamMembership RecruitingTeam { get; private set; } = TeamMembership.NEUTRAL;
	/// <summary>RecruitProgress in steps of 5 %, synchronized for the bar over him.</summary>
	[Export]
	public float NetRecruited { get; set; }
	private const float RECRUITED_STEP = 0.05f;
	private ProgressBar3D _recruitBar;

	/// <summary>Server / offline: sets how far <paramref name="team"/> has recruited him.</summary>
	public void SetRecruiting(TeamMembership team, float progress)
	{
		RecruitingTeam = team;
		RecruitProgress = progress;
		NetRecruited = Mathf.Ceil(progress / RECRUITED_STEP) * RECRUITED_STEP;
	}

	/// <summary>The bar over a villager being recruited; from synced state, so every peer that sees him shows it.</summary>
	private void UpdateRecruitBar()
	{
		bool show = IsVillager && NetRecruited > 0f && !IsFogged && !IsInState(TeamEntityStates.TERMINATED);
		if (!show)
		{
			_recruitBar?.QueueFree();
			_recruitBar = null;
			return;
		}
		if (_recruitBar == null)
		{
			_recruitBar = ProgressBar3D.Create(1.4f, 0.22f, new Color(1f, 0.9f, 0.35f));
			AddChild(_recruitBar);
			// In world metres: the soldier's root is scaled down.
			_recruitBar.GlobalPosition = GlobalPosition + Vector3.Up * 2.2f;
		}
		_recruitBar.Value = NetRecruited;
	}

	public Soldier()
	{
		_maxPassengersCapacity = 0;
	}
	
	public override void AddCommands(HashSet<CommandMode> into)
	{
		base.AddCommands(into);
		into.Add(CommandMode.Board);
		into.Add(CommandMode.Spot);
		into.Add(CommandMode.Build);
	}

	// Called when the node enters the scene tree for the first time.
	public override void _Ready()
	{
		_rayCast = new RayCast3D();
		_rayCast.CollisionMask = 0b1111;
		_rayCast.Enabled = true;
		
		_selectorObject = GetNode<Node3D>("SelectionRing");
		_synchronizer = GetNode<MultiplayerSynchronizer>("ServerSynchronizer");
		_animPlayer = GetNode<AnimationPlayer>("AnimationPlayer");
		_animPlayer.AnimationFinished += _ => _playing = null;
		_parachute = GetNodeOrNull<Node3D>("Parachute");
		_binoculars = GetNodeOrNull<Node3D>("GeneralSkeleton/HeadAttachment/Binoculars");
		// Just a prop: the model's -col collider would sit on layer 1 (ground, bullets) at his face.
		if (_binoculars != null)
			foreach (var body in _binoculars.FindChildren("*", nameof(CollisionObject3D), true, false))
				body.QueueFree();
		_helmet = GetNodeOrNull<Node>("Helmet");
		AddTube();
		//_synchronizer.SetVisibilityFor();
		AddChild(_rayCast);
		AddToGroup(EntityGroup.GROUND_UNIT);
		AddToGroup(EntityGroup.SOLDIERS);
		ApplyTeamColor();
	}

	/// <summary>The launch tube he has while he carries a rocket, on his right shoulder.</summary>
	private void AddTube()
	{
		if (GameUtils.IsHeadless)
			return;
		_tube = RocketEffect.CreateTube();
		_tube.Visible = false;
		AddChild(_tube);
		// The soldier's own node is scaled.
		var scale = Vector3.One / Scale;
		_tube.Position = TubeAt * scale;
		_tube.Scale = scale;
	}

	/// <summary>
	/// Shows the tube, from synced state: with the rocket in it while he has one, empty for a moment
	/// after the launch, then he throws it away. Never while he spots or is aboard anything, his hands full.
	/// </summary>
	private void UpdateTube(double delta)
	{
		if (_tube == null)
			return;
		if (NetRocket)
			_emptyTubeT = EMPTY_TUBE_SECONDS;
		else if (_emptyTubeT > 0.0)
			_emptyTubeT -= delta;
		_tube.Visible = _emptyTubeT > 0.0 && !NetBinoculars && !IsInState(TeamEntityStates.BOARDED);
		if (!_tube.Visible)
			return;

		RocketEffect.SetLoaded(_tube, NetRocket);
		// Front ahead, grip down, sight towards his head; up at what he aims at.
		float up = IsInState(TeamEntityStates.ATTACK) ? NetTubePitch : 0f;
		var front = new Vector3(0, Mathf.Sin(up), -Mathf.Cos(up));
		var top = new Vector3(0, Mathf.Cos(up), Mathf.Sin(up));
		_tube.Basis = new Basis(top, front, top.Cross(front)).Scaled(Vector3.One / Scale);
	}

	/// <summary>Blue is the model's own colour; the other teams get their uniform tinted. The parachute always is.</summary>
	protected override void ApplyTeamColor()
	{
		Color color;
		switch (_teamMembership)
		{
			case TeamMembership.RED: color = Colors.Red; break;
			case TeamMembership.GREEN: color = Colors.Green; break;
			case TeamMembership.YELLOW: color = Colors.Yellow; break;
			case TeamMembership.NEUTRAL: color = VillagerColor; break;
			default:
				// Off with what he wore before (a recruited villager).
				GetNode<MeshInstance3D>("GeneralSkeleton/SoldierMesh").SetSurfaceOverrideMaterial(2, null);
				TintTeamColour(GetNodeOrNull("Parachute"), BlueTeamColor);
				return;
		}

		var mesh = GetNode<MeshInstance3D>("GeneralSkeleton/SoldierMesh");
		if (mesh.GetActiveMaterial(2) is StandardMaterial3D mat)
		{
			// Duplicate so the tint isn't shared with every other soldier.
			var unique = (StandardMaterial3D)mat.Duplicate();
			unique.AlbedoColor = color;
			mesh.SetSurfaceOverrideMaterial(2, unique);
		}
		TintTeamColour(GetNodeOrNull("Parachute"), color);
	}

	/// <summary>A team's colour as the uniforms and parachutes show it (blue is the uniform's own).</summary>
	public static Color TeamColor(TeamMembership team) => team switch
	{
		TeamMembership.RED => Colors.Red,
		TeamMembership.GREEN => Colors.Green,
		TeamMembership.YELLOW => Colors.Yellow,
		_ => BlueTeamColor,
	};

	/// <summary>
	/// Colours every TeamColour surface under <paramref name="node"/> (a parachute, Assets/Game/Parashute.glb,
	/// a soldier's or a crate's; a base's flag, Assets/Game/TeamFlag-col.glb) with a copy of its material,
	/// so the tint isn't shared.
	/// </summary>
	public static void TintTeamColour(Node node, Color color)
	{
		if (node == null)
			return;

		foreach (var child in node.FindChildren("*", nameof(MeshInstance3D), true, false))
		{
			if (child is not MeshInstance3D mesh || mesh.Mesh == null)
				continue;
			for (int i = 0; i < mesh.Mesh.GetSurfaceCount(); i++)
			{
				if (mesh.Mesh.SurfaceGetMaterial(i) is not StandardMaterial3D mat || mat.ResourceName != "TeamColour")
					continue;
				var unique = (StandardMaterial3D)mat.Duplicate();
				unique.AlbedoColor = color;
				mesh.SetSurfaceOverrideMaterial(i, unique);
			}
		}
	}

    // Called every frame. 'delta' is the elapsed time since the previous frame.
    public override void _Process(double delta)
	{
		UpdateTube(delta);
        HandleAnimation();
		UpdateSounds(delta);
		UpdateRecruitBar();
		if (IsInState(TeamEntityStates.TERMINATED))
			return;

		// Before the client early-out: drawn from synced state, so every peer can show it.
		ReportDebug();
		ReportDebugRoutes();

		// Network client: the server moves and fights for him, we only show it.
		if (!IsSimulated)
			return;

        if (_killed)
		{
			SetNewState(TeamEntityStates.TERMINATED);
			return;
		}

		if (!IsInState(TeamEntityStates.BOARDED))
			_commanding = false;
		NetBinoculars = IsInState(TeamEntityStates.SPOT) || _commanding;

		if (IsInState(TeamEntityStates.PARACHUTE))
		{
			HandleParachute(delta);
			return;
		}

		if (IsInState(TeamEntityStates.ONTHEWAY))
		{
			ResetLookout();
			HandleOnTheWay(delta);
			return;
		}

		if (IsInState(TeamEntityStates.PATROL)) 
		{
			HandlePatrol(delta);
			return;
		}

		if (IsInState(TeamEntityStates.ATTACK))
		{
            ResetLookout();
            HandleAttack(delta);
			return;
		}

		if (IsInState(TeamEntityStates.BUILDING))
		{
			ResetLookout();
			HandleBuilding(delta);
			return;
		}

		if (IsInState(TeamEntityStates.ARMING))
		{
			ResetLookout();
			HandleArming(delta);
			return;
		}

		if (IsInState(TeamEntityStates.BOARDED))
		{
            ResetLookout();
            Mute();
			return;
		}

		if (IsInState(TeamEntityStates.SPOT))
		{
			HandleSpot(delta);
			return;
		}

		if (IsInState(TeamEntityStates.BOARDING))
		{
			ResetLookout();
			HandleBoarding(delta);
			return;
		}

		HandleIdle(delta);
	}

    private void HandlePatrol(double delta)
	{
		if (TryGetPatrolTarget(1f, out var moveTo))
		{
			// NOTE: the Degenerate early-out skips HandleLookout/CheckForEnemies below. That is
			// pre-existing behaviour, preserved here deliberately - changing it is a separate call.
			var step = StepTowards(moveTo, delta, MOVE_SPEED, out var steer, out _);
			if (step == StepResult.Degenerate)
				return;

			if (step == StepResult.Moved)
				RotateTowards(GlobalPosition + steer);

			//Mute();
		}

		// A spotted enemy near: he keeps walking but looks that way (over his shoulder if need be).
		if (_alertAt is Vector2 alert)
		{
			float eyes = (float)_eyeAngle;
			ResetLookout();
			float yaw = Mathf.Atan2(-(alert.X - GlobalPosition.X), -(alert.Y - GlobalPosition.Z));
			float wanted = Mathf.AngleDifference(GlobalRotation.Y, yaw);
			_eyeAngle = Mathf.RotateToward(eyes, wanted, Mathf.DegToRad(ALERT_TURN_SPEED) * (float)delta);
		}
		else
			HandleLookout(delta, LOOKOUT_DURATION, 5);

		if (CheckForEnemies(delta))
		{
			SetNewState(TeamEntityStates.ATTACK);
			EnqueueState(TeamEntityStates.PATROL);
		}
		UpdateAlert(delta);
    }

	private void HandleLookout(double delta, double duration = LOOKOUT_DURATION, double interval = LOOKOUT_INTERVAL)
	{
        _lookoutT -= delta;
        if (_lookoutT <= 0.0)
        {
            _lookoutD += delta;

            double t = _lookoutD / duration; // 0.0 → 1.0 over the duration
            _eyeAngle = (Math.PI / 2) * Math.Sin(2 * Math.PI * t);

            if (_lookoutD >= duration)
            {
                _lookoutD = 0.0;
                _lookoutT = interval;
                _eyeAngle = 0.0;
            }
        }
    }

	/// <summary>Turns his body towards <paramref name="location"/> at <paramref name="speed"/> degrees per second (RotateTowards does it at once). True once he faces it.</summary>
	private bool TurnTowards(Vector3 location, float speed, double delta)
	{
		var to = location - GlobalPosition;
		to.Y = 0;
		if (to.LengthSquared() < 0.0001f)
			return true;
		float wanted = Mathf.Atan2(-to.X, -to.Z);
		float yaw = Mathf.RotateToward(Rotation.Y, wanted, Mathf.DegToRad(speed) * (float)delta);
		Rotation = new Vector3(0, yaw, 0);
		return Mathf.Abs(Mathf.AngleDifference(yaw, wanted)) < 0.01f;
	}

    private void HandleAttack(double delta)
	{
		// Eyes on the enemy from the start, not only when he fires: Spotting and the fog of war go by where he looks.
		if (_enemyTarget != null && GodotObject.IsInstanceValid(_enemyTarget) && !_enemyTarget.IsInState(TeamEntityStates.TERMINATED))
			RotateTowards(new Vector3(_enemyTarget.GlobalPosition.X, 0, _enemyTarget.GlobalPosition.Z));
		if (NetRocket)
		{
			Track(_enemyTarget, delta);
			AimTube(_enemyTarget);
		}

		// Fire in ~5s intervals as long as target remains in range + visible.
		_attackT -= delta;
		if (_attackT > 0.0)
			return;

		_attackT = ATTACK_INTERVAL;

		// A heli overhead only keeps him busy while there is nobody else.
		if (_enemyTarget != null && GodotObject.IsInstanceValid(_enemyTarget) && _enemyTarget.IsFlying && !NetRocket
			&& FindVisibleEnemy(RIFLE_RANGE) is TeamEntity other)
			_enemyTarget = other;

		// Target can disappear (freed) or be unset.
		if (_enemyTarget == null || !GodotObject.IsInstanceValid(_enemyTarget) || _enemyTarget.IsInState(TeamEntityStates.TERMINATED) || !_enemyTarget.IsHostileTo(_teamMembership)
			// The grenade is gone (or the target got out of reach): the rifle can't hurt it.
			|| (!_enemyTarget.CanBeHurtBy(RIFLE_DAMAGE) && !CanGrenade(_enemyTarget) && !CanRocket(_enemyTarget)))
		{
			_enemyTarget = null;
			TransitionToNextState();
			return;
		}

		RotateTowards(new Vector3(_enemyTarget.GlobalPosition.X, 0, _enemyTarget.GlobalPosition.Z));

		// Range check: further for a rocket, as long as his team still sees what he can't.
		bool rocket = CanRocket(_enemyTarget);
		if (!rocket && !Sight.IsInRange(_enemyTarget, GlobalPosition, RIFLE_RANGE))
		{
			_enemyTarget = null;
			TransitionToNextState();
			return;
		}

		// Someone else's rocket is about to hit it: his own may not be needed.
		if (rocket && Main3d.Current.Projectiles.IsRocketOnWay(_teamMembership, _enemyTarget))
		{
			_attackT = ROCKET_WAIT;
			return;
		}

		var space = GetWorld3D().DirectSpaceState;
		var myEye = GlobalPosition + Vector3.Up * 1.4f;
		var enemyAim = AimPointOf(_enemyTarget);

		// Visibility/LoS check
		if ((!rocket || HasLineOfSight(space, MuzzleTowards(enemyAim), _enemyTarget, enemyAim)) && HasLineOfSight(space, myEye, _enemyTarget, enemyAim))
		{
			Spotting.Current?.ShowTarget(_teamMembership, _enemyTarget);
			FireOnTarget(_enemyTarget, enemyAim);
			return;
		}

		// Not visible -> stop attacking and let state machine decide what's next.
		_enemyTarget = null;
		TransitionToNextState();
	}

	public override bool IsEngaging(TeamEntity enemy) =>
		IsInState(TeamEntityStates.ATTACK) && _enemyTarget == enemy
		&& Sight.IsInRange(enemy, GlobalPosition, RIFLE_RANGE)
		&& HasLineOfSight(GetWorld3D().DirectSpaceState, GlobalPosition + Vector3.Up * 1.4f, enemy, AimPointOf(enemy));

	/// <summary>The weapon his next attack uses. A rocket or a grenade goes first, once; after it he is back on the handgun.</summary>
	public SoldierWeapon Weapon => NetBinoculars ? SoldierWeapon.BINOCULARS
		: NetRocket ? SoldierWeapon.ROCKET
		: _hasGrenade ? SoldierWeapon.GRENADE : SoldierWeapon.HANDGUN;

	/// <summary>The tank he is in puts him in its hatch as its commander (true) or not, every frame.</summary>
	public void SetCommanding(bool commanding) => _commanding = commanding;

	/// <summary>Height over a soldier's feet he aims at: the neck, just under the helmet (the body box stops at 1.43).</summary>
	private const float NECK_HEIGHT = 1.35f;

	/// <summary>
	/// Where he aims at <paramref name="target"/> - and checks his line of sight to. A soldier at the
	/// neck, so one showing only chest and head (a tank commander in his hatch, a man in a trench)
	/// is still seen and hit over the rim; a heli at its pilot; anything else about its middle.
	/// </summary>
	private static Vector3 AimPointOf(TeamEntity target) =>
		target is Soldier ? target.GlobalPosition + Vector3.Up * NECK_HEIGHT : target.RifleAimPoint;

	/// <summary>Whether he has a grenade and <paramref name="target"/> is within a throw. Nothing in the air is.</summary>
	private bool CanGrenade(TeamEntity target)
	{
		var at = target.GlobalPosition;
		var flat = new Vector2(at.X - GlobalPosition.X, at.Z - GlobalPosition.Z);
		return _hasGrenade && !target.IsFlying && flat.Length() <= GRENADE_RANGE;
	}

	/// <summary>How long he waits before he looks again whether another's rocket has settled it, seconds.</summary>
	private const double ROCKET_WAIT = 0.3;

	/// <summary>
	/// Whether he has a rocket and <paramref name="target"/> is worth it and in reach: a tank or a heli
	/// within ROCKET_RANGE, that he sees himself (SIGHT_RANGE) or someone of his team spots right now.
	/// </summary>
	private bool CanRocket(TeamEntity target) =>
		NetRocket && target is (Tank or Heli { IsCrashing: false })
		&& Sight.IsInRange(target, GlobalPosition, ROCKET_RANGE)
		&& (Sight.IsInRange(target, GlobalPosition, SIGHT_RANGE) || Spotting.Current?.IsSpotted(_teamMembership, target) == true);

	/// <summary>
	/// The nearest tank or heli he can fire his rocket at now: one his team spots (he turns to it) or
	/// that he sees himself, with nothing in between, and no other rocket on its way there.
	/// </summary>
	private TeamEntity FindRocketTarget()
	{
		if (!NetRocket)
			return null;
		var eye = GlobalPosition + Vector3.Up * 1.4f;
		return Sight.FindNearest(this, eye, ROCKET_RANGE, enemy =>
		{
			if (!CanRocket(enemy) || enemy.IsInState(TeamEntityStates.TERMINATED) || !enemy.IsHostileTo(_teamMembership))
				return false;
			var aim = AimPointOf(enemy);
			return (Spotting.Current?.IsSpotted(_teamMembership, enemy) == true || IsInFieldOfView(eye, aim, SOLDIER_FOV))
				&& !Main3d.Current.Projectiles.IsRocketOnWay(_teamMembership, enemy)
				&& HasLineOfSight(GetWorld3D().DirectSpaceState, eye, enemy, aim)
				&& HasLineOfSight(GetWorld3D().DirectSpaceState, MuzzleTowards(aim), enemy, aim);
		});
	}

	/// <summary>The middle of its body, which a rocket is aimed at.</summary>
	private static Vector3 RocketAimOf(TeamEntity target) => target.GlobalPosition + Vector3.Up * (target is Heli ? 2.5f : 1.2f);

	/// <summary>The front of his tube once he faces <paramref name="point"/> and points it there.</summary>
	private Vector3 MuzzleTowards(Vector3 point)
	{
		var flat = new Vector3(point.X - GlobalPosition.X, 0, point.Z - GlobalPosition.Z);
		if (flat.LengthSquared() < 0.01f)
			return GlobalPosition + Vector3.Up * 1.5f;
		flat = flat.Normalized();
		var tube = GlobalPosition + flat.Cross(Vector3.Up) * TubeAt.X + Vector3.Up * TubeAt.Y - flat * TubeAt.Z;
		return tube + (point - tube).Normalized() * TUBE_MUZZLE;
	}

	/// <summary>Points the tube up at <paramref name="target"/>, in steps so that a hovering heli isn't sent every frame.</summary>
	private void AimTube(TeamEntity target)
	{
		if (target == null || !GodotObject.IsInstanceValid(target))
			return;
		var to = RocketAimOf(target) - (GlobalPosition + Vector3.Up * TubeAt.Y);
		float up = Mathf.Atan2(to.Y, new Vector2(to.X, to.Z).Length());
		if (Mathf.Abs(up - NetTubePitch) >= TUBE_PITCH_STEP)
			NetTubePitch = up;
	}

	/// <summary>Follows how <paramref name="target"/> moves while he aims, to fire ahead of it.</summary>
	private void Track(TeamEntity target, double delta)
	{
		if (target == null || !GodotObject.IsInstanceValid(target) || delta <= 0.0)
		{
			_tracked = null;
			return;
		}
		var at = target.GlobalPosition;
		if (target != _tracked)
		{
			_tracked = target;
			_trackedVelocity = Vector3.Zero;
		}
		else
			_trackedVelocity = _trackedVelocity.Lerp((at - _trackedAt) / (float)delta, 1f - Mathf.Exp(-TRACK_RATE * (float)delta));
		_trackedAt = at;
	}

	/// <summary>
	/// His one rocket, at where <paramref name="enemy"/> will be when it gets there if it goes on as it
	/// does. It flies straight, so there is no drop to allow for; missing, it flies on (ProjectileModel.Rocket).
	/// </summary>
	private void FireRocket(TeamEntity enemy)
	{
		NetRocket = false;
		_launchedAt = Engine.GetPhysicsFrames();
		var aim = RocketAimOf(enemy);
		var from = MuzzleTowards(aim);
		var meet = aim;
		if (enemy == _tracked)
			for (int i = 0; i < 3; i++)
				meet = aim + _trackedVelocity * (from.DistanceTo(meet) / ROCKET_SPEED);

		Main3d.Current.Audio.Play3D("rocket_launch", from);
		Spotting.Current?.OnShot(this, ROCKET_HEARD_RANGE);
		Main3d.Current.Projectiles.Spawn(new Projectile()
		{
			Shooter = this,
			Target = enemy,
			Pos = from,
			Vel = Projectile.Scatter(meet - from, ROCKET_SPREAD) * ROCKET_SPEED,
			Mask = 0b1111,
			ShooterRid = GetRid(),
			Life = ROCKET_LIFE,
			Damage = ROCKET_BLAST,
			DirectDamage = ROCKET_DAMAGE,
			BlastRadius = ROCKET_BLAST_RADIUS,
			Model = ProjectileModel.Rocket,
			ImpactSound = "artillery_shell_impact"
		});
	}

	/// <summary>For so long after a launch a bot is told who fired it: longer than it takes to ask it again.</summary>
	public const float LAUNCH_SECONDS = 3f;
	private ulong? _launchedAt;

	/// <summary>Server / offline only. In physics frames, which keep pace with a battle that is sped up.</summary>
	public bool HasJustLaunched => _launchedAt is { } at && Engine.GetPhysicsFrames() - at < LAUNCH_SECONDS * Engine.PhysicsTicksPerSecond;

	/// <summary>Known only where he is simulated (server / offline).</summary>
	public bool HasGrenade => _hasGrenade;

	/// <summary>Whether he already carries what <paramref name="crate"/> hands out: another would be wasted.</summary>
	private bool HasGoodsOf(Crate crate) => crate.Content == CrateContent.ROCKETS ? NetRocket : _hasGrenade;

	private void GiveGoodsOf(Crate crate)
	{
		if (crate.Content == CrateContent.ROCKETS)
			NetRocket = true;
		else
			_hasGrenade = true;
	}

	private void FireOnTarget(TeamEntity enemy, Vector3 target)
	{
		if (CanRocket(enemy))
		{
			FireRocket(enemy);
			return;
		}

		if (CanGrenade(enemy))
		{
			_hasGrenade = false;
			// At its middle, not at a heli's pilot: the blast counts from there.
			ThrowGrenade(enemy.GlobalPosition + Vector3.Up * 1.2f);
			return;
		}

		Main3d.Current.Audio.Play3D("rifle_shot", GlobalPosition);
		Spotting.Current?.OnShot(this, SHOT_HEARD_RANGE);
		var weapPos = GlobalPosition + Vector3.Up * 1.3f;
		var fireDirection = Projectile.Scatter(target - weapPos, SHOT_SPREAD) * BULLET_SPEED;
		Main3d.Current.Projectiles.Spawn(new Projectile()
		{
			Shooter = this,
			Pos = weapPos,
			Vel = fireDirection,
			Mask = 0b1111,
			ShooterRid = GetRid(),
			Life = 1,
			Damage = RIFLE_DAMAGE
		});
	}

	private void ThrowGrenade(Vector3 target)
	{
		Main3d.Current.Audio.Play3D("handgun_shot", GlobalPosition);   // placeholder until there is a throw sound
		var weapPos = GlobalPosition + Vector3.Up * 1.3f;
		// Lobbed in an arc onto a spot near the target: the further the throw, the wider it can land.
		var distance = new Vector2(target.X - weapPos.X, target.Z - weapPos.Z).Length();
		var scatter = Mathf.Max(GRENADE_MIN_SCATTER, distance * GRENADE_SCATTER);
		var off = scatter * Mathf.Sqrt(System.Random.Shared.NextSingle());
		var around = System.Random.Shared.NextSingle() * Mathf.Tau;
		var landing = target + new Vector3(Mathf.Cos(around) * off, 0, Mathf.Sin(around) * off);
		var vel = Projectile.Lob(weapPos, landing, GRENADE_SPEED);
		Main3d.Current.Projectiles.Spawn(new Projectile()
		{
			Shooter = this,
			Pos = weapPos,
			Vel = vel,
			Mask = 0b1111,
			ShooterRid = GetRid(),
			Life = GRENADE_FUSE,
			Damage = GRENADE_DAMAGE,
			BlastRadius = GRENADE_RADIUS
		});
	}

	private bool CheckForEnemies(double delta)
	{
		// A villager is on nobody's side: to him everyone would be an enemy.
		if (HoldFire || IsVillager)
			return false;
        _awareT -= delta;
        if (_awareT <= 0.0)
        {
            _awareT = AWARE_CHECK_INTERVAL;

            var enemy = FindRocketTarget() ?? FindVisibleEnemy(RIFLE_RANGE);
            if (enemy != null)
            {
                _enemyTarget = enemy as TeamEntity;
                _attackT = 1.5f;
                return true;
            }
        }

		return false;
    }

	/// <summary>
	/// Walks to a spot next to <paramref name="site"/> and works on it until it is complete.
	/// A direct player order, so whatever was queued is dropped.
	/// </summary>
	public void Build(BuildSite site)
	{
		MoveTo(site.WorkSpotFor(new Vector2(GlobalPosition.X, GlobalPosition.Z)));
		EnqueueState(TeamEntityStates.BUILDING, site);
	}

	/// <summary>
	/// Walks to a supply crate and works it for a grenade or a rocket. A direct player order, so whatever was
	/// queued is dropped. Does nothing when he already carries one - the charge would be wasted.
	/// </summary>
	public void Arm(Crate crate)
	{
		if (HasGoodsOf(crate) || crate.Charges <= 0)
			return;

		MoveTo(new Vector2(crate.GlobalPosition.X, crate.GlobalPosition.Z));
		EnqueueState(TeamEntityStates.ARMING, crate);
	}

	private void HandleArming(double delta)
	{
		var crate = _armCrate;
		if (crate == null || !GodotObject.IsInstanceValid(crate) || crate.IsQueuedForDeletion() || crate.Charges <= 0 || HasGoodsOf(crate))
		{
			_armCrate = null;
			TransitionToNextState();
			return;
		}

		// Spotting an enemy drops the work: fight first, then come back to the same crate.
		if (CheckForEnemies(delta))
		{
			EnqueueState(TeamEntityStates.ATTACK, null, true);
			EnqueueState(TeamEntityStates.ARMING, crate);
			_armCrate = null;
			TransitionToNextState();
			return;
		}

		// Pushed off the crate (or the fight moved him) - walk back before carrying on.
		var crateFlat = new Vector2(crate.GlobalPosition.X, crate.GlobalPosition.Z);
		if (crateFlat.DistanceTo(new Vector2(GlobalPosition.X, GlobalPosition.Z)) > ARM_REACH)
		{
			_armCrate = null;
			Arm(crate);
			return;
		}

		RotateTowards(new Vector3(crate.GlobalPosition.X, 0, crate.GlobalPosition.Z));

		_armT += delta;
		if (_armT < ARM_TIME)
			return;

		_armT = 0.0;
		if (crate.TakeCharge())
			GiveGoodsOf(crate);
		_armCrate = null;
		TransitionToNextState();
	}

	/// <summary>
	/// Spot order: he stops where he is and watches towards <paramref name="point"/> through his
	/// binoculars, holding fire, until given another order (Spotting reaches SPOT_RANGE in that cone). A direct
	/// player order, so whatever was queued is dropped.
	/// </summary>
	public void SpotAt(Vector2 point)
	{
		if (IsInState(TeamEntityStates.TERMINATED) || IsInState(TeamEntityStates.BOARDED))
			return;

		// In the air: for after landing, replacing whatever order waits there.
		if (IsAirborne)
		{
			ClearPendingStates();
			EnqueueState(TeamEntityStates.SPOT, point);
			return;
		}

		ClearPendingStates();
		_enemyTarget = null;
		_spotAt = point;
		SetNewState(TeamEntityStates.SPOT);
		// He turns there in HandleSpot, slowly.
		ResetLookout();
		Mute();
	}

	/// <summary>
	/// Board order: gets into <paramref name="target"/> (or hooks up a crate), walking up to it
	/// first if it is out of reach. A direct player order, so whatever was queued is dropped; in
	/// the air it waits for the landing.
	/// </summary>
	public void GetInto(TeamEntity target)
	{
		if (target == null || target is not IPassengers || IsInState(TeamEntityStates.TERMINATED) || IsInState(TeamEntityStates.BOARDED))
			return;

		ClearPendingStates();
		if (IsAirborne)
		{
			EnqueueState(TeamEntityStates.BOARDING, target);
			return;
		}

		_enemyTarget = null;
		ResetLookout();
		Mute();
		// Already in reach: in at once, as before.
		if (TryBoard(target))
		{
			if (!IsInState(TeamEntityStates.BOARDED))
				SetNewState(TeamEntityStates.IDLE);
			return;
		}

		_boardTarget = target;
		SetNewState(TeamEntityStates.BOARDING);
	}

	private void HandleBoarding(double delta)
	{
		var target = _boardTarget;
		if (target == null || !GodotObject.IsInstanceValid(target) || target.IsQueuedForDeletion()
			|| target.IsInState(TeamEntityStates.TERMINATED) || target is not IPassengers carrier)
		{
			_boardTarget = null;
			TransitionToNextState();
			return;
		}

		if (TryBoard(target))
		{
			_boardTarget = null;
			// A vehicle or a post put him in BOARDED; a crate leaves him on foot, dragging it.
			if (IsInState(TeamEntityStates.BOARDING))
				TransitionToNextState();
			return;
		}

		var here = new Vector2(GlobalPosition.X, GlobalPosition.Z);
		var there = new Vector2(target.GlobalPosition.X, target.GlobalPosition.Z);
		float reach = carrier.BoardReach;
		if (here.DistanceTo(there) <= reach)
		{
			// In reach on the ground but not in: a heli coming down is waited for under it;
			// anything else turned him away (full, the enemy's, a crate already in tow).
			if (target is Heli && target.IsInState(TeamEntityStates.LANDING))
			{
				RotateTowards(new Vector3(there.X, 0, there.Y));
				return;
			}

			_boardTarget = null;
			TransitionToNextState();
			return;
		}

		// A tower or turret stands on closed ground: head for the spot its builders work from.
		var site = target is Crate ? null : BuildSite.FindFrom(target);
		var goal = site?.WorkSpotFor(here) ?? there;
		var goalFlat = new Vector3(goal.X, 0, goal.Y);
		var step = StepTowards(goalFlat, delta, MOVE_SPEED, out var steer, out _);
		if (step == StepResult.Moved)
			RotateTowards(GlobalPosition + steer);
	}

	/// <summary>Coming down under a parachute: orders wait in his queue until he lands.</summary>
	public bool IsAirborne => IsInState(TeamEntityStates.PARACHUTE);

	/// <summary>
	/// Jumped from a heli (its Deploy): starts at <paramref name="from"/> and comes down on
	/// <paramref name="landAt"/>. On the way he can be hit and never shoots.
	/// </summary>
	public void Parachute(Vector3 from, Vector2 landAt)
	{
		ClearPendingStates();
		_enemyTarget = null;
		ResetLookout();
		Mute();
		GlobalPosition = from;
		_landAt = landAt;
		RotateTowards(new Vector3(landAt.X, 0, landAt.Y));
		SetNewState(TeamEntityStates.PARACHUTE);
		SetVisible(true);
	}

	private void HandleParachute(double delta)
	{
		var flat = new Vector2(GlobalPosition.X, GlobalPosition.Z);
		var toLand = _landAt - flat;
		float drift = PARACHUTE_DRIFT_SPEED * (float)delta;
		flat = toLand.Length() > drift ? flat + toLand.Normalized() * drift : _landAt;
		float y = GlobalPosition.Y - PARACHUTE_FALL_SPEED * (float)delta;

		if (RaycastToTerrain(out var gnd, out _) && y <= gnd.Y)
		{
			// Down: whatever he was ordered on the way is waiting in the queue.
			GlobalPosition = new Vector3(flat.X, gnd.Y, flat.Y);
			TransitionToNextState();
			return;
		}

		GlobalPosition = new Vector3(flat.X, y, flat.Y);
	}

	/// <summary>In the air a route goes into the queue for after landing, replacing whatever order waits there.</summary>
	public override void MoveAlong(IReadOnlyList<Vector2> waypoints)
	{
		if (!IsAirborne)
		{
			base.MoveAlong(waypoints);
			return;
		}
		if (_teamMembership == TeamMembership.NEUTRAL || waypoints == null || waypoints.Count == 0)
			return;

		ClearPendingStates();
		foreach (var waypoint in waypoints)
			EnqueueState(TeamEntityStates.ONTHEWAY, waypoint);
	}

	/// <summary>In the air the patrol waits for the landing, replacing whatever order waits there.</summary>
	public override void Patrol(IReadOnlyList<Vector2> points)
	{
		if (!IsAirborne)
		{
			base.Patrol(points);
			return;
		}
		if (_teamMembership == TeamMembership.NEUTRAL || points == null || points.Count == 0)
			return;

		SetPatrolRoute(points);
		ClearPendingStates();
		EnqueueState(TeamEntityStates.PATROL);
	}

	/// <summary>
	/// What he looks with now: his eyes' cone, or only the narrower, longer one of his binoculars - on a
	/// Spot order, or in a tank's hatch (aboard something only its commander has them, SetCommanding).
	/// From synced state only.
	/// </summary>
	private (float Fov, float Range) View =>
		IsInState(TeamEntityStates.SPOT) ? (SPOT_FOV, SPOT_RANGE)
		: IsInState(TeamEntityStates.BOARDED) && NetBinoculars ? (Tank.SCAN_FOV, Tank.SCAN_RANGE)
		: (SOLDIER_FOV, SIGHT_RANGE);

	/// <summary>
	/// Whether <paramref name="point"/> is where he is looking (View). The cone follows his eyes, so it
	/// sweeps with the lookout; nothing behind him.
	/// </summary>
	public bool SightCovers(Vector3 point)
	{
		var to = new Vector2(point.X - GlobalPosition.X, point.Z - GlobalPosition.Z);
		if (to.LengthSquared() < 0.01f)
			return true;

		// Same forward as RotateTowards / IsInFieldOfView: yaw 0 faces -Z.
		float yaw = (float)_eyeAngle + GlobalRotation.Y;
		var look = new Vector2(-Mathf.Sin(yaw), -Mathf.Cos(yaw));
		float dot = look.Dot(to.Normalized());
		float d2 = to.LengthSquared();

		var (fov, range) = View;
		return d2 <= range * range && dot >= Mathf.Cos(Mathf.DegToRad(fov / 2));
	}

	/// <summary>
	/// The view SightCovers judges by, for the fog of war, from synced state only so that a client can
	/// ask too. A tank's commander adds the tank's sweep: his rotation is where he looks (Tank.PlaceCrew).
	/// </summary>
	public void AddSightCones(List<SightCone> into)
	{
		var eye = GlobalPosition + Vector3.Up * 1.5f;
		float yaw = (float)_eyeAngle + GlobalRotation.Y;
		var look = new Vector2(-Mathf.Sin(yaw), -Mathf.Cos(yaw));
		var (fov, range) = View;
		into.Add(new SightCone(eye, look, fov, range));
	}

	private void HandleSpot(double delta)
	{
		// Turns to the spot slowly, then searches the ground around it, slower than in idle.
		if (TurnTowards(new Vector3(_spotAt.X, 0, _spotAt.Y), SPOT_TURN_SPEED, delta))
			HandleLookout(delta, SPOT_LOOKOUT_DURATION);
		// He only watches: no CheckForEnemies, he holds fire whatever comes.
	}

	private void HandleBuilding(double delta)
	{
		var site = _buildSite;
		if (site == null || !GodotObject.IsInstanceValid(site) || site.IsQueuedForDeletion() || site.IsAbandoned || site.IsComplete)
		{
			_buildSite = null;
			TransitionToNextState();
			return;
		}

		// Spotting an enemy drops the tools: fight first, then come back to the same site.
		if (CheckForEnemies(delta))
		{
			EnqueueState(TeamEntityStates.ATTACK, null, true);
			EnqueueState(TeamEntityStates.BUILDING, site);
			_buildSite = null;
			TransitionToNextState();
			return;
		}

		// Pushed off the site (or the fight moved him) - walk back before carrying on.
		var siteFlat = new Vector2(site.GlobalPosition.X, site.GlobalPosition.Z);
		if (siteFlat.DistanceTo(new Vector2(GlobalPosition.X, GlobalPosition.Z)) > site.WorkReach)
		{
			_buildSite = null;
			Build(site);
			return;
		}

		RotateTowards(new Vector3(site.GlobalPosition.X, 0, site.GlobalPosition.Z));

		// Before the crate is here there is nothing to work on yet - wait for it.
		if (!site.TryUnpack())
			return;

		site.Buildable?.AddProgress(BUILD_RATE * (float)delta);
	}

	private void HandleIdle(double delta)
	{
		if(CheckForEnemies(delta))
            EnqueueState(TeamEntityStates.ATTACK);
		UpdateAlert(delta);

		if (_alertAt is Vector2 alert)
		{
			// Turn to the spotted enemy, from where he is looking, eyes straight ahead, so CheckForEnemies comes to look right at it.
			if (_eyeAngle != 0.0)
				Rotation = new Vector3(0, Rotation.Y + (float)_eyeAngle, 0);
			ResetLookout();
			TurnTowards(new Vector3(alert.X, 0, alert.Y), ALERT_TURN_SPEED, delta);
		}
		else
			HandleLookout(delta);
        TransitionToNextState();
	}

	/// <summary>
	/// Keeps _alertAt on an enemy that is being spotted right now: re-read from Spotting every
	/// AWARE_CHECK_INTERVAL (and at once when he comes back to idle/patrol from anything else). Once
	/// nobody of his team spots it any more he looks at where it last was for ALERT_HOLD, no longer
	/// following it - he can't just know.
	/// </summary>
	private void UpdateAlert(double delta)
	{
		if (HoldFire)
		{
			_alertAt = null;
			return;
		}

		ulong frame = Engine.GetProcessFrames();
		bool resumed = frame - _alertFrame > 1;
		_alertFrame = frame;

		_alertT -= delta;
		if (_alertT > 0.0 && !resumed)
			return;
		_alertT = AWARE_CHECK_INTERVAL;
		if (FindSpottedEnemyNear() is Vector2 spotted)
		{
			_alertAt = spotted;
			_alertHoldT = ALERT_HOLD;
			return;
		}

		_alertHoldT -= AWARE_CHECK_INTERVAL;
		if (resumed || _alertHoldT <= 0.0)
			_alertAt = null;
	}

	/// <summary>
	/// The nearest enemy his team currently has spotted (Spotting, what shows on the minimap) within
	/// ALERT_RADIUS, or null.
	/// </summary>
	private Vector2? FindSpottedEnemyNear()
	{
		if (Spotting.Current == null)
			return null;

		var me = new Vector2(GlobalPosition.X, GlobalPosition.Z);
		Vector2? best = null;
		float bestD2 = ALERT_RADIUS * ALERT_RADIUS;
		foreach (var mark in Spotting.Current.MarksFor(_teamMembership))
		{
			if (mark.State != Spotting.MarkState.Spotted)
				continue;
			float d2 = me.DistanceSquaredTo(mark.Position);
			if (d2 > bestD2)
				continue;
			best = mark.Position;
			bestD2 = d2;
		}
		return best;
	}

	private void ResetLookout()
	{
		_lookoutT = 0.0;
		_eyeAngle = 0.0;
		_lookoutD = 0.0;
	}
	
	private Node3D? FindVisibleEnemy(float radius)
	{
		var space = GetWorld3D().DirectSpaceState;

		Node3D? best = null;
		float bestD2 = float.PositiveInfinity;
		bool bestFlying = false;

		var myEye = GlobalPosition + Vector3.Up * 1.4f; // “eye” height

		foreach (var entity in Sight.Targets)
		{
			if (entity == this) 
				continue;
			
			if (entity.IsInState(TeamEntityStates.TERMINATED))
				continue;

			// Filter enemies: by whose it is, so an enemy's empty tank (a decoy) counts too.
			if (!entity.IsHostileTo(_teamMembership))
				continue;

			if (!Sight.IsInRange(entity, GlobalPosition, radius))
				continue;

			var enemyPos = AimPointOf(entity);

			// Not worth a bullet (a tank, an empty vehicle): only a grenade in throwing range.
			if (!entity.CanBeHurtBy(RIFLE_DAMAGE) && !CanGrenade(entity))
				continue;
			// The nearest, but one in the air only when there is nobody on the ground.
			var d2 = myEye.DistanceSquaredTo(enemyPos);
			bool flying = entity.IsFlying;
			if (best != null && (flying == bestFlying ? d2 >= bestD2 : flying))
				continue;

            if (!IsInFieldOfView(myEye, enemyPos, SOLDIER_FOV)) // total cone angle
                continue;

            if (!HasLineOfSight(space, myEye, entity, enemyPos))
				continue;

			best = entity;
			bestD2 = d2;
			bestFlying = flying;
		}

		return best;
	}

    private bool IsInFieldOfView(Vector3 myEye, Vector3 enemyPos, float AngleDeg)
    {
        // Reconstruct forward the same way RotateTowards sets it
        float yaw = (float)_eyeAngle + GlobalRotation.Y;
        var forward = new Vector3(-Mathf.Sin(yaw), 0, -Mathf.Cos(yaw));

        // Flatten enemy direction to XZ plane
        var toEnemy = new Vector3(enemyPos.X - myEye.X, 0, enemyPos.Z - myEye.Z).Normalized();

        float dot = forward.Dot(toEnemy);
        return dot >= Mathf.Cos(Mathf.DegToRad(AngleDeg / 2));
    }

    private bool HasLineOfSight(PhysicsDirectSpaceState3D space, Vector3 from, Node3D enemyRoot, Vector3 enemyAim)
	{
		if (SmokeScreens.Blocks(from, enemyAim))
			return false;

		var ray = new PhysicsRayQueryParameters3D
		{
			From = from,
			To = enemyAim,
			CollideWithAreas = true,
			CollideWithBodies = true,
			CollisionMask = 0b1111 // include obstacles + units; tune
		};

		// Don’t let self-block
		ray.Exclude = new Godot.Collections.Array<Rid> { GetRid() };

		var res = space.IntersectRay(ray);
		if (!res.TryGetValue("collider", out var cv))
			return false;

		if (cv.AsGodotObject() is not Node hitNode)
			return false;

		// If the ray hits anything belonging to the enemy entity, we consider it visible
		for (Node n = hitNode; n != null; n = n.GetParent())
			if (n == enemyRoot)
				return true;

		return false;
	}

	private void HandleOnTheWay(double delta)
	{
		var globalPositionFlat = new Vector3(GlobalPosition.X, 0, GlobalPosition.Z);
		if ((MoveToCoordinates - globalPositionFlat).Length() > 1f)
		{
			var step = StepTowards(MoveToCoordinates, delta, MOVE_SPEED, out var steer, out _);
			if (step == StepResult.Degenerate)
				return;

			// Face the way we are walking (round a tree too), every frame, the same way patrol
			// does. Rotating only when the order is issued leaves the soldier strafing every
			// waypoint after the first, since TransitionToNextState swaps the target without
			// touching rotation.
			if (step == StepResult.Moved)
				RotateTowards(GlobalPosition + steer);

			Mute();

			return;
		}

		TransitionToNextState();
	}

	private void TransitionToNextState(bool ignoreIdle = false, bool stopSound = true)
	{
		var nextState = GetNextState();
		if (ignoreIdle && (nextState.Item1 == TeamEntityStates.IDLE))
			return;
		if (nextState.Item1 == TeamEntityStates.ONTHEWAY || nextState.Item1 == TeamEntityStates.EXITING)
			_moveToCoords = (Vector2)nextState.Item2;
		if (nextState.Item1 == TeamEntityStates.BUILDING)
			_buildSite = nextState.Item2 as BuildSite;
		if (nextState.Item1 == TeamEntityStates.SPOT && nextState.Item2 is Vector2 spotAt)
			_spotAt = spotAt;
		if (nextState.Item1 == TeamEntityStates.BOARDING)
			_boardTarget = nextState.Item2 as TeamEntity;
		if (nextState.Item1 == TeamEntityStates.ARMING)
		{
			_armCrate = nextState.Item2 as Crate;
			_armT = 0.0;
		}
		SetNewState(nextState.Item1);

		if (stopSound) Mute();
	}

	private void Mute()
	{
		if (_sfxSound.HasValue)
		{
			Main3d.Current.Audio.Stop(_sfxSound.Value);
			_sfxSound = null;
		}
	}

	/// <summary>Hit: shot or blown up, his next step puts him in TERMINATED.</summary>
	private bool _killed;

	/// <summary>The helmet's own collision shape on top of the body box (Soldier.tscn).</summary>
	private Node _helmet;

	/// <summary>A bullet - any, the turret's too - that lands on the helmet glances off: he lives.</summary>
	protected override bool HitPart(Node part, int punch, TeamEntity shooter)
	{
		if (_helmet == null || part != _helmet)
			return false;
		Main3d.Current.Audio.Play3D("metal_ricochet", GlobalPosition + Vector3.Up * 1.6f);
		return true;
	}

	/// <summary>
	/// He stays in the tree, hidden, but is off every layer: sight lines, bullets and clicks go
	/// through where he fell. (A wreck keeps its colliders - it is still there to see.)
	/// </summary>
	protected override void OnTerminated()
	{
		base.OnTerminated();
		CollisionLayer = 0;
	}

	/// <summary>Any hit kills him (BreakAt 1). Inside a carrier he dies only through it (TeamEntity.Kill).</summary>
	protected override void Break(TeamEntity shooter)
	{
		if (_killed)
			return;
		_killed = true;
		Mute();
		Main3d.Current.Audio.Play3D("soldier_died", GlobalPosition);
	}

	/// <summary>Metres walked per footstep sound.</summary>
	private const float STEP_LENGTH = 0.8f;
	/// <summary>Seconds between one soldier's radio chatter while idle or on patrol, picked anew each time.</summary>
	private const float RADIO_MIN_INTERVAL = 20f;
	private const float RADIO_MAX_INTERVAL = 60f;
	private Vector3? _stepLastPos;
	private float _stepWalked;
	private double _radioT = GD.RandRange(5.0, RADIO_MAX_INTERVAL);

	/// <summary>
	/// Footsteps while he walks, and now and then radio chatter while he stands idle or patrols.
	/// Every peer works these out itself from synced state (position, NetState) and plays them only
	/// there (<see cref="AudioManager.PlayHere3D"/>), so they never go over the network.
	/// </summary>
	private void UpdateSounds(double delta)
	{
		if (GameUtils.IsHeadless || !IsVisibleInTree()
			|| IsInState(TeamEntityStates.TERMINATED) || IsInState(TeamEntityStates.BOARDED) || IsInState(TeamEntityStates.PARACHUTE))
		{
			_stepLastPos = null;
			return;
		}

		var audio = Main3d.Current?.Audio;
		if (audio == null)
			return;

		bool walking = IsInState(TeamEntityStates.ONTHEWAY) || IsInState(TeamEntityStates.PATROL) || IsInState(TeamEntityStates.BOARDING);
		if (walking && _stepLastPos is { } last)
		{
			float moved = new Vector2(GlobalPosition.X - last.X, GlobalPosition.Z - last.Z).Length();
			if (moved < 5f)   // more is a jump (placed, synced in late), not walking
				_stepWalked += moved;
			if (_stepWalked >= STEP_LENGTH)
			{
				_stepWalked = 0f;
				audio.PlayHere3D("soldier_walk", GlobalPosition);
			}
		}
		_stepLastPos = GlobalPosition;

		// No radio in the camp.
		if (!IsVillager && (IsInState(TeamEntityStates.IDLE) || IsInState(TeamEntityStates.PATROL)))
		{
			_radioT -= delta;
			if (_radioT <= 0)
			{
				_radioT = GD.RandRange(RADIO_MIN_INTERVAL, RADIO_MAX_INTERVAL);
				audio.PlayHere3D("soldier_radio", GlobalPosition + Vector3.Up * 1.4f);
			}
		}
	}

	private void ReportDebug()
	{
		// Inside a vehicle or tower he looks out through it, if at all - his own cone means nothing.
		if (IsInState(TeamEntityStates.BOARDED))
			return;

		if (GameDebug.Current == null || !GameDebug.Current.IsEnabled)
			return;

		float yaw = (float)_eyeAngle + GlobalRotation.Y;
		var eye = GlobalPosition + Vector3.Up * 1.4f;
		var forward = new Vector3(-Mathf.Sin(yaw), 0, -Mathf.Cos(yaw));
		var exclude = new Godot.Collections.Array<Rid> { GetRid() };
		var (fov, range) = View;
		GameDebug.Current.RegisterSight(GetWorld3D().DirectSpaceState, eye, forward, fov, range, exclude);
	}

	/// <summary>What _animPlayer is playing, null once it has run out (Idle doesn't loop). Kept here: asking it makes a new string.</summary>
	private string _playing;

	private void PlayAnimation(string name)
	{
		if (_playing == name)
			return;
		_playing = name;
		_animPlayer.Play(name);
	}

    private void HandleAnimation()
	{
		if (IsInState(TeamEntityStates.ONTHEWAY) || IsInState(TeamEntityStates.PATROL))
		{
			PlayAnimation("Walking");
		}

		// Walking up to get in, or waiting under a landing heli: from his synced position, so
		// every peer tells the two apart.
		if (IsInState(TeamEntityStates.BOARDING))
		{
			var moved = new Vector2(GlobalPosition.X - _animLastPos.X, GlobalPosition.Z - _animLastPos.Z).LengthSquared() > 0.0001f;
			PlayAnimation(moved ? "Walking" : "Idle");
		}
		_animLastPos = GlobalPosition;

		// The tube to his eye; anyone else fights in whatever pose he was in.
		if (IsInState(TeamEntityStates.ATTACK) && _emptyTubeT > 0.0)
			PlayAnimation("Aiming");

		if (IsInState(TeamEntityStates.TERMINATED))
		{
			Visible = false;
		}

		// The canopy only while he comes down; from synced state, so every peer shows it.
		if (_parachute != null)
			_parachute.Visible = IsInState(TeamEntityStates.PARACHUTE);
		// The binoculars to his face (no animation of their own yet); from synced NetBinoculars.
		if (_binoculars != null)
			_binoculars.Visible = NetBinoculars && !IsInState(TeamEntityStates.TERMINATED);
		if (IsInState(TeamEntityStates.PARACHUTE))
			PlayAnimation("Idle");

		if (IsInState(TeamEntityStates.IDLE) || IsInState(TeamEntityStates.BUILDING) || IsInState(TeamEntityStates.ARMING)
			|| IsInState(TeamEntityStates.SPOT))
		{
			PlayAnimation("Idle");
			if (RaycastToTerrain(out var gnd, out _))
				GlobalPosition = new Vector3(GlobalPosition.X, gnd.Y, GlobalPosition.Z);
		}

		// Whatever he boarded puts him where he belongs - no snapping him to the ground here, a
		// tower holds him up in its cabin. He may still be in view, at a gun, so not mid-stride.
		if (IsInState(TeamEntityStates.BOARDED))
			PlayAnimation("Idle");
	}
}
