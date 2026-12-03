using System.Collections.Generic;
using System.Windows.Forms;

namespace MediaPlayer
{
	public sealed partial class MainForm
	{
		private const int MenuIconLogicalSize = 16;

		/// <summary>Menu commands that carry an icon. Each item owns a rendered copy, which is replaced
		/// when the theme or DPI changes.</summary>
		private readonly Dictionary<ToolStripItem, IconType> _menuIcons = new();

		private T WithIcon<T>(T item, IconType icon) where T : ToolStripItem
		{
			_menuIcons[item] = icon;
			return item;
		}

		private void ApplyMenuIcons()
		{
			var size = LogicalToDeviceUnits(MenuIconLogicalSize);
			foreach (var (item, icon) in _menuIcons)
			{
				var previous = item.Image;
				item.Image = IconRenderer.CloneForMenu(icon, size, _themeColors.Foreground);
				previous?.Dispose();
			}
		}
	}
}
