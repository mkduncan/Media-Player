using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.Automation;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public sealed class SaveClipForm : Form
	{
		private readonly ClipKeyframePlan _plan;
		private readonly Func<bool, IProgress<int>, Task<ClipExportResult?>> _onSaveClip;
		private readonly Action _onCancelSave;

		private readonly Label _rangeLabel;
		private readonly Label _startInfoLabel;
		private readonly CheckBox _exactStartCheckBox;
		private readonly Label _sidecarNoticeLabel;
		private readonly ProgressBar _progressBar;
		private readonly Label _statusLabel;
		private readonly Button _saveButton;
		private readonly Button _cancelButton;

		private bool _isSaving;
		private Task<ClipExportResult?>? _activeSaveTask;

		internal CheckBox ExactStartCheckBoxForTests => _exactStartCheckBox;
		internal Label StartInfoLabelForTests => _startInfoLabel;
		internal Label SidecarNoticeLabelForTests => _sidecarNoticeLabel;
		internal Button SaveButtonForTests => _saveButton;
		internal Button CancelButtonForTests => _cancelButton;
		internal Label StatusLabelForTests => _statusLabel;
		internal ProgressBar ProgressBarForTests => _progressBar;
		internal ClipExportResult? LastResult { get; private set; }

		internal SaveClipForm(
			ClipKeyframePlan plan,
			ThemeColors theme,
			Func<bool, IProgress<int>, Task<ClipExportResult?>> onSaveClip,
			Action onCancelSave)
		{
			ArgumentNullException.ThrowIfNull(plan);
			ArgumentNullException.ThrowIfNull(onSaveClip);
			ArgumentNullException.ThrowIfNull(onCancelSave);

			_plan = plan;
			_onSaveClip = onSaveClip;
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

			string rangeText = UiStrings.Format(
				"SaveClip_RangeSummary",
				GoToTimeHelper.FormatTime(plan.RequestedStartMs),
				GoToTimeHelper.FormatTime(plan.RequestedEndMs));
			string copyText = FormatCopyStartText(plan);
			string exactText = FormatExactStartText(plan);
			string checkText = UiStrings.Get("SaveClip_ExactStartCheckBox");
			string sidecarText = plan.ContainerChanged
				? UiStrings.Get("SaveClip_ContainerMkvNotice")
				: UiStrings.Get("SaveClip_SidecarNotice");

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
				Margin = new Padding(0, 0, 0, 8)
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
				TabStop = true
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

			var btnRow = new FlowLayoutPanel
			{
				FlowDirection = FlowDirection.RightToLeft,
				WrapContents = false,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				Anchor = AnchorStyles.Right,
				BackColor = theme.Background,
				Margin = new Padding(0, 4, 0, 0)
			};

			_cancelButton = new Button
			{
				Text = UiStrings.Get("Common_CancelMnemonic"),
				AccessibleName = UiStrings.Get("Common_Cancel"),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(88, 28),
				Padding = new Padding(10, 2, 10, 2),
				FlatStyle = FlatStyle.Flat,
				BackColor = theme.ControlBackground,
				ForeColor = theme.ButtonForeground,
				Margin = new Padding(8, 0, 0, 0),
				TabStop = true
			};
			_cancelButton.FlatAppearance.BorderColor = border;
			_cancelButton.Click += OnCancelClicked;

			_saveButton = new Button
			{
				Text = UiStrings.Get("SaveClip_SaveAsMnemonic"),
				AccessibleName = UiStrings.Get("SaveClip_SaveAsAcc"),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(96, 28),
				Padding = new Padding(10, 2, 10, 2),
				FlatStyle = FlatStyle.Flat,
				BackColor = theme.ControlBackground,
				ForeColor = theme.ButtonForeground,
				Margin = Padding.Empty,
				TabStop = true
			};
			_saveButton.FlatAppearance.BorderColor = border;
			_saveButton.Click += async (_, __) => await StartSaveAsync();

			btnRow.Controls.Add(_cancelButton);
			btnRow.Controls.Add(_saveButton);

			layout.Controls.Add(_rangeLabel, 0, 0);
			layout.Controls.Add(_startInfoLabel, 0, 1);
			layout.Controls.Add(_exactStartCheckBox, 0, 2);
			layout.Controls.Add(_sidecarNoticeLabel, 0, 3);
			layout.Controls.Add(_progressBar, 0, 4);
			layout.Controls.Add(_statusLabel, 0, 5);
			layout.Controls.Add(btnRow, 0, 6);

			Controls.Add(layout);
			AcceptButton = _saveButton;
			CancelButton = _cancelButton;

			var preferred = layout.GetPreferredSize(new Size(contentWidth, 0));
			int finalWidth = Math.Min(maxWorkingWidth, Math.Max(targetWidth, preferred.Width + Padding.Horizontal + 8));
			int finalHeight = preferred.Height + _progressBar.Height + Padding.Vertical + 18;
			ClientSize = new Size(finalWidth, finalHeight);

			FormClosing += OnDialogClosing;
			Shown += (_, __) => _saveButton.Focus();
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

		private void UpdateStartInfoText()
		{
			_startInfoLabel.Text = _exactStartCheckBox.Checked
				? FormatExactStartText(_plan)
				: FormatCopyStartText(_plan);
		}

		internal async Task StartSaveAsync()
		{
			if (_isSaving) return;
			_isSaving = true;
			_saveButton.Enabled = false;
			_exactStartCheckBox.Enabled = false;
			_cancelButton.Text = UiStrings.Get("SaveClip_CancelSaveMnemonic");
			_cancelButton.AccessibleName = UiStrings.Get("SaveClip_CancelSaveAcc");
			_progressBar.Value = 0;
			_progressBar.Visible = true;
			_statusLabel.Text = UiStrings.Get("SaveClip_Starting");
			_cancelButton.Focus();

			var progress = new Progress<int>(percent =>
			{
				if (IsDisposed || !_isSaving) return;
				_progressBar.Value = Math.Clamp(percent, 0, 100);
				_statusLabel.Text = UiStrings.Format("Status_SaveClipProgress", percent);
			});

			try
			{
				var task = _onSaveClip(_exactStartCheckBox.Checked, progress);
				_activeSaveTask = task;
				var result = await task.ConfigureAwait(true);
				if (IsDisposed) return;

				if (result == null)
				{
					// User dismissed the SaveFileDialog without choosing a path.
					ResetIdleState(string.Empty);
					return;
				}

				LastResult = result;
				if (result.Succeeded)
				{
					_isSaving = false;
					DialogResult = DialogResult.OK;
					Close();
					return;
				}

				ResetIdleState(result.Message);
				if (IsHandleCreated)
				{
					AccessibilityObject.RaiseAutomationNotification(
						AutomationNotificationKind.ActionAborted,
						AutomationNotificationProcessing.ImportantMostRecent,
						result.Message);
				}
			}
			finally
			{
				_activeSaveTask = null;
				if (!IsDisposed && _isSaving)
				{
					ResetIdleState(string.Empty);
				}
			}
		}

		private void ResetIdleState(string statusMessage)
		{
			_isSaving = false;
			_progressBar.Visible = false;
			_progressBar.Value = 0;
			_saveButton.Enabled = true;
			_exactStartCheckBox.Enabled = true;
			_cancelButton.Text = UiStrings.Get("Common_CancelMnemonic");
			_cancelButton.AccessibleName = UiStrings.Get("Common_Cancel");
			_statusLabel.Text = statusMessage;
			_saveButton.Focus();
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
