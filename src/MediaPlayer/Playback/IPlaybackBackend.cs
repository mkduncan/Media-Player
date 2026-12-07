using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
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
		bool IsActive { get; }
		bool IsSeekable { get; }
		bool HasMedia { get; }
		long Length { get; }
		long CurrentMediaDuration { get; }
		long Time { get; set; }
		float Position { get; set; }
		int Volume { get; set; }
		float Scale { get; set; }
		string? AspectRatio { get; set; }
		int SubtitleTrackId { get; set; }
		int AudioTrackId { get; set; }

		IReadOnlyList<MediaTrackInfo> GetSubtitleTracks();
		IReadOnlyList<MediaTrackInfo> GetAudioTracks();

		bool Play();
		void Pause();
		void Stop();
		int SetRate(float rate);
		bool OpenAndPlay(string filePath, IEnumerable<string> mediaOptions, float rate, int volume);
		void DetachAndDisposeMedia();
		bool TryGetVideoSize(out uint width, out uint height);
		bool TakeSnapshot(string filePath, uint width, uint height);
		Bitmap? CaptureFrameInMemory();

		event EventHandler? EndReached;
		event EventHandler? Playing;
		event EventHandler? Paused;
		event EventHandler? Stopped;
		event EventHandler? EncounteredError;
		event EventHandler? Buffering;
		event EventHandler? LengthChanged;
		event EventHandler<long>? TimeChanged;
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
		private bool _disposed;

		public LibVlcPlaybackBackend(LibVLC libVlc, Func<IntPtr>? getVideoWindowHandle = null)
		{
			_libVlc = libVlc ?? throw new ArgumentNullException(nameof(libVlc));
			_getVideoWindowHandle = getVideoWindowHandle;
			_player = new VlcMediaPlayer(_libVlc);
			_player.EndReached += (_, _) => EndReached?.Invoke(this, EventArgs.Empty);
			_player.Playing += (_, _) => Playing?.Invoke(this, EventArgs.Empty);
			_player.Paused += (_, _) => Paused?.Invoke(this, EventArgs.Empty);
			_player.Stopped += (_, _) => Stopped?.Invoke(this, EventArgs.Empty);
			_player.EncounteredError += (_, _) => EncounteredError?.Invoke(this, EventArgs.Empty);
			_player.Buffering += (_, _) => Buffering?.Invoke(this, EventArgs.Empty);
			_player.LengthChanged += (_, _) => LengthChanged?.Invoke(this, EventArgs.Empty);
			_player.TimeChanged += (_, e) => TimeChanged?.Invoke(this, e.Time);
		}

		public VlcMediaPlayer? NativePlayer => _player;
		public bool IsPlaying => !_disposed && _player.IsPlaying;
		public bool IsActive => !_disposed && _player.State is VLCState.Playing or VLCState.Paused or VLCState.Opening or VLCState.Buffering;
		public bool IsSeekable => !_disposed && _player.IsSeekable;
		public bool HasMedia { get { lock (_mediaLock) { return _currentMedia != null; } } }
		public long Length => _disposed ? 0 : _player.Length;
		public long CurrentMediaDuration { get { lock (_mediaLock) { return _currentMedia?.Duration ?? 0; } } }

		public long Time
		{
			get => _disposed ? 0 : _player.Time;
			set { if (!_disposed) _player.Time = value; }
		}

		public float Position
		{
			get => _disposed ? 0f : _player.Position;
			set { if (!_disposed) _player.Position = value; }
		}

		public int Volume
		{
			get => _disposed ? 0 : _player.Volume;
			set { if (!_disposed) _player.Volume = value; }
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

		public bool Play() => !_disposed && _player.Play();
		public void Pause() { if (!_disposed) _player.Pause(); }
		public void Stop() { if (!_disposed) _player.Stop(); }
		public int SetRate(float rate) => _disposed ? -1 : _player.SetRate(rate);

		public bool OpenAndPlay(string filePath, IEnumerable<string> mediaOptions, float rate, int volume)
		{
			if (_disposed) return false;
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
				_player.SetRate(rate);
				_player.Volume = volume;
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
		public event EventHandler? Paused;
		public event EventHandler? Stopped;
		public event EventHandler? EncounteredError;
		public event EventHandler? Buffering;
		public event EventHandler? LengthChanged;
		public event EventHandler<long>? TimeChanged;

		public void Dispose()
		{
			if (_disposed) return;
			_disposed = true;
			DetachAndDisposeMedia();
			try { _player.Dispose(); } catch { }
		}
	}
}
