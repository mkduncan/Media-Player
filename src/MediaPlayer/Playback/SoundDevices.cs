using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace MediaPlayer
{
	/// <param name="Id">Windows' own name for the device, which VLC takes too. Empty for the default device.</param>
	internal readonly record struct SoundDevice(string Id, string Name)
	{
		/// <summary>The device that Windows gives to every program. When the user changes it in Windows, the sound follows.</summary>
		internal static readonly SoundDevice Default = new(string.Empty, string.Empty);

		internal bool IsDefault => Id.Length == 0;

		/// <summary>A device can get a new id, for example at another port. The only one with the same name is taken for it.</summary>
		internal static SoundDevice? Find(IReadOnlyList<SoundDevice> devices, SoundDevice wanted)
		{
			foreach (var device in devices)
			{
				if (string.Equals(device.Id, wanted.Id, StringComparison.OrdinalIgnoreCase)) return device;
			}
			var sameName = devices.Where(device => wanted.Name.Length > 0 && device.Name == wanted.Name).ToList();
			return sameName.Count == 1 ? sameName[0] : null;
		}
	}

	/// <summary>
	/// The sound devices that are there now. Windows is asked and not VLC, because VLC keeps a device in its list after it
	/// was unplugged, and looking must not wait for a VLC that is busy with a file.
	/// </summary>
	internal static class SoundDevices
	{
		private const int Render = 0;
		private const int Active = 1;
		private const int ReadOnly = 0;
		private const ushort VtLpwstr = 31;

		internal static IReadOnlyList<SoundDevice> List()
		{
			var found = new List<SoundDevice>();
			try
			{
				var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
				enumerator.EnumAudioEndpoints(Render, Active, out var devices);
				devices.GetCount(out int count);
				for (int i = 0; i < count; i++)
				{
					devices.Item(i, out var device);
					device.GetId(out var id);
					found.Add(new SoundDevice(id, ReadName(device) ?? id));
				}
			}
			catch (COMException ex)
			{
				// For example while Windows' audio service does not run.
				Logger.Log(Logger.Level.Warning, $"The sound devices could not be listed: {ex.Message}");
			}
			return found;
		}

		private static string? ReadName(IMMDevice device)
		{
			device.OpenPropertyStore(ReadOnly, out var store);
			var key = new PropertyKey { FormatId = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), PropertyId = 14 };
			store.GetValue(ref key, out var value);
			try
			{
				return value.Type == VtLpwstr ? Marshal.PtrToStringUni(value.Pointer) : null;
			}
			finally
			{
				PropVariantClear(ref value);
			}
		}

		[DllImport("ole32.dll")]
		private static extern int PropVariantClear(ref PropVariant value);

		[StructLayout(LayoutKind.Sequential)]
		private struct PropertyKey
		{
			public Guid FormatId;
			public int PropertyId;
		}

		[StructLayout(LayoutKind.Explicit, Size = 24)]
		private struct PropVariant
		{
			[FieldOffset(0)] public ushort Type;
			[FieldOffset(8)] public IntPtr Pointer;
		}

		[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
		private class MMDeviceEnumerator
		{
		}

		[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface IMMDeviceEnumerator
		{
			void EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
		}

		[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface IMMDeviceCollection
		{
			void GetCount(out int count);
			void Item(int index, out IMMDevice device);
		}

		[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface IMMDevice
		{
			void Activate(ref Guid id, int context, IntPtr parameters, out IntPtr result);
			void OpenPropertyStore(int access, out IPropertyStore properties);
			void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
		}

		[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
		private interface IPropertyStore
		{
			void GetCount(out int count);
			void GetAt(int index, out PropertyKey key);
			void GetValue(ref PropertyKey key, out PropVariant value);
		}
	}
}
