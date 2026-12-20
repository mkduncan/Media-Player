using System;
using System.Text;

namespace MediaPlayer.Resources
{
	/// <summary>
	/// Deterministic pseudo-localizer that accents Latin letters, lengthens visible text by ~35%
	/// (minimum 3 padding glyphs), and wraps strings in brackets while preserving format
	/// placeholders (<c>{0}</c>, <c>{0:N0}</c>), control escapes, <c>%ENV%</c> tokens, and
	/// WinForms mnemonic <c>&amp;</c> / <c>&amp;&amp;</c> sequences.
	/// </summary>
	internal static class PseudoLocalizer
	{
		private const char PadChar = '\u00B7'; // middle dot (in Segoe UI)

		public static string Transform(string? input)
		{
			if (string.IsNullOrEmpty(input))
			{
				return string.Empty;
			}

			var sb = new StringBuilder(input.Length + 16);
			sb.Append('[');

			int visibleLetters = 0;
			int i = 0;
			while (i < input.Length)
			{
				char ch = input[i];

				// Preserve {0}, {0:N0}, {{, }} format tokens
				if (ch == '{')
				{
					if (i + 1 < input.Length && input[i + 1] == '{')
					{
						sb.Append("{{");
						i += 2;
						continue;
					}
					int closeIdx = input.IndexOf('}', i + 1);
					if (closeIdx > i)
					{
						sb.Append(input, i, closeIdx - i + 1);
						i = closeIdx + 1;
						continue;
					}
				}
				else if (ch == '}' && i + 1 < input.Length && input[i + 1] == '}')
				{
					sb.Append("}}");
					i += 2;
					continue;
				}

				// Preserve %LocalAppData% style environment tokens
				if (ch == '%')
				{
					int nextPct = input.IndexOf('%', i + 1);
					if (nextPct > i + 1 && IsEnvTokenBody(input, i + 1, nextPct))
					{
						sb.Append(input, i, nextPct - i + 1);
						i = nextPct + 1;
						continue;
					}
				}

				// Preserve WinForms mnemonic & and escaped && sequences
				if (ch == '&')
				{
					if (i + 1 < input.Length && input[i + 1] == '&')
					{
						sb.Append("&&");
						i += 2;
						continue;
					}
					sb.Append('&');
					i++;
					continue;
				}

				// Preserve control whitespace (\r, \n, \t)
				if (ch is '\r' or '\n' or '\t')
				{
					sb.Append(ch);
					i++;
					continue;
				}

				var mapped = MapChar(ch);
				sb.Append(mapped);
				if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z'))
				{
					visibleLetters++;
				}
				i++;
			}

			int padCount = Math.Max(3, (int)Math.Ceiling(visibleLetters * 0.35));
			sb.Append(' ');
			sb.Append(PadChar, padCount);
			sb.Append(']');
			return sb.ToString();
		}

		private static bool IsEnvTokenBody(string s, int start, int end)
		{
			for (int j = start; j < end; j++)
			{
				char c = s[j];
				if (!char.IsLetterOrDigit(c) && c != '_') return false;
			}
			return true;
		}

		public static char MapChar(char c) => c switch
		{
			'A' => '\u00C1', // Á
			'C' => '\u00C7', // Ç
			'D' => '\u0110', // Đ
			'E' => '\u00C9', // É
			'G' => '\u011E', // Ğ
			'H' => '\u0126', // Ħ
			'I' => '\u00CD', // Í
			'J' => '\u0134', // Ĵ
			'K' => '\u0136', // Ķ
			'L' => '\u0141', // Ł
			'N' => '\u00D1', // Ñ
			'O' => '\u00D3', // Ó
			'R' => '\u0158', // Ř
			'S' => '\u0160', // Š
			'T' => '\u0162', // Ţ
			'U' => '\u00DA', // Ú
			'W' => '\u0174', // Ŵ
			'Y' => '\u00DD', // Ý
			'Z' => '\u017D', // Ž
			'a' => '\u00E1', // á
			'c' => '\u00E7', // ç
			'd' => '\u0111', // đ
			'e' => '\u00E9', // é
			'g' => '\u011F', // ğ
			'h' => '\u0127', // ħ
			'i' => '\u00ED', // í
			'j' => '\u0135', // ĵ
			'k' => '\u0137', // ķ
			'l' => '\u0142', // ł
			'n' => '\u00F1', // ñ
			'o' => '\u00F3', // ó
			'r' => '\u0159', // ř
			's' => '\u0161', // š
			't' => '\u0163', // ţ
			'u' => '\u00FA', // ú
			'w' => '\u0175', // ŵ
			'y' => '\u00FD', // ý
			'z' => '\u017E', // ž
			_ => c
		};
	}
}
