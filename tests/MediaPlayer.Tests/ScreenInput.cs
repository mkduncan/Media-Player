using System;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace MediaPlayer.Tests
{
	/// <summary>The mouse and the keyboard as Windows gets them from the hardware, and the screen as a person sees it.</summary>
	internal static class ScreenInput
	{
		internal static int DoubleClickMs => SystemInformation.DoubleClickTime;

		internal static void MoveTo(Point screen)
		{
			var all = SystemInformation.VirtualScreen;
			// The absolute coordinates go from 0 to 65535 over the whole desktop.
			int x = (int)Math.Ceiling((screen.X - all.Left) * 65536.0 / all.Width);
			int y = (int)Math.Ceiling((screen.Y - all.Top) * 65536.0 / all.Height);
			SendMouse(new MouseInput { X = x, Y = y, Flags = Move | Absolute | VirtualDesk });
		}

		internal static void LeftButton(bool isDown) => SendMouse(new MouseInput { Flags = isDown ? LeftDown : LeftUp });

		internal static void Click() => SendMouse(new MouseInput { Flags = LeftDown }, new MouseInput { Flags = LeftUp });

		internal static void DoubleClick() =>
			SendMouse(new MouseInput { Flags = LeftDown }, new MouseInput { Flags = LeftUp }, new MouseInput { Flags = LeftDown }, new MouseInput { Flags = LeftUp });

		internal static void RightClick() => SendMouse(new MouseInput { Flags = RightDown }, new MouseInput { Flags = RightUp });

		internal static void Wheel(int delta) => SendMouse(new MouseInput { Data = delta, Flags = WheelFlag });

		internal static void Press(params Keys[] keys)
		{
			var down = keys.Select(key => new Input { Type = 1, Keyboard = new KeyboardInput { Key = (ushort)key, Flags = Extended(key) } });
			var up = keys.Reverse().Select(key => new Input { Type = 1, Keyboard = new KeyboardInput { Key = (ushort)key, Flags = Extended(key) | KeyUp } });
			Send(down.Concat(up).ToArray());
		}

		/// <summary>The handle of the pointer that Windows shows now.</summary>
		internal static IntPtr ShownCursor()
		{
			var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
			if (!GetCursorInfo(ref info)) throw new InvalidOperationException("GetCursorInfo failed.");
			return info.Cursor;
		}

		internal static Color PixelAt(int x, int y) => Column(x, y, 1)[0];

		internal static Color[] Column(int x, int top, int height)
		{
			using var column = new Bitmap(1, height);
			using (var g = Graphics.FromImage(column)) g.CopyFromScreen(x, top, 0, 0, column.Size);
			return Enumerable.Range(0, height).Select(y => column.GetPixel(0, y)).ToArray();
		}

		internal static void BringToFront(Form form)
		{
			// A program in the background may only take the foreground after an input of its own. No program uses this key.
			Press(Keys.F24);
			form.Activate();
			SetForegroundWindow(form.Handle);
		}

		internal static bool IsForeground(Form form) => GetForegroundWindow() == form.Handle;

		/// <summary>False when another window, such as the taskbar, would get the mouse there.</summary>
		internal static bool IsOver(Form form, Point screen) => GetAncestor(WindowFromPoint(screen), 2) == form.Handle;

		/// <summary>The window that gets the mouse there, and those that it lies in.</summary>
		internal static string DescribeWindowAt(Point screen)
		{
			var windows = new StringBuilder();
			for (var window = WindowFromPoint(screen); window != IntPtr.Zero; window = GetParent(window))
			{
				var name = new StringBuilder(128);
				_ = GetClassName(window, name, name.Capacity);
				windows.Append(windows.Length == 0 ? "" : " in ").Append(name);
			}
			return windows.ToString();
		}

		private static uint Extended(Keys key) => key is Keys.Left or Keys.Right or Keys.Up or Keys.Down or Keys.Home or Keys.End or Keys.Apps ? 1u : 0u;

		private static void SendMouse(params MouseInput[] inputs) => Send(inputs.Select(mouse => new Input { Type = 0, Mouse = mouse }).ToArray());

		private static void Send(Input[] inputs)
		{
			if (SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()) != inputs.Length) throw new InvalidOperationException("Windows did not take the input.");
		}

		private const uint Move = 0x0001;
		private const uint LeftDown = 0x0002;
		private const uint LeftUp = 0x0004;
		private const uint RightDown = 0x0008;
		private const uint RightUp = 0x0010;
		private const uint WheelFlag = 0x0800;
		private const uint VirtualDesk = 0x4000;
		private const uint Absolute = 0x8000;
		private const uint KeyUp = 0x0002;

		[StructLayout(LayoutKind.Sequential)]
		private struct MouseInput
		{
			public int X;
			public int Y;
			public int Data;
			public uint Flags;
			public uint Time;
			public IntPtr ExtraInfo;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct KeyboardInput
		{
			public ushort Key;
			public ushort Scan;
			public uint Flags;
			public uint Time;
			public IntPtr ExtraInfo;
		}

		[StructLayout(LayoutKind.Explicit)]
		private struct Input
		{
			[FieldOffset(0)] public uint Type;
			[FieldOffset(8)] public MouseInput Mouse;
			[FieldOffset(8)] public KeyboardInput Keyboard;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct CursorInfo
		{
			public int Size;
			public int Flags;
			public IntPtr Cursor;
			public Point Position;
		}

		[DllImport("user32.dll", SetLastError = true)]
		private static extern uint SendInput(uint count, Input[] inputs, int size);

		[DllImport("user32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool GetCursorInfo(ref CursorInfo info);

		[DllImport("user32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool SetForegroundWindow(IntPtr window);

		[DllImport("user32.dll")]
		private static extern IntPtr GetForegroundWindow();

		[DllImport("user32.dll")]
		private static extern IntPtr WindowFromPoint(Point point);

		[DllImport("user32.dll")]
		private static extern IntPtr GetParent(IntPtr window);

		[DllImport("user32.dll")]
		private static extern IntPtr GetAncestor(IntPtr window, uint which);

		[DllImport("user32.dll", CharSet = CharSet.Unicode)]
		private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
	}
}
