using System.Drawing;

namespace MediaPlayer
{
	/// <summary>The application icon (embedded multi-resolution .ico), shared by every window.</summary>
	internal static class AppIcon
	{
		private static Icon? _icon;

		public static Icon? Get()
		{
			if (_icon != null) return _icon;
			using var stream = typeof(AppIcon).Assembly.GetManifestResourceStream("MediaPlayer.AppIcon.ico");
			return stream == null ? null : _icon = new Icon(stream);
		}
	}
}
