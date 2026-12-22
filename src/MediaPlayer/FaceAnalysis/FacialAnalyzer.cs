using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using MediaPlayer.Resources;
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
	///   • Detection        — <c>face_detection_yunet_2023mar.onnx</c> (<see cref="YuNetFaceDetector"/>, MIT) or
	///                        <c>det_10g.onnx</c> (<see cref="ScfrdFaceDetector"/>)
	///   • Recognition      — <c>face_recognition_sface_2021dec.onnx</c> (SFace 128-d, Apache-2.0, default) or
	///                        <c>w600k_r50.onnx</c> (ArcFace 512-d)
	///   • Age &amp; Gender — <c>genderage.onnx</c> (optional, off by default; float32 RGB 96×96)
	///   • Race / Ethnicity — <c>fairface_ethnicity.onnx</c> (optional, off by default; float32 RGB 224×224)
	/// </summary>
	public sealed class FacialAnalyzer : IVideoFrameFaceAnalyzer, IDisposable
	{
		private IFaceDetector? _detector;
		private InferenceSession? _recognitionSession;
		private string? _recognitionInput;
		private bool _recognitionDynamicBatch;
		private bool _recognitionIsSFace;
		private string _recognitionModelName = string.Empty;
		private InferenceSession? _genderAgeSession;
		private string? _genderAgeInput;
		private bool _genderAgeDynamicBatch;
		private FaceModelLabelSet _genderAgeLabels = FaceModelLabelSet.InsightFaceGenderAge;
		private InferenceSession? _fairFaceSession;
		private string? _fairFaceInput;
		private bool _fairFaceDynamicBatch;
		private FaceModelLabelSet _fairFaceLabels = FaceModelLabelSet.FairFace;
		private bool _genderAgeLogged;
		private int _attributeFrameCounter;

		public FacialAnalyzer()
		{
		}

		internal FacialAnalyzer(IFaceDetector? detector)
		{
			_detector = detector;
		}

		public bool HasWorkingDetector => _detector != null;
		public string DetectorModelName => _detector?.ModelName ?? string.Empty;
		public bool HasRecognitionModel => _recognitionSession != null;
		public string RecognitionModelName => _recognitionModelName;
		public bool HasGenderAgeModel => _genderAgeSession != null;
		public bool HasEthnicityModel => _fairFaceSession != null;

		/// <summary>5-point alignment zoom for FairFace 224×224 crops.</summary>
		public float FairFaceAlignmentZoom { get; set; } = FaceAligner.DefaultFairFaceZoom;

		/// <summary>5-point alignment horizontal offset (pixels) for FairFace 224×224 crops.</summary>
		public float FairFaceAlignmentOffsetX { get; set; } = FaceAligner.DefaultFairFaceOffsetX;

		/// <summary>5-point alignment vertical offset (pixels) for FairFace 224×224 crops.</summary>
		public float FairFaceAlignmentOffsetY { get; set; } = FaceAligner.DefaultFairFaceOffsetY;

		/// <summary>5-point alignment vertical stretch multiplier for FairFace 224×224 crops.</summary>
		public float FairFaceAlignmentVerticalStretch { get; set; } = FaceAligner.DefaultFairFaceVerticalStretch;

		/// <summary>Canonical 5-point template used for FairFace 224×224 alignment.</summary>
		public FairFaceAlignmentTemplate FairFaceAlignmentTemplate { get; set; } = FaceAligner.DefaultFairFaceTemplate;

		/// <summary>Creates a <see cref="FacialAnalyzer"/> configured identically to the production playlist scanner (EVL-R6).</summary>
		public static FacialAnalyzer CreateForPlaylistScan(
			string? detectorPath,
			string? recognitionPath,
			string? genderAgePath,
			string? ethnicityPath,
			bool skipAttributesOnLowQualityFaces = true)
		{
			var analyzer = new FacialAnalyzer
			{
				SkipAttributesOnLowQualityFaces = skipAttributesOnLowQualityFaces,
				EnableSmallFaceTiling = true,
				ScanDetectionScoreThreshold = Constants.FaceScanMinDetectionScore,
				ScanMinFaceSizePx = Constants.FaceScanMinFaceSizePx
			};
			analyzer.LoadDetector(detectorPath);
			analyzer.LoadRecognitionModel(recognitionPath);
			analyzer.LoadGenderAgeModel(genderAgePath);
			analyzer.LoadEthnicityModel(ethnicityPath);
			return analyzer;
		}

		/// <summary>Creates a <see cref="FacialAnalyzer"/> configured identically to the live playback overlay loop (EVL-R6).</summary>
		public static FacialAnalyzer CreateForLiveAnalysis(
			string? detectorPath,
			string? genderAgePath,
			string? ethnicityPath)
		{
			var analyzer = new FacialAnalyzer
			{
				SkipAttributesOnLowQualityFaces = true,
				EnableSmallFaceTiling = false,
				ScanDetectionScoreThreshold = Constants.FaceLiveMinDetectionScore
			};
			analyzer.LoadDetector(detectorPath);
			analyzer.LoadGenderAgeModel(genderAgePath);
			analyzer.LoadEthnicityModel(ethnicityPath);
			return analyzer;
		}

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
				using var so = CreateOptimizedSessionOptions();
				_recognitionSession = new InferenceSession(path!, so);
				_recognitionInput = _recognitionSession.InputMetadata.Keys.First();

				var fileName = Path.GetFileName(path!);
				_recognitionModelName = fileName;
				_recognitionIsSFace = fileName.Contains("sface", StringComparison.OrdinalIgnoreCase);

				var inputMeta = _recognitionSession.InputMetadata[_recognitionInput];
				_recognitionDynamicBatch = SupportsDynamicBatch(inputMeta);
				var output = _recognitionSession.OutputMetadata.FirstOrDefault();
				if (output.Value != null)
				{
					Logger.Log(
						Logger.Level.Info,
						$"Loaded face recognition model '{fileName}' (sface={_recognitionIsSFace}), " +
						$"input='{_recognitionInput}'[{FormatDims(inputMeta.Dimensions)}] (batch={_recognitionDynamicBatch}), " +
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
			_recognitionDynamicBatch = false;
			_recognitionIsSFace = false;
			_recognitionModelName = string.Empty;
		}

		public void LoadGenderAgeModel(string? path)
		{
			UnloadGenderAgeModel();
			if (!IsUsable(path)) return;
			try
			{
				using var so = CreateOptimizedSessionOptions();
				_genderAgeSession = new InferenceSession(path!, so);
				_genderAgeInput = _genderAgeSession.InputMetadata.Keys.First();
				_genderAgeLabels = FaceModelLabelSet.ForModel(Path.GetFileName(path!));

				var inputMeta = _genderAgeSession.InputMetadata[_genderAgeInput];
				_genderAgeDynamicBatch = SupportsDynamicBatch(inputMeta);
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
				using var so = CreateOptimizedSessionOptions();
				_fairFaceSession = new InferenceSession(path!, so);
				_fairFaceInput = _fairFaceSession.InputMetadata.Keys.First();
				_fairFaceDynamicBatch = SupportsDynamicBatch(_fairFaceSession.InputMetadata[_fairFaceInput]);
				_fairFaceLabels = FaceModelLabelSet.ForModel(Path.GetFileName(path!));
			}
			catch (Exception ex)
			{
				UnloadEthnicityModel();
				Logger.Log(Logger.Level.Error, $"Failed to load ethnicity (FairFace) model: {ex.Message}");
			}
		}

		internal static SessionOptions CreateOptimizedSessionOptions()
		{
			// Cap to physical-core count (ProcessorCount / 2, max 4) and disable spin-waiting so
			// CPU inference does not thrash SMT siblings or starve LibVLC playback / desktop apps.
			int threads = Math.Clamp(Math.Max(1, Environment.ProcessorCount / 2), 1, 4);
			if (int.TryParse(Environment.GetEnvironmentVariable("MEDIAPLAYER_ONNX_THREADS"), out var envThreads) && envThreads > 0)
			{
				threads = Math.Clamp(envThreads, 1, 8);
			}

			var so = new SessionOptions
			{
				GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
				LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
				InterOpNumThreads = 1,
				IntraOpNumThreads = threads
			};
			so.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
			return so;
		}

		private static bool SupportsDynamicBatch(NodeMetadata meta) =>
			meta.Dimensions.Length >= 1 && meta.Dimensions[0] <= 0;

		public void UnloadGenderAgeModel()
		{
			_genderAgeSession?.Dispose();
			_genderAgeSession = null;
			_genderAgeInput = null;
			_genderAgeDynamicBatch = false;
		}

		public void UnloadEthnicityModel()
		{
			_fairFaceSession?.Dispose();
			_fairFaceSession = null;
			_fairFaceInput = null;
			_fairFaceDynamicBatch = false;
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
				// Pass the live single-pass score threshold explicitly rather than relying on detector defaults.
				detections = _detector.Detect(
					snapshot,
					enableSmallFaceTiling: false,
					scoreThresholdOverride: Constants.FaceLiveMinDetectionScore).ToList();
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

					// Apply the same face quality gate used in offline scans before evaluating attribute models.
					var quality = FaceQualityScorer.Assess(snapshot, track.Box);
					bool allowAttributes = !SkipAttributesOnLowQualityFaces || quality.IsGoodForAttributes;

					(int Age, float ContinuousAge, string Gender, float[] GenderLogits)? gaResult = null;
					if (allowAttributes && runGenderAgeModel)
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
					if (allowAttributes && runFairFaceModel)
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
						QualityScore = quality.OverallScore,
						IsGoodForAttributes = quality.IsGoodForAttributes,
						GenderAgeGenderLogits = gaResult?.GenderLogits,
						GenderAgePredictedYears = gaResult?.ContinuousAge,
						FairFaceGenderLogits = estimateAgeGender ? ffResult?.GenderLogits : null,
						FairFaceAgeLogits = estimateAgeGender ? ffResult?.AgeLogits : null,
						RaceLogits = estimateRace ? ffResult?.RaceLogits : null
					};

					// Pool per-track observations over a sliding window to stabilize live labels.
					track.AddAttributeObservation(singleObs);
					var history = track.GetAttributeHistorySnapshot();

					if (estimateAgeGender)
					{
						var genderCal = FaceAttributeAggregator.AggregateCategorical(
							history,
							FaceAttributeAggregator.ComputeObservationGenderProbabilities,
							_genderAgeLabels.GenderLabels,
							FaceAttributeAggregator.GenderAbstainThreshold,
							_ => null);
						if (!string.IsNullOrWhiteSpace(genderCal.Label))
						{
							track.GenderLabel = genderCal.Label!;
						}

						var ageCal = FaceAttributeAggregator.AggregateAge(history);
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

					if (estimateRace)
					{
						var raceCal = FaceAttributeAggregator.AggregateCategorical(
							history,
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
		/// Analyzes one sampled video frame for offline playlist subject scanning: converts the frame once,
		/// detects faces, computes L2-normalized identity embeddings (batched when dynamic batching is supported),
		/// and evaluates whichever demographic attribute modules are enabled using calibrated probability heads.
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

			Bitmap? ownedArgb = null;
			Bitmap argbFrame = frame;
			if (frame.PixelFormat != PixelFormat.Format32bppArgb)
			{
				ownedArgb = FacePreprocessor.ConvertTo32bppArgb(frame);
				argbFrame = ownedArgb;
			}

			try
			{
				IReadOnlyList<FaceBox> detections;
				try
				{
					detections = _detector.Detect(
						argbFrame,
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

				var validBoxes = new List<FaceBox>(detections.Count);
				var qualities = new List<FaceQualityAssessment>(detections.Count);
				var allowAttrList = new List<bool>(detections.Count);

				foreach (var box in detections)
				{
					if (box.Score < ScanDetectionScoreThreshold ||
						box.Width < ScanMinFaceSizePx ||
						box.Height < ScanMinFaceSizePx)
					{
						continue;
					}

					var quality = FaceQualityScorer.Assess(argbFrame, box);
					validBoxes.Add(box);
					qualities.Add(quality);
					allowAttrList.Add(!SkipAttributesOnLowQualityFaces || quality.IsGoodForAttributes);
				}

				if (validBoxes.Count == 0)
				{
					return Array.Empty<FaceObservation>();
				}

				int count = validBoxes.Count;
				IReadOnlyList<float[]> embeddings = extractEmbedding
					? ExtractFaceEmbeddingsBatch(argbFrame, validBoxes)
					: Enumerable.Repeat(Array.Empty<float>(), count).ToArray();

				var runGenderAgeModel = estimateAgeGender && _genderAgeSession != null;
				var runFairFaceModel = (estimateRace || estimateAgeGender) && _fairFaceSession != null;

				var attrIndices = new List<int>(count);
				var attrBoxes = new List<FaceBox>(count);
				if (runGenderAgeModel || runFairFaceModel)
				{
					for (int i = 0; i < count; i++)
					{
						if (allowAttrList[i])
						{
							attrIndices.Add(i);
							attrBoxes.Add(validBoxes[i]);
						}
					}
				}

				var gaResults = new (int Age, float ContinuousAge, string Gender, float[] GenderLogits)?[count];
				if (runGenderAgeModel && attrBoxes.Count > 0)
				{
					var batchGa = InferGenderAgeBatch(argbFrame, attrBoxes);
					for (int k = 0; k < attrIndices.Count; k++)
					{
						gaResults[attrIndices[k]] = batchGa[k];
					}
				}

				var ffResults = new FairFacePrediction?[count];
				if (runFairFaceModel && attrBoxes.Count > 0)
				{
					var batchFf = InferFairFaceBatch(argbFrame, attrBoxes);
					for (int k = 0; k < attrIndices.Count; k++)
					{
						ffResults[attrIndices[k]] = batchFf[k];
					}
				}

				var observations = new List<FaceObservation>(count);
				for (int i = 0; i < count; i++)
				{
					var box = validBoxes[i];
					var quality = qualities[i];
					bool allowAttributes = allowAttrList[i];
					var embedding = embeddings[i];

					float? genderAgeContinuousYears = gaResults[i]?.ContinuousAge;
					float[]? genderAgeLogits = gaResults[i]?.GenderLogits;

					float[]? raceLogits = null;
					float[]? fairFaceGenderLogits = null;
					float[]? fairFaceAgeLogits = null;
					var ff = ffResults[i];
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
			finally
			{
				ownedArgb?.Dispose();
			}
		}

		internal float[] ExtractFaceEmbedding(Bitmap snapshot, FaceBox box)
		{
			using var aligned = FaceAligner.AlignFace112(snapshot, box);
			return RunRecognitionSingle(aligned);
		}

		internal IReadOnlyList<float[]> ExtractFaceEmbeddingsBatch(Bitmap snapshot, IReadOnlyList<FaceBox> boxes)
		{
			int count = boxes.Count;
			if (count == 0) return Array.Empty<float[]>();
			if (count == 1)
			{
				try
				{
					return new[] { ExtractFaceEmbedding(snapshot, boxes[0]) };
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Debug, $"Face embedding extraction failed: {ex.Message}");
					return new[] { Array.Empty<float>() };
				}
			}

			var aligned = new List<Bitmap>(count);
			try
			{
				for (int i = 0; i < count; i++)
				{
					aligned.Add(FaceAligner.AlignFace112(snapshot, boxes[i]));
				}

				if (_recognitionSession == null || _recognitionInput == null)
				{
					return Enumerable.Repeat(Array.Empty<float>(), count).ToArray();
				}

				if (_recognitionDynamicBatch)
				{
					try
					{
						var batchTensor = _recognitionIsSFace
							? FacePreprocessor.BuildSFaceBatchTensor(aligned)
							: FacePreprocessor.BuildArcFaceBatchTensor(aligned);
						var inputs = new List<NamedOnnxValue>
						{
							NamedOnnxValue.CreateFromTensor(_recognitionInput, batchTensor)
						};
						using var outputs = _recognitionSession.Run(inputs);
						var pred = outputs[0].AsTensor<float>();
						if (pred != null && pred.Length >= count && pred.Length % count == 0)
						{
							var flat = pred.ToArray();
							int dim = flat.Length / count;
							var results = new float[count][];
							for (int i = 0; i < count; i++)
							{
								var slice = new float[dim];
								Array.Copy(flat, i * dim, slice, 0, dim);
								results[i] = FaceAligner.NormalizeL2(slice);
							}
							return results;
						}
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Debug, $"Batched recognition inference failed ({ex.Message}); falling back to per-face.");
					}
				}

				var fallback = new float[count][];
				for (int i = 0; i < count; i++)
				{
					try
					{
						fallback[i] = RunRecognitionSingle(aligned[i]);
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Debug, $"Face embedding extraction failed: {ex.Message}");
						fallback[i] = Array.Empty<float>();
					}
				}
				return fallback;
			}
			finally
			{
				foreach (var bmp in aligned)
				{
					bmp.Dispose();
				}
			}
		}

		private float[] RunRecognitionSingle(Bitmap aligned112)
		{
			if (_recognitionSession == null || _recognitionInput == null)
			{
				// Never fall back silently to a color histogram when no verified recognition model is loaded.
				return Array.Empty<float>();
			}

			var tensor = _recognitionIsSFace
				? FacePreprocessor.BuildSFaceTensor(aligned112)
				: FacePreprocessor.BuildArcFaceTensor(aligned112);
			var inputs = new List<NamedOnnxValue>
			{
				NamedOnnxValue.CreateFromTensor(_recognitionInput, tensor)
			};

			using var outputs = _recognitionSession.Run(inputs);
			var pred = outputs[0].AsTensor<float>();
			if (pred == null || pred.Length == 0)
			{
				return Array.Empty<float>();
			}

			return FaceAligner.NormalizeL2(pred.ToArray());
		}

		private IReadOnlyList<(int Age, float ContinuousAge, string Gender, float[] GenderLogits)?> InferGenderAgeBatch(
			Bitmap snapshot,
			IReadOnlyList<FaceBox> boxes)
		{
			int count = boxes.Count;
			var results = new (int Age, float ContinuousAge, string Gender, float[] GenderLogits)?[count];
			if (_genderAgeSession == null || _genderAgeInput == null || count == 0)
			{
				return results;
			}

			if (count == 1 || !_genderAgeDynamicBatch)
			{
				for (int i = 0; i < count; i++)
				{
					try
					{
						results[i] = InferGenderAge(snapshot, boxes[i]);
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Debug, $"Playlist scan gender/age inference failed: {ex.Message}");
					}
				}
				return results;
			}

			var crops = new List<Bitmap>(count);
			var cropIndices = new List<int>(count);
			try
			{
				for (int i = 0; i < count; i++)
				{
					var crop = FaceAligner.AlignForGenderAge96(snapshot, boxes[i]);
					if (crop != null)
					{
						crops.Add(crop);
						cropIndices.Add(i);
					}
				}

				if (crops.Count == 0) return results;

				try
				{
					var tensor = FacePreprocessor.BuildRgbNormalizedBatchTensor(
						crops,
						FacePreprocessor.GenderAgeInputSize,
						FacePreprocessor.GenderAgeInputSize,
						FacePreprocessor.GenderAgeMean,
						FacePreprocessor.GenderAgeStd);
					var inputs = new List<NamedOnnxValue>
					{
						NamedOnnxValue.CreateFromTensor(_genderAgeInput, tensor)
					};
					using var outputs = _genderAgeSession.Run(inputs);
					var pred = outputs[0].AsTensor<float>();
					if (pred != null && pred.Length == crops.Count * 3)
					{
						var flat = pred.ToArray();
						for (int k = 0; k < crops.Count; k++)
						{
							int baseIdx = k * 3;
							var genderLogits = new[] { flat[baseIdx], flat[baseIdx + 1] };
							int genderIdx = flat[baseIdx] >= flat[baseIdx + 1] ? 0 : 1;
							float continuousAge = Math.Clamp(flat[baseIdx + 2] * 100.0f, 1.0f, 100.0f);
							int age = (int)Math.Round(continuousAge);
							results[cropIndices[k]] = (age, continuousAge, _genderAgeLabels.GenderLabels[genderIdx], genderLogits);
						}
						return results;
					}
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Debug, $"Batched gender/age inference failed ({ex.Message}); falling back to per-face.");
				}

				for (int i = 0; i < count; i++)
				{
					try
					{
						results[i] = InferGenderAge(snapshot, boxes[i]);
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Debug, $"Playlist scan gender/age inference failed: {ex.Message}");
					}
				}
				return results;
			}
			finally
			{
				foreach (var bmp in crops)
				{
					bmp.Dispose();
				}
			}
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
				FairFaceAlignmentOffsetY,
				FairFaceAlignmentOffsetX,
				FairFaceAlignmentVerticalStretch,
				FairFaceAlignmentTemplate);
			return InferFairFaceSingle(aligned);
		}

		/// <summary>
		/// Evaluates FairFace across multiple faces in one batched forward pass when dynamic batching
		/// is supported by the model, falling back cleanly to per-face inference otherwise.
		/// </summary>
		internal IReadOnlyList<FairFacePrediction?> InferFairFaceBatch(Bitmap snapshot, IReadOnlyList<FaceBox> boxes)
		{
			int count = boxes.Count;
			var results = new FairFacePrediction?[count];
			if (_fairFaceSession == null || _fairFaceInput == null || count == 0)
			{
				return results;
			}

			if (count == 1)
			{
				try
				{
					results[0] = InferFairFace(snapshot, boxes[0]);
				}
				catch (Exception ex)
				{
					Logger.Log(Logger.Level.Debug, $"Playlist scan FairFace inference failed: {ex.Message}");
				}
				return results;
			}

			var aligned = new List<Bitmap>(count);
			try
			{
				for (int i = 0; i < count; i++)
				{
					aligned.Add(FaceAligner.AlignForFairFace224(
						snapshot,
						boxes[i],
						FairFaceAlignmentZoom,
						FairFaceAlignmentOffsetY,
						FairFaceAlignmentOffsetX,
						FairFaceAlignmentVerticalStretch,
						FairFaceAlignmentTemplate));
				}

				if (_fairFaceDynamicBatch)
				{
					try
					{
						var tensor = FacePreprocessor.BuildFairFaceBatchTensor(aligned);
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

						var decoded = DecodeFairFaceBatchOutputs(namedOutputs, count);
						for (int i = 0; i < count; i++)
						{
							results[i] = decoded[i];
						}
						return results;
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Debug, $"Batched FairFace inference failed ({ex.Message}); falling back to per-face.");
					}
				}

				for (int i = 0; i < count; i++)
				{
					try
					{
						results[i] = InferFairFaceSingle(aligned[i]);
					}
					catch (Exception ex)
					{
						Logger.Log(Logger.Level.Debug, $"Playlist scan FairFace inference failed: {ex.Message}");
					}
				}
				return results;
			}
			finally
			{
				foreach (var bmp in aligned)
				{
					bmp.Dispose();
				}
			}
		}

		private FairFacePrediction? InferFairFaceSingle(Bitmap aligned224)
		{
			if (_fairFaceSession == null || _fairFaceInput == null) return null;

			var tensor = FacePreprocessor.BuildFairFaceTensor(aligned224);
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
		/// Decodes batched output tensors of <c>fairface_ethnicity.onnx</c> (<c>[N, 7]</c>, <c>[N, 2]</c>,
		/// and <c>[N, 9]</c>) into per-face predictions with canonical <c>[Female, Male]</c> gender ordering.
		/// </summary>
		internal static FairFacePrediction[] DecodeFairFaceBatchOutputs(
			IReadOnlyList<(string Name, float[] Values)> outputs,
			int batchSize)
		{
			if (batchSize <= 0) return Array.Empty<FairFacePrediction>();
			if (batchSize == 1) return new[] { DecodeFairFaceOutputs(outputs) };

			float[]? raceFlat = null;
			float[]? genderFlat = null;
			float[]? ageFlat = null;

			foreach (var (name, values) in outputs)
			{
				if (values.Length == batchSize * 7 &&
					(raceFlat == null || name.Contains("race", StringComparison.OrdinalIgnoreCase)))
				{
					raceFlat = values;
				}
				else if (values.Length == batchSize * 2 &&
					(genderFlat == null || name.Contains("gender", StringComparison.OrdinalIgnoreCase)))
				{
					genderFlat = values;
				}
				else if (values.Length == batchSize * 9 &&
					(ageFlat == null || name.Contains("age", StringComparison.OrdinalIgnoreCase)))
				{
					ageFlat = values;
				}
			}

			var predictions = new FairFacePrediction[batchSize];
			for (int n = 0; n < batchSize; n++)
			{
				float[] raceLogits = Array.Empty<float>();
				if (raceFlat != null)
				{
					raceLogits = new float[7];
					Array.Copy(raceFlat, n * 7, raceLogits, 0, 7);
				}

				float[] genderLogits = Array.Empty<float>();
				if (genderFlat != null)
				{
					// yakhyo/fairface-onnx exports gender_output as [Male, Female]; normalize to canonical [Female, Male].
					genderLogits = new[] { genderFlat[n * 2 + 1], genderFlat[n * 2] };
				}

				float[] ageLogits = Array.Empty<float>();
				if (ageFlat != null)
				{
					ageLogits = new float[9];
					Array.Copy(ageFlat, n * 9, ageLogits, 0, 9);
				}

				predictions[n] = new FairFacePrediction
				{
					RaceLogits = raceLogits,
					GenderLogits = genderLogits,
					AgeLogits = ageLogits
				};
			}

			return predictions;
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
				return UiStrings.Get("FaceSummary_NoFaces");
			}

			if (!includeAgeGender && !includeRace)
			{
				return tracks.Count == 1
					? UiStrings.Get("FaceSummary_OneFaceTracked")
					: UiStrings.Format("FaceSummary_ManyFacesTracked", tracks.Count);
			}

			var parts = new List<string>(3);
			if (includeAgeGender)
			{
				parts.Add(UiStrings.Format("FaceSummary_AgesFormat", string.Join(", ", tracks.Select(t => FaceModelLabelSet.LocalizeLabel(t.AgeLabel)))));
				parts.Add(UiStrings.Format("FaceSummary_GendersFormat", string.Join(", ", tracks.Select(t => FaceModelLabelSet.LocalizeLabel(t.GenderLabel)))));
			}
			if (includeRace)
			{
				parts.Add(UiStrings.Format("FaceSummary_RacesFormat", string.Join(", ", tracks.Select(t => FaceModelLabelSet.LocalizeLabel(t.EthnicityLabel)))));
			}

			return string.Join("; ", parts);
		}

		private static FaceAnalysisFrameResult Empty(bool includeAgeGender, bool includeRace) =>
			new() { Faces = [], SummaryLine = BuildSummaryLine(Array.Empty<TrackedFace>(), includeAgeGender, includeRace) };

		private static bool IsUsable(string? path) =>
			!string.IsNullOrWhiteSpace(path) && FaceOnnxModelManager.VerifyModelFileStrict(path);

		public void Dispose()
		{
			_detector?.Dispose();
			_detector = null;
			UnloadRecognitionModel();
			UnloadAttributeModels();
		}
	}
}
