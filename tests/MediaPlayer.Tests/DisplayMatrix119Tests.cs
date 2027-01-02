using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class DisplayMatrix119Tests : IDisposable
	{
		private static readonly int[] Identity = { 65536, 0, 0, 0, 65536, 0, 0, 0, 1 << 30 };
		private static readonly int[] MirroredUpsideDown = { 0, -65536, 0, -65536, 0, 0, 0, 0, 1 << 30 };

		private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mp_matrix119_{Guid.NewGuid():N}");

		public DisplayMatrix119Tests() => Directory.CreateDirectory(_dir);

		public void Dispose()
		{
			try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
		}

		private static void RunFfmpeg(params string[] args) =>
			FfmpegProcessRunner.RunFfmpegAsync(
				new[] { "-y", "-hide_banner", "-loglevel", "error", "-nostdin" }.Concat(args),
				TimeSpan.FromMinutes(1),
				CancellationToken.None).GetAwaiter().GetResult();

		private string CreateBase()
		{
			var path = Path.Combine(_dir, "base.mp4");
			RunFfmpeg(
				"-f", "lavfi", "-i", "testsrc=s=64x48:r=30:d=0.5", "-f", "lavfi", "-i", "sine=d=0.5",
				"-map", "1:a", "-map", "0:v", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", path);
			return path;
		}

		private static int[]? ReadFfprobeMatrix(string path)
		{
			var result = FfmpegProcessRunner.RunAsync(
				FfmpegBinaryResolver.GetFfprobePath()!,
				new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream_side_data=displaymatrix", "-of", "json", path },
				TimeSpan.FromMinutes(1),
				CancellationToken.None).GetAwaiter().GetResult();
			using var doc = JsonDocument.Parse(result.StandardOutput);
			var stream = doc.RootElement.GetProperty("streams")[0];
			if (!stream.TryGetProperty("side_data_list", out var list)) return null;
			return list[0].GetProperty("displaymatrix").GetString()!
				.Split('\n', StringSplitOptions.RemoveEmptyEntries)
				.SelectMany(line => line[(line.IndexOf(':') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries))
				.Select(number => int.Parse(number, CultureInfo.InvariantCulture))
				.ToArray();
		}

		private static int[]? Read(byte[] file)
		{
			using var stream = new MemoryStream(file);
			return Mp4DisplayMatrix.TryRead(stream, CancellationToken.None);
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task ReadContainerOrientation_AllEightInEveryKindOfFile_EqualsFfprobe()
		{
			var source = CreateBase();
			var orientations = new (string Name, string[] Options, VideoTransform Expected)[]
			{
				("0", Array.Empty<string>(), VideoTransform.None),
				("90", new[] { "-display_rotation", "90" }, VideoTransform.Rotate270),
				("180", new[] { "-display_rotation", "180" }, VideoTransform.Rotate180),
				("270", new[] { "-display_rotation", "270" }, VideoTransform.Rotate90),
				("0m", new[] { "-display_hflip" }, VideoTransform.HFlip),
				("90m", new[] { "-display_rotation", "90", "-display_hflip" }, VideoTransform.AntiTranspose),
				("180m", new[] { "-display_rotation", "180", "-display_hflip" }, VideoTransform.VFlip),
				("270m", new[] { "-display_rotation", "270", "-display_hflip" }, VideoTransform.Transpose)
			};
			var kinds = new (string Extension, string[] Options)[]
			{
				(".mp4", Array.Empty<string>()),
				(".mov", new[] { "-movflags", "+faststart" }),
				(".m4v", new[] { "-movflags", "+frag_keyframe+empty_moov" }),
				(".3gp", Array.Empty<string>())
			};
			foreach (var (name, options, expected) in orientations)
			{
				foreach (var (extension, kind) in kinds)
				{
					var path = Path.Combine(_dir, name + extension);
					RunFfmpeg(options.Concat(new[] { "-i", source, "-map", "0", "-c", "copy" }).Concat(kind).Append(path).ToArray());
					using (var file = File.OpenRead(path))
					{
						Assert.Equal(ReadFfprobeMatrix(path) ?? Identity, Mp4DisplayMatrix.TryRead(file, CancellationToken.None));
					}
					Assert.Equal(expected, await VideoOrientationTransform.ReadContainerOrientationAsync(path));
				}
			}
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public async Task ReadContainerOrientation_OtherEmptyOrMissingFile_IsNone()
		{
			var mirrored = Movie(Header("mvhd", 0, 36, Identity), Track("vide", Header("tkhd", 0, 40, MirroredUpsideDown)));
			var mp4 = Path.Combine(_dir, "a.mp4");
			await File.WriteAllBytesAsync(mp4, mirrored);
			Assert.Equal(VideoTransform.AntiTranspose, await VideoOrientationTransform.ReadContainerOrientationAsync(mp4));
			var mkv = Path.Combine(_dir, "a.mkv");
			await File.WriteAllBytesAsync(mkv, mirrored);
			Assert.Equal(VideoTransform.None, await VideoOrientationTransform.ReadContainerOrientationAsync(mkv));
			var empty = Path.Combine(_dir, "empty.mp4");
			await File.WriteAllBytesAsync(empty, Array.Empty<byte>());
			Assert.Equal(VideoTransform.None, await VideoOrientationTransform.ReadContainerOrientationAsync(empty));
			Assert.Equal(VideoTransform.None, await VideoOrientationTransform.ReadContainerOrientationAsync(Path.Combine(_dir, "missing.mp4")));
		}

		[Fact]
		public void TryRead_LongHeadersLargeMovieBoxAndMatrixOfTheWholeMovie_AreRead()
		{
			// Version 1 of the headers has 64-bit times. Between them stands a box of 17 MB, and the sound track comes first.
			var movie = Movie(
				Header("mvhd", 1, 48, Identity),
				Track("soun", Header("tkhd", 1, 52, Identity)),
				Box("free", new byte[17 * 1024 * 1024]),
				Track("vide", Header("tkhd", 1, 52, MirroredUpsideDown)));
			Assert.Equal(MirroredUpsideDown, Read(movie));

			// The track is mirrored and the movie turned by half a circle.
			int[] mirrored = { -65536, 0, 0, 0, 65536, 0, 64 << 16, 0, 1 << 30 };
			int[] halfTurn = { -65536, 0, 0, 0, -65536, 0, 64 << 16, 48 << 16, 1 << 30 };
			var both = Movie(Header("mvhd", 0, 36, halfTurn), Track("vide", Header("tkhd", 0, 40, mirrored)));
			Assert.Equal(new[] { 65536, 0, 0, 0, -65536, 0, 0, 48 << 16, 1 << 30 }, Read(both));

			// A box with a 64-bit length before the movie.
			var large = new byte[16 + 32];
			BinaryPrimitives.WriteUInt32BigEndian(large, 1);
			"mdat"u8.CopyTo(large.AsSpan(4));
			BinaryPrimitives.WriteUInt64BigEndian(large.AsSpan(8), (ulong)large.Length);
			Assert.Equal(MirroredUpsideDown, Read(large.Concat(movie).ToArray()));

			Assert.Null(Read(Movie(Header("mvhd", 0, 36, Identity), Track("soun", Header("tkhd", 0, 40, MirroredUpsideDown)))));
		}

		[Fact]
		[Trait("Category", "Ffmpeg")]
		public void TryRead_ThousandDamagedFiles_EndQuickly()
		{
			var original = File.ReadAllBytes(CreateBase());
			int movie = original.AsSpan().IndexOf("moov"u8) - 4;
			var random = new Random(119);
			var longest = TimeSpan.Zero;
			void Check(byte[] file, string what)
			{
				var watch = Stopwatch.StartNew();
				_ = Read(file);
				if (watch.Elapsed > longest) longest = watch.Elapsed;
				Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"{what}: {watch.ElapsedMilliseconds} ms");
			}

			for (int i = 0; i < 1_000; i++)
			{
				var damaged = (byte[])original.Clone();
				if (i % 2 == 0)
				{
					// Wrong lengths and names in the headers, on which the reader depends.
					for (int n = random.Next(1, 6); n > 0; n--)
					{
						int at = random.Next(movie, damaged.Length - 4);
						int value = random.Next(4) switch { 0 => 0, 1 => 1, 2 => -1, _ => random.Next() };
						BinaryPrimitives.WriteInt32BigEndian(damaged.AsSpan(at), value);
					}
				}
				else
				{
					damaged = damaged[..random.Next(damaged.Length)];
				}
				Check(damaged, $"file {i}");
			}

			// The worst case: nothing but empty boxes, at the top and in the movie.
			var boxes = new byte[40 * 1024 * 1024];
			for (int at = 0; at < boxes.Length; at += 8)
			{
				BinaryPrimitives.WriteUInt32BigEndian(boxes.AsSpan(at), 8);
				"free"u8.CopyTo(boxes.AsSpan(at + 4));
			}
			Check(boxes, "empty boxes");
			Check(Box("moov", boxes), "empty boxes in the movie");
		}

		private static byte[] Movie(params byte[][] boxes) => Box("moov", boxes.SelectMany(b => b).ToArray());

		private static byte[] Track(string handler, byte[] header)
		{
			var hdlr = new byte[24];
			Encoding.ASCII.GetBytes(handler, hdlr.AsSpan(8));
			return Box("trak", header.Concat(Box("mdia", Box("hdlr", hdlr))).ToArray());
		}

		private static byte[] Header(string type, byte version, int matrixAt, IReadOnlyList<int> matrix)
		{
			var payload = new byte[matrixAt + 36 + 8];
			payload[0] = version;
			for (int i = 0; i < matrix.Count; i++)
			{
				BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(matrixAt + (i * 4)), matrix[i]);
			}
			return Box(type, payload);
		}

		private static byte[] Box(string type, byte[] payload)
		{
			var box = new byte[payload.Length + 8];
			BinaryPrimitives.WriteInt32BigEndian(box, box.Length);
			Encoding.ASCII.GetBytes(type, box.AsSpan(4));
			payload.CopyTo(box, 8);
			return box;
		}
	}
}
