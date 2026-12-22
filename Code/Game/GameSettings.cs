using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// The player's settings (user://settings.cfg), edited on the Options page. Audio: music and sound
/// effects each on/off with a volume, applied to the Music and SFX buses (default_bus_layout.tres).
/// </summary>
public static class GameSettings
{
	public const string MUSIC_BUS = "Music";
	public const string SFX_BUS = "SFX";

	private const string FilePath = "user://settings.cfg";
	private const string AudioSection = "audio";

	public const bool DEFAULT_MUSIC_ON = true;
	public const float DEFAULT_MUSIC_VOLUME = 0.6f;
	public const bool DEFAULT_SOUND_ON = true;
	public const float DEFAULT_SOUND_VOLUME = 1f;

	public static bool MusicOn { get; set; } = DEFAULT_MUSIC_ON;
	/// <summary>0..1, linear.</summary>
	public static float MusicVolume { get; set; } = DEFAULT_MUSIC_VOLUME;
	public static bool SoundOn { get; set; } = DEFAULT_SOUND_ON;
	/// <summary>0..1, linear.</summary>
	public static float SoundVolume { get; set; } = DEFAULT_SOUND_VOLUME;

	/// <summary>Reads the saved settings (defaults where there are none) and applies them.</summary>
	public static void Load()
	{
		var config = new ConfigFile();
		if (config.Load(FilePath) == Error.Ok)
		{
			MusicOn = (bool)config.GetValue(AudioSection, "music_on", DEFAULT_MUSIC_ON);
			MusicVolume = Mathf.Clamp((float)config.GetValue(AudioSection, "music_volume", DEFAULT_MUSIC_VOLUME), 0f, 1f);
			SoundOn = (bool)config.GetValue(AudioSection, "sound_on", DEFAULT_SOUND_ON);
			SoundVolume = Mathf.Clamp((float)config.GetValue(AudioSection, "sound_volume", DEFAULT_SOUND_VOLUME), 0f, 1f);
		}
		Apply();
	}

	public static void Save()
	{
		var config = new ConfigFile();
		config.Load(FilePath);   // keeps sections other code may add later
		config.SetValue(AudioSection, "music_on", MusicOn);
		config.SetValue(AudioSection, "music_volume", MusicVolume);
		config.SetValue(AudioSection, "sound_on", SoundOn);
		config.SetValue(AudioSection, "sound_volume", SoundVolume);
		var err = config.Save(FilePath);
		if (err != Error.Ok)
			GD.Print($"GameSettings.Save: {err}");
	}

	public static void ResetAudio()
	{
		MusicOn = DEFAULT_MUSIC_ON;
		MusicVolume = DEFAULT_MUSIC_VOLUME;
		SoundOn = DEFAULT_SOUND_ON;
		SoundVolume = DEFAULT_SOUND_VOLUME;
		Apply();
	}

	/// <summary>Pushes the audio settings to the buses; call after changing them.</summary>
	public static void Apply()
	{
		SetBus(MUSIC_BUS, MusicOn, MusicVolume);
		SetBus(SFX_BUS, SoundOn, SoundVolume);
	}

	private static void SetBus(string name, bool on, float volume)
	{
		int bus = EnsureBus(name);
		AudioServer.SetBusMute(bus, !on || volume <= 0f);
		AudioServer.SetBusVolumeDb(bus, Mathf.LinearToDb(Mathf.Max(volume, 0.0001f)));
	}

	/// <summary>The bus' index, adding it (sending to Master) if the layout lacks it.</summary>
	private static int EnsureBus(string name)
	{
		int bus = AudioServer.GetBusIndex(name);
		if (bus >= 0)
			return bus;
		AudioServer.AddBus();
		bus = AudioServer.BusCount - 1;
		AudioServer.SetBusName(bus, name);
		AudioServer.SetBusSend(bus, "Master");
		return bus;
	}
}
