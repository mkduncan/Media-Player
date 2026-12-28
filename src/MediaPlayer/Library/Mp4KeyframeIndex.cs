using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MediaPlayer
{
	/// <summary>
	/// Fast, read-only ISO BMFF (MP4 / M4V / MOV / 3GP) video keyframe timestamp reader.
	/// Parses only the <c>moov</c> box header tables (<c>mvhd</c>, <c>edts/elst</c>, <c>mdhd</c>, <c>hdlr</c>,
	/// <c>stts</c>, <c>ctts</c>, <c>stss</c>) in under a millisecond with zero external processes so seek
	/// previews can jump directly to a keyframe within 0.5 s when one exists.
	/// Returns <see langword="null"/> for non-MP4 files, fragmented MP4s, or anything unexpected so the caller
	/// falls back to normal accurate FFmpeg seeking.
	/// </summary>
	internal static class Mp4KeyframeIndex
	{
		private const long MaxMoovBytes = 16L * 1024 * 1024;

		private static readonly HashSet<string> IsoBmffExtensions = new(StringComparer.OrdinalIgnoreCase)
		{
			".mp4", ".m4v", ".mov", ".3gp", ".3g2", ".qt"
		};

		internal static bool IsSupportedContainerExtension(string filePath) =>
			IsoBmffExtensions.Contains(Path.GetExtension(filePath));

		internal static double? FindNearestWithin(double[]? keyframes, double targetSeconds, double maxDistanceSeconds)
		{
			if (keyframes == null || keyframes.Length == 0) return null;
			int idx = Array.BinarySearch(keyframes, targetSeconds);
			if (idx >= 0) return keyframes[idx];

			int insert = ~idx;
			double? best = null;
			double bestDist = maxDistanceSeconds + 1e-9;

			if (insert > 0)
			{
				double prev = keyframes[insert - 1];
				double d = Math.Abs(targetSeconds - prev);
				if (d <= bestDist)
				{
					bestDist = d;
					best = prev;
				}
			}
			if (insert < keyframes.Length)
			{
				double next = keyframes[insert];
				double d = Math.Abs(next - targetSeconds);
				if (d <= bestDist)
				{
					best = next;
				}
			}
			return best;
		}

		internal static double[]? TryReadKeyframeSeconds(string filePath)
		{
			if (string.IsNullOrWhiteSpace(filePath) || !IsSupportedContainerExtension(filePath)) return null;
			try
			{
				using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				long fileLen = fs.Length;
				long pos = 0;
				Span<byte> hdr = stackalloc byte[16];

				while (pos + 8 <= fileLen)
				{
					fs.Position = pos;
					if (fs.Read(hdr[..8]) < 8) break;
					uint size32 = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
					string type = Encoding.ASCII.GetString(hdr.Slice(4, 4));

					long boxSize = size32;
					int headerLen = 8;
					if (size32 == 1)
					{
						if (pos + 16 > fileLen || fs.Read(hdr.Slice(8, 8)) < 8) break;
						boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr.Slice(8, 8));
						headerLen = 16;
					}
					else if (size32 == 0)
					{
						boxSize = fileLen - pos;
					}

					if (boxSize < headerLen || pos + boxSize > fileLen) break;

					if (type == "moov")
					{
						long payloadLen = boxSize - headerLen;
						if (payloadLen <= 0 || payloadLen > MaxMoovBytes) return null;
						var moov = new byte[(int)payloadLen];
						fs.Position = pos + headerLen;
						int read = 0;
						while (read < moov.Length)
						{
							int n = fs.Read(moov, read, moov.Length - read);
							if (n <= 0) return null;
							read += n;
						}
						return ParseMoov(moov);
					}

					pos += boxSize;
				}
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
			{
				return null;
			}
			return null;
		}

		private static double[]? ParseMoov(ReadOnlySpan<byte> moov)
		{
			uint movieTimescale = 0;
			var trackSpans = new List<(int Start, int Length)>();

			int offset = 0;
			while (TryReadBox(moov, offset, out var type, out int payloadStart, out int payloadLen, out int nextOffset))
			{
				if (type == "mvex")
				{
					// Fragmented MP4: keyframes live in moof/trun fragments rather than stss.
					return null;
				}
				if (type == "mvhd")
				{
					movieTimescale = ParseMvhdTimescale(moov.Slice(payloadStart, payloadLen));
				}
				else if (type == "trak")
				{
					trackSpans.Add((payloadStart, payloadLen));
				}
				offset = nextOffset;
			}

			foreach (var (start, length) in trackSpans)
			{
				var keyframes = TryParseVideoTrack(moov.Slice(start, length), movieTimescale);
				if (keyframes != null && keyframes.Length > 0)
				{
					return keyframes;
				}
			}
			return null;
		}

		private static double[]? TryParseVideoTrack(ReadOnlySpan<byte> trak, uint movieTimescale)
		{
			bool isVideo = false;
			uint mediaTimescale = 0;
			long? editMediaTime = null;
			long editEmptyOffsetMovieTicks = 0;

			List<(uint Count, uint Delta)>? stts = null;
			List<(uint Count, long Offset)>? ctts = null;
			uint[]? stss = null;
			bool hasStss = false;

			int offset = 0;
			while (TryReadBox(trak, offset, out var type, out int pStart, out int pLen, out int nextOffset))
			{
				if (type == "edts")
				{
					ParseEdts(trak.Slice(pStart, pLen), out editMediaTime, out editEmptyOffsetMovieTicks);
				}
				else if (type == "mdia")
				{
					var mdia = trak.Slice(pStart, pLen);
					int mOff = 0;
					while (TryReadBox(mdia, mOff, out var mType, out int mpStart, out int mpLen, out int mNext))
					{
						if (mType == "mdhd")
						{
							mediaTimescale = ParseMdhdTimescale(mdia.Slice(mpStart, mpLen));
						}
						else if (mType == "hdlr")
						{
							var hdlr = mdia.Slice(mpStart, mpLen);
							if (hdlr.Length >= 12)
							{
								isVideo = Encoding.ASCII.GetString(hdlr.Slice(8, 4)) == "vide";
							}
						}
						else if (mType == "minf")
						{
							var minf = mdia.Slice(mpStart, mpLen);
							int miOff = 0;
							while (TryReadBox(minf, miOff, out var miType, out int mipStart, out int mipLen, out int miNext))
							{
								if (miType == "stbl")
								{
									var stbl = minf.Slice(mipStart, mipLen);
									int sOff = 0;
									while (TryReadBox(stbl, sOff, out var sType, out int spStart, out int spLen, out int sNext))
									{
										if (sType == "stts") stts = ParseStts(stbl.Slice(spStart, spLen));
										else if (sType == "ctts") ctts = ParseCtts(stbl.Slice(spStart, spLen));
										else if (sType == "stss")
										{
											hasStss = true;
											stss = ParseStss(stbl.Slice(spStart, spLen));
										}
										sOff = sNext;
									}
								}
								miOff = miNext;
							}
						}
						mOff = mNext;
					}
				}
				offset = nextOffset;
			}

			if (!isVideo || mediaTimescale == 0 || stts == null || stts.Count == 0)
			{
				return null;
			}

			// Compute total sample count from stts.
			long totalSamples = 0;
			foreach (var (count, _) in stts) totalSamples += count;
			if (totalSamples <= 0 || totalSamples > 2_000_000) return null;

			// Determine 1-based sync sample indices. If stss is absent, every sample is a keyframe (intra-only).
			uint[] syncSamples;
			if (hasStss)
			{
				if (stss == null || stss.Length == 0) return null;
				syncSamples = stss;
			}
			else
			{
				syncSamples = new uint[(int)totalSamples];
				for (int i = 0; i < syncSamples.Length; i++) syncSamples[i] = (uint)(i + 1);
			}

			// Walk stts and ctts together in a single linear pass to compute PTS of every sync sample.
			var results = new List<double>(syncSamples.Length);
			int sttsIdx = 0;
			long sttsRem = stts[0].Count;
			long sttsDelta = stts[0].Delta;
			long currentDts = 0;

			int cttsIdx = 0;
			long cttsRem = ctts is { Count: > 0 } ? ctts[0].Count : 0;
			long cttsOffset = ctts is { Count: > 0 } ? ctts[0].Offset : 0;

			long currentSample = 1; // 1-based
			double emptyDelaySec = (movieTimescale > 0 && editEmptyOffsetMovieTicks > 0)
				? (double)editEmptyOffsetMovieTicks / movieTimescale
				: 0.0;

			for (int k = 0; k < syncSamples.Length; k++)
			{
				long targetSample = syncSamples[k];
				if (targetSample < currentSample || targetSample > totalSamples) continue;

				// Advance stts to targetSample.
				long advance = targetSample - currentSample;
				long advStts = advance;
				while (advStts > 0)
				{
					if (sttsRem <= 0) return null;
					long step = Math.Min(advStts, sttsRem);
					currentDts += step * sttsDelta;
					sttsRem -= step;
					advStts -= step;
					if (sttsRem == 0 && sttsIdx + 1 < stts.Count)
					{
						sttsIdx++;
						sttsRem = stts[sttsIdx].Count;
						sttsDelta = stts[sttsIdx].Delta;
					}
				}
				if (sttsRem <= 0) return null;

				// Advance ctts to targetSample.
				if (ctts != null && ctts.Count > 0)
				{
					long advCtts = advance;
					while (advCtts > 0)
					{
						if (cttsRem <= 0) return null;
						long step = Math.Min(advCtts, cttsRem);
						cttsRem -= step;
						advCtts -= step;
						if (cttsRem == 0 && cttsIdx + 1 < ctts.Count)
						{
							cttsIdx++;
							cttsRem = ctts[cttsIdx].Count;
							cttsOffset = ctts[cttsIdx].Offset;
						}
					}
					if (cttsRem <= 0) return null;
				}

				currentSample = targetSample;
				long ptsTicks = currentDts + (ctts is { Count: > 0 } ? cttsOffset : 0);
				if (editMediaTime.HasValue)
				{
					ptsTicks -= editMediaTime.Value;
				}
				double ptsSec = ((double)ptsTicks / mediaTimescale) + emptyDelaySec;
				if (ptsSec < 0.0 && ptsSec > -0.05) ptsSec = 0.0;
				if (double.IsFinite(ptsSec) && ptsSec >= 0.0)
				{
					results.Add(ptsSec);
				}
			}

			if (results.Count == 0) return null;
			results.Sort();
			return results.ToArray();
		}

		private static bool TryReadBox(
			ReadOnlySpan<byte> data,
			int offset,
			out string type,
			out int payloadStart,
			out int payloadLength,
			out int nextOffset)
		{
			type = string.Empty;
			payloadStart = 0;
			payloadLength = 0;
			nextOffset = data.Length;

			if (offset < 0 || offset + 8 > data.Length) return false;
			uint size32 = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
			type = Encoding.ASCII.GetString(data.Slice(offset + 4, 4));
			long boxSize = size32;
			int headerLen = 8;

			if (size32 == 1)
			{
				if (offset + 16 > data.Length) return false;
				boxSize = (long)BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset + 8, 8));
				headerLen = 16;
			}
			else if (size32 == 0)
			{
				boxSize = data.Length - offset;
			}

			if (boxSize < headerLen || offset + boxSize > data.Length) return false;
			payloadStart = offset + headerLen;
			payloadLength = (int)(boxSize - headerLen);
			nextOffset = offset + (int)boxSize;
			return true;
		}

		private static uint ParseMvhdTimescale(ReadOnlySpan<byte> payload)
		{
			if (payload.Length < 16) return 0;
			byte version = payload[0];
			if (version == 0 && payload.Length >= 16)
			{
				return BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(12, 4));
			}
			if (version == 1 && payload.Length >= 24)
			{
				return BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(20, 4));
			}
			return 0;
		}

		private static uint ParseMdhdTimescale(ReadOnlySpan<byte> payload)
		{
			if (payload.Length < 16) return 0;
			byte version = payload[0];
			if (version == 0 && payload.Length >= 16)
			{
				return BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(12, 4));
			}
			if (version == 1 && payload.Length >= 24)
			{
				return BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(20, 4));
			}
			return 0;
		}

		private static void ParseEdts(ReadOnlySpan<byte> edts, out long? mediaTime, out long emptyDelayMovieTicks)
		{
			mediaTime = null;
			emptyDelayMovieTicks = 0;
			int off = 0;
			while (TryReadBox(edts, off, out var type, out int pStart, out int pLen, out int next))
			{
				if (type == "elst")
				{
					var elst = edts.Slice(pStart, pLen);
					if (elst.Length < 8) return;
					byte version = elst[0];
					uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(elst.Slice(4, 4));
					int pos = 8;
					for (uint i = 0; i < entryCount; i++)
					{
						long segDur;
						long mTime;
						if (version == 1)
						{
							if (pos + 20 > elst.Length) break;
							segDur = (long)BinaryPrimitives.ReadUInt64BigEndian(elst.Slice(pos, 8));
							mTime = BinaryPrimitives.ReadInt64BigEndian(elst.Slice(pos + 8, 8));
							pos += 20;
						}
						else
						{
							if (pos + 12 > elst.Length) break;
							segDur = BinaryPrimitives.ReadUInt32BigEndian(elst.Slice(pos, 4));
							mTime = BinaryPrimitives.ReadInt32BigEndian(elst.Slice(pos + 4, 4));
							pos += 12;
						}

						if (mTime < 0)
						{
							emptyDelayMovieTicks += segDur;
						}
						else
						{
							mediaTime = mTime;
							return;
						}
					}
				}
				off = next;
			}
		}

		private static List<(uint Count, uint Delta)>? ParseStts(ReadOnlySpan<byte> payload)
		{
			if (payload.Length < 8) return null;
			uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4));
			if (entryCount == 0 || 8L + (entryCount * 8L) > payload.Length) return null;
			var list = new List<(uint, uint)>((int)Math.Min(entryCount, 4096));
			int pos = 8;
			for (uint i = 0; i < entryCount; i++)
			{
				uint count = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(pos, 4));
				uint delta = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(pos + 4, 4));
				list.Add((count, delta));
				pos += 8;
			}
			return list;
		}

		private static List<(uint Count, long Offset)>? ParseCtts(ReadOnlySpan<byte> payload)
		{
			if (payload.Length < 8) return null;
			byte version = payload[0];
			uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4));
			if (entryCount == 0 || 8L + (entryCount * 8L) > payload.Length) return null;
			var list = new List<(uint, long)>((int)Math.Min(entryCount, 4096));
			int pos = 8;
			for (uint i = 0; i < entryCount; i++)
			{
				uint count = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(pos, 4));
				long compOffset = version == 1
					? BinaryPrimitives.ReadInt32BigEndian(payload.Slice(pos + 4, 4))
					: BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(pos + 4, 4));
				list.Add((count, compOffset));
				pos += 8;
			}
			return list;
		}

		private static uint[]? ParseStss(ReadOnlySpan<byte> payload)
		{
			if (payload.Length < 8) return null;
			uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4));
			if (entryCount == 0 || 8L + (entryCount * 4L) > payload.Length) return null;
			var arr = new uint[entryCount];
			int pos = 8;
			for (uint i = 0; i < entryCount; i++)
			{
				arr[i] = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(pos, 4));
				pos += 4;
			}
			return arr;
		}
	}
}
