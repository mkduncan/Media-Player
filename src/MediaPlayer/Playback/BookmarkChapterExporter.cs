using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	internal sealed record BookmarkChapterExportResult(
		bool Succeeded,
		string? OutputPath,
		int ChapterCount,
		string Message);

	/// <summary>
	/// Exports saved bookmarks as embedded chapters into a copy of the media file via FFmpeg
	/// stream copy (<c>-c copy</c>) without modifying the source file.
	/// </summary>
	internal static class BookmarkChapterExporter
	{
		private static readonly HashSet<string> MatroskaExtensions = new(StringComparer.OrdinalIgnoreCase)
		{
			".mkv", ".mka"
		};

		private static readonly HashSet<string> QuickTimeExtensions = new(StringComparer.OrdinalIgnoreCase)
		{
			".mp4", ".m4v", ".m4a", ".mov"
		};

		/// <summary>An export has no time limit as a whole; it stops when FFmpeg makes no progress for this long.</summary>
		private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

		private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

		internal static bool IsQuickTimeContainer(string filePath) =>
			QuickTimeExtensions.Contains(Path.GetExtension(filePath));

		internal static bool SupportsChapterContainer(string filePath)
		{
			var ext = Path.GetExtension(filePath);
			return MatroskaExtensions.Contains(ext) || QuickTimeExtensions.Contains(ext);
		}

		internal static string BuildDefaultOutputPath(string sourceFilePath)
		{
			var dir = Path.GetDirectoryName(sourceFilePath) ?? string.Empty;
			var stem = Path.GetFileNameWithoutExtension(sourceFilePath);
			var ext = Path.GetExtension(sourceFilePath);
			var outputExt = SupportsChapterContainer(sourceFilePath) ? ext : ".mkv";
			return Path.Combine(dir, $"{stem}_chapters{outputExt}");
		}

		internal static string EscapeFfmetadataValue(string? value)
		{
			if (string.IsNullOrEmpty(value)) return string.Empty;
			var normalized = value
				.Replace("\r\n", " ", StringComparison.Ordinal)
				.Replace('\r', ' ')
				.Replace('\n', ' ')
				.Trim();
			var sb = new StringBuilder(normalized.Length + 8);
			foreach (var ch in normalized)
			{
				if (ch == '\\' || ch == '=' || ch == ';' || ch == '#')
				{
					sb.Append('\\');
				}
				sb.Append(ch);
			}
			return sb.ToString();
		}

		internal static string BuildFfmetadataContent(
			IReadOnlyList<VideoBookmark> bookmarks,
			long durationMs,
			bool includeZeroStartLeadIn)
		{
			var ordered = bookmarks
				.OrderBy(b => b.PositionMs)
				.ThenBy(b => b.Id)
				.ToList();

			var starts = new long[ordered.Count];
			long prevStart = -1L;
			for (int i = 0; i < ordered.Count; i++)
			{
				long startMs = Math.Max(0L, ordered[i].PositionMs);
				if (startMs <= prevStart)
				{
					startMs = prevStart + 1L;
				}
				starts[i] = startMs;
				prevStart = startMs;
			}

			var sb = new StringBuilder();
			sb.Append(";FFMETADATA1\n");

			if (includeZeroStartLeadIn && starts.Length > 0 && starts[0] > 0L)
			{
				sb.Append("[CHAPTER]\n");
				sb.Append("TIMEBASE=1/1000\n");
				sb.Append("START=0\n");
				sb.Append("END=").Append(starts[0].ToString(CultureInfo.InvariantCulture)).Append('\n');
				sb.Append("title=\n");
			}

			for (int i = 0; i < ordered.Count; i++)
			{
				long startMs = starts[i];
				long endMs = i < ordered.Count - 1
					? starts[i + 1]
					: Math.Max(durationMs, startMs + 1000L);
				sb.Append("[CHAPTER]\n");
				sb.Append("TIMEBASE=1/1000\n");
				sb.Append("START=").Append(startMs.ToString(CultureInfo.InvariantCulture)).Append('\n');
				sb.Append("END=").Append(endMs.ToString(CultureInfo.InvariantCulture)).Append('\n');
				sb.Append("title=").Append(EscapeFfmetadataValue(ordered[i].Name)).Append('\n');
			}

			return sb.ToString();
		}

		internal static bool PathsReferToSameFile(string pathA, string pathB)
		{
			if (string.Equals(pathA, pathB, StringComparison.OrdinalIgnoreCase))
			{
				return true;
			}
			try
			{
				if (!File.Exists(pathA) || !File.Exists(pathB))
				{
					return false;
				}
				var resolvedA = new FileInfo(pathA).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? pathA;
				var resolvedB = new FileInfo(pathB).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? pathB;
				return string.Equals(resolvedA, resolvedB, StringComparison.OrdinalIgnoreCase);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
			{
				return false;
			}
		}

		internal static async Task<BookmarkChapterExportResult> ExportAsync(
			string sourceFilePath,
			string destinationFilePath,
			IReadOnlyList<VideoBookmark> bookmarks,
			long knownDurationMs,
			CancellationToken cancellationToken,
			IProgress<int>? percentProgress = null)
		{
			if (bookmarks == null || bookmarks.Count == 0)
			{
				return new BookmarkChapterExportResult(false, null, 0, UiStrings.Get("Status_NoBookmarksForVideo"));
			}
			if (!PathValidator.TryGetLocalFilePath(sourceFilePath, out var normSource) || !File.Exists(normSource))
			{
				return new BookmarkChapterExportResult(false, null, 0, UiStrings.Get("Status_ExportChaptersSourceMissing"));
			}
			if (!PathValidator.TryGetLocalFilePath(destinationFilePath, out var normDest))
			{
				return new BookmarkChapterExportResult(false, null, 0, UiStrings.Get("Status_ExportChaptersInvalidPath"));
			}
			if (PathsReferToSameFile(normSource, normDest))
			{
				return new BookmarkChapterExportResult(false, null, 0, UiStrings.Get("Status_ExportChaptersSameFile"));
			}

			var destDir = Path.GetDirectoryName(normDest);
			if (string.IsNullOrWhiteSpace(destDir) || !Directory.Exists(destDir))
			{
				return new BookmarkChapterExportResult(false, null, 0, UiStrings.Get("Status_ExportChaptersInvalidPath"));
			}

			var ffmpegPath = FfmpegBinaryResolver.GetFfmpegPath();
			if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
			{
				return new BookmarkChapterExportResult(false, null, 0, UiStrings.Get("Status_ExportChaptersMissingFfmpeg"));
			}

			MediaProbeResult? probe = null;
			try
			{
				probe = await FfmpegProcessRunner.AnalyseMediaAsync(normSource, cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				return new BookmarkChapterExportResult(false, null, 0, UiStrings.Get("Status_ExportChaptersCanceled"));
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"The streams of {normSource} are not known: {ex.Message}");
			}
			long durationMs = knownDurationMs > 0 ? knownDurationMs : Math.Max(0L, probe?.DurationMs ?? 0L);

			bool isQuickTime = IsQuickTimeContainer(normDest);
			var metadataContent = BuildFfmetadataContent(bookmarks, durationMs, includeZeroStartLeadIn: isQuickTime);
			var metaTempPath = Path.Combine(Path.GetTempPath(), $"mp-chapters-{Guid.NewGuid():N}.ffmeta");
			var destStem = Path.GetFileNameWithoutExtension(normDest);
			var destExt = Path.GetExtension(normDest);
			var tempOutPath = Path.Combine(destDir, $"{destStem}.tmp.{Guid.NewGuid():N}{destExt}");

			try
			{
				await File.WriteAllTextAsync(metaTempPath, metadataContent, Utf8NoBom, cancellationToken).ConfigureAwait(false);

				using var streams = await CopiedStreams.CreateAsync(ffmpegPath, normSource, probe, tempOutPath, cancellationToken).ConfigureAwait(false);
				var args = new List<string>
				{
					"-y",
					"-hide_banner",
					"-loglevel", "error",
					"-nostdin",
					"-nostats",
					"-progress", "pipe:1",
					"-i", normSource
				};
				// Data tracks (e.g. the chapter track of a QuickTime file) are left out: Matroska takes none, and an
				// MP4 or MOV file gets a new one for the new chapters.
				streams.AddInputs(args, seekSeconds: 0.0, cutSeconds: 0.0);
				int metadataInput = args.Count(a => a == "-i");
				args.Add("-i");
				args.Add(metaTempPath);
				streams.AddStreams(args);
				args.AddRange(new[]
				{
					"-map_metadata", "0",
					"-map_chapters", metadataInput.ToString(CultureInfo.InvariantCulture),
					tempOutPath
				});

				var progress = new FfmpegProgressReader(durationMs, percentProgress);
				var result = await FfmpegProcessRunner.RunWithProgressAsync(
					ffmpegPath,
					args,
					StallTimeout,
					progress.ReadLine,
					cancellationToken).ConfigureAwait(false);

				if (result.ExitCode != 0)
				{
					var stderr = string.IsNullOrWhiteSpace(result.StandardError)
						? "(no stderr)"
						: result.StandardError.Trim();
					Logger.Log(Logger.Level.Warning, $"Chapter export failed for {normDest} (ffmpeg exit {result.ExitCode}): {stderr}");
					return new BookmarkChapterExportResult(
						false,
						null,
						0,
						UiStrings.Get("Status_ExportChaptersFailed"));
				}

				if (!File.Exists(tempOutPath) || new FileInfo(tempOutPath).Length == 0)
				{
					Logger.Log(Logger.Level.Warning, $"Chapter export produced no output file for {normDest}.");
					return new BookmarkChapterExportResult(
						false,
						null,
						0,
						UiStrings.Get("Status_ExportChaptersFailed"));
				}

				File.Move(tempOutPath, normDest, overwrite: true);
				var message = UiStrings.Format("Status_ExportedBookmarksAsChapters", bookmarks.Count, Path.GetFileName(normDest));
				return new BookmarkChapterExportResult(true, normDest, bookmarks.Count, message);
			}
			catch (OperationCanceledException)
			{
				return new BookmarkChapterExportResult(false, null, 0, UiStrings.Get("Status_ExportChaptersCanceled"));
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException)
			{
				Logger.Log(Logger.Level.Warning, $"Chapter export failed for {normDest}: {ex.Message}");
				return new BookmarkChapterExportResult(
					false,
					null,
					0,
					UiStrings.Get("Status_ExportChaptersFailed"));
			}
			finally
			{
				TryDeleteFile(metaTempPath);
				TryDeleteFile(tempOutPath);
			}
		}

		private static void TryDeleteFile(string path)
		{
			// A process that was just stopped can hold its output file open for a moment.
			for (int attemptsLeft = 10; ; attemptsLeft--)
			{
				try
				{
					File.Delete(path);
					return;
				}
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
				{
					if (attemptsLeft == 1)
					{
						Logger.Log(Logger.Level.Warning, $"Could not delete temporary file {path}: {ex.Message}");
						return;
					}
					Thread.Sleep(50);
				}
			}
		}
	}

	/// <summary>Reads the <c>key=value</c> lines of FFmpeg's <c>-progress</c> output and reports whole percent.</summary>
	internal sealed class FfmpegProgressReader(long durationMs, IProgress<int>? percentProgress)
	{
		private long _outTimeUs = -1;
		private long _totalSize = -1;
		private int _percent = -1;

		/// <summary>Returns true when the line shows that FFmpeg has got further since the last such line.</summary>
		internal bool ReadLine(string line)
		{
			if (TryReadValue(line, "total_size=", out long totalSize))
			{
				bool grew = totalSize > _totalSize;
				_totalSize = totalSize;
				return grew;
			}
			if (!TryReadValue(line, "out_time_us=", out long outTimeUs) || outTimeUs <= _outTimeUs)
			{
				return false;
			}
			_outTimeUs = outTimeUs;
			if (durationMs > 0)
			{
				int percent = (int)Math.Min(100.0, outTimeUs / 10.0 / durationMs);
				if (percent > _percent)
				{
					_percent = percent;
					percentProgress?.Report(percent);
				}
			}
			return true;
		}

		private static bool TryReadValue(string line, string key, out long value)
		{
			value = 0;
			return line.StartsWith(key, StringComparison.Ordinal) &&
				long.TryParse(line.AsSpan(key.Length), NumberStyles.None, CultureInfo.InvariantCulture, out value);
		}
	}
}
