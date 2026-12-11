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
		private const int WmUpdateUiState = 0x0128;
		private const int WmChangeUiState = 0x0127;
		private const int UisSet = 1;
		private const int UisfHideFocus = 0x1;

		/// <summary>Hides WinForms initial dotted focus cues until the user navigates with the keyboard.</summary>
		public static void HideInitialFocusCue(Control control)
		{
			if (!control.IsHandleCreated) return;
			var wParam = (IntPtr)((UisfHideFocus << 16) | UisSet);
			_ = SendMessage(control.Handle, WmUpdateUiState, wParam, IntPtr.Zero);
			_ = SendMessage(control.Handle, WmChangeUiState, wParam, IntPtr.Zero);
		}

		/// <summary>Computes a WCAG 1.4.11 (&gt;= 3.0:1) border color for flat input controls in the active theme.</summary>
		public static Color GetInputBorderColor(ThemeColors theme) =>
			theme.IsHighContrast
				? theme.Border
				: ThemeManager.EnsureContrast(
					ThemeManager.Blend(theme.InputBackground, theme.Foreground, 0.45f),
					theme.InputBackground,
					3.3);

		/// <summary>
		/// Subclasses a flat WinForms <see cref="ComboBox"/> so its outer border is painted with a
		/// theme-matched WCAG-visible border instead of WinForms' hardcoded white flat border.
		/// </summary>
		internal sealed class ThemedComboBoxBorder : NativeWindow, IDisposable
		{
			private const int WmPaint = 0x000F;
			private const int WmNcPaint = 0x0085;
			private readonly ComboBox _comboBox;
			private Color _borderColor;
			private bool _disposed;

			public ThemedComboBoxBorder(ComboBox comboBox, Color borderColor)
			{
				_comboBox = comboBox;
				_borderColor = borderColor;
				_comboBox.HandleCreated += OnHandleCreated;
				_comboBox.HandleDestroyed += OnHandleDestroyed;
				if (_comboBox.IsHandleCreated)
				{
					AssignHandle(_comboBox.Handle);
				}
			}

			public void SetBorderColor(Color color)
			{
				_borderColor = color;
				if (_comboBox.IsHandleCreated)
				{
					_comboBox.Invalidate();
				}
			}

			private void OnHandleCreated(object? sender, EventArgs e)
			{
				if (!_disposed && Handle == IntPtr.Zero && _comboBox.IsHandleCreated)
				{
					AssignHandle(_comboBox.Handle);
				}
			}

			private void OnHandleDestroyed(object? sender, EventArgs e)
			{
				if (Handle != IntPtr.Zero)
				{
					ReleaseHandle();
				}
			}

			protected override void WndProc(ref Message m)
			{
				base.WndProc(ref m);
				if ((m.Msg == WmPaint || m.Msg == WmNcPaint) && _comboBox.Width > 2 && _comboBox.Height > 2)
				{
					using var g = Graphics.FromHwnd(_comboBox.Handle);
					using var pen = new Pen(_borderColor, 1f);
					g.DrawRectangle(pen, 0, 0, _comboBox.Width - 1, _comboBox.Height - 1);
				}
			}

			public void Dispose()
			{
				if (_disposed) return;
				_disposed = true;
				_comboBox.HandleCreated -= OnHandleCreated;
				_comboBox.HandleDestroyed -= OnHandleDestroyed;
				if (Handle != IntPtr.Zero)
				{
					ReleaseHandle();
				}
			}
		}

		/// <summary>Matches the caption to the theme: dark mode on Windows 10 1809+, and the exact menu
		/// color on Windows 11. Resets to system defaults under Windows High Contrast.</summary>
		public static void ApplyTitleBar(Form form, ThemeColors theme)
		{
			if (!form.IsHandleCreated || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763)) return;

			if (theme.IsHighContrast)
			{
				if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
				{
					var defaultColor = unchecked((int)0xFFFFFFFF);
					_ = DwmSetWindowAttribute(form.Handle, DwmwaCaptionColor, ref defaultColor, sizeof(int));
					_ = DwmSetWindowAttribute(form.Handle, DwmwaTextColor, ref defaultColor, sizeof(int));
				}

				SetWindowPos(form.Handle, IntPtr.Zero, 0, 0, 0, 0,
					SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
				return;
			}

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
		/// a matching column header, or native High Contrast chrome when active.</summary>
		public static void ApplyListView(ListView list, ThemeColors theme)
		{
			if (!list.IsHandleCreated) return;
			var listTheme = theme.IsHighContrast ? null : (theme.IsDark ? "DarkMode_Explorer" : "Explorer");
			_ = SetWindowTheme(list.Handle, listTheme, null);
			var header = SendMessage(list.Handle, LvmGetHeader, IntPtr.Zero, IntPtr.Zero);
			if (header != IntPtr.Zero)
			{
				var headerTheme = theme.IsHighContrast ? null : (theme.IsDark ? "DarkMode_ItemsView" : "ItemsView");
				_ = SetWindowTheme(header, headerTheme, null);
			}
		}

		/// <summary>Applies control colors and clears visual-style overrides when High Contrast is active.</summary>
		public static void ApplyTrackBar(TrackBar trackBar, ThemeColors theme)
		{
			trackBar.BackColor = theme.ControlBackground;
			trackBar.ForeColor = theme.Foreground;
			if (trackBar.IsHandleCreated && theme.IsHighContrast)
			{
				_ = SetWindowTheme(trackBar.Handle, null, null);
			}
			trackBar.Invalidate();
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
