using System.Collections.Generic;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	/// <summary>The local folders that are also searched for sidecar subtitles.</summary>
	internal sealed class SubtitleFoldersForm : FolderListForm
	{
		public SubtitleFoldersForm(IEnumerable<string>? existingFolders, ThemeColors theme)
			: base(Texts(), existingFolders, theme)
		{
		}

		private static FolderListTexts Texts() => new(
			Title: UiStrings.Get("SubFolders_Title"),
			Instruction: UiStrings.Get("SubFolders_Instruction"),
			ListAcc: UiStrings.Get("SubFolders_ListAcc"),
			AddFolder: UiStrings.Get("SubFolders_AddFolder"),
			AddAcc: UiStrings.Get("SubFolders_AddAcc"),
			RemoveAcc: UiStrings.Get("SubFolders_RemoveAcc"),
			SaveAcc: UiStrings.Get("SubFolders_SaveAcc"),
			BrowseDesc: UiStrings.Get("SubFolders_BrowseDesc"),
			LocalOnly: UiStrings.Get("SubFolders_LocalOnly"),
			InvalidPath: UiStrings.Get("SubFolders_InvalidPath"),
			Duplicate: UiStrings.Get("SubFolders_Duplicate"),
			Added: UiStrings.Get("SubFolders_Added"),
			Removed: UiStrings.Get("SubFolders_Removed"));
	}
}
