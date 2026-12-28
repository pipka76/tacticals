using Godot;
using tacticals.Code.Game;

/// <summary>
/// Over the battlefield, what BattleReferee says about the battle as a whole: a banner while the
/// players load and count down to the start, a bar while our base is being captured or we capture one
/// (BaseCapture), and the result at the end. The result is a
/// placeholder: a word, who won and a button back to the lobby.
/// </summary>
public partial class BattleOverlay : Control
{
	private Control _banner;
	private Label _bannerText;
	private Control _capture;
	private Label _captureText;
	private ProgressBar _captureBar;
	private Control _result;
	private Label _title;
	private Label _details;

	public override void _Ready()
	{
		_banner = GetNode<Control>("Banner");
		_bannerText = GetNode<Label>("Banner/Text");
		_capture = GetNode<Control>("Capture");
		_captureText = GetNode<Label>("Capture/VBox/Text");
		_captureBar = GetNode<ProgressBar>("Capture/VBox/Bar");
		_result = GetNode<Control>("Result");
		_title = GetNode<Label>("Result/Center/Panel/VBox/Title");
		_details = GetNode<Label>("Result/Center/Panel/VBox/Details");
		GetNode<Button>("Result/Center/Panel/VBox/btnLobby").Pressed += () => BattleNetwork.Current.LeaveBattle();

		// Main3d adds the referee in its own _Ready, after ours.
		CallDeferred(nameof(Connect));
	}

	private void Connect()
	{
		var referee = BattleReferee.Current;
		referee.StartProgress += ShowProgress;
		referee.Started += _banner.Hide;
		referee.ResultReceived += ShowResult;
	}

	private void ShowProgress(int ready, int expected, int seconds)
	{
		_bannerText.Text = seconds > 0 ? $"The battle starts in {seconds}"
			: expected > 0 ? $"Waiting for the other players... {ready}/{expected}"
			: "Waiting for the other players...";
		_result.Hide();
		_banner.Show();
		Show();
	}

	public override void _Process(double delta)
	{
		if (Visible)
			UpdateCapture();
	}

	private void UpdateCapture()
	{
		_capture.Hide();
		var bases = Main3d.Current.Map?.Bases;
		var team = BattleHud.Current?.Team;
		if (bases == null || !team.HasValue || BattleReferee.Current.CurrentPhase != BattleReferee.Phase.Running)
			return;

		for (int i = 0; i < bases.Count; i++)
		{
			var (state, progress) = BaseCapture.Current.Of(i);
			if (state is BaseCapture.State.Quiet or BaseCapture.State.Captured)
				continue;

			bool ours = bases[i].Team == team.Value;
			var home = Spectating.IsSpectating ? $"The {bases[i].Team} base" : "Your base";
			// Our own base matters more than one we are taking.
			if (_capture.Visible && !ours)
				continue;
			_captureText.Text = state switch
			{
				BaseCapture.State.Capturing => ours ? $"{home} is being captured!" : $"Capturing the {bases[i].Team} base",
				BaseCapture.State.Held => ours && !Spectating.IsSpectating ? "Your soldiers are holding the base" : "Defenders are holding the base",
				_ => $"{home} is no longer under attack",
			};
			_captureBar.Value = progress * 100f;
			_capture.Show();
		}
	}

	private void ShowResult(BattleReferee.Outcome outcome, TeamMembership winner, BattleReferee.OutReason reason)
	{
		var why = reason switch
		{
			BattleReferee.OutReason.BaseCaptured => "Your base was captured.",
			BattleReferee.OutReason.PlayersLeft => "Your team left the battle.",
			_ => "You have no soldiers left.",
		};
		_title.Text = outcome switch
		{
			BattleReferee.Outcome.Victory => "Victory",
			BattleReferee.Outcome.Draw => "Draw",
			BattleReferee.Outcome.Watched => winner == TeamMembership.NEUTRAL ? "Draw" : $"{winner} wins",
			_ => "Defeat",
		};
		_details.Text = outcome switch
		{
			BattleReferee.Outcome.Victory => "Your team is the last one standing.",
			BattleReferee.Outcome.Draw => "Nobody is left standing.",
			BattleReferee.Outcome.Watched => winner == TeamMembership.NEUTRAL ? "Nobody is left standing." : "It is the last team standing.",
			_ when winner == TeamMembership.NEUTRAL => $"{why} The others fight on.",
			_ => $"{why} {winner} wins.",
		};
		_banner.Hide();
		_result.Show();
		Show();
	}
}
