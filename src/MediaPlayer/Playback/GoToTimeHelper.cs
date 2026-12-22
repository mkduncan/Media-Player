using System;
using System.Globalization;

namespace MediaPlayer
{
	public static class GoToTimeHelper
	{
		public static bool TryParseTimeMs(string? input, out long positionMs)
		{
			positionMs = 0;
			if (string.IsNullOrWhiteSpace(input)) return false;

			var trimmed = input.Trim();
			if (trimmed.StartsWith('-') || trimmed.StartsWith('+')) return false;

			var parts = trimmed.Split(':');
			if (parts.Length is < 1 or > 3) return false;

			for (int i = 0; i < parts.Length; i++)
			{
				if (string.IsNullOrEmpty(parts[i])) return false;
			}

			var secPart = parts[^1];
			long seconds;
			long fracMs = 0;
			int dotIdx = secPart.IndexOf('.');
			if (dotIdx >= 0)
			{
				if (secPart.IndexOf('.', dotIdx + 1) >= 0) return false;
				var intSec = secPart[..dotIdx];
				var fracStr = secPart[(dotIdx + 1)..];
				if (intSec.Length == 0 || fracStr.Length == 0 || fracStr.Length > 7) return false;
				if (!long.TryParse(intSec, NumberStyles.None, CultureInfo.InvariantCulture, out seconds)) return false;
				for (int i = 0; i < fracStr.Length; i++)
				{
					if (!char.IsAsciiDigit(fracStr[i])) return false;
				}
				if (!double.TryParse("0." + fracStr, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var frac))
				{
					return false;
				}
				fracMs = (long)Math.Round(frac * 1000.0, MidpointRounding.AwayFromZero);
			}
			else
			{
				if (!long.TryParse(secPart, NumberStyles.None, CultureInfo.InvariantCulture, out seconds)) return false;
			}

			long hours = 0;
			long minutes = 0;
			if (parts.Length == 2)
			{
				if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out minutes)) return false;
				if (seconds >= 60) return false;
			}
			else if (parts.Length == 3)
			{
				if (!long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hours)) return false;
				if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minutes)) return false;
				if (minutes >= 60 || seconds >= 60) return false;
			}

			try
			{
				long totalSec = checked(hours * 3600L + minutes * 60L + seconds);
				long totalMs = checked(totalSec * 1000L + fracMs);
				if (totalMs < 0 || totalMs > VideoFileInfo.MaxSafeDurationMs) return false;
				positionMs = totalMs;
				return true;
			}
			catch (OverflowException)
			{
				return false;
			}
		}

		public static bool TryValidateTargetTime(string? input, long durationMs, out long targetMs, out string errorResourceKey)
		{
			if (!TryParseTimeMs(input, out targetMs))
			{
				errorResourceKey = "GoToTime_InvalidFormat";
				return false;
			}

			if (durationMs > 0 && targetMs > durationMs)
			{
				errorResourceKey = "GoToTime_PastEnd";
				return false;
			}

			errorResourceKey = string.Empty;
			return true;
		}
	}
}
