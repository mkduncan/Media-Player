using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.Automation;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public sealed class SaveClipForm : Form
	{
		private readonly ClipKeyframePlan? _plan;
		private readonly List<ClipToSave> _clips;
		private readonly Func<bool, IProgress<int>, Task<ClipExportResult?>> _onSaveClip;
		private readonly Func<bool, IProgress<ClipListProgress>, Task<ClipListResult?>> _onSaveClips;
		private readonly Action _onCancelSave;

		private readonly Label _rangeLabel;
		private readonly Label _startInfoLabel;
		private readonly CheckBox _exactStartCheckBox;
		private readonly Label _sidecarNoticeLabel;
		private readonly ListBox _clipList;
		private readonly Button _addButton;
		private readonly Button _moveUpButton;
		private readonly Button _moveDownButton;
		private readonly Button _removeButton;
		private readonly CheckBox _joinCheckBox;
		private readonly Label _joinInfoLabel;
		private readonly Button _saveAllButton;
		private readonly ProgressBar _progressBar;
		private readonly Label _statusLabel;
		private readonly Button _saveButton;
		private readonly Button _cancelButton;

		private bool _isSaving;
		private Task? _activeSaveTask;

		internal CheckBox ExactStartCheckBoxForTests => _exactStartCheckBox;
		internal Label StartInfoLabelForTests => _startInfoLabel;
		internal Label SidecarNoticeLabelForTests => _sidecarNoticeLabel;
		internal ListBox ClipListForTests => _clipList;
		internal Button AddButtonForTests => _addButton;
		internal Button RemoveButtonForTests => _removeButton;
		internal Button MoveUpButtonForTests => _moveUpButton;
		internal Button MoveDownButtonForTests => _moveDownButton;
		internal CheckBox JoinCheckBoxForTests => _joinCheckBox;
		internal Label JoinInfoLabelForTests => _joinInfoLabel;
		internal Button SaveAllButtonForTests => _saveAllButton;
		internal Button SaveButtonForTests => _saveButton;
		internal Button CancelButtonForTests => _cancelButton;
		internal Label StatusLabelForTests => _statusLabel;
		internal ProgressBar ProgressBarForTests => _progressBar;
		internal ClipExportResult? LastResult { get; private set; }

		/// <param name="plan">The marked range, or null when none is marked and the dialog only shows the list.</param>
		/// <param name="clips">The list. The dialog adds to it, removes from it, and changes its order.</param>
		/// <param name="onSaveClips">Saves the list, as one file if its first argument is true.</param>
		internal SaveClipForm(
			ClipKeyframePlan? plan,
			List<ClipToSave> clips,
			ThemeColors theme,
			Func<bool, IProgress<int>, Task<ClipExportResult?>> onSaveClip,
			Func<bool, IProgress<ClipListProgress>, Task<ClipListResult?>> onSaveClips,
			Action onCancelSave)
		{
			ArgumentNullException.ThrowIfNull(clips);
			ArgumentNullException.ThrowIfNull(onSaveClip);
			ArgumentNullException.ThrowIfNull(onSaveClips);
			ArgumentNullException.ThrowIfNull(onCancelSave);

			_plan = plan;
			_clips = clips;
			_onSaveClip = onSaveClip;
			_onSaveClips = onSaveClips;
			_onCancelSave = onCancelSave;

			var title = UiStrings.Get("SaveClip_Title");
			Text = title;
			AccessibleName = title;
			FormBorderStyle = FormBorderStyle.FixedDialog;
			MaximizeBox = false;
			MinimizeBox = false;
			ShowInTaskbar = false;
			StartPosition = FormStartPosition.CenterParent;
			BackColor = theme.Background;
			ForeColor = theme.Foreground;
			KeyPreview = true;
			Padding = new Padding(12);
			UiTextScale.ApplyToDialog(this);
			WindowTheming.ApplyTitleBar(this, theme);

			string rangeText = plan == null
				? UiStrings.Get("SaveClip_NoRange")
				: UiStrings.Format(
					"SaveClip_RangeSummary",
					GoToTimeHelper.FormatTime(plan.RequestedStartMs),
					GoToTimeHelper.FormatTime(plan.RequestedEndMs));
			string copyText = plan == null ? string.Empty : FormatCopyStartText(plan);
			string exactText = plan == null ? string.Empty : FormatExactStartText(plan);
			string checkText = UiStrings.Get("SaveClip_ExactStartCheckBox");
			string sidecarText = (plan ?? clips[0].Plan).ContainerChanged
				? UiStrings.Get("SaveClip_ContainerMkvNotice")
				: UiStrings.Get("SaveClip_SidecarNotice");

			string joinText = UiStrings.Get("SaveClip_JoinCheckBox");
			var joinInfos = new[] { "SaveClip_EachItsFile", "SaveClip_JoinCopied", "SaveClip_JoinEncodedExact", "SaveClip_JoinEncodedVideo" }.Select(UiStrings.Get).ToList();

			const TextFormatFlags singleLineFlags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
			int widestLabel = Math.Max(
				Math.Max(
					TextRenderer.MeasureText(rangeText, Font, Size.Empty, singleLineFlags).Width,
					TextRenderer.MeasureText(copyText, Font, Size.Empty, singleLineFlags).Width),
				Math.Max(
					TextRenderer.MeasureText(exactText, Font, Size.Empty, singleLineFlags).Width,
					Math.Max(
						TextRenderer.MeasureText(sidecarText, Font, Size.Empty, singleLineFlags).Width,
						TextRenderer.MeasureText(checkText, Font, Size.Empty, singleLineFlags).Width + 28)));
			widestLabel = Math.Max(widestLabel, joinInfos.Max(text => TextRenderer.MeasureText(text, Font, Size.Empty, singleLineFlags).Width));

			int maxWorkingWidth = Math.Max(460, (Screen.PrimaryScreen?.WorkingArea.Width ?? 1280) - 48);
			int maxContentWidth = Math.Max(260, maxWorkingWidth - Padding.Horizontal - 8);
			int baseContentWidth = (int)Math.Round(470 * UiTextScale.ScaleFactor);
			int contentWidth = Math.Min(maxContentWidth, Math.Max(baseContentWidth, widestLabel + 16));
			int targetWidth = Math.Min(maxWorkingWidth, contentWidth + Padding.Horizontal + 8);

			var layout = new TableLayoutPanel
			{
				Dock = DockStyle.Fill,
				ColumnCount = 1,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				BackColor = theme.Background,
				ForeColor = theme.Foreground,
				Margin = Padding.Empty,
				Padding = Padding.Empty
			};
			layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

			_rangeLabel = new Label
			{
				Text = rangeText,
				AutoSize = true,
				MaximumSize = new Size(contentWidth, 0),
				BackColor = theme.Background,
				ForeColor = theme.Foreground,
				Margin = new Padding(0, 0, 0, 6)
			};

			int copyHeight = TextRenderer.MeasureText(copyText, Font, new Size(contentWidth, int.MaxValue), TextFormatFlags.WordBreak).Height;
			int exactHeight = TextRenderer.MeasureText(exactText, Font, new Size(contentWidth, int.MaxValue), TextFormatFlags.WordBreak).Height;

			_startInfoLabel = new Label
			{
				Text = copyText,
				AutoSize = true,
				MinimumSize = new Size(contentWidth, Math.Max(copyHeight, exactHeight) + 2),
				MaximumSize = new Size(contentWidth, 0),
				BackColor = theme.Background,
				ForeColor = theme.Foreground,
				Margin = new Padding(0, 0, 0, 8),
				Visible = plan != null
			};

			_exactStartCheckBox = new CheckBox
			{
				Text = checkText,
				AccessibleName = UiStrings.Get("SaveClip_ExactStartAcc"),
				AutoSize = true,
				MaximumSize = new Size(contentWidth, 0),
				BackColor = theme.Background,
				ForeColor = theme.Foreground,
				Margin = new Padding(0, 0, 0, 8),
				TabStop = true,
				Visible = plan != null
			};
			_exactStartCheckBox.CheckedChanged += (_, __) => UpdateStartInfoText();

			_sidecarNoticeLabel = new Label
			{
				Text = sidecarText,
				AutoSize = true,
				MaximumSize = new Size(contentWidth, 0),
				BackColor = theme.Background,
				ForeColor = theme.Foreground,
				Margin = new Padding(0, 0, 0, 8)
			};

			_progressBar = new ProgressBar
			{
				Width = contentWidth,
				Height = Math.Max(18, Font.Height + 4),
				Minimum = 0,
				Maximum = 100,
				Value = 0,
				Style = ProgressBarStyle.Continuous,
				Visible = false,
				AccessibleName = UiStrings.Get("SaveClip_ProgressAcc"),
				Margin = new Padding(0, 0, 0, 6)
			};

			_statusLabel = new Label
			{
				Text = string.Empty,
				AccessibleName = UiStrings.Get("SaveClip_StatusAcc"),
				AutoSize = true,
				MinimumSize = new Size(contentWidth, Font.Height * 2 + 4),
				MaximumSize = new Size(contentWidth, 0),
				BackColor = theme.Background,
				ForeColor = theme.Foreground,
				Margin = new Padding(0, 0, 0, 8)
			};

			var border = theme.IsHighContrast
				? theme.Border
				: ThemeManager.Blend(theme.ControlBackground, theme.Foreground, 0.25f);

			Button CreateButton(string text, string accessibleName)
			{
				var button = new Button
				{
					Text = UiStrings.Get(text),
					AccessibleName = UiStrings.Get(accessibleName),
					AutoSize = true,
					AutoSizeMode = AutoSizeMode.GrowAndShrink,
					MinimumSize = new Size(92, 28),
					Padding = new Padding(10, 2, 10, 2),
					FlatStyle = FlatStyle.Flat,
					BackColor = theme.ControlBackground,
					ForeColor = theme.ButtonForeground,
					Margin = new Padding(8, 0, 0, 0),
					TabStop = true
				};
				button.FlatAppearance.BorderColor = border;
				return button;
			}

			FlowLayoutPanel CreateButtonRow(params Button[] buttons)
			{
				var row = new FlowLayoutPanel
				{
					WrapContents = false,
					AutoSize = true,
					AutoSizeMode = AutoSizeMode.GrowAndShrink,
					Anchor = AnchorStyles.Right,
					BackColor = theme.Background,
					Margin = new Padding(0, 4, 0, 8)
				};
				row.Controls.AddRange(buttons);
				return row;
			}

			_addButton = CreateButton("SaveClip_AddMnemonic", "SaveClip_AddAcc");
			_addButton.Click += (_, __) => AddRange();
			_saveButton = CreateButton("SaveClip_SaveAsMnemonic", "SaveClip_SaveAsAcc");
			_saveButton.Click += async (_, __) => await StartSaveAsync();
			_moveUpButton = CreateButton("SaveClip_MoveUpMnemonic", "SaveClip_MoveUpAcc");
			_moveUpButton.Click += (_, __) => MoveSelected(-1);
			_moveDownButton = CreateButton("SaveClip_MoveDownMnemonic", "SaveClip_MoveDownAcc");
			_moveDownButton.Click += (_, __) => MoveSelected(1);
			_removeButton = CreateButton("SaveClip_RemoveMnemonic", "SaveClip_RemoveAcc");
			_removeButton.Click += (_, __) => RemoveSelected();
			_saveAllButton = CreateButton("SaveClip_SaveAllMnemonic", "SaveClip_SaveAllAcc");
			_saveAllButton.Click += async (_, __) => await StartSaveAllAsync();
			_cancelButton = CreateButton("Common_CancelMnemonic", "Common_Cancel");
			_cancelButton.Click += OnCancelClicked;

			var listLabel = new Label
			{
				Text = UiStrings.Get("SaveClip_ListLabel"),
				AutoSize = true,
				MaximumSize = new Size(contentWidth, 0),
				BackColor = theme.Background,
				ForeColor = theme.Foreground,
				Margin = new Padding(0, 0, 0, 4)
			};

			_clipList = new ListBox
			{
				Width = contentWidth,
				Height = (Font.Height + 2) * 5 + 4,
				IntegralHeight = false,
				HorizontalScrollbar = true,
				BorderStyle = BorderStyle.FixedSingle,
				BackColor = theme.ControlBackground,
				ForeColor = theme.Foreground,
				AccessibleName = UiStrings.Get("SaveClip_ListAcc"),
				Margin = new Padding(0, 0, 0, 4),
				TabStop = true
			};
			_clipList.SelectedIndexChanged += (_, __) => UpdateButtons();
			_clipList.KeyDown += (_, e) =>
			{
				if (_clipList.SelectedIndex < 0) return;
				if (e.KeyData == Keys.Delete) RemoveSelected();
				else if (e.KeyData == (Keys.Alt | Keys.Up)) MoveSelected(-1);
				else if (e.KeyData == (Keys.Alt | Keys.Down)) MoveSelected(1);
				else return;
				e.Handled = true;
				e.SuppressKeyPress = true;
			};

			_joinCheckBox = new CheckBox
			{
				Text = joinText,
				AccessibleName = UiStrings.Get("SaveClip_JoinAcc"),
				AutoSize = true,
				MaximumSize = new Size(contentWidth, 0),
				BackColor = theme.Background,
				ForeColor = theme.Foreground,
				Margin = new Padding(0, 0, 0, 4),
				TabStop = true
			};
			_joinCheckBox.CheckedChanged += (_, __) =>
			{
				UpdateButtons();
				Tell(_joinInfoLabel!.Text, AutomationNotificationKind.ActionCompleted);
			};
			_joinInfoLabel = new Label
			{
				Text = joinInfos[0],
				AutoSize = true,
				MinimumSize = new Size(contentWidth, joinInfos.Max(text => TextRenderer.MeasureText(text, Font, new Size(contentWidth, int.MaxValue), TextFormatFlags.WordBreak).Height) + 2),
				MaximumSize = new Size(contentWidth, 0),
				BackColor = theme.Background,
				ForeColor = theme.Foreground,
				Margin = new Padding(0, 0, 0, 4)
			};

			layout.Controls.Add(_rangeLabel, 0, 0);
			layout.Controls.Add(_startInfoLabel, 0, 1);
			layout.Controls.Add(_exactStartCheckBox, 0, 2);
			layout.Controls.Add(_sidecarNoticeLabel, 0, 3);
			layout.Controls.Add(CreateButtonRow(_addButton, _saveButton), 0, 4);
			layout.Controls.Add(listLabel, 0, 5);
			layout.Controls.Add(_clipList, 0, 6);
			layout.Controls.Add(CreateButtonRow(_moveUpButton, _moveDownButton, _removeButton), 0, 7);
			layout.Controls.Add(_joinCheckBox, 0, 8);
			layout.Controls.Add(_joinInfoLabel, 0, 9);
			layout.Controls.Add(CreateButtonRow(_saveAllButton), 0, 10);
			layout.Controls.Add(_progressBar, 0, 11);
			layout.Controls.Add(_statusLabel, 0, 12);
			layout.Controls.Add(CreateButtonRow(_cancelButton), 0, 13);

			Controls.Add(layout);
			CancelButton = _cancelButton;
			ShowClips(selectedIndex: 0);

			var preferred = layout.GetPreferredSize(new Size(contentWidth, 0));
			int finalWidth = Math.Min(maxWorkingWidth, Math.Max(targetWidth, preferred.Width + Padding.Horizontal + 8));
			int finalHeight = preferred.Height + _progressBar.Height + Padding.Vertical + 18;
			ClientSize = new Size(finalWidth, finalHeight);

			FormClosing += OnDialogClosing;
			Shown += (_, __) => FocusFirstAction();
		}

		internal static string FormatCopyStartText(ClipKeyframePlan plan)
		{
			if (!plan.HasExactKeyframeInfo)
			{
				return UiStrings.Format("SaveClip_StartCopyUnknown", GoToTimeHelper.FormatTime(plan.RequestedStartMs));
			}
			if (Math.Abs(plan.ActualStartMs - plan.RequestedStartMs) <= Math.Max(1L, (long)Math.Round(plan.FrameDurationMs * 0.5)))
			{
				return UiStrings.Format("SaveClip_StartCopyOnKeyframe", GoToTimeHelper.FormatTime(plan.ActualStartMs));
			}
			return UiStrings.Format(
				"SaveClip_StartCopyShifted",
				GoToTimeHelper.FormatTime(plan.ActualStartMs),
				GoToTimeHelper.FormatTime(plan.RequestedStartMs));
		}

		internal static string FormatExactStartText(ClipKeyframePlan plan) =>
			UiStrings.Format("SaveClip_StartExact", GoToTimeHelper.FormatTime(plan.RequestedStartMs));

		internal static string FormatListItem(ClipToSave clip)
		{
			var plan = clip.Plan;
			string start = GoToTimeHelper.FormatTime(plan.RequestedStartMs);
			string end = GoToTimeHelper.FormatTime(plan.RequestedEndMs);
			if (clip.ExactStart) return UiStrings.Format("SaveClip_ListItemExact", start, end);
			return plan.HasExactKeyframeInfo
				? UiStrings.Format("SaveClip_ListItem", start, end, GoToTimeHelper.FormatTime(plan.ActualStartMs))
				: UiStrings.Format("SaveClip_ListItemUnknown", start, end);
		}

		private void UpdateStartInfoText()
		{
			_startInfoLabel.Text = _exactStartCheckBox.Checked
				? FormatExactStartText(_plan!)
				: FormatCopyStartText(_plan!);
		}

		private void ShowClips(int selectedIndex)
		{
			_clipList.BeginUpdate();
			_clipList.Items.Clear();
			foreach (var clip in _clips) _clipList.Items.Add(FormatListItem(clip));
			_clipList.SelectedIndex = Math.Min(selectedIndex, _clips.Count - 1);
			_clipList.EndUpdate();
			UpdateButtons();
		}

		private void UpdateButtons()
		{
			_saveButton.Enabled = !_isSaving && _plan != null;
			_addButton.Enabled = !_isSaving && _plan != null;
			_exactStartCheckBox.Enabled = !_isSaving;
			_clipList.Enabled = !_isSaving;
			_removeButton.Enabled = !_isSaving && _clipList.SelectedIndex >= 0;
			_moveUpButton.Enabled = !_isSaving && _clipList.SelectedIndex > 0;
			_moveDownButton.Enabled = !_isSaving && _clipList.SelectedIndex >= 0 && _clipList.SelectedIndex < _clips.Count - 1;
			_joinCheckBox.Enabled = !_isSaving && _clips.Count > 1;
			var joinInfoKey = !JoinsClips ? "SaveClip_EachItsFile" : ClipJoiner.ModeFor(_clips) switch
			{
				ClipJoinMode.Copied => "SaveClip_JoinCopied",
				ClipJoinMode.EncodedForExactStart => "SaveClip_JoinEncodedExact",
				_ => "SaveClip_JoinEncodedVideo"
			};
			_joinInfoLabel.Text = UiStrings.Get(joinInfoKey);
			_saveAllButton.Enabled = !_isSaving && _clips.Count > 0;
			AcceptButton = _plan != null ? _saveButton : _saveAllButton;
			if (_isSaving) return;
			// Nothing is lost when the dialog closes with a list.
			_cancelButton.Text = UiStrings.Get(_clips.Count > 0 ? "Common_CloseMnemonic" : "Common_CancelMnemonic");
			_cancelButton.AccessibleName = UiStrings.Get(_clips.Count > 0 ? "Common_Close" : "Common_Cancel");
		}

		private void FocusFirstAction()
		{
			if (_plan != null) _saveButton.Focus();
			else if (_clips.Count > 0) _saveAllButton.Focus();
			else _cancelButton.Focus();
		}

		private void AddRange()
		{
			var clip = new ClipToSave(_plan!, _exactStartCheckBox.Checked);
			int index = _clips.FindIndex(c =>
				c.ExactStart == clip.ExactStart &&
				c.Plan.RequestedStartMs == clip.Plan.RequestedStartMs &&
				c.Plan.RequestedEndMs == clip.Plan.RequestedEndMs);
			if (index >= 0)
			{
				ShowClips(index);
				Tell(UiStrings.Get("SaveClip_AlreadyInList"), AutomationNotificationKind.ActionAborted);
				return;
			}
			_clips.Add(clip);
			ShowClips(_clips.Count - 1);
			Tell(UiStrings.Format("SaveClip_Added", _clips.Count), AutomationNotificationKind.ActionCompleted);
		}

		private void RemoveSelected()
		{
			int index = _clipList.SelectedIndex;
			_clips.RemoveAt(index);
			ShowClips(index);
			if (_clips.Count > 0) _clipList.Focus();
			else FocusFirstAction();
			Tell(UiStrings.Format("SaveClip_Removed", _clips.Count), AutomationNotificationKind.ItemRemoved);
		}

		private bool JoinsClips => _joinCheckBox.Checked && _clips.Count > 1;

		private void MoveSelected(int by)
		{
			int from = _clipList.SelectedIndex, to = from + by;
			if (from < 0 || to < 0 || to >= _clips.Count) return;
			var button = by < 0 ? _moveUpButton : _moveDownButton;
			bool hadFocus = ActiveControl == button;
			(_clips[from], _clips[to]) = (_clips[to], _clips[from]);
			ShowClips(to);
			// Once the clip is at the end, the focus would go to the next button, which moves it back.
			if (hadFocus && !button.Enabled) _clipList.Focus();
			Tell(UiStrings.Format(by < 0 ? "SaveClip_MovedUp" : "SaveClip_MovedDown", to + 1, _clips.Count), AutomationNotificationKind.ActionCompleted);
		}

		private void Tell(string message, AutomationNotificationKind kind)
		{
			_statusLabel.Text = message;
			if (IsHandleCreated)
			{
				AccessibilityObject.RaiseAutomationNotification(kind, AutomationNotificationProcessing.ImportantMostRecent, message);
			}
		}

		internal Task StartSaveAsync() => RunSaveAsync(async () =>
		{
			var progress = new Progress<int>(percent => ShowProgress(percent, UiStrings.Format("Status_SaveClipProgress", percent)));
			var result = await _onSaveClip(_exactStartCheckBox.Checked, progress).ConfigureAwait(true);
			LastResult = result ?? LastResult;
			return result == null ? null : (result.Succeeded, result.Message);
		});

		internal Task StartSaveAllAsync() => RunSaveAsync(async () =>
		{
			bool joins = JoinsClips;
			var progress = new Progress<ClipListProgress>(p => ShowProgress(
				((p.Number - 1) * 100 + p.Percent) / (joins ? p.Count + 1 : p.Count),
				FormatListProgress(p)));
			var result = await _onSaveClips(joins, progress).ConfigureAwait(true);
			return result == null ? null : (result.Succeeded, result.Message);
		});

		/// <summary>After the last clip comes one more step, in which they are joined.</summary>
		internal static string FormatListProgress(ClipListProgress progress) => progress.Number > progress.Count
			? UiStrings.Format("Status_SaveClipJoinProgress", progress.Percent)
			: UiStrings.Format("Status_SaveClipListProgress", progress.Number, progress.Count, progress.Percent);

		private void ShowProgress(int percent, string text)
		{
			if (IsDisposed || !_isSaving) return;
			_progressBar.Value = Math.Clamp(percent, 0, 100);
			_statusLabel.Text = text;
		}

		/// <summary>Runs <paramref name="save"/>, which returns null when no file or folder was chosen, and closes the dialog when all is saved.</summary>
		private async Task RunSaveAsync(Func<Task<(bool Succeeded, string Message)?>> save)
		{
			if (_isSaving) return;
			_isSaving = true;
			UpdateButtons();
			_cancelButton.Text = UiStrings.Get("SaveClip_CancelSaveMnemonic");
			_cancelButton.AccessibleName = UiStrings.Get("SaveClip_CancelSaveAcc");
			_progressBar.Value = 0;
			_progressBar.Visible = true;
			_statusLabel.Text = UiStrings.Get("SaveClip_Starting");
			_cancelButton.Focus();

			try
			{
				var task = save();
				_activeSaveTask = task;
				var result = await task.ConfigureAwait(true);
				if (IsDisposed) return;

				if (result is not { } outcome)
				{
					ResetIdleState();
					return;
				}

				if (outcome.Succeeded)
				{
					_isSaving = false;
					DialogResult = DialogResult.OK;
					Close();
					return;
				}

				ResetIdleState();
				Tell(outcome.Message, AutomationNotificationKind.ActionAborted);
			}
			finally
			{
				_activeSaveTask = null;
				if (!IsDisposed && _isSaving)
				{
					ResetIdleState();
				}
			}
		}

		private void ResetIdleState()
		{
			_isSaving = false;
			_progressBar.Visible = false;
			_progressBar.Value = 0;
			ShowClips(selectedIndex: 0);
			_statusLabel.Text = string.Empty;
			FocusFirstAction();
		}

		private void OnCancelClicked(object? sender, EventArgs e)
		{
			if (_isSaving)
			{
				_onCancelSave();
				return;
			}
			DialogResult = DialogResult.Cancel;
			Close();
		}

		private void OnDialogClosing(object? sender, FormClosingEventArgs e)
		{
			if (_isSaving)
			{
				_onCancelSave();
				if (_activeSaveTask != null && !_activeSaveTask.IsCompleted)
				{
					e.Cancel = true;
				}
			}
		}
	}
}
