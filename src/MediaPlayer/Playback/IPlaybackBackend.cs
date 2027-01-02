using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Threading;
using LibVLCSharp.Shared;
using VlcMediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace MediaPlayer
{
	internal readonly record struct MediaTrackInfo(int Id, string Name);

	/// <summary>
	/// Abstraction over LibVLC playback calls used by <see cref="MainForm"/> so playback state,
	/// seeking, speed, error-skipping, track selection, and callback threading can be unit-tested
	/// deterministically without native LibVLC rendering.
	/// </summary>
	internal interface IPlaybackBackend : IDisposable
	{
		VlcMediaPlayer? NativePlayer { get; }
		bool IsPlaying { get; }
		bool IsPaused { get; }
		bool IsActive { get; }
		bool IsSeekable { get; }
		bool HasMedia { get; }
		long Length { get; }
		long CurrentMediaDuration { get; }
		long Time { get; set; }
		float Position { get; set; }
		int Volume { get; set; }
		/// <summary>The id of a <see cref="SoundDevice"/>. It holds for the next media too. Empty for Windows' default device.</summary>
		string SoundDeviceId { get; set; }
		float Scale { get; set; }
		string? AspectRatio { get; set; }
		string? CropGeometry { get; set; }
		int SubtitleTrackId { get; set; }
		int AudioTrackId { get; set; }
		long SubtitleDelayUs { get; set; }
		long AudioDelayUs { get; set; }
		float Fps { get; }
		int ChapterCount { get; }
		int Chapter { get; set; }

		IReadOnlyList<MediaTrackInfo> GetSubtitleTracks();
		IReadOnlyList<MediaTrackInfo> GetAudioTracks();
		IReadOnlyList<MediaChapterInfo> GetChapters();
		bool NextChapter();
		bool PreviousChapter();
		void ApplyPictureAdjustments(PictureAdjustments adjustments);
		void ApplyEqualizer(EqualizerSettings settings);
		IReadOnlyList<EqualizerPresetInfo> GetEqualizerPresets();

		bool Play();
		void Pause();
		void Stop();
		void NextFrame();
		bool AddSubtitleFile(string filePath, bool select = true);
		int SetRate(float rate);
		bool OpenAndPlay(string filePath, IEnumerable<string> mediaOptions, float rate, int volume);
		void DetachAndDisposeMedia();
		bool TryGetVideoSize(out uint width, out uint height);
		bool TakeSnapshot(string filePath, uint width, uint height);
		/// <summary>The turn that the file asks for, as a phone writes it: the screen shows it, and <see cref="TakeSnapshot"/> leaves it out.</summary>
		RotateFlipType PictureTurn { get; }
		Bitmap? CaptureFrameInMemory();
		/// <summary>Number of video pictures dropped during playback of the active media, read safely from the media held by the backend.</summary>
		int GetLostPictures() => 0;

		/// <summary>VLC plays now for a repair before a seek. When it was too slow for that, <see cref="FinishTimingRepair"/> has to pause it.</summary>
		event EventHandler? TimingRepairPlays { add { } remove { } }
		/// <summary>Pauses VLC again after a late repair. True when it had played, so that it shows another frame than before.</summary>
		bool FinishTimingRepair() => false;

		event EventHandler? EndReached;
		event EventHandler? Playing;
		event EventHandler? Paused;
		event EventHandler? Stopped;
		event EventHandler? EncounteredError;
		event EventHandler? Buffering;
		event EventHandler? LengthChanged;
		event EventHandler<long>? TimeChanged;
		event EventHandler<int>? ChapterChanged;
	}

	internal sealed class LibVlcPlaybackBackend : IPlaybackBackend
	{
		private const uint PwRenderFullContent = 0x00000002u;

		[StructLayout(LayoutKind.Sequential)]
		private struct NativeRect
		{
			public int Left;
			public int Top;
			public int Right;
			public int Bottom;
		}

		[DllImport("user32.dll", SetLastError = false)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool GetClientRect(IntPtr hWnd, out NativeRect lpRect);

		[DllImport("user32.dll", SetLastError = false)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);

		private readonly LibVLC _libVlc;
		private readonly VlcMediaPlayer _player;
		private readonly Func<IntPtr>? _getVideoWindowHandle;
		private Media? _currentMedia;
		private readonly object _mediaLock = new();
		private PictureAdjustments _activePicture = new();
		private VideoDeinterlaceMode? _appliedDeinterlaceMode;
		private bool _deinterlacePinnedOnPlayer;
		private EqualizerSettings _activeEqualizerSettings = new();
		private Equalizer? _activeEqualizer;
		private bool _lastEqualizerApplySucceeded;
		private IReadOnlyList<EqualizerPresetInfo>? _cachedEqualizerPresets;
		private bool _disposed;
		private bool _steppedWhilePaused;
		// Changed only with the other playback commands, and read by VLC's events.
		private volatile bool _isRepairingTiming;
		private readonly object _repairLock = new();
		private bool _isPlayingHeldBack;
		// The volume that was asked for. VLC reports a new one late, so its own value can still be the silence of a repair.
		private int _volume;
		internal static int TimingRepairLimitMs { get; set; } = 500;
		internal static Action? TimingRepairEndsForTests { get; set; }

		internal bool IsPictureAdjustEnabledForTests => !_activePicture.IsDefault;
		internal Equalizer? ActiveEqualizerForTests => _activeEqualizer;
		internal bool LastEqualizerApplySucceededForTests => _lastEqualizerApplySucceeded;
		internal bool IsDeinterlacePinnedOnPlayer => _deinterlacePinnedOnPlayer;

		public LibVlcPlaybackBackend(LibVLC libVlc, Func<IntPtr>? getVideoWindowHandle = null)
		{
			_libVlc = libVlc ?? throw new ArgumentNullException(nameof(libVlc));
			_getVideoWindowHandle = getVideoWindowHandle;
			_player = new VlcMediaPlayer(_libVlc);
			// VLC disables its window on the video view only when it wants neither the mouse nor the keyboard. A disabled
			// window lets both through to the view.
			_player.EnableMouseInput = false;
			_player.EnableKeyInput = false;
			_player.EndReached += (_, _) => EndReached?.Invoke(this, EventArgs.Empty);
			_player.Playing += (_, _) =>
			{
				Logger.Log(Logger.Level.Info, $"VLC plays, repair {_isRepairingTiming}");
				bool isRepair;
				lock (_repairLock)
				{
					isRepair = _isRepairingTiming;
					_isPlayingHeldBack |= isRepair;
				}
				if (isRepair)
				{
					TimingRepairPlays?.Invoke(this, EventArgs.Empty);
					return;
				}
				ApplyActivePictureCore();
				ApplyActiveEqualizerCore();
				Playing?.Invoke(this, EventArgs.Empty);
			};
			_player.Paused += (_, _) =>
			{
				Logger.Log(Logger.Level.Info, $"VLC paused, repair {_isRepairingTiming}");
				if (!_isRepairingTiming) Paused?.Invoke(this, EventArgs.Empty);
			};
			_player.Stopped += (_, _) => Stopped?.Invoke(this, EventArgs.Empty);
			_player.EncounteredError += (_, _) => EncounteredError?.Invoke(this, EventArgs.Empty);
			_player.Buffering += (_, _) => Buffering?.Invoke(this, EventArgs.Empty);
			_player.LengthChanged += (_, _) => LengthChanged?.Invoke(this, EventArgs.Empty);
			_player.TimeChanged += (_, e) => TimeChanged?.Invoke(this, e.Time);
			_player.ChapterChanged += (_, e) => ChapterChanged?.Invoke(this, e.Chapter);
		}

		public VlcMediaPlayer? NativePlayer => _player;
		public bool IsPlaying => !_disposed && !_isRepairingTiming && _player.IsPlaying;
		public bool IsPaused => !_disposed && _player.State == VLCState.Paused;
		public bool IsActive => !_disposed && _player.State is VLCState.Playing or VLCState.Paused or VLCState.Opening or VLCState.Buffering;
		public bool IsSeekable => !_disposed && _player.IsSeekable;
		public bool HasMedia { get { lock (_mediaLock) { return _currentMedia != null; } } }
		public long Length => _disposed ? 0 : _player.Length;
		public long CurrentMediaDuration { get { lock (_mediaLock) { return _currentMedia?.Duration ?? 0; } } }

		public long Time
		{
			get => _disposed ? 0 : _player.Time;
			set
			{
				if (_disposed) return;
				RepairTimingBeforeSeek();
				_player.Time = value;
			}
		}

		public float Position
		{
			get => _disposed ? 0f : _player.Position;
			set
			{
				if (_disposed) return;
				RepairTimingBeforeSeek();
				_player.Position = value;
			}
		}

		public int Volume
		{
			get => _disposed ? 0 : _isRepairingTiming ? _volume : _player.Volume;
			set
			{
				if (_disposed) return;
				_volume = value;
				if (!_isRepairingTiming) SendVolume(value);
			}
		}

		/// <summary>What VLC was last told. VLC reports that late, and never without a sound device.</summary>
		internal int SentVolume { get; private set; }

		private void SendVolume(int volume)
		{
			SentVolume = volume;
			_player.Volume = volume;
		}

		private string _soundDeviceId = string.Empty;

		public string SoundDeviceId
		{
			get => _soundDeviceId;
			set
			{
				if (_disposed) return;
				_soundDeviceId = value;
				if (HasMedia) SendSoundDevice();
			}
		}

		/// <summary>What VLC was last told. VLC itself cannot say it without a sound device.</summary>
		internal string SentSoundDeviceId { get; private set; } = string.Empty;

		private void SendSoundDevice()
		{
			SentSoundDeviceId = _soundDeviceId;
			_player.SetOutputDevice(_soundDeviceId);
			// Windows keeps a volume for each device, and VLC starts with that one.
			SendVolume(_isRepairingTiming ? 0 : _volume);
		}

		public float Scale
		{
			get => _disposed ? 0f : _player.Scale;
			set { if (!_disposed) _player.Scale = value; }
		}

		public string? AspectRatio
		{
			get => _disposed ? null : _player.AspectRatio;
			set { if (!_disposed) _player.AspectRatio = value; }
		}

		public string? CropGeometry
		{
			get => _disposed ? null : _player.CropGeometry;
			set { if (!_disposed) _player.CropGeometry = value; }
		}

		public int SubtitleTrackId
		{
			get => _disposed ? -1 : _player.Spu;
			set { if (!_disposed) _player.SetSpu(value); }
		}

		public int AudioTrackId
		{
			get => _disposed ? -1 : _player.AudioTrack;
			set { if (!_disposed) _player.SetAudioTrack(value); }
		}

		public long SubtitleDelayUs
		{
			get => _disposed ? 0L : _player.SpuDelay;
			set { if (!_disposed) _player.SetSpuDelay(value); }
		}

		public long AudioDelayUs
		{
			get => _disposed ? 0L : _player.AudioDelay;
			set { if (!_disposed) _player.SetAudioDelay(value); }
		}

		/// <summary>
		/// Read from the media this class holds, not with VLC's own get_fps: that call raises and lowers the media's
		/// reference count, a plain int in VLC 3, which VLC's thread also changes at every change of state. A lost count
		/// frees the media while it plays, and the process dies.
		/// </summary>
		public float Fps
		{
			get
			{
				lock (_mediaLock)
				{
					if (_disposed || _currentMedia == null) return 0f;
					foreach (var track in _currentMedia.Tracks)
					{
						var video = track.Data.Video;
						if (track.TrackType == TrackType.Video && video.FrameRateDen > 0) return (float)video.FrameRateNum / video.FrameRateDen;
					}
					return 0f;
				}
			}
		}

		public int GetLostPictures()
		{
			lock (_mediaLock)
			{
				if (_disposed || _currentMedia == null) return 0;
				return _currentMedia.Statistics.LostPictures;
			}
		}

		public int ChapterCount => _disposed ? 0 : Math.Max(0, _player.ChapterCount);

		public int Chapter
		{
			get => _disposed ? -1 : _player.Chapter;
			set { if (!_disposed && value >= 0) _player.Chapter = value; }
		}

		public IReadOnlyList<MediaChapterInfo> GetChapters()
		{
			if (_disposed) return Array.Empty<MediaChapterInfo>();
			var count = _player.ChapterCount;
			if (count <= 0) return Array.Empty<MediaChapterInfo>();
			var descs = _player.FullChapterDescriptions(-1);
			if (descs == null || descs.Length == 0)
			{
				var fallback = new List<MediaChapterInfo>(count);
				for (int i = 0; i < count; i++)
				{
					fallback.Add(new MediaChapterInfo(i, $"Chapter {i + 1}", 0, 0));
				}
				return fallback;
			}
			var list = new List<MediaChapterInfo>(descs.Length);
			for (int i = 0; i < descs.Length; i++)
			{
				var d = descs[i];
				var name = string.IsNullOrWhiteSpace(d.Name) ? $"Chapter {i + 1}" : d.Name.Trim();
				list.Add(new MediaChapterInfo(i, name, Math.Max(0L, d.TimeOffset), Math.Max(0L, d.Duration)));
			}
			return list;
		}

		public bool NextChapter()
		{
			if (_disposed || _player.ChapterCount <= 0) return false;
			_player.NextChapter();
			return true;
		}

		public bool PreviousChapter()
		{
			if (_disposed || _player.ChapterCount <= 0) return false;
			_player.PreviousChapter();
			return true;
		}

		public void ApplyPictureAdjustments(PictureAdjustments adjustments)
		{
			if (_disposed) return;
			_activePicture = (adjustments ?? new PictureAdjustments()).CloneSanitized();
			ApplyActivePictureCore();
			ApplyActiveDeinterlaceCore();
		}

		private void ApplyActiveDeinterlaceCore(bool hasOrOpeningMedia = false)
		{
			if (_disposed) return;
			var mode = _activePicture.DeinterlaceMode;
			if (_appliedDeinterlaceMode == mode && !(mode == VideoDeinterlaceMode.Off && hasOrOpeningMedia && !_deinterlacePinnedOnPlayer))
			{
				return;
			}
			try
			{
				// LibVLC 3.0.x's libvlc_video_set_deinterlace(mp, psz_mode) only supports forced-on
				// filter names or NULL (forced-off); passing "auto" leaves deinterlacing unchanged,
				// and per-media :deinterlace=-1/0 options do not override a player-level pin set by
				// SetDeinterlace. Keep a fresh player unpinned (inheriting --deinterlace=-1 from
				// LibVLC) until Off or an explicit filter mode actually plays; when returning to Auto
				// after pinning, MainForm reinitializes the player engine.
				if (mode == VideoDeinterlaceMode.Auto)
				{
					_appliedDeinterlaceMode = mode;
					return;
				}
				if (mode == VideoDeinterlaceMode.Off && !hasOrOpeningMedia && !HasMedia && !_deinterlacePinnedOnPlayer)
				{
					_appliedDeinterlaceMode = mode;
					return;
				}
				_player.SetDeinterlace(VideoDeinterlaceModes.ToVlcMode(mode));
				_deinterlacePinnedOnPlayer = true;
				_appliedDeinterlaceMode = mode;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Debug, $"Apply deinterlace mode '{mode}': {ex.Message}");
			}
		}

		private void ApplyActivePictureCore()
		{
			if (_disposed) return;
			try
			{
				bool enable = _activePicture.HasColorAdjustments;
				if (enable)
				{
					_player.SetAdjustInt(VideoAdjustOption.Enable, 1);
					_player.SetAdjustFloat(VideoAdjustOption.Brightness, _activePicture.Brightness);
					_player.SetAdjustFloat(VideoAdjustOption.Contrast, _activePicture.Contrast);
					_player.SetAdjustFloat(VideoAdjustOption.Saturation, _activePicture.Saturation);
					_player.SetAdjustFloat(VideoAdjustOption.Gamma, _activePicture.Gamma);
				}
				else
				{
					// Re-enabling always writes all four floats explicitly; do not write 1.0f defaults
					// solely before disabling because they have no visible effect once disabled.
					_player.SetAdjustInt(VideoAdjustOption.Enable, 0);
				}
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Debug, $"Apply picture adjustments: {ex.Message}");
			}
		}

		internal bool TryReadPictureAdjustments(out float brightness, out float contrast, out float saturation, out float gamma)
		{
			brightness = 0f;
			contrast = 0f;
			saturation = 0f;
			gamma = 0f;
			if (_disposed) return false;
			try
			{
				// Note: in LibVLC 3.0.x (lib/video.c get_int), libvlc_video_get_adjust_int(Enable) queries
				// the "sub-source" variable via find_sub_source_by_name instead of "video-filter", so it
				// always returns 0 for the "adjust" video filter even when enabled. The four float options
				// read directly from var_GetFloat on the media player.
				brightness = _player.AdjustFloat(VideoAdjustOption.Brightness);
				contrast = _player.AdjustFloat(VideoAdjustOption.Contrast);
				saturation = _player.AdjustFloat(VideoAdjustOption.Saturation);
				gamma = _player.AdjustFloat(VideoAdjustOption.Gamma);
				return true;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Debug, $"Read picture adjustments: {ex.Message}");
				return false;
			}
		}

		public void ApplyEqualizer(EqualizerSettings settings)
		{
			if (_disposed) return;
			_activeEqualizerSettings = (settings ?? new EqualizerSettings()).CloneSanitized();
			ApplyActiveEqualizerCore();
		}

		private void ApplyActiveEqualizerCore()
		{
			if (_disposed) return;
			try
			{
				if (!_activeEqualizerSettings.Enabled)
				{
					_lastEqualizerApplySucceeded = _player.UnsetEqualizer();
					_activeEqualizer?.Dispose();
					_activeEqualizer = null;
					return;
				}

				var eq = new Equalizer();
				eq.SetPreamp(_activeEqualizerSettings.PreampDb);
				int bandCount = (int)Math.Min(eq.BandCount, _activeEqualizerSettings.BandGainsDb.Length);
				for (uint i = 0; i < bandCount; i++)
				{
					eq.SetAmp(_activeEqualizerSettings.BandGainsDb[i], i);
				}

				_lastEqualizerApplySucceeded = _player.SetEqualizer(eq);
				var old = _activeEqualizer;
				_activeEqualizer = eq;
				old?.Dispose();
			}
			catch (Exception ex)
			{
				_lastEqualizerApplySucceeded = false;
				Logger.Log(Logger.Level.Debug, $"Apply equalizer: {ex.Message}");
			}
		}

		/// <summary>
		/// Inspects the backend's own active <see cref="Equalizer"/> handle last passed to
		/// <see cref="VlcMediaPlayer.SetEqualizer"/> (or returns <c>enabled = false</c> after
		/// <see cref="VlcMediaPlayer.UnsetEqualizer"/>). LibVLC 3.0.x exposes no getter for the
		/// equalizer attached to a media player, so this is not a readback from the player itself.
		/// </summary>
		internal bool TryInspectActiveEqualizerHandle(out bool enabled, out float preampDb, out float[] bandGainsDb)
		{
			enabled = false;
			preampDb = 0f;
			bandGainsDb = new float[EqualizerSettings.BandCount];
			if (_disposed) return false;
			var eq = _activeEqualizer;
			if (eq == null) return true;
			try
			{
				enabled = true;
				preampDb = eq.Preamp;
				int count = (int)Math.Min(eq.BandCount, (uint)bandGainsDb.Length);
				for (uint i = 0; i < count; i++)
				{
					bandGainsDb[i] = eq.Amp(i);
				}
				return true;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Debug, $"Read equalizer state: {ex.Message}");
				return false;
			}
		}

		public IReadOnlyList<EqualizerPresetInfo> GetEqualizerPresets()
		{
			if (_cachedEqualizerPresets != null) return _cachedEqualizerPresets;
			try
			{
				using var probe = new Equalizer();
				uint presetCount = probe.PresetCount;
				uint bandCount = Math.Min((uint)EqualizerSettings.BandCount, probe.BandCount);
				var list = new List<EqualizerPresetInfo>((int)presetCount);
				for (uint i = 0; i < presetCount; i++)
				{
					var name = probe.PresetName(i) ?? $"Preset {i + 1}";
					using var presetEq = new Equalizer(i);
					var bands = new float[EqualizerSettings.BandCount];
					for (uint b = 0; b < bandCount; b++)
					{
						bands[b] = Math.Clamp(presetEq.Amp(b), EqualizerSettings.MinDb, EqualizerSettings.MaxDb);
					}
					list.Add(new EqualizerPresetInfo(
						i,
						name,
						Math.Clamp(presetEq.Preamp, EqualizerSettings.MinDb, EqualizerSettings.MaxDb),
						bands));
				}
				_cachedEqualizerPresets = list;
				return list;
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Debug, $"Enumerate equalizer presets: {ex.Message}");
				return Array.Empty<EqualizerPresetInfo>();
			}
		}

		public IReadOnlyList<MediaTrackInfo> GetSubtitleTracks()
		{
			if (_disposed) return Array.Empty<MediaTrackInfo>();
			var descs = _player.SpuDescription;
			if (descs == null || descs.Length == 0) return Array.Empty<MediaTrackInfo>();
			var list = new List<MediaTrackInfo>(descs.Length);
			foreach (var d in descs)
			{
				list.Add(new MediaTrackInfo(d.Id, string.IsNullOrWhiteSpace(d.Name) ? $"Track {d.Id}" : d.Name));
			}
			return list;
		}

		public IReadOnlyList<MediaTrackInfo> GetAudioTracks()
		{
			if (_disposed) return Array.Empty<MediaTrackInfo>();
			var descs = _player.AudioTrackDescription;
			if (descs == null || descs.Length == 0) return Array.Empty<MediaTrackInfo>();
			var list = new List<MediaTrackInfo>(descs.Length);
			foreach (var d in descs)
			{
				list.Add(new MediaTrackInfo(d.Id, string.IsNullOrWhiteSpace(d.Name) ? $"Track {d.Id}" : d.Name));
			}
			return list;
		}

		public bool Play()
		{
			if (_disposed) return false;
			bool heldBack = GiveUpTimingRepair();
			bool started = _player.Play();
			if (heldBack) Playing?.Invoke(this, EventArgs.Empty);
			return started;
		}

		public void Pause() { if (!_disposed) _player.SetPause(true); }

		public void Stop()
		{
			if (_disposed) return;
			GiveUpTimingRepair();
			_player.Stop();
		}

		public void NextFrame()
		{
			if (_disposed) return;
			_player.NextFrame();
			_steppedWhilePaused = true;
		}

		/// <summary>
		/// A step while paused spoils the times that LibVLC 3 gives to subtitles after the next seeks, so that it shows none
		/// until playback goes on. Playing for a moment, without sound, repairs that. Nobody else gets to see that moment.
		/// </summary>
		private void RepairTimingBeforeSeek()
		{
			if (!_steppedWhilePaused || _isRepairingTiming || _player.Spu < 0 || _player.State != VLCState.Paused) return;
			_isRepairingTiming = true;
			SendVolume(0);
			_player.SetPause(false);
			// A slow drive can hold VLC up. Then the event says when it plays, and FinishTimingRepair pauses it again.
			if (TimingRepairLimitMs > 0 && SpinWait.SpinUntil(() => _player.State == VLCState.Playing, TimingRepairLimitMs)) PauseAfterTimingRepair();
		}

		public bool FinishTimingRepair()
		{
			if (_disposed || !_isRepairingTiming) return false;
			if (_player.State != VLCState.Playing)
			{
				// A frame step has paused it already.
				EndTimingRepair();
				return false;
			}
			PauseAfterTimingRepair();
			return true;
		}

		private void PauseAfterTimingRepair()
		{
			// VLC's decoders have to notice it as well. Ten milliseconds were enough in every try, none were not.
			Thread.Sleep(40);
			_player.SetPause(true);
			SpinWait.SpinUntil(() => _player.State == VLCState.Paused, 500);
			_steppedWhilePaused = false;
			EndTimingRepair();
		}

		/// <returns>Whether the event that VLC plays was held back. VLC does not send it twice.</returns>
		private bool EndTimingRepair()
		{
			SendVolume(_volume);
			TimingRepairEndsForTests?.Invoke();
			lock (_repairLock)
			{
				bool heldBack = _isPlayingHeldBack;
				_isPlayingHeldBack = false;
				_isRepairingTiming = false;
				return heldBack;
			}
		}

		/// <summary>Playing, stopping and closing come first: a repair that still waits for VLC is given up.</summary>
		private bool GiveUpTimingRepair()
		{
			_steppedWhilePaused = false;
			return _isRepairingTiming && EndTimingRepair();
		}

		public bool AddSubtitleFile(string filePath, bool select = true)
		{
			if (_disposed) return false;
			if (!SubtitleFileDiscovery.TryValidateLocalSubtitlePath(filePath, out var normalized)) return false;
			if (!System.IO.File.Exists(normalized)) return false;
			if (!PathValidator.TryCreateFileUri(normalized, out var uri) || uri == null) return false;
			return _player.AddSlave(MediaSlaveType.Subtitle, uri.AbsoluteUri, select);
		}
		public int SetRate(float rate) => _disposed ? -1 : _player.SetRate(rate);

		public bool OpenAndPlay(string filePath, IEnumerable<string> mediaOptions, float rate, int volume)
		{
			if (_disposed) return false;
			GiveUpTimingRepair();
			Media media = PathValidator.TryCreateFileUri(filePath, out var uri) && uri != null
				? new Media(_libVlc, uri)
				: new Media(_libVlc, filePath, FromType.FromPath);
			foreach (var opt in mediaOptions)
			{
				media.AddOption(opt);
			}
			try
			{
				_player.Media = media;
				ApplyActiveDeinterlaceCore(hasOrOpeningMedia: true);
				_player.SetRate(rate);
				_volume = volume;
				if (_soundDeviceId.Length > 0 || SentSoundDeviceId.Length > 0) SendSoundDevice();
				else SendVolume(volume);
				if (!_player.Play())
				{
					try { _player.Media = null; } catch { }
					media.Dispose();
					return false;
				}
				lock (_mediaLock)
				{
					_currentMedia = media;
				}
				return true;
			}
			catch
			{
				try { _player.Media = null; } catch { }
				try { media.Dispose(); } catch { }
				throw;
			}
		}

		public void DetachAndDisposeMedia()
		{
			Media? toDispose;
			lock (_mediaLock)
			{
				toDispose = _currentMedia;
				_currentMedia = null;
			}
			if (!_disposed)
			{
				try { _player.Media = null; } catch { }
			}
			if (toDispose != null)
			{
				try { toDispose.Dispose(); } catch (Exception ex) { Logger.Log(Logger.Level.Warning, $"Failed to dispose media: {ex.Message}"); }
			}
		}

		public bool TryGetVideoSize(out uint width, out uint height)
		{
			width = 0;
			height = 0;
			if (_disposed) return false;
			return _player.Size(0, ref width, ref height);
		}

		public bool TakeSnapshot(string filePath, uint width, uint height) =>
			!_disposed && _player.TakeSnapshot(0u, filePath, width, height);

		/// <summary>Read from the media this class holds, for the reason given at <see cref="Fps"/>.</summary>
		public RotateFlipType PictureTurn
		{
			get
			{
				lock (_mediaLock)
				{
					if (_disposed || _currentMedia == null) return RotateFlipType.RotateNoneFlipNone;
					int playing = _player.VideoTrack;
					VideoOrientation? first = null;
					foreach (var track in _currentMedia.Tracks)
					{
						if (track.TrackType != TrackType.Video) continue;
						if (track.Id == playing) return ToTurn(track.Data.Video.Orientation);
						first ??= track.Data.Video.Orientation;
					}
					return ToTurn(first ?? VideoOrientation.TopLeft);
				}
			}
		}

		/// <summary>The names say where the first row and the first column of the stored picture belong on the screen.</summary>
		internal static RotateFlipType ToTurn(VideoOrientation orientation) => orientation switch
		{
			VideoOrientation.TopRight => RotateFlipType.RotateNoneFlipX,
			VideoOrientation.BottomLeft => RotateFlipType.RotateNoneFlipY,
			VideoOrientation.BottomRight => RotateFlipType.Rotate180FlipNone,
			VideoOrientation.LeftTop => RotateFlipType.Rotate90FlipX,
			VideoOrientation.LeftBottom => RotateFlipType.Rotate270FlipNone,
			VideoOrientation.RightTop => RotateFlipType.Rotate90FlipNone,
			VideoOrientation.RightBottom => RotateFlipType.Rotate270FlipX,
			_ => RotateFlipType.RotateNoneFlipNone
		};

		/// <summary>
		/// Captures the live video surface directly into an in-memory <see cref="Bitmap"/> via Win32
		/// <c>PrintWindow(PW_RENDERFULLCONTENT)</c> so live face analysis never writes temporary PNG files to disk.
		/// </summary>
		public Bitmap? CaptureFrameInMemory()
		{
			if (_disposed || !_player.IsPlaying) return null;
			var hwnd = _getVideoWindowHandle?.Invoke() ?? IntPtr.Zero;
			if (hwnd == IntPtr.Zero) return null;
			if (!GetClientRect(hwnd, out var rect)) return null;

			int width = rect.Right - rect.Left;
			int height = rect.Bottom - rect.Top;
			if (width < 16 || height < 16) return null;

			var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
			try
			{
				using var graphics = Graphics.FromImage(bitmap);
				IntPtr hdc = graphics.GetHdc();
				bool ok;
				try
				{
					ok = PrintWindow(hwnd, hdc, PwRenderFullContent);
				}
				finally
				{
					graphics.ReleaseHdc(hdc);
				}

				if (!ok)
				{
					bitmap.Dispose();
					return null;
				}

				return bitmap;
			}
			catch
			{
				bitmap.Dispose();
				return null;
			}
		}

		public event EventHandler? EndReached;
		public event EventHandler? Playing;
		public event EventHandler? TimingRepairPlays;
		public event EventHandler? Paused;
		public event EventHandler? Stopped;
		public event EventHandler? EncounteredError;
		public event EventHandler? Buffering;
		public event EventHandler? LengthChanged;
		public event EventHandler<long>? TimeChanged;
		public event EventHandler<int>? ChapterChanged;

		public void Dispose()
		{
			if (_disposed) return;
			GiveUpTimingRepair();
			_disposed = true;
			DetachAndDisposeMedia();
			try { _activeEqualizer?.Dispose(); } catch { }
			_activeEqualizer = null;
			try { _player.Dispose(); } catch { }
		}
	}
}
