using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	/// <summary>
	/// Accessible, themed dialog for searching bookmark names across the entire library and opening
	/// the selected bookmark's file at its saved timestamp.
	/// </summary>
	internal sealed class FindBookmarksForm : SearchListForm
	{
		private readonly PlaylistDatabase _database;
		private readonly Func<VideoBookmark, Task<bool>> _onOpen;
		private List<VideoBookmark> _allBookmarks = new();
		private List<VideoBookmark> _filteredBookmarks = new();

		private sealed class BookmarkSearchEntry(VideoBookmark bookmark, string displayText)
		{
			public VideoBookmark Bookmark { get; } = bookmark;
			public override string ToString() => displayText;
		}

		internal static string FormatBookmarkResultItem(VideoBookmark bookmark) =>
			$"{bookmark.Name} - {VideoFileInfo.FormatTime(Math.Max(0L, bookmark.PositionMs))} - {Path.GetFileName(bookmark.FilePath)}";

		public FindBookmarksForm(
			PlaylistDatabase database,
			ThemeColors theme,
			Func<VideoBookmark, Task<bool>> onOpen)
			: base(theme, new TextKeys(
				Title: "FindBookmarks_Title",
				SearchLabel: "FindBookmarks_SearchLabel",
				SearchPlaceholder: "FindBookmarks_SearchPlaceholder",
				SearchAcc: "FindBookmarks_SearchAcc",
				ListAcc: "FindBookmarks_ListAcc",
				Loading: "FindBookmarks_Loading",
				Open: "FindBookmarks_OpenMnemonic",
				OpenAcc: "FindBookmarks_OpenAcc"))
		{
			_database = database ?? throw new ArgumentNullException(nameof(database));
			_onOpen = onOpen ?? throw new ArgumentNullException(nameof(onOpen));
		}

		protected override async Task LoadAsync()
		{
			_allBookmarks = await _database.GetAllBookmarksAsync();
			ApplyFilter();
		}

		internal override void ApplyFilter()
		{
			var query = SearchText;
			_filteredBookmarks = BookmarkHelper.FilterByName(_allBookmarks, query);
			ShowEntries(
				_filteredBookmarks.Select(b => (object)new BookmarkSearchEntry(b, FormatBookmarkResultItem(b))).ToArray(),
				selectedIndex: 0);
			UpdateStatusText(query);
		}

		private void UpdateStatusText(string? query)
		{
			if (_allBookmarks.Count == 0)
			{
				SetStatusText(UiStrings.Get("FindBookmarks_NoneSaved"));
				return;
			}
			if (string.IsNullOrWhiteSpace(query))
			{
				int fileCount = _allBookmarks
					.Select(b => b.FilePath)
					.Distinct(StringComparer.OrdinalIgnoreCase)
					.Count();
				string bmWord = UiStrings.Get(_allBookmarks.Count == 1 ? "Bookmarks_Singular" : "Bookmarks_Plural");
				string fileWord = UiStrings.Get(fileCount == 1 ? "FindBookmarks_FileSingular" : "FindBookmarks_FilePlural");
				SetStatusText(UiStrings.Format("FindBookmarks_CountAll", _allBookmarks.Count, bmWord, fileCount, fileWord));
				return;
			}
			if (_filteredBookmarks.Count == 0)
			{
				SetStatusText(UiStrings.Get("FindBookmarks_NoMatches"));
				return;
			}
			string totalWord = UiStrings.Get(_allBookmarks.Count == 1 ? "Bookmarks_Singular" : "Bookmarks_Plural");
			SetStatusText(UiStrings.Format("FindBookmarks_CountFiltered", _filteredBookmarks.Count, _allBookmarks.Count, totalWord));
		}

		protected override async Task<bool> OpenAsync(object entry)
		{
			bool opened = await _onOpen(((BookmarkSearchEntry)entry).Bookmark);
			if (opened && !IsDisposed)
			{
				DialogResult = DialogResult.OK;
				Close();
			}
			return opened;
		}
	}
}
