using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using LibVLCSharp.Shared;
using Xunit;
using Xunit.Abstractions;

namespace MediaPlayer.Measurements
{
	/// <summary>
	/// Empirical measurement of LibVLC 3.0.24 behavior across all 8 display-matrix orientations
	/// (4 rotations x unflipped/hflip, plus vflip and MKV) and all 7 transform-type filter values.
	/// </summary>
	public sealed class MirroredOrientationProbeTests
	{
		private const string FourQuadrantsFilter =
			"format=rgb24," +
			"geq=r='if(lt(Y,H/2),if(lt(X,W/2),240,16),if(lt(X,W/2),16,240))'" +
			":g='if(lt(Y,H/2),if(lt(X,W/2),16,240),if(lt(X,W/2),16,240))'" +
			":b='if(lt(Y,H/2),if(lt(X,W/2),16,16),if(lt(X,W/2),240,240))'," +
			"format=yuv420p";

		private readonly ITestOutputHelper _output;

		public MirroredOrientationProbeTests(ITestOutputHelper output)
		{
			_output = output;
		}

		[Fact]
		public void Probe_AllEightOrientationsAndSevenVlcTransforms()
		{
			Core.Initialize();
			var dir = Path.Combine(Path.GetTempPath(), $"mp_mirror_probe_{Guid.NewGuid():N}");
			Directory.CreateDirectory(dir);
			try
			{
				var plain = Path.Combine(dir, "plain.mp4");
				MeasurementMediaFixture.RunFfmpeg(
					"-f", "lavfi", "-i", "color=c=black:s=160x128:r=30:d=3",
					"-vf", FourQuadrantsFilter,
					"-c:v", "libx264", "-preset", "ultrafast", "-g", "30", "-pix_fmt", "yuv420p",
					plain);

				var cases = new (string Label, string Ext, string[] DisplayFlags)[]
				{
					("rot0", ".mp4", new[] { "-display_rotation", "0" }),
					("rot90", ".mp4", new[] { "-display_rotation", "90" }),
					("rot180", ".mp4", new[] { "-display_rotation", "180" }),
					("rot270", ".mp4", new[] { "-display_rotation", "270" }),
					("rot0_hflip", ".mp4", new[] { "-display_rotation", "0", "-display_hflip" }),
					("rot90_hflip", ".mp4", new[] { "-display_rotation", "90", "-display_hflip" }),
					("rot180_hflip", ".mp4", new[] { "-display_rotation", "180", "-display_hflip" }),
					("rot270_hflip", ".mp4", new[] { "-display_rotation", "270", "-display_hflip" }),
					("rot0_vflip", ".mp4", new[] { "-display_rotation", "0", "-display_vflip" }),
					("rot90_hflip_mkv", ".mkv", new[] { "-display_rotation", "90", "-display_hflip" }),
					("rot0_hflip_mkv", ".mkv", new[] { "-display_rotation", "0", "-display_hflip" })
				};

				var filePaths = new Dictionary<string, string>(StringComparer.Ordinal);
				_output.WriteLine("=== PART A: ALL ORIENTATIONS (NO TRANSFORM FILTER) ===");
				foreach (var (label, ext, flags) in cases)
				{
					var outFile = Path.Combine(dir, label + ext);
					var args = new List<string>(flags) { "-i", plain, "-c", "copy", outFile };
					MeasurementMediaFixture.RunFfmpeg(args.ToArray());
					filePaths[label] = outFile;

					var (matrixSummary, probeRot) = ReadFfprobeDisplayMatrix(outFile);
					var (ffCorners, ffSize) = ReadFfmpegCorners(dir, outFile, label);
					var (vlcOrient, screenCorners, screenBox, snapCorners, snapSize) = ProbeWithVlc(dir, outFile, transformType: null);

					_output.WriteLine(
						$"ORIENT {label,-16} | ffprobeRot={probeRot,-4} | ff={ffCorners} ({ffSize.Width}x{ffSize.Height}) " +
						$"| vlcOrient={vlcOrient,-11} | vlcScreen={screenCorners} ({screenBox.Width}x{screenBox.Height}) " +
						$"| vlcSnap={snapCorners} ({snapSize.Width}x{snapSize.Height}) | matrix=[{matrixSummary}]");
				}

				_output.WriteLine("=== PART B: ALL 7 TRANSFORM-TYPE VALUES ON rot0 (RG/BW) ===");
				foreach (var t in new[] { "90", "180", "270", "hflip", "vflip", "transpose", "antitranspose" })
				{
					var (vlcOrient, screenCorners, screenBox, snapCorners, snapSize) = ProbeWithVlc(dir, filePaths["rot0"], transformType: t);
					_output.WriteLine(
						$"TRANSFORM rot0+{t,-13} | vlcOrient={vlcOrient,-11} | vlcScreen={screenCorners} ({screenBox.Width}x{screenBox.Height}) " +
						$"| vlcSnap={snapCorners} ({snapSize.Width}x{snapSize.Height})");
				}

				_output.WriteLine("=== PART C: TRANSFORM ORDER CHECK ON rot90 AND rot90_hflip ===");
				foreach (var fileKey in new[] { "rot90", "rot90_hflip", "rot0_hflip" })
				{
					foreach (var t in new[] { "90", "hflip", "vflip", "transpose", "antitranspose" })
					{
						var (vlcOrient, screenCorners, screenBox, snapCorners, snapSize) = ProbeWithVlc(dir, filePaths[fileKey], transformType: t);
						_output.WriteLine(
							$"ORDER {fileKey,-12}+{t,-13} | vlcOrient={vlcOrient,-11} | vlcScreen={screenCorners} ({screenBox.Width}x{screenBox.Height}) " +
							$"| vlcSnap={snapCorners} ({snapSize.Width}x{snapSize.Height})");
					}
				}
			}
			finally
			{
				try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
			}
		}

		private static (string MatrixSummary, string Rotation) ReadFfprobeDisplayMatrix(string filePath)
		{
			var json = MeasurementMediaFixture.RunFfprobe(
				"-v", "error", "-print_format", "json", "-show_streams", "-select_streams", "v:0", filePath);
			using var doc = JsonDocument.Parse(json);
			var stream = doc.RootElement.GetProperty("streams")[0];
			string rot = "none";
			string matrix = "none";
			if (stream.TryGetProperty("side_data_list", out var sideData) && sideData.ValueKind == JsonValueKind.Array)
			{
				foreach (var item in sideData.EnumerateArray())
				{
					if (item.TryGetProperty("rotation", out var rProp))
					{
						rot = rProp.ToString();
					}
					if (item.TryGetProperty("displaymatrix", out var mProp))
					{
						matrix = (mProp.GetString() ?? string.Empty).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " | ", StringComparison.Ordinal).Trim();
					}
				}
			}
			return (matrix, rot);
		}

		private static (string Corners, Size Size) ReadFfmpegCorners(string dir, string videoPath, string tag)
		{
			var png = Path.Combine(dir, $"ff_{tag}.png");
			MeasurementMediaFixture.RunFfmpeg("-ss", "0.5", "-i", videoPath, "-frames:v", "1", png);
			using var bmp = new Bitmap(png);
			return (ClassifyCorners(bmp, new Rectangle(Point.Empty, bmp.Size)), bmp.Size);
		}

		private static (string VlcOrientation, string ScreenCorners, Rectangle ScreenBox, string SnapCorners, Size SnapSize) ProbeWithVlc(
			string dir,
			string videoPath,
			string? transformType)
		{
			string vlcOrient = "Unknown";
			string screenCorners = "????";
			Rectangle screenBox = Rectangle.Empty;
			string snapCorners = "????";
			Size snapSize = Size.Empty;

			MeasurementMediaFixture.RunOnSta(() =>
			{
				using var host = new Form
				{
					Width = 360,
					Height = 360,
					StartPosition = FormStartPosition.Manual,
					Left = 40,
					Top = 40,
					ShowInTaskbar = false
				};
				using var panel = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black };
				host.Controls.Add(panel);
				host.Show();
				Application.DoEvents();

				var vlcArgs = new List<string>
				{
					"--no-video-title-show",
					"--no-snapshot-preview",
					"--snapshot-format=png",
					"--no-osd",
					"--no-audio",
					"--quiet"
				};
				if (!string.IsNullOrEmpty(transformType))
				{
					vlcArgs.Add("--video-filter=transform");
					vlcArgs.Add($"--transform-type={transformType}");
				}

				using var libVlc = new LibVLC(vlcArgs.ToArray());
				using var backend = new LibVlcPlaybackBackend(libVlc, () => panel.Handle);
				backend.NativePlayer!.Hwnd = panel.Handle;
				Assert.True(backend.OpenAndPlay(videoPath, Array.Empty<string>(), 1.0f, 0));

				var deadline = Environment.TickCount64 + 10_000;
				while (Environment.TickCount64 < deadline && (!backend.IsPlaying || backend.Time < 200))
				{
					Application.DoEvents();
					Thread.Sleep(20);
				}
				Assert.True(backend.IsPlaying, $"VLC failed to play {videoPath} (transform={transformType ?? "none"}).");
				Thread.Sleep(150);
				Application.DoEvents();

				vlcOrient = ReadVideoOrientationName(backend);

				// Capture screen via PrintWindow and find bounding box of non-black video pixels.
				using (var screenBmp = PrintControl(panel))
				{
					screenBox = FindNonBlackBox(screenBmp);
					screenCorners = screenBox.Width >= 8 && screenBox.Height >= 8
						? ClassifyCorners(screenBmp, screenBox)
						: "BLACK";
				}

				// Take snapshot with retry (VLC 3 can drop snapshot requests without error).
				var snapPath = Path.Combine(dir, $"snap_{Guid.NewGuid():N}.png");
				for (int attempt = 0; attempt < 5; attempt++)
				{
					if (backend.TakeSnapshot(snapPath, 0, 0))
					{
						var snapDl = Environment.TickCount64 + 2_000;
						while (Environment.TickCount64 < snapDl && (!File.Exists(snapPath) || new FileInfo(snapPath).Length == 0))
						{
							Application.DoEvents();
							Thread.Sleep(20);
						}
						if (File.Exists(snapPath) && new FileInfo(snapPath).Length > 0) break;
					}
					Thread.Sleep(60);
				}

				if (File.Exists(snapPath) && new FileInfo(snapPath).Length > 0)
				{
					using var snapBmp = new Bitmap(snapPath);
					snapSize = snapBmp.Size;
					snapCorners = ClassifyCorners(snapBmp, new Rectangle(Point.Empty, snapBmp.Size));
				}

				backend.Stop();
				host.Close();
			});

			return (vlcOrient, screenCorners, screenBox, snapCorners, snapSize);
		}

		private static string ReadVideoOrientationName(LibVlcPlaybackBackend backend)
		{
			// Reflect private _currentMedia under _mediaLock? Better: PictureTurn already encodes VideoOrientation 1-to-1!
			var turn = backend.PictureTurn;
			return turn switch
			{
				RotateFlipType.RotateNoneFlipNone => "TopLeft",
				RotateFlipType.RotateNoneFlipX => "TopRight",
				RotateFlipType.RotateNoneFlipY => "BottomLeft",
				RotateFlipType.Rotate180FlipNone => "BottomRight",
				RotateFlipType.Rotate90FlipX => "LeftTop",
				RotateFlipType.Rotate90FlipNone => "RightTop",
				RotateFlipType.Rotate270FlipNone => "LeftBottom",
				RotateFlipType.Rotate270FlipX => "RightBottom",
				_ => turn.ToString()
			};
		}

		private static Rectangle FindNonBlackBox(Bitmap bmp)
		{
			int minX = bmp.Width, minY = bmp.Height, maxX = -1, maxY = -1;
			for (int y = 2; y < bmp.Height - 2; y += 2)
			{
				for (int x = 2; x < bmp.Width - 2; x += 2)
				{
					var c = bmp.GetPixel(x, y);
					if (c.R > 40 || c.G > 40 || c.B > 40)
					{
						if (x < minX) minX = x;
						if (x > maxX) maxX = x;
						if (y < minY) minY = y;
						if (y > maxY) maxY = y;
					}
				}
			}
			if (maxX <= minX || maxY <= minY) return Rectangle.Empty;
			return Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1);
		}

		private static string ClassifyCorners(Bitmap bmp, Rectangle rect)
		{
			char Sample(double fx, double fy)
			{
				int x = Math.Clamp(rect.X + (int)(rect.Width * fx), 0, bmp.Width - 1);
				int y = Math.Clamp(rect.Y + (int)(rect.Height * fy), 0, bmp.Height - 1);
				var c = bmp.GetPixel(x, y);
				bool r = c.R > 140;
				bool g = c.G > 140;
				bool b = c.B > 140;
				if (r && g && b) return 'W';
				if (r && !g && !b) return 'R';
				if (!r && g && !b) return 'G';
				if (!r && !g && b) return 'B';
				return '?';
			}

			char tl = Sample(0.25, 0.25);
			char tr = Sample(0.75, 0.25);
			char bl = Sample(0.25, 0.75);
			char br = Sample(0.75, 0.75);
			return $"{tl}{tr}/{bl}{br}";
		}

		private static Bitmap PrintControl(Control control)
		{
			var bmp = new Bitmap(control.ClientSize.Width, control.ClientSize.Height);
			using var g = Graphics.FromImage(bmp);
			var hdc = g.GetHdc();
			try { Assert.True(PrintWindow(control.Handle, hdc, 2)); }
			finally { g.ReleaseHdc(hdc); }
			return bmp;
		}

		[DllImport("user32.dll")]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
	}
}
