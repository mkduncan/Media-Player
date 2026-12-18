using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

namespace MediaPlayer
{
	internal sealed class PictureAndSoundForm : Form, IThemeAwareForm
	{
		private readonly PictureAdjustments _picture;
		private readonly EqualizerSettings _equalizer;
		private readonly IReadOnlyList<EqualizerPresetInfo> _presets;
		private readonly Action<PictureAdjustments> _onPictureChanged;
		private readonly Action<EqualizerSettings> _onEqualizerChanged;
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
			Action<EqualizerSettings> onEqualizerChanged)
		{
			_picture = (initialPicture ?? new PictureAdjustments()).CloneSanitized();
			_equalizer = (initialEqualizer ?? new EqualizerSettings()).CloneSanitized();
			_presets = presets ?? Array.Empty<EqualizerPresetInfo>();
			_onPictureChanged = onPictureChanged ?? (_ => { });
			_onEqualizerChanged = onEqualizerChanged ?? (_ => { });

			Text = "Picture & Sound";
			AccessibleName = "Picture & Sound";
			FormBorderStyle = FormBorderStyle.FixedDialog;
			MaximizeBox = false;
			MinimizeBox = false;
			ShowInTaskbar = false;
			StartPosition = FormStartPosition.CenterParent;
			ClientSize = new Size(760, 560);
			KeyPreview = true;

			_pictureGroup = new GroupBox
			{
				Text = "Picture",
				Location = new Point(14, 12),
				Size = new Size(732, 208),
				AccessibleName = "Picture"
			};

			(_brightnessBar, _brightnessValueLabel) = CreatePictureRow(_pictureGroup, "&Brightness:", "Brightness", 26, 0, 200, 100);
			(_contrastBar, _contrastValueLabel) = CreatePictureRow(_pictureGroup, "&Contrast:", "Contrast", 60, 0, 200, 100);
			(_saturationBar, _saturationValueLabel) = CreatePictureRow(_pictureGroup, "&Saturation:", "Saturation", 94, 0, 300, 100);
			(_gammaBar, _gammaValueLabel) = CreatePictureRow(_pictureGroup, "&Gamma:", "Gamma", 128, 10, 300, 100);

			var cropLabel = new Label
			{
				Text = "Cr&op:",
				Location = new Point(14, 169),
				Size = new Size(92, 22),
				TextAlign = ContentAlignment.MiddleLeft
			};
			_staticLabels.Add(cropLabel);
			_pictureGroup.Controls.Add(cropLabel);

			_cropComboBox = new ComboBox
			{
				DropDownStyle = ComboBoxStyle.DropDownList,
				Location = new Point(110, 166),
				Size = new Size(160, 24),
				AccessibleName = "Crop preset",
				TabStop = true
			};
			foreach (var cropPreset in VideoCropPresets.All)
			{
				_cropComboBox.Items.Add(VideoCropPresets.ToLabel(cropPreset));
			}
			_cropComboBox.SelectedIndexChanged += (_, __) => OnPictureBarChanged();
			_pictureGroup.Controls.Add(_cropComboBox);

			_zoomToFillCheckBox = new CheckBox
			{
				Text = "&Zoom to fill",
				AccessibleName = "Zoom to fill",
				Location = new Point(296, 168),
				AutoSize = true,
				TabStop = true
			};
			_zoomToFillCheckBox.CheckedChanged += (_, __) => OnPictureBarChanged();
			_pictureGroup.Controls.Add(_zoomToFillCheckBox);

			var deinterlaceLabel = new Label
			{
				Text = "De&interlace:",
				Location = new Point(414, 169),
				Size = new Size(84, 22),
				TextAlign = ContentAlignment.MiddleRight
			};
			_staticLabels.Add(deinterlaceLabel);
			_pictureGroup.Controls.Add(deinterlaceLabel);

			_deinterlaceComboBox = new ComboBox
			{
				DropDownStyle = ComboBoxStyle.DropDownList,
				Location = new Point(502, 166),
				Size = new Size(148, 24),
				AccessibleName = "Deinterlace mode",
				TabStop = true
			};
			foreach (var mode in VideoDeinterlaceModes.All)
			{
				_deinterlaceComboBox.Items.Add(VideoDeinterlaceModes.ToLabel(mode));
			}
			_deinterlaceComboBox.SelectedIndexChanged += (_, __) => OnPictureBarChanged();
			_pictureGroup.Controls.Add(_deinterlaceComboBox);

			_equalizerGroup = new GroupBox
			{
				Text = "10-Band Equalizer",
				Location = new Point(14, 228),
				Size = new Size(732, 276),
				AccessibleName = "10-Band Equalizer"
			};

			_eqEnabledCheckBox = new CheckBox
			{
				Text = "&Enable Equalizer",
				AccessibleName = "Enable Equalizer",
				Location = new Point(14, 24),
				AutoSize = true,
				TabStop = true
			};
			_eqEnabledCheckBox.CheckedChanged += (_, __) => OnEqualizerControlChanged(clearPreset: false);
			_equalizerGroup.Controls.Add(_eqEnabledCheckBox);

			var presetLabel = new Label
			{
				Text = "&Preset:",
				Location = new Point(165, 27),
				Size = new Size(56, 20),
				TextAlign = ContentAlignment.MiddleRight
			};
			_staticLabels.Add(presetLabel);
			_equalizerGroup.Controls.Add(presetLabel);

			_presetComboBox = new ComboBox
			{
				DropDownStyle = ComboBoxStyle.DropDownList,
				Location = new Point(226, 23),
				Size = new Size(190, 24),
				AccessibleName = "Equalizer preset",
				TabStop = true
			};
			_presetComboBox.Items.Add("Custom");
			foreach (var preset in _presets)
			{
				_presetComboBox.Items.Add(preset.Name);
			}
			_presetComboBox.SelectedIndexChanged += OnPresetSelectedIndexChanged;
			_equalizerGroup.Controls.Add(_presetComboBox);

			var preampTitle = new Label
			{
				Text = "Pre&amp:",
				Location = new Point(430, 27),
				Size = new Size(64, 20),
				TextAlign = ContentAlignment.MiddleRight
			};
			_staticLabels.Add(preampTitle);
			_equalizerGroup.Controls.Add(preampTitle);

			_preampBar = new TrackBar
			{
				Minimum = -200,
				Maximum = 200,
				TickFrequency = 50,
				SmallChange = 5,
				LargeChange = 20,
				AutoSize = false,
				Location = new Point(498, 22),
				Size = new Size(155, 28),
				AccessibleName = "Equalizer preamp",
				TabStop = true
			};
			_preampBar.ValueChanged += (_, __) => OnEqualizerControlChanged(clearPreset: true);
			_equalizerGroup.Controls.Add(_preampBar);

			_preampValueLabel = new Label
			{
				Location = new Point(656, 26),
				Size = new Size(66, 20),
				TextAlign = ContentAlignment.MiddleRight
			};
			_equalizerGroup.Controls.Add(_preampValueLabel);

			int startX = 24;
			int columnStep = 69;
			for (int i = 0; i < EqualizerSettings.BandCount; i++)
			{
				string freqLabel = EqualizerSettings.StandardBandLabels[i];
				int x = startX + i * columnStep;

				var topLabel = new Label
				{
					Text = freqLabel,
					Location = new Point(x, 62),
					Size = new Size(62, 18),
					TextAlign = ContentAlignment.MiddleCenter
				};
				_staticLabels.Add(topLabel);
				_equalizerGroup.Controls.Add(topLabel);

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
					Location = new Point(x + 15, 82),
					Size = new Size(34, 160),
					AccessibleName = $"Equalizer {freqLabel}",
					TabStop = true
				};
				bar.ValueChanged += (_, __) => OnEqualizerControlChanged(clearPreset: true);
				_bandBars[i] = bar;
				_equalizerGroup.Controls.Add(bar);

				var dbLabel = new Label
				{
					Location = new Point(x, 245),
					Size = new Size(62, 18),
					TextAlign = ContentAlignment.MiddleCenter
				};
				_bandValueLabels[i] = dbLabel;
				_equalizerGroup.Controls.Add(dbLabel);
			}

			_resetButton = new Button
			{
				Text = "&Reset",
				AccessibleName = "Reset Picture and Sound",
				Location = new Point(544, 516),
				Size = new Size(96, 30),
				FlatStyle = FlatStyle.Flat,
				TabStop = true
			};
			_resetButton.Click += (_, __) => ResetAll();

			_closeButton = new Button
			{
				Text = "&Close",
				AccessibleName = "Close",
				Location = new Point(650, 516),
				Size = new Size(96, 30),
				FlatStyle = FlatStyle.Flat,
				DialogResult = DialogResult.OK,
				TabStop = true
			};
			_closeButton.Click += (_, __) => Close();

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

			Controls.Add(_pictureGroup);
			Controls.Add(_equalizerGroup);
			Controls.Add(_resetButton);
			Controls.Add(_closeButton);

			SyncControlsFromModels();
			ApplyTheme(theme);
		}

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

		private (TrackBar Bar, Label ValueLabel) CreatePictureRow(
			GroupBox group,
			string labelText,
			string accessibleName,
			int y,
			int min,
			int max,
			int defaultValue)
		{
			var label = new Label
			{
				Text = labelText,
				Location = new Point(14, y + 3),
				Size = new Size(92, 22),
				TextAlign = ContentAlignment.MiddleLeft
			};
			_staticLabels.Add(label);
			group.Controls.Add(label);

			var bar = new TrackBar
			{
				Minimum = min,
				Maximum = max,
				Value = defaultValue,
				TickFrequency = 25,
				SmallChange = 5,
				LargeChange = 25,
				AutoSize = false,
				Location = new Point(110, y),
				Size = new Size(540, 28),
				AccessibleName = accessibleName,
				TabStop = true
			};
			bar.ValueChanged += (_, __) => OnPictureBarChanged();
			group.Controls.Add(bar);

			var valueLabel = new Label
			{
				Location = new Point(656, y + 3),
				Size = new Size(64, 22),
				TextAlign = ContentAlignment.MiddleRight
			};
			group.Controls.Add(valueLabel);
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
			SyncControlsFromModels();
			_onPictureChanged(_picture.CloneSanitized());
			_onEqualizerChanged(_equalizer.CloneSanitized());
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
			_equalizerGroup.BackColor = theme.Background;
			_equalizerGroup.ForeColor = theme.Foreground;

			foreach (var lbl in _staticLabels)
			{
				lbl.BackColor = theme.Background;
				lbl.ForeColor = theme.Foreground;
			}
			foreach (var lbl in new[] { _brightnessValueLabel, _contrastValueLabel, _saturationValueLabel, _gammaValueLabel, _preampValueLabel }.Concat(_bandValueLabels))
			{
				lbl.BackColor = theme.Background;
				lbl.ForeColor = theme.Foreground;
			}

			_zoomToFillCheckBox.BackColor = theme.Background;
			_zoomToFillCheckBox.ForeColor = theme.Foreground;
			_eqEnabledCheckBox.BackColor = theme.Background;
			_eqEnabledCheckBox.ForeColor = theme.Foreground;

			_cropComboBox.BackColor = theme.InputBackground;
			_cropComboBox.ForeColor = theme.Foreground;
			_deinterlaceComboBox.BackColor = theme.InputBackground;
			_deinterlaceComboBox.ForeColor = theme.Foreground;
			_presetComboBox.BackColor = theme.InputBackground;
			_presetComboBox.ForeColor = theme.Foreground;
			var borderColor = WindowTheming.GetInputBorderColor(theme);
			if (_comboBorders.Count == 0)
			{
				_comboBorders.Add(new WindowTheming.ThemedComboBoxBorder(_cropComboBox, borderColor));
				_comboBorders.Add(new WindowTheming.ThemedComboBoxBorder(_deinterlaceComboBox, borderColor));
				_comboBorders.Add(new WindowTheming.ThemedComboBoxBorder(_presetComboBox, borderColor));
			}
			else
			{
				foreach (var border in _comboBorders)
				{
					border.SetBorderColor(borderColor);
				}
			}

			foreach (var bar in new[] { _brightnessBar, _contrastBar, _saturationBar, _gammaBar, _preampBar }.Concat(_bandBars))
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
