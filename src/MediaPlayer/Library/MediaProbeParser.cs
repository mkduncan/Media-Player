using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace MediaPlayer
{
	internal static class MediaProbeParser
	{
		public static MediaProbeResult ParseFfprobeJson(string json)
		{
			using var doc = JsonDocument.Parse(json);
			var root = doc.RootElement;
			var result = new MediaProbeResult();

			if (root.TryGetProperty("format", out var format) && format.ValueKind == JsonValueKind.Object)
			{
				result.FormatName = GetStringProperty(format, "format_name");
				if (format.TryGetProperty("duration", out var durationProp))
				{
					result.DurationMs = ParseDurationMs(durationProp);
				}
				if (format.TryGetProperty("start_time", out var startTimeProp))
				{
					var startText = startTimeProp.ValueKind == JsonValueKind.String
						? startTimeProp.GetString()
						: startTimeProp.GetRawText();
					if (!string.IsNullOrWhiteSpace(startText) &&
						double.TryParse(startText.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var startSec) &&
						double.IsFinite(startSec))
					{
						result.StartTimeSeconds = startSec;
					}
				}

				if (format.TryGetProperty("tags", out var formatTags))
				{
					CollectTags(formatTags, result.Tags, overwriteExisting: true);
				}
			}

			if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
			{
				JsonElement? video = null;
				bool videoIsCover = false;
				JsonElement? audio = null;
				foreach (var stream in streams.EnumerateArray())
				{
					if (stream.ValueKind != JsonValueKind.Object) continue;
					var type = GetStringProperty(stream, "codec_type");
					var info = ReadStreamInfo(stream, type);
					result.Streams.Add(info);
					if (type == "video" && (video == null || (videoIsCover && !info.IsAttachedPicture)))
					{
						video = stream;
						videoIsCover = info.IsAttachedPicture;
					}
					if (type == "audio" && audio == null) audio = stream;
				}

				if (video.HasValue)
				{
					var stream = video.Value;
					result.Width = GetIntProperty(stream, "width");
					result.Height = GetIntProperty(stream, "height");
					result.VideoCodec = GetStringProperty(stream, "codec_name");
					result.PixelFormat = GetStringProperty(stream, "pix_fmt");
					result.VideoBitrate = GetLongProperty(stream, "bit_rate");
					result.AspectRatio = GetStringProperty(stream, "display_aspect_ratio");
					result.SampleAspectRatio = GetStringProperty(stream, "sample_aspect_ratio");
					result.ColorSpace = GetStringProperty(stream, "color_space");
					result.ColorTransfer = GetStringProperty(stream, "color_transfer");
					result.ColorPrimaries = GetStringProperty(stream, "color_primaries");
					result.ColorRange = GetStringProperty(stream, "color_range");
					result.RotationDegrees = ParseRotationDegrees(stream);
					result.DisplayOrientation = VideoOrientationTransform.ParseStreamOrientation(stream);
					result.FrameRate = ParseFrameRate(stream);
					if (result.DurationMs <= 0)
					{
						result.DurationMs = TryGetStreamDurationMs(stream);
					}
					if (stream.TryGetProperty("tags", out var videoTags))
					{
						CollectTags(videoTags, result.Tags, overwriteExisting: false);
					}
				}

				if (audio.HasValue)
				{
					var stream = audio.Value;
					result.HasAudio = true;
					result.AudioCodec = GetStringProperty(stream, "codec_name");
					result.AudioChannels = GetIntProperty(stream, "channels");
					result.AudioSampleRate = GetIntProperty(stream, "sample_rate");
					result.AudioBitrate = GetLongProperty(stream, "bit_rate");
					if (result.DurationMs <= 0)
					{
						result.DurationMs = TryGetStreamDurationMs(stream);
					}
					if (stream.TryGetProperty("tags", out var audioTags))
					{
						CollectTags(audioTags, result.Tags, overwriteExisting: false);
					}
				}
			}

			ApplyStandardTags(result);
			return result;
		}

		private static MediaStreamInfo ReadStreamInfo(JsonElement stream, string type)
		{
			var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			if (stream.TryGetProperty("tags", out var tagsElement))
			{
				CollectTags(tagsElement, tags, overwriteExisting: true);
			}
			var set = stream.TryGetProperty("disposition", out var disposition) && disposition.ValueKind == JsonValueKind.Object
				? disposition.EnumerateObject().Select(flag => flag.Name).Where(name => GetIntProperty(disposition, name) == 1).ToList()
				: new List<string>();
			return new MediaStreamInfo(
				GetIntProperty(stream, "index"),
				type,
				GetStringProperty(stream, "codec_name"),
				set.Contains("attached_pic"),
				tags.GetValueOrDefault("filename", string.Empty),
				tags.GetValueOrDefault("mimetype", string.Empty),
				string.Join('+', set));
		}

		private static void CollectTags(JsonElement tagsElement, Dictionary<string, string> target, bool overwriteExisting)
		{
			if (tagsElement.ValueKind != JsonValueKind.Object) return;
			foreach (var prop in tagsElement.EnumerateObject())
			{
				if (string.IsNullOrWhiteSpace(prop.Name)) continue;
				var value = ReadScalarString(prop.Value).Trim();
				if (string.IsNullOrEmpty(value)) continue;
				if (overwriteExisting || !target.ContainsKey(prop.Name))
				{
					target[prop.Name] = value;
				}
			}
		}

		private static void ApplyStandardTags(MediaProbeResult result)
		{
			if (result.Tags.Count == 0) return;
			result.Title = FirstTag(result.Tags, "title");
			result.Artist = FirstTag(result.Tags, "artist", "album_artist", "author");
			result.Album = FirstTag(result.Tags, "album");
			result.Genre = FirstTag(result.Tags, "genre");
			result.Comment = FirstTag(result.Tags, "comment", "description");
		}

		private static string FirstTag(Dictionary<string, string> tags, params string[] keys)
		{
			foreach (var key in keys)
			{
				if (tags.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value))
				{
					return value;
				}
			}
			return string.Empty;
		}

		private static long TryGetStreamDurationMs(JsonElement stream)
		{
			if (stream.TryGetProperty("duration", out var durationProp))
			{
				var ms = ParseDurationMs(durationProp);
				if (ms > 0) return ms;
			}

			if (stream.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
			{
				foreach (var prop in tags.EnumerateObject())
				{
					if (string.Equals(prop.Name, "duration", StringComparison.OrdinalIgnoreCase))
					{
						var ms = ParseDurationMs(prop.Value);
						if (ms > 0) return ms;
					}
				}
			}

			return 0;
		}

		private static long ParseDurationMs(JsonElement durationProp)
		{
			if (durationProp.ValueKind == JsonValueKind.Number && durationProp.TryGetDouble(out var numericSeconds))
			{
				return numericSeconds > 0 ? (long)(numericSeconds * 1000) : 0;
			}

			var durationText = ReadScalarString(durationProp).Trim();
			if (string.IsNullOrEmpty(durationText)) return 0;

			if (double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
			{
				return seconds > 0 ? (long)(seconds * 1000) : 0;
			}

			if (TryParseSexagesimalDuration(durationText, out var span))
			{
				// ffprobe -sexagesimal or Matroska DURATION tag ("00:01:02.500000000").
				return span.TotalMilliseconds > 0 ? (long)span.TotalMilliseconds : 0;
			}

			return 0;
		}

		private static bool TryParseSexagesimalDuration(string text, out TimeSpan span)
		{
			if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out span))
			{
				return true;
			}

			// Matroska DURATION tags often have 9 fractional digits (nanoseconds), while TimeSpan.TryParse accepts at most 7.
			var dot = text.IndexOf('.');
			if (dot > 0 && text.Length - dot - 1 > 7)
			{
				var truncated = text[..(dot + 8)];
				return TimeSpan.TryParse(truncated, CultureInfo.InvariantCulture, out span);
			}

			span = TimeSpan.Zero;
			return false;
		}

		private static int ParseRotationDegrees(JsonElement stream)
		{
			if (stream.TryGetProperty("side_data_list", out var sideDataList) &&
				sideDataList.ValueKind == JsonValueKind.Array)
			{
				foreach (var item in sideDataList.EnumerateArray())
				{
					if (item.ValueKind != JsonValueKind.Object) continue;
					if (item.TryGetProperty("rotation", out var rotProp))
					{
						var text = ReadScalarString(rotProp).Trim();
						if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var deg))
						{
							return NormalizeRotationDegrees((int)Math.Round(deg));
						}
					}
				}
			}

			if (stream.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
			{
				foreach (var prop in tags.EnumerateObject())
				{
					if (string.Equals(prop.Name, "rotate", StringComparison.OrdinalIgnoreCase))
					{
						var text = ReadScalarString(prop.Value).Trim();
						if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var deg))
						{
							return NormalizeRotationDegrees((int)Math.Round(deg));
						}
					}
				}
			}

			return 0;
		}

		private static int NormalizeRotationDegrees(int rawDegrees)
		{
			int mod = ((rawDegrees % 360) + 360) % 360;
			return mod > 180 ? mod - 360 : mod;
		}

		private static double ParseFrameRate(JsonElement stream)
		{
			var text = GetStringProperty(stream, "r_frame_rate");
			if (string.IsNullOrWhiteSpace(text)) return 0;
			var parts = text.Split('/');
			if (parts.Length == 2 &&
				double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
				double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
				den > 0)
			{
				return num / den;
			}
			return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : 0;
		}

		private static string GetStringProperty(JsonElement obj, string name) =>
			obj.TryGetProperty(name, out var prop) ? ReadScalarString(prop) : string.Empty;

		private static int GetIntProperty(JsonElement obj, string name)
		{
			if (!obj.TryGetProperty(name, out var prop)) return 0;
			if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var number)) return number;
			return int.TryParse(ReadScalarString(prop), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
		}

		private static long GetLongProperty(JsonElement obj, string name)
		{
			if (!obj.TryGetProperty(name, out var prop)) return 0;
			if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var number)) return number;
			return long.TryParse(ReadScalarString(prop), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
		}

		private static string ReadScalarString(JsonElement prop) => prop.ValueKind switch
		{
			JsonValueKind.String => prop.GetString() ?? string.Empty,
			JsonValueKind.Number => prop.GetRawText(),
			JsonValueKind.True => "true",
			JsonValueKind.False => "false",
			_ => string.Empty
		};
	}
}
