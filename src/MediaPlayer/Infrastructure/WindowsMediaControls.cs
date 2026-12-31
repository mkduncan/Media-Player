using System;
using System.Runtime.InteropServices;

namespace MediaPlayer
{
	/// <summary>The buttons of Windows' media controls that the program answers, with the numbers of Windows.</summary>
	internal enum MediaControlButton
	{
		Play = 0,
		Pause = 1,
		Stop = 2,
		Next = 6,
		Previous = 7
	}

	/// <summary>What Windows shows as the state of the video, with the numbers of Windows.</summary>
	internal enum MediaControlState
	{
		Closed = 0,
		Stopped = 2,
		Playing = 3,
		Paused = 4
	}

	/// <summary>
	/// The window's entry in Windows' own media controls (SystemMediaTransportControls), which also brings the media keys
	/// while another program is in front. The interfaces are written out here, because the ready-made ones come only with a
	/// library for the whole Windows Runtime. Used on the UI thread; <c>pressed</c> comes on a thread of Windows.
	/// </summary>
	internal sealed class WindowsMediaControls : IDisposable
	{
		private const string ControlsClass = "Windows.Media.SystemMediaTransportControls";
		private const string TimelineClass = "Windows.Media.SystemMediaTransportControlsTimelineProperties";
		private const int VideoType = 2;

		private static string s_controlsClass = ControlsClass;

		private readonly IControls _controls;
		private readonly ButtonHandler _handler;
		private readonly long _handlerToken;
		private bool _hasFailed;

		internal bool HasFailed => _hasFailed;

		private WindowsMediaControls(IControls controls, Action<MediaControlButton> pressed)
		{
			_controls = controls;
			_handler = new ButtonHandler(pressed);
			_controls.AddButtonPressed(_handler, out _handlerToken);
			_controls.SetIsPlayEnabled(1);
			_controls.SetIsPauseEnabled(1);
			_controls.SetIsStopEnabled(1);
			_controls.SetIsNextEnabled(1);
			_controls.SetIsPreviousEnabled(1);
			_controls.SetIsEnabled(1);
		}

		/// <summary>Null where Windows has no such controls, for example without its media features.</summary>
		internal static WindowsMediaControls? TryCreate(IntPtr window, Action<MediaControlButton> pressed, string? controlsClass = null)
		{
			try
			{
				var interop = GetFactory(controlsClass ?? s_controlsClass);
				Marshal.ThrowExceptionForHR(interop.GetForWindow(window, typeof(IControls).GUID, out var controls));
				return new WindowsMediaControls(controls, pressed);
			}
			catch (Exception ex) when (IsFailureOfWindows(ex))
			{
				Logger.Log(Logger.Level.Info, $"Windows' media controls are not there: {ex.Message}");
				return null;
			}
		}

		internal static IDisposable UseMissingClassForTests()
		{
			s_controlsClass = "Windows.Media.NotOnThisComputer";
			return new TestScope();
		}

		private sealed class TestScope : IDisposable
		{
			public void Dispose() => s_controlsClass = ControlsClass;
		}

		internal void ShowVideo(string title) => Try(() =>
		{
			_controls.GetDisplayUpdater(out var display);
			display.SetType(VideoType);
			display.GetVideoProperties(out var video);
			WithString(title, video.SetTitle);
			display.Update();
		});

		internal void ShowState(MediaControlState state) => Try(() => _controls.SetPlaybackStatus((int)state));

		internal void ShowTimeline(long positionMs, long lengthMs, double rate) => Try(() =>
		{
			object? timeline = null;
			WithString(TimelineClass, name => Marshal.ThrowExceptionForHR(RoActivateInstance(name, out timeline)));
			var times = (ITimelineProperties)timeline!;
			long end = Math.Max(0, lengthMs) * TimeSpan.TicksPerMillisecond;
			times.SetStartTime(0);
			times.SetMinSeekTime(0);
			times.SetEndTime(end);
			times.SetMaxSeekTime(end);
			times.SetPosition(Math.Clamp(positionMs * TimeSpan.TicksPerMillisecond, 0, end));
			var controls = (IControls2)_controls;
			controls.SetPlaybackRate(rate);
			controls.UpdateTimelineProperties(times);
		});

		public void Dispose()
		{
			Try(() =>
			{
				_controls.RemoveButtonPressed(_handlerToken);
				_controls.SetPlaybackStatus((int)MediaControlState.Closed);
				_controls.GetDisplayUpdater(out var display);
				display.ClearAll();
				display.Update();
				_controls.SetIsEnabled(0);
			});
			_hasFailed = true;
		}

		/// <summary>The service of Windows can end at any time. The program goes on without it.</summary>
		private void Try(Action action)
		{
			if (_hasFailed) return;
			try
			{
				action();
			}
			catch (Exception ex) when (IsFailureOfWindows(ex))
			{
				_hasFailed = true;
				Logger.Log(Logger.Level.Warning, $"Windows' media controls failed: {ex.Message}");
			}
		}

		private static bool IsFailureOfWindows(Exception ex) =>
			ex is COMException or InvalidCastException or DllNotFoundException or EntryPointNotFoundException or TypeLoadException
				or NotImplementedException or UnauthorizedAccessException or ArgumentException;

		private static IInterop GetFactory(string className)
		{
			IInterop? factory = null;
			WithString(className, name => Marshal.ThrowExceptionForHR(RoGetActivationFactory(name, typeof(IInterop).GUID, out factory)));
			return factory!;
		}

		private static void WithString(string text, Action<IntPtr> use)
		{
			Marshal.ThrowExceptionForHR(WindowsCreateString(text, text.Length, out var handle));
			try
			{
				use(handle);
			}
			finally
			{
				_ = WindowsDeleteString(handle);
			}
		}

		private sealed class ButtonHandler(Action<MediaControlButton> pressed) : IButtonPressedHandler
		{
			public void Invoke(IntPtr sender, IButtonPressedArgs args)
			{
				args.GetButton(out int button);
				if (Enum.IsDefined((MediaControlButton)button)) pressed((MediaControlButton)button);
			}
		}

		// Every interface of the Windows Runtime begins with the three methods of IInspectable. The order of the methods is
		// the one of Windows.Media.winmd.
		[ComImport, Guid("DDB0472D-C911-4A1F-86D9-DC3D71A95F5A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface IInterop
		{
			void GetIids();
			void GetRuntimeClassName();
			void GetTrustLevel();
			[PreserveSig] int GetForWindow(IntPtr window, in Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out IControls controls);
		}

		[ComImport, Guid("99FA3FF4-1742-42A6-902E-087D41F965EC"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface IControls
		{
			void GetIids();
			void GetRuntimeClassName();
			void GetTrustLevel();
			void GetPlaybackStatus();
			void SetPlaybackStatus(int status);
			void GetDisplayUpdater([MarshalAs(UnmanagedType.Interface)] out IDisplayUpdater updater);
			void GetSoundLevel();
			void GetIsEnabled();
			void SetIsEnabled(byte value);
			void GetIsPlayEnabled();
			void SetIsPlayEnabled(byte value);
			void GetIsStopEnabled();
			void SetIsStopEnabled(byte value);
			void GetIsPauseEnabled();
			void SetIsPauseEnabled(byte value);
			void GetIsRecordEnabled();
			void SetIsRecordEnabled(byte value);
			void GetIsFastForwardEnabled();
			void SetIsFastForwardEnabled(byte value);
			void GetIsRewindEnabled();
			void SetIsRewindEnabled(byte value);
			void GetIsPreviousEnabled();
			void SetIsPreviousEnabled(byte value);
			void GetIsNextEnabled();
			void SetIsNextEnabled(byte value);
			void GetIsChannelUpEnabled();
			void SetIsChannelUpEnabled(byte value);
			void GetIsChannelDownEnabled();
			void SetIsChannelDownEnabled(byte value);
			void AddButtonPressed([MarshalAs(UnmanagedType.Interface)] IButtonPressedHandler handler, out long token);
			void RemoveButtonPressed(long token);
		}

		[ComImport, Guid("EA98D2F6-7F3C-4AF2-A586-72889808EFB1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface IControls2
		{
			void GetIids();
			void GetRuntimeClassName();
			void GetTrustLevel();
			void GetAutoRepeatMode();
			void SetAutoRepeatMode(int value);
			void GetShuffleEnabled();
			void SetShuffleEnabled(byte value);
			void GetPlaybackRate();
			void SetPlaybackRate(double value);
			void UpdateTimelineProperties([MarshalAs(UnmanagedType.Interface)] ITimelineProperties times);
		}

		[ComImport, Guid("8ABBC53E-FA55-4ECF-AD8E-C984E5DD1550"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface IDisplayUpdater
		{
			void GetIids();
			void GetRuntimeClassName();
			void GetTrustLevel();
			void GetMediaType();
			void SetType(int value);
			void GetAppMediaId();
			void SetAppMediaId(IntPtr value);
			void GetThumbnail();
			void SetThumbnail(IntPtr value);
			void GetMusicProperties();
			void GetVideoProperties([MarshalAs(UnmanagedType.Interface)] out IVideoProperties properties);
			void GetImageProperties();
			void CopyFromFileAsync();
			void ClearAll();
			void Update();
		}

		[ComImport, Guid("5609FDB1-5D2D-4872-8170-45DEE5BC2F5C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface IVideoProperties
		{
			void GetIids();
			void GetRuntimeClassName();
			void GetTrustLevel();
			void GetTitle();
			void SetTitle(IntPtr value);
		}

		// A TimeSpan of the Windows Runtime is a number of 100 ns steps, as in .NET.
		[ComImport, Guid("5125316A-C3A2-475B-8507-93534DC88F15"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface ITimelineProperties
		{
			void GetIids();
			void GetRuntimeClassName();
			void GetTrustLevel();
			void GetStartTime();
			void SetStartTime(long value);
			void GetEndTime();
			void SetEndTime(long value);
			void GetMinSeekTime();
			void SetMinSeekTime(long value);
			void GetMaxSeekTime();
			void SetMaxSeekTime(long value);
			void GetPosition();
			void SetPosition(long value);
		}

		[ComImport, Guid("B7F47116-A56F-4DC8-9E11-92031F4A87C2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface IButtonPressedArgs
		{
			void GetIids();
			void GetRuntimeClassName();
			void GetTrustLevel();
			void GetButton(out int button);
		}

		// The id of TypedEventHandler<SystemMediaTransportControls, SystemMediaTransportControlsButtonPressedEventArgs>.
		[ComImport, Guid("0557E996-7B23-5BAE-AA81-EA0D671143A4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface IButtonPressedHandler
		{
			void Invoke(IntPtr sender, [MarshalAs(UnmanagedType.Interface)] IButtonPressedArgs args);
		}

		[DllImport("combase.dll", ExactSpelling = true)]
		private static extern int RoGetActivationFactory(IntPtr className, in Guid interfaceId, [MarshalAs(UnmanagedType.Interface)] out IInterop factory);

		[DllImport("combase.dll", ExactSpelling = true)]
		private static extern int RoActivateInstance(IntPtr className, [MarshalAs(UnmanagedType.IUnknown)] out object instance);

		[DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
		private static extern int WindowsCreateString(string text, int length, out IntPtr handle);

		[DllImport("combase.dll", ExactSpelling = true)]
		private static extern int WindowsDeleteString(IntPtr handle);
	}
}
