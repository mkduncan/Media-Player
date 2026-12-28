using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class MirroredOrientation118Tests : IDisposable
	{
		private readonly string _dir;

		public MirroredOrientation118Tests()
		{
			_dir = Path.Combine(Path.GetTempPath(), $"mp_mirror118_{Guid.NewGuid():N}");
			Directory.CreateDirectory(_dir);
		}

		public void Dispose()
		{
			try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); } catch { }
		}

		[Theory]
		[InlineData("00000000: 65536 0 0\n00000001: 0 65536 0\n00000002: 0 0 1073741824", VideoTransform.None)]
		[InlineData("00000000: 0 -65536 0\n00000001: 65536 0 0\n00000002: 0 0 1073741824", VideoTransform.Rotate270)]
		[InlineData("00000000: -65536 0 0\n00000001: 0 -65536 0\n00000002: 0 0 1073741824", VideoTransform.Rotate180)]
		[InlineData("00000000: 0 65536 0\n00000001: -65536 0 0\n00000002: 0 0 1073741824", VideoTransform.Rotate90)]
		[InlineData("00000000: -65536 0 0\n00000001: 0 65536 0\n00000002: 0 0 1073741824", VideoTransform.HFlip)]
		[InlineData("00000000: 0 -65536 0\n00000001: -65536 0 0\n00000002: 0 0 1073741824", VideoTransform.AntiTranspose)]
		[InlineData("00000000: 65536 0 0\n00000001: 0 -65536 0\n00000002: 0 0 1073741824", VideoTransform.VFlip)]
		[InlineData("00000000: 0 65536 0\n00000001: 65536 0 0\n00000002: 0 0 1073741824", VideoTransform.Transpose)]
		[InlineData("00000000: -131072 0 0\n00000001: 0 131072 0\n00000002: 0 0 1073741824", VideoTransform.HFlip)]
		public void TryParseDisplayMatrix_ParsesAllEightOrientations(string matrixText, VideoTransform expected)
		{
			Assert.Equal(expected, VideoOrientationTransform.TryParseDisplayMatrix(matrixText));
		}

		[Theory]
		[InlineData(null)]
		[InlineData("")]
		[InlineData("not a matrix")]
		[InlineData("00000000: 0 0 0\n00000001: 0 0 0")]
		[InlineData("00000000: 46341 46341 0\n00000001: -46341 46341 0")] // 45-degree rotation
		[InlineData("00000000: 65536 65536 0\n00000001: 0 65536 0")] // shear (non-orthogonal)
		public void TryParseDisplayMatrix_RejectsInvalidOrNonAxisAligned(string? matrixText)
		{
			Assert.Null(VideoOrientationTransform.TryParseDisplayMatrix(matrixText));
		}

		[Fact]
		public void DihedralGroup_ComposeAndInvert_MatchCornerPermutationsAndNonCommutativity()
		{
			var all = Enum.GetValues<VideoTransform>();
			Assert.Equal(8, all.Length);

			foreach (var a in all)
			{
				Assert.Equal(VideoTransform.None, VideoOrientationTransform.Compose(a, VideoOrientationTransform.Invert(a)));
				Assert.Equal(VideoTransform.None, VideoOrientationTransform.Compose(VideoOrientationTransform.Invert(a), a));

				foreach (var b in all)
				{
					var composed = VideoOrientationTransform.Compose(a, b);
					Assert.Equal(ApplyCorners(a, ApplyCorners(b, "RG/BW")), ApplyCorners(composed, "RG/BW"));
				}
			}

			// Turns and mirrors do not commute in D4: Rotate90 o HFlip != HFlip o Rotate90.
			Assert.NotEqual(
				VideoOrientationTransform.Compose(VideoTransform.Rotate90, VideoTransform.HFlip),
				VideoOrientationTransform.Compose(VideoTransform.HFlip, VideoTransform.Rotate90));
		}

		[Fact]
		public void ComputeVlcFilter_SolvesAll32Combinations_VlcAppliedAfterFilterEqualsUserAfterTrue()
		{
			var allOrientations = Enum.GetValues<VideoTransform>();
			var allRotations = Enum.GetValues<VideoRotation>();

			foreach (var trueOrientation in allOrientations)
			{
				var vlcApplied = VideoOrientationTransform.GetVlcMp4DisplayOrientation(trueOrientation);
				foreach (var userRotation in allRotations)
				{
					var filter = VideoOrientationTransform.ComputeVlcFilter(trueOrientation, userRotation);
					var onScreen = VideoOrientationTransform.Compose(vlcApplied, filter);
					var desired = VideoOrientationTransform.Compose(
						VideoOrientationTransform.FromUserRotation(userRotation),
						trueOrientation);

					Assert.Equal(desired, onScreen);
					Assert.Equal(ApplyCorners(desired, "RG/BW"), ApplyCorners(onScreen, "RG/BW"));
				}
			}

			// Unflipped files with 0° user rotation need no filter (zero engine restarts).
			Assert.Equal(VideoTransform.None, VideoOrientationTransform.ComputeVlcFilter(VideoTransform.None, VideoRotation.Rotate0));
			Assert.Equal(VideoTransform.None, VideoOrientationTransform.ComputeVlcFilter(VideoTransform.Rotate90, VideoRotation.Rotate0));
			Assert.Equal(VideoTransform.None, VideoOrientationTransform.ComputeVlcFilter(VideoTransform.Rotate180, VideoRotation.Rotate0));
			Assert.Equal(VideoTransform.None, VideoOrientationTransform.ComputeVlcFilter(VideoTransform.Rotate270, VideoRotation.Rotate0));

			// All four mirrored MP4 orientations need vflip at 0° user rotation.
			Assert.Equal(VideoTransform.VFlip, VideoOrientationTransform.ComputeVlcFilter(VideoTransform.HFlip, VideoRotation.Rotate0));
			Assert.Equal(VideoTransform.VFlip, VideoOrientationTransform.ComputeVlcFilter(VideoTransform.VFlip, VideoRotation.Rotate0));
			Assert.Equal(VideoTransform.VFlip, VideoOrientationTransform.ComputeVlcFilter(VideoTransform.Transpose, VideoRotation.Rotate0));
			Assert.Equal(VideoTransform.VFlip, VideoOrientationTransform.ComputeVlcFilter(VideoTransform.AntiTranspose, VideoRotation.Rotate0));
		}

		[Theory]
		[InlineData(VideoTransform.None, false, null, null)]
		[InlineData(VideoTransform.Rotate90, true, "90", "transpose=clock")]
		[InlineData(VideoTransform.Rotate180, false, "180", "hflip,vflip")]
		[InlineData(VideoTransform.Rotate270, true, "270", "transpose=cclock")]
		[InlineData(VideoTransform.HFlip, false, "hflip", "hflip")]
		[InlineData(VideoTransform.VFlip, false, "vflip", "vflip")]
		[InlineData(VideoTransform.Transpose, true, "transpose", "transpose=cclock_flip")]
		[InlineData(VideoTransform.AntiTranspose, true, "antitranspose", "transpose=clock_flip")]
		public void TransformHelpers_MapVlcArgumentsFfmpegFilterAndAxisSwap(
			VideoTransform transform, bool expectedSwapsAxes, string? expectedVlcType, string? expectedFfmpegFilter)
		{
			Assert.Equal(expectedSwapsAxes, VideoOrientationTransform.SwapsAxes(transform));
			Assert.Equal(expectedVlcType, VideoOrientationTransform.ToVlcTransformType(transform));
			Assert.Equal(expectedFfmpegFilter, VideoOrientationTransform.ToFfmpegFilter(transform));

			var vlcArgs = VlcMediaOptions.BuildLibVlcStartupArguments(AudioNormalizationMode.None, transform);
			if (expectedVlcType == null)
			{
				Assert.DoesNotContain("--video-filter=transform", vlcArgs);
			}
			else
			{
				Assert.Contains("--video-filter=transform", vlcArgs);
				Assert.Contains($"--transform-type={expectedVlcType}", vlcArgs);
			}

			var exactArgs = ExactFrameReferences.BuildArguments("video.mp4", 0, 1000, 160, 128, transform, cropRatio: null);
			int vfIndex = exactArgs.ToList().IndexOf("-vf");
			Assert.True(vfIndex >= 0 && vfIndex + 1 < exactArgs.Count);
			if (expectedFfmpegFilter == null)
			{
				Assert.StartsWith("scale=", exactArgs[vfIndex + 1], StringComparison.Ordinal);
			}
			else
			{
				Assert.StartsWith(expectedFfmpegFilter + ",", exactArgs[vfIndex + 1], StringComparison.Ordinal);
			}
		}

		[Theory]
		[InlineData("clip.mp4", true)]
		[InlineData("clip.MOV", true)]
		[InlineData("clip.m4v", true)]
		[InlineData("clip.3gp", true)]
		[InlineData("clip.mkv", false)]
		[InlineData("clip.avi", false)]
		[InlineData("clip.webm", false)]
		[InlineData("clip.ts", false)]
		[InlineData("", false)]
		[InlineData(null, false)]
		public void SupportsContainerDisplayMatrix_LimitsToIsoBmffContainers(string? path, bool expected)
		{
			Assert.Equal(expected, VideoOrientationTransform.SupportsContainerDisplayMatrix(path));
		}

		[Fact]
		public void MediaProbeParser_PrefersDisplayMatrixOverScalarRotation()
		{
			// rot0_hflip reports rotation=-180 AND displaymatrix [[-65536, 0], [0, 65536]].
			const string json = """
			{
			  "streams": [
			    {
			      "codec_type": "video",
			      "width": 160,
			      "height": 128,
			      "side_data_list": [
			        {
			          "side_data_type": "Display Matrix",
			          "displaymatrix": "\n00000000:       -65536           0           0\n00000001:            0       65536           0\n00000002:            0           0  1073741824\n",
			          "rotation": -180
			        }
			      ]
			    }
			  ]
			}
			""";

			var parsed = MediaProbeParser.ParseFfprobeJson(json);
			Assert.Equal(VideoTransform.HFlip, parsed.DisplayOrientation);
			Assert.Equal(VideoTransform.HFlip, VideoOrientationTransform.ParseFfprobeJson(json));
		}

		[Fact]
		public async Task ProbeContainerOrientationAsync_ReturnsNoneForNonMp4OrMissingFfprobe()
		{
			var mkvPath = Path.Combine(_dir, "sample.mkv");
			await File.WriteAllBytesAsync(mkvPath, Array.Empty<byte>());
			Assert.Equal(VideoTransform.None, await VideoOrientationTransform.ProbeContainerOrientationAsync(mkvPath));

			var mp4Path = Path.Combine(_dir, "sample.mp4");
			await File.WriteAllBytesAsync(mp4Path, Array.Empty<byte>());
			var oldPath = Environment.GetEnvironmentVariable("PATH");
			try
			{
				Environment.SetEnvironmentVariable("PATH", _dir);
				FfmpegBinaryResolver.ResetForTests();
				Assert.Equal(VideoTransform.None, await VideoOrientationTransform.ProbeContainerOrientationAsync(mp4Path));
			}
			finally
			{
				Environment.SetEnvironmentVariable("PATH", oldPath);
				FfmpegBinaryResolver.ResetForTests();
			}
		}

		[Fact]
		public async Task ProbeAndThumbnails_AllFourMirroredOrientations_AreDetectedAndUpright()
		{
			var ffmpeg = FfmpegBinaryResolver.GetFfmpegPath();
			var ffprobe = FfmpegBinaryResolver.GetFfprobePath();
			Assert.False(string.IsNullOrWhiteSpace(ffmpeg), "ffmpeg.exe must be on PATH.");
			Assert.False(string.IsNullOrWhiteSpace(ffprobe), "ffprobe.exe must be on PATH.");

			// Create one 4-quadrant color video (RG/BW) and tag all 4 mirrored orientations.
			var baseMp4 = Path.Combine(_dir, "quads.mp4");
			RunFfmpeg(ffmpeg!,
				"-f", "lavfi", "-i", "color=c=black:s=160x128:r=30:d=2",
				"-vf", "format=rgb24,geq=r='if(lt(X,80),if(lt(Y,64),235,16),if(lt(Y,64),16,235))':g='if(lt(X,80),16,235)':b='if(lt(Y,64),16,235)',format=yuv420p",
				"-c:v", "libx264", "-g", "30", "-pix_fmt", "yuv420p", baseMp4);

			var cases = new (string Name, string[] DisplayArgs, VideoTransform ExpectedOrient, string ExpectedCorners)[]
			{
				("rot0_hflip", new[] { "-display_hflip" }, VideoTransform.HFlip, "GR/WB"),
				("rot90_hflip", new[] { "-display_rotation", "90", "-display_hflip" }, VideoTransform.AntiTranspose, "WG/BR"),
				("rot180_hflip", new[] { "-display_rotation", "180", "-display_hflip" }, VideoTransform.VFlip, "BW/RG"),
				("rot270_hflip", new[] { "-display_rotation", "270", "-display_hflip" }, VideoTransform.Transpose, "RB/GW"),
			};

			using var cache = new ThumbnailCache(Path.Combine(_dir, "thumbs"));
			foreach (var c in cases)
			{
				var path = Path.Combine(_dir, $"{c.Name}.mp4");
				var args = new List<string>(c.DisplayArgs) { "-i", baseMp4, "-c", "copy", path };
				RunFfmpeg(ffmpeg!, args.ToArray());

				var detected = await VideoOrientationTransform.ProbeContainerOrientationAsync(path, TimeSpan.FromSeconds(2));
				Assert.Equal(c.ExpectedOrient, detected);

				var info = new VideoFileInfo
				{
					FilePath = path,
					Filename = Path.GetFileName(path),
					Directory = _dir,
					DurationMs = 2000
				};
				var thumbPath = await cache.GetThumbnailPathAsync(info, CancellationToken.None);
				Assert.NotNull(thumbPath);
				using var thumb = new Bitmap(thumbPath!);
				var box = FindNonBlackBox(thumb);
				Assert.Equal(c.ExpectedCorners, ReadCorners(thumb, box));
			}
		}

		private static string ApplyCorners(VideoTransform transform, string rgBw)
		{
			// Use GDI+ RotateFlipType on a 2x2 bitmap to cross-check corner permutation independently.
			var map = new Dictionary<char, Color>
			{
				['R'] = Color.Red,
				['G'] = Color.Lime,
				['B'] = Color.Blue,
				['W'] = Color.White
			};
			var rev = map.ToDictionary(kv => kv.Value.ToArgb(), kv => kv.Key);
			using var bmp = new Bitmap(2, 2);
			bmp.SetPixel(0, 0, map[rgBw[0]]);
			bmp.SetPixel(1, 0, map[rgBw[1]]);
			bmp.SetPixel(0, 1, map[rgBw[3]]);
			bmp.SetPixel(1, 1, map[rgBw[4]]);
			bmp.RotateFlip(VideoOrientationTransform.ToRotateFlipType(transform));
			return $"{rev[bmp.GetPixel(0, 0).ToArgb()]}{rev[bmp.GetPixel(1, 0).ToArgb()]}/{rev[bmp.GetPixel(0, 1).ToArgb()]}{rev[bmp.GetPixel(1, 1).ToArgb()]}";
		}

		private static Rectangle FindNonBlackBox(Bitmap bmp)
		{
			int minX = bmp.Width, minY = bmp.Height, maxX = -1, maxY = -1;
			for (int y = 0; y < bmp.Height; y++)
			{
				for (int x = 0; x < bmp.Width; x++)
				{
					var c = bmp.GetPixel(x, y);
					if (c.R > 40 || c.G > 40 || c.B > 40)
					{
						if (x < minX) minX = x;
						if (y < minY) minY = y;
						if (x > maxX) maxX = x;
						if (y > maxY) maxY = y;
					}
				}
			}
			Assert.True(maxX > minX && maxY > minY, "Expected non-black thumbnail content.");
			return new Rectangle(minX, minY, maxX - minX + 1, maxY - minY + 1);
		}

		private static string ReadCorners(Bitmap bmp, Rectangle box)
		{
			char At(double fx, double fy)
			{
				var c = bmp.GetPixel(box.X + (int)(box.Width * fx), box.Y + (int)(box.Height * fy));
				if (c.R > 150 && c.G > 150 && c.B > 150) return 'W';
				if (c.R > 150 && c.G < 100 && c.B < 100) return 'R';
				if (c.G > 150 && c.R < 100 && c.B < 100) return 'G';
				if (c.B > 150 && c.R < 100 && c.G < 100) return 'B';
				return '?';
			}

			return $"{At(0.18, 0.18)}{At(0.82, 0.18)}/{At(0.18, 0.82)}{At(0.82, 0.82)}";
		}

		private static void RunFfmpeg(string ffmpeg, params string[] args)
		{
			var psi = new ProcessStartInfo
			{
				FileName = ffmpeg,
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardError = true
			};
			psi.ArgumentList.Add("-y");
			psi.ArgumentList.Add("-hide_banner");
			psi.ArgumentList.Add("-loglevel");
			psi.ArgumentList.Add("error");
			foreach (var a in args) psi.ArgumentList.Add(a);
			using var p = Process.Start(psi)!;
			var stderr = p.StandardError.ReadToEnd();
			Assert.True(p.WaitForExit(30_000), "ffmpeg timed out.");
			Assert.True(p.ExitCode == 0, $"ffmpeg failed ({p.ExitCode}): {stderr}");
		}
	}
}
