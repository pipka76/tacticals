using System.Collections.Generic;
using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// Background music for the menus and the battle alike: plays every track in <see cref="THEMES_DIR"/>
/// one after another on the Music bus, in a shuffled order that is reshuffled each round (never
/// the same track twice in a row). Added by Main3d on players only, never on the headless server.
/// Volume and on/off come from <see cref="GameSettings"/> through the bus.
/// </summary>
public partial class MusicPlayer : Node
{
	public const string THEMES_DIR = "res://Assets/Sounds/themes";

	private readonly List<AudioStream> _tracks = new();
	private AudioStreamPlayer _player;
	private int _next;

	public override void _Ready()
	{
		ProcessMode = ProcessModeEnum.Always;   // keeps playing if the tree is ever paused

		foreach (var file in ResourceLoader.ListDirectory(THEMES_DIR))
		{
			if (!(file.EndsWith(".mp3") || file.EndsWith(".ogg") || file.EndsWith(".wav")))
				continue;
			if (ResourceLoader.Load<AudioStream>($"{THEMES_DIR}/{file}") is { } stream)
				_tracks.Add(stream);
		}
		if (_tracks.Count == 0)
		{
			GD.Print($"MusicPlayer: no tracks in {THEMES_DIR}");
			return;
		}

		_player = new AudioStreamPlayer { Bus = GameSettings.MUSIC_BUS };
		AddChild(_player);
		_player.Finished += PlayNext;
		Shuffle(null);
		PlayNext();
	}

	private void PlayNext()
	{
		if (_next >= _tracks.Count)
		{
			Shuffle(_tracks[^1]);
			_next = 0;
		}
		_player.Stream = _tracks[_next++];
		_player.Play();
	}

	/// <summary>Shuffles the tracks, keeping <paramref name="last"/> (just played) off the first place.</summary>
	private void Shuffle(AudioStream last)
	{
		for (int i = _tracks.Count - 1; i > 0; i--)
		{
			int j = GD.RandRange(0, i);
			(_tracks[i], _tracks[j]) = (_tracks[j], _tracks[i]);
		}
		if (last != null && _tracks.Count > 1 && _tracks[0] == last)
			(_tracks[0], _tracks[^1]) = (_tracks[^1], _tracks[0]);
	}
}
