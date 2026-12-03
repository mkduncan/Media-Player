using System;

namespace MediaPlayer
{
	public static class CsvUtils
	{
		public static string EscapeCsvField(string? value)
		{
			if (value == null) return "";
			var needsQuotes = value.Contains(',') || value.Contains('"') || value.Contains('\r') || value.Contains('\n');
			var sanitized = value.Replace("\"", "\"\"");
			if (sanitized.Length > 0 && (sanitized[0] == '=' || sanitized[0] == '+' || sanitized[0] == '-' || sanitized[0] == '@'))
			{
				// Prevent CSV injection by prefixing with a single quote.
				sanitized = "'" + sanitized;
				needsQuotes = true;
			}
			return needsQuotes ? $"\"{sanitized}\"" : sanitized;
		}
	}
}
