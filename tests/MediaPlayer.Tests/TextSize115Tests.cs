using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class TextSize115Tests
	{
		private static string CreateTempDir(string prefix)
		{
			var dir = Path.Combine(Path.GetTempPath(), $"mp_textsize_{prefix}_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			return dir;
		}

		private static void SafeDeleteDir(string dir)
		{
			try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
		}

		[Fact]
		public void UiTextScale_ClampsPercentScalesFontAndRestoresOverride()
		{
			Assert.Equal(100, UiTextScale.ClampPercent(0));
			Assert.Equal(100, UiTextScale.ClampPercent(50));
			Assert.Equal(100, UiTextScale.ClampPercent(100));
			Assert.Equal(125, UiTextScale.ClampPercent(125));
			Assert.Equal(150, UiTextScale.ClampPercent(150));
			Assert.Equal(150, UiTextScale.ClampPercent(250));

			using var baseFont = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
			using var scaled = UiTextScale.CreateScaledFont(baseFont, 150);
			Assert.Equal(13.5f, scaled.Size, 2);

			using var clampedHigh = UiTextScale.CreateScaledFont(baseFont, 300);
			Assert.Equal(13.5f, clampedHigh.Size, 2);

			int before = UiTextScale.CurrentPercent;
			using (UiTextScale.OverrideForTests(150))
			{
				Assert.Equal(150, UiTextScale.CurrentPercent);
				Assert.Equal(1.5f, UiTextScale.ScaleFactor, 3);
			}
			Assert.Equal(before, UiTextScale.CurrentPercent);
		}

		[Fact]
		public void UserSettings_TextSizePercent_ClampsAndRoundTrips()
		{
			var dir = CreateTempDir("settings");
			try
			{
				var lowPath = Path.Combine(dir, "low.json");
				File.WriteAllText(lowPath, """{"SettingsVersion":"11","TextSizePercent":0}""");
				Assert.Equal(100, UserSettings.LoadFromPath(lowPath).TextSizePercent);

				var highPath = Path.Combine(dir, "high.json");
				File.WriteAllText(highPath, """{"SettingsVersion":"11","TextSizePercent":250}""");
				Assert.Equal(150, UserSettings.LoadFromPath(highPath).TextSizePercent);

				var okPath = Path.Combine(dir, "ok.json");
				File.WriteAllText(okPath, """{"SettingsVersion":"11","TextSizePercent":150}""");
				Assert.Equal(150, UserSettings.LoadFromPath(okPath).TextSizePercent);
			}
			finally
			{
				SafeDeleteDir(dir);
			}
		}

		[Fact]
		public void MainForm_TextSize150_ScalesPlaylistAndSurvivesRestart()
		{
			var dir = CreateTempDir("restart");
			try
			{
				using var scope = AppPaths.OverrideDataDirectoryForTests(dir);
				using var restore = UiTextScale.OverrideForTests(100);
				StaTestHelper.Run(() =>
				{
					float baseSize;
					int[] baseWidths;
					using (var backend1 = new FakePlaybackBackend())
					using (var form1 = new MainForm())
					{
						form1.InitializeForTestsWithBackend(backend1);
						form1.Show();
						Application.DoEvents();
						baseSize = form1.PlaylistViewForTests.Font.Size;
						baseWidths = form1.PlaylistViewForTests.Columns.Cast<ColumnHeader>().Select(c => c.Width).ToArray();

						form1.SetTextSizePercentForTests(150);
						Assert.Equal(150, form1.TextSizePercentForTests);
						Assert.Equal(150, UiTextScale.CurrentPercent);
						Assert.InRange(form1.PlaylistViewForTests.Font.Size, baseSize * 1.48f, baseSize * 1.52f);
						for (int i = 0; i < baseWidths.Length; i++)
						{
							Assert.InRange(form1.PlaylistViewForTests.Columns[i].Width, (int)(baseWidths[i] * 1.48), (int)(baseWidths[i] * 1.52) + 1);
						}

						form1.BuildUserSettingsSnapshotForTests().Save();
						form1.Close();
						Application.DoEvents();
					}

					var loaded = UserSettings.Load();
					Assert.Equal(150, loaded.TextSizePercent);

					UiTextScale.SetCurrentPercent(100);
					using (var backend2 = new FakePlaybackBackend())
					using (var form2 = new MainForm())
					{
						form2.InitializeForTestsWithBackend(backend2);
						form2.ApplyUserSettingsForTests(loaded);
						form2.Show();
						Application.DoEvents();

						Assert.Equal(150, form2.TextSizePercentForTests);
						Assert.Equal(150, UiTextScale.CurrentPercent);
						Assert.InRange(form2.PlaylistViewForTests.Font.Size, baseSize * 1.48f, baseSize * 1.52f);

						// The saved widths do not depend on the text size: back at 100% the columns are as before.
						form2.SetTextSizePercentForTests(100);
						Assert.Equal(baseWidths, form2.PlaylistViewForTests.Columns.Cast<ColumnHeader>().Select(c => c.Width));
						form2.Close();
						Application.DoEvents();
					}
				});
			}
			finally
			{
				UiTextScale.SetCurrentPercent(UiTextScale.DefaultPercent);
				SafeDeleteDir(dir);
			}
		}
	}
}
