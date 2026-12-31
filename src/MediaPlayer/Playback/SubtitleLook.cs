using System;
using System.Collections.Generic;
using System.Globalization;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	public enum SubtitleColor { White, Yellow, Green, Cyan }

	public enum SubtitleBackground { None, HalfTransparent, Black }

	/// <summary>How text subtitles look in all videos. VLC reads it when its engine starts.</summary>
	public sealed record SubtitleLook
	{
		public const int MinSizePercent = 50;
		public const int MaxSizePercent = 300;

		public int SizePercent { get; init; } = 100;
		public SubtitleColor Color { get; init; }
		public SubtitleBackground Background { get; init; }

		public SubtitleLook Sanitized() => new()
		{
			SizePercent = Math.Clamp(SizePercent, MinSizePercent, MaxSizePercent),
			Color = Enum.IsDefined(Color) ? Color : SubtitleColor.White,
			Background = Enum.IsDefined(Background) ? Background : SubtitleBackground.None
		};

		public static string ToLabel(SubtitleColor color) => UiStrings.Get($"SubtitleColor_{color}");

		public static string ToLabel(SubtitleBackground background) => UiStrings.Get($"SubtitleBackground_{background}");

		public IReadOnlyList<string> ToVlcArguments()
		{
			int color = Color switch
			{
				SubtitleColor.Yellow => 0xFFFF00,
				SubtitleColor.Green => 0x60FF60,
				SubtitleColor.Cyan => 0x00FFFF,
				_ => 0xFFFFFF
			};
			int background = Background switch
			{
				SubtitleBackground.HalfTransparent => 128,
				SubtitleBackground.Black => 255,
				_ => 0
			};
			return new[]
			{
				string.Create(CultureInfo.InvariantCulture, $"--sub-text-scale={SizePercent}"),
				string.Create(CultureInfo.InvariantCulture, $"--freetype-color={color}"),
				"--freetype-background-color=0",
				string.Create(CultureInfo.InvariantCulture, $"--freetype-background-opacity={background}")
			};
		}
	}
}
