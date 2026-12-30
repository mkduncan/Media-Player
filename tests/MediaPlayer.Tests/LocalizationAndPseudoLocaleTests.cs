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
using MediaPlayer.FaceAnalysis;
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

		private static ManagePlayNextQueueForm CreateQueueDialog(ThemeColors theme) => new(
			() => new[] { (@"C:\v\a.mp4", "alpha.mp4"), (@"C:\v\b.mp4", "beta.mp4"), (@"C:\v\c.mp4", "gamma.mp4") },
			(_, _) => true,
			_ => true,
			() => { },
			_ => System.Threading.Tasks.Task.CompletedTask,
			theme);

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

				// All 51 keyboard shortcuts must have pseudo-localized group and action strings
				var shortcuts = MainForm.KeyboardShortcuts;
				Assert.Equal(51, shortcuts.Count);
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
						Assert.Equal(51, actionRows);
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
						using (var findBmDlg = new FindBookmarksForm(db, theme, _ => System.Threading.Tasks.Task.FromResult(true)))
						{
							findBmDlg.Show();
							Application.DoEvents();
							Assert.True(IsPseudoLocalized(findBmDlg.Text));
							AssertNoClippingOrOverlap(findBmDlg, "FindBookmarksForm");
						}
						using (var findSubDlg = new FindSubtitlesForm(
							_ => System.Threading.Tasks.Task.FromResult(new FindSubtitlesForm.Choice(new[] { new SubtitleSource("a", null, 1, "subrip"), new SubtitleSource("b", null, 2, "subrip") }, 0)),
							(_, _) => System.Threading.Tasks.Task.FromResult(new SubtitleReading(new SubtitleLineList(new[] { new SubtitleLine(1_000, "One line") }, true), SubtitleProblem.None)),
							() => 0, _ => { }, 0, theme))
						{
							findSubDlg.Show();
							Application.DoEvents();
							Assert.True(IsPseudoLocalized(findSubDlg.Text));
							AssertNoClippingOrOverlap(findSubDlg, "FindSubtitlesForm");
						}
						using (var relinkDlg = new RelinkMovedFolderForm(db, Array.Empty<string>(), theme, (_, __) => System.Threading.Tasks.Task.FromResult(default(FolderRelinkResult))))
						{
							relinkDlg.Show();
							Application.DoEvents();
							Assert.True(IsPseudoLocalized(relinkDlg.Text));
							AssertNoClippingOrOverlap(relinkDlg, "RelinkMovedFolderForm");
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

					using (var watchedDlg = new WatchedFoldersForm(Array.Empty<string>(), watchAddedFolders: false, theme))
					{
						watchedDlg.Show();
						Application.DoEvents();
						Assert.True(IsPseudoLocalized(watchedDlg.Text));
						AssertNoClippingOrOverlap(watchedDlg, "WatchedFoldersForm");
					}

					using (var viewerDlg = new DatabaseViewerForm(theme))
					{
						viewerDlg.Show();
						Application.DoEvents();
						Assert.True(IsPseudoLocalized(viewerDlg.Text));
						AssertNoClippingOrOverlap(viewerDlg, "DatabaseViewerForm");
					}

					using (var pnDlg = CreateQueueDialog(theme))
					{
						pnDlg.Show();
						Application.DoEvents();
						Assert.True(IsPseudoLocalized(pnDlg.Text));
						AssertNoClippingOrOverlap(pnDlg, "ManagePlayNextQueueForm");
					}

					var sampleClipPlan = new ClipKeyframePlan(
						SourceFilePath: Path.Combine(tempDir, "sample.avi"),
						RequestedStartMs: 5_200,
						RequestedEndMs: 12_400,
						ActualStartMs: 4_004,
						ActualStartSeconds: 4.004,
						FrameDurationMs: 33.37,
						HasExactKeyframeInfo: true,
						OutputExtension: ".mkv",
						ContainerChanged: true,
						Probe: null);
					SaveClipForm CreateSaveClipDialog(ClipKeyframePlan? plan) => new(
						plan,
						new List<ClipToSave> { new(sampleClipPlan, false), new(sampleClipPlan, true) },
						theme,
						(_, _) => System.Threading.Tasks.Task.FromResult<ClipExportResult?>(null),
						(_, _) => System.Threading.Tasks.Task.FromResult<ClipListResult?>(null),
						() => { });
					using (var clipDlg = CreateSaveClipDialog(sampleClipPlan))
					{
						clipDlg.Show();
						Application.DoEvents();
						Assert.True(IsPseudoLocalized(clipDlg.Text));
						Assert.True(IsPseudoLocalized(clipDlg.ExactStartCheckBoxForTests.AccessibleName));
						AssertNoClippingOrOverlap(clipDlg, "SaveClipForm");
					}
					using (var clipListDlg = CreateSaveClipDialog(null))
					{
						clipListDlg.Show();
						Application.DoEvents();
						AssertNoClippingOrOverlap(clipListDlg, "SaveClipForm without a range");
					}

					// Full 150% text-size pseudo-locale clipping & overlap pass across all dialogs and playlist font.
					using (UiTextScale.OverrideForTests(150))
					{
						using (var picDlg150 = new PictureAndSoundForm(new(), new(), presets, theme, _ => { }, _ => { }))
						{
							picDlg150.Show();
							Application.DoEvents();
							AssertNoClippingOrOverlap(picDlg150, "PictureAndSoundForm@150");
						}
						using (var scDlg150 = MainForm.CreateKeyboardShortcutsDialog(theme))
						{
							scDlg150.Show();
							Application.DoEvents();
							AssertNoClippingOrOverlap(scDlg150, "KeyboardShortcutsForm@150");
						}
						using (var gtDlg150 = new GoToTimeForm(5_000, 120_000, theme))
						{
							gtDlg150.Show();
							Application.DoEvents();
							AssertNoClippingOrOverlap(gtDlg150, "GoToTimeForm@150");
						}
						using (var db150 = new PlaylistDatabase(Path.Combine(tempDir, "playlist150.db")))
						{
							using (var bmDlg150 = new ManageBookmarksForm(db150, Path.Combine(tempDir, "v.mkv"), theme, _ => System.Threading.Tasks.Task.CompletedTask))
							{
								bmDlg150.Show();
								Application.DoEvents();
								AssertNoClippingOrOverlap(bmDlg150, "ManageBookmarksForm@150");
							}
							using (var findBmDlg150 = new FindBookmarksForm(db150, theme, _ => System.Threading.Tasks.Task.FromResult(true)))
							{
								findBmDlg150.Show();
								Application.DoEvents();
								AssertNoClippingOrOverlap(findBmDlg150, "FindBookmarksForm@150");
							}
							using (var findSubDlg150 = new FindSubtitlesForm(
								_ => System.Threading.Tasks.Task.FromResult(new FindSubtitlesForm.Choice(new[] { new SubtitleSource("a", null, 1, "subrip"), new SubtitleSource("b", null, 2, "subrip") }, 0)),
								(_, _) => System.Threading.Tasks.Task.FromResult(new SubtitleReading(new SubtitleLineList(new[] { new SubtitleLine(1_000, "One line") }, true), SubtitleProblem.None)),
								() => 0, _ => { }, 0, theme))
							{
								findSubDlg150.Show();
								Application.DoEvents();
								AssertNoClippingOrOverlap(findSubDlg150, "FindSubtitlesForm@150");
							}
							using (var relinkDlg150 = new RelinkMovedFolderForm(db150, Array.Empty<string>(), theme, (_, __) => System.Threading.Tasks.Task.FromResult(default(FolderRelinkResult))))
							{
								relinkDlg150.Show();
								Application.DoEvents();
								AssertNoClippingOrOverlap(relinkDlg150, "RelinkMovedFolderForm@150");
							}
							using (var subjDlg150 = new ManageFaceSubjectsForm(db150, theme))
							{
								subjDlg150.Show();
								Application.DoEvents();
								AssertNoClippingOrOverlap(subjDlg150, "ManageFaceSubjectsForm@150");
							}
						}
						using (var pnDlg150 = CreateQueueDialog(theme))
						{
							pnDlg150.Show();
							Application.DoEvents();
							AssertNoClippingOrOverlap(pnDlg150, "ManagePlayNextQueueForm@150");
						}
						using (var clipDlg150 = CreateSaveClipDialog(sampleClipPlan))
						{
							clipDlg150.Show();
							Application.DoEvents();
							AssertNoClippingOrOverlap(clipDlg150, "SaveClipForm@150");
						}
						using (var sfDlg150 = new SubtitleFoldersForm(Array.Empty<string>(), theme))
						{
							sfDlg150.Show();
							Application.DoEvents();
							AssertNoClippingOrOverlap(sfDlg150, "SubtitleFoldersForm@150");
						}
						using (var watchedDlg150 = new WatchedFoldersForm(Array.Empty<string>(), watchAddedFolders: false, theme))
						{
							watchedDlg150.Show();
							Application.DoEvents();
							AssertNoClippingOrOverlap(watchedDlg150, "WatchedFoldersForm@150");
						}
						using (var viewerDlg150 = new DatabaseViewerForm(theme))
						{
							viewerDlg150.Show();
							Application.DoEvents();
							AssertNoClippingOrOverlap(viewerDlg150, "DatabaseViewerForm@150");
						}
					}

					using (var backend = new FakePlaybackBackend())
					using (var main = new MainForm())
					{
						main.InitializeForTestsWithBackend(backend);
						main.Show();
						Application.DoEvents();
						float basePlaylistFont = main.PlaylistViewForTests.Font.Size;
						try
						{
							main.SetTextSizePercentForTests(150);
							Assert.InRange(main.PlaylistViewForTests.Font.Size, basePlaylistFont * 1.48f, basePlaylistFont * 1.52f);
						}
						finally
						{
							UiTextScale.SetCurrentPercent(UiTextScale.DefaultPercent);
						}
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

		internal static readonly IReadOnlyDictionary<string, string> GuardFileExceptions =
			new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
			{
				["src/MediaPlayer/Resources/PseudoLocalizer.cs"] = "Test-only qps-ploc character transformation table; never runs in release builds.",
				["src/MediaPlayer/Resources/UiStrings.cs"] = "Resource lookup wrapper for Strings.resx; contains no user-visible literal copy."
			};

		[Fact]
		public void Forms_ContainNoHardcodedUserVisibleLiterals()
		{
			var repoRoot = FindRepoRoot();
			var srcRoot = Path.Combine(repoRoot, "src", "MediaPlayer");
			var violations = new List<string>();

			foreach (var exempted in GuardFileExceptions.Keys)
			{
				var full = Path.Combine(repoRoot, exempted.Replace('/', Path.DirectorySeparatorChar));
				Assert.True(File.Exists(full), $"Guard exception file does not exist: {exempted}");
			}

			var allSourceFiles = Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
				.Where(f =>
				{
					var norm = f.Replace('\\', '/');
					return !norm.Contains("/bin/", StringComparison.OrdinalIgnoreCase) &&
						!norm.Contains("/obj/", StringComparison.OrdinalIgnoreCase);
				})
				.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
				.ToList();
			Assert.True(allSourceFiles.Count >= 80, $"Expected recursive scan under src/MediaPlayer to cover >= 80 files, found {allSourceFiles.Count}.");

			foreach (var file in allSourceFiles)
			{
				var rel = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
				if (GuardFileExceptions.ContainsKey(rel)) continue;
				bool isUiFile = rel.StartsWith("src/MediaPlayer/UI/", StringComparison.OrdinalIgnoreCase) &&
					rel.IndexOf('/', "src/MediaPlayer/UI/".Length) < 0;
				violations.AddRange(UiLiteralStringGuard.FindViolations(File.ReadAllText(file), rel, scanAllFormMultiWord: isUiFile));
			}

			Assert.True(
				violations.Count == 0,
				$"Found {violations.Count} hardcoded user-visible literal(s):{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
		}

		[Fact]
		public void FormsLiteralGuard_RejectsPlantedUserVisibleLiterals()
		{
			var planted = new[]
			{
				("couldnt_play", "SetStatus($\"Couldn't play {name}\");", true),
				("bg_progress", "progress.Report(new BackgroundWorkProgress(0, 1, \"Scanning files...\"));", true),
				("status_text", "_statusLabel.Text = \"Ready\";", true),
				("msgbox", "MessageBox.Show(this, \"Something failed\", \"Error\");", true),
				("const_notice", "const string notice = \"Live capture blank notice\";", true),
				("menu_item", "var item = new ToolStripMenuItem(\"Open\");", true),
				("scan_progress", "progress?.Report(new ScanProgress(ScanStatus.Probing, 1, 2, 0, \"Probing media\", path));", false),
				("face_summary_return", "internal static string BuildSummaryLine(int c)\n{\n\treturn \"No faces detected\";\n}", false),
				("face_summary_part", "internal static string BuildSummaryLine(int c)\n{\n\tparts.Add($\"Ages: {{ {vals} }}\");\n}", false),
				("face_meta_return", "public static string GetSubjectsDisplay(VideoFileInfo f)\n{\n\treturn \"0 subjects\";\n}", false),
				("playlist_throw", "throw new FileNotFoundException(\"Playlist file not found.\", filePath);", false),
				("playlist_size_throw", "throw new InvalidDataException($\"The playlist is {mb} MB; too large.\");", false),
				("playlist_wrapped_throw", "throw WithLocalizedUserMessage(new InvalidDataException(\"Raw too large\"), \"Raw too large\");", false),
				("previously_unlisted_bg", "progress.Report(new BackgroundWorkProgress(0, 1, \"Queued work item\"));", false),
				("raw_scan_ex_message", "progress?.Report(new ScanProgress(ScanStatus.Error, 1, 2, 0, ex.Message, path));", false),
				("raw_probe_ex_message", "info.ProbeErrorMessage = lastEx?.Message ?? \"FFProbe failed\";", false),
				("form_msgbox_ex", "catch (Exception ex) { MessageBox.Show(this, UiStrings.Format(\"Key\", ex.Message)); }", true),
				("form_multiline_msgbox_ex", "catch (IOException ioFailure)\n{\n\tMessageBox.Show(\n\t\tthis,\n\t\tioFailure.Message);\n}", true),
				("form_errors_add_ex", "catch (Exception ex) { errors.Add(UiStrings.Format(\"Face_ClearPlaylistDbError\", ex.Message)); }", true),
				("form_status_format_ex", "catch (Exception ex) { SetStatus(UiStrings.Format(\"Face_ScanFailed\", ex.Message)); }", true),
				("nonform_export_ex", "catch (IOException ex) { return new BookmarkChapterExportResult(false, null, 0, UiStrings.Format(\"Status_ExportChaptersFailed\", ex.Message)); }", false),
				("direct_stderr_ui", "return new BookmarkChapterExportResult(false, null, 0, UiStrings.Format(\"Status_ExportChaptersFailed\", result.StandardError));", false),
				("indirect_stderr_ui", "var detail = result.StandardError.Trim();\nreturn new BookmarkChapterExportResult(false, null, 0, UiStrings.Format(\"Status_ExportChaptersFailed\", detail));", false)
			};

			foreach (var (name, snippet, scanAll) in planted)
			{
				var targetName = name.StartsWith("playlist_", StringComparison.Ordinal)
					? "src/MediaPlayer/Playlist/PlaylistFiles.cs"
					: name == "previously_unlisted_bg"
						? "src/MediaPlayer/Infrastructure/BackgroundWorkCoordinator.cs"
						: $"{name}.cs";
				var hits = UiLiteralStringGuard.FindViolations(snippet, targetName, scanAll);
				Assert.True(hits.Count > 0, $"Expected guard to reject planted literal '{name}': {snippet}");
			}

			var clean = string.Join("\n", new[]
			{
				"SetStatus(UiStrings.Get(\"Common_Ready\"));",
				"Logger.Log(",
				"\tLogger.Level.Warning,",
				"\t\"Restored face-analysis switches were suspended\");",
				"_preampValueLabel.Text = string.Format(CultureInfo.CurrentCulture, \"{0:+0.0;-0.0;0.0} dB\", 0f);",
				"UiHelpers.SafeInvoke(this, () => SetStatus(UiStrings.Get(\"Common_Ready\")), \"StatusContext Name\");",
				"catch (Exception ex) { Logger.Log(Logger.Level.Warning, $\"Single-line log: {ex.Message}\"); }",
				"catch (Exception ex) { Logger.Log(\n\tLogger.Level.Error,\n\t$\"Multi-line log: {ex.Message}\"); }"
			});
			Assert.Empty(UiLiteralStringGuard.FindViolations(clean, "clean.cs", scanAllFormMultiWord: true));
		}

		[Fact]
		public void PseudoLocale_StatusAndProgressMessages_ArePseudoLocalized()
		{
			var repoRoot = FindRepoRoot();
			var resxPath = Path.Combine(repoRoot, "src", "MediaPlayer", "Resources", "Strings.resx");
			var neutral = LoadResxEntries(resxPath);
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_pseudo_status_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);

			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				using var resOverride = UiStrings.OverrideResolverForTests(key =>
					neutral.TryGetValue(key, out var val) ? PseudoLocalizer.Transform(val) : key);

				var samples = new[]
				{
					UiStrings.Format("Status_CouldNotPlay", "clip.mp4"),
					UiStrings.Format("Status_CouldNotPlaySkipping", "clip.mp4"),
					UiStrings.Get("Progress_ScanningFiles"),
					UiStrings.Get("Progress_ScanningFolderZero"),
					UiStrings.Format("Progress_ScanningFolderCount", 42),
					UiStrings.Format("Progress_ScanCount", UiStrings.Get("Scan_ProbingMedia"), 1, 5),
					UiStrings.Format("Progress_LoadingThumbnails", 2, 10),
					MainForm.BuildFaceScanCompletionMessage(
						new PlaylistFaceScanSummary(TotalVideos: 3, ScannedCount: 2, SkippedCount: 1, FailedCount: 0, MissingCount: 0, TotalUniqueSubjects: 2),
						new FaceScanOptions(true, true))
				};
				foreach (var s in samples)
				{
					Assert.True(IsPseudoLocalized(s), $"Status/progress message not pseudo-localized: '{s}'");
				}
				Assert.DoesNotContain("Couldn't play", samples[0], StringComparison.Ordinal);
				Assert.DoesNotContain("Scanning files", samples[2], StringComparison.Ordinal);
				Assert.DoesNotContain("Probing media", samples[5], StringComparison.Ordinal);

				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.SetPlaylistForTests(new[] { new VideoFileInfo { FilePath = Path.Combine(tempDir, "broken.mp4"), Filename = "broken.mp4" } });
					StaTestHelper.WaitPumping(form.TriggerEncounteredErrorForTestsAsync());
					Application.DoEvents();
					var statusText = form.StatusLabelForTests.Text;
					Assert.True(IsPseudoLocalized(statusText), $"Live playback-error status not pseudo-localized: '{statusText}'");
					Assert.DoesNotContain("Couldn't play", statusText ?? string.Empty, StringComparison.Ordinal);
				});
			}
			finally
			{
				Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void FaceScanMetadata_StoresCanonicalEnglishAndTranslatesOnDisplay()
		{
			var repoRoot = FindRepoRoot();
			var resxPath = Path.Combine(repoRoot, "src", "MediaPlayer", "Resources", "Strings.resx");
			var neutral = LoadResxEntries(resxPath);

			var info = new VideoFileInfo
			{
				FilePath = @"C:\media\demo.mp4",
				Filename = "demo.mp4",
				Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
			};
			var subject = new ClassifiedFaceSubject
			{
				SubjectId = 1,
				DisplayName = "Subject 1",
				AppearanceCount = 5,
				FirstSeenMs = 1_000,
				LastSeenMs = 9_000,
				EstimatedAge = 32,
				AgeMin = 28,
				AgeMax = 36,
				AgeBucket = "28-36",
				AgeConfidence = 0.85f,
				AgeUncertain = false,
				Gender = "Female",
				GenderConfidence = 0.90f,
				GenderUncertain = true,
				Race = "East Asian",
				RaceConfidence = 0.40f,
				RaceUncertain = true
			};
			var result = new VideoFaceScanResult
			{
				Subjects = new[] { subject },
				SampledFrameCount = 10,
				CoverageSummary = "10 frames"
			};

			using var resOverride = UiStrings.OverrideResolverForTests(key =>
				neutral.TryGetValue(key, out var val) ? PseudoLocalizer.Transform(val) : key);

			FaceScanMetadata.ApplyScanResult(info.Metadata, "hash1", new FaceScanOptions(true, true), result);

			// Stored tag and DB persistence summary stay canonical English.
			var storedSummary = info.Metadata[FaceScanMetadata.SubjectsSummaryKey];
			Assert.Contains("Age 28-36 [85%]", storedSummary, StringComparison.Ordinal);
			Assert.Contains("Gender uncertain [90%]", storedSummary, StringComparison.Ordinal);
			Assert.Contains("Race uncertain [40%]", storedSummary, StringComparison.Ordinal);
			Assert.Contains("1 subject:", FaceScanMetadata.GetCanonicalSubjectsDisplay(info), StringComparison.Ordinal);

			// UI display translates stored canonical summary on display without mutating metadata.
			var displayed = FaceScanMetadata.GetSubjectsDisplay(info);
			var prefix = displayed.Split(": ", 2)[0];
			Assert.True(IsPseudoLocalized(prefix), $"Expected pseudo-localized face summary prefix, got: '{prefix}' in '{displayed}'");
			Assert.True(displayed.Any(c => c >= '\u00C0' && c <= '\u024F'), $"Expected accented characters in face summary display: '{displayed}'");
			Assert.True(Regex.Matches(displayed, @"\[[^\]]+\]").Count >= 4, $"Expected at least 4 pseudo/confidence bracketed segments in '{displayed}'");
			Assert.DoesNotContain("1 subject:", displayed, StringComparison.Ordinal);
			Assert.DoesNotContain("Age 28-36", displayed, StringComparison.Ordinal);
			Assert.DoesNotContain("Gender uncertain", displayed, StringComparison.Ordinal);
			Assert.DoesNotContain("Race uncertain", displayed, StringComparison.Ordinal);
			Assert.DoesNotContain("Subject 1", displayed, StringComparison.Ordinal);
			Assert.Equal(storedSummary, info.Metadata[FaceScanMetadata.SubjectsSummaryKey]);

			// Default subject name stays canonical in EffectiveName and translates in LocalizedEffectiveName.
			Assert.Equal("Subject 1", new ClassifiedFaceSubject { SubjectId = 1 }.EffectiveName);
			var localizedSubjName = new ClassifiedFaceSubject { SubjectId = 1 }.LocalizedEffectiveName;
			Assert.True(IsPseudoLocalized(localizedSubjName), $"Expected pseudo-localized default subject name, got: '{localizedSubjName}'");
			Assert.DoesNotContain("Subject 1", localizedSubjName, StringComparison.Ordinal);
			Assert.Equal("Alice", FaceScanMetadata.LocalizeSubjectName("Alice"));

			// Confident gender/ethnicity labels stay canonical in stored metadata and translate on display.
			var confidentLabels = new[] { "Female", "Male", "White", "Black", "Latino/Hispanic", "East Asian", "Southeast Asian", "Indian", "Middle Eastern", "uncertain" };
			foreach (var label in confidentLabels)
			{
				var localized = FaceModelLabelSet.LocalizeLabel(label);
				Assert.True(IsPseudoLocalized(localized), $"Expected pseudo-localized face label for '{label}', got: '{localized}'");
				Assert.DoesNotContain(label, localized, StringComparison.OrdinalIgnoreCase);
			}

			var confInfo = new VideoFileInfo
			{
				FilePath = @"C:\media\conf.mp4",
				Filename = "conf.mp4",
				Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
			};
			var confSubject = new ClassifiedFaceSubject
			{
				SubjectId = 2,
				AppearanceCount = 3,
				EstimatedAge = 29,
				Gender = "Female",
				GenderConfidence = 0.91f,
				Race = "Southeast Asian",
				RaceConfidence = 0.88f
			};
			FaceScanMetadata.ApplyScanResult(confInfo.Metadata, "hash2", new FaceScanOptions(true, true), new VideoFaceScanResult { Subjects = new[] { confSubject }, SampledFrameCount = 3 });
			var confStored = confInfo.Metadata[FaceScanMetadata.SubjectsSummaryKey];
			Assert.Contains("Subject 2", confStored, StringComparison.Ordinal);
			Assert.Contains("Female", confStored, StringComparison.Ordinal);
			Assert.Contains("Southeast Asian", confStored, StringComparison.Ordinal);
			var confDisplayed = FaceScanMetadata.GetSubjectsDisplay(confInfo);
			Assert.DoesNotContain("Subject 2", confDisplayed, StringComparison.Ordinal);
			Assert.DoesNotContain("Female", confDisplayed, StringComparison.Ordinal);
			Assert.DoesNotContain("Southeast Asian", confDisplayed, StringComparison.Ordinal);

			var summaryLine = FacialAnalyzer.BuildSummaryLine(
				new[]
				{
					new TrackedFace
					{
						Id = 1,
						AgeLabel = "uncertain",
						GenderLabel = "Male",
						EthnicityLabel = "East Asian"
					}
				},
				includeAgeGender: true,
				includeRace: true);
			Assert.DoesNotContain("uncertain", summaryLine, StringComparison.OrdinalIgnoreCase);
			Assert.DoesNotContain("Male", summaryLine, StringComparison.OrdinalIgnoreCase);
			Assert.DoesNotContain("East Asian", summaryLine, StringComparison.OrdinalIgnoreCase);

			// PlaylistFiles errors also pseudo-localize.
			var missingEx = Assert.Throws<FileNotFoundException>(() => PlaylistFiles.LoadWithReport(Path.Combine(Path.GetTempPath(), $"missing_{Guid.NewGuid():N}.m3u")));
			Assert.True(IsPseudoLocalized(missingEx.Message), $"Expected pseudo-localized PlaylistFiles error, got: '{missingEx.Message}'");
			Assert.DoesNotContain("Playlist file not found", missingEx.Message, StringComparison.Ordinal);
			Assert.True(PlaylistFiles.TryGetLocalizedUserMessage(missingEx, out var missingDetail));
			Assert.Equal(missingEx.Message, missingDetail);
			Assert.True(IsPseudoLocalized(missingDetail));

			var oversizedPath = Path.Combine(Path.GetTempPath(), $"oversized_{Guid.NewGuid():N}.m3u");
			try
			{
				using (var fs = new FileStream(oversizedPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
				{
					fs.SetLength(17L * 1024 * 1024);
				}
				var tooLargeEx = Assert.Throws<InvalidDataException>(() => PlaylistFiles.LoadWithReport(oversizedPath));
				Assert.True(PlaylistFiles.TryGetLocalizedUserMessage(tooLargeEx, out var tooLargeDetail));
				var dialogBody = UiStrings.Format("Dialog_AddFilesFailed", Environment.NewLine, tooLargeDetail);
				Assert.True(IsPseudoLocalized(dialogBody), $"Expected pseudo-localized dialog body, got: '{dialogBody}'");
				Assert.Contains("17 MB", dialogBody, StringComparison.Ordinal);
				Assert.DoesNotContain("maximum supported size", dialogBody, StringComparison.OrdinalIgnoreCase);
				Assert.DoesNotContain("Couldn't add", dialogBody, StringComparison.OrdinalIgnoreCase);
			}
			finally
			{
				try { if (File.Exists(oversizedPath)) File.Delete(oversizedPath); } catch { }
			}

			var rawEx = new IOException("raw english disk error");
			Assert.False(PlaylistFiles.TryGetLocalizedUserMessage(rawEx, out var rawDetail));
			Assert.Equal(string.Empty, rawDetail);
			var fallbackBody = UiStrings.Format("Dialog_AddFilesFailed", Environment.NewLine, UiStrings.Get("Common_DetailsWrittenToLog"));
			Assert.True(IsPseudoLocalized(fallbackBody), $"Expected pseudo-localized fallback body, got: '{fallbackBody}'");
			Assert.DoesNotContain("raw english disk error", fallbackBody, StringComparison.OrdinalIgnoreCase);
		}

		[Fact]
		public async Task MediaScanner_LocalizesScanAndProbeErrors_WithoutExposingRawExceptionMessages()
		{
			var repoRoot = FindRepoRoot();
			var resxPath = Path.Combine(repoRoot, "src", "MediaPlayer", "Resources", "Strings.resx");
			var neutral = LoadResxEntries(resxPath);

			using var resOverride = UiStrings.OverrideResolverForTests(key =>
				neutral.TryGetValue(key, out var val) ? PseudoLocalizer.Transform(val) : key);

			Assert.Equal(MediaScanner.ProbeErrorCodeFfmpegMissing, MediaScanner.GetProbeErrorCode(new FileNotFoundException("raw missing")));
			Assert.Equal(MediaScanner.ProbeErrorCodeTimeout, MediaScanner.GetProbeErrorCode(new TimeoutException("raw timeout")));
			Assert.Equal(MediaScanner.ProbeErrorCodeAccessDenied, MediaScanner.GetProbeErrorCode(new UnauthorizedAccessException("raw denied")));
			Assert.Equal(MediaScanner.ProbeErrorCodeFailed, MediaScanner.GetProbeErrorCode(new InvalidOperationException("raw boom")));

			var probeCol = PlaylistExtendedColumns.Specs.Single(c => c.Key == "probeErrorMessage");
			foreach (var code in new[] { MediaScanner.ProbeErrorCodeFailed, MediaScanner.ProbeErrorCodeFfmpegMissing, MediaScanner.ProbeErrorCodeTimeout, MediaScanner.ProbeErrorCodeAccessDenied, "legacy raw english error" })
			{
				var info = new VideoFileInfo { FilePath = @"C:\v\err.mp4", Filename = "err.mp4", ProbingError = true, ProbeErrorMessage = code };
				var rendered = probeCol.GetValue(info);
				Assert.True(IsPseudoLocalized(rendered), $"Expected pseudo-localized probe error for '{code}', got: '{rendered}'");
				Assert.DoesNotContain("Media probe failed", rendered, StringComparison.Ordinal);
				Assert.DoesNotContain("FFprobe is unavailable", rendered, StringComparison.Ordinal);
				Assert.DoesNotContain("legacy raw english error", rendered, StringComparison.OrdinalIgnoreCase);
			}

			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_scan_err_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var file = Path.Combine(tempDir, "sample.mp4");
				File.WriteAllBytes(file, new byte[] { 1, 2, 3, 4 });
				using var scanner = new MediaScanner(null, (_, _) => Task.FromException<MediaProbeResult>(new InvalidOperationException("SECRET_RAW_EX_TEXT")));
				var reported = new List<ScanProgress>();
				var progress = new Progress<ScanProgress>(p => { lock (reported) reported.Add(p); });
				var results = await scanner.ScanFilesAsync(new[] { file }, progress, CancellationToken.None);
				Assert.Single(results);
				Assert.True(results[0].ProbingError);
				Assert.Equal(MediaScanner.ProbeErrorCodeFailed, results[0].ProbeErrorMessage);
				Assert.DoesNotContain("SECRET_RAW_EX_TEXT", results[0].ProbeErrorMessage, StringComparison.Ordinal);
				lock (reported)
				{
					Assert.DoesNotContain(reported, r => r.Message.Contains("SECRET_RAW_EX_TEXT", StringComparison.Ordinal));
				}
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void ClearAllFaceDataCoreAsync_ShowsLocalizedResourceErrorsAndLogsRawExceptions()
		{
			var repoRoot = FindRepoRoot();
			var resxPath = Path.Combine(repoRoot, "src", "MediaPlayer", "Resources", "Strings.resx");
			var neutral = LoadResxEntries(resxPath);
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_clear_err_l10n_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);

			FileStream? playlistLock = null;
			FileStream? cacheLock = null;
			var logPath = Path.Combine(tempDir, "clear_err.log");
			try
			{
				using var dataScope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				using var resOverride = UiStrings.OverrideResolverForTests(key =>
					neutral.TryGetValue(key, out var val) ? PseudoLocalizer.Transform(val) : key);

				Logger.Initialize(logPath);

				var lockedPlaylistCorrupt = Path.Combine(AppPaths.DataDirectory, "playlist.db.corrupt.locked");
				playlistLock = new FileStream(lockedPlaylistCorrupt, FileMode.Create, FileAccess.ReadWrite, FileShare.None);

				Directory.CreateDirectory(AppPaths.DiskCacheDirectory);
				var lockedCacheCorrupt = Path.Combine(AppPaths.DiskCacheDirectory, "cache.db.corrupt.locked");
				cacheLock = new FileStream(lockedCacheCorrupt, FileMode.Create, FileAccess.ReadWrite, FileShare.None);

				IReadOnlyList<string> clearErrors = Array.Empty<string>();
				using (var db = new PlaylistDatabase(AppPaths.PlaylistDatabasePath))
				{
					StaTestHelper.Run(() =>
					{
						using var backend = new FakePlaybackBackend();
						using var form = new MainForm();
						form.InitializeForTestsWithBackend(backend);
						form.AttachPlaylistDatabaseForTests(db);

						var clearTask = form.ClearAllFaceDataCoreAsync();
						StaTestHelper.WaitPumping(clearTask, TimeSpan.FromSeconds(15));
						(_, clearErrors) = clearTask.GetAwaiter().GetResult();
					});
				}

				Logger.Shutdown();

				Assert.Equal(2, clearErrors.Count);
				foreach (var err in clearErrors)
				{
					Assert.True(IsPseudoLocalized(err), $"Expected pseudo-localized clear error, got: '{err}'");
					Assert.DoesNotContain("Failed to delete", err, StringComparison.OrdinalIgnoreCase);
					Assert.DoesNotContain("Failed to clear face metadata", err, StringComparison.OrdinalIgnoreCase);
				}

				Assert.True(File.Exists(logPath), $"Expected log file at {logPath}");
				var log = File.ReadAllText(logPath);
				Assert.Contains("Failed to delete", log, StringComparison.Ordinal);
				Assert.Contains("Failed to clear face metadata", log, StringComparison.Ordinal);
			}
			finally
			{
				Logger.Shutdown();
				playlistLock?.Dispose();
				cacheLock?.Dispose();
				Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}
	}

	internal static class UiLiteralStringGuard
	{
		private static readonly Regex s_sinkRegex = new(
			@"\b(?:SetStatus|RaiseAutomationNotification|RevertFaceAnalysisEnabled|EnsureFaceAnalysisConsent|SetToolTip)\s*\(|MessageBox\.Show\s*\(|new\s+(?:BackgroundWorkProgress|ToolStripMenuItem|ToolStripStatusLabel|ToolStripButton|ToolStripLabel|ScanProgress|PlaylistFaceScanProgress)\s*\(|progressCallback\?\.Invoke\s*\(|\.(?:Text|AccessibleName|AccessibleDescription|ToolTipText|PlaceholderText|HeaderText|Description|Title|Caption|Heading|Footnote)\s*=|\b(?:Text|AccessibleName|AccessibleDescription|ToolTipText|PlaceholderText|HeaderText|Description|Title|Caption|Heading|Footnote)\s*=",
			RegexOptions.Compiled);

		private static readonly Regex s_userExceptionThrowRegex = new(
			@"(?:\bthrow\s+)?new\s+(?:FileNotFoundException|InvalidDataException|NotSupportedException)\s*\(|\bWithLocalizedUserMessage\s*\(",
			RegexOptions.Compiled);

		private static readonly Regex s_displayMethodHeaderRegex = new(
			@"^\s*(?:public|internal|private|protected)\s+(?:static\s+)?string\s+(?:BuildSummaryLine|GetSubjectsDisplay|LocalizeStoredSummaryText|LocalizeLabel|LocalizeSubjectName|FormatProbeErrorForDisplay|FormatMenuLabel|FormatTooltipLabel|FormatNearestSummary|FormatNavigationAnnouncement|FormatDefaultName|DescribeEnabledModules|LocalizedEffectiveName)\s*(?:\(|=>)",
			RegexOptions.Compiled);

		private static readonly Regex s_catchVarRegex = new(
			@"\bcatch\s*\([^)]*?\b([A-Za-z_][A-Za-z0-9_]*)\s*\)",
			RegexOptions.Compiled);

		private static readonly string[] s_defaultExceptionVars =
		{
			"ex", "lastEx", "err", "error", "exception", "innerEx", "ioEx", "sqlEx"
		};

		private static readonly Regex s_rawExceptionSinkPrefixRegex = new(
			@"(?:new\s+(?:ScanProgress|BackgroundWorkProgress|BookmarkChapterExportResult)\s*\(|ProbeErrorMessage\s*=|SetStatus\s*\(|RaiseAutomationNotification\s*\(|MessageBox\.Show\s*\(|UiStrings\.Format\s*\(|errors\.Add\s*\(|\.(?:Text|ToolTipText|AccessibleName|AccessibleDescription)\s*=)",
			RegexOptions.Compiled);

		private static readonly Regex s_ignoreLineRegex = new(
			@"Logger\.Log|Debug\.|Trace\.|throw\s+new\s+|Exception\(|\[SuppressMessage|\[DllImport|new\s+Font\(|Filter\s*=|ShortcutKeyDisplayString\s*=|new\(grp|ProcessStartInfo|Registry|Path\.Combine",
			RegexOptions.Compiled);

		private static readonly Regex s_uiStringsTernaryRegex = new(
			@"UiStrings\.(?:Get|Format)\([^""()]*""[^""]*""\s*:\s*""[^""]*""",
			RegexOptions.Compiled);

		private static readonly Regex s_nonUiArgRegex = new(
			@"UiStrings\.(?:Get|Format)\(\s*""[^""]*""|(?:ShortcutKeyDisplayString|Filter|DefaultExt|FileName|InitialDirectory)\s*=\s*""[^""]*""|\.ToString\(\s*""[^""]*""|new\s+Font\(\s*""[^""]*""|\.Element\([^)]*\)|\.Groups\[\s*""[^""]*""\s*\]",
			RegexOptions.Compiled);

		private static readonly Regex s_trailingContextRegex = new(
			@",\s*""[^""]*""\s*\)\s*(?:\.ConfigureAwait\([^)]*\))?\s*;",
			RegexOptions.Compiled);

		private static readonly Regex s_literalRegex = new(
			@"(?:\$@|@\$|@|\$)?""(?:\\.|[^""\\])*""",
			RegexOptions.Compiled);

		private static readonly Regex s_alphaWordRegex = new(@"[A-Za-z]{2,}", RegexOptions.Compiled);
		private static readonly Regex s_twoAlphaWordsRegex = new(@"[A-Za-z]{2,}\s+[A-Za-z]{2,}", RegexOptions.Compiled);

		public static List<string> FindViolations(string sourceText, string fileName, bool scanAllFormMultiWord)
		{
			var isPlaylistFiles = fileName.Replace('\\', '/').EndsWith("Playlist/PlaylistFiles.cs", StringComparison.OrdinalIgnoreCase);
			var isFormOrAppUi = scanAllFormMultiWord || fileName.Replace('\\', '/').EndsWith("App/Main.cs", StringComparison.OrdinalIgnoreCase);
			var withoutComments = StripCommentsPreservingLines(sourceText);
			var scrubbed = StripIgnoredInvocationsPreservingLines(withoutComments, stripExceptionThrows: !isPlaylistFiles);

			var exVars = new HashSet<string>(s_defaultExceptionVars, StringComparer.Ordinal);
			foreach (Match cm in s_catchVarRegex.Matches(scrubbed))
			{
				var name = cm.Groups[1].Value;
				if (!string.Equals(name, "when", StringComparison.Ordinal) &&
					!name.EndsWith("Exception", StringComparison.Ordinal))
				{
					exVars.Add(name);
				}
			}
			var exVarPattern = @"\b(?:" + string.Join("|", exVars.OrderByDescending(v => v.Length).Select(Regex.Escape)) + @")\??\.Message\b";
			var exceptionMsgRegex = new Regex(exVarPattern, RegexOptions.Compiled);
			var nonUiExceptionSinkRegex = new Regex(s_rawExceptionSinkPrefixRegex + @"[^;]*" + exVarPattern, RegexOptions.Compiled);

			var processOutputVars = new HashSet<string>(StringComparer.Ordinal);
			var processOutputAssignRegex = new Regex(@"\b(?:var|string)\s+([A-Za-z_][A-Za-z0-9_]*)\s*=[^;]*\.(?:StandardError|StandardOutput)\b", RegexOptions.Compiled);
			foreach (Match pm in processOutputAssignRegex.Matches(scrubbed))
			{
				processOutputVars.Add(pm.Groups[1].Value);
			}
			var processOutputPattern = processOutputVars.Count > 0
				? @"(?:\.(?:StandardError|StandardOutput)\b|\b(?:" + string.Join("|", processOutputVars.OrderByDescending(v => v.Length).Select(Regex.Escape)) + @")\b)"
				: @"\.(?:StandardError|StandardOutput)\b";
			var processOutputSinkRegex = new Regex(s_rawExceptionSinkPrefixRegex + @"[^;]*" + processOutputPattern, RegexOptions.Compiled);
			var normalizedStatements = scrubbed.Replace('\r', ' ');

			var lines = scrubbed.Split('\n');
			var violations = new List<string>();

			foreach (Match om in processOutputSinkRegex.Matches(normalizedStatements))
			{
				int lineNum = 1 + normalizedStatements.Take(om.Index).Count(ch => ch == '\n');
				violations.Add($"{fileName}:{lineNum}: raw child-process output passed to user-visible sink | {om.Value.Trim()}");
			}

			var inDisplayMethod = false;
			var displayMethodDepth = 0;

			for (int idx = 0; idx < lines.Length; idx++)
			{
				var rawLine = lines[idx];
				if (!inDisplayMethod && s_displayMethodHeaderRegex.IsMatch(rawLine))
				{
					inDisplayMethod = true;
					displayMethodDepth = 0;
				}
				var checkDisplayBodyLine = inDisplayMethod && Regex.IsMatch(rawLine, @"\breturn\b|\bparts\.Add\s*\(|\battrs\.Add\s*\(|\?");
				if (inDisplayMethod)
				{
					foreach (char ch in rawLine)
					{
						if (ch == '{') displayMethodDepth++;
						else if (ch == '}') displayMethodDepth--;
					}
					if (displayMethodDepth <= 0 && rawLine.Contains('}', StringComparison.Ordinal))
					{
						inDisplayMethod = false;
					}
				}

				if (isFormOrAppUi ? exceptionMsgRegex.IsMatch(rawLine) : nonUiExceptionSinkRegex.IsMatch(rawLine))
				{
					violations.Add($"{fileName}:{idx + 1}: raw exception .Message passed to user-visible sink | {rawLine.Trim()}");
				}

				if (!rawLine.Contains('"', StringComparison.Ordinal)) continue;

				var sanitized = s_uiStringsTernaryRegex.Replace(rawLine, string.Empty);
				sanitized = s_nonUiArgRegex.Replace(sanitized, string.Empty);
				sanitized = s_trailingContextRegex.Replace(sanitized, ");");
				if (!sanitized.Contains('"', StringComparison.Ordinal)) continue;

				bool isThrowSink = isPlaylistFiles && s_userExceptionThrowRegex.IsMatch(rawLine);
				bool isSink = s_sinkRegex.IsMatch(rawLine) || isThrowSink || checkDisplayBodyLine;
				if (!isSink)
				{
					if (!scanAllFormMultiWord) continue;
					if (s_ignoreLineRegex.IsMatch(rawLine)) continue;
				}

				foreach (Match m in s_literalRegex.Matches(sanitized))
				{
					var strippedText = StripInterpolationHoles(m.Value);
					if (isSink)
					{
						var trimmed = strippedText.Trim();
						if (string.Equals(trimmed, "dB", StringComparison.Ordinal)) continue;
						if (s_alphaWordRegex.IsMatch(strippedText))
						{
							violations.Add($"{fileName}:{idx + 1}: {m.Value} | {rawLine.Trim()}");
						}
					}
					else if (s_twoAlphaWordsRegex.IsMatch(strippedText))
					{
						violations.Add($"{fileName}:{idx + 1}: {m.Value} | {rawLine.Trim()}");
					}
				}
			}

			return violations;
		}

		private static string StripCommentsPreservingLines(string text)
		{
			var sb = new System.Text.StringBuilder(text.Length);
			int i = 0;
			int n = text.Length;
			while (i < n)
			{
				char c = text[i];
				if (c == '/' && i + 1 < n && text[i + 1] == '/')
				{
					while (i < n && text[i] != '\n') i++;
					continue;
				}
				if (c == '/' && i + 1 < n && text[i + 1] == '*')
				{
					i += 2;
					while (i + 1 < n && !(text[i] == '*' && text[i + 1] == '/'))
					{
						if (text[i] == '\n') sb.Append('\n');
						i++;
					}
					i += 2;
					continue;
				}
				if (c == '@' && i + 1 < n && text[i + 1] == '"')
				{
					sb.Append(c).Append('"');
					i += 2;
					while (i < n)
					{
						if (text[i] == '"')
						{
							if (i + 1 < n && text[i + 1] == '"')
							{
								sb.Append("\"\"");
								i += 2;
							}
							else
							{
								sb.Append('"');
								i++;
								break;
							}
						}
						else
						{
							sb.Append(text[i]);
							i++;
						}
					}
					continue;
				}
				if (c == '"')
				{
					sb.Append('"');
					i++;
					while (i < n)
					{
						if (text[i] == '\\' && i + 1 < n)
						{
							sb.Append(text[i]).Append(text[i + 1]);
							i += 2;
						}
						else if (text[i] == '"')
						{
							sb.Append('"');
							i++;
							break;
						}
						else
						{
							sb.Append(text[i]);
							i++;
						}
					}
					continue;
				}
				sb.Append(c);
				i++;
			}
			return sb.ToString();
		}

		private static string StripIgnoredInvocationsPreservingLines(string text, bool stripExceptionThrows = true)
		{
			var pattern = stripExceptionThrows
				? @"\b(?:Logger\.Log|Debug\.WriteLine|Trace\.WriteLine|Console\.Error\.WriteLine)\s*\(|throw\s+new\s+[A-Za-z0-9_.]*Exception\s*\("
				: @"\b(?:Logger\.Log|Debug\.WriteLine|Trace\.WriteLine|Console\.Error\.WriteLine)\s*\(";
			var callRegex = new Regex(pattern, RegexOptions.Compiled);
			var sb = new System.Text.StringBuilder(text.Length);
			int pos = 0;
			foreach (Match m in callRegex.Matches(text))
			{
				if (m.Index < pos) continue;
				sb.Append(text, pos, m.Index - pos);
				int openIdx = text.IndexOf('(', m.Index);
				if (openIdx < 0)
				{
					pos = m.Index + m.Length;
					continue;
				}
				int depth = 0;
				int i = openIdx;
				bool inString = false;
				while (i < text.Length)
				{
					char c = text[i];
					if (c == '\n') sb.Append('\n');
					if (inString)
					{
						if (c == '\\' && i + 1 < text.Length)
						{
							if (text[i + 1] == '\n') sb.Append('\n');
							i += 2;
							continue;
						}
						if (c == '"') inString = false;
						i++;
						continue;
					}
					if (c == '"')
					{
						inString = true;
						i++;
						continue;
					}
					if (c == '(') depth++;
					else if (c == ')')
					{
						depth--;
						if (depth == 0)
						{
							i++;
							break;
						}
					}
					i++;
				}
				pos = i;
			}
			sb.Append(text, pos, text.Length - pos);
			return sb.ToString();
		}

		private static string StripInterpolationHoles(string literal)
		{
			int quoteIdx = literal.IndexOf('"');
			var inner = quoteIdx >= 0 && literal.Length > quoteIdx + 1
				? literal.Substring(quoteIdx + 1, literal.Length - quoteIdx - 2)
				: literal;

			var sb = new System.Text.StringBuilder(inner.Length);
			int depth = 0;
			for (int i = 0; i < inner.Length; i++)
			{
				char c = inner[i];
				if (c == '{')
				{
					if (i + 1 < inner.Length && inner[i + 1] == '{' && depth == 0)
					{
						i++;
						continue;
					}
					depth++;
					continue;
				}
				if (c == '}')
				{
					if (depth > 0) depth--;
					else if (i + 1 < inner.Length && inner[i + 1] == '}') i++;
					continue;
				}
				if (depth == 0) sb.Append(c);
			}
			return sb.ToString();
		}
	}
}
