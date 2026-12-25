using System;
using System.Drawing;
using System.Windows.Forms;
using System.Windows.Forms.Automation;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public sealed class GoToTimeForm : Form
	{
		private readonly long _durationMs;
		private readonly TextBox _timeTextBox;
		private readonly Label _errorLabel;

		public long? SelectedPositionMs { get; private set; }

		public GoToTimeForm(long currentMs, long durationMs, ThemeColors theme)
		{
			_durationMs = durationMs;
			var title = UiStrings.Get("GoToTime_Title");
			Text = title;
			AccessibleName = title;
			FormBorderStyle = FormBorderStyle.FixedDialog;
			MaximizeBox = false;
			MinimizeBox = false;
			ShowInTaskbar = false;
			StartPosition = FormStartPosition.CenterParent;
			ClientSize = new Size(420, 152);
			BackColor = theme.Background;
			ForeColor = theme.Foreground;
			KeyPreview = true;
			Padding = new Padding(12);
			UiTextScale.ApplyToDialog(this);
			WindowTheming.ApplyTitleBar(this, theme);

			string promptText = durationMs > 0
				? UiStrings.Format("GoToTime_Prompt", GoToTimeHelper.FormatTime(durationMs))
				: UiStrings.Get("GoToTime_PromptNoDuration");
			int maxWorkingWidth = Math.Max(420, (Screen.PrimaryScreen?.WorkingArea.Width ?? 1280) - 48);
			int targetWidth = Math.Min(
				maxWorkingWidth,
				Math.Max((int)(420 * UiTextScale.ScaleFactor), TextRenderer.MeasureText(promptText, Font).Width + 48));

			var promptLabel = new Label
			{
				Text = promptText,
				Dock = DockStyle.Top,
				AutoSize = true,
				MaximumSize = new Size(Math.Max(100, targetWidth - Padding.Horizontal), 0),
				BackColor = theme.Background,
				ForeColor = theme.Foreground,
				Padding = new Padding(0, 0, 0, 4)
			};

			_timeTextBox = new TextBox
			{
				Dock = DockStyle.Top,
				Text = GoToTimeHelper.FormatTime(Math.Max(0L, currentMs)),
				AccessibleName = UiStrings.Get("GoToTime_InputAcc"),
				BackColor = theme.InputBackground,
				ForeColor = theme.Foreground,
				TabStop = true
			};

			_errorLabel = new Label
			{
				Dock = DockStyle.Top,
				AutoSize = true,
				MaximumSize = new Size(Math.Max(100, targetWidth - Padding.Horizontal), 0),
				Text = string.Empty,
				AccessibleName = UiStrings.Get("GoToTime_ErrorAcc"),
				BackColor = theme.Background,
				ForeColor = theme.IsHighContrast ? theme.Foreground : ThemeManager.EnsureContrast(Color.FromArgb(255, 110, 110), theme.Background, 4.5),
				Padding = new Padding(0, 6, 0, 0)
			};

			var border = theme.IsHighContrast
				? theme.Border
				: ThemeManager.Blend(theme.ControlBackground, theme.Foreground, 0.25f);

			var btnRow = new FlowLayoutPanel
			{
				Dock = DockStyle.Bottom,
				FlowDirection = FlowDirection.RightToLeft,
				WrapContents = false,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink
			};

			var okButton = new Button
			{
				Text = UiStrings.Get("Common_OKMnemonic"),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(80, 26),
				Padding = new Padding(8, 0, 8, 0),
				FlatStyle = FlatStyle.Flat,
				BackColor = theme.ControlBackground,
				ForeColor = theme.ButtonForeground,
				AccessibleName = UiStrings.Get("Common_OK"),
				Margin = new Padding(8, 0, 0, 0),
				TabStop = true
			};
			okButton.FlatAppearance.BorderColor = border;
			okButton.Click += OnOkClicked;

			var cancelButton = new Button
			{
				Text = UiStrings.Get("Common_CancelMnemonic"),
				DialogResult = DialogResult.Cancel,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(80, 26),
				Padding = new Padding(8, 0, 8, 0),
				FlatStyle = FlatStyle.Flat,
				BackColor = theme.ControlBackground,
				ForeColor = theme.ButtonForeground,
				AccessibleName = UiStrings.Get("Common_Cancel"),
				TabStop = true
			};
			cancelButton.FlatAppearance.BorderColor = border;

			btnRow.Controls.Add(cancelButton);
			btnRow.Controls.Add(okButton);

			Controls.Add(btnRow);
			Controls.Add(_errorLabel);
			Controls.Add(_timeTextBox);
			Controls.Add(promptLabel);
			AcceptButton = okButton;
			CancelButton = cancelButton;
			ClientSize = new Size(targetWidth, 152);
			PerformLayout();
			int targetHeight = Math.Max(
				152,
				promptLabel.PreferredHeight + _timeTextBox.PreferredHeight + (Font.Height * 2) +
				btnRow.GetPreferredSize(Size.Empty).Height + Padding.Vertical + 24);
			ClientSize = new Size(targetWidth, targetHeight);
			Shown += (_, __) =>
			{
				_timeTextBox.Focus();
				_timeTextBox.SelectAll();
			};
		}

		private void OnOkClicked(object? sender, EventArgs e)
		{
			if (!GoToTimeHelper.TryValidateTargetTime(_timeTextBox.Text, _durationMs, out var targetMs, out var errorKey))
			{
				var message = errorKey == "GoToTime_PastEnd"
					? UiStrings.Format(errorKey, GoToTimeHelper.FormatTime(targetMs), GoToTimeHelper.FormatTime(_durationMs))
					: UiStrings.Get(errorKey);
				_errorLabel.Text = message;
				if (IsHandleCreated)
				{
					AccessibilityObject.RaiseAutomationNotification(
						AutomationNotificationKind.ActionAborted,
						AutomationNotificationProcessing.ImportantMostRecent,
						message);
				}
				_timeTextBox.Focus();
				_timeTextBox.SelectAll();
				return;
			}

			SelectedPositionMs = targetMs;
			DialogResult = DialogResult.OK;
			Close();
		}

		internal static long? PromptTargetTimeMs(IWin32Window owner, long currentMs, long durationMs, ThemeColors theme)
		{
			using var dlg = new GoToTimeForm(currentMs, durationMs, theme);
			return dlg.ShowDialog(owner) == DialogResult.OK ? dlg.SelectedPositionMs : null;
		}
	}
}
