using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace MediaPlayer
{
	internal static partial class SqliteBtreeFallbackReader
	{
		private static List<object?>? ParseRecordColumns(byte[] payload)
		{
			int headerPos = 0;
			if (!TryReadVarint(payload, ref headerPos, out long headerSizeLong) || headerSizeLong <= 0 || headerSizeLong > payload.Length)
			{
				return null;
			}

			int headerEnd = (int)headerSizeLong;
			var serialTypes = new List<long>();
			while (headerPos < headerEnd)
			{
				if (!TryReadVarint(payload, ref headerPos, out long st) || st < 0)
				{
					return null;
				}
				serialTypes.Add(st);
				if (serialTypes.Count > 32)
				{
					return null;
				}
			}

			if (headerPos != headerEnd)
			{
				return null;
			}

			int dataPos = headerEnd;
			var values = new List<object?>(serialTypes.Count);
			foreach (var st in serialTypes)
			{
				switch (st)
				{
					case 0:
						values.Add(null);
						break;
					case 1:
					case 2:
					case 3:
					case 4:
					case 5:
					case 6:
					{
						int len = st switch { 1 => 1, 2 => 2, 3 => 3, 4 => 4, 5 => 6, _ => 8 };
						if (dataPos + len > payload.Length) return null;
						values.Add(ReadSignedBigEndianInt(payload.AsSpan(dataPos, len)));
						dataPos += len;
						break;
					}
					case 7:
						if (dataPos + 8 > payload.Length) return null;
						values.Add(BinaryPrimitives.ReadDoubleBigEndian(payload.AsSpan(dataPos, 8)));
						dataPos += 8;
						break;
					case 8:
						values.Add(0L);
						break;
					case 9:
						values.Add(1L);
						break;
					case 10:
					case 11:
						return null;
					default:
					{
						long lenLong = (st - (st % 2 == 0 ? 12L : 13L)) / 2L;
						if (lenLong < 0 || lenLong > payload.Length - dataPos) return null;
						int len = (int)lenLong;
						if (st % 2 == 0)
						{
							values.Add(Array.Empty<byte>());
						}
						else
						{
							values.Add(Encoding.UTF8.GetString(payload, dataPos, len));
						}
						dataPos += len;
						break;
					}
				}
			}

			return values;
		}

		private static PlaylistDatabase.RecoveredBookmarkRow? TryMatchBookmarkRow(
			long rowId,
			List<object?> cols)
		{
			if (rowId <= 0 || (cols.Count != 5 && cols.Count != 6))
			{
				return null;
			}
			// In Bookmarks, Id is INTEGER PRIMARY KEY so column 0 is stored as NULL on disk and its value is rowId.
			if (cols[0] != null)
			{
				return null;
			}
			if (cols[1] is not string filePath || string.IsNullOrWhiteSpace(filePath))
			{
				return null;
			}
			if (cols[2] is not string name || string.IsNullOrWhiteSpace(name))
			{
				return null;
			}
			if (cols[3] is not long posMs || posMs < 0)
			{
				return null;
			}
			if (cols[4] is not string createdUtc || !LooksLikeIsoUtcTimestamp(createdUtc))
			{
				return null;
			}
			string fp = string.Empty;
			if (cols.Count == 6)
			{
				if (cols[5] is not string fpStr)
				{
					return null;
				}
				fp = fpStr;
			}

			return new PlaylistDatabase.RecoveredBookmarkRow(rowId, filePath, name, posMs, createdUtc, fp);
		}

		private static PlaylistDatabase.RecoveredPositionRow? TryMatchPositionRow(List<object?> cols)
		{
			if (cols.Count != 4 && cols.Count != 5)
			{
				return null;
			}
			if (cols[0] is not string filePath || string.IsNullOrWhiteSpace(filePath))
			{
				return null;
			}
			if (cols[1] is not long posMs || posMs < 0)
			{
				return null;
			}
			if (cols[2] is not long durMs || durMs < 0)
			{
				return null;
			}
			if (cols[3] is not string updatedUtc || !LooksLikeIsoUtcTimestamp(updatedUtc))
			{
				return null;
			}
			string fp = string.Empty;
			if (cols.Count == 5)
			{
				if (cols[4] is not string fpStr)
				{
					return null;
				}
				fp = fpStr;
			}

			return new PlaylistDatabase.RecoveredPositionRow(filePath, posMs, durMs, updatedUtc, fp);
		}

		private static PlaylistDatabase.WatchHistoryRow? TryMatchWatchHistoryRow(List<object?> cols)
		{
			if (cols.Count != 5 || cols[0] is not string filePath || string.IsNullOrWhiteSpace(filePath) || cols[1] is not (0L or 1L))
			{
				return null;
			}
			if (cols[2] is not string lastPlayedUtc || (lastPlayedUtc.Length > 0 && !LooksLikeIsoUtcTimestamp(lastPlayedUtc)))
			{
				return null;
			}
			if (cols[3] is not string updatedUtc || !LooksLikeIsoUtcTimestamp(updatedUtc) || cols[4] is not string fp)
			{
				return null;
			}
			return new PlaylistDatabase.WatchHistoryRow(filePath, cols[1] is 1L, lastPlayedUtc, updatedUtc, fp);
		}

		/// <summary>A table of SQLite's own has a name and a number in each row too, but the name is no path.</summary>
		private static PlaylistDatabase.OwnOrderRow? TryMatchOwnOrderRow(List<object?> cols)
		{
			if (cols.Count != 2 || cols[0] is not string filePath || !Path.IsPathFullyQualified(filePath)) return null;
			// SQLite keeps a whole number as an integer, also in a column for real numbers.
			return cols[1] switch
			{
				long whole => new PlaylistDatabase.OwnOrderRow(filePath, whole),
				double place when double.IsFinite(place) => new PlaylistDatabase.OwnOrderRow(filePath, place),
				_ => null
			};
		}

		private static PlaylistDatabase.RecoveredTrackPreferenceRow? TryMatchTrackPreferenceRow(List<object?> cols)
		{
			if (cols.Count != 12)
			{
				return null;
			}
			if (cols[0] is not string filePath || string.IsNullOrWhiteSpace(filePath))
			{
				return null;
			}
			if (!TryReadNullableInt(cols[1], out int? audioTrackId) ||
				!TryReadNullableInt(cols[2], out int? audioTrackIndex) ||
				!TryReadNullableInt(cols[4], out int? subtitleTrackId) ||
				!TryReadNullableInt(cols[5], out int? subtitleTrackIndex))
			{
				return null;
			}
			if (cols[3] is not string audioTrackName ||
				cols[6] is not string subtitleTrackName ||
				cols[7] is not string externalSubtitlePath ||
				cols[11] is not string fp)
			{
				return null;
			}
			if (cols[8] is not long audioDelayLong || audioDelayLong < int.MinValue || audioDelayLong > int.MaxValue ||
				cols[9] is not long subtitleDelayLong || subtitleDelayLong < int.MinValue || subtitleDelayLong > int.MaxValue)
			{
				return null;
			}
			if (cols[10] is not string updatedUtc || !LooksLikeIsoUtcTimestamp(updatedUtc))
			{
				return null;
			}

			return new PlaylistDatabase.RecoveredTrackPreferenceRow(
				filePath,
				audioTrackId,
				audioTrackIndex,
				audioTrackName,
				subtitleTrackId,
				subtitleTrackIndex,
				subtitleTrackName,
				externalSubtitlePath,
				(int)audioDelayLong,
				(int)subtitleDelayLong,
				updatedUtc,
				fp);
		}

		private static PlaylistDatabase.RecoveredMediaFileRow? TryMatchMediaFileRow(
			long rowId,
			List<object?> cols)
		{
			if (rowId <= 0 || cols.Count != 9)
			{
				return null;
			}
			if (cols[0] is not string filePath || string.IsNullOrWhiteSpace(filePath))
			{
				return null;
			}
			if (!TryReadNullableString(cols[1], out string filename) ||
				!TryReadNullableString(cols[2], out string directory) ||
				!TryReadNullableString(cols[4], out string lastPlayed) ||
				!TryReadNullableString(cols[5], out string faceScanHash) ||
				!TryReadNullableString(cols[6], out string faceSubjectsSummary) ||
				!TryReadNullableString(cols[7], out string metadata))
			{
				return null;
			}

			long durationMs = 0L;
			if (cols[3] != null)
			{
				if (cols[3] is not long durVal || durVal < 0)
				{
					return null;
				}
				durationMs = durVal;
			}

			if (cols[8] is not long inPlaylist || inPlaylist != 1L)
			{
				return null;
			}

			if (string.IsNullOrWhiteSpace(filename))
			{
				filename = Path.GetFileName(filePath);
			}
			if (string.IsNullOrWhiteSpace(directory))
			{
				directory = Path.GetDirectoryName(filePath) ?? string.Empty;
			}

			return new PlaylistDatabase.RecoveredMediaFileRow(
				rowId,
				filePath,
				filename,
				directory,
				durationMs,
				lastPlayed,
				faceScanHash,
				faceSubjectsSummary,
				metadata);
		}

		private static bool TryReadNullableString(object? value, out string result)
		{
			if (value == null)
			{
				result = string.Empty;
				return true;
			}
			if (value is string s)
			{
				result = s;
				return true;
			}
			result = string.Empty;
			return false;
		}

		private static bool TryReadNullableInt(object? value, out int? result)
		{
			if (value == null)
			{
				result = null;
				return true;
			}
			if (value is long l && l >= int.MinValue && l <= int.MaxValue)
			{
				result = (int)l;
				return true;
			}
			result = null;
			return false;
		}

		private static bool LooksLikeIsoUtcTimestamp(string value)
		{
			if (value.Length < 19 || value.IndexOf('T') < 0 || value.IndexOf('-') < 0)
			{
				return false;
			}
			return DateTime.TryParse(
				value,
				CultureInfo.InvariantCulture,
				DateTimeStyles.RoundtripKind | DateTimeStyles.AllowWhiteSpaces,
				out _);
		}

		private static long ReadSignedBigEndianInt(ReadOnlySpan<byte> bytes)
		{
			long value = (bytes[0] & 0x80) != 0 ? -1L : 0L;
			for (int i = 0; i < bytes.Length; i++)
			{
				value = (value << 8) | bytes[i];
			}
			return value;
		}

		private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int offset, out long result)
		{
			result = 0;
			for (int i = 0; i < 8; i++)
			{
				if (offset >= data.Length)
				{
					return false;
				}
				byte b = data[offset++];
				result = (result << 7) | (uint)(b & 0x7F);
				if ((b & 0x80) == 0)
				{
					return true;
				}
			}
			if (offset >= data.Length)
			{
				return false;
			}
			result = (result << 8) | data[offset++];
			return true;
		}
	}
}
