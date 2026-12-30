using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.Automation;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	/// <summary>
	/// Lists the lines of a subtitle track with their times. A line that is opened is jumped to, and the list stays there.
	/// </summary>
	internal sealed class FindSubtitlesForm : SearchListForm
	{
		internal readonly record struct Choice(IReadOnlyList<SubtitleSource> Sources, int Selected);

		// The list box takes a moment for each key when there are more lines than this.
		private const int ManyLines = 20_000;
		private const int ManyLinesDelayMs = 250;

		private readonly Func<CancellationToken, Task<Choice>> _findSources;
		private readonly Func<SubtitleSource, CancellationToken, Task<SubtitleReading>> _read;
		private readonly Func<long> _getTimeMs;
		private readonly Action<long> _jumpTo;
		private readonly System.Windows.Forms.Timer _filterTimer = new() { Interval = ManyLinesDelayMs };
		private readonly Label _trackLabel;
		private readonly ComboBox _trackComboBox;
		private readonly WindowTheming.ThemedComboBoxBorder _trackBorder;
		private CancellationTokenSource _readingCts = new();
		private IReadOnlyList<SubtitleSource> _sources = Array.Empty<SubtitleSource>();
		private IReadOnlyList<SubtitleLine> _lines = Array.Empty<SubtitleLine>();
		private SubtitleProblem _problem;
		private bool _isCut;
		private bool _isReading = true;
		private bool _isFillingTracks;
		private int _shownCount;
		private int _delayMs;

		private sealed class LineEntry(SubtitleLine line, string displayText)
		{
			public SubtitleLine Line { get; } = line;
			public override string ToString() => displayText;
		}

		/// <param name="findSources">Finds the tracks and which of them is chosen.</param>
		/// <param name="getTimeMs">Tells the present place in the video.</param>
		/// <param name="jumpTo">Gets the time to jump to, with the delay in it.</param>
		public FindSubtitlesForm(
			Func<CancellationToken, Task<Choice>> findSources,
			Func<SubtitleSource, CancellationToken, Task<SubtitleReading>> read,
			Func<long> getTimeMs,
			Action<long> jumpTo,
			int delayMs,
			ThemeColors theme)
			: base(theme, new TextKeys(
				Title: "FindSubtitles_Title",
				SearchLabel: "FindSubtitles_SearchLabel",
				SearchPlaceholder: "FindSubtitles_SearchPlaceholder",
				SearchAcc: "FindSubtitles_SearchAcc",
				ListAcc: "FindSubtitles_ListAcc",
				Loading: "FindSubtitles_Loading",
				Open: "FindSubtitles_JumpMnemonic",
				OpenAcc: "FindSubtitles_JumpAcc"))
		{
			_findSources = findSources;
			_read = read;
			_getTimeMs = getTimeMs;
			_jumpTo = jumpTo;
			_delayMs = delayMs;
			ShowInTaskbar = false;

			_trackLabel = new Label
			{
				Text = UiStrings.Get("FindSubtitles_TrackLabel"),
				AutoSize = true,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 4, 8, 4),
				AccessibleName = UiStrings.Get("FindSubtitles_TrackAcc"),
				Visible = false
			};
			_trackComboBox = new ComboBox
			{
				DropDownStyle = ComboBoxStyle.DropDownList,
				FlatStyle = FlatStyle.Flat,
				Anchor = AnchorStyles.Left | AnchorStyles.Right,
				Margin = new Padding(0, 2, 0, 2),
				AccessibleName = UiStrings.Get("FindSubtitles_TrackAcc"),
				Visible = false
			};
			_trackComboBox.SelectedIndexChanged += async (_, __) =>
			{
				if (!_isFillingTracks) await ReadSelectedAsync(RestartReading());
			};
			TopPanel.RowCount = 2;
			TopPanel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			TopPanel.Controls.Add(_trackLabel, 0, 1);
			TopPanel.Controls.Add(_trackComboBox, 1, 1);
			_trackBorder = new WindowTheming.ThemedComboBoxBorder(_trackComboBox, WindowTheming.GetInputBorderColor(theme));
			ApplyThemeToTrack();

			_filterTimer.Tick += (_, __) =>
			{
				_filterTimer.Stop();
				FilterAndAnnounce();
			};
			Disposed += (_, __) =>
			{
				if (_readingCts.IsCancellationRequested) return; // The form was disposed of before.
				_readingCts.Cancel();
				_readingCts.Dispose();
				_filterTimer.Dispose();
				_trackBorder.Dispose();
			};
		}

		internal ComboBox TrackComboBoxForTests => _trackComboBox;
		internal bool IsReadingForTests => _isReading;
		internal string LastAnnouncementForTests { get; private set; } = string.Empty;

		protected override Task LoadAsync() => ReloadAsync();

		/// <summary>Finds the tracks again, for example because another one was chosen, and reads the chosen one.</summary>
		internal async Task ReloadAsync()
		{
			var token = RestartReading();
			try
			{
				var choice = await _findSources(token);
				if (token.IsCancellationRequested) return;
				_sources = choice.Sources;
				_isFillingTracks = true;
				_trackComboBox.Items.Clear();
				_trackComboBox.Items.AddRange(_sources.Select(s => (object)s.Name).ToArray());
				if (_sources.Count > 0) _trackComboBox.SelectedIndex = choice.Selected;
				_isFillingTracks = false;
				_trackLabel.Visible = _trackComboBox.Visible = _sources.Count > 1;
			}
			catch (OperationCanceledException)
			{
				return;
			}
			await ReadSelectedAsync(token);
		}

		/// <summary>The delay of the subtitles was changed, and their times with it.</summary>
		internal void SetDelay(int delayMs)
		{
			if (delayMs == _delayMs) return;
			_delayMs = delayMs;
			if (!_isReading) ApplyFilter();
		}

		private CancellationToken RestartReading()
		{
			_readingCts.Cancel();
			_readingCts.Dispose();
			_readingCts = new CancellationTokenSource();
			_isReading = true;
			_lines = Array.Empty<SubtitleLine>();
			ShowEntries(Array.Empty<object>(), selectedIndex: -1);
			SetStatusText(UiStrings.Get("FindSubtitles_Loading"));
			return _readingCts.Token;
		}

		private async Task ReadSelectedAsync(CancellationToken token)
		{
			SubtitleReading reading = default;
			if (_trackComboBox.SelectedIndex >= 0)
			{
				try
				{
					reading = await _read(_sources[_trackComboBox.SelectedIndex], token);
				}
				catch (OperationCanceledException)
				{
					return;
				}
			}
			if (token.IsCancellationRequested) return;
			_isReading = false;
			_problem = reading.Problem;
			_isCut = reading.List?.IsCut == true;
			_lines = reading.List?.Lines ?? Array.Empty<SubtitleLine>();
			ShowLines(_lines.Count == 0 ? null : _lines[FindLineAt(_lines, _getTimeMs() - _delayMs)]);
			ScrollToSelected();
			Announce(StatusLabelForTests.Text, SelectedEntry);
		}

		/// <summary>The line that has begun last at a time, or else the first one.</summary>
		internal static int FindLineAt(IReadOnlyList<SubtitleLine> lines, long timeMs)
		{
			int low = 0;
			int high = lines.Count;
			while (low < high)
			{
				int middle = (low + high) / 2;
				if (lines[middle].StartMs <= timeMs) low = middle + 1;
				else high = middle;
			}
			return Math.Max(0, low - 1);
		}

		internal static bool HasText(SubtitleLine line, string query) =>
			CultureInfo.InvariantCulture.CompareInfo.IndexOf(
				line.Text, query, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth) >= 0;

		protected override void OnSearchTextChanged()
		{
			if (_isReading) return;
			if (_lines.Count <= ManyLines)
			{
				FilterAndAnnounce();
				return;
			}
			_filterTimer.Stop();
			_filterTimer.Start();
		}

		protected override void FinishSearch()
		{
			if (!_filterTimer.Enabled) return;
			_filterTimer.Stop();
			FilterAndAnnounce();
		}

		private void FilterAndAnnounce()
		{
			ApplyFilter();
			Announce(StatusLabelForTests.Text, SelectedEntry);
		}

		/// <summary>Keeps the selected line, so that what is around it can be read once the search field is empty.</summary>
		internal override void ApplyFilter() => ShowLines((SelectedEntry as LineEntry)?.Line);

		private void ShowLines(SubtitleLine? selected)
		{
			var query = SearchText.Trim();
			var entries = new List<object>(query.Length == 0 ? _lines.Count : 0);
			int selectedIndex = 0;
			foreach (var line in _lines)
			{
				if (query.Length > 0 && !HasText(line, query)) continue;
				if (ReferenceEquals(line, selected)) selectedIndex = entries.Count;
				entries.Add(new LineEntry(line, $"{VideoFileInfo.FormatTime(TimeOf(line))}  {line.Text}"));
			}
			_shownCount = entries.Count;
			ShowEntries(entries.ToArray(), selectedIndex);
			SetStatusText(DescribeList(query));
		}

		private long TimeOf(SubtitleLine line) => Math.Max(0L, line.StartMs + _delayMs);

		private string DescribeList(string query)
		{
			var problem = _problem switch
			{
				SubtitleProblem.IsPicture => "FindSubtitles_IsPicture",
				SubtitleProblem.UnknownKind => "FindSubtitles_UnknownKind",
				SubtitleProblem.NeedsFfmpeg => "FindSubtitles_NeedsFfmpeg",
				SubtitleProblem.Unreadable => "FindSubtitles_Unreadable",
				_ when _sources.Count == 0 => "FindSubtitles_NoTracks",
				_ when _lines.Count == 0 => "FindSubtitles_NoLines",
				_ when _shownCount == 0 => "FindSubtitles_NoMatches",
				_ => null
			};
			var text = problem != null ? UiStrings.Get(problem)
				: query.Length == 0 ? UiStrings.Format("FindSubtitles_CountAll", _lines.Count)
				: UiStrings.Format("FindSubtitles_CountFiltered", _shownCount, _lines.Count);
			return _isCut ? $"{text} {UiStrings.Get("FindSubtitles_IsCut")}" : text;
		}

		protected override void OnSelectionMovedFromSearch() => Announce(SelectedEntry);

		private void Announce(params object?[] parts)
		{
			var text = string.Join(" ", parts.Where(p => p != null));
			LastAnnouncementForTests = text;
			if (!IsHandleCreated) return;
			AccessibilityObject.RaiseAutomationNotification(
				AutomationNotificationKind.ActionCompleted,
				AutomationNotificationProcessing.MostRecent,
				text);
		}

		protected override Task<bool> OpenAsync(object entry)
		{
			_jumpTo(TimeOf(((LineEntry)entry).Line));
			return Task.FromResult(true);
		}

		protected override void ApplyThemeToControls()
		{
			base.ApplyThemeToControls();
			// The base class calls this before the constructor above has run.
			if (_trackComboBox != null) ApplyThemeToTrack();
		}

		private void ApplyThemeToTrack()
		{
			_trackLabel.ForeColor = Theme.Foreground;
			_trackComboBox.BackColor = Theme.InputBackground;
			_trackComboBox.ForeColor = Theme.Foreground;
			_trackBorder.SetBorderColor(WindowTheming.GetInputBorderColor(Theme));
		}
	}
}
