using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace MediaPlayer
{
	internal enum DriveEjectStep
	{
		/// <summary>Somebody wants to eject the drive. Every handle on it must be closed before the callback returns.</summary>
		Asked = 2,
		/// <summary>The drive stays.</summary>
		Refused = 3,
		Gone = 5
	}

	/// <summary>
	/// Windows refuses to eject a drive while a program holds a file or folder on it open, and watching a folder does.
	/// This asks Windows to say so before it ejects the drive of a folder.
	/// </summary>
	internal sealed class DriveEjectNotice : IDisposable
	{
		private const int DeviceHandleFilter = 1;
		private const uint ShareAll = 7;
		private const uint OpenExisting = 3;
		private const uint BackupSemantics = 0x0200_0000;

		private readonly SafeFileHandle _folder;
		private readonly Callback _callback;
		private readonly Action<DriveEjectStep> _onStep;
		private IntPtr _registration;

		private DriveEjectNotice(SafeFileHandle folder, Action<DriveEjectStep> onStep)
		{
			_folder = folder;
			_onStep = onStep;
			_callback = OnNotification;
		}

		/// <summary>Null when Windows gives no such notice, for example for a drive that is not a device.</summary>
		public static DriveEjectNotice? Create(string folder, Action<DriveEjectStep> onStep)
		{
			var handle = CreateFileW(folder, 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
			if (handle.IsInvalid)
			{
				handle.Dispose();
				return null;
			}
			var notice = new DriveEjectNotice(handle, onStep);
			var filter = new NotifyFilter { Size = Marshal.SizeOf<NotifyFilter>(), FilterType = DeviceHandleFilter, Target = handle.DangerousGetHandle() };
			int result = CM_Register_Notification(ref filter, IntPtr.Zero, notice._callback, out notice._registration);
			if (result == 0) return notice;
			Logger.Log(Logger.Level.Debug, $"No eject notice for '{Path.GetPathRoot(folder)}': {result}");
			handle.Dispose();
			return null;
		}

		private int OnNotification(IntPtr notification, IntPtr context, int action, IntPtr data, int dataSize)
		{
			if (Enum.IsDefined((DriveEjectStep)action))
			{
				if (action == (int)DriveEjectStep.Asked) _folder.Dispose();
				_onStep((DriveEjectStep)action);
			}
			return 0;
		}

		public void Dispose()
		{
			_folder.Dispose();
			// Windows waits here for a running callback, and this can be called from one.
			Task.Run(() =>
			{
				CM_Unregister_Notification(_registration);
				GC.KeepAlive(_callback);
			});
		}

		private delegate int Callback(IntPtr notification, IntPtr context, int action, IntPtr data, int dataSize);

		/// <summary>CM_NOTIFY_FILTER: a union of a GUID, a handle and 200 characters follows the four numbers.</summary>
		[StructLayout(LayoutKind.Sequential, Size = 416)]
		private struct NotifyFilter
		{
			public int Size;
			public int Flags;
			public int FilterType;
			public int Reserved;
			public IntPtr Target;
		}

		[DllImport("cfgmgr32.dll", ExactSpelling = true)]
		private static extern int CM_Register_Notification(ref NotifyFilter filter, IntPtr context, Callback callback, out IntPtr registration);

		[DllImport("cfgmgr32.dll", ExactSpelling = true)]
		private static extern int CM_Unregister_Notification(IntPtr registration);

		[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
		private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
	}
}
