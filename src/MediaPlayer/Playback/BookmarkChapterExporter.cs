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
			CancellationToken cancellationToken)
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

			long durationMs = knownDurationMs > 0 ? knownDurationMs : 0L;
			if (durationMs <= 0)
			{
				try
				{
					var probe = await FfmpegProcessRunner.AnalyseMediaAsync(normSource, cancellationToken).ConfigureAwait(false);
					if (probe.DurationMs > 0)
					{
						durationMs = probe.DurationMs;
					}
				}
				catch (OperationCanceledException)
				{
					return new BookmarkChapterExportResult(false, null, 0, UiStrings.Get("Status_ExportChaptersCanceled"));
				}
				catch
				{
					durationMs = 0L;
				}
			}

			bool isQuickTime = IsQuickTimeContainer(normDest);
			var metadataContent = BuildFfmetadataContent(bookmarks, durationMs, includeZeroStartLeadIn: isQuickTime);
			var metaTempPath = Path.Combine(Path.GetTempPath(), $"mp-chapters-{Guid.NewGuid():N}.ffmeta");
			var destStem = Path.GetFileNameWithoutExtension(normDest);
			var destExt = Path.GetExtension(normDest);
			var tempOutPath = Path.Combine(destDir, $"{destStem}.tmp.{Guid.NewGuid():N}{destExt}");

			try
			{
				await File.WriteAllTextAsync(metaTempPath, metadataContent, Utf8NoBom, cancellationToken).ConfigureAwait(false);

				var args = new List<string>
				{
					"-y",
					"-hide_banner",
					"-loglevel", "error",
					"-i", normSource,
					"-i", metaTempPath,
					"-map", "0",
					// Exclude obsolete source data/chapter tracks (e.g. QuickTime bin_data) for both MP4/MOV
					// re-exports and MP4/MOV -> Matroska exports where matroskaenc rejects data streams.
					"-map", "-0:d",
					"-map_metadata", "0",
					"-map_chapters", "1",
					"-c", "copy",
					tempOutPath
				};

				var result = await FfmpegProcessRunner.RunAsync(
					ffmpegPath,
					args,
					TimeSpan.FromMinutes(2),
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
			try
			{
				if (File.Exists(path))
				{
					File.Delete(path);
				}
			}
			catch
			{
				// Best-effort cleanup of temp files.
			}
		}
	}
}
