using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Orchestrates local face detection, tracking, and optional demographic attribute estimation:
	///   • Detection        — <c>det_10g.onnx</c> (<see cref="ScfrdFaceDetector"/>)
	///   • Age &amp; Gender — <c>genderage.onnx</c> (optional, off by default; float32 RGB 96×96)
	///   • Race / Ethnicity — <c>fairface_ethnicity.onnx</c> (optional, off by default; float32 RGB 224×224)
	/// </summary>
	public sealed class FacialAnalyzer : IDisposable
	{
		// Output [0,0]=female score, [0,1]=male score, [0,2]=normalised age (×100).
		private static readonly string[] GenderLabels = { "Female", "Male" };

		private static readonly string[] FairFaceRaceLabels =
		{
			"White", "Black", "Latino/Hispanic",
			"East Asian", "SE Asian", "Indian", "Middle Eastern"
		};

		private ScfrdFaceDetector? _detector;
		private InferenceSession? _genderAgeSession;
		private string? _genderAgeInput;
		private InferenceSession? _fairFaceSession;
		private string? _fairFaceInput;
		private bool _genderAgeLogged;
		private int _attributeFrameCounter;

		public bool HasWorkingDetector => _detector != null;
		public bool HasGenderAgeModel => _genderAgeSession != null;
		public bool HasEthnicityModel => _fairFaceSession != null;

		public void LoadDetector(string? path)
		{
			_detector?.Dispose();
			_detector = null;
			if (!IsUsable(path)) return;
			try
			{
				_detector = new ScfrdFaceDetector(path!);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"Failed to load SCRFD detector: {ex.Message}");
			}
		}

		public void LoadGenderAgeModel(string? path)
		{
			UnloadGenderAgeModel();
			if (!IsUsable(path)) return;
			try
			{
				using var so = new SessionOptions();
				so.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
				_genderAgeSession = new InferenceSession(path!, so);
				_genderAgeInput = _genderAgeSession.InputMetadata.Keys.First();

				var inputMeta = _genderAgeSession.InputMetadata[_genderAgeInput];
				var output = _genderAgeSession.OutputMetadata.FirstOrDefault();
				if (output.Value != null)
				{
					int outputWidth = output.Value.Dimensions.Length > 0
						? output.Value.Dimensions[^1]
						: -1;
					if (outputWidth > 0 && outputWidth != 3)
					{
						throw new InvalidOperationException(
							$"Unexpected genderage output shape: [{FormatDims(output.Value.Dimensions)}].");
					}

					long fileBytes = 0;
					try { fileBytes = new FileInfo(path!).Length; } catch { }
					Logger.Log(
						Logger.Level.Info,
						$"Loaded genderage model '{Path.GetFileName(path)}' ({fileBytes} bytes), " +
						$"input='{_genderAgeInput}'[{FormatDims(inputMeta.Dimensions)}], " +
						$"output='{output.Key}'[{FormatDims(output.Value.Dimensions)}]");
				}
			}
			catch (Exception ex)
			{
				UnloadGenderAgeModel();
				Logger.Log(Logger.Level.Error, $"Failed to load genderage model: {ex.Message}");
			}
		}

		public void LoadEthnicityModel(string? path)
		{
			UnloadEthnicityModel();
			if (!IsUsable(path)) return;
			try
			{
				using var so = new SessionOptions();
				so.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
				_fairFaceSession = new InferenceSession(path!, so);
				_fairFaceInput = _fairFaceSession.InputMetadata.Keys.First();
			}
			catch (Exception ex)
			{
				UnloadEthnicityModel();
				Logger.Log(Logger.Level.Error, $"Failed to load ethnicity (FairFace) model: {ex.Message}");
			}
		}

		public void UnloadGenderAgeModel()
		{
			_genderAgeSession?.Dispose();
			_genderAgeSession = null;
			_genderAgeInput = null;
		}

		public void UnloadEthnicityModel()
		{
			_fairFaceSession?.Dispose();
			_fairFaceSession = null;
			_fairFaceInput = null;
		}

		public void UnloadAttributeModels()
		{
			UnloadGenderAgeModel();
			UnloadEthnicityModel();
		}

		public FaceAnalysisFrameResult Analyze(
			Bitmap snapshot,
			FaceTrackAssigner tracker,
			bool estimateAgeGender = false,
			bool estimateRace = false)
		{
			if (_detector == null)
			{
				return Empty(estimateAgeGender, estimateRace);
			}

			List<FaceBox> detections;
			try
			{
				detections = _detector.Detect(snapshot).ToList();
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"Face detection error: {ex.Message}");
				return Empty(estimateAgeGender, estimateRace);
			}

			var tracks = tracker.Update(detections);
			var runAgeGender = estimateAgeGender && _genderAgeSession != null;
			var runRace = estimateRace && _fairFaceSession != null;
			if (runAgeGender || runRace)
			{
				_attributeFrameCounter++;
				foreach (var track in tracks)
				{
					if (_attributeFrameCounter - track.LastAttributeFrame < 2)
					{
						continue;
					}
					track.LastAttributeFrame = _attributeFrameCounter;

					if (runAgeGender)
					{
						try
						{
							RunGenderAge(snapshot, track);
						}
						catch (Exception ex)
						{
							Logger.Log(Logger.Level.Debug,
								$"Gender/age inference failed for face {track.Id}: {ex.Message}");
						}
					}

					if (runRace)
					{
						if (!TryCrop(snapshot, track.Box, marginFraction: 0.20f, out var crop))
						{
							continue;
						}

						using (crop)
						{
							try
							{
								track.EthnicityLabel = RunFairFaceRace(crop);
							}
							catch (Exception ex)
							{
								Logger.Log(Logger.Level.Debug,
									$"Ethnicity inference failed for face {track.Id}: {ex.Message}");
							}
						}
					}
				}
			}

			return new FaceAnalysisFrameResult
			{
				Faces = tracks.ToArray(),
				SummaryLine = BuildSummaryLine(tracks, estimateAgeGender, estimateRace)
			};
		}

		// InsightFace Attribute.get() uses a centered bbox crop (scale = 96 / (max(w,h) * 1.5)).
		private void RunGenderAge(Bitmap snapshot, TrackedFace track)
		{
			if (_genderAgeSession == null || _genderAgeInput == null) return;

			const int targetSize = 96;
			float bw = track.Box.Width;
			float bh = track.Box.Height;
			if (bw < 4 || bh < 4) return;

			float cx = track.Box.X + bw / 2f;
			float cy = track.Box.Y + bh / 2f;
			float scale = targetSize / (Math.Max(bw, bh) * 1.5f);
			float tx = targetSize / 2f - cx * scale;
			float ty = targetSize / 2f - cy * scale;

			using var cropped = new Bitmap(targetSize, targetSize, PixelFormat.Format32bppArgb);
			using (var g = Graphics.FromImage(cropped))
			{
				g.Clear(Color.Black);
				g.CompositingMode = CompositingMode.SourceCopy;
				g.InterpolationMode = InterpolationMode.Bilinear;
				g.PixelOffsetMode = PixelOffsetMode.Half;
				g.DrawImage(
					snapshot,
					tx,
					ty,
					snapshot.Width * scale,
					snapshot.Height * scale);
			}

			var tensor = BuffaloNormalise(cropped, mean: 0.0f, scale: 1.0f);
			var inputs = new List<NamedOnnxValue>
			{
				NamedOnnxValue.CreateFromTensor(_genderAgeInput, tensor)
			};

			using var outputs = _genderAgeSession.Run(inputs);
			var pred = outputs[0].AsTensor<float>();
			if (pred == null || pred.Length < 3) return;

			var values = pred.ToArray();

			if (!_genderAgeLogged)
			{
				_genderAgeLogged = true;
				string stats = DescribeRgbStats(cropped);
				Logger.Log(Logger.Level.Info,
					$"GenderAge raw output: [{values[0]:F4}, {values[1]:F4}, {values[2]:F4}] " +
					$"bbox=({track.Box.X:F0},{track.Box.Y:F0},{bw:F0},{bh:F0}) " +
					$"scale={scale:F4} tx={tx:F2} ty={ty:F2} stats={stats}");
			}

			int genderIdx = values[0] >= values[1] ? 0 : 1;
			track.GenderLabel = GenderLabels[genderIdx];

			int age = (int)Math.Round(values[2] * 100.0f);
			age = Math.Clamp(age, 1, 100);
			track.AgeLabel = age.ToString();
		}

		private static DenseTensor<float> BuffaloNormalise(Bitmap rgbBitmap, float mean, float scale)
		{
			int w = rgbBitmap.Width;
			int h = rgbBitmap.Height;
			var t = new DenseTensor<float>(new[] { 1, 3, h, w });
			var rect = new Rectangle(0, 0, w, h);
			var data = rgbBitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
			try
			{
				unsafe
				{
					byte* basePtr = (byte*)data.Scan0;
					for (int y = 0; y < h; y++)
					{
						for (int x = 0; x < w; x++)
						{
							byte* px = basePtr + y * data.Stride + x * 4;
							float b = px[0];
							float g = px[1];
							float r = px[2];
							t[0, 0, y, x] = (r - mean) / scale;
							t[0, 1, y, x] = (g - mean) / scale;
							t[0, 2, y, x] = (b - mean) / scale;
						}
					}
				}
			}
			finally
			{
				rgbBitmap.UnlockBits(data);
			}

			return t;
		}

		private static string FormatDims(IReadOnlyList<int> dims) =>
			dims.Count == 0 ? "?" : string.Join("x", dims);

		private static string DescribeRgbStats(Bitmap rgbBitmap)
		{
			int w = rgbBitmap.Width;
			int h = rgbBitmap.Height;
			if (w <= 0 || h <= 0)
			{
				return "empty";
			}

			double sumR = 0, sumG = 0, sumB = 0;
			double sumSqR = 0, sumSqG = 0, sumSqB = 0;
			int nonBlack = 0;
			long count = (long)w * h;
			var rect = new Rectangle(0, 0, w, h);
			var data = rgbBitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
			try
			{
				unsafe
				{
					byte* basePtr = (byte*)data.Scan0;
					for (int y = 0; y < h; y++)
					{
						for (int x = 0; x < w; x++)
						{
							byte* px = basePtr + y * data.Stride + x * 4;
							float b = px[0];
							float g = px[1];
							float r = px[2];
							sumR += r; sumG += g; sumB += b;
							sumSqR += r * r; sumSqG += g * g; sumSqB += b * b;
							if (r > 8f || g > 8f || b > 8f) nonBlack++;
						}
					}
				}
			}
			finally
			{
				rgbBitmap.UnlockBits(data);
			}

			double meanR = sumR / count;
			double meanG = sumG / count;
			double meanB = sumB / count;
			double stdR = Math.Sqrt(Math.Max(0.0, (sumSqR / count) - (meanR * meanR)));
			double stdG = Math.Sqrt(Math.Max(0.0, (sumSqG / count) - (meanG * meanG)));
			double stdB = Math.Sqrt(Math.Max(0.0, (sumSqB / count) - (meanB * meanB)));
			double nonBlackPct = nonBlack * 100.0 / count;

			return $"mean=({meanR:F1},{meanG:F1},{meanB:F1}) std=({stdR:F1},{stdG:F1},{stdB:F1}) nonBlack={nonBlackPct:F1}%";
		}

		// FairFace: 224×224 RGB, ImageNet normalisation (mean/std per channel).
		private string RunFairFaceRace(Bitmap crop)
		{
			if (_fairFaceSession == null || _fairFaceInput == null) return "—";

			using var resized = ResizeRgb(crop, 224, 224);
			var tensor = FairFacePreprocess(resized);
			var inputs = new List<NamedOnnxValue>
			{
				NamedOnnxValue.CreateFromTensor(_fairFaceInput, tensor)
			};

			using var outputs = _fairFaceSession.Run(inputs);
			Tensor<float>? raceTensor = null;

			foreach (var o in outputs)
			{
				var t = o.AsTensor<float>();
				if (t == null) continue;
				if (t.Length == FairFaceRaceLabels.Length ||
				    t.Dimensions[^1] == FairFaceRaceLabels.Length)
				{
					raceTensor = t;
					break;
				}
			}

			if (raceTensor == null) return "—";
			int idx = ArgMax(raceTensor.ToArray());
			return idx >= 0 && idx < FairFaceRaceLabels.Length ? FairFaceRaceLabels[idx] : "—";
		}

		private static DenseTensor<float> FairFacePreprocess(Bitmap rgbBitmap)
		{
			ReadOnlySpan<float> mean = stackalloc float[] { 0.485f, 0.456f, 0.406f };
			ReadOnlySpan<float> std = stackalloc float[] { 0.229f, 0.224f, 0.225f };

			var t = new DenseTensor<float>(new[] { 1, 3, 224, 224 });
			var rect = new Rectangle(0, 0, 224, 224);
			var data = rgbBitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
			try
			{
				unsafe
				{
					byte* basePtr = (byte*)data.Scan0;
					for (int y = 0; y < 224; y++)
					{
						for (int x = 0; x < 224; x++)
						{
							byte* px = basePtr + y * data.Stride + x * 4;
							float b = px[0] / 255f;
							float g = px[1] / 255f;
							float r = px[2] / 255f;
							t[0, 0, y, x] = (r - mean[0]) / std[0];
							t[0, 1, y, x] = (g - mean[1]) / std[1];
							t[0, 2, y, x] = (b - mean[2]) / std[2];
						}
					}
				}
			}
			finally
			{
				rgbBitmap.UnlockBits(data);
			}

			return t;
		}

		private static Bitmap ResizeRgb(Bitmap src, int w, int h)
		{
			var dst = new Bitmap(w, h, PixelFormat.Format32bppArgb);
			using var g = Graphics.FromImage(dst);
			g.InterpolationMode = InterpolationMode.HighQualityBicubic;
			g.PixelOffsetMode = PixelOffsetMode.HighQuality;
			g.DrawImage(src, 0, 0, w, h);
			return dst;
		}

		private static bool TryCrop(Bitmap src, FaceBox box, float marginFraction, out Bitmap crop)
		{
			crop = null!;
			float mw = box.Width * marginFraction;
			float mh = box.Height * marginFraction;
			int x = (int)Math.Floor(box.X - mw);
			int y = (int)Math.Floor(box.Y - mh);
			int w = (int)Math.Ceiling(box.Width + mw * 2);
			int h = (int)Math.Ceiling(box.Height + mh * 2);

			var region = new Rectangle(x, y, w, h);
			region.Intersect(new Rectangle(0, 0, src.Width, src.Height));
			if (region.Width < 4 || region.Height < 4) return false;

			crop = src.Clone(region, PixelFormat.Format32bppArgb);
			return true;
		}

		private static int ArgMax(ReadOnlySpan<float> v)
		{
			if (v.Length == 0) return -1;
			int bi = 0;
			for (int i = 1; i < v.Length; i++)
			{
				if (v[i] > v[bi]) bi = i;
			}

			return bi;
		}

		internal static string BuildSummaryLine(
			IReadOnlyList<TrackedFace> tracks,
			bool includeAgeGender = false,
			bool includeRace = false)
		{
			if (tracks.Count == 0)
			{
				return "No faces detected";
			}

			if (!includeAgeGender && !includeRace)
			{
				return tracks.Count == 1 ? "1 face tracked" : $"{tracks.Count} faces tracked";
			}

			var parts = new List<string>(3);
			if (includeAgeGender)
			{
				parts.Add($"Ages: {{ {string.Join(", ", tracks.Select(t => t.AgeLabel))} }}");
				parts.Add($"Genders: {{ {string.Join(", ", tracks.Select(t => t.GenderLabel))} }}");
			}
			if (includeRace)
			{
				parts.Add($"Races: {{ {string.Join(", ", tracks.Select(t => t.EthnicityLabel))} }}");
			}

			return string.Join("; ", parts);
		}

		private static FaceAnalysisFrameResult Empty(bool includeAgeGender, bool includeRace) =>
			new() { Faces = [], SummaryLine = BuildSummaryLine(Array.Empty<TrackedFace>(), includeAgeGender, includeRace) };

		private static bool IsUsable(string? path) =>
			!string.IsNullOrWhiteSpace(path) && FaceOnnxModelManager.IsValidOnnxFile(path);

		public void Dispose()
		{
			_detector?.Dispose();
			_detector = null;
			UnloadAttributeModels();
		}
	}
}
