using System;
using System.IO;
using System.Windows.Forms;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class VolumeSliderAccessibilityTests
	{
		[Theory]
		[InlineData(0, false, "Volume 0%")]
		[InlineData(45, false, "Volume 45%")]
		[InlineData(100, false, "Volume 100%")]
		[InlineData(-10, false, "Volume 0%")]
		[InlineData(150, false, "Volume 100%")]
		[InlineData(0, true, "Muted")]
		[InlineData(45, true, "Muted")]
		[InlineData(100, true, "Muted")]
		public void VolumeTrackBar_FormatAccessibleState_FormatsClampedPercentAndMuted(int volume, bool muted, string expected)
		{
			Assert.Equal(expected, VolumeTrackBar.FormatAccessibleState(volume, muted));
		}

		[Fact]
		public void VolumeTrackBar_AccessibleDescriptionAndHelpText_TrackValueAndMute()
		{
			StaTestHelper.Run(() =>
			{
				using var bar = new VolumeTrackBar
				{
					Minimum = 0,
					Maximum = 100,
					Value = 100,
					AccessibleName = "Volume"
				};

				Assert.Equal(AccessibleRole.Default, bar.AccessibleRole);
				Assert.Equal("Volume 100%", bar.AccessibleDescription);
				Assert.Equal("Volume 100%", bar.AccessibilityObject.Help);

				bar.Value = 45;
				Assert.Equal("Volume 45%", bar.AccessibleDescription);
				Assert.Equal("Volume 45%", bar.AccessibilityObject.Help);

				bar.SetAccessibleVolumeState(45, isMuted: true);
				Assert.Equal("Muted", bar.AccessibleDescription);
				Assert.Equal("Muted", bar.AccessibilityObject.Help);

				bar.SetAccessibleVolumeState(45, isMuted: false);
				Assert.Equal("Volume 45%", bar.AccessibleDescription);
				Assert.Equal("Volume 45%", bar.AccessibilityObject.Help);
			});
		}

		[Fact]
		public void MainForm_VolumeKeyboardStepsAndMute_PublishAccessibleDescriptionAndHelpText_AndRestoreFromSettings()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_vol_a11y_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var scope = AppPaths.OverrideDataDirectoryForTests(tempDir);
					using var backend = new FakePlaybackBackend();
					using var form = new MainForm();
					form.InitializeForTestsWithBackend(backend);

					var bar = form.VolumeTrackBarForTests;
					Assert.Equal("Volume 100%", bar.AccessibleDescription);
					Assert.Equal("Volume 100%", bar.AccessibilityObject.Help);

					// Step down 11 times by 5% each: 100 -> 45
					for (int i = 0; i < 11; i++)
					{
						var args = new KeyEventArgs(Keys.Control | Keys.Down);
						form.InvokeKeyDownForTests(args);
						Assert.True(args.Handled);
					}
					Assert.Equal(45, form.VolumeForTests);
					Assert.Equal("Volume 45%", bar.AccessibleDescription);
					Assert.Equal("Volume 45%", bar.AccessibilityObject.Help);

					// Mute via M
					var muteArgs = new KeyEventArgs(Keys.M);
					form.InvokeKeyDownForTests(muteArgs);
					Assert.True(muteArgs.Handled);
					Assert.True(form.IsMutedForTests);
					Assert.Equal("Muted", bar.AccessibleDescription);
					Assert.Equal("Muted", bar.AccessibilityObject.Help);

					// Unmute via M
					var unmuteArgs = new KeyEventArgs(Keys.M);
					form.InvokeKeyDownForTests(unmuteArgs);
					Assert.True(unmuteArgs.Handled);
					Assert.False(form.IsMutedForTests);
					Assert.Equal("Volume 45%", bar.AccessibleDescription);
					Assert.Equal("Volume 45%", bar.AccessibilityObject.Help);

					// Restoring muted settings publishes "Muted" immediately
					form.ApplyUserSettingsForTests(new UserSettings { VolumePercent = 45, IsMuted = true });
					Assert.Equal("Muted", bar.AccessibleDescription);
					Assert.Equal("Muted", bar.AccessibilityObject.Help);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}
	}
}
