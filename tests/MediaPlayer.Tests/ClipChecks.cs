using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace MediaPlayer.Tests
{
	/// <summary>
	/// Compares a saved clip with its original. Each check returns what is wrong, or null. The measurement tests use them too.
	/// </summary>
	internal static class ClipChecks
	{
		private const double Tolerance = 0.002;

		internal sealed record Packet(double Pts, double Dts, double Duration, int Size, string Hash);

		internal static List<Packet> ReadPackets(string mediaPath, string streamSpecifier)
		{
			var result = FfmpegProcessRunner.RunAsync(
				FfmpegBinaryResolver.GetFfprobePath()!,
				new[]
				{
					"-v", "error",
					"-select_streams", streamSpecifier,
					"-show_data_hash", "sha256",
					"-show_entries", "packet=pts_time,dts_time,duration_time,size,data_hash",
					"-of", "json",
					mediaPath
				},
				TimeSpan.FromMinutes(1),
				CancellationToken.None).GetAwaiter().GetResult();
			if (result.ExitCode != 0)
			{
				throw new InvalidOperationException($"ffprobe failed ({result.ExitCode}): {result.StandardError}");
			}
			using var doc = JsonDocument.Parse(result.StandardOutput);
			var packets = new List<Packet>();
			foreach (var packet in doc.RootElement.GetProperty("packets").EnumerateArray())
			{
				double pts = Seconds(packet, "pts_time") ?? Seconds(packet, "dts_time") ?? 0.0;
				packets.Add(new Packet(
					pts,
					Seconds(packet, "dts_time") ?? pts,
					Seconds(packet, "duration_time") ?? 0.0,
					int.Parse(packet.GetProperty("size").GetString()!, CultureInfo.InvariantCulture),
					packet.GetProperty("data_hash").GetString()!));
			}
			return packets;
		}

		/// <summary>
		/// A copied video track holds the original's packets from the key frame at <paramref name="startSeconds"/> on. No picture
		/// before B is missing. A copy is cut by decoding time, so its last picture may be later than B, but by no more than
		/// the original's largest distance between the two times.
		/// </summary>
		internal static string? CopiedVideo(IReadOnlyList<Packet> original, IReadOnlyList<Packet> clip, double startSeconds, double endSeconds)
		{
			if (clip.Count == 0) return "The clip has no pictures.";
			int first = original.ToList().FindIndex(p => p.Hash == clip[0].Hash && Math.Abs(p.Pts - startSeconds) <= Tolerance);
			if (first < 0) return $"The clip does not begin with the picture at {startSeconds:F3} s.";
			if (Difference(original, clip, first) is { } difference) return difference;

			var after = original.Skip(first + clip.Count).Where(p => p.Pts >= startSeconds && p.Pts < endSeconds - Tolerance).ToList();
			if (after.Count > 0) return $"{after.Count} pictures before B are missing, the first of them at {after.Min(p => p.Pts):F3} s.";
			double last = original.Skip(first).Take(clip.Count).Max(p => p.Pts);
			double reorder = original.Max(p => p.Pts - p.Dts);
			return last > endSeconds + reorder + Tolerance
				? $"The last picture is at {last:F3} s, more than {reorder:F3} s after B ({endSeconds:F3} s)."
				: null;
		}

		/// <summary>
		/// A video track that was encoded anew has a picture for each of the original's from A to B, at the same distances.
		/// </summary>
		internal static string? ExactVideo(IReadOnlyList<Packet> original, IReadOnlyList<Packet> clip, double startSeconds, double endSeconds)
		{
			var wanted = original.Select(p => p.Pts).Where(t => t >= startSeconds - Tolerance && t < endSeconds - Tolerance).OrderBy(t => t).ToList();
			var got = clip.Select(p => p.Pts).OrderBy(t => t).ToList();
			if (got.Count == 0 || wanted.Count == 0) return $"{got.Count} pictures instead of {wanted.Count}.";
			double frame = wanted.Count > 1 ? wanted.Zip(wanted.Skip(1), (a, b) => b - a).Max() : 0.05;
			double wantedLength = wanted[^1] - wanted[0], length = got[^1] - got[0];
			return Math.Abs(length - wantedLength) > frame + Tolerance || Math.Abs(got.Count - wanted.Count) > 1
				? $"{got.Count} pictures over {length:F3} s instead of {wanted.Count} over {wantedLength:F3} s."
				: null;
		}

		/// <summary>
		/// A sound track holds the original's packets, at the same distance from the pictures, and reaches from the clip's
		/// beginning to B. <paramref name="offset"/> is a time in the original minus the same time in the clip.
		/// </summary>
		internal static string? CopiedSound(IReadOnlyList<Packet> original, IReadOnlyList<Packet> clip, double startSeconds, double endSeconds, double offset)
		{
			if (clip.Count == 0) return "The clip has no sound packets.";
			int first = original.ToList().FindIndex(p => p.Hash == clip[0].Hash && Math.Abs(p.Pts - offset - clip[0].Pts) <= 0.03);
			if (first < 0) return $"The first sound packet at {clip[0].Pts:F3} s is not in the original at {clip[0].Pts + offset:F3} s.";
			if (Difference(original, clip, first) is { } difference) return difference;
			double begin = original[first].Pts, end = original[first + clip.Count - 1].Pts + original[first + clip.Count - 1].Duration;
			double packet = original.Max(p => p.Duration);
			// The key frame of a copy is decoded before it is shown, and the sound begins with its decoding.
			double lead = Math.Max(packet, 0.2);
			if (begin < startSeconds - lead || begin > startSeconds + packet + Tolerance)
				return $"The sound begins at {begin:F3} s, the clip at {startSeconds:F3} s.";
			return end < endSeconds - packet - Tolerance || end > endSeconds + packet + Tolerance
				? $"The sound ends at {end:F3} s, and B is {endSeconds:F3} s."
				: null;
		}

		/// <summary>Every subtitle that begins in the clip is there, at its time and for as long.</summary>
		internal static string? Subtitles(IReadOnlyList<Packet> original, IReadOnlyList<Packet> clip, double startSeconds, double endSeconds, double offset)
		{
			// An MP4 file has an empty subtitle of two bytes wherever there is none.
			var wanted = original.Where(p => p.Size > 2 && p.Pts >= startSeconds + 0.05 && p.Pts < endSeconds - 0.05).ToList();
			var got = clip.Where(p => p.Size > 2).ToList();
			foreach (var subtitle in wanted)
			{
				if (!got.Any(p => Math.Abs(p.Pts + offset - subtitle.Pts) <= 0.03 && Math.Abs(p.Duration - subtitle.Duration) <= 0.03))
					return $"The subtitle at {subtitle.Pts:F3} s is missing.";
			}
			return got.Count > wanted.Count + 1 ? $"{got.Count} subtitles instead of {wanted.Count}." : null;
		}

		private static string? Difference(IReadOnlyList<Packet> original, IReadOnlyList<Packet> clip, int first)
		{
			if (first + clip.Count > original.Count) return "The clip has more packets than the original from there on.";
			for (int i = 0; i < clip.Count; i++)
			{
				if (original[first + i].Hash != clip[i].Hash)
					return $"Packet {i} is not packet {first + i} of the original.";
			}
			return null;
		}

		private static double? Seconds(JsonElement packet, string name) =>
			packet.TryGetProperty(name, out var value) &&
			double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
				? seconds
				: null;
	}
}
