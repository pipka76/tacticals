using Godot;
using System;
using System.Collections.Generic;

/// <summary>
/// Keeps the 3D scene behind the menus alive (Field Tabs design): the camera drifts slowly,
/// the tank's turret scans the field, and a helicopter flies across now and then with its rotor
/// spinning. Parts of the models are found by name (turret, rotor), so a model without them just
/// stays still. Runs only while the scene is visible (Main3d hides it during a battle).
/// Its WorldEnvironment (sky, fog) is switched off while hidden: hiding doesn't stop a
/// WorldEnvironment applying, and it would put the menu's fog over the battle.
/// </summary>
public partial class MenuBackground : Node3D
{
	[Export] public float CameraSwayDegrees = 3.5f;
	[Export] public float CameraDrift = 1.2f;
	[Export] public float TurretScanDegrees = 28f;
	[Export] public float HeliSpeed = 7f;
	[Export] public float HeliHeight = 13f;
	[Export] public float HeliDepth = -48f;
	/// <summary>Half the width of the heli's flight line; it waits this long (s) between passes.</summary>
	[Export] public float HeliRange = 90f;
	[Export] public float HeliPause = 6f;
	[Export] public float RotorSpeed = 25f;

	private Camera3D _camera;
	private Transform3D _cameraBase;
	private readonly List<(Node3D Node, Basis Base)> _turrets = new();
	private Node3D _heli;
	private readonly List<Node3D> _rotors = new();
	private float _time;
	private float _heliX;
	private float _heliWait;
	private WorldEnvironment _worldEnvironment;
	private Godot.Environment _environment;

	public override void _Ready()
	{
		// The dedicated server never shows the menus.
		if (DisplayServer.GetName() == "headless")
		{
			SetProcess(false);
			return;
		}

		_worldEnvironment = GetNodeOrNull<WorldEnvironment>("WorldEnvironment");
		_environment = _worldEnvironment?.Environment;
		VisibilityChanged += UpdateEnvironment;
		UpdateEnvironment();

		_camera = GetNode<Camera3D>("Camera3D");
		_cameraBase = _camera.Transform;

		var tank = GetNodeOrNull<Node3D>("Tank");
		if (tank != null)
			foreach (var turret in FindByName(tank, "turret"))
				_turrets.Add((turret, turret.Transform.Basis));

		_heli = GetNodeOrNull<Node3D>("Helicopter");
		if (_heli != null)
		{
			foreach (var name in new[] { "rotor", "propel", "blade" })
				_rotors.AddRange(FindByName(_heli, name));
			_heliX = -HeliRange;
		}
	}

	public override void _Process(double delta)
	{
		if (!IsVisibleInTree())
			return;

		float dt = (float)delta;
		_time += dt;

		// Camera: a slow sideways drift and sway around where the scene put it.
		var sway = Mathf.DegToRad(CameraSwayDegrees) * Mathf.Sin(_time * 0.07f);
		var t = _cameraBase;
		t.Basis = new Basis(Vector3.Up, sway) * _cameraBase.Basis;
		t.Origin += new Vector3(CameraDrift * Mathf.Sin(_time * 0.05f), 0, 0);
		_camera.Transform = t;

		// Turret: scans left and right, resting a moment at each end.
		var scan = Mathf.DegToRad(TurretScanDegrees) * Mathf.Sin(_time * 0.35f) * (1f + 0.25f * Mathf.Sin(_time * 0.11f));
		foreach (var (node, basis) in _turrets)
			node.Basis = new Basis(Vector3.Up, scan) * basis;

		UpdateHeli(dt);
	}

	/// <summary>The menu's look only while the menu shows; a level brings its own.</summary>
	private void UpdateEnvironment()
	{
		if (_worldEnvironment != null)
			_worldEnvironment.Environment = IsVisibleInTree() ? _environment : null;
	}

	private void UpdateHeli(float dt)
	{
		if (_heli == null)
			return;

		foreach (var rotor in _rotors)
			rotor.RotateY(RotorSpeed * dt);

		if (_heliWait > 0)
		{
			_heliWait -= dt;
			_heli.Visible = false;
			return;
		}

		_heli.Visible = true;
		_heliX += HeliSpeed * dt;
		if (_heliX > HeliRange)
		{
			_heliX = -HeliRange;
			_heliWait = HeliPause;
		}

		// A gentle bob and a slight nose-down tilt, flying along +X.
		var bob = 0.6f * Mathf.Sin(_time * 0.8f);
		_heli.Position = new Vector3(_heliX, HeliHeight + bob, HeliDepth);
	}

	/// <summary>Every Node3D under <paramref name="root"/> whose name contains <paramref name="part"/> (any case).</summary>
	private static IEnumerable<Node3D> FindByName(Node root, string part)
	{
		foreach (Node child in root.GetChildren())
		{
			if (child is Node3D n3 && child.Name.ToString().Contains(part, StringComparison.OrdinalIgnoreCase))
				yield return n3;
			foreach (var found in FindByName(child, part))
				yield return found;
		}
	}
}
