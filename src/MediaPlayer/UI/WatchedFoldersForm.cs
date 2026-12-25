using System.Collections.Generic;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	/// <summary>The local folders whose new files are added to the playlist.</summary>
	internal sealed class WatchedFoldersForm : FolderListForm
	{
		private readonly CheckBox _watchAdded;

		public WatchedFoldersForm(IEnumerable<string>? existingFolders, bool watchAddedFolders, ThemeColors theme)
			: this(existingFolders, theme, new CheckBox
			{
				Text = UiStrings.Get("WatchedFolders_WatchAdded"),
				AccessibleName = UiStrings.Get("WatchedFolders_WatchAddedAcc"),
				AutoSize = true,
				Checked = watchAddedFolders
			})
		{
		}

		private WatchedFoldersForm(IEnumerable<string>? existingFolders, ThemeColors theme, CheckBox watchAdded)
			: base("WatchedFolders_", existingFolders, theme, watchAdded)
		{
			_watchAdded = watchAdded;
		}

		public bool WatchAddedFolders => _watchAdded.Checked;
		internal CheckBox WatchAddedForTests => _watchAdded;

		protected override string? GetRefusal(string folder) =>
			PathValidator.IsDirectorySafeToScan(folder) ? null : UiStrings.Get("WatchedFolders_UnsafeDir");
	}
}
