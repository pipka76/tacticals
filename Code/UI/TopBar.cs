using Godot;

/// <summary>
/// The menus' top tab bar (Field Tabs design): Battle, Profile, Ranks, Battlelog tabs, and the
/// account button, Options and Quit on the right. Lives under Main3d's CanvasLayer above the menus;
/// Main3d.NavigateTo shows it on the StartMenu and LobbyMenu only (inside a battle's flow the
/// tabs would leave the battle behind), HideMenus hides it with the rest.
/// The pages behind the tabs live in StartMenu (<see cref="StartMenu.Page"/>).
/// </summary>
public partial class TopBar : Control
{
	public static TopBar Current { get; private set; }

	private Button _battleTab, _profileTab, _ranksTab, _battlelogTab;
	private Button _account;

	public override void _Ready()
	{
		Current = this;
		const string root = "Bar/Row/";
		_battleTab = GetNode<Button>(root + "Tabs/Battle");
		_profileTab = GetNode<Button>(root + "Tabs/Profile");
		_ranksTab = GetNode<Button>(root + "Tabs/Ranks");
		_battlelogTab = GetNode<Button>(root + "Tabs/Battlelog");
		_account = GetNode<Button>(root + "Right/Account");

		_battleTab.Pressed += () => OpenPage(StartMenu.Page.Home);
		_profileTab.Pressed += () => OpenPage(StartMenu.Page.Profile);
		_ranksTab.Pressed += () => OpenPage(StartMenu.Page.Ranks);
		GetNode<Button>(root + "Right/Options").Pressed += () => OpenPage(StartMenu.Page.Options);
		GetNode<Button>(root + "Right/Quit").Pressed += () => GetTree().Quit();
		_account.Pressed += OnAccountPressed;

		// Login may have finished before we were ready (StartMenu precedes us in the CanvasLayer).
		SetAccount(StartMenu.Current?.LoggedAs);
	}

	/// <summary>Marks the tab of <paramref name="page"/> as the open one (Options marks none).</summary>
	public void SetActive(StartMenu.Page page)
	{
		_battleTab.SetPressedNoSignal(page == StartMenu.Page.Home);
		_profileTab.SetPressedNoSignal(page == StartMenu.Page.Profile);
		_ranksTab.SetPressedNoSignal(page == StartMenu.Page.Ranks);
		_battlelogTab.SetPressedNoSignal(false);
	}

	/// <summary>The account button's text: the logged-in profile, or Log in when null.</summary>
	public void SetAccount(string loggedAs)
	{
		if (_account != null)
			_account.Text = string.IsNullOrEmpty(loggedAs) ? "Log in" : loggedAs;
	}

	private static void OpenPage(StartMenu.Page page)
	{
		var start = StartMenu.Current;
		if (start == null)
			return;
		if (!start.Visible)
			Main3d.Current.NavigateTo(Main3d.NAVIGATE_TARGET.STARTMENU);
		start.ShowPage(page);
	}

	private void OnAccountPressed()
	{
		OpenPage(StartMenu.Page.Home);
		StartMenu.Current?.OnLoginRegisterPressed();
	}
}
