using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MediaPlayer
{
	internal sealed class PlaylistListView : ListView
	{
		private const int WM_PAINT = 0x000F;
		private const int WM_NOTIFY = 0x004E;
		private const int WM_CONTEXTMENU = 0x007B;
		private const int NM_RCLICK = -5;
		private const int LVM_GETHEADER = 0x101F;
		private const int HDM_HITTEST = 0x1206;

		private ThemeColors? _theme;
		private bool _paintedEmptyText;

		/// <summary>Raised with the column index under the cursor (columns are kept in display order) and the
		/// cursor position in client coordinates.</summary>
		public event Action<int, Point>? ColumnHeaderRightClicked;

		/// <summary>Hint drawn in the middle of the list while it has no items.</summary>
		[System.ComponentModel.DefaultValue("")]
		public string EmptyText { get; set; } = string.Empty;

		public PlaylistListView()
		{
			DoubleBuffered = true;
		}

		/// <summary>Applies theme colors plus native dark/light scroll bars and header.</summary>
		public void ApplyTheme(ThemeColors theme)
		{
			_theme = theme;
			BackColor = theme.ListBackground;
			ForeColor = theme.Foreground;
			WindowTheming.ApplyListView(this, theme);
			Invalidate();
		}

		protected override void OnHandleCreated(EventArgs e)
		{
			base.OnHandleCreated(e);
			if (_theme is { } theme)
			{
				WindowTheming.ApplyListView(this, theme);
			}
		}

		protected override void OnResize(EventArgs e)
		{
			base.OnResize(e);
			if (Items.Count == 0) Invalidate();
		}

		protected override void WndProc(ref Message m)
		{
			if (m.Msg == WM_PAINT)
			{
				base.WndProc(ref m);
				PaintEmptyText();
				return;
			}

			if (m.Msg == WM_NOTIFY && m.LParam != IntPtr.Zero && TryHandleHeaderNotify(ref m))
			{
				return;
			}

			if (m.Msg == WM_CONTEXTMENU && View == View.Details)
			{
				var hit = HitTest(PointToClient(Cursor.Position));
				if (hit.Location == ListViewHitTestLocations.None && hit.Item == null)
				{
					return;
				}
			}

			base.WndProc(ref m);
		}

		private void PaintEmptyText()
		{
			if (Items.Count > 0 || EmptyText.Length == 0)
			{
				// Rows added after the hint was drawn only invalidate themselves; clear the rest once.
				if (_paintedEmptyText)
				{
					_paintedEmptyText = false;
					Invalidate();
				}
				return;
			}

			using var g = CreateGraphics();
			var bounds = Rectangle.Inflate(ClientRectangle, -LogicalToDeviceUnits(16), 0);
			var hintColor = ThemeManager.EnsureContrast(ThemeManager.Blend(ForeColor, BackColor, 0.35f), BackColor, 4.5);
			TextRenderer.DrawText(g, EmptyText, Font, bounds, hintColor,
				TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.WordBreak);
			_paintedEmptyText = true;
		}

		/// <summary>Shows the native sort arrow on <paramref name="column"/> (or on no column when it is -1).</summary>
		public void SetSortIndicator(int column, SortOrder order)
		{
			if (!IsHandleCreated) return;
			var header = SendMessage(Handle, LVM_GETHEADER, IntPtr.Zero, IntPtr.Zero);
			if (header == IntPtr.Zero) return;
			for (int i = 0; i < Columns.Count; i++)
			{
				var item = new HDITEM { mask = HDI_FORMAT };
				if (SendMessage(header, HDM_GETITEMW, (IntPtr)i, ref item) == IntPtr.Zero) continue;
				item.fmt &= ~(HDF_SORTUP | HDF_SORTDOWN);
				if (i == column && order != SortOrder.None)
				{
					item.fmt |= order == SortOrder.Ascending ? HDF_SORTUP : HDF_SORTDOWN;
				}
				_ = SendMessage(header, HDM_SETITEMW, (IntPtr)i, ref item);
			}
		}

		private bool TryHandleHeaderNotify(ref Message m)
		{
			var header = SendMessage(Handle, LVM_GETHEADER, IntPtr.Zero, IntPtr.Zero);
			var nmhdr = Marshal.PtrToStructure<NMHDR>(m.LParam);
			if (header == IntPtr.Zero || nmhdr.hwndFrom != header) return false;

			switch (nmhdr.code)
			{
				case NM_CUSTOMDRAW when _theme is { } theme:
					// Themed headers ignore the list's ForeColor; set the text color per item instead.
					var draw = Marshal.PtrToStructure<NMCUSTOMDRAW>(m.LParam);
					if (draw.dwDrawStage == CDDS_PREPAINT)
					{
						m.Result = (IntPtr)CDRF_NOTIFYITEMDRAW;
						return true;
					}
					if (draw.dwDrawStage == CDDS_ITEMPREPAINT)
					{
						_ = SetTextColor(draw.hdc, ColorTranslator.ToWin32(ThemeManager.Blend(theme.Foreground, theme.ListBackground, 0.15f)));
						m.Result = (IntPtr)CDRF_DODEFAULT;
						return true;
					}
					return false;
				case NM_RCLICK:
					return RaiseHeaderRightClick(header);
				default:
					return false;
			}
		}

		private bool RaiseHeaderRightClick(IntPtr header)
		{
			var screen = Cursor.Position;
			var info = new HDHITTESTINFO { pt = screen };
			ScreenToClient(header, ref info.pt);
			var column = SendMessage(header, HDM_HITTEST, IntPtr.Zero, ref info).ToInt32();
			if (column < 0) return false;

			ColumnHeaderRightClicked?.Invoke(column, PointToClient(screen));
			return true;
		}

		private const int NM_CUSTOMDRAW = -12;
		private const int CDDS_PREPAINT = 0x00000001;
		private const int CDDS_ITEMPREPAINT = 0x00010001;
		private const int CDRF_DODEFAULT = 0x00000000;
		private const int CDRF_NOTIFYITEMDRAW = 0x00000020;

		[StructLayout(LayoutKind.Sequential)]
		private struct NMHDR
		{
			public IntPtr hwndFrom;
			public IntPtr idFrom;
			public int code;
		}

		[StructLayout(LayoutKind.Sequential)]
		private struct NMCUSTOMDRAW
		{
			public NMHDR hdr;
			public int dwDrawStage;
			public IntPtr hdc;
			public Rectangle rc;
			public IntPtr dwItemSpec;
			public uint uItemState;
			public IntPtr lItemlParam;
		}

		[DllImport("gdi32.dll")]
		private static extern int SetTextColor(IntPtr hdc, int color);

		private const int HDM_GETITEMW = 0x120B;
		private const int HDM_SETITEMW = 0x120C;
		private const uint HDI_FORMAT = 0x0004;
		private const int HDF_SORTDOWN = 0x0200;
		private const int HDF_SORTUP = 0x0400;

		[StructLayout(LayoutKind.Sequential)]
		private struct HDITEM
		{
			public uint mask;
			public int cxy;
			public IntPtr pszText;
			public IntPtr hbm;
			public int cchTextMax;
			public int fmt;
			public IntPtr lParam;
			public int iImage;
			public int iOrder;
			public uint type;
			public IntPtr pvFilter;
			public uint state;
		}

		[DllImport("user32.dll", EntryPoint = "SendMessageW")]
		private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref HDITEM lParam);

		[StructLayout(LayoutKind.Sequential)]
		private struct HDHITTESTINFO
		{
			public Point pt;
			public uint flags;
			public int iItem;
		}

		[DllImport("user32.dll")]
		private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

		[DllImport("user32.dll")]
		private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, ref HDHITTESTINFO lParam);

		[DllImport("user32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool ScreenToClient(IntPtr hWnd, ref Point point);
	}
}
