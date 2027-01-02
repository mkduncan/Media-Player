using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	// One command for the evening: the video that was played last goes on at its place.
	public sealed partial class MainForm
	{
		/// <summary>Answers the question after the other video instead of the user.</summary>
		internal Func<TaskDialogPage, bool>? ContinueWatchingAnswerForTests;
		internal Task ContinueWatchingForTestsAsync() => ContinueWatchingAsync();

		private async Task ContinueWatchingAsync()
		{
			// The key can be pressed while the program still starts.
			while (!IsReady)
			{
				if (_isClosing) return;
				await Task.Delay(50).ConfigureAwait(true);
			}
			if (_playbackBackend is not { } backend) return;
			if (backend.HasMedia && _activeMediaFilePath != null)
			{
				await SetPlayingAsync(true).ConfigureAwait(true);
				return;
			}

			var found = await FindVideoToContinueAsync().ConfigureAwait(true);
			if (found.FilePath is not { } path)
			{
				SetStatusAndAnnounce(found switch
				{
					{ GoneFilePath: { } gone } => UiStrings.Format("Status_ContinueGone", Path.GetFileName(gone)),
					{ LastSeenFilePath: { } last } => UiStrings.Format("Status_ContinueListSeen", Path.GetFileName(last)),
					_ => UiStrings.Get("Status_ContinueNothing")
				});
				return;
			}
			if (found.GoneFilePath is { } missing && !AskForOtherVideo(missing, path)) return;

			await RunPlaybackActionAsync(async () =>
			{
				int index;
				long positionMs;
				lock (_stateLock)
				{
					if (!TryGetPlaylistIndexLocked(path, out index)) return;
					positionMs = _watchEntries.GetValueOrDefault(path).PositionMs;
				}
				// This command is about the place, so it holds even when videos usually start at their beginning.
				await PlayCurrentInternalAsync(index, allowResume: false, startPositionMs: positionMs > 0 ? positionMs : null, allowFallbackToNext: false).ConfigureAwait(true);
			}).ConfigureAwait(true);
		}

		private async Task<ContinueWatching> FindVideoToContinueAsync()
		{
			List<VideoFileInfo> list;
			Dictionary<string, WatchEntry> entries;
			Func<List<VideoFileInfo>, IEnumerable<VideoFileInfo>>? sort;
			lock (_stateLock)
			{
				list = _playlist.ToList();
				sort = CopyListOrderLocked();
				entries = new Dictionary<string, WatchEntry>(_watchEntries, StringComparer.OrdinalIgnoreCase);
			}
			// A drive that sleeps or is gone can take a while to answer.
			return await Task.Run(async () =>
			{
				var rows = _playlistDatabase == null
					? new List<HiddenPlaylistRow>()
					: (await _playlistDatabase.GetHiddenRowsAsync(list.Select(file => file.FilePath)).ConfigureAwait(false)).Where(row => row.InPlaylist).ToList();
				// The list can be sorted by what was seen, and the saved rows do not hold that.
				foreach (var row in rows) row.File.Watch = entries.GetValueOrDefault(row.File.FilePath);
				var hidden = sort == null
					? rows.ToDictionary(row => row.File.FilePath, row => row.After, StringComparer.OrdinalIgnoreCase)
					: ContinueWatching.PlaceHidden(list, rows.Select(row => row.File), sort);
				return ContinueWatching.Find(list, entries, hidden, File.Exists);
			}).ConfigureAwait(true);
		}

		/// <summary>Sorts videos as the list is sorted now. Null when it is not, and the saved rows are in its order.</summary>
		private Func<List<VideoFileInfo>, IEnumerable<VideoFileInfo>>? CopyListOrderLocked()
		{
			if (_sortStack.Entries.Count == 0) return null;
			var ownOrder = _ownOrder;
			if (IsInOwnOrderLocked) return files => ownOrder.Sort(files).Files;
			var stack = new PlaylistSortStack();
			stack.Load(_sortStack.Entries.ToList());
			bool isExtended = _showExtendedPlaylistColumns;
			return files => stack.Apply(files, isExtended);
		}

		private bool AskForOtherVideo(string gonePath, string otherPath)
		{
			var goOn = new TaskDialogButton(UiStrings.Get("Continue_GoneYes"));
			var page = new TaskDialogPage
			{
				Caption = UiStrings.Get("Continue_Title"),
				Heading = UiStrings.Format("Continue_GoneHeading", Path.GetFileName(gonePath)),
				Text = UiStrings.Format("Continue_GoneText", Path.GetDirectoryName(gonePath), Path.GetFileName(otherPath)),
				Buttons = { goOn, TaskDialogButton.Cancel },
				DefaultButton = goOn,
				AllowCancel = true
			};
			return ContinueWatchingAnswerForTests?.Invoke(page) ?? TaskDialog.ShowDialog(this, page) == goOn;
		}
	}
}
