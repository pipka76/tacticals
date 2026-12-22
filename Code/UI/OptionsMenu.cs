using Godot;
using tacticals.Code.Game;

/// <summary>
/// The Options page of the StartMenu (TopBar's Options button), the settings dialog: for now the
/// audio - music and sound effects, each on/off and its volume. Changes apply at once
/// (<see cref="GameSettings.Apply"/>) and are saved when a toggle or slider drag ends, or the page closes.
/// </summary>
public partial class OptionsMenu : Control
{
	private const string Rows = "Center/Panel/VBox/";

	private CheckBox _musicOn;
	private HSlider _musicVolume;
	private Label _musicValue;
	private CheckBox _soundOn;
	private HSlider _soundVolume;
	private Label _soundValue;

	private bool _syncing;   // true while the controls are being set from the settings
	private bool _dirty;     // changed since last saved

	public override void _Ready()
	{
		_musicOn = GetNode<CheckBox>(Rows + "MusicRow/Row/On");
		_musicVolume = GetNode<HSlider>(Rows + "MusicRow/Row/Volume");
		_musicValue = GetNode<Label>(Rows + "MusicRow/Row/Value");
		_soundOn = GetNode<CheckBox>(Rows + "SoundRow/Row/On");
		_soundVolume = GetNode<HSlider>(Rows + "SoundRow/Row/Volume");
		_soundValue = GetNode<Label>(Rows + "SoundRow/Row/Value");

		_musicOn.Toggled += on => Change(() => GameSettings.MusicOn = on, save: true);
		_soundOn.Toggled += on => Change(() => GameSettings.SoundOn = on, save: true);
		_musicVolume.ValueChanged += v => Change(() => GameSettings.MusicVolume = (float)v / 100f, save: false);
		_soundVolume.ValueChanged += v => Change(() => GameSettings.SoundVolume = (float)v / 100f, save: false);
		_musicVolume.DragEnded += _ => SaveIfDirty();
		_soundVolume.DragEnded += _ => SaveIfDirty();
		GetNode<Button>(Rows + "Buttons/Reset").Pressed += () =>
		{
			GameSettings.ResetAudio();
			_dirty = true;
			SaveIfDirty();
			Refresh();
		};

		VisibilityChanged += () =>
		{
			if (Visible) Refresh();
			else SaveIfDirty();
		};
		Refresh();
	}

	public override void _ExitTree() => SaveIfDirty();

	/// <summary>Sets the controls from <see cref="GameSettings"/>.</summary>
	private void Refresh()
	{
		_syncing = true;
		_musicOn.ButtonPressed = GameSettings.MusicOn;
		_musicVolume.Value = Mathf.Round(GameSettings.MusicVolume * 100f);
		_soundOn.ButtonPressed = GameSettings.SoundOn;
		_soundVolume.Value = Mathf.Round(GameSettings.SoundVolume * 100f);
		_syncing = false;
		UpdateRows();
	}

	private void Change(System.Action set, bool save)
	{
		if (_syncing) return;
		set();
		GameSettings.Apply();
		_dirty = true;
		if (save) SaveIfDirty();
		UpdateRows();
	}

	private void SaveIfDirty()
	{
		if (!_dirty) return;
		GameSettings.Save();
		_dirty = false;
	}

	/// <summary>Percent labels; a switched-off row's slider is faded and locked.</summary>
	private void UpdateRows()
	{
		UpdateRow(_musicOn, _musicVolume, _musicValue);
		UpdateRow(_soundOn, _soundVolume, _soundValue);
	}

	private static void UpdateRow(CheckBox on, HSlider volume, Label value)
	{
		value.Text = $"{volume.Value:0}%";
		volume.Editable = on.ButtonPressed;
		var faded = new Color(1, 1, 1, on.ButtonPressed ? 1f : 0.4f);
		volume.Modulate = faded;
		value.Modulate = faded;
	}
}
