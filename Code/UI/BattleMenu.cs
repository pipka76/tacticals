using Godot;
using System;
using System.Linq;

/// <summary>
/// Step 3 of the battle flow: the lobby of one battle. Polls the API for the players and their
/// ready state. The owner gets Start once everyone is ready, and everyone moves on to
/// PrepareForBattle once the battle is running.
/// </summary>
public partial class BattleMenu : Control, IGameMenu
{
	// A failed poll is retried; this many in a row means the battle is gone (e.g. the owner left).
	private const int MAX_MISSED_POLLS = 3;
	/// <summary>As the API has it (BattleRegistry.MAX_PLAYERS_WITH_BOTS): one team each.</summary>
	private const int MAX_PLAYERS_WITH_BOTS = 3;

	private Container _playersList;
	private Control _playerTemplate;
	private Button _readyButton;
	private Button _startButton;
	private Button _addBotButton;
	private Button _watchButton;
	private Label _you;
	private Label _status;
	private Timer _pollTimer;
	private bool _refreshing;
	private int _missedPolls;

	private Guid BattleId => Main3d.Current.Session.BattleId;

	public void OnNavigateTo(NavigateContext context)
	{
		_missedPolls = 0;
		_readyButton.SetPressedNoSignal(false);
		_readyButton.Disabled = false;
		_startButton.Visible = false;
		_startButton.Disabled = false;
		_addBotButton.Visible = false;
		_addBotButton.Disabled = false;
		_status.Text = string.Empty;
		_watchButton.Visible = false;
		_watchButton.Disabled = false;
		ShowReady(false);
		ShowWatching(false);
		GetNode<Label>("Panel/VBox/Me/Row/MyName").Text =
			BattleServer.Current.CurrentProfile?.Name ?? "---";
		ClearPlayers();
		RefreshBattle();
	}

	public override void _Ready()
	{
		_playersList = GetNode<Container>("Panel/VBox/OtherPlayers");
		_playerTemplate = GetNode<Control>("Panel/VBox/AnotherPlayer");
		_readyButton = GetNode<Button>("Panel/VBox/Me/Row/btnReady");
		_startButton = GetNode<Button>("btnStartGame");
		_addBotButton = GetNode<Button>("Panel/VBox/btnAddBot");
		_watchButton = GetNode<Button>("Panel/VBox/Me/Row/btnWatch");
		_you = GetNode<Label>("Panel/VBox/Me/Row/You");
		_status = GetNode<Label>("Panel/VBox/Status");
		_pollTimer = GetNode<Timer>("PollTimer");
		this.VisibilityChanged += () =>
		{
			if (this.Visible)
				_pollTimer.Start();
			else
				_pollTimer.Stop();
		};
	}

	/// <summary>Ready reads as olive "Ready ✓" once pressed, a plain "Ready" button before.</summary>
	private void ShowReady(bool ready)
	{
		_readyButton.ThemeTypeVariation = ready ? "PrimaryButton" : "";
		_readyButton.Text = ready ? "Ready ✓" : "Ready";
	}

	/// <summary>Someone who watches has no army to be ready with.</summary>
	private void ShowWatching(bool watching)
	{
		Main3d.Current.Session.IsSpectator = watching;
		_readyButton.Visible = !watching;
		_you.Text = watching ? "You watch" : "You";
		_watchButton.Text = watching ? "Play instead" : "Watch";
		GetNode<Label>("Panel/VBox/Hint").Text = watching
			? "Only bots play in this battle. It can start with two or three of them."
			: "Mark yourself ready. The battle's owner starts it once everyone is.";
	}

	private async void OnWatchPressed()
	{
		_watchButton.Disabled = true;
		bool watch = !Main3d.Current.Session.IsSpectator;
		var error = await BattleServer.Current.SetSpectating(BattleId, watch);
		_status.Text = error ?? string.Empty;
		_watchButton.Disabled = false;
		// Either way the API has us as not ready to play now.
		if (error == null)
		{
			_readyButton.SetPressedNoSignal(false);
			ShowReady(false);
		}
		RefreshBattle();
	}

	private async void OnReadyToPlay(bool toggled_on)
	{
		ShowReady(toggled_on);
		_readyButton.Disabled = true;
		await BattleServer.Current.SetPlayerReady(BattleId, toggled_on);
		_readyButton.Disabled = false;
		RefreshBattle();
	}

	private async void RefreshBattle()
	{
		// A slow API shouldn't stack up overlapping polls.
		if (_refreshing || BattleId == Guid.Empty)
			return;

		var battleId = BattleId;
		_refreshing = true;
		var battle = await BattleServer.Current.GetBattle(battleId);
		_refreshing = false;

		// We may have left or moved on while waiting.
		if (!this.Visible || battleId != BattleId)
			return;

		var myId = BattleServer.Current.CurrentProfile?.Id ?? Guid.Empty;
		if (battle == null || battle.Peers.All(p => p.Id != myId))
		{
			if (battle == null && ++_missedPolls < MAX_MISSED_POLLS)
				return;

			BackToLobby("The battle was disbanded.");
			return;
		}
		_missedPolls = 0;

		GetNode<Label>("Header/Row/Center/BattleName").Text = battle.Name.ToUpperInvariant();

		bool watching = battle.Peers.First(p => p.Id == myId).IsSpectator;
		ShowWatching(watching);

		if (battle.IsRunning)
		{
			// The owner started it; its game server is up.
			Main3d.Current.NavigateTo(Main3d.NAVIGATE_TARGET.PREPAREMENU);
			return;
		}

		ClearPlayers();
		foreach (var p in battle.Peers)
		{
			if (p.Id == myId)
				continue;

			var newp = (Control) _playerTemplate.Duplicate();
			newp.Visible = true;
			newp.Name = p.Id.ToString();
			newp.GetNode<Label>("Row/Name").Text = p.Name;
			var ready = newp.GetNode<Label>("Row/Ready");
			ready.Text = p.IsSpectator ? "WATCHING" : p.IsReady ? "READY ✓" : "NOT READY";
			// Olive when ready, muted grey-green while not.
			ready.AddThemeColorOverride("font_color", p.IsReady ? new Color(0.31f, 0.42f, 0.227f) : new Color(0.353f, 0.388f, 0.337f));
			var remove = newp.GetNode<Button>("Row/btnRemove");
			remove.Visible = p.IsBot && battle.Owner == myId;
			var botId = p.Id;
			remove.Pressed += () => OnRemoveBotPressed(botId);
			_playersList.AddChild(newp);
		}

		int fighters = battle.Peers.Count(p => !p.IsSpectator);
		_addBotButton.Visible = battle.Owner == myId && fighters < MAX_PLAYERS_WITH_BOTS;
		// Whoever watches sees every side, so only while no other person is here.
		_watchButton.Visible = battle.Owner == myId && battle.Peers.All(p => p.IsBot || p.Id == myId);
		// Same rules the API enforces on battle/start.
		_startButton.Visible = battle.Owner == myId && battle.Peers.All(p => p.IsReady) && (!watching || fighters >= 2);
	}

	private async void OnAddBotPressed()
	{
		_addBotButton.Disabled = true;
		_status.Text = await BattleServer.Current.AddBot(BattleId) ?? string.Empty;
		_addBotButton.Disabled = false;
		RefreshBattle();
	}

	private async void OnRemoveBotPressed(Guid botId)
	{
		await BattleServer.Current.RemoveBot(BattleId, botId);
		RefreshBattle();
	}

	private void ClearPlayers()
	{
		foreach (Node child in _playersList.GetChildren())
		{
			_playersList.RemoveChild(child);
			child.QueueFree();
		}
	}

	private void StartTheGame()
	{
		// PrepareForBattle asks the API to start the game server and waits for it.
		_startButton.Disabled = true;
		Main3d.Current.NavigateTo(Main3d.NAVIGATE_TARGET.PREPAREMENU);
	}

	private async void OnLeavePressed()
	{
		await BattleServer.Current.LeaveBattle(BattleId);
		BackToLobby(null);
	}

	private void BackToLobby(string message)
	{
		Main3d.Current.Session.LeaveBattle();
		var context = new NavigateContext();
		if (message != null)
			context.Metadata.Add(LobbyMenu.MESSAGE_META, message);
		Main3d.Current.NavigateTo(Main3d.NAVIGATE_TARGET.LOBBYMENU, context);
	}
}
