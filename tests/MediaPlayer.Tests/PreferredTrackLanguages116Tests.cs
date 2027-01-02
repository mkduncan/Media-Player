using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using MediaPlayer;
using MediaPlayer.Resources;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class PreferredTrackLanguages116Tests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_preflang_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
		}

		private static bool WaitUntil(Func<bool> predicate, int timeoutMs)
		{
			var deadline = Environment.TickCount64 + timeoutMs;
			while (Environment.TickCount64 < deadline)
			{
				Application.DoEvents();
				if (predicate()) return true;
				Thread.Sleep(25);
			}
			Application.DoEvents();
			return predicate();
		}

		private static void RunFfmpeg(string ffmpegExe, params string[] args)
		{
			var psi = new ProcessStartInfo(ffmpegExe)
			{
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			};
			foreach (var a in args) psi.ArgumentList.Add(a);
			using var proc = Process.Start(psi);
			Assert.NotNull(proc);
			string stderr = proc!.StandardError.ReadToEnd();
			Assert.True(proc.WaitForExit(30_000), $"ffmpeg timed out: {stderr}");
			Assert.True(proc.ExitCode == 0, $"ffmpeg exited {proc.ExitCode}: {stderr}");
		}

		private static string CreateMultiTrackMkv(string ffmpegExe, string dir, string fileName)
		{
			var subEng = Path.Combine(dir, "eng.srt");
			var subSpa = Path.Combine(dir, "spa.srt");
			if (!File.Exists(subEng))
			{
				File.WriteAllText(subEng, "1\n00:00:00,000 --> 00:00:10,000\nEnglish line\n", new UTF8Encoding(false));
			}
			if (!File.Exists(subSpa))
			{
				File.WriteAllText(subSpa, "1\n00:00:00,000 --> 00:00:10,000\nLinea espanola\n", new UTF8Encoding(false));
			}
			var mkvPath = Path.Combine(dir, fileName);
			RunFfmpeg(
				ffmpegExe,
				"-y", "-hide_banner", "-loglevel", "error",
				"-f", "lavfi", "-i", "color=c=black:s=160x120:r=5:d=10",
				"-f", "lavfi", "-i", "sine=frequency=440:duration=10",
				"-f", "lavfi", "-i", "sine=frequency=660:duration=10",
				"-i", subEng, "-i", subSpa,
				"-map", "0:v", "-map", "1:a", "-map", "2:a", "-map", "3:s", "-map", "4:s",
				"-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-g", "5",
				"-c:a", "aac", "-c:s", "subrip",
				"-metadata:s:a:0", "language=eng", "-metadata:s:a:0", "title=English",
				"-metadata:s:a:1", "language=fra", "-metadata:s:a:1", "title=French",
				"-metadata:s:s:0", "language=eng", "-metadata:s:s:0", "title=English",
				"-metadata:s:s:1", "language=spa", "-metadata:s:s:1", "title=Spanish",
				mkvPath);
			return mkvPath;
		}

		[Fact]
		public void PreferredTrackLanguageHelper_Sanitizes_BuildsOptions_AndMatchesTokenBoundaries()
		{
			Assert.Equal("", PreferredTrackLanguageHelper.SanitizeLanguageCode(null, allowOff: true));
			Assert.Equal("", PreferredTrackLanguageHelper.SanitizeLanguageCode("off", allowOff: false));
			Assert.Equal("off", PreferredTrackLanguageHelper.SanitizeLanguageCode(" OFF ", allowOff: true));
			Assert.Equal("fr", PreferredTrackLanguageHelper.SanitizeLanguageCode("French", allowOff: false));
			Assert.Equal("fr", PreferredTrackLanguageHelper.SanitizeLanguageCode("fra", allowOff: false));
			Assert.Equal("es", PreferredTrackLanguageHelper.SanitizeLanguageCode("spa", allowOff: true));
			Assert.Equal("en", PreferredTrackLanguageHelper.SanitizeLanguageCode("English", allowOff: false));
			Assert.Equal("pt-br", PreferredTrackLanguageHelper.SanitizeLanguageCode("pt-BR", allowOff: false));
			Assert.Equal("", PreferredTrackLanguageHelper.SanitizeLanguageCode("fr;rm", allowOff: false));

			var optsNew = PreferredTrackLanguageHelper.BuildLibVlcMediaOptions("fr", false, "es", false);
			Assert.Contains(optsNew, o => o.StartsWith(":audio-language=", StringComparison.Ordinal) && o.Contains("fra", StringComparison.Ordinal));
			Assert.Contains(optsNew, o => o.StartsWith(":sub-language=", StringComparison.Ordinal) && o.Contains("spa", StringComparison.Ordinal));

			// Manual override suppresses LibVLC language option completely.
			Assert.Empty(PreferredTrackLanguageHelper.BuildLibVlcMediaOptions("fr", true, "es", true));
			Assert.Empty(PreferredTrackLanguageHelper.BuildLibVlcMediaOptions("fr", true, "off", false));

			var trickyTracks = new List<MediaTrackInfo>
			{
				new(-1, "Disable"),
				new(1, "Track 1 - [Africa]"),
				new(2, "frame commentary"),
				new(3, "Track 3 - [French]")
			};
			Assert.Equal(3, PreferredTrackLanguageHelper.ResolveTrackIdByLanguage(trickyTracks, "fr", allowOff: false));
			Assert.Equal(-1, PreferredTrackLanguageHelper.ResolveTrackIdByLanguage(trickyTracks, "off", allowOff: true));
			Assert.Null(PreferredTrackLanguageHelper.ResolveTrackIdByLanguage(trickyTracks, "off", allowOff: false));
			Assert.Null(PreferredTrackLanguageHelper.ResolveTrackIdByLanguage(trickyTracks, "ja", allowOff: false));

			// "HI" (hearing impaired) and "de" in a title are not languages when the track states its language.
			var titledTracks = new List<MediaTrackInfo>
			{
				new(4, "English HI - [English]"),
				new(5, "Pista de audio - [Catalan]"), // a language that the menu does not list counts too
				new(6, "Untertitel - [German]")
			};
			Assert.Null(PreferredTrackLanguageHelper.ResolveTrackIdByLanguage(titledTracks, "hi", allowOff: true));
			Assert.Equal(6, PreferredTrackLanguageHelper.ResolveTrackIdByLanguage(titledTracks, "de", allowOff: true));
			Assert.Equal(4, PreferredTrackLanguageHelper.ResolveTrackIdByLanguage(titledTracks, "en", allowOff: true));

			// The full track wins over one that has only a commentary or the signs, wherever it stands.
			var partialFirst = new List<MediaTrackInfo>
			{
				new(1, "Director's Commentary - [English]"),
				new(2, "Signs & Songs (forced) - [English]"),
				new(3, "Stereo - [English]"),
				new(4, "Kommentar - [German]")
			};
			Assert.Equal(3, PreferredTrackLanguageHelper.ResolveTrackIdByLanguage(partialFirst, "en", allowOff: false));
			Assert.Equal(4, PreferredTrackLanguageHelper.ResolveTrackIdByLanguage(partialFirst, "de", allowOff: false));
		}

		[Theory]
		[InlineData("Make it loud", "it", false)]
		[InlineData("Comentado por el director", "pt", false)]
		[InlineData("it", "it", true)]
		[InlineData("ITA", "it", true)]
		[InlineData("Track 1 [ita]", "it", true)]
		[InlineData("Italiano 5.1", "it", true)]
		[InlineData("日本語 5.1", "ja", true)]
		public void PreferredLanguage_InATitleWithoutALanguageTag_CodesInsideSentencesDoNotCount(string title, string language, bool matches)
		{
			var tracks = new List<MediaTrackInfo> { new(7, title) };
			Assert.Equal(matches ? 7 : null, PreferredTrackLanguageHelper.ResolveTrackIdByLanguage(tracks, language, allowOff: false));
		}

		[Fact]
		public void OrderSidecarsByLanguage_PutsTheFullFileInThePreferredLanguageFirst()
		{
			var sidecars = new[]
			{
				@"C:\v\it.movie.srt", @"C:\v\it.movie.en.srt", @"C:\v\it.movie.it.forced.srt", @"C:\v\it.movie.ita.srt"
			};
			Assert.Equal(
				new[] { sidecars[3], sidecars[2], sidecars[0], sidecars[1] },
				PreferredTrackLanguageHelper.OrderSidecarsByLanguage(sidecars, @"C:\v\it.movie.mkv", "it"));
			Assert.Equal(sidecars, PreferredTrackLanguageHelper.OrderSidecarsByLanguage(sidecars, @"C:\v\it.movie.mkv", ""));
			Assert.Equal(sidecars, PreferredTrackLanguageHelper.OrderSidecarsByLanguage(sidecars, @"C:\v\it.movie.mkv", "off"));
		}

		[Fact]
		public void UserSettings_PersistsAndSanitizesPreferredLanguages()
		{
			var dir = CreateTempDir("settings");
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(dir);
				var s = new UserSettings
				{
					PreferredAudioLanguage = "fra",
					PreferredSubtitleLanguage = "OFF"
				};
				s.Save();

				var loaded = UserSettings.Load();
				Assert.Equal("fr", loaded.PreferredAudioLanguage);
				Assert.Equal("off", loaded.PreferredSubtitleLanguage);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void MainForm_PreferredLanguages_ApplyToUnopenedFile_WithoutSavingOverride_AndManualPickWins()
		{
			var dir = CreateTempDir("sta");
			try
			{
				var clip = Path.Combine(dir, "movie.mkv");
				File.WriteAllBytes(clip, new byte[] { 1, 2, 3 });

				using var scope = AppPaths.OverrideDataDirectoryForTests(dir);
				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var db = new PlaylistDatabase(Path.Combine(dir, "playlist.db"));
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.AttachPlaylistDatabaseForTests(db);
					form.SetPlaylistForTests(new[]
					{
						new VideoFileInfo { FilePath = clip, Filename = "movie.mkv", Directory = dir, DurationMs = 60_000 }
					});
					backend.AudioTracks.Clear();
					backend.AudioTracks.AddRange(new[]
					{
						new MediaTrackInfo(-1, "Disable"),
						new MediaTrackInfo(1, "English - [English]"),
						new MediaTrackInfo(2, "French - [French]")
					});
					backend.SubtitleTracks.Clear();
					backend.SubtitleTracks.AddRange(new[]
					{
						new MediaTrackInfo(-1, "Disable"),
						new MediaTrackInfo(1, "English - [English]"),
						new MediaTrackInfo(2, "Spanish - [Spanish]")
					});

					form.SetPreferredAudioLanguageForTests("fr");
					form.SetPreferredSubtitleLanguageForTests("es");
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
					Assert.Equal(2, backend.AudioTrackId);
					Assert.Equal(2, backend.SubtitleTrackId);

					// Must NOT save a per-file manual override just from applying global default.
					Assert.Null(StaTestHelper.WaitPumping(db.GetTrackPreferenceAsync(clip)));

					// Changing preferred subtitle to "off" applies to still-unoverridden file.
					form.SetPreferredSubtitleLanguageForTests("off");
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
					Assert.Equal(-1, backend.SubtitleTrackId);

					// Hand-picked tracks win over global preferred languages on reopen.
					form.SelectAudioTrack(1);
					form.SelectSubtitleTrack(1);
					form.SetPreferredAudioLanguageForTests("fr");
					form.SetPreferredSubtitleLanguageForTests("es");
					StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
					Assert.Equal(1, backend.AudioTrackId);
					Assert.Equal(1, backend.SubtitleTrackId);
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Theory]
		[InlineData("off", -1)] // subtitles stay off
		[InlineData("es", 3)] // the Spanish track of the video
		[InlineData("de", 4)] // no German track, so the subtitle file is shown
		[InlineData("", 4)] // no preference
		public void PreferredSubtitleLanguage_DecidesWhetherASubtitleFileNextToTheVideoIsShown(string language, int expectedTrackId)
		{
			var dir = CreateTempDir("sidecar");
			var dataDir = Path.Combine(dir, "data");
			Directory.CreateDirectory(dataDir);
			try
			{
				var clip = Path.Combine(dir, "movie.mkv");
				File.WriteAllBytes(clip, new byte[64]);
				File.WriteAllText(Path.Combine(dir, "movie.srt"), "1\n00:00:01,000 --> 00:00:02,000\nHello\n");

				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
				StaTestHelper.Run(() =>
				{
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);
					form.Show();
					try
					{
						form.SetPreferredSubtitleLanguageForTests(language);
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = clip, Filename = "movie.mkv", Directory = dir, DurationMs = 120_000 }
						});
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						Assert.Single(backend.AddedSubtitleFiles);
						Assert.Equal(expectedTrackId, backend.SubtitleTrackId);
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public void LibVlcPlayback_PreferredLanguages_ApplyToNewFile_AndHandPickedTrackWins()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");

			var dir = CreateTempDir("libvlc");
			var dataDir = Path.Combine(dir, "data");
			Directory.CreateDirectory(dataDir);
			try
			{
				var newClip = CreateMultiTrackMkv(ffmpegExe!, dir, "unopened_clip.mkv");
				var manualClip = CreateMultiTrackMkv(ffmpegExe!, dir, "manual_clip.mkv");

				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);
				StaTestHelper.Run(() =>
				{
					using var form = new MainForm();
					form.Show();
					try
					{
						Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
						var backend = form.PlaybackBackendForTests!;
						backend.Volume = 0;

						form.SetPreferredAudioLanguageForTests("fr");
						form.SetPreferredSubtitleLanguageForTests("es");
						form.SetPlaylistForTests(new[]
						{
							new VideoFileInfo { FilePath = newClip, Filename = Path.GetFileName(newClip), Directory = dir, DurationMs = 10_000 },
							new VideoFileInfo { FilePath = manualClip, Filename = Path.GetFileName(manualClip), Directory = dir, DurationMs = 10_000 }
						});

						// Unopened file starts on French audio & Spanish subtitles.
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						Assert.True(WaitUntil(() =>
						{
							var a = backend.GetAudioTracks().FirstOrDefault(t => t.Id == backend.AudioTrackId);
							var s = backend.GetSubtitleTracks().FirstOrDefault(t => t.Id == backend.SubtitleTrackId);
							return a.Name != null && a.Name.Contains("French", StringComparison.OrdinalIgnoreCase) &&
								s.Name != null && s.Name.Contains("Spanish", StringComparison.OrdinalIgnoreCase);
						}, 15_000), "Unopened clip did not start on preferred French audio and Spanish subtitles.");

						// Manual file: pick English audio & English subtitles by hand.
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1));
						Assert.True(WaitUntil(() => backend.GetAudioTracks().Count(t => t.Id >= 0) >= 2 && backend.GetSubtitleTracks().Count(t => t.Id >= 0) >= 2, 15_000));
						var engAudio = backend.GetAudioTracks().First(t => t.Id >= 0 && t.Name.Contains("English", StringComparison.OrdinalIgnoreCase));
						var engSub = backend.GetSubtitleTracks().First(t => t.Id >= 0 && t.Name.Contains("English", StringComparison.OrdinalIgnoreCase));
						form.SelectAudioTrack(engAudio.Id);
						form.SelectSubtitleTrack(engSub.Id);

						// Switch away and reopen manual clip -> hand-picked English tracks must win!
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
						StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(1));
						Assert.True(WaitUntil(() =>
						{
							var a = backend.GetAudioTracks().FirstOrDefault(t => t.Id == backend.AudioTrackId);
							var s = backend.GetSubtitleTracks().FirstOrDefault(t => t.Id == backend.SubtitleTrackId);
							return a.Name != null && a.Name.Contains("English", StringComparison.OrdinalIgnoreCase) &&
								s.Name != null && s.Name.Contains("English", StringComparison.OrdinalIgnoreCase);
						}, 15_000), "Hand-picked English tracks did not win over global French/Spanish preferences.");
					}
					finally
					{
						if (!form.IsDisposed) form.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void UserSettings_RememberTrackPreferences_DefaultsTrueAndRoundTripsFalse()
		{
			var defaults = new UserSettings();
			Assert.True(defaults.RememberTrackPreferences);

			var dir = CreateTempDir("remset");
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(dir);
				var updated = new UserSettings { RememberTrackPreferences = false };
				updated.Save();
				var loaded = UserSettings.Load();
				Assert.False(loaded.RememberTrackPreferences);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public void LibVlcPlayback_WhenRememberTrackPreferencesOff_OpensOnDefaultTracksAfterRestart()
		{
			var ffmpegExe = FfmpegBinaryResolver.GetFfmpegPath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpegExe), "ffmpeg.exe must be available on PATH.");

			var dir = CreateTempDir("remoff");
			var dataDir = Path.Combine(dir, "data");
			Directory.CreateDirectory(dataDir);
			try
			{
				var clip = CreateMultiTrackMkv(ffmpegExe!, dir, "no_remember.mkv");
				using var scope = AppPaths.OverrideDataDirectoryForTests(dataDir);

				StaTestHelper.Run(() =>
				{
					// Session 1: RememberTrackPreferences = false, no preferred language; hand-pick French/Spanish.
					using (var form = new MainForm())
					{
						form.Show();
						try
						{
							Assert.True(WaitUntil(() => !form.IsDisposed && form.IsReady, 60_000));
							Assert.True(form.RememberTrackPreferencesForTests);
							form.SetRememberTrackPreferencesForTests(false);
							Assert.False(form.RememberTrackPreferencesMenuItemForTests.Checked);
							form.SetPreferredAudioLanguageForTests(string.Empty);
							form.SetPreferredSubtitleLanguageForTests(string.Empty);
							var backend = form.PlaybackBackendForTests!;
							backend.Volume = 0;

							form.SetPlaylistForTests(new[]
							{
								new VideoFileInfo { FilePath = clip, Filename = Path.GetFileName(clip), Directory = dir, DurationMs = 10_000 }
							});
							StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
							Assert.True(WaitUntil(() => backend.GetAudioTracks().Count(t => t.Id >= 0) >= 2 && backend.GetSubtitleTracks().Count(t => t.Id >= 0) >= 2, 15_000));
							var frAudio = backend.GetAudioTracks().First(t => t.Id >= 0 && t.Name.Contains("French", StringComparison.OrdinalIgnoreCase));
							var esSub = backend.GetSubtitleTracks().First(t => t.Id >= 0 && t.Name.Contains("Spanish", StringComparison.OrdinalIgnoreCase));
							form.SelectAudioTrack(frAudio.Id);
							form.SelectSubtitleTrack(esSub.Id);
						}
						finally
						{
							if (!form.IsDisposed) form.Close();
							Application.DoEvents();
						}
					}

					// Ensure DB has no saved track preference for this clip while switch was off.
					using (var db = new PlaylistDatabase(AppPaths.PlaylistDatabasePath))
					{
						Assert.Null(StaTestHelper.WaitPumping(db.GetTrackPreferenceAsync(clip)));
					}

					// Session 2 (restart): RememberTrackPreferences persists false; clip must open on default audio (English), NOT French.
					using (var form2 = new MainForm())
					{
						form2.Show();
						try
						{
							Assert.True(WaitUntil(() => !form2.IsDisposed && form2.IsReady, 60_000));
							Assert.False(form2.RememberTrackPreferencesForTests);
							Assert.False(form2.RememberTrackPreferencesMenuItemForTests.Checked);
							var backend2 = form2.PlaybackBackendForTests!;
							backend2.Volume = 0;

							form2.SetPlaylistForTests(new[]
							{
								new VideoFileInfo { FilePath = clip, Filename = Path.GetFileName(clip), Directory = dir, DurationMs = 10_000 }
							});
							StaTestHelper.WaitPumping(form2.PlayIndexForTestsAsync(0));
							Assert.True(WaitUntil(() => backend2.GetAudioTracks().Count(t => t.Id >= 0) >= 2, 15_000));
							Thread.Sleep(500);
							Application.DoEvents();
							var activeAudio = backend2.GetAudioTracks().FirstOrDefault(t => t.Id == backend2.AudioTrackId);
							var activeSub = backend2.GetSubtitleTracks().FirstOrDefault(t => t.Id == backend2.SubtitleTrackId);
							Assert.NotNull(activeAudio.Name);
							Assert.Contains("English", activeAudio.Name, StringComparison.OrdinalIgnoreCase);
							Assert.DoesNotContain("Spanish", activeSub.Name ?? string.Empty, StringComparison.OrdinalIgnoreCase);
						}
						finally
						{
							if (!form2.IsDisposed) form2.Close();
							Application.DoEvents();
						}
					}
				});
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}
	}
}
