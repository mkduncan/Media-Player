using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class PlaybackFeatures150Tests
	{
		[Theory]
		[InlineData(0, 100_000, false)]
		[InlineData(4_999, 100_000, false)]
		[InlineData(5_000, 100_000, true)]
		[InlineData(50_000, 100_000, true)]
		[InlineData(94_999, 100_000, true)]
		[InlineData(95_000, 100_000, false)]
		[InlineData(99_000, 100_000, false)]
		[InlineData(5_000, 5_100, false)] // 95% of 5100ms is 4845ms <= 5000ms
		[InlineData(6_000, 0, false)]
		[InlineData(6_000, -1, false)]
		public void PlaybackResumePolicy_EnforcesFirst5SecondsAndLast5PercentRules(long posMs, long durationMs, bool expected)
		{
			Assert.Equal(expected, PlaybackResumePolicy.ShouldResume(posMs, durationMs));
			Assert.Equal(expected ? posMs : 0L, PlaybackResumePolicy.GetEffectiveResumePositionMs(posMs, durationMs));
			Assert.Equal(expected ? posMs : 0L, PlaybackResumePolicy.GetPositionToPersistMs(posMs, durationMs));
		}

		[Fact]
		public async Task PlaylistDatabase_MigratesV4ToV5_AndPersistsAndClearsPlaybackPositions()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_db_v5_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var dbPath = Path.Combine(tempDir, "playlist.db");
			try
			{
				// Seed an exact v4 database with existing MediaFiles and DPAPI-encrypted FaceSubjects.
				var seedEmbedding = new float[] { 0.5f, 0.5f, 0.5f, 0.5f };
				var encryptedSeed = FaceSubjectRegistry.SerializeEmbedding(seedEmbedding);
				using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
				{
					conn.Open();
					using var cmd = new SqliteCommand(@"
						CREATE TABLE MediaFiles (
							FilePath TEXT PRIMARY KEY,
							Filename TEXT,
							Directory TEXT,
							DurationMs INTEGER,
							LastPlayed TEXT,
							FaceScanHash TEXT,
							FaceSubjectsSummary TEXT,
							Metadata TEXT,
							InPlaylist INTEGER NOT NULL DEFAULT 1
						);
						CREATE TABLE FaceSubjects (
							SubjectKey TEXT PRIMARY KEY,
							DisplayName TEXT NOT NULL DEFAULT '',
							MergedIntoKey TEXT,
							EmbeddingBlob BLOB,
							EmbeddingDim INTEGER NOT NULL DEFAULT 0,
							SampleCount INTEGER NOT NULL DEFAULT 0,
							IsUserEdited INTEGER NOT NULL DEFAULT 0,
							AttributesSummary TEXT NOT NULL DEFAULT '',
							CreatedUtc TEXT NOT NULL,
							UpdatedUtc TEXT NOT NULL
						);
						CREATE TABLE VideoFaceSubjects (
							FilePath TEXT NOT NULL,
							LocalSubjectId INTEGER NOT NULL,
							SubjectKey TEXT NOT NULL,
							DisplayName TEXT NOT NULL DEFAULT '',
							EmbeddingBlob BLOB,
							AppearanceCount INTEGER NOT NULL DEFAULT 0,
							ScreenTimeMs INTEGER NOT NULL DEFAULT 0,
							FirstSeenMs INTEGER NOT NULL DEFAULT 0,
							LastSeenMs INTEGER NOT NULL DEFAULT 0,
							EstimatedAge INTEGER,
							AgeMin INTEGER,
							AgeMax INTEGER,
							AgeBucket TEXT NOT NULL DEFAULT '',
							AgeConfidence REAL NOT NULL DEFAULT 0,
							AgeUncertain INTEGER NOT NULL DEFAULT 0,
							Gender TEXT NOT NULL DEFAULT '',
							GenderConfidence REAL NOT NULL DEFAULT 0,
							GenderUncertain INTEGER NOT NULL DEFAULT 0,
							Race TEXT NOT NULL DEFAULT '',
							RaceConfidence REAL NOT NULL DEFAULT 0,
							RaceUncertain INTEGER NOT NULL DEFAULT 0,
							PRIMARY KEY (FilePath, LocalSubjectId)
						);
						INSERT INTO MediaFiles (FilePath, Filename, Directory, DurationMs, LastPlayed, FaceScanHash, FaceSubjectsSummary, Metadata, InPlaylist)
						VALUES ('C:\Videos\kept.mp4', 'kept.mp4', 'C:\Videos', 60000, '', '', '', '', 1);
						INSERT INTO FaceSubjects (SubjectKey, DisplayName, EmbeddingBlob, EmbeddingDim, SampleCount, IsUserEdited, AttributesSummary, CreatedUtc, UpdatedUtc)
						VALUES ('sub1', 'Alice', @Blob, 4, 3, 1, 'Age 30', '2026-12-10T00:00:00Z', '2026-12-10T00:00:00Z');
						PRAGMA user_version = 4;", conn);
					cmd.Parameters.AddWithValue("@Blob", encryptedSeed);
					cmd.ExecuteNonQuery();
				}

				using (var db = new PlaylistDatabase(dbPath))
				{
					Assert.Equal(11, PlaylistDatabase.CurrentSchemaVersion);
					Assert.Equal(11, db.GetSchemaVersion());

					var files = await db.GetAllFilesAsync();
					Assert.Single(files);
					Assert.Equal(@"C:\Videos\kept.mp4", files[0].FilePath);

					var subjects = await db.GetAllFaceSubjectsAsync();
					Assert.Single(subjects);
					Assert.Equal("Alice", subjects[0].DisplayName);

					// Save valid mid-file position, verify persistence across instance reload
					await db.SavePlaybackPositionAsync(@"C:\Videos\kept.mp4", 24_500, 100_000);
					Assert.Equal(24_500, await db.GetPlaybackPositionAsync(@"C:\Videos\kept.mp4"));

					// Saving too-early (<5s) or too-late (>=95%) deletes any stored position cleanly
					await db.SavePlaybackPositionAsync(@"C:\Videos\kept.mp4", 4_000, 100_000);
					Assert.Equal(0, await db.GetPlaybackPositionAsync(@"C:\Videos\kept.mp4"));

					await db.SavePlaybackPositionAsync(@"C:\Videos\kept.mp4", 25_000, 100_000);
					await db.SavePlaybackPositionAsync(@"C:\Videos\kept.mp4", 95_000, 100_000);
					Assert.Equal(0, await db.GetPlaybackPositionAsync(@"C:\Videos\kept.mp4"));

					db.SavePlaybackPositionSync(@"C:\Videos\kept.mp4", 31_000, 100_000);
				}

				using (var reopened = new PlaylistDatabase(dbPath))
				{
					Assert.Equal(31_000, await reopened.GetPlaybackPositionAsync(@"C:\Videos\kept.mp4"));
					int cleared = await reopened.ClearAllPlaybackPositionsAsync();
					Assert.Equal(1, cleared);
					Assert.Equal(0, await reopened.GetPlaybackPositionAsync(@"C:\Videos\kept.mp4"));
					Assert.Single(await reopened.GetAllFilesAsync());
					Assert.Single(await reopened.GetAllFaceSubjectsAsync());
				}
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void UserSettings_V6RoundTripSanitizationAndLegacyMigration_WorkCleanly()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_set_v6_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				var path = Path.Combine(tempDir, "settings.json");
				var v5Json = """
				{
				  "SettingsVersion": "5",
				  "VolumePercent": 70
				}
				""";
				File.WriteAllText(path, v5Json);
				var migrated = UserSettings.LoadFromPath(path);
				Assert.Equal("11", migrated.SettingsVersion);
				Assert.True(migrated.ResumePlayback);
				Assert.True(migrated.Picture.IsDefault);
				Assert.Equal(VideoCropPreset.None, migrated.Picture.CropPreset);
				Assert.False(migrated.Picture.ZoomToFill);
				Assert.False(migrated.Equalizer.Enabled);
				Assert.Equal(10, migrated.Equalizer.BandGainsDb.Length);

				var custom = new UserSettings
				{
					ResumePlayback = false,
					Picture = new PictureAdjustments
					{
						Brightness = float.NaN,
						Contrast = 9.0f,
						Saturation = -1.0f,
						Gamma = 0.0f,
						CropPreset = (VideoCropPreset)999
					},
					Equalizer = new EqualizerSettings
					{
						Enabled = true,
						PresetName = "Rock",
						PreampDb = 99.0f,
						BandGainsDb = new[] { -30f, 12.5f, float.PositiveInfinity }
					}
				};
				custom.MigrateLegacySettings();
				Assert.Equal(PictureAdjustments.DefaultBrightness, custom.Picture.Brightness);
				Assert.Equal(2.0f, custom.Picture.Contrast);
				Assert.Equal(0.0f, custom.Picture.Saturation);
				Assert.Equal(0.1f, custom.Picture.Gamma);
				Assert.Equal(20.0f, custom.Equalizer.PreampDb);
				Assert.Equal(10, custom.Equalizer.BandGainsDb.Length);
				Assert.Equal(-20.0f, custom.Equalizer.BandGainsDb[0]);
				Assert.Equal(12.5f, custom.Equalizer.BandGainsDb[1]);
				Assert.Equal(0.0f, custom.Equalizer.BandGainsDb[2]);

				var roundTripPath = Path.Combine(tempDir, "roundtrip.json");
				var valid = new UserSettings
				{
					ResumePlayback = false,
					Picture = new PictureAdjustments { Brightness = 1.25f, Contrast = 0.90f, Saturation = 1.40f, Gamma = 1.15f, CropPreset = VideoCropPreset.Ratio235x100, ZoomToFill = true },
					Equalizer = new EqualizerSettings
					{
						Enabled = true,
						PresetName = "Custom",
						PreampDb = 3.0f,
						BandGainsDb = new[] { 1f, 2f, 3f, 4f, 0f, -1f, -2f, -3f, -4f, 5f }
					}
				};
				File.WriteAllText(roundTripPath, System.Text.Json.JsonSerializer.Serialize(valid));
				var loaded = UserSettings.LoadFromPath(roundTripPath);
				Assert.False(loaded.ResumePlayback);
				Assert.Equal(1.25f, loaded.Picture.Brightness, precision: 2);
				Assert.Equal(1.40f, loaded.Picture.Saturation, precision: 2);
				Assert.Equal(VideoCropPreset.Ratio235x100, loaded.Picture.CropPreset);
				Assert.True(loaded.Picture.ZoomToFill);
				Assert.Equal(VideoCropPreset.None, custom.Picture.CropPreset);
				Assert.True(loaded.Equalizer.Enabled);
				Assert.Equal(3.0f, loaded.Equalizer.PreampDb, precision: 2);
				Assert.Equal(5f, loaded.Equalizer.BandGainsDb[9], precision: 2);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void MainForm_ResumeChaptersAndCleanCacheBehavior_WorkDeterministically()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_150_behav_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			try
			{
				using var dataScope = AppPaths.OverrideDataDirectoryForTests(tempDir);
				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm { SkipFileExistenceCheckForTests = true };
					form.InitializeForTestsWithBackend(backend);

					var clip = new VideoFileInfo
					{
						FilePath = @"C:\Videos\chaptered.mkv",
						Filename = "chaptered.mkv",
						DurationMs = 90_000
					};
					var noChapClip = new VideoFileInfo
					{
						FilePath = @"C:\Videos\plain.mkv",
						Filename = "plain.mkv",
						DurationMs = 90_000
					};
					using var db = new PlaylistDatabase(AppPaths.PlaylistDatabasePath);
					form.AttachPlaylistDatabaseForTests(db);
					form.SetPlaylistForTests(new[] { clip, noChapClip });

					// 1. ResumePlayback defaults ON and persists when toggled off; menus expose names and shortcuts
					Assert.True(form.ResumePlaybackForTests);
					Assert.True(form.ResumePlaybackMenuItemForTests.Checked);
					Assert.False(string.IsNullOrWhiteSpace(form.ResumePlaybackMenuItemForTests.Text));
					Assert.Equal("Picture && Sound...", form.PictureAndSoundMenuItemForTests.Text);
					Assert.Equal("Picture & Sound...", form.PictureAndSoundMenuItemForTests.AccessibleName);
					Assert.Equal(Keys.Control | Keys.E, form.PictureAndSoundMenuItemForTests.ShortcutKeys);

					// Seed saved position at 42s -> opening resumes near 42s
					StaTestHelper.WaitPumping(db.SavePlaybackPositionAsync(clip.FilePath, 42_000, 90_000));
					backend.Length = 90_000;
					backend.Chapters.AddRange(new[]
					{
						new MediaChapterInfo(0, "Opening", 0, 30_000),
						new MediaChapterInfo(1, "Middle", 30_000, 30_000),
						new MediaChapterInfo(2, "Ending", 60_000, 30_000)
					});

					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
					Assert.Equal(42_000, backend.Time);
					form.RefreshChaptersMenuForTests();
					Assert.True(form.ChaptersMenuForTests.Available);
					Assert.Equal(6, form.ChaptersMenuForTests.DropDownItems.Count); // Next, Prev, Sep, 3 chapters
					var nextChapItem = Assert.IsType<ToolStripMenuItem>(form.ChaptersMenuForTests.DropDownItems[0]);
					var prevChapItem = Assert.IsType<ToolStripMenuItem>(form.ChaptersMenuForTests.DropDownItems[1]);
					Assert.Equal("Next Chapter", nextChapItem.Text);
					Assert.Equal("Ctrl+Shift+N", nextChapItem.ShortcutKeyDisplayString);
					Assert.Equal("Previous Chapter", prevChapItem.Text);
					Assert.Equal("Ctrl+Shift+P", prevChapItem.ShortcutKeyDisplayString);

					// 2. Chapter shortcuts (Ctrl+Shift+N / Ctrl+Shift+P) & menu jump
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.Control | Keys.Shift | Keys.N));
					StaTestHelper.WaitPumping(Task.Delay(40));
					Assert.Equal(0, backend.Chapter);
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.Control | Keys.Shift | Keys.N));
					StaTestHelper.WaitPumping(Task.Delay(40));
					Assert.Equal(1, backend.Chapter);
					Assert.Equal(30_000, backend.Time);
					form.InvokeKeyDownForTests(new KeyEventArgs(Keys.Control | Keys.Shift | Keys.P));
					StaTestHelper.WaitPumping(Task.Delay(40));
					Assert.Equal(0, backend.Chapter);

					StaTestHelper.WaitPumping(form.SelectChapterForTestsAsync(2));
					Assert.Equal(2, backend.Chapter);
					Assert.Equal(60_000, backend.Time);

					// 3. Switching to a chapterless media hides Chapters menu
					backend.Chapters.Clear();
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1));
					form.RefreshChaptersMenuForTests();
					Assert.False(form.ChaptersMenuForTests.Available);

					// 4. Disabling Resume Playback skips saved positions
					form.ResumePlaybackMenuItemForTests.PerformClick();
					Assert.False(form.ResumePlaybackForTests);
					StaTestHelper.WaitPumping(db.SavePlaybackPositionAsync(clip.FilePath, 25_000, 90_000));
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
					Assert.Equal(0, backend.Time);

					// 5. Re-enable Resume Playback, test EndReached clears saved position, and Clean Cache clears stored positions
					form.ResumePlaybackMenuItemForTests.PerformClick();
					Assert.True(form.ResumePlaybackForTests);
					StaTestHelper.WaitPumping(db.SavePlaybackPositionAsync(clip.FilePath, 25_000, 90_000));
					int clearedCount = StaTestHelper.WaitPumping(form.ClearStoredPlaybackPositionsForTestsAsync());
					Assert.Equal(1, clearedCount);
					Assert.Equal(0, StaTestHelper.WaitPumping(db.GetPlaybackPositionAsync(clip.FilePath)));

					// 6. Backward seek followed by switching tracks persists the smaller seeked position (not Math.Max)
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					backend.Time = 60_000;
					backend.RaiseTimeChanged(60_000);
					StaTestHelper.WaitPumping(Task.Delay(30));
					backend.Time = 18_000; // user scrubbed backwards
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1));
					Assert.Equal(18_000, StaTestHelper.WaitPumping(db.GetPlaybackPositionAsync(clip.FilePath)));

					// 7. EndReached clears saved position
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0, allowResume: false));
					backend.Time = 50_000;
					StaTestHelper.WaitPumping(db.SavePlaybackPositionAsync(clip.FilePath, 50_000, 90_000));
					backend.RaiseEndReached();
					StaTestHelper.WaitPumping(Task.Delay(60));
					Assert.Equal(0, StaTestHelper.WaitPumping(db.GetPlaybackPositionAsync(clip.FilePath)));
				});
			}
			finally
			{
				SqliteConnection.ClearAllPools();
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void PictureAndSoundForm_ControlsPresetsResetAndContrastAcrossThemes_MeetAccessibilityRequirements()
		{
			var presets = new List<EqualizerPresetInfo>
			{
				new(0, "Flat", 0f, new float[EqualizerSettings.BandCount]),
				new(1, "Bass Boost", 3.0f, new[] { 8f, 6f, 4f, 1f, 0f, 0f, 0f, 0f, 0f, 0f })
			};
			PictureAdjustments? latestPic = null;
			EqualizerSettings? latestEq = null;

			StaTestHelper.Run(() =>
			{
				foreach (UITheme themeEnum in Enum.GetValues(typeof(UITheme)))
				{
					var theme = ThemeManager.GetThemeColors(themeEnum);
					using var dlg = new PictureAndSoundForm(
						new PictureAdjustments(),
						new EqualizerSettings(),
						presets,
						theme,
						p => latestPic = p,
						eq => latestEq = eq);

					Assert.Equal("Picture & Sound", dlg.Text);
					Assert.False(string.IsNullOrWhiteSpace(dlg.AccessibleName));

					var interactive = new Control[]
					{
						dlg.BrightnessBarForTests,
						dlg.ContrastBarForTests,
						dlg.SaturationBarForTests,
						dlg.GammaBarForTests,
						dlg.CropPresetComboForTests,
						dlg.ZoomToFillCheckBoxForTests,
						dlg.DeinterlaceComboForTests,
						dlg.EqualizerEnableCheckBoxForTests,
						dlg.EqualizerPresetComboForTests,
						dlg.PreampBarForTests,
						dlg.ResetButtonForTests,
						dlg.CloseButtonForTests
					}.Concat(dlg.EqualizerBandBarsForTests).ToList();

					Assert.Equal(22, interactive.Count);
					foreach (var ctrl in interactive)
					{
						Assert.False(string.IsNullOrWhiteSpace(ctrl.AccessibleName));
						Assert.True(ctrl.TabStop);
					}

					Assert.True(ThemeManager.ContrastRatio(theme.Foreground, theme.Background) >= 4.5);
					Assert.True(ThemeManager.ContrastRatio(theme.ButtonForeground, theme.ControlBackground) >= 4.5);

					if (themeEnum == UITheme.ModernDark)
					{
						dlg.Show();
						try
						{
							// Selecting preset enables equalizer and updates all 10 bands
							dlg.EqualizerPresetComboForTests.SelectedIndex = 2; // Bass Boost
							Assert.NotNull(latestEq);
							Assert.True(latestEq!.Enabled);
							Assert.Equal("Bass Boost", latestEq.PresetName);
							Assert.Equal(3.0f, latestEq.PreampDb, precision: 2);
							Assert.Equal(8.0f, latestEq.BandGainsDb[0], precision: 2);

							// Editing a slider switches preset back to Custom
							dlg.EqualizerBandBarsForTests[0].Value = 50; // 5.0 dB
							Assert.Equal(0, dlg.EqualizerPresetComboForTests.SelectedIndex);
							Assert.Equal(5.0f, latestEq.BandGainsDb[0], precision: 2);

							// Brightness adjustment propagates immediately
							dlg.BrightnessBarForTests.Value = 135;
							Assert.NotNull(latestPic);
							Assert.Equal(1.35f, latestPic!.Brightness, precision: 2);

							// Crop preset & zoom to fill propagate immediately and reset cleanly
							Assert.Equal(5, dlg.CropPresetComboForTests.Items.Count);
							dlg.CropPresetComboForTests.SelectedIndex = 3; // 1.85:1
							Assert.Equal(VideoCropPreset.Ratio185x100, latestPic!.CropPreset);
							dlg.ZoomToFillCheckBoxForTests.Checked = true;
							Assert.True(latestPic.ZoomToFill);

							// Reset restores default picture (1.00, no crop, zoom off) and disabled flat equalizer
							dlg.ResetButtonForTests.PerformClick();
							Assert.True(latestPic!.IsDefault);
							Assert.Equal(VideoCropPreset.None, latestPic.CropPreset);
							Assert.False(latestPic.ZoomToFill);
							Assert.False(latestEq!.Enabled);
							Assert.Equal(0.0f, latestEq.PreampDb, precision: 2);
							Assert.All(latestEq.BandGainsDb, g => Assert.Equal(0.0f, g, precision: 2));
						}
						finally
						{
							if (!dlg.IsDisposed) dlg.Close();
						}
					}
				}

				// High Contrast palette check
				var hcTheme = ThemeManager.ResolveThemeColors(
					UITheme.ModernDark,
					highContrast: true,
					systemColors: SystemColorPalette.Current with
					{
						Window = Color.Black,
						WindowText = Color.White,
						Control = Color.Black,
						ControlText = Color.White,
						ButtonFace = Color.Black
					});
				using var hcDlg = new PictureAndSoundForm(new(), new(), presets, hcTheme, _ => { }, _ => { });
				Assert.Equal(Color.Black, hcDlg.BackColor);
				Assert.Equal(Color.White, hcDlg.ForeColor);
				Assert.Equal(Color.Black, hcDlg.ResetButtonForTests.BackColor);
				Assert.Equal(Color.White, hcDlg.ResetButtonForTests.ForeColor);
			});
		}
	}
}
