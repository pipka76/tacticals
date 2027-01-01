using Godot;
using System;
using System.Collections.Generic;
using tacticals_api_server.Domain;
using tacticals.Code.Game;
using tacticals.Code.Maps;

/// <summary>
/// Step 4 of the battle flow. Waits for the battle's game server (the owner starts it), connects
/// with a join ticket, shows the minimap of the map the server sends, and once it is in lets the
/// player pick their army (ArmyGrid, remembered in ClientSession.ArmyLayout) before Deploy.
/// Opened with <see cref="DEMO_COMMAND"/> it is the offline Demo instead: no server, the map is
/// generated here, and Deploy builds the level and spawns the army right away. The battle begins (BattleNetwork.BeginBattle) once everyone deployed.
/// </summary>
public partial class PrepareForBattleMenu : Control, IGameMenu
{
	/// <summary>NavigateContext.Command that opens the offline Demo (LobbyMenu).</summary>
	public const string DEMO_COMMAND = "DEMO";
	private const string DEMO_MAP_SCENE = "res://Scenes/Maps/Plains.tscn";
	private const int DEMO_MAP_SIZE = 100;

	private Label _status;
	private Label _progress;
	private Button _deployButton;
	private MinimapView _minimap;
	private MapBlock[][] _shownMap;
	private ArmyGrid _armyGrid;
	/// <summary>The army layout panel around the grid, shown once the map is here.</summary>
	private Control _armyPanel;

	// One retry with a fresh ticket if the first connection attempt fails.
	private bool _retried;
	/// <summary>The offline Demo: no game server, the level is built from <see cref="_demoMap"/>.</summary>
	private bool _demo;
	private MapBlock[][] _demoMap;
	private int _demoUnitCounter;

	public override void _Ready()
	{
		_status = GetNode<Label>("Left/InfoPanel/VBox/Status");
		_progress = GetNode<Label>("Left/InfoPanel/VBox/Progress");
		_deployButton = GetNode<Button>("Right/btnDeploy");
		_minimap = GetNode<MinimapView>("Left/InfoPanel/VBox/MinimapFrame/Minimap");
		// Icons are placed by the size it has.
		_minimap.Resized += DrawMapIcons;
		_armyPanel = GetNode<Control>("Right/ArmyPanel");
		_armyGrid = GetNode<ArmyGrid>("Right/ArmyPanel/VBox/ArmyGrid");
		// Remembered for the next battle.
		_armyGrid.LayoutChanged += () => Main3d.Current.Session.ArmyLayout = _armyGrid.GetLayout();

		Multiplayer.ConnectedToServer += OnConnectedToServer;
		Multiplayer.ConnectionFailed += OnConnectionFailed;
		Multiplayer.ServerDisconnected += OnServerDisconnected;
		BattleNetwork.Current.MapReceived += OnMapReceived;
		BattleNetwork.Current.DeployProgressChanged += OnDeployProgress;
	}

	public void OnNavigateTo(NavigateContext context)
	{
		_retried = false;
		_shownMap = null;
		_minimap.Clear();
		_deployButton.Disabled = true;
		_deployButton.Visible = !Main3d.Current.Session.IsSpectator;
		_progress.Text = string.Empty;
		// Picked once the map is here (OnMapReceived).
		_armyGrid.SetLayout(Main3d.Current.Session.ArmyLayout);
		_armyGrid.Editable = true;
		_armyPanel.Visible = false;
		_demo = context?.Command == DEMO_COMMAND;
		_demoMap = null;
		if (_demo)
			GenerateDemoMap();
		else
			Connect();
	}

	private async void GenerateDemoMap()
	{
		_status.Text = "Generating the map...";
		// Let the status show before generating blocks the main thread.
		await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
		await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
		if (!this.Visible || !_demo)
			return;

		_demoMap = new MapGenerator(DEMO_MAP_SIZE, DEMO_MAP_SIZE).GenerateMap(new FlowFieldManager());
		OnMapReceived(_demoMap);
	}

	/// <summary>Offline: builds the Demo level from the map shown here and spawns the picked army.</summary>
	private void StartDemo(ArmySetup army)
	{
		Main3d.Current.HideMenus();
		var level = (Plains)Main3d.Current.StartGame(DEMO_MAP_SCENE, _demoMap);
		var spawn = level.NearestPassable(MapGenerator.StartCorners(DEMO_MAP_SIZE, DEMO_MAP_SIZE)[0]);
		var session = Main3d.Current.Session;
		session.DemoArmyPicked = true;
		level.SpawnPlayer(spawn);
		session.DemoArmyPicked = false;
		level.SpawnArmy(TeamMembership.BLUE, spawn, army, () => $"DemoUnit{_demoUnitCounter++}");
		level.SpawnVillagers(() => $"DemoUnit{_demoUnitCounter++}");
		level.SetBases(new[] { new TeamBase(TeamMembership.BLUE, level.BaseFlagPoint(spawn)) });
	}

	private async void Connect()
	{
		var session = Main3d.Current.Session;
		BattleEndpoint endpoint;
		if (session.IsOwner && !_retried)
		{
			// Returns once the server is up; also hands out our join ticket.
			_status.Text = "Starting the game server...";
			endpoint = await BattleServer.Current.StartBattle(session.BattleId);
		}
		else
		{
			_status.Text = "Waiting for the game server...";
			endpoint = await BattleServer.Current.GetEndpoint(session.BattleId);
		}

		if (!this.Visible)
			return;

		if (endpoint == null)
		{
			Fail("The game server could not be started.");
			return;
		}

		_status.Text = $"Connecting to {endpoint.Host}:{endpoint.Port}...";
		Main3d.Current.JoinServer(endpoint.Host, endpoint.Port, endpoint.Ticket);
	}

	private void OnConnectedToServer()
	{
		if (!this.Visible)
			return;

		_status.Text = "Downloading the map...";
	}

	private void OnConnectionFailed()
	{
		if (!this.Visible)
			return;

		if (!_retried)
		{
			// Tickets are short-lived; a fresh one is fetched for the retry.
			_retried = true;
			Main3d.Current.LeaveServer();
			Connect();
			return;
		}

		Fail("Could not connect to the game server.");
	}

	private void OnServerDisconnected()
	{
		if (this.Visible)
			Fail("Lost the connection to the game server.");
	}

	private void OnMapReceived(MapBlock[][] map)
	{
		if (!this.Visible)
			return;

		_shownMap = map;
		_minimap.SetMap(ImageTexture.CreateFromImage(Minimap.CreateImage(map)), Minimap.MapInset(map));
		DrawMapIcons();
		if (Main3d.Current.Session.IsSpectator)
		{
			_status.Text = "Waiting for the bots...";
			return;
		}
		_deployButton.Disabled = false;
		_armyPanel.Visible = true;
		_status.Text = "Choose your army for this map, then Deploy.";
	}

	/// <summary>The villagers' camp on the map, so the army can be picked for getting there.</summary>
	private void DrawMapIcons()
	{
		if (_shownMap == null)
			return;
		var icons = new List<MinimapView.MapIcon>();
		if (Campsite.CenterOf(_shownMap) is { } camp)
			icons.Add(BattleHud.Current.CampMark(camp));
		_minimap.Draw(icons, new Vector2(_shownMap.Length, _shownMap[0].Length) * MapConstants.BLOCK_SIZE);
	}

	private void OnDeployProgress(int deployed, int expected)
	{
		_progress.Text = $"Deployed: {deployed}/{expected}";
	}

	private void OnDeployPressed()
	{
		// A team without a living soldier is out (BattleReferee): it would lose right at the start.
		if (!_demo && _armyGrid.ToArmySetup().SoldierCount == 0)
		{
			_status.Text = "Your army needs at least one soldier.";
			return;
		}

		_deployButton.Disabled = true;
		_armyGrid.Editable = false;
		Main3d.Current.Session.ArmyLayout = _armyGrid.GetLayout();
		if (_demo)
		{
			StartDemo(_armyGrid.ToArmySetup());
			return;
		}
		BattleNetwork.Current.Deploy(_armyGrid.ToArmySetup());
		_status.Text = "Waiting for the other players...";
	}

	private void OnLeavePressed()
	{
		// The battle is already running, so the API won't take us out of it; leaving the game
		// server is what counts (it stops waiting for us).
		BackToLobby(null);
	}

	private void Fail(string message)
	{
		GD.Print($"PrepareForBattle: {message}");
		BackToLobby(message);
	}

	private void BackToLobby(string message)
	{
		Main3d.Current.LeaveServer();
		Main3d.Current.Session.LeaveBattle();
		var context = new NavigateContext();
		if (message != null)
			context.Metadata.Add(LobbyMenu.MESSAGE_META, message);
		Main3d.Current.NavigateTo(Main3d.NAVIGATE_TARGET.LOBBYMENU, context);
	}
}
