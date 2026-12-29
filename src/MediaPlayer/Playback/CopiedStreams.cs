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

		private CopiedStreams(IReadOnlyList<MediaStreamInfo> streams, bool toMatroska)
		{
			_streams = streams;
			_toMatroska = toMatroska;
		}

		internal static async Task<CopiedStreams> CreateAsync(
			string ffmpegPath,
			string sourceFilePath,
			MediaProbeResult? probe,
			string outputFilePath,
			CancellationToken cancellationToken)
		{
			if (probe == null) return Unknown;
			var ext = Path.GetExtension(outputFilePath);
			bool toMatroska = ext.ToUpperInvariant() is ".MKV" or ".MKA";
			var result = new CopiedStreams(
				probe.Streams
					.Where(s => (s.Type is "video" or "audio" or "subtitle" || (s.Type == "attachment" && toMatroska)) && !s.IsAttachedPicture)
					.ToList(),
				toMatroska);
			try
			{
				foreach (var stream in probe.Streams.Where(s => s.IsAttachedPicture))
				{
					var type = CoverType(stream.Codec);
					// FFmpeg writes no cover to a .mov file, and only these three kinds to .mp4 and .m4v.
					if (!toMatroska &&
						(string.Equals(ext, ".mov", StringComparison.OrdinalIgnoreCase) || type.Extension is not (".jpg" or ".png" or ".bmp")))
					{
						Logger.Log(Logger.Level.Warning, $"The cover picture ({stream.Codec}) of {sourceFilePath} cannot be kept in {ext}.");
						continue;
					}
					await result.ExtractCoverAsync(ffmpegPath, sourceFilePath, stream, type, cancellationToken).ConfigureAwait(false);
				}
				if (result._streams.Any(result.IsConverted))
				{
					await result.ConvertSubtitlesAsync(ffmpegPath, sourceFilePath, cancellationToken).ConfigureAwait(false);
				}
				return result;
			}
			catch
			{
				result.Dispose();
				throw;
			}
		}

		/// <summary>The places of the copied video tracks among the streams of the output, as FFmpeg's stream specifiers.</summary>
		internal IReadOnlyList<string> VideoSpecifiers => _streams.Count == 0
			? new[] { "v" }
			: _streams.Select((s, i) => (s.Type, i))
				.Where(s => s.Type == "video")
				.Select(s => s.i.ToString(CultureInfo.InvariantCulture))
				.ToList();

		/// <summary>
		/// Adds the converted subtitles and the covers as inputs, after the source. The source is read from
		/// <paramref name="seekSeconds"/> on (its option <c>-ss</c>), and <paramref name="cutSeconds"/> is the output option
		/// <c>-ss</c>, which also drops a picture from before it.
		/// </summary>
		internal void AddInputs(List<string> args, double seekSeconds, double cutSeconds)
		{
			if (_subtitleFilePath != null)
			{
				args.Add("-itsoffset");
				args.Add((-seekSeconds).ToString("F6", CultureInfo.InvariantCulture));
				args.Add("-i");
				args.Add(_subtitleFilePath);
			}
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

			int converted = 0;
			foreach (var stream in _streams)
			{
				args.Add("-map");
				args.Add(IsConverted(stream)
					? string.Create(CultureInfo.InvariantCulture, $"1:{converted++}")
					: string.Create(CultureInfo.InvariantCulture, $"0:{stream.Index}"));
			}
			if (!_toMatroska)
			{
				for (int i = 0; i < _covers.Count; i++)
				{
					args.Add("-map");
					args.Add(string.Create(CultureInfo.InvariantCulture, $"{1 + i}:0"));
				}
			}
			args.Add("-c");
			args.Add("copy");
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

		/// <summary>
		/// The subtitles are converted into a file of their own first. FFmpeg does not apply the output option <c>-ss</c> to
		/// the times of subtitles it converts, and they would come too late in the clip.
		/// </summary>
		private async Task ConvertSubtitlesAsync(string ffmpegPath, string sourceFilePath, CancellationToken cancellationToken)
		{
			_subtitleFilePath = Path.Combine(Path.GetTempPath(), $"mp-subtitles-{Guid.NewGuid():N}.mkv");
			var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error", "-nostdin", "-i", sourceFilePath };
			foreach (var stream in _streams.Where(IsConverted))
			{
				args.Add("-map");
				args.Add(string.Create(CultureInfo.InvariantCulture, $"0:{stream.Index}"));
			}
			args.AddRange(new[] { "-map_chapters", "-1", "-c", "srt", _subtitleFilePath });
			var result = await FfmpegProcessRunner.RunAsync(ffmpegPath, args, SubtitleTimeout, cancellationToken).ConfigureAwait(false);
			if (result.ExitCode != 0)
			{
				throw new InvalidOperationException($"The subtitles could not be converted (ffmpeg exit {result.ExitCode}): {result.StandardError?.Trim()}");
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
