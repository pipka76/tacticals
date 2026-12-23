using Godot;
using tacticals.Code.Game;

/// <summary>
/// Over the battlefield, what BattleReferee says about the battle as a whole: a banner while the
/// players load and count down to the start, and the result at the end. The result is a
/// placeholder: a word, who won and a button back to the lobby.
/// </summary>
public partial class BattleOverlay : Control
{
	private Control _banner;
	private Label _bannerText;
	private Control _result;
	private Label _title;
	private Label _details;

	public override void _Ready()
	{
		_banner = GetNode<Control>("Banner");
		_bannerText = GetNode<Label>("Banner/Text");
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
		referee.Started += Hide;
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

	private void ShowResult(BattleReferee.Outcome outcome, TeamMembership winner)
	{
		_title.Text = outcome switch
		{
			BattleReferee.Outcome.Victory => "Victory",
			BattleReferee.Outcome.Draw => "Draw",
			_ => "Defeat",
		};
		_details.Text = outcome switch
		{
			BattleReferee.Outcome.Victory => "Your team is the last one standing.",
			BattleReferee.Outcome.Draw => "Nobody is left standing.",
			_ when winner == TeamMembership.NEUTRAL => "Your team is out. The others fight on.",
			_ => $"Your team is out. {winner} wins.",
		};
		_banner.Hide();
		_result.Show();
		Show();
	}
}
