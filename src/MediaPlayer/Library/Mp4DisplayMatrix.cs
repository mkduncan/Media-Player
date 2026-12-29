using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Threading;

namespace MediaPlayer
{
	/// <summary>
	/// Reads from an MP4, MOV, M4V or 3GP file how its picture has to be turned: the matrix in the header of the first video
	/// track. Only the headers of the boxes on the way there are read, so the length of the file does not matter.
	/// </summary>
	internal static class Mp4DisplayMatrix
	{
		/// <summary>A usual file has fewer than a hundred boxes on the way. A damaged one can have a box in every eight bytes.</summary>
		private const int MaxBoxes = 10_000;
		private const int MatrixBytes = 36;

		/// <summary>
		/// Returns the nine numbers as FFmpeg reports them, row by row (16.16 fixed point, the third of each row 2.30), or
		/// null when there is no video track or the file is damaged before it.
		/// </summary>
		internal static int[]? TryRead(Stream stream, CancellationToken cancellationToken)
		{
			var reader = new BoxReader(stream, cancellationToken);
			long end = stream.Length;
			for (long at = 0; reader.TryReadBox(at, end, out var type, out long payload, out long boxEnd); at = boxEnd)
			{
				if (type == "moov") return ReadMovie(reader, payload, boxEnd);
			}
			return null;
		}

		private static int[]? ReadMovie(BoxReader reader, long start, long end)
		{
			int[]? movie = null;
			for (long at = start; reader.TryReadBox(at, end, out var type, out long payload, out long boxEnd); at = boxEnd)
			{
				if (type == "mvhd")
				{
					movie = reader.ReadMatrix(payload, boxEnd, offsetInVersion0: 36, offsetInVersion1: 48);
				}
				else if (type == "trak" && ReadVideoTrack(reader, payload, boxEnd) is { } track)
				{
					return movie == null ? track : Multiply(track, movie);
				}
			}
			return null;
		}

		private static int[]? ReadVideoTrack(BoxReader reader, long start, long end)
		{
			int[]? matrix = null;
			bool isVideo = false;
			for (long at = start; reader.TryReadBox(at, end, out var type, out long payload, out long boxEnd); at = boxEnd)
			{
				if (type == "tkhd")
				{
					matrix = reader.ReadMatrix(payload, boxEnd, offsetInVersion0: 40, offsetInVersion1: 52);
				}
				else if (type == "mdia")
				{
					for (long inner = payload; reader.TryReadBox(inner, boxEnd, out var innerType, out long innerPayload, out long innerEnd); inner = innerEnd)
					{
						if (innerType == "hdlr") isVideo = reader.IsVideoHandler(innerPayload, innerEnd);
					}
				}
			}
			return isVideo ? matrix : null;
		}

		/// <summary>The picture is turned as its track says, and then as the whole movie says.</summary>
		private static int[] Multiply(int[] track, int[] movie)
		{
			var result = new int[9];
			for (int row = 0; row < 3; row++)
			{
				for (int column = 0; column < 3; column++)
				{
					long sum = 0;
					for (int i = 0; i < 3; i++)
					{
						sum += ((long)track[(row * 3) + i] * movie[(i * 3) + column]) >> (i == 2 ? 30 : 16);
					}
					result[(row * 3) + column] = unchecked((int)sum);
				}
			}
			return result;
		}

		private sealed class BoxReader(Stream stream, CancellationToken cancellationToken)
		{
			private int _boxesLeft = MaxBoxes;

			/// <summary>Reads the header of the box at <paramref name="at"/>. A box that is longer than what it is in ends with it.</summary>
			internal bool TryReadBox(long at, long end, out string type, out long payload, out long boxEnd)
			{
				type = string.Empty;
				payload = boxEnd = end;
				if (at + 8 > end || _boxesLeft-- <= 0) return false;
				cancellationToken.ThrowIfCancellationRequested();

				Span<byte> header = stackalloc byte[16];
				if (!TryRead(at, header[..8])) return false;
				long size = BinaryPrimitives.ReadUInt32BigEndian(header);
				int headerLength = 8;
				if (size == 1)
				{
					if (!TryRead(at + 8, header[8..])) return false;
					size = BinaryPrimitives.ReadInt64BigEndian(header[8..]);
					headerLength = 16;
				}
				else if (size == 0)
				{
					size = end - at;
				}
				if (size < headerLength) return false;

				type = Encoding.Latin1.GetString(header.Slice(4, 4));
				payload = at + headerLength;
				if (size < end - at) boxEnd = at + size;
				return true;
			}

			internal int[]? ReadMatrix(long payload, long end, int offsetInVersion0, int offsetInVersion1)
			{
				Span<byte> bytes = stackalloc byte[MatrixBytes];
				if (payload >= end || !TryRead(payload, bytes[..1])) return null;
				long at = payload + (bytes[0] == 1 ? offsetInVersion1 : offsetInVersion0);
				if (at + MatrixBytes > end || !TryRead(at, bytes)) return null;
				var matrix = new int[9];
				for (int i = 0; i < matrix.Length; i++)
				{
					matrix[i] = BinaryPrimitives.ReadInt32BigEndian(bytes[(i * 4)..]);
				}
				return matrix;
			}

			internal bool IsVideoHandler(long payload, long end)
			{
				Span<byte> handler = stackalloc byte[4];
				return payload + 12 <= end && TryRead(payload + 8, handler) && handler.SequenceEqual("vide"u8);
			}

			private bool TryRead(long at, Span<byte> bytes)
			{
				stream.Position = at;
				return stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) == bytes.Length;
			}
		}
	}
}
