using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using System.Xml.Linq;
using MediaPlayer;
using MediaPlayer.Resources;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class LocalizationAndPseudoLocaleTests
	{
		private static string FindRepoRoot()
		{
			var dir = new DirectoryInfo(AppContext.BaseDirectory);
			while (dir != null)
			{
				if (File.Exists(Path.Combine(dir.FullName, "MediaPlayer.sln")))
				{
					return dir.FullName;
				}
				dir = dir.Parent;
			}
			throw new DirectoryNotFoundException("Could not locate repository root.");
		}

		private static Dictionary<string, string> LoadResxEntries(string resxPath)
		{
			var doc = XDocument.Load(resxPath, LoadOptions.PreserveWhitespace);
			var entries = new Dictionary<string, string>(StringComparer.Ordinal);
			foreach (var data in doc.Root!.Elements("data"))
			{
				var name = (string?)data.Attribute("name");
				var value = data.Element("value")?.Value;
				if (!string.IsNullOrEmpty(name))
				{
					entries[name] = value ?? string.Empty;
				}
			}
			return entries;
		}

		private static bool IsPseudoLocalized(string? text)
		{
			if (string.IsNullOrWhiteSpace(text)) return false;
			if (!text.StartsWith('[') || !text.EndsWith(']')) return false;
			return text.Any(c => c >= '\u00C0' && c <= '\u024F');
		}

		[Fact]
		public void StringsResx_ContainsAllReferencedKeys_WithNoMissingOrEmptyValues_AndMatchesPseudoScript()
		{
			var repoRoot = FindRepoRoot();
			var resxPath = Path.Combine(repoRoot, "src", "MediaPlayer", "Resources", "Strings.resx");
			var psScript = Path.Combine(repoRoot, "tools", "New-PseudoLocaleResx.ps1");
			Assert.True(File.Exists(resxPath));
			Assert.True(File.Exists(psScript));

			var neutral = LoadResxEntries(resxPath);
			Assert.True(neutral.Count >= 400, $"Expected >= 400 neutral resource entries, got {neutral.Count}.");
			Assert.All(neutral, kv => Assert.False(string.IsNullOrEmpty(kv.Value), $"Empty resource value for '{kv.Key}'."));

			// Every UiStrings.Get / UiStrings.Format literal key must exist in Strings.resx
			var referenced = new HashSet<string>(StringComparer.Ordinal);
			var keyRegex = new Regex(@"UiStrings\.(?:Get|Format)\(\s*""([^""]+)""", RegexOptions.Compiled);
			foreach (var csFile in Directory.EnumerateFiles(Path.Combine(repoRoot, "src", "MediaPlayer"), "*.cs", SearchOption.AllDirectories))
			{
				var content = File.ReadAllText(csFile);
				foreach (Match m in keyRegex.Matches(content))
				{
					referenced.Add(m.Groups[1].Value);
				}
			}

			var missing = referenced.Where(k => !neutral.ContainsKey(k)).OrderBy(k => k).ToList();
			Assert.True(missing.Count == 0, $"Missing Strings.resx keys: {string.Join(", ", missing)}");

			// Validate PseudoLocalizer preserves tokens and matches PowerShell generator verbatim on every entry
			Assert.Equal(string.Empty, PseudoLocalizer.Transform(string.Empty));
			Assert.Equal(string.Empty, PseudoLocalizer.Transform(null));
			var tokenSample = PseudoLocalizer.Transform("A&B && {0:N0} %LocalAppData%\nNext");
			Assert.StartsWith("[", tokenSample);
			Assert.EndsWith("]", tokenSample);
			Assert.Contains("{0:N0}", tokenSample);
			Assert.Contains("%LocalAppData%", tokenSample);
			Assert.Contains("&&", tokenSample);
			Assert.Contains("\n", tokenSample);

			var tempOut = Path.Combine(Path.GetTempPath(), $"mp_pseudo_{Guid.NewGuid():N}.resx");
			try
			{
				var psi = new ProcessStartInfo
				{
					FileName = "powershell.exe",
					UseShellExecute = false,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					CreateNoWindow = true
				};
				psi.ArgumentList.Add("-NoProfile");
				psi.ArgumentList.Add("-ExecutionPolicy");
				psi.ArgumentList.Add("Bypass");
				psi.ArgumentList.Add("-File");
				psi.ArgumentList.Add(psScript);
				psi.ArgumentList.Add("-InputResx");
				psi.ArgumentList.Add(resxPath);
				psi.ArgumentList.Add("-OutputResx");
				psi.ArgumentList.Add(tempOut);

				using var proc = Process.Start(psi)!;
				var stdout = proc.StandardOutput.ReadToEnd();
				var stderr = proc.StandardError.ReadToEnd();
				Assert.True(proc.WaitForExit(30_000), "New-PseudoLocaleResx.ps1 timed out.");
				Assert.True(proc.ExitCode == 0, $"New-PseudoLocaleResx.ps1 failed ({proc.ExitCode}): {stderr} {stdout}");

				var generated = LoadResxEntries(tempOut);
				Assert.Equal(neutral.Count, generated.Count);
				foreach (var (k, v) in neutral)
				{
					var expected = PseudoLocalizer.Transform(v);
					Assert.Equal(expected, generated[k]);
					Assert.StartsWith("[", generated[k]);
					Assert.EndsWith("]", generated[k]);
					Assert.Contains('\u00B7', generated[k]);
					if (v.Any(c => PseudoLocalizer.MapChar(c) != c))
					{
						Assert.True(IsPseudoLocalized(generated[k]), $"Entry '{k}' did not pseudo-localize: '{generated[k]}'");
					}
					Assert.True(generated[k].Length > v.Length, $"Entry '{k}' was not lengthened: '{v}' -> '{generated[k]}'");
				}
			}
			finally
			{
				try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
			}
		}

		[Fact]
		public void UiLocalization_DefaultAndEnvOverride_WorkCleanly()
		{
			var prev = CultureInfo.CurrentUICulture;
			var prevDefault = CultureInfo.DefaultThreadCurrentUICulture;
			try
			{
				var qps = UiLocalization.Initialize("qps-ploc");
				Assert.NotNull(qps);
				Assert.Equal("qps-ploc", qps!.Name, ignoreCase: true);
				Assert.Null(UiLocalization.Initialize("not-a-real-culture-xyz-999"));
			}
			finally
			{
				CultureInfo.CurrentUICulture = prev;
				CultureInfo.DefaultThreadCurrentUICulture = prevDefault;
			}
		}

		[Fact]
		public void PseudoLocale_AllShortcutsAndDialogs_ArePseudoLocalized_WithoutClippingOrOverlap()
		{
			var repoRoot = FindRepoRoot();
			var resxPath = Path.Combine(repoRoot, "src", "MediaPlayer", "Resources", "Strings.resx");
			var neutral = LoadResxEntries(resxPath);
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_pseudo_ui_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);

			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				using var resOverride = UiStrings.OverrideResolverForTests(key =>
					neutral.TryGetValue(key, out var val) ? PseudoLocalizer.Transform(val) : key);

				// All 40 keyboard shortcuts must have pseudo-localized group and action strings
				var shortcuts = MainForm.KeyboardShortcuts;
				Assert.Equal(40, shortcuts.Count);
				Assert.All(shortcuts, s =>
				{
					Assert.True(IsPseudoLocalized(s.Group), $"Shortcut group not pseudo-localized: '{s.Group}'");
					Assert.True(IsPseudoLocalized(s.Action), $"Shortcut action not pseudo-localized: '{s.Action}'");
				});

				StaTestHelper.Run(() =>
				{
					var theme = ThemeManager.GetThemeColors(UITheme.ModernDark);
					var presets = new List<EqualizerPresetInfo>
					{
						new(0, "Flat", 0f, new float[EqualizerSettings.BandCount]),
						new(1, "Classical", 0f, new float[EqualizerSettings.BandCount]),
						new(2, "Large Hall", 0f, new float[EqualizerSettings.BandCount])
					};

					using (var picDlg = new PictureAndSoundForm(new(), new(), presets, theme, _ => { }, _ => { }))
					{
						picDlg.Show();
						Application.DoEvents();
						Assert.True(IsPseudoLocalized(picDlg.Text), $"Picture & Sound title not pseudo-localized: '{picDlg.Text}'");
						Assert.True(IsPseudoLocalized(picDlg.BrightnessBarForTests.AccessibleName));
						Assert.True(IsPseudoLocalized(picDlg.CropPresetComboForTests.AccessibleName));
						Assert.True(IsPseudoLocalized(picDlg.ZoomToFillCheckBoxForTests.AccessibleName));
						Assert.True(IsPseudoLocalized(picDlg.DeinterlaceComboForTests.AccessibleName));
						Assert.True(IsPseudoLocalized(picDlg.ResetButtonForTests.AccessibleName));
						Assert.True(IsPseudoLocalized(picDlg.CloseButtonForTests.AccessibleName));
						AssertNoClippingOrOverlap(picDlg, "PictureAndSoundForm");
					}

					using (var scDlg = MainForm.CreateKeyboardShortcutsDialog(theme))
					{
						scDlg.Show();
						Application.DoEvents();
						Assert.True(IsPseudoLocalized(scDlg.Text), $"KeyboardShortcuts title not pseudo-localized: '{scDlg.Text}'");
						var lv = FindDescendant<ListView>(scDlg);
						Assert.NotNull(lv);
						Assert.Equal(2, lv!.Columns.Count);
						Assert.True(IsPseudoLocalized(lv.Columns[0].Text));
						Assert.True(IsPseudoLocalized(lv.Columns[1].Text));
						int actionRows = 0;
						foreach (ListViewItem item in lv.Items)
						{
							if (ReferenceEquals(item.Tag, "group"))
							{
								Assert.True(IsPseudoLocalized(item.SubItems[0].Text));
								continue;
							}
							actionRows++;
							var actionText = item.SubItems[1].Text;
							Assert.True(IsPseudoLocalized(actionText), $"Shortcut row not pseudo-localized: '{actionText}'");
							int measured = TextRenderer.MeasureText(actionText, lv.Font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
							Assert.True(measured <= lv.Columns[1].Width,
								$"Shortcut action clipped ({measured}px > {lv.Columns[1].Width}px): '{actionText}'");
						}
						Assert.Equal(40, actionRows);
					}

					using (var db = new PlaylistDatabase(Path.Combine(tempDir, "playlist.db")))
					{
						using (var bmDlg = new ManageBookmarksForm(db, Path.Combine(tempDir, "v.mkv"), theme, _ => System.Threading.Tasks.Task.CompletedTask))
						{
							bmDlg.Show();
							Application.DoEvents();
							Assert.True(IsPseudoLocalized(bmDlg.Text));
							AssertNoClippingOrOverlap(bmDlg, "ManageBookmarksForm");
						}
						using (var subjDlg = new ManageFaceSubjectsForm(db, theme))
						{
							subjDlg.Show();
							Application.DoEvents();
							Assert.True(IsPseudoLocalized(subjDlg.Text));
							AssertNoClippingOrOverlap(subjDlg, "ManageFaceSubjectsForm");
						}
					}

					using (var sfDlg = new SubtitleFoldersForm(Array.Empty<string>(), theme))
					{
						sfDlg.Show();
						Application.DoEvents();
						Assert.True(IsPseudoLocalized(sfDlg.Text));
						AssertNoClippingOrOverlap(sfDlg, "SubtitleFoldersForm");
					}

					using (var viewerDlg = new DatabaseViewerForm(theme))
					{
						viewerDlg.Show();
						Application.DoEvents();
						Assert.True(IsPseudoLocalized(viewerDlg.Text));
						AssertNoClippingOrOverlap(viewerDlg, "DatabaseViewerForm");
					}

					using (var backend = new FakePlaybackBackend())
					using (var main = new MainForm())
					{
						main.InitializeForTestsWithBackend(backend);
						main.Show();
						Application.DoEvents();
						Assert.True(IsPseudoLocalized(main.Text), $"MainForm title not pseudo-localized: '{main.Text}'");
						Assert.True(IsPseudoLocalized(main.PlayPauseButtonForTests.AccessibleName));
						Assert.True(IsPseudoLocalized(main.VolumeTrackBarForTests.AccessibleName));
						Assert.True(IsPseudoLocalized(main.SeekBarForTests.AccessibleName));
						Assert.True(IsPseudoLocalized(main.PlaylistViewForTests.AccessibleName));
						Assert.True(IsPseudoLocalized(main.VolumeTrackBarForTests.AccessibleDescription));
						Assert.All(PlaylistColumns.GetSpecs(false), spec =>
							Assert.True(IsPseudoLocalized(spec.Header), $"Column header not pseudo-localized: '{spec.Header}'"));
					}
				});
			}
			finally
			{
				Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		private static T? FindDescendant<T>(Control root) where T : Control
		{
			foreach (Control child in root.Controls)
			{
				if (child is T match) return match;
				var nested = FindDescendant<T>(child);
				if (nested != null) return nested;
			}
			return null;
		}

		private static void AssertNoClippingOrOverlap(Control root, string formName)
		{
			void CheckContainer(Control parent)
			{
				var visible = parent.Controls.Cast<Control>()
					.Where(c => c.Visible && c.Width > 0 && c.Height > 0 && c is not GroupBox)
					.ToList();

				for (int i = 0; i < visible.Count; i++)
				{
					var a = visible[i];
					if (a is Button or CheckBox)
					{
						var text = StripSingleMnemonic(a.Text);
						if (!string.IsNullOrWhiteSpace(text))
						{
							var measured = TextRenderer.MeasureText(text, a.Font, Size.Empty, TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
							Assert.True(measured <= a.Width, $"{formName}: {a.GetType().Name} '{text}' clipped ({measured}px > {a.Width}px).");
						}
					}
					else if (a is Label lbl && !lbl.AutoEllipsis && !string.IsNullOrWhiteSpace(lbl.Text))
					{
						var text = StripSingleMnemonic(lbl.Text);
						var flags = lbl.AutoSize ? (TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix) : (TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix);
						var measured = TextRenderer.MeasureText(text, lbl.Font, lbl.AutoSize ? new Size(Math.Max(1, lbl.MaximumSize.Width > 0 ? lbl.MaximumSize.Width : lbl.Width), int.MaxValue) : Size.Empty, flags);
						Assert.True(measured.Width <= lbl.Width + 2 && measured.Height <= lbl.Height + 2,
							$"{formName}: Label '{text}' clipped ({measured.Width}x{measured.Height} > {lbl.Width}x{lbl.Height}).");
					}

					for (int j = i + 1; j < visible.Count; j++)
					{
						var b = visible[j];
						var inter = Rectangle.Intersect(a.Bounds, b.Bounds);
						if (inter.Width > 1 && inter.Height > 1)
						{
							Assert.Fail($"{formName}: Sibling controls overlap: {a.GetType().Name}('{a.Text}' {a.Bounds}) and {b.GetType().Name}('{b.Text}' {b.Bounds}).");
						}
					}
				}

				foreach (Control child in parent.Controls)
				{
					if (child.Visible && child.HasChildren)
					{
						CheckContainer(child);
					}
				}
			}

			CheckContainer(root);
		}

		private static string StripSingleMnemonic(string text)
		{
			if (string.IsNullOrEmpty(text)) return string.Empty;
			return Regex.Replace(text.Replace("&&", "\x01"), "&(.)", "$1").Replace("\x01", "&");
		}
	}
}
