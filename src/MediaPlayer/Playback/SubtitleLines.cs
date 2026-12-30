using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Unicode;
using System.Threading;
using System.Threading.Tasks;

namespace MediaPlayer
{
	internal sealed record SubtitleLine(long StartMs, string Text);

	/// <param name="IsCut">Something was left out, because the subtitles or one of their lines are too long.</param>
	internal sealed record SubtitleLineList(IReadOnlyList<SubtitleLine> Lines, bool IsCut);

	internal enum SubtitleTextFormat
	{
		SubRip,
		WebVtt,
		SubStationAlpha
	}

	/// <summary>
	/// Reads the lines of text subtitles without their formatting, in the order of their times. Like FFmpeg, it passes over
	/// what is damaged.
	/// </summary>
	internal static class SubtitleLineParser
	{
		internal const int MaxBytes = 32 * 1024 * 1024;
		internal const int MaxLines = 200_000;
		internal const int MaxTextLength = 2_000;

		private static readonly SearchValues<char> TagEnds = SearchValues.Create("<>");
		private static readonly SearchValues<char> OverrideEnds = SearchValues.Create("{}");
		private static readonly Encoding Western = CodePagesEncodingProvider.Instance.GetEncoding(1252)!;

		/// <summary>
		/// Decodes a file as LibVLC does when it is told no encoding: by its byte order mark, or else as UTF-8, and
		/// Windows-1252 for each row that is not UTF-8.
		/// </summary>
		internal static string Decode(ReadOnlySpan<byte> bytes)
		{
			if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[Encoding.UTF8.Preamble.Length..];
			else if (bytes.StartsWith(Encoding.Unicode.Preamble)) return Encoding.Unicode.GetString(bytes[2..]);
			else if (bytes.StartsWith(Encoding.BigEndianUnicode.Preamble)) return Encoding.BigEndianUnicode.GetString(bytes[2..]);
			if (Utf8.IsValid(bytes)) return Encoding.UTF8.GetString(bytes);

			var text = new StringBuilder(bytes.Length);
			while (!bytes.IsEmpty)
			{
				int end = bytes.IndexOf((byte)'\n');
				var row = end < 0 ? bytes : bytes[..(end + 1)];
				text.Append((Utf8.IsValid(row) ? Encoding.UTF8 : Western).GetString(row));
				bytes = bytes[row.Length..];
			}
			return text.ToString();
		}

		internal static SubtitleTextFormat DetectFormat(ReadOnlySpan<char> text)
		{
			text = text.TrimStart();
			if (text.StartsWith("WEBVTT", StringComparison.Ordinal)) return SubtitleTextFormat.WebVtt;
			return text.StartsWith("[Script Info]", StringComparison.OrdinalIgnoreCase)
				? SubtitleTextFormat.SubStationAlpha
				: SubtitleTextFormat.SubRip;
		}

		/// <param name="hasEntities">Whether <c>&amp;amp;</c> means <c>&amp;</c>. FFmpeg writes text that it converts as it is.</param>
		internal static SubtitleLineList Parse(string text, SubtitleTextFormat format, bool isCut = false, bool hasEntities = true)
		{
			var lines = new Collector(format, hasEntities && format != SubtitleTextFormat.SubStationAlpha) { IsCut = isCut };
			switch (format)
			{
				case SubtitleTextFormat.WebVtt:
					ReadWebVtt(text, lines);
					break;
				case SubtitleTextFormat.SubStationAlpha:
					ReadSubStationAlpha(text, lines);
					break;
				default:
					ReadSubRip(text, lines);
					break;
			}
			return lines.ToList();
		}

		private static void ReadSubRip(ReadOnlySpan<char> text, Collector lines)
		{
			long start = -1;
			// A row with nothing but a number is the number of the next line when that line's times follow. If not, it is text.
			ReadOnlySpan<char> number = default;
			bool isAfterGap = false;
			bool isNumberAfterGap = false;
			while (!lines.IsFull && TakeRow(ref text, out var row))
			{
				if (row.IsEmpty)
				{
					isAfterGap = true;
					continue;
				}
				if (TryReadStart(row, needsHours: true, out long next))
				{
					lines.Add(start);
					start = next;
					number = default;
				}
				else if (start >= 0)
				{
					lines.Append(number);
					number = default;
					if (row.ContainsAnyExceptInRange('0', '9'))
					{
						lines.Append(row);
					}
					else
					{
						number = row;
						isNumberAfterGap = isAfterGap;
					}
				}
				isAfterGap = false;
			}
			if (!isNumberAfterGap) lines.Append(number);
			lines.Add(start);
		}

		private static void ReadWebVtt(ReadOnlySpan<char> text, Collector lines)
		{
			long start = -1;
			// The header and the notes and styles go on until an empty row.
			bool isSkipping = true;
			while (!lines.IsFull && TakeRow(ref text, out var row))
			{
				if (row.IsEmpty)
				{
					lines.Add(start);
					start = -1;
					isSkipping = false;
				}
				else if (TryReadStart(row, needsHours: false, out long next))
				{
					lines.Add(start);
					start = next;
					isSkipping = false;
				}
				else if (start >= 0)
				{
					lines.Append(row);
				}
				else if (!isSkipping)
				{
					isSkipping = row.StartsWith("NOTE", StringComparison.Ordinal) ||
						row.StartsWith("STYLE", StringComparison.Ordinal) ||
						row.StartsWith("REGION", StringComparison.Ordinal);
				}
			}
			lines.Add(start);
		}

		private static void ReadSubStationAlpha(ReadOnlySpan<char> text, Collector lines)
		{
			int startField = 1;
			int textField = 9;
			bool isInEvents = false;
			while (!lines.IsFull && TakeRow(ref text, out var row))
			{
				if (row.StartsWith("[", StringComparison.Ordinal))
				{
					isInEvents = row.StartsWith("[Events]", StringComparison.OrdinalIgnoreCase);
				}
				else if (isInEvents && row.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
				{
					ReadFormat(row["Format:".Length..], ref startField, ref textField);
				}
				else if (row.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
				{
					var rest = row["Dialogue:".Length..];
					long start = -1;
					int field = 0;
					while (field < textField)
					{
						int comma = rest.IndexOf(',');
						if (comma < 0) break;
						if (field == startField)
						{
							var time = rest[..comma];
							if (!TryReadTime(ref time, needsHours: true, fractionUnitMs: 10, out start)) start = -1;
						}
						rest = rest[(comma + 1)..];
						field++;
					}
					if (field < textField || start < 0) continue;
					lines.Append(rest);
					lines.Add(start);
				}
			}
		}

		private static void ReadFormat(ReadOnlySpan<char> fields, ref int startField, ref int textField)
		{
			int start = -1;
			int text = -1;
			int index = 0;
			foreach (var range in fields.Split(','))
			{
				var name = fields[range].Trim();
				if (name.Equals("Start", StringComparison.OrdinalIgnoreCase)) start = index;
				else if (name.Equals("Text", StringComparison.OrdinalIgnoreCase)) text = index;
				index++;
			}
			if (start < 0 || text <= start) return;
			startField = start;
			textField = text;
		}

		private static bool TakeRow(scoped ref ReadOnlySpan<char> text, out ReadOnlySpan<char> row)
		{
			row = default;
			if (text.IsEmpty) return false;
			int end = text.IndexOfAny('\r', '\n');
			if (end < 0)
			{
				row = text.Trim();
				text = default;
				return true;
			}
			row = text[..end].Trim();
			text = text[(end + (text[end..].StartsWith("\r\n", StringComparison.Ordinal) ? 2 : 1))..];
			return true;
		}

		/// <summary>Reads a row like <c>00:01:02,500 --> 00:01:04,000</c>.</summary>
		private static bool TryReadStart(ReadOnlySpan<char> row, bool needsHours, out long startMs)
		{
			if (!TryReadTime(ref row, needsHours, fractionUnitMs: 1, out startMs)) return false;
			row = row.TrimStart();
			if (!row.StartsWith("-->", StringComparison.Ordinal)) return false;
			row = row[3..];
			return TryReadTime(ref row, needsHours, fractionUnitMs: 1, out _);
		}

		private static bool TryReadTime(ref ReadOnlySpan<char> text, bool needsHours, int fractionUnitMs, out long ms)
		{
			ms = 0;
			if (!TryReadNumber(ref text, out long value)) return false;
			long total = value;
			int parts = 1;
			while (parts < 3 && !text.IsEmpty && text[0] == ':')
			{
				text = text[1..];
				if (!TryReadNumber(ref text, out value)) return false;
				total = total * 60 + value;
				parts++;
			}
			if (parts < (needsHours ? 3 : 2)) return false;
			ms = total * 1000;
			if (text.Length > 1 && text[0] is '.' or ',' && char.IsAsciiDigit(text[1]))
			{
				text = text[1..];
				int digits = text.IndexOfAnyExceptInRange('0', '9');
				if (digits < 0) digits = text.Length;
				ms += long.Parse(text[..Math.Min(3, digits)], NumberStyles.None, CultureInfo.InvariantCulture) * (digits < 3 ? fractionUnitMs : 1);
				text = text[digits..];
			}
			return true;
		}

		private static bool TryReadNumber(ref ReadOnlySpan<char> text, out long value)
		{
			text = text.TrimStart();
			int digits = text.IndexOfAnyExceptInRange('0', '9');
			if (digits < 0) digits = text.Length;
			value = 0;
			if (digits is 0 or > 9) return false;
			value = long.Parse(text[..digits], NumberStyles.None, CultureInfo.InvariantCulture);
			text = text[digits..];
			return true;
		}

		private sealed class Collector(SubtitleTextFormat format, bool hasEntities)
		{
			// Formatting counts here, but not in the text.
			private const int MaxRawLength = 8 * MaxTextLength;

			private readonly List<SubtitleLine> _lines = new();
			private readonly StringBuilder _raw = new();
			private readonly StringBuilder _shown = new();
			private bool _isSorted = true;

			internal bool IsCut { get; set; }
			internal bool IsFull { get; private set; }

			internal void Append(ReadOnlySpan<char> row)
			{
				if (row.IsEmpty) return;
				if (_raw.Length > 0) _raw.Append('\n');
				int room = Math.Max(0, MaxRawLength - _raw.Length);
				if (row.Length > room)
				{
					row = row[..room];
					IsCut = true;
				}
				_raw.Append(row);
			}

			/// <summary>Ends the line whose rows have come. Nothing is added for a negative start, or when there is nothing to read.</summary>
			internal void Add(long startMs)
			{
				var text = startMs < 0 || _raw.Length == 0 ? string.Empty : ToShownText();
				_raw.Clear();
				if (text.Length == 0) return;
				if (_lines.Count == MaxLines)
				{
					IsCut = true;
					IsFull = true;
					return;
				}
				if (_lines.Count > 0 && _lines[^1].StartMs > startMs) _isSorted = false;
				_lines.Add(new SubtitleLine(startMs, text));
			}

			internal SubtitleLineList ToList() =>
				new(_isSorted ? _lines : _lines.OrderBy(l => l.StartMs).ToList(), IsCut);

			private string ToShownText()
			{
				_shown.Clear();
				var raw = _raw.ToString().AsSpan();
				bool isDrawing = false;
				while (!raw.IsEmpty)
				{
					char c = raw[0];
					if (format == SubtitleTextFormat.SubStationAlpha)
					{
						if (c == '{' && TryTakeUntil(ref raw, OverrideEnds, '}', out var codes))
						{
							isDrawing = ReadsAsDrawing(codes, isDrawing);
							continue;
						}
						if (c == '\\' && raw.Length > 1 && raw[1] is 'N' or 'n' or 'h')
						{
							_shown.Append(' ');
							raw = raw[2..];
							continue;
						}
					}
					else if (c == '<' && raw.Length > 1 && IsTagStart(raw[1]) && TryTakeUntil(ref raw, TagEnds, '>', out var tag))
					{
						if (tag.StartsWith("br", StringComparison.OrdinalIgnoreCase)) _shown.Append(' ');
						continue;
					}
					else if (c == '{' && raw.Length > 1 && raw[1] == '\\' && TryTakeUntil(ref raw, OverrideEnds, '}', out _))
					{
						continue;
					}
					if (!isDrawing) _shown.Append(c);
					raw = raw[1..];
				}

				var text = _shown.ToString();
				return OnOneRow(hasEntities && text.Contains('&') ? WebUtility.HtmlDecode(text) : text);
			}

			private bool IsTagStart(char c) =>
				c == '/' || char.IsAsciiLetter(c) || (format == SubtitleTextFormat.WebVtt && char.IsAsciiDigit(c));

			/// <summary>Takes a bracket with its content. One that is not closed before the next one opens is text.</summary>
			private static bool TryTakeUntil(ref ReadOnlySpan<char> raw, SearchValues<char> ends, char close, out ReadOnlySpan<char> content)
			{
				content = default;
				int end = raw[1..].IndexOfAny(ends);
				if (end < 0 || raw[end + 1] != close) return false;
				content = raw[1..(end + 1)];
				raw = raw[(end + 2)..];
				return true;
			}

			/// <summary><c>\p1</c> begins a drawing, and <c>\p0</c> ends it. What is between them are its points.</summary>
			private static bool ReadsAsDrawing(ReadOnlySpan<char> codes, bool isDrawing)
			{
				while (codes.IndexOf("\\p", StringComparison.Ordinal) is >= 0 and var at)
				{
					codes = codes[(at + 2)..];
					if (!codes.IsEmpty && char.IsAsciiDigit(codes[0])) isDrawing = codes[0] != '0';
				}
				return isDrawing;
			}

			private string OnOneRow(string text)
			{
				_shown.Clear();
				bool needsSpace = false;
				foreach (char c in text)
				{
					if (char.IsWhiteSpace(c) || char.IsControl(c))
					{
						needsSpace = _shown.Length > 0;
						continue;
					}
					if (needsSpace) _shown.Append(' ');
					needsSpace = false;
					_shown.Append(c);
				}
				if (_shown.Length > MaxTextLength)
				{
					_shown.Length = char.IsHighSurrogate(_shown[MaxTextLength - 1]) ? MaxTextLength - 1 : MaxTextLength;
					IsCut = true;
				}
				return _shown.ToString();
			}
		}
	}

	/// <summary>Why there is no list of a track's lines.</summary>
	internal enum SubtitleProblem
	{
		None,
		IsPicture,
		UnknownKind,
		NeedsFfmpeg,
		Unreadable
	}

	internal readonly record struct SubtitleReading(SubtitleLineList? List, SubtitleProblem Problem);

	/// <summary>Where the lines of one of LibVLC's subtitle tracks are: in a file of their own, or in a stream of the video.</summary>
	/// <param name="StreamIndex">The stream's place in the video, as FFmpeg counts, or -1.</param>
	internal sealed record SubtitleSource(string Name, string? FilePath, int StreamIndex, string Codec)
	{
		internal static readonly TimeSpan StreamTimeout = TimeSpan.FromMinutes(10);

		/// <summary>
		/// LibVLC lists the tracks of the video first, and then the files in the order in which it got them.
		/// </summary>
		/// <param name="streams">The subtitle streams of the video, or null when nobody could ask FFmpeg.</param>
		internal static IReadOnlyList<SubtitleSource> FromTracks(
			IReadOnlyList<MediaTrackInfo> tracks,
			IReadOnlyList<MediaStreamInfo>? streams,
			IReadOnlyList<string> files)
		{
			// LibVLC finds these in the pictures while it plays, and adds them behind the others.
			int listed = tracks.Count(t => !IsClosedCaption(t));
			int firstFile = Math.Max(streams?.Count ?? 0, listed - files.Count);
			var sources = new List<SubtitleSource>(tracks.Count);
			int place = 0;
			foreach (var track in tracks)
			{
				if (IsClosedCaption(track))
				{
					sources.Add(new SubtitleSource(track.Name, null, -1, string.Empty));
					continue;
				}
				if (place >= firstFile && place - firstFile < files.Count)
				{
					var file = files[place - firstFile];
					sources.Add(new SubtitleSource(Path.GetFileName(file), file, -1, string.Empty));
				}
				else
				{
					var stream = streams != null && place < streams.Count ? streams[place] : null;
					sources.Add(new SubtitleSource(track.Name, null, stream?.Index ?? -1, stream?.Codec ?? string.Empty));
				}
				place++;
			}
			return sources;
		}

		private static bool IsClosedCaption(MediaTrackInfo track) =>
			track.Name.Contains("Closed captions", StringComparison.OrdinalIgnoreCase);

		/// <summary>Whether its lines can be listed, as far as its kind tells.</summary>
		internal bool IsText => FilePath != null ? FormatOfFile != null : StreamIndex >= 0 && !IsPictureCodec;

		private bool IsPictureCodec => Codec is "dvd_subtitle" or "dvb_subtitle" or "hdmv_pgs_subtitle" or "xsub";

		private SubtitleTextFormat? FormatOfFile => Path.GetExtension(FilePath)?.ToUpperInvariant() switch
		{
			".SRT" or ".VTT" => SubtitleTextFormat.SubRip,
			".ASS" or ".SSA" => SubtitleTextFormat.SubStationAlpha,
			_ => null
		};

		internal async Task<SubtitleReading> ReadAsync(string mediaFilePath, string? ffmpegPath, CancellationToken cancellationToken)
		{
			try
			{
				if (FilePath != null)
				{
					if (FormatOfFile is not { } usual) return new SubtitleReading(null, SubtitleProblem.UnknownKind);
					var file = await Task.Run(() => ReadFile(FilePath, usual), cancellationToken).ConfigureAwait(false);
					return new SubtitleReading(file, SubtitleProblem.None);
				}
				if (IsPictureCodec) return new SubtitleReading(null, SubtitleProblem.IsPicture);
				if (string.IsNullOrWhiteSpace(ffmpegPath)) return new SubtitleReading(null, SubtitleProblem.NeedsFfmpeg);
				if (StreamIndex < 0) return new SubtitleReading(null, SubtitleProblem.UnknownKind);
				var stream = await ReadStreamAsync(mediaFilePath, ffmpegPath, cancellationToken).ConfigureAwait(false);
				return new SubtitleReading(stream, stream == null ? SubtitleProblem.Unreadable : SubtitleProblem.None);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or System.ComponentModel.Win32Exception)
			{
				Logger.Log(Logger.Level.Warning, $"Could not read the lines of {FilePath ?? mediaFilePath}: {ex.Message}");
				return new SubtitleReading(null, SubtitleProblem.Unreadable);
			}
		}

		private static SubtitleLineList ReadFile(string path, SubtitleTextFormat usual)
		{
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			var bytes = new byte[Math.Min(stream.Length, SubtitleLineParser.MaxBytes)];
			int length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
			var text = SubtitleLineParser.Decode(bytes.AsSpan(0, length));
			var format = usual == SubtitleTextFormat.SubStationAlpha ? usual : SubtitleLineParser.DetectFormat(text);
			return SubtitleLineParser.Parse(text, format, isCut: stream.Length > SubtitleLineParser.MaxBytes);
		}

		private async Task<SubtitleLineList?> ReadStreamAsync(string mediaFilePath, string ffmpegPath, CancellationToken cancellationToken)
		{
			// Whatever has a form of its own is copied, so that nothing gets lost or doubled in a conversion.
			var (format, codec, muxer) = Codec switch
			{
				"ass" or "ssa" => (SubtitleTextFormat.SubStationAlpha, "copy", "ass"),
				"webvtt" => (SubtitleTextFormat.WebVtt, "copy", "webvtt"),
				"subrip" => (SubtitleTextFormat.SubRip, "copy", "srt"),
				_ => (SubtitleTextFormat.SubRip, "srt", "srt")
			};
			var result = await FfmpegProcessRunner.RunForBytesAsync(
				ffmpegPath,
				new[]
				{
					"-hide_banner", "-loglevel", "error", "-nostdin",
					"-i", mediaFilePath,
					"-map", string.Create(CultureInfo.InvariantCulture, $"0:{StreamIndex}"),
					"-map_metadata", "-1",
					"-c:s", codec, "-f", muxer, "pipe:1"
				},
				SubtitleLineParser.MaxBytes,
				StreamTimeout,
				cancellationToken,
				keepsBeginning: true).ConfigureAwait(false);
			if (result.ExitCode != 0 && result.StandardOutput.Length == 0)
			{
				Logger.Log(Logger.Level.Warning, $"FFmpeg could not read stream {StreamIndex} ({Codec}) of {mediaFilePath}: {result.StandardError.Trim()}");
				return null;
			}
			return await Task.Run(
				() => SubtitleLineParser.Parse(
					SubtitleLineParser.Decode(result.StandardOutput),
					format,
					isCut: result.StandardOutput.Length == SubtitleLineParser.MaxBytes,
					hasEntities: codec == "copy"),
				cancellationToken).ConfigureAwait(false);
		}
	}
}
