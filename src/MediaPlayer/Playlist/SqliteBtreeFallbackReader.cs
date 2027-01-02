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
	internal static partial class SqliteBtreeFallbackReader
	{
		private const int WalHeaderSize = 32;
		private const int WalFrameHeaderSize = 24;
		private const uint WalMagicLittleEndian = 0x377F0682;
		private const uint WalMagicBigEndian = 0x377F0683;
		private const byte TableLeafPageType = 0x0D;
		private const int MaxOverflowChainPages = 1024;

		/// <summary>
		/// Adds the rows that intact leaf pages still hold and the given lists lack. A row already in a list wins.
		/// Pass <c>null</c> for a table that needs no rows.
		/// </summary>
		internal static void AddMissingRows(
			string dbPath,
			List<PlaylistDatabase.RecoveredBookmarkRow>? bookmarks,
			List<PlaylistDatabase.RecoveredPositionRow>? positions,
			List<PlaylistDatabase.RecoveredTrackPreferenceRow>? trackPreferences,
			List<PlaylistDatabase.RecoveredMediaFileRow>? mediaFiles,
			List<PlaylistDatabase.WatchHistoryRow>? watchHistory = null,
			List<PlaylistDatabase.OwnOrderRow>? ownOrder = null)
		{
			try
			{
				var (bmMap, posMap, tpMap, mfMap, whMap, ownMap) = ScanAllLeafPages(dbPath);

				if (bookmarks != null)
				{
					var known = bookmarks.Select(b => b.Id).ToHashSet();
					bookmarks.AddRange(bmMap.Values.Where(b => !known.Contains(b.Id)));
					bookmarks.Sort((a, b) => a.Id.CompareTo(b.Id));
				}
				if (positions != null)
				{
					var known = positions.Select(p => p.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
					positions.AddRange(posMap.Values.Where(p => !known.Contains(p.FilePath)));
				}
				if (trackPreferences != null)
				{
					var known = trackPreferences.Select(t => t.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
					trackPreferences.AddRange(tpMap.Values.Where(t => !known.Contains(t.FilePath)));
				}
				if (mediaFiles != null)
				{
					var known = mediaFiles.Select(m => m.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
					mediaFiles.AddRange(mfMap.Values.Where(m => !known.Contains(m.FilePath)));
					mediaFiles.Sort((a, b) => a.RowId.CompareTo(b.RowId));
				}
				if (watchHistory != null)
				{
					var known = watchHistory.Select(w => w.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
					watchHistory.AddRange(whMap.Values.Where(w => !known.Contains(w.FilePath)));
				}
				if (ownOrder != null)
				{
					var known = ownOrder.Select(o => o.FilePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
					ownOrder.AddRange(ownMap.Values.Where(o => !known.Contains(o.FilePath)));
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException or ArgumentException)
			{
				Logger.Log(Logger.Level.Debug, $"SQLite B-tree leaf scan for missing rows skipped: {ex.Message}");
			}
		}

		private static (
			Dictionary<long, PlaylistDatabase.RecoveredBookmarkRow> Bookmarks,
			Dictionary<string, PlaylistDatabase.RecoveredPositionRow> Positions,
			Dictionary<string, PlaylistDatabase.RecoveredTrackPreferenceRow> TrackPreferences,
			Dictionary<string, PlaylistDatabase.RecoveredMediaFileRow> MediaFiles,
			Dictionary<string, PlaylistDatabase.WatchHistoryRow> WatchHistory,
			Dictionary<string, PlaylistDatabase.OwnOrderRow> OwnOrder) ScanAllLeafPages(string dbPath)
		{
			int pageSize = LoadDatabasePages(dbPath, out var pages, out var freelistPages);

			var bmMap = new Dictionary<long, PlaylistDatabase.RecoveredBookmarkRow>();
			var posMap = new Dictionary<string, PlaylistDatabase.RecoveredPositionRow>(StringComparer.OrdinalIgnoreCase);
			var tpMap = new Dictionary<string, PlaylistDatabase.RecoveredTrackPreferenceRow>(StringComparer.OrdinalIgnoreCase);
			var mfMap = new Dictionary<string, PlaylistDatabase.RecoveredMediaFileRow>(StringComparer.OrdinalIgnoreCase);
			var whMap = new Dictionary<string, PlaylistDatabase.WatchHistoryRow>(StringComparer.OrdinalIgnoreCase);
			var ownMap = new Dictionary<string, PlaylistDatabase.OwnOrderRow>(StringComparer.OrdinalIgnoreCase);

			foreach (var pageNumber in pages.Keys.OrderBy(k => k))
			{
				if (pageNumber < 2 || freelistPages.Contains(pageNumber))
				{
					continue;
				}

				var page = pages[pageNumber];
				if (page[0] != TableLeafPageType)
				{
					continue;
				}

				ScanLeafPage(page, pageSize, pages, bmMap, posMap, tpMap, mfMap, whMap, ownMap);
			}

			return (bmMap, posMap, tpMap, mfMap, whMap, ownMap);
		}

		private static int LoadDatabasePages(
			string dbPath,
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

			OverlayCommittedWalPages(dbPath + "-wal", pageSize, pages);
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
			Dictionary<string, PlaylistDatabase.RecoveredMediaFileRow> mfMap,
			Dictionary<string, PlaylistDatabase.WatchHistoryRow> whMap,
			Dictionary<string, PlaylistDatabase.OwnOrderRow> ownMap)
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
				else if (TryMatchWatchHistoryRow(columns) is { } whRow)
				{
					whMap.TryAdd(whRow.FilePath, whRow);
				}
				else if (TryMatchOwnOrderRow(columns) is { } ownRow)
				{
					ownMap.TryAdd(ownRow.FilePath, ownRow);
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
	}
}
