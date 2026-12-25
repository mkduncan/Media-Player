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
			: base(Texts(), existingFolders, theme, watchAdded)
		{
			_watchAdded = watchAdded;
		}

		public bool WatchAddedFolders => _watchAdded.Checked;
		internal CheckBox WatchAddedForTests => _watchAdded;

		protected override string? GetRefusal(string folder) =>
			PathValidator.IsDirectorySafeToScan(folder) ? null : UiStrings.Get("WatchedFolders_UnsafeDir");

		private static FolderListTexts Texts() => new(
			Title: UiStrings.Get("WatchedFolders_Title"),
			Instruction: UiStrings.Get("WatchedFolders_Instruction"),
			ListAcc: UiStrings.Get("WatchedFolders_ListAcc"),
			AddFolder: UiStrings.Get("WatchedFolders_AddFolder"),
			AddAcc: UiStrings.Get("WatchedFolders_AddAcc"),
			RemoveAcc: UiStrings.Get("WatchedFolders_RemoveAcc"),
			SaveAcc: UiStrings.Get("WatchedFolders_SaveAcc"),
			BrowseDesc: UiStrings.Get("WatchedFolders_BrowseDesc"),
			LocalOnly: UiStrings.Get("WatchedFolders_LocalOnly"),
			InvalidPath: UiStrings.Get("WatchedFolders_InvalidPath"),
			Duplicate: UiStrings.Get("WatchedFolders_Duplicate"),
			Added: UiStrings.Get("WatchedFolders_Added"),
			Removed: UiStrings.Get("WatchedFolders_Removed"));
	}
}
