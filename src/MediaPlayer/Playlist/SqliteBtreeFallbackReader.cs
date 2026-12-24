using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace MediaPlayer
{
	/// <summary>
	/// Read-only page-level SQLite table B-tree leaf (<c>0x0D</c>) scanner for tables that SQL cannot read to the end,
	/// or not at all because <c>sqlite_master</c> is damaged or truncated.
	/// </summary>
	internal static class SqliteBtreeFallbackReader
	{
		private const int WalHeaderSize = 32;
		private const int WalFrameHeaderSize = 24;
		private const uint WalMagicLittleEndian = 0x377F0682;
		private const uint WalMagicBigEndian = 0x377F0683;
		private const byte TableLeafPageType = 0x0D;
		private const int MaxOverflowChainPages = 1024;

		/// <summary>
		/// Adds the rows that intact leaf pages still hold and the given lists lack. A row already in a list wins.
		/// Pass <c>null</c> for a table that needs no rows. With <paramref name="newerWalPath"/>, the database is an older
		/// state than the one in that -wal, and pages with an undamaged newer version are left out: a row that is
		/// missing there was removed. Pages that are free in the newer state count as removed too, unless the newer state
		/// has no row of the table at all.
		/// </summary>
		internal static void AddMissingRows(
			string dbPath,
			List<PlaylistDatabase.RecoveredBookmarkRow>? bookmarks,
			List<PlaylistDatabase.RecoveredPositionRow>? positions,
			List<PlaylistDatabase.RecoveredTrackPreferenceRow>? trackPreferences,
			List<PlaylistDatabase.RecoveredMediaFileRow>? mediaFiles,
			string? newerWalPath = null)
		{
			try
			{
				if (newerWalPath != null)
				{
					var (replaced, freed) = FindPagesReplacedIn(dbPath, newerWalPath);
					bool Any<T>(List<T>? rows) => rows is { Count: > 0 };
					AddRows(
						ScanAllLeafPages(dbPath, replaced),
						Any(bookmarks) ? null : bookmarks,
						Any(positions) ? null : positions,
						Any(trackPreferences) ? null : trackPreferences,
						Any(mediaFiles) ? null : mediaFiles);
					replaced.UnionWith(freed);
					AddRows(ScanAllLeafPages(dbPath, replaced), bookmarks, positions, trackPreferences, mediaFiles);
					return;
				}

				AddRows(ScanAllLeafPages(dbPath, new HashSet<uint>()), bookmarks, positions, trackPreferences, mediaFiles);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException or ArgumentException)
			{
				Logger.Log(Logger.Level.Debug, $"SQLite B-tree leaf scan for missing rows skipped: {ex.Message}");
			}
		}

		private static void AddRows(
			(Dictionary<long, PlaylistDatabase.RecoveredBookmarkRow> Bookmarks,
			Dictionary<string, PlaylistDatabase.RecoveredPositionRow> Positions,
			Dictionary<string, PlaylistDatabase.RecoveredTrackPreferenceRow> TrackPreferences,
			Dictionary<string, PlaylistDatabase.RecoveredMediaFileRow> MediaFiles) found,
			List<PlaylistDatabase.RecoveredBookmarkRow>? bookmarks,
			List<PlaylistDatabase.RecoveredPositionRow>? positions,
			List<PlaylistDatabase.RecoveredTrackPreferenceRow>? trackPreferences,
			List<PlaylistDatabase.RecoveredMediaFileRow>? mediaFiles)
		{
			if (bookmarks != null)
			{
				var known = bookmarks.Select(b => b.Id).ToHashSet();
				bookmarks.AddRange(found.Bookmarks.Values.Where(b => !known.Contains(b.Id)));
				bookmarks.Sort((a, b) => a.Id.CompareTo(b.Id));
			}
			if (positions != null)
			{
				var known = positions.Select(p => p.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
				positions.AddRange(found.Positions.Values.Where(p => !known.Contains(p.FilePath)));
			}
			if (trackPreferences != null)
			{
				var known = trackPreferences.Select(t => t.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
				trackPreferences.AddRange(found.TrackPreferences.Values.Where(t => !known.Contains(t.FilePath)));
			}
			if (mediaFiles != null)
			{
				var known = mediaFiles.Select(m => m.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
				mediaFiles.AddRange(found.MediaFiles.Values.Where(m => !known.Contains(m.FilePath)));
				mediaFiles.Sort((a, b) => a.RowId.CompareTo(b.RowId));
			}
		}

		/// <summary>Pages of the older state that the -wal replaces with undamaged ones, and pages that are free after it.</summary>
		private static (HashSet<uint> Replaced, HashSet<uint> Freed) FindPagesReplacedIn(string dbPath, string newerWalPath)
		{
			int pageSize = LoadDatabasePages(dbPath, dbPath + "-wal", out var older, out _);
			LoadDatabasePages(dbPath, newerWalPath, out var newer, out var freed);
			var replaced = new HashSet<uint>();
			foreach (var (pageNumber, page) in newer)
			{
				if (!freed.Contains(pageNumber) && IsBtreePage(page, pageSize) &&
					older.TryGetValue(pageNumber, out var olderPage) && !page.AsSpan().SequenceEqual(olderPage))
				{
					replaced.Add(pageNumber);
				}
			}
			return (replaced, freed);
		}

		private static bool IsBtreePage(byte[] page, int pageSize) =>
			page[0] is 0x02 or 0x05 or 0x0A or TableLeafPageType &&
			BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(3, 2)) * 2 + 8 <= pageSize;

		private static (
			Dictionary<long, PlaylistDatabase.RecoveredBookmarkRow> Bookmarks,
			Dictionary<string, PlaylistDatabase.RecoveredPositionRow> Positions,
			Dictionary<string, PlaylistDatabase.RecoveredTrackPreferenceRow> TrackPreferences,
			Dictionary<string, PlaylistDatabase.RecoveredMediaFileRow> MediaFiles) ScanAllLeafPages(string dbPath, HashSet<uint> excludedPages)
		{
			int pageSize = LoadDatabasePages(dbPath, dbPath + "-wal", out var pages, out var freelistPages);

			var bmMap = new Dictionary<long, PlaylistDatabase.RecoveredBookmarkRow>();
			var posMap = new Dictionary<string, PlaylistDatabase.RecoveredPositionRow>(StringComparer.OrdinalIgnoreCase);
			var tpMap = new Dictionary<string, PlaylistDatabase.RecoveredTrackPreferenceRow>(StringComparer.OrdinalIgnoreCase);
			var mfMap = new Dictionary<string, PlaylistDatabase.RecoveredMediaFileRow>(StringComparer.OrdinalIgnoreCase);

			foreach (var pageNumber in pages.Keys.OrderBy(k => k))
			{
				if (pageNumber < 2 || freelistPages.Contains(pageNumber) || excludedPages.Contains(pageNumber))
				{
					continue;
				}

				var page = pages[pageNumber];
				if (page[0] != TableLeafPageType)
				{
					continue;
				}

				ScanLeafPage(page, pageSize, pages, bmMap, posMap, tpMap, mfMap);
			}

			return (bmMap, posMap, tpMap, mfMap);
		}

		private static int LoadDatabasePages(
			string dbPath,
			string walPath,
			out Dictionary<uint, byte[]> pages,
			out HashSet<uint> freelistPages)
		{
			pages = new Dictionary<uint, byte[]>();
			freelistPages = new HashSet<uint>();

			var info = new FileInfo(dbPath);
			if (!info.Exists || info.Length < 512)
			{
				return 0;
			}

			var dbBytes = ReadAllBytesShared(dbPath);
			int pageSize = ReadPageSize(dbBytes);
			if (pageSize <= 0 || dbBytes.Length < pageSize)
			{
				return 0;
			}

			uint completePageCount = (uint)(dbBytes.Length / pageSize);
			for (uint p = 1; p <= completePageCount; p++)
			{
				int offset = checked((int)((p - 1) * pageSize));
				var page = new byte[pageSize];
				Buffer.BlockCopy(dbBytes, offset, page, 0, pageSize);
				pages[p] = page;
			}

			OverlayCommittedWalPages(walPath, pageSize, pages);
			CollectFreelistPages(pages, pageSize, freelistPages);
			return pageSize;
		}

		private static void CollectFreelistPages(
			Dictionary<uint, byte[]> pages,
			int pageSize,
			HashSet<uint> freelistPages)
		{
			uint trunkPage = BinaryPrimitives.ReadUInt32BigEndian(pages[1].AsSpan(32, 4));
			int maxLeafEntries = (pageSize - 8) / 4;

			while (trunkPage != 0 && freelistPages.Add(trunkPage) && pages.TryGetValue(trunkPage, out var trunkBytes))
			{
				uint nextTrunk = BinaryPrimitives.ReadUInt32BigEndian(trunkBytes.AsSpan(0, 4));
				uint leafCountRaw = BinaryPrimitives.ReadUInt32BigEndian(trunkBytes.AsSpan(4, 4));
				if (leafCountRaw > (uint)maxLeafEntries)
				{
					break;
				}

				int leafCount = (int)leafCountRaw;
				for (int i = 0; i < leafCount; i++)
				{
					freelistPages.Add(BinaryPrimitives.ReadUInt32BigEndian(trunkBytes.AsSpan(8 + (i * 4), 4)));
				}

				trunkPage = nextTrunk;
			}
		}

		private static byte[] ReadAllBytesShared(string path)
		{
			using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			using var ms = new MemoryStream((int)Math.Min(fs.Length, int.MaxValue));
			fs.CopyTo(ms);
			return ms.ToArray();
		}

		internal static int ReadPageSize(ReadOnlySpan<byte> dbBytes)
		{
			if (dbBytes.Length < 20)
			{
				return 0;
			}
			ushort raw = BinaryPrimitives.ReadUInt16BigEndian(dbBytes.Slice(16, 2));
			if (raw == 1)
			{
				return 65536;
			}
			if (raw >= 512 && raw <= 32768 && (raw & (raw - 1)) == 0)
			{
				return raw;
			}
			return 0;
		}

		private static void OverlayCommittedWalPages(string walPath, int pageSize, Dictionary<uint, byte[]> pages)
		{
			try
			{
				if (!File.Exists(walPath))
				{
					return;
				}

				var walBytes = ReadAllBytesShared(walPath);
				if (walBytes.Length < WalHeaderSize + WalFrameHeaderSize + pageSize)
				{
					return;
				}

				uint magic = BinaryPrimitives.ReadUInt32BigEndian(walBytes.AsSpan(0, 4));
				if (magic != WalMagicLittleEndian && magic != WalMagicBigEndian)
				{
					return;
				}
				bool bigEndianWords = magic == WalMagicBigEndian;

				uint walPageSize = BinaryPrimitives.ReadUInt32BigEndian(walBytes.AsSpan(8, 4));
				if (walPageSize != (uint)pageSize)
				{
					return;
				}

				// Validate WAL header checksum over bytes 0..24 before trusting salts or frames.
				(uint s0, uint s1) = (0u, 0u);
				(s0, s1) = ComputeWalChecksum(walBytes.AsSpan(0, 24), bigEndianWords, s0, s1);
				uint expectedHdrCksum0 = BinaryPrimitives.ReadUInt32BigEndian(walBytes.AsSpan(24, 4));
				uint expectedHdrCksum1 = BinaryPrimitives.ReadUInt32BigEndian(walBytes.AsSpan(28, 4));
				if (s0 != expectedHdrCksum0 || s1 != expectedHdrCksum1)
				{
					return;
				}

				uint salt1 = BinaryPrimitives.ReadUInt32BigEndian(walBytes.AsSpan(16, 4));
				uint salt2 = BinaryPrimitives.ReadUInt32BigEndian(walBytes.AsSpan(20, 4));

				int frameStride = WalFrameHeaderSize + pageSize;
				var pending = new List<(uint PageNumber, byte[] Data)>();
				var committed = new Dictionary<uint, byte[]>();

				for (int offset = WalHeaderSize; offset + frameStride <= walBytes.Length; offset += frameStride)
				{
					uint frameSalt1 = BinaryPrimitives.ReadUInt32BigEndian(walBytes.AsSpan(offset + 8, 4));
					uint frameSalt2 = BinaryPrimitives.ReadUInt32BigEndian(walBytes.AsSpan(offset + 12, 4));
					if (frameSalt1 != salt1 || frameSalt2 != salt2)
					{
						break;
					}

					uint pageNumber = BinaryPrimitives.ReadUInt32BigEndian(walBytes.AsSpan(offset, 4));
					if (pageNumber == 0)
					{
						break;
					}

					// Advance cumulative SQLite WAL checksum over frame bytes 0..8 and page payload.
					(s0, s1) = ComputeWalChecksum(walBytes.AsSpan(offset, 8), bigEndianWords, s0, s1);
					var payloadSpan = walBytes.AsSpan(offset + WalFrameHeaderSize, pageSize);
					(s0, s1) = ComputeWalChecksum(payloadSpan, bigEndianWords, s0, s1);
					uint expectedFrameCksum0 = BinaryPrimitives.ReadUInt32BigEndian(walBytes.AsSpan(offset + 16, 4));
					uint expectedFrameCksum1 = BinaryPrimitives.ReadUInt32BigEndian(walBytes.AsSpan(offset + 20, 4));
					if (s0 != expectedFrameCksum0 || s1 != expectedFrameCksum1)
					{
						break;
					}

					uint dbSizeAfterCommit = BinaryPrimitives.ReadUInt32BigEndian(walBytes.AsSpan(offset + 4, 4));
					var pageData = new byte[pageSize];
					Buffer.BlockCopy(walBytes, offset + WalFrameHeaderSize, pageData, 0, pageSize);
					pending.Add((pageNumber, pageData));

					if (dbSizeAfterCommit > 0)
					{
						foreach (var frame in pending)
						{
							committed[frame.PageNumber] = frame.Data;
						}
						pending.Clear();
					}
				}

				foreach (var kv in committed)
				{
					pages[kv.Key] = kv.Value;
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException or ArgumentException)
			{
				// Ignore unreadable/corrupt companion WAL during fallback scan.
			}
		}

		private static (uint S0, uint S1) ComputeWalChecksum(ReadOnlySpan<byte> data, bool bigEndianWords, uint s0, uint s1)
		{
			unchecked
			{
				for (int i = 0; i + 8 <= data.Length; i += 8)
				{
					uint x0 = bigEndianWords
						? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i, 4))
						: BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
					uint x1 = bigEndianWords
						? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i + 4, 4))
						: BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));
					s0 += x0 + s1;
					s1 += x1 + s0;
				}
			}
			return (s0, s1);
		}

		private static void ScanLeafPage(
			byte[] page,
			int pageSize,
			Dictionary<uint, byte[]> pages,
			Dictionary<long, PlaylistDatabase.RecoveredBookmarkRow> bmMap,
			Dictionary<string, PlaylistDatabase.RecoveredPositionRow> posMap,
			Dictionary<string, PlaylistDatabase.RecoveredTrackPreferenceRow> tpMap,
			Dictionary<string, PlaylistDatabase.RecoveredMediaFileRow> mfMap)
		{
			int cellCount = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(3, 2));
			int pointerArrayEnd = 8 + (cellCount * 2);
			if (cellCount <= 0 || pointerArrayEnd > pageSize)
			{
				return;
			}

			int maxLocal = pageSize - 35;
			int minLocal = ((pageSize - 12) * 32 / 255) - 23;

			for (int i = 0; i < cellCount; i++)
			{
				int cellOffset = BinaryPrimitives.ReadUInt16BigEndian(page.AsSpan(8 + (i * 2), 2));
				if (cellOffset < pointerArrayEnd || cellOffset >= pageSize)
				{
					continue;
				}

				int pos = cellOffset;
				if (!TryReadVarint(page, ref pos, out long payloadSizeLong) || payloadSizeLong <= 0 || payloadSizeLong > 1_048_576)
				{
					continue;
				}
				if (!TryReadVarint(page, ref pos, out long rowId))
				{
					continue;
				}

				int payloadSize = (int)payloadSizeLong;
				var payload = ReadCellPayload(page, pos, payloadSize, pageSize, maxLocal, minLocal, pages);
				if (payload == null)
				{
					continue;
				}

				var columns = ParseRecordColumns(payload);
				if (columns == null)
				{
					continue;
				}

				if (TryMatchBookmarkRow(rowId, columns) is { } bm)
				{
					if (!bmMap.ContainsKey(bm.Id)) bmMap[bm.Id] = bm;
				}
				else if (TryMatchPositionRow(columns) is { } posRow)
				{
					if (!posMap.ContainsKey(posRow.FilePath)) posMap[posRow.FilePath] = posRow;
				}
				else if (TryMatchTrackPreferenceRow(columns) is { } tpRow)
				{
					if (!tpMap.ContainsKey(tpRow.FilePath)) tpMap[tpRow.FilePath] = tpRow;
				}
				else if (TryMatchMediaFileRow(rowId, columns) is { } mfRow)
				{
					if (!mfMap.ContainsKey(mfRow.FilePath)) mfMap[mfRow.FilePath] = mfRow;
				}
			}
		}

		private static byte[]? ReadCellPayload(
			byte[] page,
			int payloadStart,
			int payloadSize,
			int pageSize,
			int maxLocal,
			int minLocal,
			Dictionary<uint, byte[]> pages)
		{
			int localSize;
			if (payloadSize <= maxLocal)
			{
				localSize = payloadSize;
			}
			else
			{
				int surplus = minLocal + ((payloadSize - minLocal) % (pageSize - 4));
				localSize = surplus <= maxLocal ? surplus : minLocal;
			}

			if (localSize < 0 || payloadStart + localSize > pageSize)
			{
				return null;
			}

			var result = new byte[payloadSize];
			Buffer.BlockCopy(page, payloadStart, result, 0, localSize);
			int written = localSize;

			if (written < payloadSize)
			{
				int overflowPtrOffset = payloadStart + localSize;
				if (overflowPtrOffset + 4 > pageSize)
				{
					return null;
				}
				uint nextPage = BinaryPrimitives.ReadUInt32BigEndian(page.AsSpan(overflowPtrOffset, 4));
				var visited = new HashSet<uint>();
				int hops = 0;

				while (written < payloadSize)
				{
					if (nextPage == 0 || ++hops > MaxOverflowChainPages || !visited.Add(nextPage) || !pages.TryGetValue(nextPage, out var ovPage))
					{
						return null;
					}
					int toCopy = Math.Min(pageSize - 4, payloadSize - written);
					Buffer.BlockCopy(ovPage, 4, result, written, toCopy);
					written += toCopy;
					nextPage = BinaryPrimitives.ReadUInt32BigEndian(ovPage.AsSpan(0, 4));
				}
			}

			return result;
		}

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
