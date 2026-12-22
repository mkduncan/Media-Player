using System;
using System.Collections.Generic;

namespace MediaPlayer
{
	public sealed record MediaTrackPreference(
		string FilePath,
		int? AudioTrackId,
		int? AudioTrackIndex,
		string AudioTrackName,
		int? SubtitleTrackId,
		int? SubtitleTrackIndex,
		string SubtitleTrackName,
		string ExternalSubtitlePath,
		int AudioDelayMs,
		int SubtitleDelayMs,
		string UpdatedUtc,
		string ContentFingerprint = "")
	{
		public bool HasAudioTrackPreference =>
			AudioTrackId.HasValue || AudioTrackIndex.HasValue || !string.IsNullOrWhiteSpace(AudioTrackName);

		public bool HasSubtitleTrackPreference =>
			SubtitleTrackId.HasValue || SubtitleTrackIndex.HasValue || !string.IsNullOrWhiteSpace(SubtitleTrackName);

		public bool HasExternalSubtitlePreference =>
			!string.IsNullOrWhiteSpace(ExternalSubtitlePath);

		public bool IsDefault =>
			!HasAudioTrackPreference &&
			!HasSubtitleTrackPreference &&
			!HasExternalSubtitlePreference &&
			AudioDelayMs == 0 &&
			SubtitleDelayMs == 0;
	}

	internal static class MediaTrackSelectionHelper
	{
		public static (int TrackId, int? NonDisableIndex, string TrackName) CaptureTrackSelection(
			IReadOnlyList<MediaTrackInfo> tracks,
			int trackId)
		{
			if (trackId < 0)
			{
				return (-1, null, string.Empty);
			}

			int ordinal = 0;
			foreach (var track in tracks)
			{
				if (track.Id < 0) continue;
				if (track.Id == trackId)
				{
					return (trackId, ordinal, (track.Name ?? string.Empty).Trim());
				}
				ordinal++;
			}

			return (trackId, null, string.Empty);
		}

		public static int? ResolveTrackId(
			IReadOnlyList<MediaTrackInfo>? tracks,
			int? savedId,
			int? savedIndex,
			string? savedName)
		{
			if (!savedId.HasValue && !savedIndex.HasValue && string.IsNullOrWhiteSpace(savedName))
			{
				return null;
			}

			if (savedId.HasValue && savedId.Value < 0)
			{
				return -1;
			}

			if (tracks == null || tracks.Count == 0)
			{
				return null;
			}

			var nonDisable = new List<MediaTrackInfo>(tracks.Count);
			foreach (var track in tracks)
			{
				if (track.Id >= 0) nonDisable.Add(track);
			}
			if (nonDisable.Count == 0)
			{
				return null;
			}

			string trimmedName = (savedName ?? string.Empty).Trim();

			// Priority 1: exact ID and name match (when name was recorded).
			if (savedId.HasValue)
			{
				foreach (var track in nonDisable)
				{
					if (track.Id != savedId.Value) continue;
					if (trimmedName.Length == 0 ||
						string.Equals((track.Name ?? string.Empty).Trim(), trimmedName, StringComparison.OrdinalIgnoreCase))
					{
						return track.Id;
					}
				}
			}

			// Priority 2: exact name match (covers ID changes across remux/LibVLC versions).
			if (trimmedName.Length > 0)
			{
				foreach (var track in nonDisable)
				{
					if (string.Equals((track.Name ?? string.Empty).Trim(), trimmedName, StringComparison.OrdinalIgnoreCase))
					{
						return track.Id;
					}
				}
			}

			// Priority 3: exact ID match even if label text changed.
			if (savedId.HasValue)
			{
				foreach (var track in nonDisable)
				{
					if (track.Id == savedId.Value)
					{
						return track.Id;
					}
				}
			}

			// Priority 4: 0-based ordinal index among non-disable tracks.
			if (savedIndex.HasValue && savedIndex.Value >= 0 && savedIndex.Value < nonDisable.Count)
			{
				return nonDisable[savedIndex.Value].Id;
			}

			return null;
		}
	}
}
