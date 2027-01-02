using System.IO;
using System.Windows.Forms;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class SmallScreen122Tests : PausedVideoTests
	{
		/// <summary>The screen of the CI computers has 1024 x 768 pixels, which is less than the usual size of the window.</summary>
		[Fact]
		public void TheFirstWindow_FitsAboveTheTaskbar()
		{
			using var scope = AppPaths.OverrideDataDirectoryForTests(Path.Combine(_dir, "data"));
			StaTestHelper.Run(() =>
			{
				using var backend = new FakePlaybackBackend();
				using var form = new MainForm();
				form.InitializeForTestsWithBackend(backend);
				form.Show();
				form.ApplyUserSettingsForTests(new UserSettings());
				var room = Screen.FromControl(form).WorkingArea;
				Assert.True(room.Contains(form.Bounds), $"The window at {form.Bounds} is larger than {room}.");
				var button = form.PlayPauseButtonForTests;
				Assert.True(form.RectangleToScreen(form.ClientRectangle).Contains(button.RectangleToScreen(button.ClientRectangle)));
				form.Close();
			});
		}
	}
}
