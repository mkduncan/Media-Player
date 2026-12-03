using System.Windows.Forms;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class ThumbnailPipelineTests
	{
		[Fact]
		public void CreateDefaultBitmap_MatchesThumbnailConstants()
		{
			using var bmp = ThumbnailPlaceholder.CreateDefaultBitmap(ThemeManager.GetThemeColors(UITheme.ModernDark));
			Assert.Equal(Constants.ThumbnailWidth, bmp.Width);
			Assert.Equal(Constants.ThumbnailHeight, bmp.Height);
		}

		[Fact]
		public void CreateDefaultBitmap_FollowsTheTheme()
		{
			using var dark = ThumbnailPlaceholder.CreateDefaultBitmap(ThemeManager.GetThemeColors(UITheme.ModernDark));
			using var light = ThumbnailPlaceholder.CreateDefaultBitmap(ThemeManager.GetThemeColors(UITheme.LightMinimal));
			Assert.True(dark.GetPixel(2, 2).GetBrightness() < 0.5f);
			Assert.True(light.GetPixel(2, 2).GetBrightness() > 0.5f);
		}
	}
}
