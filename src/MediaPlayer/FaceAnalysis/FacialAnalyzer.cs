using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Abstraction over frame-level face analysis so playlist-wide face scanning can be unit-tested
	/// independently of ONNX Runtime model files.
	/// </summary>
	public interface IVideoFrameFaceAnalyzer
	{
		bool HasWorkingDetector { get; }
		bool HasRecognitionModel { get; }
		bool HasGenderAgeModel { get; }
		bool HasEthnicityModel { get; }

		IReadOnlyList<FaceObservation> AnalyzeFrameForScan(
			Bitmap frame,
			int frameIndex,
			long timestampMs,
			bool extractEmbedding,
			bool estimateAgeGender,
			bool estimateRace);
	}

	/// <summary>
	/// Orchestrates local face detection, recognition embeddings, tracking, and optional demographic attribute estimation:
	///   • Detection        — <c>det_10g.onnx</c> (<see cref="ScfrdFaceDetector"/>)
	///   • Recognition      — <c>w600k_r50.onnx</c> (ArcFace 512-d embedding; float32 RGB 112×112)
	///   • Age &amp; Gender — <c>genderage.onnx</c> (optional, off by default; float32 RGB 96×96)
	///   • Race / Ethnicity — <c>fairface_ethnicity.onnx</c> (optional, off by default; float32 RGB 224×224)
	/// </summary>
	public sealed class FacialAnalyzer : IVideoFrameFaceAnalyzer, IDisposable
	{
		private IFaceDetector? _detector;
		private InferenceSession? _recognitionSession;
		private string? _recognitionInput;
		private InferenceSession? _genderAgeSession;
		private string? _genderAgeInput;
		private FaceModelLabelSet _genderAgeLabels = FaceModelLabelSet.InsightFaceGenderAge;
		private InferenceSession? _fairFaceSession;
		private string? _fairFaceInput;
		private FaceModelLabelSet _fairFaceLabels = FaceModelLabelSet.FairFace;
		private bool _genderAgeLogged;
		private int _attributeFrameCounter;

		public bool HasWorkingDetector => _detector != null;
		public string DetectorModelName => _detector?.ModelName ?? string.Empty;
		public bool HasRecognitionModel => _recognitionSession != null;
		public bool HasGenderAgeModel => _genderAgeSession != null;
		public bool HasEthnicityModel => _fairFaceSession != null;

		/// <summary>5-point alignment zoom for FairFace 224×224 crops (default tuned on FairFace validation calibration split).</summary>
		public float FairFaceAlignmentZoom { get; set; } = FaceAligner.DefaultFairFaceZoom;

		/// <summary>5-point alignment vertical offset (pixels) for FairFace 224×224 crops.</summary>
		public float FairFaceAlignmentOffsetY { get; set; } = FaceAligner.DefaultFairFaceOffsetY;

		/// <summary>Minimum detection confidence for offline playlist face scanning.</summary>
		public float ScanDetectionScoreThreshold { get; set; } = Constants.FaceScanMinDetectionScore;

		/// <summary>Minimum face box size (px) for offline playlist face scanning.</summary>
		public float ScanMinFaceSizePx { get; set; } = Constants.FaceScanMinFaceSizePx;

		/// <summary>Enables the 2×2 overlapping tiled pass on high-resolution frames for small/distant faces.</summary>
		public bool EnableSmallFaceTiling { get; set; } = true;

		/// <summary>When true, skips expensive attribute models on blurry, tiny, dark, or extreme-pose detections.</summary>
		public bool SkipAttributesOnLowQualityFaces { get; set; }

		public void LoadDetector(string? path, int inputSize = FacePreprocessor.ScfrdDefaultInputSize)
		{
			_detector?.Dispose();
			_detector = null;
			if (!IsUsable(path)) return;
			try
			{
				var fileName = Path.GetFileName(path!);
				bool isYuNet = fileName.Contains("yunet", StringComparison.OrdinalIgnoreCase);
				_detector = isYuNet
					? new YuNetFaceDetector(path!, scoreThreshold: ScanDetectionScoreThreshold, inputSize: inputSize)
					: new ScfrdFaceDetector(path!, inputSize: inputSize);
				Logger.Log(Logger.Level.Info, $"Loaded face detector '{fileName}' ({_detector.GetType().Name}, input={inputSize}x{inputSize})");
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Error, $"Failed to load face detector '{Path.GetFileName(path)}': {ex.Message}");
			}
		}

		public void LoadRecognitionModel(string? path)
		{
			UnloadRecognitionModel();
			if (!IsUsable(path)) return;
			try
			{
				using var so = new SessionOptions();
				so.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
				so.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR;
				_recognitionSession = new InferenceSession(path!, so);
				_recognitionInput = _recognitionSession.InputMetadata.Keys.First();

				var inputMeta = _recognitionSession.InputMetadata[_recognitionInput];
				var output = _recognitionSession.OutputMetadata.FirstOrDefault();
				if (output.Value != null)
				{
					Logger.Log(
						Logger.Level.Info,
						$"Loaded face recognition model '{Path.GetFileName(path)}', " +
						$"input='{_recognitionInput}'[{FormatDims(inputMeta.Dimensions)}], " +
						$"output='{output.Key}'[{FormatDims(output.Value.Dimensions)}]");
				}
			}
			catch (Exception ex)
			{
				UnloadRecognitionModel();
				Logger.Log(Logger.Level.Error, $"Failed to load face recognition model: {ex.Message}");
			}
		}

		public void UnloadRecognitionModel()
		{
			_recognitionSession?.Dispose();
			_recognitionSession = null;
			_recognitionInput = null;
		}

		public void LoadGenderAgeModel(string? path)
		{
			UnloadGenderAgeModel();
			if (!IsUsable(path)) return;
			try
			{
				using var so = new SessionOptions();
				so.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
				so.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR;
				_genderAgeSession = new InferenceSession(path!, so);
				_genderAgeInput = _genderAgeSession.InputMetadata.Keys.First();
				_genderAgeLabels = FaceModelLabelSet.ForModel(Path.GetFileName(path!));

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
				so.LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR;
				_fairFaceSession = new InferenceSession(path!, so);
				_fairFaceInput = _fairFaceSession.InputMetadata.Keys.First();
				_fairFaceLabels = FaceModelLabelSet.ForModel(Path.GetFileName(path!));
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
			var runGenderAgeModel = estimateAgeGender && _genderAgeSession != null;
			var runFairFaceModel = (estimateRace || estimateAgeGender) && _fairFaceSession != null;
			if (runGenderAgeModel || runFairFaceModel)
			{
				_attributeFrameCounter++;
				foreach (var track in tracks)
				{
					if (_attributeFrameCounter - track.LastAttributeFrame < 2)
					{
						continue;
					}
					track.LastAttributeFrame = _attributeFrameCounter;

					(int Age, float ContinuousAge, string Gender, float[] GenderLogits)? gaResult = null;
					if (runGenderAgeModel)
					{
						try
						{
							gaResult = InferGenderAge(snapshot, track.Box);
						}
						catch (Exception ex)
						{
							Logger.Log(Logger.Level.Debug,
								$"Gender/age inference failed for face {track.Id}: {ex.Message}");
						}
					}

					FairFacePrediction? ffResult = null;
					if (runFairFaceModel)
					{
						try
						{
							ffResult = InferFairFace(snapshot, track.Box);
						}
						catch (Exception ex)
						{
							Logger.Log(Logger.Level.Debug,
								$"FairFace inference failed for face {track.Id}: {ex.Message}");
						}
					}

					var singleObs = new FaceObservation
					{
						Confidence = track.Box.Score,
						Box = track.Box,
						GenderAgeGenderLogits = gaResult?.GenderLogits,
						GenderAgePredictedYears = gaResult?.ContinuousAge,
						FairFaceGenderLogits = estimateAgeGender ? ffResult?.GenderLogits : null,
						FairFaceAgeLogits = estimateAgeGender ? ffResult?.AgeLogits : null,
						RaceLogits = estimateRace ? ffResult?.RaceLogits : null
					};

					if (estimateAgeGender)
					{
						var genderCal = FaceAttributeAggregator.AggregateCategorical(
							new[] { singleObs },
							FaceAttributeAggregator.ComputeObservationGenderProbabilities,
							_genderAgeLabels.GenderLabels,
							FaceAttributeAggregator.GenderAbstainThreshold,
							_ => null);
						if (!string.IsNullOrWhiteSpace(genderCal.Label))
						{
							track.GenderLabel = genderCal.Label!;
						}

						var ageCal = FaceAttributeAggregator.AggregateAge(new[] { singleObs });
						if (ageCal.IsUncertain)
						{
							track.AgeLabel = FaceModelLabelSet.UncertainLabel;
						}
						else if (ageCal.IqrLowYears.HasValue && ageCal.IqrHighYears.HasValue && ageCal.IqrLowYears != ageCal.IqrHighYears)
						{
							track.AgeLabel = $"{ageCal.IqrLowYears.Value}-{ageCal.IqrHighYears.Value}";
						}
						else if (ageCal.MedianYears.HasValue)
						{
							track.AgeLabel = ageCal.MedianYears.Value.ToString();
						}
					}

					if (estimateRace && ffResult != null)
					{
						var raceCal = FaceAttributeAggregator.AggregateCategorical(
							new[] { singleObs },
							FaceAttributeAggregator.ComputeObservationRaceProbabilities,
							_fairFaceLabels.RaceLabels,
							FaceAttributeAggregator.RaceAbstainThreshold,
							_ => null);
						if (!string.IsNullOrWhiteSpace(raceCal.Label))
						{
							track.EthnicityLabel = raceCal.Label!;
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

		/// <summary>
		/// Analyzes one sampled video frame for offline playlist subject scanning: detects faces, computes
		/// L2-normalized identity embeddings (via <c>w600k_r50.onnx</c> or appearance fallback), and evaluates
		/// whichever demographic attribute modules are enabled using calibrated probability heads.
		/// </summary>
		public IReadOnlyList<FaceObservation> AnalyzeFrameForScan(
			Bitmap frame,
			int frameIndex,
			long timestampMs,
			bool extractEmbedding,
			bool estimateAgeGender,
			bool estimateRace)
		{
			if (_detector == null)
			{
				return Array.Empty<FaceObservation>();
			}

			IReadOnlyList<FaceBox> detections;
			try
			{
				detections = _detector.Detect(
					frame,
					enableSmallFaceTiling: EnableSmallFaceTiling,
					scoreThresholdOverride: ScanDetectionScoreThreshold);
			}
			catch (Exception ex)
			{
				Logger.Log(Logger.Level.Warning, $"Playlist face scan detection error: {ex.Message}");
				return Array.Empty<FaceObservation>();
			}

			if (detections.Count == 0)
			{
				return Array.Empty<FaceObservation>();
			}

			var runGenderAgeModel = estimateAgeGender && _genderAgeSession != null;
			var runFairFaceModel = (estimateRace || estimateAgeGender) && _fairFaceSession != null;
			var observations = new List<FaceObservation>(detections.Count);

			foreach (var box in detections)
			{
				if (box.Score < ScanDetectionScoreThreshold ||
					box.Width < ScanMinFaceSizePx ||
					box.Height < ScanMinFaceSizePx)
				{
					continue;
				}

				var quality = FaceQualityScorer.Assess(frame, box);
				bool allowAttributes = !SkipAttributesOnLowQualityFaces || quality.IsGoodForAttributes;

				float[] embedding = Array.Empty<float>();
				if (extractEmbedding)
				{
					try
					{
						embedding = ExtractFaceEmbedding(frame, box);
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Debug, $"Face embedding extraction failed: {ex.Message}");
					}
				}

				float? genderAgeContinuousYears = null;
				float[]? genderAgeLogits = null;
				if (runGenderAgeModel && allowAttributes)
				{
					try
					{
						var result = InferGenderAge(frame, box);
						if (result.HasValue)
						{
							genderAgeContinuousYears = result.Value.ContinuousAge;
							genderAgeLogits = result.Value.GenderLogits;
						}
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Debug, $"Playlist scan gender/age inference failed: {ex.Message}");
					}
				}

				float[]? raceLogits = null;
				float[]? fairFaceGenderLogits = null;
				float[]? fairFaceAgeLogits = null;
				if (runFairFaceModel && allowAttributes)
				{
					try
					{
						var ff = InferFairFace(frame, box);
						if (ff != null)
						{
							// Strictly gate race output on explicit opt-in estimateRace.
							if (estimateRace && ff.RaceLogits.Length == _fairFaceLabels.RaceLabels.Count)
							{
								raceLogits = ff.RaceLogits;
							}
							if (estimateAgeGender && ff.GenderLogits.Length == 2)
							{
								fairFaceGenderLogits = ff.GenderLogits;
							}
							if (estimateAgeGender && ff.AgeLogits.Length == _fairFaceLabels.AgeBuckets.Count)
							{
								fairFaceAgeLogits = ff.AgeLogits;
							}
						}
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Debug, $"Playlist scan FairFace inference failed: {ex.Message}");
					}
				}

				var rawObs = new FaceObservation
				{
					FrameIndex = frameIndex,
					TimestampMs = timestampMs,
					Confidence = box.Score,
					Box = box,
					QualityScore = quality.OverallScore,
					IsGoodForAttributes = quality.IsGoodForAttributes,
					Embedding = embedding,
					RaceLogits = raceLogits,
					GenderAgeGenderLogits = genderAgeLogits,
					GenderAgePredictedYears = genderAgeContinuousYears,
					FairFaceGenderLogits = fairFaceGenderLogits,
					FairFaceAgeLogits = fairFaceAgeLogits
				};

				// Compute calibrated single-observation labels & confidences (respecting abstention thresholds).
				int? estimatedAge = null;
				string? ageBucket = null;
				float ageConf = 0f;
				string? gender = null;
				float genderConf = 0f;
				if (estimateAgeGender && allowAttributes)
				{
					var ageCal = FaceAttributeAggregator.AggregateAge(new[] { rawObs });
					estimatedAge = ageCal.MedianYears;
					ageBucket = ageCal.BucketLabel;
					ageConf = ageCal.Confidence;

					var genderCal = FaceAttributeAggregator.AggregateCategorical(
						new[] { rawObs },
						FaceAttributeAggregator.ComputeObservationGenderProbabilities,
						_genderAgeLabels.GenderLabels,
						FaceAttributeAggregator.GenderAbstainThreshold,
						_ => null);
					gender = genderCal.Label;
					genderConf = genderCal.Confidence;
				}

				string? race = null;
				float raceConf = 0f;
				if (estimateRace && allowAttributes && raceLogits != null)
				{
					var raceCal = FaceAttributeAggregator.AggregateCategorical(
						new[] { rawObs },
						FaceAttributeAggregator.ComputeObservationRaceProbabilities,
						_fairFaceLabels.RaceLabels,
						FaceAttributeAggregator.RaceAbstainThreshold,
						_ => null);
					race = raceCal.Label;
					raceConf = raceCal.Confidence;
				}

				observations.Add(new FaceObservation
				{
					FrameIndex = frameIndex,
					TimestampMs = timestampMs,
					Confidence = box.Score,
					Box = box,
					QualityScore = quality.OverallScore,
					IsGoodForAttributes = quality.IsGoodForAttributes,
					Embedding = embedding,
					EstimatedAge = estimatedAge,
					AgeBucket = ageBucket,
					AgeConfidence = ageConf,
					Gender = gender,
					GenderConfidence = genderConf,
					Race = race,
					RaceConfidence = raceConf,
					RaceLogits = raceLogits,
					GenderAgeGenderLogits = genderAgeLogits,
					GenderAgePredictedYears = genderAgeContinuousYears,
					FairFaceGenderLogits = fairFaceGenderLogits,
					FairFaceAgeLogits = fairFaceAgeLogits
				});
			}

			return observations;
		}

		private float[] ExtractFaceEmbedding(Bitmap snapshot, FaceBox box)
		{
			using var aligned = FaceAligner.AlignFace112(snapshot, box);
			if (_recognitionSession == null || _recognitionInput == null)
			{
				return FaceAligner.ComputeAppearanceDescriptor(aligned);
			}

			var tensor = FacePreprocessor.BuildArcFaceTensor(aligned);
			var inputs = new List<NamedOnnxValue>
			{
				NamedOnnxValue.CreateFromTensor(_recognitionInput, tensor)
			};

			using var outputs = _recognitionSession.Run(inputs);
			var pred = outputs[0].AsTensor<float>();
			if (pred == null || pred.Length == 0)
			{
				return FaceAligner.ComputeAppearanceDescriptor(aligned);
			}

			return FaceAligner.NormalizeL2(pred.ToArray());
		}

		private (int Age, float ContinuousAge, string Gender, float[] GenderLogits)? InferGenderAge(Bitmap snapshot, FaceBox box)
		{
			if (_genderAgeSession == null || _genderAgeInput == null) return null;

			using var cropped = FaceAligner.AlignForGenderAge96(snapshot, box);
			if (cropped == null) return null;

			var tensor = FacePreprocessor.BuildGenderAgeTensor(cropped);
			var inputs = new List<NamedOnnxValue>
			{
				NamedOnnxValue.CreateFromTensor(_genderAgeInput, tensor)
			};

			using var outputs = _genderAgeSession.Run(inputs);
			var pred = outputs[0].AsTensor<float>();
			if (pred == null || pred.Length < 3) return null;

			var values = pred.ToArray();

			if (!_genderAgeLogged)
			{
				_genderAgeLogged = true;
				string stats = DescribeRgbStats(cropped);
				Logger.Log(Logger.Level.Info,
					$"GenderAge raw output: [{values[0]:F4}, {values[1]:F4}, {values[2]:F4}] " +
					$"bbox=({box.X:F0},{box.Y:F0},{box.Width:F0},{box.Height:F0}) stats={stats}");
			}

			// genderage.onnx outputs [female_logit, male_logit, age / 100.0].
			var genderLogits = new[] { values[0], values[1] };
			int genderIdx = values[0] >= values[1] ? 0 : 1;
			float continuousAge = Math.Clamp(values[2] * 100.0f, 1.0f, 100.0f);
			int age = (int)Math.Round(continuousAge);
			return (age, continuousAge, _genderAgeLabels.GenderLabels[genderIdx], genderLogits);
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

		/// <summary>
		/// Runs 5-point similarity alignment to 224×224 and evaluates all three FairFace heads
		/// (race [7], gender [2], and age [9]) in a single forward pass.
		/// </summary>
		internal FairFacePrediction? InferFairFace(Bitmap snapshot, FaceBox box)
		{
			if (_fairFaceSession == null || _fairFaceInput == null) return null;

			using var aligned = FaceAligner.AlignForFairFace224(
				snapshot,
				box,
				FairFaceAlignmentZoom,
				FairFaceAlignmentOffsetY);
			var tensor = FacePreprocessor.BuildFairFaceTensor(aligned);
			var inputs = new List<NamedOnnxValue>
			{
				NamedOnnxValue.CreateFromTensor(_fairFaceInput, tensor)
			};

			using var outputs = _fairFaceSession.Run(inputs);
			var namedOutputs = new List<(string Name, float[] Values)>(outputs.Count);
			foreach (var o in outputs)
			{
				var t = o.AsTensor<float>();
				if (t != null)
				{
					namedOutputs.Add((o.Name, t.ToArray()));
				}
			}

			return DecodeFairFaceOutputs(namedOutputs);
		}

		/// <summary>
		/// Decodes the three output heads of <c>fairface_ethnicity.onnx</c> (<c>race_output</c> [7],
		/// <c>gender_output</c> [2] with FairFace index 0=Male, 1=Female swapped to canonical [Female, Male],
		/// and <c>age_output</c> [9]).
		/// </summary>
		internal static FairFacePrediction DecodeFairFaceOutputs(IReadOnlyList<(string Name, float[] Values)> outputs)
		{
			float[] raceLogits = Array.Empty<float>();
			float[] genderLogits = Array.Empty<float>();
			float[] ageLogits = Array.Empty<float>();

			foreach (var (name, values) in outputs)
			{
				if (values.Length == 7 &&
					(raceLogits.Length == 0 || name.Contains("race", StringComparison.OrdinalIgnoreCase)))
				{
					raceLogits = values;
				}
				else if (values.Length == 2 &&
					(genderLogits.Length == 0 || name.Contains("gender", StringComparison.OrdinalIgnoreCase)))
				{
					// yakhyo/fairface-onnx exports gender_output as [Male, Female]; normalize to canonical [Female, Male].
					genderLogits = new[] { values[1], values[0] };
				}
				else if (values.Length == 9 &&
					(ageLogits.Length == 0 || name.Contains("age", StringComparison.OrdinalIgnoreCase)))
				{
					ageLogits = values;
				}
			}

			return new FairFacePrediction
			{
				RaceLogits = raceLogits,
				GenderLogits = genderLogits,
				AgeLogits = ageLogits
			};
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
			UnloadRecognitionModel();
			UnloadAttributeModels();
		}
	}
}
