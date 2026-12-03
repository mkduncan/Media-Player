using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MediaPlayer
{
	/// <summary>Native theming that WinForms does not expose: the window caption and the list view's
	/// scroll bars and header. Every call is a no-op on Windows builds that lack the attribute.</summary>
	internal static class WindowTheming
	{
		private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
		private const int DwmwaUseImmersiveDarkMode = 20;
		private const int DwmwaCaptionColor = 35;
		private const int DwmwaTextColor = 36;
		private const int LvmGetHeader = 0x101F;

		/// <summary>Matches the caption to the theme: dark mode on Windows 10 1809+, and the exact menu
		/// color on Windows 11.</summary>
		public static void ApplyTitleBar(Form form, ThemeColors theme)
		{
			if (!form.IsHandleCreated || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;

			var dark = theme.IsDark ? 1 : 0;
			var attribute = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18985)
				? DwmwaUseImmersiveDarkMode
				: DwmwaUseImmersiveDarkModeBefore20H1;
			_ = DwmSetWindowAttribute(form.Handle, attribute, ref dark, sizeof(int));

			if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
			{
				var caption = ToColorRef(theme.MenuBackground);
				var text = ToColorRef(theme.Foreground);
				_ = DwmSetWindowAttribute(form.Handle, DwmwaCaptionColor, ref caption, sizeof(int));
				_ = DwmSetWindowAttribute(form.Handle, DwmwaTextColor, ref text, sizeof(int));
			}

			// Repaint the non-client area so a runtime theme switch shows immediately.
			SetWindowPos(form.Handle, IntPtr.Zero, 0, 0, 0, 0,
				SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
		}

		/// <summary>Gives a list view dark or light Explorer scroll bars and
		/// a matching column header.</summary>
		public static void ApplyListView(ListView list, ThemeColors theme)
		{
			if (!list.IsHandleCreated) return;
			_ = SetWindowTheme(list.Handle, theme.IsDark ? "DarkMode_Explorer" : "Explorer", null);
			var header = SendMessage(list.Handle, LvmGetHeader, IntPtr.Zero, IntPtr.Zero);
			if (header != IntPtr.Zero)
			{
				_ = SetWindowTheme(header, theme.IsDark ? "DarkMode_ItemsView" : "ItemsView", null);
			}
		}

		private static int ToColorRef(Color color) => color.R | (color.G << 8) | (color.B << 16);

		private const uint SwpNoSize = 0x0001;
		private const uint SwpNoMove = 0x0002;
		private const uint SwpNoZOrder = 0x0004;
		private const uint SwpNoActivate = 0x0010;
		private const uint SwpFrameChanged = 0x0020;

		[DllImport("dwmapi.dll")]
		private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

		[DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
		private static extern int SetWindowTheme(IntPtr hWnd, string? subAppName, string? subIdList);

		[DllImport("user32.dll")]
		private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

		[DllImport("user32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
	}
}
