using System.Linq;
using Godot;
using System;
using tacticals_api_server.Domain;

/// <summary>
/// Step 1 of the battle flow and the home of the menus (Field Tabs design): the game mode and
/// To battle (the army is picked later, in PrepareForBattle). The TopBar's tabs open the other pages kept here
/// (<see cref="Page"/>); the login dialog is a child too.
/// </summary>
public partial class StartMenu : Control, IGameMenu
{
    /// <summary>What the StartMenu shows, picked by the TopBar's tabs.</summary>
    public enum Page
    {
        Home,
        Profile,
        Ranks,
        Options,
    }

    public static StartMenu Current { get; private set; }

    private Control _home;
    private Control _profileMenu;
    private Control _optionsMenu;
    private Control _leaderboardMenu;
    private Control _loginMenu;

    private GameMode _gameModeSelected = GameMode.CLASSIC;

    private enum GameMode
    {
        CLASSIC,
        TRAIN_DEFENSE
    }

    public NavigateContext Context { get; set; }

    /// <summary>The logged-in profile as the account button shows it, or null when logged out.</summary>
    public string LoggedAs { get; private set; }

    public override void _Ready()
	{
        Current = this;
        _home = GetNode<Control>("Home");
        _profileMenu = GetNode<Control>("ProfileMenu");
        _optionsMenu = GetNode<Control>("OptionsMenu");
        _leaderboardMenu = GetNode<Control>("LeaderboardMenu");
        _loginMenu = GetNode<Control>("LoginMenu");

        // "Remember me": BattleServer precedes CanvasLayer in Main3d, so it's ready by now.
        // Someone who came to watch (Spectating) needs no login.
        if (!Spectating.IsRequested)
            _ = ((LoginMenu)_loginMenu).TryAutoLogin();
    }

    /// <summary>Shows one page and marks its tab.</summary>
    public void ShowPage(Page page)
    {
        _home.Visible = page == Page.Home;
        _profileMenu.Visible = page == Page.Profile;
        _leaderboardMenu.Visible = page == Page.Ranks;
        _optionsMenu.Visible = page == Page.Options;
        TopBar.Current?.SetActive(page);
    }

    private void OnClassicMode(bool toggledOn)
    {
        if (toggledOn)
            _gameModeSelected = GameMode.CLASSIC;
    }

    private void OnTrainMode(bool toggledOn)
    {
        if (toggledOn)
            _gameModeSelected = GameMode.TRAIN_DEFENSE;
    }

    /// <summary>Started with "-- --offline": the Battle button skips the login check.</summary>
    private static bool IsOfflineTest => OS.GetCmdlineUserArgs().Contains("--offline");

    private void OnBattlePressed()
    {
        // Battles are tied to the profile, so the lobby needs a login. Testing without an API
        // (--offline): the lobby's local Demo / Campain Demo buttons still work.
        if (BattleServer.Current.CurrentProfile == null && !IsOfflineTest)
        {
            _loginMenu.Visible = true;
            return;
        }

        var c = new NavigateContext() { Command = (_gameModeSelected == GameMode.CLASSIC) ? "CLASSIC" : "TRAIN_DEFENSE" };
        Main3d.Current.NavigateTo(Main3d.NAVIGATE_TARGET.LOBBYMENU, c);
    }

    public void OnNavigateTo(NavigateContext context)
    {
        if (context != null && context.Metadata.ContainsKey("LoggedAs"))
        {
            context.Metadata.TryGetValue("LoggedAs", out string lasVal);
            LoggedAs = lasVal;
            TopBar.Current?.SetAccount(LoggedAs);
            return;
        }

        ShowPage(Page.Home);
    }

    /// <summary>The TopBar's account button: logs out, or opens the login dialog.</summary>
    public void OnLoginRegisterPressed()
    {
        if (LoggedAs != null)
        {
            BattleServer.Current.Logout();
            SavedLogin.Clear();
            LoggedAs = null;
            TopBar.Current?.SetAccount(null);
        }
        else
            _loginMenu.Visible = true;
    }
}
