using System.Threading;
using System.Windows.Forms;
using Xunit;

namespace MediaPlayer.Tests
{
	/// <summary>VLC starts again while a video is paused, and takes longer than usual before it pauses it.</summary>
	[Collection("DiskDatabase")]
	public sealed class PausedRestart122Tests : PausedVideoTests
	{
		[Fact]
		public void ANewStartWhilePaused_KeepsThePlace_AlsoWhenVlcPausesLate() => StaTestHelper.Run(() =>
		{
			using var data = AppPaths.OverrideDataDirectoryForTests(_dir);
			using var backend = new FakePlaybackBackend { Length = 100_000 };
			using var form = new MainForm { SkipFileExistenceCheckForTests = true };
			form.InitializeForTestsWithBackend(backend);
			form.Show();
			// As in the program, code goes on in the window's thread after an await. DoEvents ends that otherwise.
			WindowsFormsSynchronizationContext.AutoInstall = false;
			using var context = new WindowsFormsSynchronizationContext();
			SynchronizationContext.SetSynchronizationContext(context);
			form.SetPlaylistForTests(new[] { new VideoFileInfo { FilePath = @"C:\media\1.mp4", Filename = "1.mp4", Directory = @"C:\media", DurationMs = 100_000 } });
			StaTestHelper.WaitPumping(form.PlayIndexForTestsAsync(0));
			StaTestHelper.WaitPumping(form.TogglePlayPauseForTestsAsync());
			backend.Time = 12_000;

			backend.PausesLate = true;
			var restart = form.ApplyRotationForTestsAsync(VideoRotation.Rotate90);
			Assert.False(WaitUntil(() => restart.IsCompleted, 4_000));
			Assert.Equal(2, backend.PauseCalls);
			backend.IsPlaying = false;
			StaTestHelper.WaitPumping(restart);
			backend.Time = 0;
			Assert.Equal(12_000, form.ReportedPlaybackTimeMsForTests);
		});
	}
}
