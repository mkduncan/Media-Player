using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.Resources;

namespace MediaPlayer
{
	/// <summary>How the ranges of a list become one file, and why.</summary>
	internal enum ClipJoinMode
	{
		Copied,
		EncodedForExactStart,
		EncodedForVideo
	}

	/// <summary>
	/// Saves the ranges of a list as one file, in the order of the list. Each range is written as a Matroska file first: that
	/// has all tracks, also those with nothing in the range. FFmpeg's list of files (concat) puts them together without
	/// encoding anything again.
	/// </summary>
	internal static class ClipJoiner
	{
		private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

		/// <summary>The parts of one file have to be encoded in the same way, so one that cannot be copied decides for all.</summary>
		internal static ClipJoinMode ModeFor(IReadOnlyList<ClipToSave> clips) =>
			clips.Any(c => c.ExactStart) ? ClipJoinMode.EncodedForExactStart
			: clips.All(c => c.Plan.CanFollowAnotherCopy) ? ClipJoinMode.Copied
			: ClipJoinMode.EncodedForVideo;

		internal static string BuildDefaultOutputPath(string sourceFilePath) => Path.Combine(
			Path.GetDirectoryName(sourceFilePath) ?? string.Empty,
			$"{Path.GetFileNameWithoutExtension(sourceFilePath)}_clips{ClipExporter.ResolveOutputExtension(sourceFilePath)}");

		/// <param name="clips">Ranges of the same video.</param>
		/// <param name="destinationFilePath">The file. It is replaced when the new one is whole.</param>
		/// <param name="progress">Told of each part, and then of one more step in which they are joined.</param>
		internal static async Task<ClipListResult> ExportAsync(
			IReadOnlyList<ClipToSave> clips,
			string destinationFilePath,
			IProgress<ClipListProgress>? progress,
			CancellationToken cancellationToken)
		{
			static ClipListResult Refused(string message) => new(false, 0, UiStrings.Get(message));

			var first = clips[0].Plan;
			if (!File.Exists(first.SourceFilePath)) return Refused("Status_SaveClipSourceMissing");
			if (!PathValidator.TryGetLocalFilePath(destinationFilePath, out var destination)) return Refused("Status_SaveClipInvalidPath");
			if (string.IsNullOrWhiteSpace(Path.GetExtension(destination))) destination += first.OutputExtension;
			if (BookmarkChapterExporter.PathsReferToSameFile(first.SourceFilePath, destination)) return Refused("Status_SaveClipSameFile");
			var folder = Path.GetDirectoryName(destination);
			if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return Refused("Status_SaveClipInvalidPath");
			if (FfmpegBinaryResolver.GetFfmpegPath() is not { } ffmpegPath || !File.Exists(ffmpegPath)) return Refused("Status_SaveClipMissingFfmpeg");
			if (FfmpegBinaryResolver.GetFfprobePath() is not { } ffprobePath || !File.Exists(ffprobePath) || first.Probe is not { } probe)
			{
				return Refused("Status_SaveClipJoinNeedsFfprobe");
			}

			var temporary = Path.Combine(folder, $"{Path.GetFileNameWithoutExtension(destination)}.tmp.{Guid.NewGuid():N}");
			var files = new List<string>();
			string AddFile(string ending)
			{
				files.Add(temporary + ending);
				return files[^1];
			}

			try
			{
				bool encodes = ModeFor(clips) != ClipJoinMode.Copied;
				var encoder = ClipVideoEncoderChoice.None;
				if (encodes)
				{
					encoder = ClipExporter.SelectVideoEncoder(probe, await ClipExporter.GetAvailableVideoEncodersAsync(ffmpegPath, cancellationToken).ConfigureAwait(false));
					if (encoder == ClipVideoEncoderChoice.None) return Refused("Status_SaveClipNoEncoder");
				}

				var list = new StringBuilder("ffconcat version 1.0\n");
				var chapters = new List<VideoBookmark>();
				double lengthSec = 0.0;
				for (int i = 0; i < clips.Count; i++)
				{
					int number = i + 1;
					var plan = clips[i].Plan;
					var part = AddFile(string.Create(CultureInfo.InvariantCulture, $".{number}.mkv"));
					double? copyEndSec = !encodes && plan.HasExactKeyframeInfo
						? await ClipExporter.FindEndOfCopyAsync(ffprobePath, plan, cancellationToken).ConfigureAwait(false)
						: null;
					var range = ClipExporter.RangeOf(plan, encodes, copyEndSec ?? plan.RequestedEndMs / 1000.0);
					using (var streams = await CopiedStreams.CreateForPartAsync(ffmpegPath, plan.SourceFilePath, probe, range, cancellationToken).ConfigureAwait(false))
					{
						var args = encodes
							? ClipExporter.BuildExactStartArguments(plan, encoder, part, streams)
							: ClipExporter.BuildStreamCopyArguments(plan, part, streams, copyEndSec);
						if (!await ClipExporter.RunToFileAsync(
							ffmpegPath,
							args,
							part,
							(long)((range.EndSeconds - range.StartSeconds) * 1000.0),
							new Report(percent => progress?.Report(new ClipListProgress(number, clips.Count, percent))),
							cancellationToken).ConfigureAwait(false))
						{
							return Refused("Status_SaveClipFailed");
						}
					}
					if (!await ClipExporter.BeginsAsPromisedAsync(ffmpegPath, plan, encodes, part, cancellationToken).ConfigureAwait(false))
					{
						return Refused("Status_SaveClipStartMismatch");
					}

					// The next part begins where the last track of this one ends, and not before: the sound may be a little longer.
					var written = await FfmpegProcessRunner.AnalyseMediaAsync(part, cancellationToken).ConfigureAwait(false);
					double partSec = (written.DurationMs / 1000.0) - written.StartTimeSeconds;
					list.Append("file '").Append(Path.GetFileName(part).Replace("'", @"'\''", StringComparison.Ordinal)).Append("'\n");
					list.Append("duration ").Append(partSec.ToString("F6", CultureInfo.InvariantCulture)).Append('\n');
					chapters.Add(new VideoBookmark(number, plan.SourceFilePath, ChapterTitle(plan, encodes), (long)Math.Round(lengthSec * 1000.0), string.Empty));
					lengthSec += partSec;
				}

				long lengthMs = (long)Math.Round(lengthSec * 1000.0);
				var listFile = AddFile(".txt");
				await File.WriteAllTextAsync(listFile, list.ToString(), Utf8NoBom, cancellationToken).ConfigureAwait(false);
				var chapterFile = AddFile(".chapters.txt");
				await File.WriteAllTextAsync(chapterFile, BookmarkChapterExporter.BuildFfmetadataContent(chapters, lengthMs, includeZeroStartLeadIn: false), Utf8NoBom, cancellationToken).ConfigureAwait(false);
				var joined = AddFile(Path.GetExtension(destination));
				using (var streams = await CopiedStreams.CreateForJoinAsync(ffmpegPath, first.SourceFilePath, probe, joined, cancellationToken).ConfigureAwait(false))
				{
					var args = new List<string>
					{
						"-y", "-hide_banner", "-loglevel", "error", "-nostdin", "-nostats", "-progress", "pipe:1",
						"-f", "concat", "-safe", "0", "-i", listFile,
						"-i", files[0],
						"-f", "ffmetadata", "-i", chapterFile
					};
					streams.AddJoinedStreams(args);
					args.AddRange(new[] { "-map_metadata", "1", "-map_chapters", "2" });
					bool isHevc = encodes ? encoder == ClipVideoEncoderChoice.Libx265 : probe.VideoCodec == "hevc";
					if (isHevc && BookmarkChapterExporter.IsQuickTimeContainer(joined))
					{
						foreach (var video in streams.VideoSpecifiers) args.AddRange(new[] { $"-tag:{video}", "hvc1" });
					}
					args.Add(joined);
					if (!await ClipExporter.RunToFileAsync(
						ffmpegPath,
						args,
						joined,
						lengthMs,
						new Report(percent => progress?.Report(new ClipListProgress(clips.Count + 1, clips.Count, percent))),
						cancellationToken).ConfigureAwait(false))
					{
						return Refused("Status_SaveClipFailed");
					}
				}

				// FFmpeg can end without an error although it could not read a part to its end.
				var whole = await FfmpegProcessRunner.AnalyseMediaAsync(joined, cancellationToken).ConfigureAwait(false);
				if (whole.DurationMs < lengthMs - 500)
				{
					Logger.Log(Logger.Level.Warning, $"The joined clips have {whole.DurationMs} ms instead of {lengthMs} ms: {destination}");
					return Refused("Status_SaveClipFailed");
				}
				File.Move(joined, destination, overwrite: true);
				return new ClipListResult(true, clips.Count, UiStrings.Format("Status_SaveClipJoined", clips.Count, Path.GetFileName(destination)));
			}
			catch (OperationCanceledException)
			{
				return Refused("Status_SaveClipCanceled");
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or Win32Exception or JsonException)
			{
				Logger.Log(Logger.Level.Warning, $"The clips could not be saved as {destination}: {ex.Message}");
				return Refused("Status_SaveClipFailed");
			}
			finally
			{
				foreach (var file in files) ClipExporter.TryDeleteFile(file);
			}
		}

		private static string ChapterTitle(ClipKeyframePlan plan, bool encoded) => UiStrings.Format(
			"SaveClip_ChapterTitle",
			GoToTimeHelper.FormatTime(encoded || !plan.HasExactKeyframeInfo ? plan.RequestedStartMs : plan.ActualStartMs),
			GoToTimeHelper.FormatTime(plan.RequestedEndMs));

		/// <summary>Unlike <see cref="Progress{T}"/>, reports at once and in order.</summary>
		private sealed class Report(Action<int> report) : IProgress<int>
		{
			void IProgress<int>.Report(int value) => report(value);
		}
	}
}
