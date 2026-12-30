using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MediaPlayer
{
	/// <summary>
	/// The FFmpeg arguments that keep every stream of a file in a copy of it. FFmpeg's own <c>-map 0 -c copy</c> loses a
	/// cover picture as soon as the copy does not begin at the start of the file, writes it to Matroska as a second video
	/// track, and fails on the text subtitles of an MP4 file there.
	/// </summary>
	internal sealed class CopiedStreams : IDisposable
	{
		/// <summary>The part of the source, in seconds, to which its text subtitles are cut.</summary>
		internal readonly record struct Range(double StartSeconds, double EndSeconds);

		/// <summary>A subtitle that is on the screen when a clip begins is looked for so far before it.</summary>
		private const double LongestSubtitleSeconds = 30.0;

		private sealed record Cover(string FilePath, string FileName, string MimeType);

		private static readonly TimeSpan CoverTimeout = TimeSpan.FromSeconds(20);
		private static readonly TimeSpan SubtitleTimeout = TimeSpan.FromMinutes(2);

		/// <summary>
		/// FFmpeg copies the streams as it does by itself, except that data streams are left out, and a cover too when the
		/// video is encoded.
		/// </summary>
		internal static CopiedStreams Unknown { get; } = new(Array.Empty<MediaStreamInfo>(), toMatroska: false);

		private readonly IReadOnlyList<MediaStreamInfo> _streams;
		private readonly List<Cover> _covers = new();
		private readonly bool _toMatroska;
		private string? _subtitleFilePath;
		private double _subtitleFileBegins;
		private bool _cutsSubtitles;

		private CopiedStreams(MediaProbeResult probe, bool toMatroska)
			: this(
				probe.Streams
					.Where(s => (s.Type is "video" or "audio" or "subtitle" || (s.Type == "attachment" && toMatroska)) && !s.IsAttachedPicture)
					.OrderBy(s => s.Type == "attachment")
					.ToList(),
				toMatroska)
		{
		}

		private CopiedStreams(IReadOnlyList<MediaStreamInfo> streams, bool toMatroska)
		{
			_streams = streams;
			_toMatroska = toMatroska;
		}

		/// <param name="range">
		/// With it, a text subtitle that is on the screen at the beginning of the range begins there, and none is longer than
		/// the range. FFmpeg by itself leaves out a subtitle that began before.
		/// </param>
		internal static async Task<CopiedStreams> CreateAsync(
			string ffmpegPath,
			string sourceFilePath,
			MediaProbeResult? probe,
			string outputFilePath,
			CancellationToken cancellationToken,
			Range? range = null)
		{
			if (probe == null) return Unknown;
			var result = new CopiedStreams(probe, IsMatroska(outputFilePath)) { _cutsSubtitles = range != null };
			try
			{
				await result.ExtractCoversAsync(ffmpegPath, sourceFilePath, probe, outputFilePath, cancellationToken).ConfigureAwait(false);
				await result.WriteSubtitlesAsync(ffmpegPath, sourceFilePath, range, cancellationToken).ConfigureAwait(false);
				return result;
			}
			catch
			{
				result.Dispose();
				throw;
			}
		}

		/// <summary>The streams of one of several parts, which is a Matroska file. The covers come when the parts are joined.</summary>
		internal static async Task<CopiedStreams> CreateForPartAsync(
			string ffmpegPath,
			string sourceFilePath,
			MediaProbeResult probe,
			Range range,
			CancellationToken cancellationToken)
		{
			var result = new CopiedStreams(probe, toMatroska: true) { _cutsSubtitles = true };
			try
			{
				await result.WriteSubtitlesAsync(ffmpegPath, sourceFilePath, range, cancellationToken).ConfigureAwait(false);
				return result;
			}
			catch
			{
				result.Dispose();
				throw;
			}
		}

		/// <summary>The streams of the file into which such parts are joined, with <see cref="AddJoinedStreams"/>.</summary>
		internal static async Task<CopiedStreams> CreateForJoinAsync(
			string ffmpegPath,
			string sourceFilePath,
			MediaProbeResult probe,
			string outputFilePath,
			CancellationToken cancellationToken)
		{
			var result = new CopiedStreams(probe, IsMatroska(outputFilePath));
			try
			{
				await result.ExtractCoversAsync(ffmpegPath, sourceFilePath, probe, outputFilePath, cancellationToken).ConfigureAwait(false);
				return result;
			}
			catch
			{
				result.Dispose();
				throw;
			}
		}

		private static bool IsMatroska(string filePath) => Path.GetExtension(filePath).ToUpperInvariant() is ".MKV" or ".MKA";

		/// <summary>The places of the copied video tracks among the streams of the output, as FFmpeg's stream specifiers.</summary>
		internal IReadOnlyList<string> VideoSpecifiers => _streams.Count == 0
			? new[] { "v" }
			: _streams.Select((s, i) => (s.Type, i))
				.Where(s => s.Type == "video")
				.Select(s => s.i.ToString(CultureInfo.InvariantCulture))
				.ToList();

		/// <summary>
		/// Adds the subtitles that have a file of their own and the covers as inputs, after the source. The source is read from
		/// <paramref name="seekSeconds"/> on (its option <c>-ss</c>), and <paramref name="cutSeconds"/> is the output option
		/// <c>-ss</c>, which also drops a picture from before it.
		/// </summary>
		internal void AddInputs(List<string> args, double seekSeconds, double cutSeconds)
		{
			if (_subtitleFilePath != null)
			{
				// FFmpeg would move the first subtitle to the beginning.
				args.AddRange(new[] { "-seek_timestamp", "1", "-itsoffset" });
				args.Add((_subtitleFileBegins - seekSeconds).ToString("F6", CultureInfo.InvariantCulture));
				args.Add("-i");
				args.Add(_subtitleFilePath);
			}
			AddCoverInputs(args, cutSeconds);
		}

		private void AddCoverInputs(List<string> args, double cutSeconds)
		{
			if (_toMatroska) return;
			foreach (var cover in _covers)
			{
				args.AddRange(new[] { "-f", "image2", "-pattern_type", "none", "-framerate", "1000" });
				if (cutSeconds > 0.0)
				{
					args.Add("-itsoffset");
					args.Add((cutSeconds + 0.001).ToString("F6", CultureInfo.InvariantCulture));
				}
				args.Add("-i");
				args.Add(cover.FilePath);
			}
		}

		/// <summary>Adds the maps and codecs. What <see cref="AddInputs"/> added are the inputs from 1 on.</summary>
		internal void AddStreams(List<string> args, bool encodesVideo = false)
		{
			if (_streams.Count == 0)
			{
				// A cover would be encoded as a second video, and only the maps of the source can tell the two apart.
				args.AddRange(encodesVideo
					? new[] { "-map", "0:V?", "-map", "0:a?", "-map", "0:s?", "-map", "0:t?", "-c", "copy" }
					: new[] { "-map", "0", "-map", "-0:d", "-c", "copy" });
				return;
			}

			int written = 0;
			foreach (var stream in _streams)
			{
				args.Add("-map");
				args.Add(HasOwnFile(stream)
					? string.Create(CultureInfo.InvariantCulture, $"1:{written++}")
					: string.Create(CultureInfo.InvariantCulture, $"0:{stream.Index}"));
			}
			AddCoverMaps(args, firstInput: _subtitleFilePath == null ? 1 : 2);
			args.Add("-c");
			args.Add("copy");
			AddCoverOptions(args);
		}

		/// <summary>
		/// Adds the inputs that follow the parts (input 0, FFmpeg's list of files), the first part alone (1), and the
		/// chapters (2), and the maps and codecs. FFmpeg's list has no attachments and forgets which track is the default.
		/// </summary>
		internal void AddJoinedStreams(List<string> args)
		{
			AddCoverInputs(args, cutSeconds: 0.0);
			for (int i = 0; i < _streams.Count; i++)
			{
				args.Add("-map");
				args.Add(string.Create(CultureInfo.InvariantCulture, $"{(_streams[i].Type == "attachment" ? 1 : 0)}:{i}"));
			}
			AddCoverMaps(args, firstInput: 3);
			args.Add("-c");
			args.Add("copy");
			for (int i = 0; i < _streams.Count; i++)
			{
				if (_streams[i].Type == "attachment") continue;
				if (_streams[i].Codec == "mov_text" && !_toMatroska)
				{
					args.Add(string.Create(CultureInfo.InvariantCulture, $"-c:{i}"));
					args.Add("mov_text");
				}
				args.Add(string.Create(CultureInfo.InvariantCulture, $"-disposition:{i}"));
				args.Add(_streams[i].Disposition.Length == 0 ? "0" : _streams[i].Disposition);
			}
			AddCoverOptions(args);
		}

		private void AddCoverMaps(List<string> args, int firstInput)
		{
			if (_toMatroska) return;
			for (int i = 0; i < _covers.Count; i++)
			{
				args.Add("-map");
				args.Add(string.Create(CultureInfo.InvariantCulture, $"{firstInput + i}:0"));
			}
		}

		private void AddCoverOptions(List<string> args)
		{
			for (int i = 0; i < _covers.Count; i++)
			{
				int place = _streams.Count + i;
				if (_toMatroska)
				{
					args.Add("-attach");
					args.Add(_covers[i].FilePath);
					args.Add(string.Create(CultureInfo.InvariantCulture, $"-metadata:s:{place}"));
					args.Add($"mimetype={_covers[i].MimeType}");
					args.Add(string.Create(CultureInfo.InvariantCulture, $"-metadata:s:{place}"));
					args.Add($"filename={_covers[i].FileName}");
				}
				else
				{
					args.Add(string.Create(CultureInfo.InvariantCulture, $"-disposition:{place}"));
					args.Add("attached_pic");
				}
			}
		}

		public void Dispose()
		{
			foreach (var path in _covers.Select(c => c.FilePath).Append(_subtitleFilePath).OfType<string>())
			{
				try
				{
					File.Delete(path);
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					Logger.Log(Logger.Level.Warning, $"Could not delete temporary file {path}: {ex.Message}");
				}
			}
			_covers.Clear();
			_subtitleFilePath = null;
		}

		/// <summary>Matroska has no subtitles of this kind.</summary>
		private bool IsConverted(MediaStreamInfo stream) => _toMatroska && stream.Codec == "mov_text";

		/// <summary>Picture subtitles are copied as they are.</summary>
		private bool HasOwnFile(MediaStreamInfo stream) =>
			IsConverted(stream) ||
			(_cutsSubtitles && (_toMatroska ? stream.Codec is "subrip" or "ass" or "ssa" or "webvtt" : stream.Codec == "mov_text"));

		/// <summary>
		/// The subtitles are converted into a file of their own first. FFmpeg does not apply the output option <c>-ss</c> to
		/// the times of subtitles it converts, and they would come too late in the clip. Those of a range are cut to it on
		/// the way.
		/// </summary>
		private async Task WriteSubtitlesAsync(string ffmpegPath, string sourceFilePath, Range? range, CancellationToken cancellationToken)
		{
			var streams = _streams.Where(HasOwnFile).ToList();
			if (streams.Count == 0) return;
			_subtitleFilePath = Path.Combine(Path.GetTempPath(), $"mp-subtitles-{Guid.NewGuid():N}{(_toMatroska ? ".mkv" : ".mp4")}");
			var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-nostdin" };
			if (range is { } cut)
			{
				_subtitleFileBegins = Math.Max(0.0, cut.StartSeconds - LongestSubtitleSeconds);
				args.AddRange(new[] { "-ss", Seconds(_subtitleFileBegins) });
			}
			args.AddRange(new[] { "-i", sourceFilePath });
			// FFmpeg writes a broken Matroska file when no track has anything in it, as in a range without subtitles.
			if (_toMatroska) args.AddRange(new[] { "-f", "lavfi", "-t", "0.1", "-i", "anullsrc=r=8000:cl=mono" });
			foreach (var stream in streams)
			{
				args.Add("-map");
				args.Add(string.Create(CultureInfo.InvariantCulture, $"0:{stream.Index}"));
			}
			args.AddRange(new[] { "-map_chapters", "-1", "-c", "copy" });
			if (_toMatroska) args.AddRange(new[] { "-map", "1:a", "-c:a", "pcm_s16le" });
			for (int i = 0; i < streams.Count; i++)
			{
				if (IsConverted(streams[i])) args.AddRange(new[] { string.Create(CultureInfo.InvariantCulture, $"-c:{i}"), "srt" });
			}
			if (range is { } part)
			{
				string from = Seconds(part.StartSeconds - _subtitleFileBegins), to = Seconds(part.EndSeconds - _subtitleFileBegins);
				args.AddRange(new[]
				{
					"-t", to,
					"-bsf:s",
					$"noise=drop='lte(pts+duration,{from}/tb)'," +
					$"setts=pts='max(PTS,{from}/TB)':dts='max(DTS,{from}/TB)':duration='min(PTS+DURATION,{to}/TB)-max(PTS,{from}/TB)'"
				});
			}
			args.Add(_subtitleFilePath);
			var result = await FfmpegProcessRunner.RunAsync(ffmpegPath, args, SubtitleTimeout, cancellationToken).ConfigureAwait(false);
			if (result.ExitCode != 0)
			{
				throw new InvalidOperationException($"The subtitles could not be written (ffmpeg exit {result.ExitCode}): {result.StandardError?.Trim()}");
			}
		}

		private static string Seconds(double seconds) => seconds.ToString("F6", CultureInfo.InvariantCulture);

		private async Task ExtractCoversAsync(
			string ffmpegPath,
			string sourceFilePath,
			MediaProbeResult probe,
			string outputFilePath,
			CancellationToken cancellationToken)
		{
			var ext = Path.GetExtension(outputFilePath);
			foreach (var stream in probe.Streams.Where(s => s.IsAttachedPicture))
			{
				var type = CoverType(stream.Codec);
				// FFmpeg writes no cover to a .mov file, and only these three kinds to .mp4 and .m4v.
				if (!_toMatroska &&
					(string.Equals(ext, ".mov", StringComparison.OrdinalIgnoreCase) || type.Extension is not (".jpg" or ".png" or ".bmp")))
				{
					Logger.Log(Logger.Level.Warning, $"The cover picture ({stream.Codec}) of {sourceFilePath} cannot be kept in {ext}.");
					continue;
				}
				await ExtractCoverAsync(ffmpegPath, sourceFilePath, stream, type, cancellationToken).ConfigureAwait(false);
			}
		}

		private async Task ExtractCoverAsync(
			string ffmpegPath,
			string sourceFilePath,
			MediaStreamInfo stream,
			(string Extension, string MimeType) type,
			CancellationToken cancellationToken)
		{
			var name = string.IsNullOrWhiteSpace(stream.FileName)
				? (_covers.Count == 0 ? "cover" : string.Create(CultureInfo.InvariantCulture, $"cover{_covers.Count + 1}")) + type.Extension
				: stream.FileName;
			var cover = new Cover(
				Path.Combine(Path.GetTempPath(), $"mp-cover-{Guid.NewGuid():N}{type.Extension}"),
				name,
				string.IsNullOrWhiteSpace(stream.MimeType) ? type.MimeType : stream.MimeType);
			_covers.Add(cover);
			var result = await FfmpegProcessRunner.RunAsync(
				ffmpegPath,
				new[]
				{
					"-y", "-hide_banner", "-loglevel", "error", "-nostdin",
					"-i", sourceFilePath,
					"-map", string.Create(CultureInfo.InvariantCulture, $"0:{stream.Index}"),
					"-c", "copy", "-frames:v", "1",
					"-f", "image2", "-update", "1",
					cover.FilePath
				},
				CoverTimeout,
				cancellationToken).ConfigureAwait(false);
			if (result.ExitCode != 0 || !File.Exists(cover.FilePath))
			{
				Logger.Log(Logger.Level.Warning, $"The cover picture of {sourceFilePath} could not be read (ffmpeg exit {result.ExitCode}): {result.StandardError?.Trim()}");
				_covers.Remove(cover);
			}
		}

		private static (string Extension, string MimeType) CoverType(string codec) => codec switch
		{
			"png" => (".png", "image/png"),
			"bmp" => (".bmp", "image/bmp"),
			"gif" => (".gif", "image/gif"),
			"webp" => (".webp", "image/webp"),
			"tiff" => (".tif", "image/tiff"),
			_ => (".jpg", "image/jpeg")
		};
	}
}
