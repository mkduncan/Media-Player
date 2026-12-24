using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class SqliteBtreeFallbackReaderMutationTests : IDisposable
	{
		private readonly string _tempDir;

		public SqliteBtreeFallbackReaderMutationTests()
		{
			_tempDir = Path.Combine(Path.GetTempPath(), $"mp_btree_mut_{Guid.NewGuid():N}");
			Directory.CreateDirectory(_tempDir);
		}

		public void Dispose()
		{
			try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
		}

		private string WriteFile(string name, byte[] bytes)
		{
			var path = Path.Combine(_tempDir, name);
			File.WriteAllBytes(path, bytes);
			return path;
		}

		private static byte[] EncodeVarint(ulong value)
		{
			if (value > 0x00FF_FFFF_FFFF_FFFFUL)
			{
				var buf9 = new byte[9];
				for (int i = 7; i >= 0; i--)
				{
					buf9[i] = (byte)(0x80 | (byte)((value >> (8 + 7 * (7 - i))) & 0x7F));
				}
				buf9[8] = (byte)(value & 0xFF);
				return buf9;
			}
			var tmp = new byte[9];
			int count = 0;
			do
			{
				tmp[count++] = (byte)(value & 0x7F);
				value >>= 7;
			} while (value > 0);
			var result = new byte[count];
			for (int i = 0; i < count; i++)
			{
				result[i] = tmp[count - 1 - i];
				if (i < count - 1) result[i] |= 0x80;
			}
			return result;
		}

		private static byte[] BuildRecord(params object?[] values)
		{
			var headerTypes = new List<byte>();
			var body = new List<byte>();

			foreach (var v in values)
			{
				switch (v)
				{
					case null:
						headerTypes.AddRange(EncodeVarint(0));
						break;
					case sbyte sb:
						headerTypes.AddRange(EncodeVarint(1));
						body.Add(unchecked((byte)sb));
						break;
					case short sh:
					{
						headerTypes.AddRange(EncodeVarint(2));
						Span<byte> b = stackalloc byte[2];
						BinaryPrimitives.WriteInt16BigEndian(b, sh);
						body.AddRange(b.ToArray());
						break;
					}
					case int i when i == 0:
						headerTypes.AddRange(EncodeVarint(8));
						break;
					case int i when i == 1:
						headerTypes.AddRange(EncodeVarint(9));
						break;
					case int i when i >= sbyte.MinValue && i <= sbyte.MaxValue:
						headerTypes.AddRange(EncodeVarint(1));
						body.Add(unchecked((byte)i));
						break;
					case int i when i >= short.MinValue && i <= short.MaxValue:
					{
						headerTypes.AddRange(EncodeVarint(2));
						Span<byte> b = stackalloc byte[2];
						BinaryPrimitives.WriteInt16BigEndian(b, (short)i);
						body.AddRange(b.ToArray());
						break;
					}
					case int i:
					{
						headerTypes.AddRange(EncodeVarint(4));
						Span<byte> b = stackalloc byte[4];
						BinaryPrimitives.WriteInt32BigEndian(b, i);
						body.AddRange(b.ToArray());
						break;
					}
					case long l when l == 0:
						headerTypes.AddRange(EncodeVarint(8));
						break;
					case long l when l == 1:
						headerTypes.AddRange(EncodeVarint(9));
						break;
					case long l when l >= sbyte.MinValue && l <= sbyte.MaxValue:
						headerTypes.AddRange(EncodeVarint(1));
						body.Add(unchecked((byte)l));
						break;
					case long l when l >= short.MinValue && l <= short.MaxValue:
					{
						headerTypes.AddRange(EncodeVarint(2));
						Span<byte> b = stackalloc byte[2];
						BinaryPrimitives.WriteInt16BigEndian(b, (short)l);
						body.AddRange(b.ToArray());
						break;
					}
					case long l when l >= -8_388_608L && l <= 8_388_607L:
					{
						headerTypes.AddRange(EncodeVarint(3));
						body.Add(unchecked((byte)((l >> 16) & 0xFF)));
						body.Add(unchecked((byte)((l >> 8) & 0xFF)));
						body.Add(unchecked((byte)(l & 0xFF)));
						break;
					}
					case long l when l >= int.MinValue && l <= int.MaxValue:
					{
						headerTypes.AddRange(EncodeVarint(4));
						Span<byte> b = stackalloc byte[4];
						BinaryPrimitives.WriteInt32BigEndian(b, (int)l);
						body.AddRange(b.ToArray());
						break;
					}
					case long l when l >= -140_737_488_355_328L && l <= 140_737_488_355_327L:
					{
						headerTypes.AddRange(EncodeVarint(5));
						for (int shift = 40; shift >= 0; shift -= 8)
						{
							body.Add(unchecked((byte)((l >> shift) & 0xFF)));
						}
						break;
					}
					case long l:
					{
						headerTypes.AddRange(EncodeVarint(6));
						Span<byte> b = stackalloc byte[8];
						BinaryPrimitives.WriteInt64BigEndian(b, l);
						body.AddRange(b.ToArray());
						break;
					}
					case double d:
					{
						headerTypes.AddRange(EncodeVarint(7));
						Span<byte> b = stackalloc byte[8];
						BinaryPrimitives.WriteDoubleBigEndian(b, d);
						body.AddRange(b.ToArray());
						break;
					}
					case byte[] blob:
						headerTypes.AddRange(EncodeVarint((ulong)(blob.Length * 2 + 12)));
						body.AddRange(blob);
						break;
					case string s:
					{
						var utf8 = Encoding.UTF8.GetBytes(s);
						headerTypes.AddRange(EncodeVarint((ulong)(utf8.Length * 2 + 13)));
						body.AddRange(utf8);
						break;
					}
					case RawSerialValue raw:
						headerTypes.AddRange(EncodeVarint((ulong)raw.SerialType));
						body.AddRange(raw.Bytes);
						break;
					default:
						throw new NotSupportedException($"Unsupported value type: {v.GetType()}");
				}
			}

			int hdrLen = headerTypes.Count + 1;
			while (EncodeVarint((ulong)hdrLen).Length + headerTypes.Count != hdrLen)
			{
				hdrLen = EncodeVarint((ulong)hdrLen).Length + headerTypes.Count;
			}
			var result = new List<byte>(hdrLen + body.Count);
			result.AddRange(EncodeVarint((ulong)hdrLen));
			result.AddRange(headerTypes);
			result.AddRange(body);
			return result.ToArray();
		}

		private sealed record RawSerialValue(long SerialType, byte[] Bytes);

		private static byte[] BuildRawCell(long rowId, byte[] payload, int payloadSizeOverride = -1, uint overflowPage = 0, int maxLocal = int.MaxValue, int minLocal = 0, int pageSize = 4096)
		{
			int declaredSize = payloadSizeOverride >= 0 ? payloadSizeOverride : payload.Length;
			var cell = new List<byte>();
			cell.AddRange(EncodeVarint((ulong)declaredSize));
			cell.AddRange(EncodeVarint(unchecked((ulong)rowId)));
			if (payload.Length <= maxLocal)
			{
				cell.AddRange(payload);
			}
			else
			{
				int surplus = minLocal + ((payload.Length - minLocal) % (pageSize - 4));
				int local = surplus <= maxLocal ? surplus : minLocal;
				cell.AddRange(payload.Take(local));
				Span<byte> ov = stackalloc byte[4];
				BinaryPrimitives.WriteUInt32BigEndian(ov, overflowPage);
				cell.AddRange(ov.ToArray());
			}
			return cell.ToArray();
		}

		private static byte[] BuildLeafPage(int pageSize, byte pageType, params byte[][] cells)
		{
			var page = new byte[pageSize];
			page[0] = pageType;
			BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(3, 2), (ushort)cells.Length);
			int cursor = pageSize;
			for (int i = 0; i < cells.Length; i++)
			{
				cursor -= cells[i].Length;
				Buffer.BlockCopy(cells[i], 0, page, cursor, cells[i].Length);
				BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(8 + i * 2, 2), (ushort)cursor);
			}
			return page;
		}

		private static byte[] BuildHeaderPage(int pageSize)
		{
			var page = new byte[pageSize];
			Encoding.ASCII.GetBytes("SQLite format 3\0").CopyTo(page, 0);
			ushort raw = pageSize == 65536 ? (ushort)1 : (ushort)pageSize;
			BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(16, 2), raw);
			return page;
		}

		private static byte[] BuildOverflowPage(int pageSize, uint nextPage, ReadOnlySpan<byte> data)
		{
			var page = new byte[pageSize];
			BinaryPrimitives.WriteUInt32BigEndian(page.AsSpan(0, 4), nextPage);
			data.Slice(0, Math.Min(data.Length, pageSize - 4)).CopyTo(page.AsSpan(4));
			return page;
		}

		private static byte[] ConcatPages(params byte[][] pages)
		{
			var total = pages.Sum(p => p.Length);
			var buf = new byte[total];
			int off = 0;
			foreach (var p in pages)
			{
				Buffer.BlockCopy(p, 0, buf, off, p.Length);
				off += p.Length;
			}
			return buf;
		}

		private static (uint S0, uint S1) WalCksum(ReadOnlySpan<byte> data, bool bigEndian, uint s0, uint s1)
		{
			unchecked
			{
				for (int i = 0; i + 8 <= data.Length; i += 8)
				{
					uint x0 = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
					uint x1 = bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(data.Slice(i + 4, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));
					s0 += x0 + s1;
					s1 += x1 + s0;
				}
			}
			return (s0, s1);
		}

		private static byte[] BuildWalFile(int pageSize, bool bigEndian, uint salt1, uint salt2, params (uint PageNumber, uint DbSizeCommit, byte[] PageData)[] frames)
		{
			var buf = new List<byte>(32 + frames.Length * (24 + pageSize));
			var hdr = new byte[32];
			BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(0, 4), bigEndian ? 0x377F0683u : 0x377F0682u);
			BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(8, 4), (uint)pageSize);
			BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(16, 4), salt1);
			BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(20, 4), salt2);
			var (s0, s1) = WalCksum(hdr.AsSpan(0, 24), bigEndian, 0u, 0u);
			BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(24, 4), s0);
			BinaryPrimitives.WriteUInt32BigEndian(hdr.AsSpan(28, 4), s1);
			buf.AddRange(hdr);

			foreach (var (pn, dbCommit, data) in frames)
			{
				var fh = new byte[24];
				BinaryPrimitives.WriteUInt32BigEndian(fh.AsSpan(0, 4), pn);
				BinaryPrimitives.WriteUInt32BigEndian(fh.AsSpan(4, 4), dbCommit);
				BinaryPrimitives.WriteUInt32BigEndian(fh.AsSpan(8, 4), salt1);
				BinaryPrimitives.WriteUInt32BigEndian(fh.AsSpan(12, 4), salt2);
				(s0, s1) = WalCksum(fh.AsSpan(0, 8), bigEndian, s0, s1);
				(s0, s1) = WalCksum(data.AsSpan(0, pageSize), bigEndian, s0, s1);
				BinaryPrimitives.WriteUInt32BigEndian(fh.AsSpan(16, 4), s0);
				BinaryPrimitives.WriteUInt32BigEndian(fh.AsSpan(20, 4), s1);
				buf.AddRange(fh);
				buf.AddRange(data.AsSpan(0, pageSize).ToArray());
			}
			return buf.ToArray();
		}

		private static (List<PlaylistDatabase.RecoveredBookmarkRow> Bms, List<PlaylistDatabase.RecoveredPositionRow> Pos, List<PlaylistDatabase.RecoveredTrackPreferenceRow> Tps) Scan(string dbPath)
		{
			var bms = new List<PlaylistDatabase.RecoveredBookmarkRow>();
			var pos = new List<PlaylistDatabase.RecoveredPositionRow>();
			var tps = new List<PlaylistDatabase.RecoveredTrackPreferenceRow>();
			SqliteBtreeFallbackReader.TryScanRecoverableRows(dbPath, bms, pos, tps);
			return (bms, pos, tps);
		}

		[Fact]
		public void EntryGuards_AndPageSizeBoundaries_WorkCorrectly()
		{
			// Missing file and < 512 bytes.
			var missing = Path.Combine(_tempDir, "does_not_exist.db");
			Assert.Empty(Scan(missing).Bms);

			var tiny = WriteFile("tiny.db", new byte[511]);
			Assert.Empty(Scan(tiny).Bms);

			// Invalid page sizes (0, 256, non-power-of-two 700, 65535) and file shorter than page size.
			foreach (ushort rawPs in new ushort[] { 0, 256, 700, 65535 })
			{
				var buf = new byte[1024];
				BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(16, 2), rawPs);
				var bad = WriteFile($"badps_{rawPs}.db", buf);
				Assert.Empty(Scan(bad).Bms);
			}
			var shortBuf = new byte[1024];
			BinaryPrimitives.WriteUInt16BigEndian(shortBuf.AsSpan(16, 2), 4096);
			Assert.Empty(Scan(WriteFile("short_ps.db", shortBuf)).Bms);

			// Valid boundary page sizes: 512, 32768, and 65536 (raw == 1).
			foreach (int ps in new[] { 512, 32768, 65536 })
			{
				var p1 = BuildHeaderPage(ps);
				var p2 = BuildLeafPage(ps, 0x0D, BuildRawCell(7, BuildRecord(null, @"C:\m\a.mp4", "Mark", 1000L, "2026-12-20T00:00:00Z", "v2:1:a")));
				var path = WriteFile($"ps_{ps}.db", ConcatPages(p1, p2));
				var res = Scan(path);
				var bm = Assert.Single(res.Bms);
				Assert.Equal(7L, bm.Id);
				Assert.Equal("Mark", bm.Name);
			}

			// Page 1 ignored even with 0x0D byte; non-leaf pages (0x05, 0x0A) ignored.
			var p1Leaf = BuildLeafPage(512, 0x0D, BuildRawCell(1, BuildRecord(null, @"C:\m\p1.mp4", "P1", 100L, "2026-12-20T00:00:00Z")));
			BinaryPrimitives.WriteUInt16BigEndian(p1Leaf.AsSpan(16, 2), 512);
			var p2NonLeaf = BuildLeafPage(512, 0x05, BuildRawCell(2, BuildRecord(null, @"C:\m\p2.mp4", "P2", 200L, "2026-12-20T00:00:00Z")));
			var p3Index = BuildLeafPage(512, 0x0A, BuildRawCell(3, BuildRecord(null, @"C:\m\p3.mp4", "P3", 300L, "2026-12-20T00:00:00Z")));
			var skipRes = Scan(WriteFile("skip_pages.db", ConcatPages(p1Leaf, p2NonLeaf, p3Index)));
			Assert.Empty(skipRes.Bms);

			// Wrapper TryScanBookmarksAndPositions and non-empty caller list preservation.
			var bmPath = WriteFile("wrap.db", ConcatPages(
				BuildHeaderPage(512),
				BuildLeafPage(512, 0x0D,
					BuildRawCell(20, BuildRecord(null, @"C:\m\b.mp4", "Second", 200L, "2026-12-20T00:00:00Z")),
					BuildRawCell(5, BuildRecord(null, @"C:\m\a.mp4", "First", 100L, "2026-12-20T00:00:00Z")),
					BuildRawCell(20, BuildRecord(null, @"C:\m\dup.mp4", "DupShouldIgnore", 999L, "2026-12-20T00:00:00Z")),
					BuildRawCell(1, BuildRecord(@"C:\m\pos.mp4", 500L, 1000L, "2026-12-20T00:00:00Z")),
					BuildRawCell(2, BuildRecord(@"C:\m\pos.mp4", 777L, 2000L, "2026-12-20T00:00:00Z")))));
			var bms = new List<PlaylistDatabase.RecoveredBookmarkRow>();
			var pos = new List<PlaylistDatabase.RecoveredPositionRow>();
			SqliteBtreeFallbackReader.TryScanBookmarksAndPositions(bmPath, bms, pos);
			Assert.Equal(new[] { 5L, 20L }, bms.Select(b => b.Id).ToArray());
			Assert.Equal("Second", bms[1].Name);
			Assert.Equal(500L, Assert.Single(pos).PositionMs);

			// Pre-populated lists must not be appended to.
			var preBm = new List<PlaylistDatabase.RecoveredBookmarkRow> { new(99, @"C:\x.mp4", "Keep", 1, "2026-12-20T00:00:00Z", "") };
			var prePos = new List<PlaylistDatabase.RecoveredPositionRow> { new(@"C:\x.mp4", 1, 2, "2026-12-20T00:00:00Z", "") };
			var preTp = new List<PlaylistDatabase.RecoveredTrackPreferenceRow> { new(@"C:\x.mp4", 1, 0, "A", 2, 0, "S", "", 0, 0, "2026-12-20T00:00:00Z", "") };
			SqliteBtreeFallbackReader.TryScanRecoverableRows(bmPath, preBm, prePos, preTp);
			Assert.Single(preBm);
			Assert.Single(prePos);
			Assert.Single(preTp);
		}

		[Theory]
		[InlineData(false)]
		[InlineData(true)]
		public void WalOverlay_HandlesMultiFrameCommitsBigAndLittleEndian_AndRejectsCorruption(bool bigEndian)
		{
			const int ps = 512;
			var p1 = BuildHeaderPage(ps);
			var p2Base = BuildLeafPage(ps, 0x0D, BuildRawCell(1, BuildRecord(null, @"C:\m\base.mp4", "Base", 100L, "2026-12-20T00:00:00Z")));
			var dbPath = WriteFile($"wal_{bigEndian}.db", ConcatPages(p1, p2Base));

			var p2Commit = BuildLeafPage(ps, 0x0D, BuildRawCell(1, BuildRecord(null, @"C:\m\base.mp4", "Commit1", 200L, "2026-12-20T00:00:00Z")));
			var p3Commit = BuildLeafPage(ps, 0x0D, BuildRawCell(2, BuildRecord(null, @"C:\m\p3.mp4", "Commit2", 300L, "2026-12-20T00:00:00Z")));
			var p2Uncommitted = BuildLeafPage(ps, 0x0D, BuildRawCell(1, BuildRecord(null, @"C:\m\base.mp4", "Uncommitted", 999L, "2026-12-20T00:00:00Z")));

			var walGood = BuildWalFile(ps, bigEndian, 0x11223344u, 0x55667788u,
				(2u, 0u, p2Commit),
				(3u, 3u, p3Commit),
				(2u, 0u, p2Uncommitted));
			File.WriteAllBytes(dbPath + "-wal", walGood);

			var ok = Scan(dbPath);
			Assert.Equal(2, ok.Bms.Count);
			Assert.Equal("Commit1", ok.Bms[0].Name);
			Assert.Equal("Commit2", ok.Bms[1].Name);

			// Truncated WAL
			File.WriteAllBytes(dbPath + "-wal", walGood.Take(32 + 24 + ps - 1).ToArray());
			Assert.Equal("Base", Assert.Single(Scan(dbPath).Bms).Name);

			// Invalid magic
			var badMagic = (byte[])walGood.Clone();
			badMagic[0] ^= 0xFF;
			File.WriteAllBytes(dbPath + "-wal", badMagic);
			Assert.Equal("Base", Assert.Single(Scan(dbPath).Bms).Name);

			// Mismatched page size
			var badPs = (byte[])walGood.Clone();
			BinaryPrimitives.WriteUInt32BigEndian(badPs.AsSpan(8, 4), 1024u);
			File.WriteAllBytes(dbPath + "-wal", badPs);
			Assert.Equal("Base", Assert.Single(Scan(dbPath).Bms).Name);

			// Corrupted header cksum0 and cksum1
			foreach (int off in new[] { 24, 28 })
			{
				var badHdr = (byte[])walGood.Clone();
				badHdr[off] ^= 0x01;
				File.WriteAllBytes(dbPath + "-wal", badHdr);
				Assert.Equal("Base", Assert.Single(Scan(dbPath).Bms).Name);
			}

			// Salt1 / salt2 mismatch on frame 2 (frame 1 pending uncommitted, so base remains)
			foreach (int off in new[] { 32 + 8, 32 + 12 })
			{
				var badSalt = (byte[])walGood.Clone();
				badSalt[off] ^= 0x01;
				File.WriteAllBytes(dbPath + "-wal", badSalt);
				Assert.Equal("Base", Assert.Single(Scan(dbPath).Bms).Name);
			}

			// Frame pageNumber == 0
			var zeroPn = BuildWalFile(ps, bigEndian, 0x11223344u, 0x55667788u, (0u, 2u, p2Commit));
			File.WriteAllBytes(dbPath + "-wal", zeroPn);
			Assert.Equal("Base", Assert.Single(Scan(dbPath).Bms).Name);

			// Frame cksum0 and cksum1 mismatch
			foreach (int off in new[] { 32 + 16, 32 + 20 })
			{
				var badFC = (byte[])walGood.Clone();
				badFC[off] ^= 0x01;
				File.WriteAllBytes(dbPath + "-wal", badFC);
				Assert.Equal("Base", Assert.Single(Scan(dbPath).Bms).Name);
			}
		}

		[Fact]
		public void LeafCellsAndOverflowChains_CoverAllBranches()
		{
			const int ps = 512;
			int maxLocal = ps - 35; // 477
			int minLocal = ((ps - 12) * 32 / 255) - 23; // 39

			// 1. Empty cellCount & pointerArrayEnd > pageSize
			var emptyPage = new byte[ps]; emptyPage[0] = 0x0D;
			var tooManyCells = new byte[ps]; tooManyCells[0] = 0x0D; BinaryPrimitives.WriteUInt16BigEndian(tooManyCells.AsSpan(3, 2), 300);
			Assert.Empty(Scan(WriteFile("empty_cells.db", ConcatPages(BuildHeaderPage(ps), emptyPage, tooManyCells))).Bms);

			// 2. Bad cells skipped while valid sibling survives (bad cellOffset, payloadSize==0, payloadSize>1MB, trunc varints).
			var validCell = BuildRawCell(1, BuildRecord(null, @"C:\m\ok.mp4", "Valid", 10L, "2026-12-20T00:00:00Z"));
			var badOffPage = new byte[ps];
			badOffPage[0] = 0x0D;
			Buffer.BlockCopy(validCell, 0, badOffPage, 200, validCell.Length);
			// Expand pointer array to hold extra bad cells.
			BinaryPrimitives.WriteUInt16BigEndian(badOffPage.AsSpan(3, 2), 6);
			BinaryPrimitives.WriteUInt16BigEndian(badOffPage.AsSpan(8, 2), 200);    // valid cell
			BinaryPrimitives.WriteUInt16BigEndian(badOffPage.AsSpan(10, 2), 5);     // < pointerArrayEnd
			BinaryPrimitives.WriteUInt16BigEndian(badOffPage.AsSpan(12, 2), 512);   // >= pageSize
			BinaryPrimitives.WriteUInt16BigEndian(badOffPage.AsSpan(14, 2), 40);    // points to 0x00 (payloadSize == 0)
			BinaryPrimitives.WriteUInt16BigEndian(badOffPage.AsSpan(16, 2), 50);    // payloadSize > 1_048_576
			EncodeVarint(1_048_577UL).CopyTo(badOffPage, 50);
			BinaryPrimitives.WriteUInt16BigEndian(badOffPage.AsSpan(18, 2), 511);   // truncated varint (0x80 at last byte)
			badOffPage[511] = 0x80;
			var sib = Scan(WriteFile("siblings.db", ConcatPages(BuildHeaderPage(ps), badOffPage)));
			Assert.Equal("Valid", Assert.Single(sib.Bms).Name);

			// 3. Overflow cell where surplus <= maxLocal (1 overflow page) AND surplus > maxLocal (local = minLocal, 2 overflow pages).
			var nameSmallOv = new string('A', 560); // payload ~600 > 477, surplus ~92 <= 477
			var recSmallOv = BuildRecord(null, @"C:\m\ov1.mp4", nameSmallOv, 100L, "2026-12-20T00:00:00Z");
			int surplusSmall = minLocal + ((recSmallOv.Length - minLocal) % (ps - 4));
			int localSmall = surplusSmall <= maxLocal ? surplusSmall : minLocal;
			Assert.True(surplusSmall <= maxLocal, $"surplusSmall={surplusSmall} len={recSmallOv.Length}");
			var cellOv1 = BuildRawCell(10, recSmallOv, overflowPage: 3, maxLocal: maxLocal, minLocal: minLocal, pageSize: ps);
			var pOv1 = BuildOverflowPage(ps, 0, recSmallOv.AsSpan(localSmall));

			var nameBigOv = new string('B', 980); // payload ~1020, surplus ~512 > 477 -> uses minLocal & spans 2 overflow pages
			var recBigOv = BuildRecord(null, @"C:\m\ov2.mp4", nameBigOv, 200L, "2026-12-20T00:00:00Z");
			int surplusBig = minLocal + ((recBigOv.Length - minLocal) % (ps - 4));
			Assert.True(surplusBig > maxLocal, $"surplusBig={surplusBig} len={recBigOv.Length}");
			var cellOv2 = BuildRawCell(11, recBigOv, overflowPage: 4, maxLocal: maxLocal, minLocal: minLocal, pageSize: ps);
			var pOv2a = BuildOverflowPage(ps, 5, recBigOv.AsSpan(minLocal, ps - 4));
			var pOv2b = BuildOverflowPage(ps, 0, recBigOv.AsSpan(minLocal + (ps - 4)));

			var ovDb = WriteFile("overflow.db", ConcatPages(
				BuildHeaderPage(ps),
				BuildLeafPage(ps, 0x0D, cellOv1),
				pOv1,
				pOv2a,
				pOv2b,
				BuildLeafPage(ps, 0x0D, cellOv2)));
			var ovRes = Scan(ovDb);
			Assert.Equal(2, ovRes.Bms.Count);
			Assert.Equal(nameSmallOv, ovRes.Bms[0].Name);
			Assert.Equal(nameBigOv, ovRes.Bms[1].Name);

			// 4. Corrupt overflow chains: nextPage=0, cycle (page 3 -> 3), missing page (99).
			var ovZero = BuildOverflowPage(ps, 0, Array.Empty<byte>());
			Assert.Empty(Scan(WriteFile("ov_missing.db", ConcatPages(
				BuildHeaderPage(ps),
				BuildLeafPage(ps, 0x0D, BuildRawCell(12, recBigOv, overflowPage: 99, maxLocal: maxLocal, minLocal: minLocal, pageSize: ps)),
				ovZero))).Bms);
			var ovCycle = BuildOverflowPage(ps, 3, recBigOv.AsSpan(minLocal, ps - 4));
			Assert.Empty(Scan(WriteFile("ov_cycle.db", ConcatPages(
				BuildHeaderPage(ps),
				BuildLeafPage(ps, 0x0D, BuildRawCell(12, recBigOv, overflowPage: 3, maxLocal: maxLocal, minLocal: minLocal, pageSize: ps)),
				ovCycle))).Bms);
			var ovStopZero = BuildOverflowPage(ps, 0, recBigOv.AsSpan(minLocal, ps - 4));
			Assert.Empty(Scan(WriteFile("ov_zero.db", ConcatPages(
				BuildHeaderPage(ps),
				BuildLeafPage(ps, 0x0D, BuildRawCell(12, recBigOv, overflowPage: 3, maxLocal: maxLocal, minLocal: minLocal, pageSize: ps)),
				ovStopZero))).Bms);

			// 5. Payload extending past page end (payloadStart + localSize > pageSize).
			var truncCell = BuildRawCell(1, recSmallOv.Take(20).ToArray(), payloadSizeOverride: 200);
			Assert.Empty(Scan(WriteFile("trunc_cell.db", ConcatPages(BuildHeaderPage(ps), BuildLeafPage(ps, 0x0D, truncCell)))).Bms);

			// 6. Inline cell with exact payloadSize == maxLocal.
			var exactName = new string('E', maxLocal - 36);
			var exactRec = BuildRecord(null, @"C:\e.mp4", exactName, 1L, "2026-12-20T00:00:00Z");
			int pad = maxLocal - exactRec.Length;
			Assert.True(pad >= 0);
			var paddedRec = BuildRecord(null, @"C:\e.mp4", exactName + new string('X', pad), 1L, "2026-12-20T00:00:00Z");
			if (paddedRec.Length == maxLocal)
			{
				var exRes = Scan(WriteFile("exact_local.db", ConcatPages(BuildHeaderPage(ps), BuildLeafPage(ps, 0x0D, BuildRawCell(1, paddedRec)))));
				Assert.Single(exRes.Bms);
			}
		}

		[Fact]
		public void RecordSerialTypes_SignedIntegers_CorruptHeaders_AndNineByteVarint_AreCovered()
		{
			const int ps = 1024;
			// Valid rows covering serial types 1 (1B neg), 2 (2B neg), 3 (3B neg), 4 (4B neg), 5 (6B neg), 6 (8B neg), 8 (0L), 9 (1L), 13 (""), and odd > 13.
			var cells = new List<byte[]>
			{
				// 9-byte rowId varint
				BuildRawCell(unchecked((long)0x0123_4567_89AB_CDEFUL), BuildRecord(null, @"C:\m\v9.mp4", "Row9B", 0L, "2026-12-20T00:00:00Z")),
				// Bookmark posMs = 1L (serial type 9), 6-col with empty fp (serial type 13)
				BuildRawCell(2, BuildRecord(null, @"C:\m\st.mp4", "ST9", 1L, "2026-12-20T00:00:00Z", "")),
				// Position with 0L/1L/2B/3B/4B/6B/8B values in track preference
				BuildRawCell(3, BuildRecord(
					@"C:\m\tp_ints.mp4",
					(sbyte)-42, (short)-1000, "Aud",
					-100_000, -100_000_000L, "Sub", "",
					(int)int.MinValue, (int)int.MaxValue,
					"2026-12-20T00:00:00Z", "")),
				// 6-byte signed neg in serial type 5 (invalid because > int.MaxValue, exercises serial type 5 read safely)
				BuildRawCell(4, BuildRecord(@"C:\m\st5.mp4", -10_000_000_000L, 0L, "2026-12-20T00:00:00Z")),
				// 8-byte signed pos & double (serial types 6 & 7) and BLOB (even >= 12)
				BuildRawCell(5, BuildRecord(@"C:\m\st6.mp4", 9_000_000_000L, 3.14, "2026-12-20T00:00:00Z")),
				BuildRawCell(6, BuildRecord(new byte[] { 1, 2, 3 }, 1L, 2L, "2026-12-20T00:00:00Z")),
				// Reserved serial types 10 and 11
				BuildRawCell(7, BuildRecord(new RawSerialValue(10, Array.Empty<byte>()))),
				BuildRawCell(8, BuildRecord(new RawSerialValue(11, Array.Empty<byte>()))),
				// HeaderSize == 0, HeaderSize > length, HeaderPos != HeaderEnd, > 32 columns
				BuildRawCell(9, new byte[] { 0x00, 0x01 }),
				BuildRawCell(10, new byte[] { 0x50, 0x01 }),
				BuildRawCell(11, new byte[] { 0x02, 0x81, 0x01 }),
				BuildRawCell(12, BuildRecord(Enumerable.Repeat<object?>(0L, 33).ToArray())),
				// Truncated data for serial type 4 and text
				BuildRawCell(13, new byte[] { 0x02, 0x04, 0x01, 0x02 }),
				BuildRawCell(14, new byte[] { 0x02, 0x1D, 0x41 })
			};

			var res = Scan(WriteFile("serials.db", ConcatPages(BuildHeaderPage(ps), BuildLeafPage(ps, 0x0D, cells.ToArray()))));
			Assert.Equal(2, res.Bms.Count);
			Assert.Contains(res.Bms, b => b.Name == "Row9B" && b.PositionMs == 0L);
			Assert.Contains(res.Bms, b => b.Name == "ST9" && b.PositionMs == 1L && b.ContentFingerprint == string.Empty);
			var tp = Assert.Single(res.Tps);
			Assert.Equal(-42, tp.AudioTrackId);
			Assert.Equal(-1000, tp.AudioTrackIndex);
			Assert.Equal(-100_000, tp.SubtitleTrackId);
			Assert.Equal(-100_000_000, tp.SubtitleTrackIndex);
			Assert.Equal(int.MinValue, tp.AudioDelayMs);
			Assert.Equal(int.MaxValue, tp.SubtitleDelayMs);
			Assert.Empty(res.Pos);
		}

		[Fact]
		public void RowMatchers_RejectEveryInvalidShapeAndBoundary()
		{
			const int ps = 4096;
			var cells = new List<byte[]>
			{
				// Bookmarks invalid cases
				BuildRawCell(0, BuildRecord(null, @"C:\m\a.mp4", "BadRowId", 10L, "2026-12-20T00:00:00Z")),
				BuildRawCell(1, BuildRecord(null, @"C:\m\a.mp4", "TooFew", 10L)),
				BuildRawCell(2, BuildRecord(null, @"C:\m\a.mp4", "TooMany", 10L, "2026-12-20T00:00:00Z", "fp", "extra")),
				BuildRawCell(3, BuildRecord(3L, @"C:\m\a.mp4", "Col0NotNull", 10L, "2026-12-20T00:00:00Z")),
				BuildRawCell(4, BuildRecord(null, "   ", "BlankPath", 10L, "2026-12-20T00:00:00Z")),
				BuildRawCell(5, BuildRecord(null, @"C:\m\a.mp4", "   ", 10L, "2026-12-20T00:00:00Z")),
				BuildRawCell(6, BuildRecord(null, @"C:\m\a.mp4", "NegPos", -1L, "2026-12-20T00:00:00Z")),
				BuildRawCell(7, BuildRecord(null, @"C:\m\a.mp4", "BadDateShort", 10L, "2026-12-20T00:00Z")),
				BuildRawCell(8, BuildRecord(null, @"C:\m\a.mp4", "BadDateNoT", 10L, "2026-12-20 00:00:00Z")),
				BuildRawCell(9, BuildRecord(null, @"C:\m\a.mp4", "BadDateNoDash", 10L, "20261220T00:00:00.000Z")),
				BuildRawCell(10, BuildRecord(null, @"C:\m\a.mp4", "BadDateUnparse", 10L, "2026-99-99T00:00:00Z")),
				BuildRawCell(11, BuildRecord(null, @"C:\m\a.mp4", "BadFpType", 10L, "2026-12-20T00:00:00Z", 123L)),

				// Positions invalid cases
				BuildRawCell(20, BuildRecord("   ", 10L, 20L, "2026-12-20T00:00:00Z")),
				BuildRawCell(21, BuildRecord(@"C:\m\a.mp4", -1L, 20L, "2026-12-20T00:00:00Z")),
				BuildRawCell(22, BuildRecord(@"C:\m\a.mp4", 10L, -1L, "2026-12-20T00:00:00Z")),
				BuildRawCell(23, BuildRecord(@"C:\m\a.mp4", 10L, 20L, "not-a-timestamp-at-all")),
				BuildRawCell(24, BuildRecord(@"C:\m\a.mp4", 10L, 20L, "2026-12-20T00:00:00Z", 42L)),

				// TrackPreferences invalid cases (12 cols)
				BuildRawCell(30, BuildRecord("   ", 1L, 0L, "A", 2L, 0L, "S", "", 0L, 0L, "2026-12-20T00:00:00Z", "")),
				BuildRawCell(31, BuildRecord(@"C:\m\a.mp4", (long)int.MaxValue + 1, 0L, "A", 2L, 0L, "S", "", 0L, 0L, "2026-12-20T00:00:00Z", "")),
				BuildRawCell(32, BuildRecord(@"C:\m\a.mp4", 1L, (long)int.MinValue - 1, "A", 2L, 0L, "S", "", 0L, 0L, "2026-12-20T00:00:00Z", "")),
				BuildRawCell(33, BuildRecord(@"C:\m\a.mp4", 1L, 0L, 99L, 2L, 0L, "S", "", 0L, 0L, "2026-12-20T00:00:00Z", "")),
				BuildRawCell(34, BuildRecord(@"C:\m\a.mp4", 1L, 0L, "A", "bad", 0L, "S", "", 0L, 0L, "2026-12-20T00:00:00Z", "")),
				BuildRawCell(35, BuildRecord(@"C:\m\a.mp4", 1L, 0L, "A", 2L, 1.5, "S", "", 0L, 0L, "2026-12-20T00:00:00Z", "")),
				BuildRawCell(36, BuildRecord(@"C:\m\a.mp4", 1L, 0L, "A", 2L, 0L, 99L, "", 0L, 0L, "2026-12-20T00:00:00Z", "")),
				BuildRawCell(37, BuildRecord(@"C:\m\a.mp4", 1L, 0L, "A", 2L, 0L, "S", 99L, 0L, 0L, "2026-12-20T00:00:00Z", "")),
				BuildRawCell(38, BuildRecord(@"C:\m\a.mp4", 1L, 0L, "A", 2L, 0L, "S", "", (long)int.MaxValue + 1, 0L, "2026-12-20T00:00:00Z", "")),
				BuildRawCell(39, BuildRecord(@"C:\m\a.mp4", 1L, 0L, "A", 2L, 0L, "S", "", 0L, (long)int.MinValue - 1, "2026-12-20T00:00:00Z", "")),
				BuildRawCell(40, BuildRecord(@"C:\m\a.mp4", 1L, 0L, "A", 2L, 0L, "S", "", 0L, 0L, "bad-date-missing-t-00", "")),
				BuildRawCell(41, BuildRecord(@"C:\m\a.mp4", 1L, 0L, "A", 2L, 0L, "S", "", 0L, 0L, "2026-12-20T00:00:00Z", 99L)),
				// Valid 5-col Position with empty fp and 0ms values
				BuildRawCell(50, BuildRecord(@"C:\m\okpos.mp4", 0L, 0L, "2026-12-20T00:00:00Z", "v2:1:p"))
			};

			var res = Scan(WriteFile("matchers.db", ConcatPages(BuildHeaderPage(ps), BuildLeafPage(ps, 0x0D, cells.ToArray()))));
			Assert.Empty(res.Bms);
			Assert.Empty(res.Tps);
			var validPos = Assert.Single(res.Pos);
			Assert.Equal(@"C:\m\okpos.mp4", validPos.FilePath);
			Assert.Equal(0L, validPos.PositionMs);
			Assert.Equal(0L, validPos.DurationMs);
			Assert.Equal("v2:1:p", validPos.ContentFingerprint);
		}
	}
}
