using System.Collections.Generic;
using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// Background music on the Music bus: plays a folder's tracks one after another in a shuffled
/// order that is reshuffled each round (never the same track twice in a row). The menus play
/// <see cref="MENU_DIR"/>; a level plays its own <see cref="IGameMap.MusicDir"/> (Main3d switches
/// with <see cref="Play"/>, fading the old track out). Added by Main3d on players only, never on the
/// headless server. Volume and on/off come from <see cref="GameSettings"/> through the bus.
/// </summary>
public partial class MusicPlayer : Node
{
	/// <summary>The menu music: the files in this folder only, not its subfolders (ingame/...).</summary>
	public const string MENU_DIR = "res://Assets/Sounds/themes";

	private const float FADE_SECONDS = 1.5f;
	private const float SILENT_DB = -40f;

	private readonly List<AudioStream> _tracks = new();
	private AudioStreamPlayer _player;
	private Tween _fade;
	private string _dir;
	private int _next;

	public override void _Ready()
	{
		ProcessMode = ProcessModeEnum.Always;   // keeps playing if the tree is ever paused

		_player = new AudioStreamPlayer { Bus = GameSettings.MUSIC_BUS };
		AddChild(_player);
		_player.Finished += PlayNext;
		Play(MENU_DIR);
	}

	/// <summary>
	/// Switches to the tracks in <paramref name="dir"/> (its own files only, not subfolders),
	/// fading out what plays now. Already playing that folder: nothing changes.
	/// </summary>
	public void Play(string dir)
	{
		if (dir == _dir)
			return;
		_dir = dir;

		_fade?.Kill();
		if (_player.Playing)
		{
			_fade = CreateTween();
			_fade.TweenProperty(_player, "volume_db", SILENT_DB, FADE_SECONDS);
			_fade.TweenCallback(Callable.From(StartPlaylist));
		}
		else
			StartPlaylist();
	}

	private void StartPlaylist()
	{
		_player.Stop();
		_player.VolumeDb = 0f;
		LoadTracks(_dir);
		if (_tracks.Count == 0)
		{
			GD.Print($"MusicPlayer: no tracks in {_dir}");
			return;
		}
		Shuffle(null);
		_next = 0;
		PlayNext();
	}

	private void LoadTracks(string dir)
	{
		_tracks.Clear();
		foreach (var file in ResourceLoader.ListDirectory(dir))
		{
			if (!(file.EndsWith(".mp3") || file.EndsWith(".ogg") || file.EndsWith(".wav")))
				continue;
			if (ResourceLoader.Load<AudioStream>($"{dir}/{file}") is { } stream)
				_tracks.Add(stream);
		}
	}

	private void PlayNext()
	{
		if (_tracks.Count == 0)
			return;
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
