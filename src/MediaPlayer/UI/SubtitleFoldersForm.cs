using System.Collections.Generic;

namespace MediaPlayer
{
	/// <summary>The local folders that are also searched for sidecar subtitles.</summary>
	internal sealed class SubtitleFoldersForm : FolderListForm
	{
		public SubtitleFoldersForm(IEnumerable<string>? existingFolders, ThemeColors theme)
			: base("SubFolders_", existingFolders, theme)
		{
		}
	}
}
