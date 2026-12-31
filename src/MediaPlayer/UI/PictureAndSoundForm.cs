using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	internal sealed class PictureAndSoundForm : Form, IThemeAwareForm
	{
		private readonly PictureAdjustments _picture;
		private readonly EqualizerSettings _equalizer;
		private readonly IReadOnlyList<EqualizerPresetInfo> _presets;
		private readonly Action<PictureAdjustments> _onPictureChanged;
		private readonly Action<EqualizerSettings> _onEqualizerChanged;
		private readonly Action<SubtitleLook> _onSubtitleLookChanged;
		private SubtitleLook _subtitleLook;
		private readonly List<WindowTheming.ThemedComboBoxBorder> _comboBorders = new();

		private readonly GroupBox _pictureGroup;
		private readonly TrackBar _brightnessBar;
		private readonly TrackBar _contrastBar;
		private readonly TrackBar _saturationBar;
		private readonly TrackBar _gammaBar;
		private readonly Label _brightnessValueLabel;
		private readonly Label _contrastValueLabel;
		private readonly Label _saturationValueLabel;
		private readonly Label _gammaValueLabel;
		private readonly ComboBox _cropComboBox;
		private readonly CheckBox _zoomToFillCheckBox;
		private readonly ComboBox _deinterlaceComboBox;

		private readonly GroupBox _subtitleGroup;
		private readonly TrackBar _subtitleSizeBar;
		private readonly Label _subtitleSizeValueLabel;
		private readonly ComboBox _subtitleColorComboBox;
		private readonly ComboBox _subtitleBackgroundComboBox;

		private readonly GroupBox _equalizerGroup;
		private readonly CheckBox _eqEnabledCheckBox;
		private readonly ComboBox _presetComboBox;
		private readonly TrackBar _preampBar;
		private readonly Label _preampValueLabel;
		private readonly TrackBar[] _bandBars = new TrackBar[EqualizerSettings.BandCount];
		private readonly Label[] _bandValueLabels = new Label[EqualizerSettings.BandCount];
		private readonly Button _resetButton;
		private readonly Button _closeButton;
		private readonly List<Label> _staticLabels = new();

		private bool _suppressEvents;
		private ThemeColors _theme;

		public PictureAndSoundForm(
			PictureAdjustments initialPicture,
			EqualizerSettings initialEqualizer,
			IReadOnlyList<EqualizerPresetInfo> presets,
			ThemeColors theme,
			Action<PictureAdjustments> onPictureChanged,
			Action<EqualizerSettings> onEqualizerChanged,
			SubtitleLook? initialSubtitleLook = null,
			Action<SubtitleLook>? onSubtitleLookChanged = null)
		{
			_picture = (initialPicture ?? new PictureAdjustments()).CloneSanitized();
			_equalizer = (initialEqualizer ?? new EqualizerSettings()).CloneSanitized();
			_presets = presets ?? Array.Empty<EqualizerPresetInfo>();
			_onPictureChanged = onPictureChanged ?? (_ => { });
			_onEqualizerChanged = onEqualizerChanged ?? (_ => { });
			_subtitleLook = initialSubtitleLook ?? new SubtitleLook();
			_onSubtitleLookChanged = onSubtitleLookChanged ?? (_ => { });

			var title = UiStrings.Get("PicSound_Title");
			Text = title;
			AccessibleName = title;
			FormBorderStyle = FormBorderStyle.FixedDialog;
			MaximizeBox = false;
			MinimizeBox = false;
			ShowInTaskbar = false;
			StartPosition = FormStartPosition.CenterParent;
			KeyPreview = true;
			Padding = new Padding(12);
			UiTextScale.ApplyToDialog(this);

			var rootLayout = new TableLayoutPanel
			{
				Dock = DockStyle.Fill,
				ColumnCount = 1,
				RowCount = 4,
				Margin = Padding.Empty,
				Padding = Padding.Empty,
				AutoSize = false
			};
			rootLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
			rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			rootLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
			rootLayout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

			// --- Picture group ---
			_pictureGroup = new GroupBox
			{
				Text = UiStrings.Get("PicSound_PictureGroup"),
				AccessibleName = UiStrings.Get("PicSound_PictureGroup"),
				Dock = DockStyle.Fill,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				Padding = new Padding(10, 6, 10, 10),
				Margin = new Padding(0, 0, 0, 8)
			};

			var picLayout = new TableLayoutPanel
			{
				Dock = DockStyle.Fill,
				ColumnCount = 3,
				RowCount = 5,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				Margin = Padding.Empty
			};
			picLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
			picLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
			picLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

			(_brightnessBar, _brightnessValueLabel) = CreatePictureRow(picLayout, 0, UiStrings.Get("PicSound_BrightnessLabel"), UiStrings.Get("PicSound_BrightnessAcc"), 0, 200, 100);
			(_contrastBar, _contrastValueLabel) = CreatePictureRow(picLayout, 1, UiStrings.Get("PicSound_ContrastLabel"), UiStrings.Get("PicSound_ContrastAcc"), 0, 200, 100);
			(_saturationBar, _saturationValueLabel) = CreatePictureRow(picLayout, 2, UiStrings.Get("PicSound_SaturationLabel"), UiStrings.Get("PicSound_SaturationAcc"), 0, 300, 100);
			(_gammaBar, _gammaValueLabel) = CreatePictureRow(picLayout, 3, UiStrings.Get("PicSound_GammaLabel"), UiStrings.Get("PicSound_GammaAcc"), 10, 300, 100);

			var cropRow = new FlowLayoutPanel
			{
				Dock = DockStyle.Fill,
				FlowDirection = FlowDirection.LeftToRight,
				WrapContents = true,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				Margin = new Padding(0, 6, 0, 2)
			};

			var cropLabel = new Label
			{
				Text = UiStrings.Get("PicSound_CropLabel"),
				AutoSize = true,
				TextAlign = ContentAlignment.MiddleLeft,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 5, 6, 3)
			};
			_staticLabels.Add(cropLabel);

			_cropComboBox = new ComboBox
			{
				DropDownStyle = ComboBoxStyle.DropDownList,
				AccessibleName = UiStrings.Get("PicSound_CropAcc"),
				TabStop = true,
				Margin = new Padding(0, 2, 16, 2)
			};
			foreach (var cropPreset in VideoCropPresets.All)
			{
				_cropComboBox.Items.Add(VideoCropPresets.ToLabel(cropPreset));
			}
			_cropComboBox.Width = MeasureComboWidth(_cropComboBox, 130);
			_cropComboBox.SelectedIndexChanged += (_, __) => OnPictureBarChanged();

			_zoomToFillCheckBox = new CheckBox
			{
				Text = UiStrings.Get("PicSound_ZoomLabel"),
				AccessibleName = UiStrings.Get("PicSound_ZoomAcc"),
				AutoSize = true,
				TabStop = true,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 4, 18, 2)
			};
			_zoomToFillCheckBox.CheckedChanged += (_, __) => OnPictureBarChanged();

			var deinterlaceLabel = new Label
			{
				Text = UiStrings.Get("PicSound_DeinterlaceLabel"),
				AutoSize = true,
				TextAlign = ContentAlignment.MiddleLeft,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 5, 6, 3)
			};
			_staticLabels.Add(deinterlaceLabel);

			_deinterlaceComboBox = new ComboBox
			{
				DropDownStyle = ComboBoxStyle.DropDownList,
				AccessibleName = UiStrings.Get("PicSound_DeinterlaceAcc"),
				TabStop = true,
				Margin = new Padding(0, 2, 0, 2)
			};
			foreach (var mode in VideoDeinterlaceModes.All)
			{
				_deinterlaceComboBox.Items.Add(VideoDeinterlaceModes.ToLabel(mode));
			}
			_deinterlaceComboBox.Width = MeasureComboWidth(_deinterlaceComboBox, 140);
			_deinterlaceComboBox.SelectedIndexChanged += (_, __) => OnPictureBarChanged();

			cropRow.Controls.AddRange(new Control[] { cropLabel, _cropComboBox, _zoomToFillCheckBox, deinterlaceLabel, _deinterlaceComboBox });
			picLayout.Controls.Add(cropRow, 0, 4);
			picLayout.SetColumnSpan(cropRow, 3);
			_pictureGroup.Controls.Add(picLayout);

			// --- Subtitle group ---
			_subtitleGroup = new GroupBox
			{
				Text = UiStrings.Get("PicSound_SubtitleGroup"),
				AccessibleName = UiStrings.Get("PicSound_SubtitleGroup"),
				Dock = DockStyle.Fill,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				Padding = new Padding(10, 6, 10, 10),
				Margin = new Padding(0, 0, 0, 8)
			};
			var subtitleRow = new FlowLayoutPanel
			{
				Dock = DockStyle.Fill,
				FlowDirection = FlowDirection.LeftToRight,
				WrapContents = true,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				Margin = Padding.Empty
			};
			_subtitleSizeBar = new TrackBar
			{
				// In steps of 10%.
				Minimum = SubtitleLook.MinSizePercent / 10,
				Maximum = SubtitleLook.MaxSizePercent / 10,
				TickFrequency = 5,
				SmallChange = 1,
				LargeChange = 5,
				AutoSize = false,
				Size = new Size(180, 28),
				AccessibleName = UiStrings.Get("PicSound_SubtitleSizeAcc"),
				TabStop = true,
				Margin = new Padding(0, 0, 6, 0)
			};
			_subtitleSizeBar.ValueChanged += (_, __) => OnSubtitleControlChanged();
			_subtitleSizeValueLabel = new Label
			{
				AutoSize = false,
				Size = new Size(TextRenderer.MeasureText("300%", Font).Width + 10, Math.Max(22, Font.Height + 6)),
				TextAlign = ContentAlignment.MiddleLeft,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 4, 10, 2)
			};
			_subtitleColorComboBox = CreateSubtitleCombo("PicSound_SubtitleColorAcc", Enum.GetValues<SubtitleColor>().Select(SubtitleLook.ToLabel));
			_subtitleBackgroundComboBox = CreateSubtitleCombo("PicSound_SubtitleBackgroundAcc", Enum.GetValues<SubtitleBackground>().Select(SubtitleLook.ToLabel));
			// It tells which subtitles do not follow, so it belongs to each of the three controls for a screen reader too.
			var subtitleHint = CreateSubtitleLabel("PicSound_SubtitleHint", new Padding(0, 4, 0, 0));
			foreach (var control in new Control[] { _subtitleSizeBar, _subtitleColorComboBox, _subtitleBackgroundComboBox })
			{
				control.AccessibleDescription = subtitleHint.Text;
				control.QueryAccessibilityHelp += (_, e) => e.HelpString = subtitleHint.Text;
			}
			subtitleRow.Controls.AddRange(new Control[]
			{
				CreateSubtitleLabel("PicSound_SubtitleSizeLabel", new Padding(0, 5, 6, 3)), _subtitleSizeBar, _subtitleSizeValueLabel,
				CreateSubtitleLabel("PicSound_SubtitleColorLabel", new Padding(0, 5, 6, 3)), _subtitleColorComboBox,
				CreateSubtitleLabel("PicSound_SubtitleBackgroundLabel", new Padding(0, 5, 6, 3)), _subtitleBackgroundComboBox,
				subtitleHint
			});
			_subtitleGroup.Controls.Add(subtitleRow);

			// --- Equalizer group ---
			_equalizerGroup = new GroupBox
			{
				Text = UiStrings.Get("PicSound_EqGroup"),
				AccessibleName = UiStrings.Get("PicSound_EqGroup"),
				Dock = DockStyle.Fill,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				Padding = new Padding(10, 6, 10, 10),
				Margin = new Padding(0, 0, 0, 8)
			};

			var eqRoot = new TableLayoutPanel
			{
				Dock = DockStyle.Fill,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				ColumnCount = 1,
				RowCount = 2,
				Margin = Padding.Empty
			};
			eqRoot.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
			eqRoot.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			eqRoot.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

			var eqTopRow = new FlowLayoutPanel
			{
				Dock = DockStyle.Fill,
				FlowDirection = FlowDirection.LeftToRight,
				WrapContents = true,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				Margin = new Padding(0, 2, 0, 8)
			};

			_eqEnabledCheckBox = new CheckBox
			{
				Text = UiStrings.Get("PicSound_EqEnableLabel"),
				AccessibleName = UiStrings.Get("PicSound_EqEnableAcc"),
				AutoSize = true,
				TabStop = true,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 4, 16, 2)
			};
			_eqEnabledCheckBox.CheckedChanged += (_, __) => OnEqualizerControlChanged(clearPreset: false);

			var presetLabel = new Label
			{
				Text = UiStrings.Get("PicSound_PresetLabel"),
				AutoSize = true,
				TextAlign = ContentAlignment.MiddleLeft,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 5, 6, 3)
			};
			_staticLabels.Add(presetLabel);

			_presetComboBox = new ComboBox
			{
				DropDownStyle = ComboBoxStyle.DropDownList,
				AccessibleName = UiStrings.Get("PicSound_PresetAcc"),
				TabStop = true,
				Margin = new Padding(0, 2, 16, 2)
			};
			_presetComboBox.Items.Add(UiStrings.Get("PicSound_PresetCustom"));
			foreach (var preset in _presets)
			{
				_presetComboBox.Items.Add(preset.Name);
			}
			int presetMeasuredWidth = MeasureComboWidth(_presetComboBox, 160);
			_presetComboBox.Width = Math.Min(presetMeasuredWidth, 210);
			_presetComboBox.DropDownWidth = presetMeasuredWidth;
			_presetComboBox.SelectedIndexChanged += OnPresetSelectedIndexChanged;

			var preampTitle = new Label
			{
				Text = UiStrings.Get("PicSound_PreampLabel"),
				AutoSize = true,
				TextAlign = ContentAlignment.MiddleLeft,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 5, 6, 3)
			};
			_staticLabels.Add(preampTitle);

			_preampBar = new TrackBar
			{
				Minimum = -200,
				Maximum = 200,
				TickFrequency = 50,
				SmallChange = 5,
				LargeChange = 20,
				AutoSize = false,
				Size = new Size(140, 28),
				AccessibleName = UiStrings.Get("PicSound_PreampAcc"),
				TabStop = true,
				Margin = new Padding(0, 0, 6, 0)
			};
			_preampBar.ValueChanged += (_, __) => OnEqualizerControlChanged(clearPreset: true);

			_preampValueLabel = new Label
			{
				AutoSize = false,
				Size = new Size(Math.Max(70, TextRenderer.MeasureText("-20.0 dB", Font).Width + 10), Math.Max(22, Font.Height + 6)),
				TextAlign = ContentAlignment.MiddleRight,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 4, 0, 2)
			};

			eqTopRow.Controls.AddRange(new Control[] { _eqEnabledCheckBox, presetLabel, _presetComboBox, preampTitle, _preampBar, _preampValueLabel });

			int bandLabelH = Math.Max(20, Font.Height + 6);
			int barMinH = 84;
			var bandsTable = new TableLayoutPanel
			{
				Dock = DockStyle.Fill,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				ColumnCount = EqualizerSettings.BandCount,
				RowCount = 3,
				MinimumSize = new Size(0, (bandLabelH * 2) + barMinH + 16),
				Margin = Padding.Empty
			};
			bandsTable.RowStyles.Add(new RowStyle(SizeType.AutoSize));
			bandsTable.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
			bandsTable.RowStyles.Add(new RowStyle(SizeType.AutoSize));

			for (int i = 0; i < EqualizerSettings.BandCount; i++)
			{
				bandsTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / EqualizerSettings.BandCount));
				string freqLabel = EqualizerSettings.StandardBandLabels[i];

				var topLabel = new Label
				{
					Text = freqLabel,
					Dock = DockStyle.Fill,
					AutoSize = false,
					Height = bandLabelH,
					TextAlign = ContentAlignment.MiddleCenter,
					Margin = Padding.Empty
				};
				_staticLabels.Add(topLabel);
				bandsTable.Controls.Add(topLabel, i, 0);

				var bar = new TrackBar
				{
					Orientation = Orientation.Vertical,
					Minimum = -200,
					Maximum = 200,
					TickFrequency = 50,
					TickStyle = TickStyle.Both,
					SmallChange = 5,
					LargeChange = 20,
					AutoSize = false,
					Size = new Size(34, 120),
					MinimumSize = new Size(34, 72),
					Anchor = AnchorStyles.Top | AnchorStyles.Bottom,
					AccessibleName = UiStrings.Format("PicSound_EqBandAcc", freqLabel),
					TabStop = true,
					Margin = new Padding(0, 2, 0, 2)
				};
				bar.ValueChanged += (_, __) => OnEqualizerControlChanged(clearPreset: true);
				_bandBars[i] = bar;
				bandsTable.Controls.Add(bar, i, 1);

				var dbLabel = new Label
				{
					Dock = DockStyle.Fill,
					AutoSize = false,
					Height = bandLabelH,
					TextAlign = ContentAlignment.MiddleCenter,
					Margin = Padding.Empty
				};
				_bandValueLabels[i] = dbLabel;
				bandsTable.Controls.Add(dbLabel, i, 2);
			}

			eqRoot.Controls.Add(eqTopRow, 0, 0);
			eqRoot.Controls.Add(bandsTable, 0, 1);
			_equalizerGroup.Controls.Add(eqRoot);

			// --- Bottom button row ---
			var buttonRow = new FlowLayoutPanel
			{
				Dock = DockStyle.Fill,
				FlowDirection = FlowDirection.RightToLeft,
				WrapContents = false,
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				Margin = Padding.Empty,
				Padding = new Padding(0, 2, 0, 0)
			};

			_closeButton = new Button
			{
				Text = UiStrings.Get("Common_CloseMnemonic"),
				AccessibleName = UiStrings.Get("Common_Close"),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(96, 30),
				Padding = new Padding(10, 2, 10, 2),
				FlatStyle = FlatStyle.Flat,
				DialogResult = DialogResult.OK,
				TabStop = true,
				Margin = new Padding(8, 0, 0, 0)
			};
			_closeButton.Click += (_, __) => Close();

			_resetButton = new Button
			{
				Text = UiStrings.Get("Common_ResetMnemonic"),
				AccessibleName = UiStrings.Get("PicSound_ResetAcc"),
				AutoSize = true,
				AutoSizeMode = AutoSizeMode.GrowAndShrink,
				MinimumSize = new Size(96, 30),
				Padding = new Padding(10, 2, 10, 2),
				FlatStyle = FlatStyle.Flat,
				TabStop = true,
				Margin = Padding.Empty
			};
			_resetButton.Click += (_, __) => ResetAll();

			buttonRow.Controls.Add(_closeButton);
			buttonRow.Controls.Add(_resetButton);

			rootLayout.Controls.Add(_pictureGroup, 0, 0);
			rootLayout.Controls.Add(_subtitleGroup, 0, 1);
			rootLayout.Controls.Add(_equalizerGroup, 0, 2);
			rootLayout.Controls.Add(buttonRow, 0, 3);
			Controls.Add(rootLayout);

			AcceptButton = _closeButton;
			CancelButton = _closeButton;
			KeyDown += (_, e) =>
			{
				if (e.KeyCode == Keys.Escape)
				{
					e.Handled = true;
					Close();
				}
			};

			SyncControlsFromModels();
			ApplyTheme(theme);

			int maxWorkingWidth = Math.Max(780, (Screen.PrimaryScreen?.WorkingArea.Width ?? 1280) - 48);
			int maxWorkingHeight = Math.Max(560, (Screen.PrimaryScreen?.WorkingArea.Height ?? 768) - 48);
			int minEqBandsWidth = EqualizerSettings.BandCount *
				(Math.Max(TextRenderer.MeasureText("-20.0 dB", Font).Width, TextRenderer.MeasureText("16 kHz", Font).Width) + 10) + 64;
			int requiredWidth = Math.Max(
				780,
				Math.Max(
					minEqBandsWidth,
					Math.Max(cropRow.GetPreferredSize(Size.Empty).Width, eqTopRow.GetPreferredSize(Size.Empty).Width) + 64));
			int titleMin = Math.Max(
				TextRenderer.MeasureText(_pictureGroup.Text, _pictureGroup.Font).Width + 48,
				TextRenderer.MeasureText(_equalizerGroup.Text, _equalizerGroup.Font).Width + 48);
			int targetWidth = Math.Min(Math.Max(requiredWidth, titleMin), maxWorkingWidth);
			subtitleHint.MaximumSize = new Size(targetWidth - 64, 0);
			ClientSize = new Size(targetWidth, 560);
			PerformLayout();
			int preferredHeight = rootLayout.GetPreferredSize(new Size(Math.Max(1, targetWidth - Padding.Horizontal), 0)).Height + Padding.Vertical;
			if (preferredHeight > maxWorkingHeight)
			{
				// Prevent TableLayoutPanel from crushing equalizer sliders into the bottom button row on short screens.
				rootLayout.Dock = DockStyle.Top;
				rootLayout.AutoSize = true;
				rootLayout.AutoSizeMode = AutoSizeMode.GrowAndShrink;
				rootLayout.RowStyles[2] = new RowStyle(SizeType.AutoSize);
				AutoScroll = true;
			}
			ClientSize = new Size(targetWidth, Math.Clamp(Math.Max(560, preferredHeight), 560, maxWorkingHeight));
		}

		private int MeasureComboWidth(ComboBox combo, int minWidth)
		{
			int maxW = minWidth;
			foreach (var item in combo.Items)
			{
				var text = item?.ToString() ?? string.Empty;
				var measured = TextRenderer.MeasureText(text, combo.Font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width + 36;
				if (measured > maxW) maxW = measured;
			}
			return maxW;
		}

		internal TrackBar SubtitleSizeBarForTests => _subtitleSizeBar;
		internal ComboBox SubtitleColorComboForTests => _subtitleColorComboBox;
		internal ComboBox SubtitleBackgroundComboForTests => _subtitleBackgroundComboBox;
		internal TrackBar BrightnessBarForTests => _brightnessBar;
		internal TrackBar ContrastBarForTests => _contrastBar;
		internal TrackBar SaturationBarForTests => _saturationBar;
		internal TrackBar GammaBarForTests => _gammaBar;
		internal ComboBox CropPresetComboForTests => _cropComboBox;
		internal CheckBox ZoomToFillCheckBoxForTests => _zoomToFillCheckBox;
		internal ComboBox DeinterlaceComboForTests => _deinterlaceComboBox;
		internal CheckBox EqualizerEnableCheckBoxForTests => _eqEnabledCheckBox;
		internal ComboBox EqualizerPresetComboForTests => _presetComboBox;
		internal TrackBar PreampBarForTests => _preampBar;
		internal IReadOnlyList<TrackBar> EqualizerBandBarsForTests => _bandBars;
		internal Button ResetButtonForTests => _resetButton;
		internal Button CloseButtonForTests => _closeButton;
		internal ThemeColors ActiveThemeColorsForTests => _theme;

		public PictureAdjustments CurrentPicture => _picture.CloneSanitized();
		public EqualizerSettings CurrentEqualizer => _equalizer.CloneSanitized();

		private Label CreateSubtitleLabel(string key, Padding margin)
		{
			var label = new Label { Text = UiStrings.Get(key), AutoSize = true, TextAlign = ContentAlignment.MiddleLeft, Anchor = AnchorStyles.Left, Margin = margin };
			_staticLabels.Add(label);
			return label;
		}

		private ComboBox CreateSubtitleCombo(string accessibleNameKey, IEnumerable<string> labels)
		{
			// With the font of the dialog from the start, because the panel keeps the first height.
			var combo = new ComboBox { Font = Font, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = UiStrings.Get(accessibleNameKey), TabStop = true, Margin = new Padding(0, 2, 16, 2) };
			combo.Items.AddRange(labels.ToArray<object>());
			combo.Width = MeasureComboWidth(combo, 100);
			combo.SelectedIndexChanged += (_, __) => OnSubtitleControlChanged();
			return combo;
		}

		private void OnSubtitleControlChanged()
		{
			if (_suppressEvents) return;
			_subtitleLook = new SubtitleLook
			{
				SizePercent = _subtitleSizeBar.Value * 10,
				Color = (SubtitleColor)_subtitleColorComboBox.SelectedIndex,
				Background = (SubtitleBackground)_subtitleBackgroundComboBox.SelectedIndex
			};
			UpdateSubtitleLabel();
			_onSubtitleLookChanged(_subtitleLook);
		}

		private void UpdateSubtitleLabel() => _subtitleSizeValueLabel.Text = string.Create(CultureInfo.CurrentCulture, $"{_subtitleSizeBar.Value * 10}%");

		private (TrackBar Bar, Label ValueLabel) CreatePictureRow(
			TableLayoutPanel table,
			int rowIndex,
			string labelText,
			string accessibleName,
			int min,
			int max,
			int defaultValue)
		{
			table.RowStyles.Add(new RowStyle(SizeType.AutoSize));

			var label = new Label
			{
				Text = labelText,
				AutoSize = true,
				TextAlign = ContentAlignment.MiddleLeft,
				Anchor = AnchorStyles.Left,
				Margin = new Padding(0, 6, 8, 4)
			};
			_staticLabels.Add(label);
			table.Controls.Add(label, 0, rowIndex);

			var bar = new TrackBar
			{
				Minimum = min,
				Maximum = max,
				Value = defaultValue,
				TickFrequency = 25,
				SmallChange = 5,
				LargeChange = 25,
				AutoSize = false,
				Dock = DockStyle.Fill,
				Height = 28,
				AccessibleName = accessibleName,
				TabStop = true,
				Margin = new Padding(0, 2, 8, 2)
			};
			bar.ValueChanged += (_, __) => OnPictureBarChanged();
			table.Controls.Add(bar, 1, rowIndex);

			var valueLabel = new Label
			{
				AutoSize = false,
				Size = new Size(Math.Max(58, TextRenderer.MeasureText("300%", Font).Width + 10), Math.Max(22, Font.Height + 6)),
				TextAlign = ContentAlignment.MiddleRight,
				Anchor = AnchorStyles.Right,
				Margin = new Padding(0, 6, 0, 4)
			};
			table.Controls.Add(valueLabel, 2, rowIndex);
			return (bar, valueLabel);
		}

		private void SyncControlsFromModels()
		{
			_suppressEvents = true;
			try
			{
				_brightnessBar.Value = Math.Clamp((int)MathF.Round(_picture.Brightness * 100f), _brightnessBar.Minimum, _brightnessBar.Maximum);
				_contrastBar.Value = Math.Clamp((int)MathF.Round(_picture.Contrast * 100f), _contrastBar.Minimum, _contrastBar.Maximum);
				_saturationBar.Value = Math.Clamp((int)MathF.Round(_picture.Saturation * 100f), _saturationBar.Minimum, _saturationBar.Maximum);
				_gammaBar.Value = Math.Clamp((int)MathF.Round(_picture.Gamma * 100f), _gammaBar.Minimum, _gammaBar.Maximum);
				int cropIndex = 0;
				for (int i = 0; i < VideoCropPresets.All.Count; i++)
				{
					if (VideoCropPresets.All[i] == _picture.CropPreset)
					{
						cropIndex = i;
						break;
					}
				}
				_cropComboBox.SelectedIndex = cropIndex;
				_zoomToFillCheckBox.Checked = _picture.ZoomToFill;
				int deintIndex = 0;
				for (int i = 0; i < VideoDeinterlaceModes.All.Count; i++)
				{
					if (VideoDeinterlaceModes.All[i] == _picture.DeinterlaceMode)
					{
						deintIndex = i;
						break;
					}
				}
				_deinterlaceComboBox.SelectedIndex = deintIndex;
				UpdatePictureLabels();

				_subtitleSizeBar.Value = _subtitleLook.SizePercent / 10;
				_subtitleColorComboBox.SelectedIndex = (int)_subtitleLook.Color;
				_subtitleBackgroundComboBox.SelectedIndex = (int)_subtitleLook.Background;
				UpdateSubtitleLabel();

				_eqEnabledCheckBox.Checked = _equalizer.Enabled;
				int presetIndex = 0;
				if (!string.IsNullOrWhiteSpace(_equalizer.PresetName))
				{
					for (int i = 0; i < _presets.Count; i++)
					{
						if (string.Equals(_presets[i].Name, _equalizer.PresetName, StringComparison.OrdinalIgnoreCase))
						{
							presetIndex = i + 1;
							break;
						}
					}
				}
				_presetComboBox.SelectedIndex = presetIndex;

				_preampBar.Value = Math.Clamp((int)MathF.Round(_equalizer.PreampDb * 10f), _preampBar.Minimum, _preampBar.Maximum);
				for (int i = 0; i < EqualizerSettings.BandCount; i++)
				{
					_bandBars[i].Value = Math.Clamp((int)MathF.Round(_equalizer.BandGainsDb[i] * 10f), _bandBars[i].Minimum, _bandBars[i].Maximum);
				}
				UpdateEqualizerLabels();
			}
			finally
			{
				_suppressEvents = false;
			}
		}

		private void OnPictureBarChanged()
		{
			if (_suppressEvents) return;
			_picture.Brightness = _brightnessBar.Value / 100f;
			_picture.Contrast = _contrastBar.Value / 100f;
			_picture.Saturation = _saturationBar.Value / 100f;
			_picture.Gamma = _gammaBar.Value / 100f;
			int cropIdx = _cropComboBox.SelectedIndex;
			_picture.CropPreset = cropIdx >= 0 && cropIdx < VideoCropPresets.All.Count
				? VideoCropPresets.All[cropIdx]
				: VideoCropPreset.None;
			_picture.ZoomToFill = _zoomToFillCheckBox.Checked;
			int deintIdx = _deinterlaceComboBox.SelectedIndex;
			_picture.DeinterlaceMode = deintIdx >= 0 && deintIdx < VideoDeinterlaceModes.All.Count
				? VideoDeinterlaceModes.All[deintIdx]
				: VideoDeinterlaceMode.Off;
			_picture.Sanitize();
			UpdatePictureLabels();
			_onPictureChanged(_picture.CloneSanitized());
		}

		private void OnPresetSelectedIndexChanged(object? sender, EventArgs e)
		{
			if (_suppressEvents) return;
			int idx = _presetComboBox.SelectedIndex;
			if (idx <= 0 || idx - 1 >= _presets.Count)
			{
				_equalizer.PresetName = string.Empty;
				_onEqualizerChanged(_equalizer.CloneSanitized());
				return;
			}

			var preset = _presets[idx - 1];
			_suppressEvents = true;
			try
			{
				_equalizer.Enabled = true;
				_equalizer.PresetName = preset.Name;
				_equalizer.PreampDb = preset.PreampDb;
				Array.Copy(preset.BandGainsDb, _equalizer.BandGainsDb, Math.Min(EqualizerSettings.BandCount, preset.BandGainsDb.Length));
				_equalizer.Sanitize();

				_eqEnabledCheckBox.Checked = true;
				_preampBar.Value = Math.Clamp((int)MathF.Round(_equalizer.PreampDb * 10f), _preampBar.Minimum, _preampBar.Maximum);
				for (int i = 0; i < EqualizerSettings.BandCount; i++)
				{
					_bandBars[i].Value = Math.Clamp((int)MathF.Round(_equalizer.BandGainsDb[i] * 10f), _bandBars[i].Minimum, _bandBars[i].Maximum);
				}
				UpdateEqualizerLabels();
			}
			finally
			{
				_suppressEvents = false;
			}
			_onEqualizerChanged(_equalizer.CloneSanitized());
		}

		private void OnEqualizerControlChanged(bool clearPreset)
		{
			if (_suppressEvents) return;
			_equalizer.Enabled = _eqEnabledCheckBox.Checked;
			_equalizer.PreampDb = _preampBar.Value / 10f;
			for (int i = 0; i < EqualizerSettings.BandCount; i++)
			{
				_equalizer.BandGainsDb[i] = _bandBars[i].Value / 10f;
			}
			if (clearPreset)
			{
				_equalizer.PresetName = string.Empty;
				_suppressEvents = true;
				try
				{
					if (_presetComboBox.SelectedIndex != 0) _presetComboBox.SelectedIndex = 0;
				}
				finally
				{
					_suppressEvents = false;
				}
			}
			_equalizer.Sanitize();
			UpdateEqualizerLabels();
			_onEqualizerChanged(_equalizer.CloneSanitized());
		}

		internal void ResetAll()
		{
			_picture.Reset();
			_equalizer.Reset();
			_subtitleLook = new SubtitleLook();
			SyncControlsFromModels();
			_onPictureChanged(_picture.CloneSanitized());
			_onEqualizerChanged(_equalizer.CloneSanitized());
			_onSubtitleLookChanged(_subtitleLook);
		}

		private void UpdatePictureLabels()
		{
			_brightnessValueLabel.Text = _picture.Brightness.ToString("0.00", CultureInfo.CurrentCulture);
			_contrastValueLabel.Text = _picture.Contrast.ToString("0.00", CultureInfo.CurrentCulture);
			_saturationValueLabel.Text = _picture.Saturation.ToString("0.00", CultureInfo.CurrentCulture);
			_gammaValueLabel.Text = _picture.Gamma.ToString("0.00", CultureInfo.CurrentCulture);
		}

		private void UpdateEqualizerLabels()
		{
			_preampValueLabel.Text = string.Format(CultureInfo.CurrentCulture, "{0:+0.0;-0.0;0.0} dB", _equalizer.PreampDb);
			for (int i = 0; i < EqualizerSettings.BandCount; i++)
			{
				_bandValueLabels[i].Text = string.Format(CultureInfo.CurrentCulture, "{0:+0.0;-0.0;0.0}", _equalizer.BandGainsDb[i]);
			}
		}

		public void ApplyTheme(ThemeColors theme)
		{
			_theme = theme;
			WindowTheming.ApplyTitleBar(this, theme);
			BackColor = theme.Background;
			ForeColor = theme.Foreground;

			_pictureGroup.BackColor = theme.Background;
			_pictureGroup.ForeColor = theme.Foreground;
			_subtitleGroup.BackColor = theme.Background;
			_subtitleGroup.ForeColor = theme.Foreground;
			_equalizerGroup.BackColor = theme.Background;
			_equalizerGroup.ForeColor = theme.Foreground;

			foreach (var lbl in _staticLabels)
			{
				lbl.BackColor = theme.Background;
				lbl.ForeColor = theme.Foreground;
			}
			foreach (var lbl in new[] { _brightnessValueLabel, _contrastValueLabel, _saturationValueLabel, _gammaValueLabel, _subtitleSizeValueLabel, _preampValueLabel }.Concat(_bandValueLabels))
			{
				lbl.BackColor = theme.Background;
				lbl.ForeColor = theme.Foreground;
			}

			_zoomToFillCheckBox.BackColor = theme.Background;
			_zoomToFillCheckBox.ForeColor = theme.Foreground;
			_eqEnabledCheckBox.BackColor = theme.Background;
			_eqEnabledCheckBox.ForeColor = theme.Foreground;

			var combos = new[] { _cropComboBox, _deinterlaceComboBox, _subtitleColorComboBox, _subtitleBackgroundComboBox, _presetComboBox };
			foreach (var combo in combos)
			{
				combo.BackColor = theme.InputBackground;
				combo.ForeColor = theme.Foreground;
			}
			var borderColor = WindowTheming.GetInputBorderColor(theme);
			if (_comboBorders.Count == 0)
			{
				foreach (var combo in combos) _comboBorders.Add(new WindowTheming.ThemedComboBoxBorder(combo, borderColor));
			}
			else
			{
				foreach (var border in _comboBorders)
				{
					border.SetBorderColor(borderColor);
				}
			}

			foreach (var bar in new[] { _brightnessBar, _contrastBar, _saturationBar, _gammaBar, _subtitleSizeBar, _preampBar }.Concat(_bandBars))
			{
				WindowTheming.ApplyTrackBar(bar, theme);
			}

			foreach (var btn in new[] { _resetButton, _closeButton })
			{
				btn.BackColor = theme.ControlBackground;
				btn.ForeColor = theme.ButtonForeground;
				btn.FlatAppearance.BorderColor = theme.Border;
				btn.FlatAppearance.MouseOverBackColor = theme.IsHighContrast ? theme.Highlight : ThemeManager.Blend(theme.ControlBackground, theme.Accent, 0.2f);
			}
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
			{
				foreach (var border in _comboBorders)
				{
					border.Dispose();
				}
				_comboBorders.Clear();
			}
			base.Dispose(disposing);
		}
	}
}
