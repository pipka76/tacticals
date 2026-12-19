using Godot;
using System;
using tacticals_api_server.Domain;

/// <summary>
/// The Register dialog, opened from the login dialog (a child of it, shown in its place).
/// Success or Back returns to the login dialog.
/// </summary>
public partial class RegisterMenu : Control
{
	private Label _registerError;
	private LineEdit _name;
	private LineEdit _email;
	private LineEdit _pwd;
	private Button _registerButton;

	public override void _Ready()
	{
		_registerError = GetNode<Label>("Center/Panel/VBox/Error");
		_name = GetNode<LineEdit>("Center/Panel/VBox/IGNInput");
		_email = GetNode<LineEdit>("Center/Panel/VBox/EInput");
		_pwd = GetNode<LineEdit>("Center/Panel/VBox/PInput");
		_registerButton = GetNode<Button>("Center/Panel/VBox/Buttons/btnRegister");
		this.VisibilityChanged += () =>
		{
			if (!this.Visible)
				return;
			_registerError.Text = string.Empty;
			_name.GrabFocus();
		};
	}

	// Enter in the password field registers, like the button.
	private void OnPasswordSubmitted(string _) => OnRegisterActionPressed();

	private async void OnRegisterActionPressed()
	{
		if (_registerButton.Disabled)
			return;

		_registerError.Text = string.Empty;
		_registerButton.Disabled = true;
		try
		{
			if (await BattleServer.Current.RegisterProfile(new UProfile(_name.Text, _email.Text, _pwd.Text)))
				this.Visible = false;
			else
				_registerError.Text = "Register failed.";
		}
		catch (Exception ex)
		{
			_registerError.Text = ex.Message;
			GD.Print(ex.Message);
		}
		_registerButton.Disabled = false;
	}

	private void OnCancelPressed()
	{
		this.Visible = false;
	}
}
