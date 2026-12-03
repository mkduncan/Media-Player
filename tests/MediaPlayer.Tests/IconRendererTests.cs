using System;
using System.Drawing;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class IconRendererTests
	{
		public static TheoryData<IconType> AllIcons()
		{
			var data = new TheoryData<IconType>();
			foreach (var type in Enum.GetValues<IconType>()) data.Add(type);
			return data;
		}

		[Theory]
		[MemberData(nameof(AllIcons))]
		public void Render_DrawsAVisibleGlyphInsideTheCanvas(IconType type)
		{
			foreach (var size in new[] { 16, 20, 24, 32 })
			{
				using var bmp = IconRenderer.Render(type, size, Color.White);
				Assert.Equal(size, bmp.Width);
				Assert.Equal(size, bmp.Height);

				var opaque = 0;
				for (int y = 0; y < size; y++)
				{
					for (int x = 0; x < size; x++)
					{
						if (bmp.GetPixel(x, y).A > 128) opaque++;
					}
				}
				// Something is drawn, and the glyph does not flood the canvas.
				Assert.InRange(opaque, size, size * size * 3 / 4);
			}
		}

		[Fact]
		public void GetIcon_CachesPerTypeSizeAndColor()
		{
			var a = IconRenderer.GetIcon(IconType.Play, 20, Color.White);
			Assert.Same(a, IconRenderer.GetIcon(IconType.Play, 20, Color.White));
			Assert.NotSame(a, IconRenderer.GetIcon(IconType.Play, 20, Color.Black));
			Assert.NotSame(a, IconRenderer.GetIcon(IconType.Play, 24, Color.White));
		}

		[Fact]
		public void CloneForMenu_ReturnsAnIndependentCopy()
		{
			using var clone = IconRenderer.CloneForMenu(IconType.Info, 16, Color.White);
			Assert.NotSame(IconRenderer.GetIcon(IconType.Info, 16, Color.White), clone);
		}

		[Theory]
		[InlineData(true, 80, IconType.Mute)]
		[InlineData(false, 0, IconType.VolumeOff)]
		[InlineData(false, 49, IconType.VolumeLow)]
		[InlineData(false, 50, IconType.VolumeHigh)]
		public void VolumeIcon_ReflectsMuteAndLevel(bool muted, int volume, IconType expected)
		{
			Assert.Equal(expected, MainForm.GetVolumeIconType(muted, volume));
		}

		[Theory]
		[InlineData(ShuffleMode.None, IconType.Shuffle)]
		[InlineData(ShuffleMode.All, IconType.Shuffle)]
		[InlineData(ShuffleMode.Random, IconType.ShuffleRandom)]
		public void ShuffleIcon_ShowsADieForRandom(ShuffleMode mode, IconType expected)
		{
			Assert.Equal(expected, MainForm.GetShuffleIconType(mode));
		}

		[Theory]
		[MemberData(nameof(AllThemes))]
		public void EnsureContrast_KeepsActiveModeIconsLegibleInEveryTheme(UITheme theme)
		{
			var colors = ThemeManager.GetThemeColors(theme);
			var accent = ThemeManager.EnsureContrast(colors.Accent, colors.ControlBackground);
			Assert.True(ThemeManager.ContrastRatio(accent, colors.ControlBackground) >= 3.0);
		}

		public static TheoryData<UITheme> AllThemes()
		{
			var data = new TheoryData<UITheme>();
			foreach (var theme in Enum.GetValues<UITheme>()) data.Add(theme);
			return data;
		}

		[Theory]
		[InlineData(0, 120, 215, true)]
		[InlineData(255, 183, 77, false)]
		[InlineData(255, 255, 255, false)]
		[InlineData(20, 20, 20, true)]
		public void ReadableOn_PicksTheHigherContrastGlyphColor(int r, int g, int b, bool expectWhite)
		{
			var glyph = ThemeManager.ReadableOn(Color.FromArgb(r, g, b));
			Assert.Equal(expectWhite, glyph.ToArgb() == Color.White.ToArgb());
		}
	}
}
