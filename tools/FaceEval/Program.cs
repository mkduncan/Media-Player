using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;

namespace MediaPlayer.FaceEval
{
	internal static class Program
	{
		private static readonly JsonSerializerOptions JsonOptions = new()
		{
			PropertyNameCaseInsensitive = true,
			WriteIndented = true,
			DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
		};

		public static async Task<int> Main(string[] args)
		{
			string datasetDir = Path.Combine("artifacts", "face-eval", "datasets");
			string outDir = Path.Combine("artifacts", "face-eval");
			string runLabel = "baseline";
			string? writeDocPath = null;
			string? writeJsonPath = null;
			string? floorFile = null;
			string? detManifestOverride = null;
			int maxAttrSamples = 0;
			int speedReps = 5;
			bool tuneAlign = false;
			bool fitFairFaceTemplate = false;
			bool compareDetectors = false;
			bool fitCalibration = false;
			bool fitGrouping = false;
			bool groupingReal = false;
			bool qualityAudit = false;
			bool liveConfig = false;
			bool allowDirty = false;
			string? recModelChoice = null;
			string? overrideTemplate = null;
			float? overrideZoom = null;
			bool? overrideSkipLowQuality = null;
			float[] alignZooms = { 1.00f, 1.08f, 1.15f, 1.22f };
			float[] alignOffsetsX = { 0f };
			float[] alignOffsetsY = { -4f, 0f, 4f };
			float[] alignStretchesY = { 1.00f };
			string alignTemplate = "both";

			for (int i = 0; i < args.Length; i++)
			{
				switch (args[i])
				{
					case "--dataset" when i + 1 < args.Length:
						datasetDir = args[++i];
						break;
					case "--out" when i + 1 < args.Length:
						outDir = args[++i];
						break;
					case "--label" when i + 1 < args.Length:
						runLabel = args[++i];
						break;
					case "--write-doc" when i + 1 < args.Length:
						writeDocPath = args[++i];
						break;
					case "--write-json" when i + 1 < args.Length:
						writeJsonPath = args[++i];
						break;
					case "--floor-check" when i + 1 < args.Length:
						floorFile = args[++i];
						break;
					case "--det-manifest" when i + 1 < args.Length:
						detManifestOverride = args[++i];
						break;
					case "--max-attr" when i + 1 < args.Length:
						maxAttrSamples = int.Parse(args[++i], CultureInfo.InvariantCulture);
						break;
					case "--speed-reps" when i + 1 < args.Length:
						speedReps = Math.Max(1, int.Parse(args[++i], CultureInfo.InvariantCulture));
						break;
					case "--tune-align":
						tuneAlign = true;
						break;
					case "--fit-fairface-template":
						fitFairFaceTemplate = true;
						break;
					case "--align-zooms" when i + 1 < args.Length:
						alignZooms = ParseFloatList(args[++i]);
						break;
					case "--align-offset-x" when i + 1 < args.Length:
						alignOffsetsX = ParseFloatList(args[++i]);
						break;
					case "--align-offset-y" when i + 1 < args.Length:
						alignOffsetsY = ParseFloatList(args[++i]);
						break;
					case "--align-stretch-y" when i + 1 < args.Length:
						alignStretchesY = ParseFloatList(args[++i]);
						break;
					case "--align-template" when i + 1 < args.Length:
						alignTemplate = args[++i];
						break;
					case "--compare-detectors":
						compareDetectors = true;
						break;
					case "--fit-calibration":
						fitCalibration = true;
						break;
					case "--fit-grouping":
						fitGrouping = true;
						break;
					case "--grouping-real":
						groupingReal = true;
						break;
					case "--quality-audit":
						qualityAudit = true;
						break;
					case "--live-config":
						liveConfig = true;
						break;
					case "--allow-dirty":
						allowDirty = true;
						break;
					case "--rec-model" when i + 1 < args.Length:
						recModelChoice = args[++i];
						break;
					case "--override-template" when i + 1 < args.Length:
						overrideTemplate = args[++i];
						break;
					case "--override-zoom" when i + 1 < args.Length:
						overrideZoom = float.Parse(args[++i], CultureInfo.InvariantCulture);
						break;
					case "--override-skip-low-quality" when i + 1 < args.Length:
						overrideSkipLowQuality = bool.Parse(args[++i]);
						break;
				}
			}

			Directory.CreateDirectory(outDir);

			var yunetPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.YuNetFileName);
			var scfrdPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloDetFileName);
			var detPath = File.Exists(yunetPath) ? yunetPath : scfrdPath;
			var recPath = ResolveRecognitionModelPath(recModelChoice);
			var gaPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloGenderAgeFileName);
			var ffPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.FairFaceEthnicityFileName);

			foreach (var p in new[] { detPath, recPath, gaPath, ffPath })
			{
				if (!File.Exists(p))
				{
					Console.Error.WriteLine($"Missing required ONNX model: {p}");
					return 2;
				}
				if (!FaceOnnxModelManager.IsVerifiedModel(p, Path.GetFileName(p)))
				{
					Console.Error.WriteLine($"ONNX model failed SHA-256 verification (MOD-R3): {p}");
					return 2;
				}
			}

			if (!Directory.Exists(datasetDir))
			{
				Console.Error.WriteLine($"Dataset directory not found: {datasetDir}. Run: python tools/FaceEval/fetch_eval_data.py");
				return 2;
			}

			var (gitCommitFull, gitCommit, isDirtyTree) = GetGitState();
			if (!ValidateCleanTreeForCommittedRecord(isDirtyTree, allowDirty, writeJsonPath, out var dirtyError))
			{
				Console.Error.WriteLine(dirtyError);
				return 2;
			}

			Console.WriteLine($"[FaceEval] Label={runLabel} Commit={gitCommit}{(isDirtyTree ? "-dirty" : string.Empty)} Dataset={datasetDir} Detector={Path.GetFileName(detPath)} Rec={Path.GetFileName(recPath)} Mode={(liveConfig ? "live" : "scan")}");

			using IFaceDetector detector = Path.GetFileName(detPath).Contains("yunet", StringComparison.OrdinalIgnoreCase)
				? new YuNetFaceDetector(detPath)
				: new ScfrdFaceDetector(detPath);
			using var analyzer = liveConfig
				? FacialAnalyzer.CreateForLiveAnalysis(detPath, gaPath, ffPath)
				: FacialAnalyzer.CreateForPlaylistScan(
					detPath,
					recPath,
					gaPath,
					ffPath,
					skipAttributesOnLowQualityFaces: overrideSkipLowQuality ?? true);

			if (!string.IsNullOrWhiteSpace(overrideTemplate))
			{
				analyzer.FairFaceAlignmentTemplate = overrideTemplate.ToLowerInvariant() switch
				{
					"arcface" or "default" => FairFaceAlignmentTemplate.ArcFaceScaled,
					"fitted025" or "dlib025" => FairFaceAlignmentTemplate.FairFaceFitted025,
					_ => throw new ArgumentException($"Unknown --override-template value '{overrideTemplate}'.")
				};
			}
			if (overrideZoom.HasValue)
			{
				analyzer.FairFaceAlignmentZoom = overrideZoom.Value;
			}

			var modelVersions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
			{
				[Path.GetFileName(detPath)] = ShortSha256(detPath),
				[Path.GetFileName(recPath)] = ShortSha256(recPath),
				[FaceOnnxModelManager.BuffaloGenderAgeFileName] = ShortSha256(gaPath),
				[FaceOnnxModelManager.FairFaceEthnicityFileName] = ShortSha256(ffPath)
			};
			var provenance = BuildProvenance(
				args,
				gitCommitFull,
				gitCommit,
				isDirtyTree,
				datasetDir,
				analyzer,
				detPath,
				recPath,
				liveConfig,
				maxAttrSamples,
				speedReps,
				modelVersions);

			if (qualityAudit)
			{
				RunCalibrationQualityAudit(analyzer, datasetDir, outDir, maxAttrSamples, provenance);
				return 0;
			}

			if (fitFairFaceTemplate)
			{
				FitEmpiricalFairFaceTemplate(detector, datasetDir, outDir, maxAttrSamples > 0 ? maxAttrSamples : 350, provenance);
				return 0;
			}

			if (tuneAlign)
			{
				RunFairFaceAlignmentSweep(
					detector,
					analyzer,
					datasetDir,
					outDir,
					maxAttrSamples > 0 ? maxAttrSamples : 700,
					alignZooms,
					alignOffsetsX,
					alignOffsetsY,
					alignStretchesY,
					alignTemplate,
					provenance);
				return 0;
			}

			if (compareDetectors)
			{
				RunDetectorComparison(scfrdPath, yunetPath, detManifestOverride ?? Path.Combine(datasetDir, "detection", "detection_manifest.json"));
				return 0;
			}

			if (fitCalibration)
			{
				RunCalibrationFit(analyzer, datasetDir, outDir, maxAttrSamples, provenance);
				return 0;
			}

			if (fitGrouping)
			{
				await RunGroupingFitAsync(analyzer, datasetDir, outDir, provenance).ConfigureAwait(false);
				return 0;
			}

			if (groupingReal)
			{
				var (realReport, realFps) = await EvaluateGroupingThroughProductPathAsync(
					analyzer,
					Path.Combine(datasetDir, "grouping"),
					provenance).ConfigureAwait(false);
				var realJson = Path.Combine(outDir, $"{runLabel}-grouping-real.json");
				await File.WriteAllTextAsync(realJson, JsonSerializer.Serialize(realReport, JsonOptions)).ConfigureAwait(false);
				if (!string.IsNullOrWhiteSpace(writeJsonPath))
				{
					Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(writeJsonPath))!);
					await File.WriteAllTextAsync(writeJsonPath, JsonSerializer.Serialize(realReport, JsonOptions)).ConfigureAwait(false);
					Console.WriteLine($"[GroupingReal] Wrote committed JSON record: {writeJsonPath}");
				}
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
					$"[GroupingReal] Pairwise F1={realReport.MeanPairwiseF1:P1} | BCubed F1={realReport.MeanBCubedF1:P1} | Pred/True={realReport.TotalPredictedSubjects}/{realReport.TotalTrueSubjects} | Dropped={realReport.TotalDroppedGtObservations} | Spurious={realReport.TotalSpuriousPredictedSubjects} | Unmatched={realReport.TotalUnmatchedDetections} | Split={realReport.MeanOverSplitRate:P1} | Merge={realReport.MeanOverMergeRate:P1} | {realFps:F2} FPS"));
				Console.WriteLine($"[GroupingReal] Wrote: {realJson}");
				return 0;
			}

			var report = new FullEvalReport
			{
				RunLabel = runLabel,
				GitCommit = gitCommit,
				IsDirtyTree = isDirtyTree,
				Provenance = provenance,
				ModelVersions = new Dictionary<string, string>(modelVersions, StringComparer.OrdinalIgnoreCase),
				DatasetChecksums = ReadDatasetChecksums(datasetDir)
			};

			// 1. Detection evaluation (with warm repetitions separating decode from inference)
			var detManifestPath = detManifestOverride ?? Path.Combine(datasetDir, "detection", "detection_manifest.json");
			Console.WriteLine($"[FaceEval] Running Detection benchmark (IoU >= 0.50, reps={speedReps})...");
			var (detReport, detTiming) = EvaluateDetection(detector, detManifestPath, speedReps, analyzer.EnableSmallFaceTiling, analyzer.ScanDetectionScoreThreshold);
			report.Detection = detReport;

			// 2. Attributes evaluation on FairFace validation (full-frame 1.25 + direct aligned 0.25)
			Console.WriteLine("[FaceEval] Running Attributes benchmark (FairFace validation CC-BY-4.0)...");
			var (attrFull, attrCrop, embFps, attrFps) = EvaluateAttributes(analyzer, datasetDir, maxAttrSamples);
			report.AttributesFullFrame = attrFull;
			report.AttributesAlignedCrop = attrCrop;

			// 3. Grouping & video edge cases (strictly through product PlaylistFaceScanner path)
			Console.WriteLine("[FaceEval] Running Grouping & Video Edge-Case benchmark (PlaylistFaceScanner product path)...");
			var (grpReport, endToEndFps) = await EvaluateGroupingThroughProductPathAsync(
				analyzer,
				Path.Combine(datasetDir, "grouping"),
				provenance).ConfigureAwait(false);
			report.Grouping = grpReport;

			// 4. Speed & memory
			using var proc = Process.GetCurrentProcess();
			proc.Refresh();
			report.Speed = new SpeedEvalReport
			{
				ExecutionProvider = "CPUExecutionProvider",
				HardwareDescription = $"{provenance.CpuModel} ({provenance.LogicalProcessors} logical threads, {RuntimeInformation.ProcessArchitecture}, {RuntimeInformation.OSDescription.Trim()})",
				WarmRepetitions = speedReps,
				DecodeMsMedian = detTiming.DecodeMsMedian,
				DecodeMsMin = detTiming.DecodeMsMin,
				DecodeMsMax = detTiming.DecodeMsMax,
				DetectionFps = detTiming.FpsMedian,
				DetectionFpsMin = detTiming.FpsMin,
				DetectionFpsMax = detTiming.FpsMax,
				EmbeddingFps = embFps,
				AttributeFps = attrFps,
				EndToEndFrameFps = endToEndFps,
				PeakWorkingSetMb = proc.PeakWorkingSet64 / (1024.0 * 1024.0),
				PeakManagedHeapMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0)
			};

			var jsonPath = Path.Combine(outDir, $"{runLabel}.json");
			var mdPath = Path.Combine(outDir, $"{runLabel}.md");
			var json = JsonSerializer.Serialize(report, JsonOptions);
			await File.WriteAllTextAsync(jsonPath, json).ConfigureAwait(false);
			var markdown = RenderMarkdownReport(report);
			await File.WriteAllTextAsync(mdPath, markdown).ConfigureAwait(false);

			if (!string.IsNullOrWhiteSpace(writeJsonPath))
			{
				Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(writeJsonPath))!);
				await File.WriteAllTextAsync(writeJsonPath, json).ConfigureAwait(false);
				Console.WriteLine($"[FaceEval] Wrote committed JSON record: {writeJsonPath}");
			}

			if (!string.IsNullOrWhiteSpace(writeDocPath))
			{
				Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(writeDocPath))!);
				await File.WriteAllTextAsync(writeDocPath, markdown).ConfigureAwait(false);
				Console.WriteLine($"[FaceEval] Wrote doc report: {writeDocPath}");
			}

			Console.WriteLine($"[FaceEval] Wrote JSON: {jsonPath}");
			Console.WriteLine($"[FaceEval] Wrote Markdown: {mdPath}");
			PrintConsoleSummary(report);

			if (!string.IsNullOrWhiteSpace(floorFile))
			{
				var floorResult = AccuracyFloorChecker.EvaluateFile(report, floorFile);
				if (!floorResult.Passed)
				{
					Console.Error.WriteLine("[FaceEval] ACCURACY FLOOR CHECK FAILED:");
					foreach (var f in floorResult.Failures) Console.Error.WriteLine("  - " + f);
					return 1;
				}
				Console.WriteLine($"[FaceEval] Accuracy floor check PASSED ({floorResult.CheckedCount} thresholds).");
			}

			return 0;
		}

		private static string ResolveRecognitionModelPath(string? recModelChoice)
		{
			if (string.Equals(recModelChoice, "arcface", StringComparison.OrdinalIgnoreCase))
			{
				return FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloRecognitionFileName);
			}

			if (string.Equals(recModelChoice, "sface", StringComparison.OrdinalIgnoreCase))
			{
				return FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.SFaceRecognitionFileName);
			}

			return FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.GetPreferredCachedRecognitionFileName());
		}

		private static float[] ParseFloatList(string csv) =>
			csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.Select(s => float.Parse(s, CultureInfo.InvariantCulture))
				.ToArray();

		private static Dictionary<string, string> ReadDatasetChecksums(string datasetDir)
		{
			var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
			var summaryPath = Path.Combine(datasetDir, "dataset_summary.json");
			if (!File.Exists(summaryPath)) return map;
			try
			{
				using var doc = JsonDocument.Parse(File.ReadAllText(summaryPath));
				if (doc.RootElement.TryGetProperty("manifests_sha256", out var manifests) && manifests.ValueKind == JsonValueKind.Object)
				{
					foreach (var prop in manifests.EnumerateObject())
					{
						if (prop.Value.ValueKind == JsonValueKind.String)
						{
							map[prop.Name] = prop.Value.GetString() ?? string.Empty;
						}
					}
				}
			}
			catch
			{
			}
			return map;
		}

		internal static bool ValidateCleanTreeForCommittedRecord(
			bool isDirtyTree,
			bool allowDirty,
			string? writeJsonPath,
			out string error)
		{
			if (!string.IsNullOrWhiteSpace(writeJsonPath) && isDirtyTree && !allowDirty)
			{
				error = $"ERROR: Refusing --write-json '{writeJsonPath}' on a dirty working tree (N-8). Commit all changes first so the recorded GitCommit matches the evaluated code, or pass --allow-dirty only for non-committed diagnostics.";
				return false;
			}

			error = string.Empty;
			return true;
		}

		private static EvalProvenance BuildProvenance(
			string[] args,
			string gitCommitFull,
			string gitCommitShort,
			bool isDirtyTree,
			string datasetDir,
			FacialAnalyzer analyzer,
			string detPath,
			string recPath,
			bool liveConfig,
			int maxAttrSamples,
			int speedReps,
			Dictionary<string, string> modelVersions)
		{
			return new EvalProvenance
			{
				GitCommitFull = gitCommitFull,
				GitCommitShort = gitCommitShort,
				IsDirtyTree = isDirtyTree,
				TimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
				CommandLine = string.Join(" ", args),
				CpuModel = GetCpuModelName(),
				LogicalProcessors = Environment.ProcessorCount,
				OperatingSystem = RuntimeInformation.OSDescription.Trim(),
				OnnxRuntimeVersion = typeof(Microsoft.ML.OnnxRuntime.InferenceSession).Assembly.GetName().Version?.ToString() ?? "unknown",
				SqliteVersion = typeof(Microsoft.Data.Sqlite.SqliteConnection).Assembly.GetName().Version?.ToString() ?? "unknown",
				DatasetRevision = ReadDatasetSummaryString(datasetDir, "revision"),
				SourceChecksumManifestSha256 = ReadDatasetSummaryString(datasetDir, "source_manifest_sha256"),
				ModelVersions = new Dictionary<string, string>(modelVersions, StringComparer.OrdinalIgnoreCase),
				Configuration = new EvalRunConfiguration
				{
					Mode = liveConfig ? "live" : "scan",
					DetectorModel = Path.GetFileName(detPath),
					RecognitionModel = Path.GetFileName(recPath),
					FairFaceTemplate = analyzer.FairFaceAlignmentTemplate.ToString(),
					FairFaceZoom = analyzer.FairFaceAlignmentZoom,
					FairFaceOffsetX = analyzer.FairFaceAlignmentOffsetX,
					FairFaceOffsetY = analyzer.FairFaceAlignmentOffsetY,
					FairFaceVerticalStretch = analyzer.FairFaceAlignmentVerticalStretch,
					SkipAttributesOnLowQualityFaces = analyzer.SkipAttributesOnLowQualityFaces,
					EnableSmallFaceTiling = analyzer.EnableSmallFaceTiling,
					DetectionScoreThreshold = analyzer.ScanDetectionScoreThreshold,
					MinFaceSizePx = analyzer.ScanMinFaceSizePx,
					MaxAttrSamples = maxAttrSamples,
					SpeedReps = speedReps,
					QualityMinOverall = FaceQualityScorer.DefaultAttributeMinQuality,
					QualityMinSharpness = FaceQualityScorer.MinSharpnessForAttributes,
					QualityMinLighting = FaceQualityScorer.MinLightingForAttributes,
					QualityMinPose = FaceQualityScorer.MinPoseForAttributes,
					QualityMinOcclusion = FaceQualityScorer.MinOcclusionForAttributes,
					QualityMinSize = FaceQualityScorer.MinSizeForAttributes
				}
			};
		}

		private static string GetCpuModelName()
		{
			if (OperatingSystem.IsWindows())
			{
				try
				{
					var val = Microsoft.Win32.Registry.GetValue(
						@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0",
						"ProcessorNameString",
						null) as string;
					if (!string.IsNullOrWhiteSpace(val))
					{
						return val.Trim();
					}
				}
				catch
				{
				}
			}

			return $"{RuntimeInformation.ProcessArchitecture} CPU";
		}

		private static string ReadDatasetSummaryString(string datasetDir, string propertyName)
		{
			var summaryPath = Path.Combine(datasetDir, "dataset_summary.json");
			if (!File.Exists(summaryPath)) return string.Empty;
			try
			{
				using var doc = JsonDocument.Parse(File.ReadAllText(summaryPath));
				if (doc.RootElement.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
				{
					return prop.GetString() ?? string.Empty;
				}
			}
			catch
			{
			}
			return string.Empty;
		}

		private static void RunCalibrationQualityAudit(
			FacialAnalyzer analyzer,
			string datasetDir,
			string outDir,
			int maxSamples,
			EvalProvenance provenance)
		{
			var manifestPath = Path.Combine(datasetDir, "attributes_manifest.json");
			var manifest = JsonSerializer.Deserialize<AttributesManifest>(File.ReadAllText(manifestPath), JsonOptions)
				?? throw new InvalidDataException("Invalid attributes manifest.");
			var cal = maxSamples > 0 ? manifest.Calibration125.Take(maxSamples).ToList() : manifest.Calibration125;
			var dir125 = Path.Combine(datasetDir, "fairface_val_125");

			// Evaluate EVERY detected calibration face (no skip) so we can measure exact error rate vs quality subscore strictly on calibration_125.
			bool prevSkip = analyzer.SkipAttributesOnLowQualityFaces;
			analyzer.SkipAttributesOnLowQualityFaces = false;
			analyzer.EnableSmallFaceTiling = false;
			try
			{
				var rows = new List<(FaceQualityAssessment Q, bool RaceOk, bool GenderOk, bool AgeOk, bool AgeAdjOk)>(cal.Count);
				for (int i = 0; i < cal.Count; i++)
				{
					var rec = cal[i];
					using var bmp = LoadBitmap(Path.Combine(dir125, rec.File));
					var obs = analyzer.AnalyzeFrameForScan(bmp, i, i * 1000L, extractEmbedding: false, estimateAgeGender: true, estimateRace: true);
					if (obs.Count == 0) continue;
					var best = PickCenterFace(obs, bmp.Width, bmp.Height);
					var q = FaceQualityScorer.Assess(bmp, best.Box);

					var gtRace = EvalMetricsCalculator.NormalizeRace(rec.Race);
					var gtGender = EvalMetricsCalculator.NormalizeGender(rec.Gender);
					var gtAge = EvalMetricsCalculator.NormalizeAgeBucket(rec.Age);
					var rSample = BuildRaceEvalSample(best, gtRace);
					var gSample = BuildGenderEvalSample(best, gtGender, gtRace);
					var aSample = BuildAgeEvalSample(best, gtAge);

					bool rOk = string.Equals(rSample.Predicted, gtRace, StringComparison.OrdinalIgnoreCase);
					bool gOk = string.Equals(gSample.Predicted, gtGender, StringComparison.OrdinalIgnoreCase);
					bool aOk = string.Equals(aSample.Predicted, gtAge, StringComparison.OrdinalIgnoreCase);
					int gtIdx = Array.IndexOf(EvalMetricsCalculator.CanonicalAges, gtAge);
					int pIdx = Array.IndexOf(EvalMetricsCalculator.CanonicalAges, aSample.Predicted);
					bool aAdj = gtIdx >= 0 && pIdx >= 0 && Math.Abs(gtIdx - pIdx) <= 1;
					rows.Add((q, rOk, gOk, aOk, aAdj));
				}

				static object Summarize(string name, IReadOnlyList<(FaceQualityAssessment Q, bool RaceOk, bool GenderOk, bool AgeOk, bool AgeAdjOk)> sub)
				{
					int n = sub.Count;
					return new
					{
						group = name,
						count = n,
						gender_acc = n == 0 ? 0 : sub.Count(x => x.GenderOk) / (double)n,
						race_acc = n == 0 ? 0 : sub.Count(x => x.RaceOk) / (double)n,
						age_acc = n == 0 ? 0 : sub.Count(x => x.AgeOk) / (double)n,
						age_adj_acc = n == 0 ? 0 : sub.Count(x => x.AgeAdjOk) / (double)n
					};
				}

				var summary = new
				{
					provenance,
					detected = rows.Count,
					all = Summarize("all_detected", rows),
					currently_accepted = Summarize("currently_accepted", rows.Where(x => x.Q.IsGoodForAttributes).ToList()),
					currently_rejected = Summarize("currently_rejected", rows.Where(x => !x.Q.IsGoodForAttributes).ToList()),
					fail_overall = Summarize("fail_overall", rows.Where(x => x.Q.OverallScore < FaceQualityScorer.DefaultAttributeMinQuality).ToList()),
					fail_sharpness = Summarize("fail_sharpness", rows.Where(x => x.Q.SharpnessScore < FaceQualityScorer.MinSharpnessForAttributes).ToList()),
					fail_size = Summarize("fail_size", rows.Where(x => x.Q.SizeScore < FaceQualityScorer.MinSizeForAttributes).ToList()),
					fail_pose = Summarize("fail_pose", rows.Where(x => x.Q.PoseScore < FaceQualityScorer.MinPoseForAttributes).ToList()),
					fail_lighting = Summarize("fail_lighting", rows.Where(x => x.Q.LightingScore < FaceQualityScorer.MinLightingForAttributes).ToList()),
					fail_occlusion = Summarize("fail_occlusion", rows.Where(x => x.Q.OcclusionScore < FaceQualityScorer.MinOcclusionForAttributes).ToList()),
					sharpness_buckets = new[]
					{
						Summarize("sharp<0.05", rows.Where(x => x.Q.SharpnessScore < 0.05f).ToList()),
						Summarize("sharp[0.05,0.10)", rows.Where(x => x.Q.SharpnessScore >= 0.05f && x.Q.SharpnessScore < 0.10f).ToList()),
						Summarize("sharp[0.10,0.20)", rows.Where(x => x.Q.SharpnessScore >= 0.10f && x.Q.SharpnessScore < 0.20f).ToList()),
						Summarize("sharp>=0.20", rows.Where(x => x.Q.SharpnessScore >= 0.20f).ToList())
					},
					lighting_buckets = new[]
					{
						Summarize("light<0.15", rows.Where(x => x.Q.LightingScore < 0.15f).ToList()),
						Summarize("light[0.15,0.25)", rows.Where(x => x.Q.LightingScore >= 0.15f && x.Q.LightingScore < 0.25f).ToList()),
						Summarize("light[0.25,0.35)", rows.Where(x => x.Q.LightingScore >= 0.25f && x.Q.LightingScore < 0.35f).ToList()),
						Summarize("light>=0.35", rows.Where(x => x.Q.LightingScore >= 0.35f).ToList())
					},
					overall_buckets = new[]
					{
						Summarize("overall<0.20", rows.Where(x => x.Q.OverallScore < 0.20f).ToList()),
						Summarize("overall[0.20,0.30)", rows.Where(x => x.Q.OverallScore >= 0.20f && x.Q.OverallScore < 0.30f).ToList()),
						Summarize("overall[0.30,0.42)", rows.Where(x => x.Q.OverallScore >= 0.30f && x.Q.OverallScore < 0.42f).ToList()),
						Summarize("overall>=0.42", rows.Where(x => x.Q.OverallScore >= 0.42f).ToList())
					}
				};
				var outPath = Path.Combine(outDir, "quality_audit_cal.json");
				File.WriteAllText(outPath, JsonSerializer.Serialize(summary, JsonOptions));
				Console.WriteLine($"[QualityAudit] Wrote {outPath}");
				Console.WriteLine(JsonSerializer.Serialize(summary, JsonOptions));
			}
			finally
			{
				analyzer.SkipAttributesOnLowQualityFaces = prevSkip;
			}
		}

		private static void FitEmpiricalFairFaceTemplate(IFaceDetector detector, string datasetDir, string outDir, int sampleCount, EvalProvenance provenance)
		{
			var manifestPath = Path.Combine(datasetDir, "attributes_manifest.json");
			var manifest = JsonSerializer.Deserialize<AttributesManifest>(File.ReadAllText(manifestPath), JsonOptions)
				?? throw new InvalidDataException("Invalid attributes manifest.");
			var dir025 = Path.Combine(datasetDir, "fairface_val_025");
			var records = manifest.Calibration025.Take(sampleCount).ToList();
			if (records.Count == 0)
			{
				throw new InvalidDataException("attributes_manifest.json is missing calibration_025 rows; re-run fetch_eval_data.py so template fitting never touches held-out test_025.");
			}
			var xs = Enumerable.Range(0, 5).Select(_ => new List<double>()).ToArray();
			var ys = Enumerable.Range(0, 5).Select(_ => new List<double>()).ToArray();

			foreach (var rec in records)
			{
				var path = Path.Combine(dir025, rec.File);
				if (!File.Exists(path)) continue;
				using var bmp = LoadBitmap(path);
				var boxes = detector.Detect(bmp, enableSmallFaceTiling: false);
				if (boxes.Count == 0) continue;
				var best = boxes.OrderByDescending(b => b.Score).First();
				if (best.Keypoints.Length != 5) continue;
				double sx = 224.0 / bmp.Width;
				double sy = 224.0 / bmp.Height;
				for (int k = 0; k < 5; k++)
				{
					xs[k].Add(best.Keypoints[k].X * sx);
					ys[k].Add(best.Keypoints[k].Y * sy);
				}
			}

			var medians = Enumerable.Range(0, 5).Select(k => new
			{
				landmark = k,
				x = EvalMetricsCalculator.Median(xs[k]),
				y = EvalMetricsCalculator.Median(ys[k]),
				count = xs[k].Count
			}).ToList();
			var payload = new
			{
				provenance,
				dataset = manifest.Dataset,
				split = $"calibration_025[0..{records.Count - 1}]",
				samples = xs[0].Count,
				landmarks = medians
			};
			var outPath = Path.Combine(outDir, "fairface_template_fit.json");
			File.WriteAllText(outPath, JsonSerializer.Serialize(payload, JsonOptions));
			Console.WriteLine($"[FitTemplate] Fitted 5-point median coordinates on {xs[0].Count} FairFace 0.25 chips -> {outPath}");
			foreach (var m in medians)
			{
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  pt[{m.landmark}] = ({m.x:F2}, {m.y:F2})"));
			}
		}

		private static void RunFairFaceAlignmentSweep(
			IFaceDetector detector,
			FacialAnalyzer analyzer,
			string datasetDir,
			string outDir,
			int sampleCount,
			float[] zooms,
			float[] offsetsX,
			float[] offsetsY,
			float[] stretchesY,
			string templateArg,
			EvalProvenance provenance)
		{
			var manifestPath = Path.Combine(datasetDir, "attributes_manifest.json");
			var manifest = JsonSerializer.Deserialize<AttributesManifest>(File.ReadAllText(manifestPath), JsonOptions)
				?? throw new InvalidDataException("Invalid attributes manifest.");
			var cal = manifest.Calibration125.Take(sampleCount).ToList();
			var dir125 = Path.Combine(datasetDir, "fairface_val_125");

			Console.WriteLine($"[TuneAlign] Detecting {cal.Count} calibration_125 images once...");
			var detectedItems = new List<(AttributeRecord Rec, string Path, FaceBox Box)>(cal.Count);
			foreach (var rec in cal)
			{
				var path = Path.Combine(dir125, rec.File);
				using var bmp = LoadBitmap(path);
				var boxes = detector.Detect(bmp);
				if (boxes.Count == 0) continue;
				float cx = bmp.Width * 0.5f;
				float cy = bmp.Height * 0.5f;
				var best = boxes.OrderBy(b =>
				{
					float dx = (b.X + b.Width * 0.5f) - cx;
					float dy = (b.Y + b.Height * 0.5f) - cy;
					return dx * dx + dy * dy;
				}).First();
				detectedItems.Add((rec, path, best));
			}

			var templates = templateArg.ToLowerInvariant() switch
			{
				"default" or "arcface" => new[] { FairFaceAlignmentTemplate.ArcFaceScaled },
				"fitted025" or "dlib025" => new[] { FairFaceAlignmentTemplate.FairFaceFitted025 },
				_ => new[] { FairFaceAlignmentTemplate.ArcFaceScaled, FairFaceAlignmentTemplate.FairFaceFitted025 }
			};

			Console.WriteLine($"[TuneAlign] Detected {detectedItems.Count}/{cal.Count} faces. Sweeping {templates.Length * zooms.Length * offsetsX.Length * offsetsY.Length * stretchesY.Length} configs...");
			var sweepRows = new List<object>();

			foreach (var template in templates)
			foreach (var zoom in zooms)
			foreach (var offsetX in offsetsX)
			foreach (var offsetY in offsetsY)
			foreach (var stretchY in stretchesY)
			{
				analyzer.FairFaceAlignmentTemplate = template;
				analyzer.FairFaceAlignmentZoom = zoom;
				analyzer.FairFaceAlignmentOffsetX = offsetX;
				analyzer.FairFaceAlignmentOffsetY = offsetY;
				analyzer.FairFaceAlignmentVerticalStretch = stretchY;
				int raceOk = 0, genderOk = 0, ageOk = 0, ageAdj = 0;

				foreach (var (rec, path, box) in detectedItems)
				{
					using var bmp = LoadBitmap(path);
					var ff = analyzer.InferFairFace(bmp, box);
					if (ff == null || ff.RaceLogits.Length != 7) continue;

					int rIdx = ArgMax(ff.RaceLogits);
					int gIdx = ArgMax(ff.GenderLogits);
					int aIdx = ArgMax(ff.AgeLogits);

					var gtRace = EvalMetricsCalculator.NormalizeRace(rec.Race);
					var gtGender = EvalMetricsCalculator.NormalizeGender(rec.Gender);
					var gtAge = EvalMetricsCalculator.NormalizeAgeBucket(rec.Age);

					if (EvalMetricsCalculator.CanonicalRaces[rIdx] == gtRace) raceOk++;
					if (EvalMetricsCalculator.CanonicalGenders[gIdx] == gtGender) genderOk++;
					if (EvalMetricsCalculator.CanonicalAges[aIdx] == gtAge) ageOk++;
					int gtAgeIdx = Array.IndexOf(EvalMetricsCalculator.CanonicalAges, gtAge);
					if (gtAgeIdx >= 0 && Math.Abs(aIdx - gtAgeIdx) <= 1) ageAdj++;
				}

				double n = Math.Max(1, detectedItems.Count);
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
					$"  tpl={template,-14} z={zoom:F2} ox={offsetX,+5:F1} oy={offsetY,+5:F1} sy={stretchY:F2} -> Race={raceOk / n:P1} | FF-Gender={genderOk / n:P1} | FF-Age={ageOk / n:P1} (±1={ageAdj / n:P1})"));
				sweepRows.Add(new
				{
					template = template.ToString(),
					zoom,
					offset_x = offsetX,
					offset_y = offsetY,
					vertical_stretch = stretchY,
					samples = detectedItems.Count,
					race_acc = raceOk / n,
					gender_acc = genderOk / n,
					age_acc = ageOk / n,
					age_adj_acc = ageAdj / n
				});
			}

			var sweepPayload = new
			{
				provenance,
				dataset = manifest.Dataset,
				split = $"calibration_125[0..{cal.Count - 1}]",
				detected = detectedItems.Count,
				rows = sweepRows
			};
			File.WriteAllText(Path.Combine(outDir, "align_sweep.json"), JsonSerializer.Serialize(sweepPayload, JsonOptions));
		}

		internal static int ArgMax(float[] values)
		{
			int best = 0;
			for (int i = 1; i < values.Length; i++)
			{
				if (values[i] > values[best]) best = i;
			}
			return best;
		}

		private static void RunCalibrationFit(FacialAnalyzer analyzer, string datasetDir, string outDir, int maxSamples, EvalProvenance provenance)
		{
			var manifestPath = Path.Combine(datasetDir, "attributes_manifest.json");
			var manifest = JsonSerializer.Deserialize<AttributesManifest>(File.ReadAllText(manifestPath), JsonOptions)
				?? throw new InvalidDataException("Invalid attributes manifest.");
			var cal = maxSamples > 0 ? manifest.Calibration125.Take(maxSamples).ToList() : manifest.Calibration125;
			var dir125 = Path.Combine(datasetDir, "fairface_val_125");

			Console.WriteLine($"[CalFit] Extracting raw logits on calibration_125 (n={cal.Count})...");
			analyzer.EnableSmallFaceTiling = false;

			var raceLogitsList = new List<(float[] Logits, int GtIdx)>(cal.Count);
			var ffGenderList = new List<(float[] Logits, int GtIdx)>(cal.Count);
			var gaGenderList = new List<(float[] Logits, int GtIdx)>(cal.Count);
			var pairedGenderList = new List<(float[] FfLogits, float[] GaLogits, int GtIdx)>(cal.Count);
			var ffAgeList = new List<(float[] Logits, int GtIdx)>(cal.Count);
			var pairedAgeList = new List<(float[] FfLogits, float GaYears, int GtIdx)>(cal.Count);

			int detectedCount = 0;
			int failOverall = 0, failSharp = 0, failSize = 0, failPose = 0, failLight = 0, failOccl = 0;
			var lapVars = new List<double>(cal.Count);
			for (int i = 0; i < cal.Count; i++)
			{
				var rec = cal[i];
				using var bmp = LoadBitmap(Path.Combine(dir125, rec.File));
				var obs = analyzer.AnalyzeFrameForScan(bmp, i, i * 1000L, extractEmbedding: false, estimateAgeGender: true, estimateRace: true);
				if (obs.Count == 0) continue;
				detectedCount++;
				var best = PickCenterFace(obs, bmp.Width, bmp.Height);
				var q = FaceQualityScorer.Assess(bmp, best.Box);
				lapVars.Add(q.LaplacianVariance);
				if (!q.IsGoodForAttributes)
				{
					if (q.OverallScore < FaceQualityScorer.DefaultAttributeMinQuality) failOverall++;
					if (q.SharpnessScore < FaceQualityScorer.MinSharpnessForAttributes) failSharp++;
					if (q.SizeScore < FaceQualityScorer.MinSizeForAttributes) failSize++;
					if (q.PoseScore < FaceQualityScorer.MinPoseForAttributes) failPose++;
					if (q.LightingScore < FaceQualityScorer.MinLightingForAttributes) failLight++;
					if (q.OcclusionScore < FaceQualityScorer.MinOcclusionForAttributes) failOccl++;
				}

				int gtRace = Array.IndexOf(EvalMetricsCalculator.CanonicalRaces, EvalMetricsCalculator.NormalizeRace(rec.Race));
				int gtGender = Array.IndexOf(EvalMetricsCalculator.CanonicalGenders, EvalMetricsCalculator.NormalizeGender(rec.Gender));
				int gtAge = Array.IndexOf(EvalMetricsCalculator.CanonicalAges, EvalMetricsCalculator.NormalizeAgeBucket(rec.Age));

				if (gtRace >= 0 && best.RaceLogits is { Length: 7 }) raceLogitsList.Add((best.RaceLogits, gtRace));
				if (gtGender >= 0 && best.FairFaceGenderLogits is { Length: 2 }) ffGenderList.Add((best.FairFaceGenderLogits, gtGender));
				if (gtGender >= 0 && best.GenderAgeGenderLogits is { Length: 2 }) gaGenderList.Add((best.GenderAgeGenderLogits, gtGender));
				if (gtGender >= 0 && best.FairFaceGenderLogits is { Length: 2 } && best.GenderAgeGenderLogits is { Length: 2 })
				{
					pairedGenderList.Add((best.FairFaceGenderLogits, best.GenderAgeGenderLogits, gtGender));
				}
				if (gtAge >= 0 && best.FairFaceAgeLogits is { Length: 9 })
				{
					ffAgeList.Add((best.FairFaceAgeLogits, gtAge));
					if (best.GenderAgePredictedYears.HasValue)
					{
						pairedAgeList.Add((best.FairFaceAgeLogits, best.GenderAgePredictedYears.Value, gtAge));
					}
				}
			}

			Console.WriteLine($"[CalFit] Extracted {raceLogitsList.Count}/{cal.Count} calibration faces (detected={detectedCount}, quality-gated={detectedCount - raceLogitsList.Count}: overall={failOverall}, sharp={failSharp}, size={failSize}, pose={failPose}, light={failLight}, occl={failOccl}, medLapVar={EvalMetricsCalculator.Median(lapVars):F1}).");

			var (tRace, nllRaceBefore, nllRaceAfter, eceRaceBefore, eceRaceAfter, accRace) = FitTemperature(raceLogitsList);
			var (tFfGender, nllFfGBefore, nllFfGAfter, eceFfGBefore, eceFfGAfter, accFfGender) = FitTemperature(ffGenderList);
			var (tGaGender, nllGaGBefore, nllGaGAfter, eceGaGBefore, eceGaGAfter, accGaGender) = FitTemperature(gaGenderList);
			var (tFfAge, nllFfABefore, nllFfAAfter, eceFfABefore, eceFfAAfter, accFfAge) = FitTemperature(ffAgeList);

			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"  Race (FairFace):     Acc={accRace:P1} | T={tRace:F2} | NLL {nllRaceBefore:F3}->{nllRaceAfter:F3} | ECE {eceRaceBefore:F3}->{eceRaceAfter:F3}"));
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"  Gender (FairFace):   Acc={accFfGender:P1} | T={tFfGender:F2} | NLL {nllFfGBefore:F3}->{nllFfGAfter:F3} | ECE {eceFfGBefore:F3}->{eceFfGAfter:F3}"));
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"  Gender (GenderAge):  Acc={accGaGender:P1} | T={tGaGender:F2} | NLL {nllGaGBefore:F3}->{nllGaGAfter:F3} | ECE {eceGaGBefore:F3}->{eceGaGAfter:F3}"));
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"  Age (FairFace):      Acc={accFfAge:P1} | T={tFfAge:F2} | NLL {nllFfABefore:F3}->{nllFfAAfter:F3} | ECE {eceFfABefore:F3}->{eceFfAAfter:F3}"));

			// Dense 0.02 grid over [0.00..1.00] for Gender ensemble weight (ATT-R2).
			float bestGenderW = 0.72f;
			float bestGenderEnsT = 1.0f;
			double bestGenderNll = double.PositiveInfinity;
			double bestGenderAcc = 0;
			var bestGenderEnsembleSamples = new List<(float[] Logits, int GtIdx)>();

			for (int step = 0; step <= 50; step++)
			{
				float w = step * 0.02f;
				var blended = BuildGenderEnsembleLogits(pairedGenderList, tFfGender, tGaGender, w);
				var (tEns, _, nllAfter, _, eceAfter, acc) = FitTemperature(blended);
				if (nllAfter < bestGenderNll - 1e-6 || (Math.Abs(nllAfter - bestGenderNll) <= 1e-6 && acc > bestGenderAcc))
				{
					bestGenderNll = nllAfter;
					bestGenderAcc = acc;
					bestGenderW = w;
					bestGenderEnsT = tEns;
					bestGenderEnsembleSamples = blended;
				}
			}
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"[CalFit] Best Gender Ensemble: w_FF={bestGenderW:F2}, T_ens={bestGenderEnsT:F2} -> Acc={bestGenderAcc:P1}, NLL={bestGenderNll:F4}"));

			// Dense grid over (age_w, ga_sigma) for Age ensemble (ATT-R2).
			float[] midpoints = { 1.0f, 6.0f, 14.5f, 24.5f, 34.5f, 44.5f, 54.5f, 64.5f, 76.0f };
			float bestAgeW = 1.0f;
			float bestGaSigma = 11.0f;
			double bestAgeNll = double.PositiveInfinity;
			double bestAgeMae = double.PositiveInfinity;
			var bestAgeEnsembleSamples = ffAgeList;

			foreach (float sigma in new[] { 6f, 8f, 10f, 11f, 13f, 16f, 20f })
			for (int step = 50; step <= 100; step += 5)
			{
				float w = step / 100.0f;
				var blended = new List<(float[] Logits, int GtIdx)>(pairedAgeList.Count);
				double maeSum = 0;
				foreach (var (ff, gaYears, gt) in pairedAgeList)
				{
					var pFf = FacePreprocessor.Softmax(ff, tFfAge);
					var gaRaw = new float[9];
					for (int k = 0; k < 9; k++)
					{
						float diff = (gaYears - midpoints[k]) / sigma;
						gaRaw[k] = -0.5f * diff * diff;
					}
					var pGa = FacePreprocessor.Softmax(gaRaw, 1.0f);
					var logBlend = new float[9];
					for (int k = 0; k < 9; k++)
					{
						logBlend[k] = (w * MathF.Log(MathF.Max(1e-7f, pFf[k]))) + ((1f - w) * MathF.Log(MathF.Max(1e-7f, pGa[k])));
					}
					blended.Add((logBlend, gt));
					var pFinal = FacePreprocessor.Softmax(logBlend, 1.0f);
					float expAge = 0;
					for (int k = 0; k < 9; k++) expAge += pFinal[k] * midpoints[k];
					maeSum += Math.Abs(expAge - midpoints[gt]);
				}
				var (_, _, nllAfter, _, _, _) = FitTemperature(blended);
				double mae = pairedAgeList.Count > 0 ? maeSum / pairedAgeList.Count : 0;
				if (nllAfter < bestAgeNll)
				{
					bestAgeNll = nllAfter;
					bestAgeMae = mae;
					bestAgeW = w;
					bestGaSigma = sigma;
					bestAgeEnsembleSamples = blended;
				}
			}
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"[CalFit] Best Age Ensemble: w_FF={bestAgeW:F2}, sigma={bestGaSigma:F1} -> NLL={bestAgeNll:F4}, MAE={bestAgeMae:F2}y"));

			// Abstention curves computed on the ACTUAL ensemble distributions (ATT-R6).
			var raceCurve = ComputeAbstentionCurve("Race (FairFace)", raceLogitsList, tRace, new[] { 0.40f, 0.45f, 0.50f, 0.55f, 0.60f, 0.65f, 0.70f });
			var genderEnsembleCurve = ComputeAbstentionCurve("Gender (Ensemble)", bestGenderEnsembleSamples, bestGenderEnsT, new[] { 0.60f, 0.65f, 0.70f, 0.75f, 0.80f, 0.85f, 0.90f });
			var ageCurve = ComputeAbstentionCurve("Age (Best Ensemble)", bestAgeEnsembleSamples, 1.0f, new[] { 0.30f, 0.35f, 0.40f, 0.45f, 0.50f, 0.55f });

			var fitSummary = new
			{
				provenance,
				calibration_samples = raceLogitsList.Count,
				race_temperature = tRace,
				fairface_gender_temperature = tFfGender,
				genderage_gender_temperature = tGaGender,
				fairface_age_temperature = tFfAge,
				best_gender_fairface_weight = bestGenderW,
				best_gender_ensemble_temperature = bestGenderEnsT,
				best_age_fairface_weight = bestAgeW,
				best_age_gaussian_sigma = bestGaSigma,
				abstention_curves = new
				{
					race = raceCurve,
					gender_ensemble = genderEnsembleCurve,
					age_ensemble = ageCurve
				}
			};
			File.WriteAllText(Path.Combine(outDir, "calibration_fit.json"), JsonSerializer.Serialize(fitSummary, JsonOptions));
		}

		internal static List<(float[] Logits, int GtIdx)> BuildGenderEnsembleLogits(
			List<(float[] FfLogits, float[] GaLogits, int GtIdx)> paired,
			float tFf,
			float tGa,
			float weightFf)
		{
			var blended = new List<(float[] Logits, int GtIdx)>(paired.Count);
			foreach (var (ff, ga, gt) in paired)
			{
				var pFf = FacePreprocessor.Softmax(ff, tFf);
				var pGa = FacePreprocessor.Softmax(ga, tGa);
				var logBlend = new float[2];
				for (int k = 0; k < 2; k++)
				{
					logBlend[k] = (weightFf * MathF.Log(MathF.Max(1e-7f, pFf[k]))) + ((1f - weightFf) * MathF.Log(MathF.Max(1e-7f, pGa[k])));
				}
				blended.Add((logBlend, gt));
			}
			return blended;
		}

		private static async Task RunGroupingFitAsync(FacialAnalyzer analyzer, string datasetDir, string outDir, EvalProvenance provenance)
		{
			var groupingCalDir = Path.Combine(datasetDir, "grouping_cal");
			var calManifestPath = Path.Combine(groupingCalDir, "grouping_cal_manifest.json");
			if (!File.Exists(calManifestPath))
			{
				throw new FileNotFoundException(
					$"Disjoint grouping calibration manifest not found: {calManifestPath}. Re-run fetch_eval_data.py so --fit-grouping never reads scoring clips (App2-A3).");
			}

			var calManifest = JsonSerializer.Deserialize<GroupingManifest>(File.ReadAllText(calManifestPath), JsonOptions)
				?? throw new InvalidDataException("Invalid grouping_cal manifest.");

			// Guardrail (App2-A3): Verify zero identity overlap with scoring clips in grouping/grouping_manifest.json.
			var scoringManifestPath = Path.Combine(datasetDir, "grouping", "grouping_manifest.json");
			HashSet<int>? scoringRows = null;
			if (File.Exists(scoringManifestPath))
			{
				var scoringManifest = JsonSerializer.Deserialize<GroupingManifest>(File.ReadAllText(scoringManifestPath), JsonOptions);
				if (scoringManifest?.SourceRows is { Count: > 0 })
				{
					scoringRows = new HashSet<int>(scoringManifest.SourceRows);
					var overlap = calManifest.SourceRows.Where(scoringRows.Contains).ToList();
					if (overlap.Count > 0)
					{
						throw new InvalidDataException($"grouping_cal shares {overlap.Count} source row(s) with grouping scoring clips (first={overlap[0]}).");
					}
				}
			}

			// 1. Evaluate labelled verification pairs benchmark (D-12: >= 10,000 impostor pairs for 0.1% FMR resolution).
			var pairsDir = Path.Combine(datasetDir, "pairs_cal");
			var pairsManifestPath = Path.Combine(pairsDir, "pairs_cal_manifest.json");
			var pairGenuine = new List<double>();
			var pairImpostor = new List<double>();
			int pairsIdentities = 0;

			if (File.Exists(pairsManifestPath))
			{
				var pairsManifest = JsonSerializer.Deserialize<PairsCalManifest>(File.ReadAllText(pairsManifestPath), JsonOptions)
					?? throw new InvalidDataException("Invalid pairs_cal manifest.");
				if (scoringRows != null)
				{
					var pairOverlap = pairsManifest.SourceRows.Where(scoringRows.Contains).ToList();
					if (pairOverlap.Count > 0)
					{
						throw new InvalidDataException($"pairs_cal shares {pairOverlap.Count} source row(s) with grouping scoring clips (first={pairOverlap[0]}).");
					}
				}

				pairsIdentities = pairsManifest.Identities;
				var pairEmbeddings = new List<(string PersonId, float[] Embedding)>(pairsManifest.Items.Count);
				bool prevTile = analyzer.EnableSmallFaceTiling;
				analyzer.EnableSmallFaceTiling = false;
				try
				{
					for (int i = 0; i < pairsManifest.Items.Count; i++)
					{
						var item = pairsManifest.Items[i];
						var imgPath = Path.Combine(pairsDir, item.File);
						if (!File.Exists(imgPath)) continue;
						using var bmp = LoadBitmap(imgPath);
						var obs = analyzer.AnalyzeFrameForScan(bmp, i, i * 1000L, extractEmbedding: true, estimateAgeGender: false, estimateRace: false);
						if (obs.Count == 0) continue;
						var best = PickCenterFace(obs, bmp.Width, bmp.Height);
						if (best.Embedding is { Length: > 0 })
						{
							pairEmbeddings.Add((item.PersonId, best.Embedding));
						}
					}
				}
				finally
				{
					analyzer.EnableSmallFaceTiling = prevTile;
				}

				for (int i = 0; i < pairEmbeddings.Count; i++)
				{
					for (int j = i + 1; j < pairEmbeddings.Count; j++)
					{
						double cos = CosineSimilarity(pairEmbeddings[i].Embedding, pairEmbeddings[j].Embedding);
						if (string.Equals(pairEmbeddings[i].PersonId, pairEmbeddings[j].PersonId, StringComparison.OrdinalIgnoreCase))
						{
							pairGenuine.Add(cos);
						}
						else
						{
							pairImpostor.Add(cos);
						}
					}
				}
			}

			// 2. Also measure disjoint calibration video clips (grouping_cal/) through PlaylistFaceScanner.
			var clipGenuine = new List<double>();
			var clipImpostor = new List<double>();
			var scanner = new PlaylistFaceScanner(new FfmpegVideoFrameExtractor(), analyzer, new NoOpFaceMetadataStore());
			var scanOpts = new FaceScanOptions(
				EstimateAgeGender: false,
				EstimateRace: false,
				MaxFramesPerVideo: Constants.FaceScanDefaultMaxFramesPerVideo,
				ForceRescan: true,
				LinkAcrossVideos: false,
				DetectorModelName: analyzer.DetectorModelName,
				RecognitionModelName: analyzer.RecognitionModelName);

			foreach (var clip in calManifest.Clips)
			{
				var mp4Path = Path.Combine(groupingCalDir, clip.VideoFile);
				if (!File.Exists(mp4Path)) continue;

				var diag = await scanner.ScanSingleVideoCoreAsync(mp4Path, clip.DurationMs, scanOpts, cancellationToken: CancellationToken.None)
					.ConfigureAwait(false);
				var labelled = new List<(string PersonId, float[] Embedding)>();
				foreach (var obs in diag.Observations)
				{
					if (obs.Embedding is not { Length: > 0 }) continue;
					var gtFrame = FindNearestFrameMeta(clip, obs.TimestampMs);
					if (gtFrame == null) continue;
					var matched = MatchObservationToGtPerson(obs, gtFrame);
					if (!string.IsNullOrWhiteSpace(matched))
					{
						labelled.Add((matched!, obs.Embedding));
					}
				}

				for (int i = 0; i < labelled.Count; i++)
				{
					for (int j = i + 1; j < labelled.Count; j++)
					{
						double cos = CosineSimilarity(labelled[i].Embedding, labelled[j].Embedding);
						if (string.Equals(labelled[i].PersonId, labelled[j].PersonId, StringComparison.OrdinalIgnoreCase))
						{
							clipGenuine.Add(cos);
						}
						else
						{
							clipImpostor.Add(cos);
						}
					}
				}
			}

			// Prefer the large labelled-pairs distribution for FMR estimation whenever available (D-12).
			var primaryGenuine = pairGenuine.Count > 0 ? pairGenuine : clipGenuine;
			var primaryImpostor = pairImpostor.Count > 0 ? pairImpostor : clipImpostor;

			static (double BestF1, double BestTh, List<object> Sweep) SweepThresholds(List<double> gen, List<double> imp)
			{
				var list = new List<object>();
				double bF1 = -1;
				double bTh = 0.40;
				for (int step = 20; step <= 75; step += 2)
				{
					double th = step / 100.0;
					int tp = gen.Count(v => v >= th);
					int fn = gen.Count - tp;
					int fp = imp.Count(v => v >= th);
					double fmr = imp.Count == 0 ? 0 : fp / (double)imp.Count;
					double fnmr = gen.Count == 0 ? 0 : fn / (double)gen.Count;
					double prec = tp + fp == 0 ? 1.0 : tp / (double)(tp + fp);
					double rec = gen.Count == 0 ? 1.0 : tp / (double)gen.Count;
					double f1 = prec + rec <= 0 ? 0 : 2 * prec * rec / (prec + rec);
					if (f1 > bF1) { bF1 = f1; bTh = th; }
					list.Add(new { threshold = th, fmr, fnmr, precision = prec, recall = rec, f1 });
				}
				return (bF1, bTh, list);
			}

			var (bestF1, bestTh, sweep) = SweepThresholds(primaryGenuine, primaryImpostor);
			var (clipBestF1, clipBestTh, _) = SweepThresholds(clipGenuine, clipImpostor);

			var result = new
			{
				provenance,
				source_dataset = pairGenuine.Count > 0 ? "pairs_cal + grouping_cal (strictly disjoint from grouping scoring clips)" : "grouping_cal",
				pairs_cal_identities = pairsIdentities,
				genuine_pairs = primaryGenuine.Count,
				impostor_pairs = primaryImpostor.Count,
				fmr_resolution = primaryImpostor.Count > 0 ? 1.0 / primaryImpostor.Count : 1.0,
				genuine_median = EvalMetricsCalculator.Median(primaryGenuine),
				impostor_median = EvalMetricsCalculator.Median(primaryImpostor),
				best_f1_threshold = bestTh,
				best_f1 = bestF1,
				threshold_at_1pct_fmr = QuantileThreshold(primaryImpostor, 0.99),
				threshold_at_0_5pct_fmr = QuantileThreshold(primaryImpostor, 0.995),
				threshold_at_0_1pct_fmr = QuantileThreshold(primaryImpostor, 0.999),
				grouping_cal_clips = new
				{
					genuine_pairs = clipGenuine.Count,
					impostor_pairs = clipImpostor.Count,
					genuine_median = EvalMetricsCalculator.Median(clipGenuine),
					impostor_median = EvalMetricsCalculator.Median(clipImpostor),
					best_f1_threshold = clipBestTh,
					best_f1 = clipBestF1
				},
				sweep
			};
			var outPath = Path.Combine(outDir, "grouping_fit.json");
			await File.WriteAllTextAsync(outPath, JsonSerializer.Serialize(result, JsonOptions)).ConfigureAwait(false);
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"[FitGrouping] Pairs Genuine={primaryGenuine.Count} (med={result.genuine_median:F3}) | Impostor={primaryImpostor.Count} (med={result.impostor_median:F3}, res={result.fmr_resolution:P4}) | BestF1={bestF1:P1}@th={bestTh:F2} | FMR@1%={result.threshold_at_1pct_fmr:F3} | FMR@0.5%={result.threshold_at_0_5pct_fmr:F3} | FMR@0.1%={result.threshold_at_0_1pct_fmr:F3} -> {outPath}"));
		}

		internal static double QuantileThreshold(List<double> sortedOrUnsorted, double quantile)
		{
			if (sortedOrUnsorted.Count == 0) return 0.5;
			var arr = sortedOrUnsorted.OrderBy(x => x).ToArray();
			int idx = Math.Clamp((int)Math.Ceiling(quantile * arr.Length) - 1, 0, arr.Length - 1);
			return arr[idx];
		}

		internal static double CosineSimilarity(float[] a, float[] b)
		{
			if (a.Length != b.Length || a.Length == 0) return 0;
			double dot = 0, na = 0, nb = 0;
			for (int i = 0; i < a.Length; i++)
			{
				dot += a[i] * b[i];
				na += a[i] * a[i];
				nb += b[i] * b[i];
			}
			double denom = Math.Sqrt(na * nb);
			return denom <= 1e-12 ? 0 : dot / denom;
		}

		internal static (float BestT, double NllBefore, double NllAfter, double EceBefore, double EceAfter, double Acc)
			FitTemperature(List<(float[] Logits, int GtIdx)> samples)
		{
			if (samples.Count == 0) return (1.0f, 0, 0, 0, 0, 0);
			var (nllBefore, eceBefore, acc) = EvalCalibration(samples, 1.0f);
			float bestT = 1.0f;
			double bestNll = nllBefore;
			double bestEce = eceBefore;

			for (int step = 30; step <= 400; step += 2)
			{
				float t = step / 100.0f;
				var (nll, ece, _) = EvalCalibration(samples, t);
				if (nll < bestNll)
				{
					bestNll = nll;
					bestEce = ece;
					bestT = t;
				}
			}

			return (bestT, nllBefore, bestNll, eceBefore, bestEce, acc);
		}

		internal static (double Nll, double Ece, double Acc) EvalCalibration(List<(float[] Logits, int GtIdx)> samples, float temperature)
		{
			double nll = 0;
			int correct = 0;
			const int bins = 10;
			var binCount = new int[bins];
			var binConf = new double[bins];
			var binAcc = new double[bins];

			foreach (var (logits, gt) in samples)
			{
				var probs = FacePreprocessor.Softmax(logits, temperature);
				int pred = ArgMax(probs);
				float conf = probs[pred];
				bool ok = pred == gt;
				if (ok) correct++;
				nll += -Math.Log(Math.Max(1e-7, probs[gt]));

				int b = Math.Clamp((int)(conf * bins), 0, bins - 1);
				binCount[b]++;
				binConf[b] += conf;
				if (ok) binAcc[b] += 1.0;
			}

			double ece = 0;
			for (int b = 0; b < bins; b++)
			{
				if (binCount[b] == 0) continue;
				ece += (binCount[b] / (double)samples.Count) * Math.Abs((binAcc[b] / binCount[b]) - (binConf[b] / binCount[b]));
			}

			return (nll / samples.Count, ece, correct / (double)samples.Count);
		}

		internal static List<object> ComputeAbstentionCurve(string name, List<(float[] Logits, int GtIdx)> samples, float temperature, float[] thresholds)
		{
			var rows = new List<object>();
			Console.WriteLine($"[CalFit] Abstention Curve — {name} (T={temperature:F2}):");
			foreach (float th in thresholds)
			{
				int kept = 0, ok = 0;
				foreach (var (logits, gt) in samples)
				{
					var probs = FacePreprocessor.Softmax(logits, temperature);
					int pred = ArgMax(probs);
					if (probs[pred] >= th)
					{
						kept++;
						if (pred == gt) ok++;
					}
				}
				double cov = samples.Count > 0 ? kept / (double)samples.Count : 0;
				double selAcc = kept > 0 ? ok / (double)kept : 0;
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
					$"    conf >= {th:F2} -> coverage={cov:P1} ({kept}/{samples.Count}) | selective_acc={selAcc:P1}"));
				rows.Add(new { threshold = th, coverage = cov, kept, total = samples.Count, selective_accuracy = selAcc });
			}
			return rows;
		}

		private static void RunDetectorComparison(string scfrdPath, string yunetPath, string detManifestPath)
		{
			Console.WriteLine("===================================================================================");
			Console.WriteLine("Detector Comparison on Annotated Detection Benchmark (IoU >= 0.50)");
			Console.WriteLine("===================================================================================");

			var configs = new List<(string Name, Func<Bitmap, IReadOnlyList<FaceBox>> DetectFn, IDisposable Owner)>();

			if (File.Exists(scfrdPath) && FaceOnnxModelManager.IsVerifiedModel(scfrdPath, Path.GetFileName(scfrdPath)))
			{
				var scfrd640 = new ScfrdFaceDetector(scfrdPath, scoreThreshold: 0.35f, nmsThreshold: 0.45f, inputSize: 640);
				configs.Add(("SCRFD-640 single (th=0.55)", bmp => scfrd640.Detect(bmp, enableSmallFaceTiling: false, scoreThresholdOverride: 0.55f), scfrd640));
				configs.Add(("SCRFD-640 tiled  (th=0.55)", bmp => scfrd640.Detect(bmp, enableSmallFaceTiling: true, scoreThresholdOverride: 0.55f), new DummyDisposable()));
			}

			if (File.Exists(yunetPath) && FaceOnnxModelManager.IsVerifiedModel(yunetPath, Path.GetFileName(yunetPath)))
			{
				var yunet = new YuNetFaceDetector(yunetPath, scoreThreshold: 0.65f, nmsThreshold: 0.35f, inputSize: 640);
				configs.Add(("YuNet-640 single (MIT, th=0.55)", bmp => yunet.Detect(bmp, enableSmallFaceTiling: false, scoreThresholdOverride: 0.55f), yunet));
				configs.Add(("YuNet-640 single (MIT, th=0.65)", bmp => yunet.Detect(bmp, enableSmallFaceTiling: false, scoreThresholdOverride: 0.65f), new DummyDisposable()));
				configs.Add(("YuNet-640 tiled  (MIT, th=0.65)", bmp => yunet.Detect(bmp, enableSmallFaceTiling: true, scoreThresholdOverride: 0.65f), new DummyDisposable()));
				configs.Add(("YuNet-640 tiled  (MIT, th=0.75)", bmp => yunet.Detect(bmp, enableSmallFaceTiling: true, scoreThresholdOverride: 0.75f), new DummyDisposable()));
			}

			try
			{
				foreach (var (name, fn, _) in configs)
				{
					var (rep, timing) = EvaluateDetectionFn(fn, detManifestPath, warmReps: 3);
					var tiny = rep.BySize.First(b => b.Bucket == "tiny");
					var small = rep.BySize.First(b => b.Bucket == "small");
					var med = rep.BySize.First(b => b.Bucket == "medium");
					var large = rep.BySize.First(b => b.Bucket == "large");
					Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
						$"  {name,-32} | All P={rep.Overall.Precision:P1} R={rep.Overall.Recall:P1} F1={rep.Overall.F1:P1} FP/f={rep.FalsePositivesPerFrame:F2} Dup={rep.Overall.DuplicateDetections} NegFP={rep.NegativeFalsePositives} | T={tiny.Recall:P0} S={small.Recall:P0} M={med.Recall:P0} L={large.Recall:P0} | med {timing.FpsMedian:F2} FPS [{timing.FpsMin:F2}-{timing.FpsMax:F2}]"));
				}
			}
			finally
			{
				foreach (var (_, _, owner) in configs) owner.Dispose();
			}
		}

		private sealed class DummyDisposable : IDisposable { public void Dispose() { } }

		internal readonly record struct DetectionTiming(
			double DecodeMsMedian,
			double DecodeMsMin,
			double DecodeMsMax,
			double FpsMedian,
			double FpsMin,
			double FpsMax);

		private static (DetectionEvalReport Report, DetectionTiming Timing) EvaluateDetection(
			IFaceDetector detector,
			string detManifestPath,
			int warmReps,
			bool enableSmallFaceTiling = true,
			float scoreThreshold = Constants.FaceScanMinDetectionScore) =>
			EvaluateDetectionFn(
				bmp => detector.Detect(bmp, enableSmallFaceTiling: enableSmallFaceTiling, scoreThresholdOverride: scoreThreshold),
				detManifestPath,
				warmReps);

		internal static (DetectionEvalReport Report, DetectionTiming Timing) EvaluateDetectionFn(
			Func<Bitmap, IReadOnlyList<FaceBox>> detectFn,
			string detManifestPath,
			int warmReps)
		{
			var detDir = Path.GetDirectoryName(Path.GetFullPath(detManifestPath))!;
			var manifest = JsonSerializer.Deserialize<DetectionManifest>(File.ReadAllText(detManifestPath), JsonOptions)
				?? throw new InvalidDataException("Invalid detection manifest.");

			var report = new DetectionEvalReport
			{
				Dataset = manifest.Dataset,
				TotalScenes = manifest.Scenes.Count
			};

			var buckets = new Dictionary<string, DetectionBucketMetrics>(StringComparer.OrdinalIgnoreCase);
			foreach (var b in new[] { "tiny", "small", "medium", "large" })
			{
				buckets[b] = new DetectionBucketMetrics { Bucket = b };
			}

			// Measure image decode separately from inference (NUM-R7).
			var decodeSamplesMs = new List<double>(manifest.Scenes.Count);
			var preloaded = new List<(DetectionScene Scene, Bitmap Image)>(manifest.Scenes.Count);
			try
			{
				foreach (var scene in manifest.Scenes)
				{
					var swDec = Stopwatch.StartNew();
					var bmp = LoadBitmap(Path.Combine(detDir, scene.File));
					swDec.Stop();
					decodeSamplesMs.Add(swDec.Elapsed.TotalMilliseconds);
					preloaded.Add((scene, bmp));
				}

				// Warm-up pass (not timed) so ONNX Runtime arenas and thread pools stabilize.
				if (preloaded.Count > 0)
				{
					_ = detectFn(preloaded[0].Image);
				}

				// Score accuracy on first full pass and record inference timing across warmReps repetitions.
				var repFps = new List<double>(warmReps);
				var sceneOutcomes = new List<(int Tp, int Fp, int Fn)>(preloaded.Count);

				for (int rep = 0; rep < warmReps; rep++)
				{
					var swInf = Stopwatch.StartNew();
					foreach (var (scene, bmp) in preloaded)
					{
						var preds = detectFn(bmp)
							.OrderByDescending(p => p.Score)
							.ToList();

						if (rep != 0) continue;

						if (scene.Boxes.Count == 0)
						{
							report.NegativeScenes++;
							report.NegativeFalsePositives += preds.Count;
							report.Overall.PredictedCount += preds.Count;
							report.Overall.FalsePositives += preds.Count;
							sceneOutcomes.Add((0, preds.Count, 0));
							continue;
						}

						var matchedGt = new bool[scene.Boxes.Count];
						report.Overall.GroundTruthCount += scene.Boxes.Count;
						report.Overall.PredictedCount += preds.Count;

						foreach (var gt in scene.Boxes)
						{
							var bucketKey = ResolveSizeBucket(gt);
							if (buckets.TryGetValue(bucketKey, out var bm)) bm.GroundTruthCount++;
						}

						int sceneTp = 0, sceneFp = 0;
						foreach (var pred in preds)
						{
							var predRect = pred.ToRectangleF();
							int bestGt = -1;
							float bestIoU = 0.50f;
							bool overlapsAlreadyMatched = false;

							for (int g = 0; g < scene.Boxes.Count; g++)
							{
								var gtBox = scene.Boxes[g];
								var gtRect = new RectangleF(gtBox.X, gtBox.Y, gtBox.Width, gtBox.Height);
								float iou = FaceGeometry.IoU(predRect, gtRect);
								if (iou >= 0.50f && matchedGt[g])
								{
									overlapsAlreadyMatched = true;
								}
								if (!matchedGt[g] && iou >= bestIoU)
								{
									bestIoU = iou;
									bestGt = g;
								}
							}

							if (bestGt >= 0)
							{
								matchedGt[bestGt] = true;
								report.Overall.TruePositives++;
								sceneTp++;
								var bucketName = ResolveSizeBucket(scene.Boxes[bestGt]);
								if (buckets.TryGetValue(bucketName, out var bm))
								{
									bm.TruePositives++;
									bm.PredictedCount++;
								}
							}
							else
							{
								report.Overall.FalsePositives++;
								sceneFp++;
								if (overlapsAlreadyMatched) report.Overall.DuplicateDetections++;
								if (buckets.TryGetValue(scene.Bucket, out var bm))
								{
									bm.FalsePositives++;
									bm.PredictedCount++;
									if (overlapsAlreadyMatched) bm.DuplicateDetections++;
								}
							}
						}

						int sceneFn = 0;
						for (int g = 0; g < scene.Boxes.Count; g++)
						{
							if (!matchedGt[g])
							{
								report.Overall.FalseNegatives++;
								sceneFn++;
								var bucketName = ResolveSizeBucket(scene.Boxes[g]);
								if (buckets.TryGetValue(bucketName, out var bm)) bm.FalseNegatives++;
							}
						}
						sceneOutcomes.Add((sceneTp, sceneFp, sceneFn));
					}
					swInf.Stop();
					repFps.Add(preloaded.Count / Math.Max(0.001, swInf.Elapsed.TotalSeconds));
				}

				// Attach 95% Wilson CIs for precision/recall and bootstrap 95% CI for F1 (EVL-R9).
				AttachDetectionIntervals(report.Overall, sceneOutcomes);
				foreach (var b in new[] { buckets["tiny"], buckets["small"], buckets["medium"], buckets["large"] })
				{
					AttachDetectionIntervals(b, sceneOutcomes: null);
					report.BySize.Add(b);
				}

				var timing = new DetectionTiming(
					DecodeMsMedian: EvalMetricsCalculator.Median(decodeSamplesMs),
					DecodeMsMin: decodeSamplesMs.Count > 0 ? decodeSamplesMs.Min() : 0,
					DecodeMsMax: decodeSamplesMs.Count > 0 ? decodeSamplesMs.Max() : 0,
					FpsMedian: EvalMetricsCalculator.Median(repFps),
					FpsMin: repFps.Count > 0 ? repFps.Min() : 0,
					FpsMax: repFps.Count > 0 ? repFps.Max() : 0);

				return (report, timing);
			}
			finally
			{
				foreach (var (_, bmp) in preloaded) bmp.Dispose();
			}
		}

		internal static string ResolveSizeBucket(DetectionGtBox box)
		{
			if (!string.IsNullOrWhiteSpace(box.SizeBucket)) return box.SizeBucket;
			float side = Math.Min(box.Width, box.Height);
			return side < 32f ? "tiny" : side < 64f ? "small" : side < 128f ? "medium" : "large";
		}

		internal static void AttachDetectionIntervals(DetectionBucketMetrics bucket, List<(int Tp, int Fp, int Fn)>? sceneOutcomes)
		{
			bucket.PrecisionCi = EvalMetricsCalculator.WilsonInterval(bucket.TruePositives, bucket.TruePositives + bucket.FalsePositives);
			bucket.RecallCi = EvalMetricsCalculator.WilsonInterval(bucket.TruePositives, bucket.GroundTruthCount);
			if (sceneOutcomes is { Count: > 0 })
			{
				bucket.F1Ci = EvalMetricsCalculator.BootstrapInterval(sceneOutcomes, sub =>
				{
					int tp = 0, fp = 0, fn = 0;
					foreach (var s in sub) { tp += s.Tp; fp += s.Fp; fn += s.Fn; }
					double p = tp + fp == 0 ? 1.0 : tp / (double)(tp + fp);
					double r = tp + fn == 0 ? 1.0 : tp / (double)(tp + fn);
					return p + r <= 0 ? 0.0 : 2.0 * p * r / (p + r);
				}, resamples: 500);
			}
		}

		private static (AttributeEvalReport FullFrame, AttributeEvalReport AlignedCrop, double EmbFps, double AttrFps)
			EvaluateAttributes(FacialAnalyzer analyzer, string datasetDir, int maxSamples)
		{
			var manifestPath = Path.Combine(datasetDir, "attributes_manifest.json");
			var manifest = JsonSerializer.Deserialize<AttributesManifest>(File.ReadAllText(manifestPath), JsonOptions)
				?? throw new InvalidDataException("Invalid attributes manifest.");

			var test125 = maxSamples > 0 ? manifest.Test125.Take(maxSamples).ToList() : manifest.Test125;
			var test025 = maxSamples > 0 ? manifest.Test025.Take(maxSamples).ToList() : manifest.Test025;

			var dir125 = Path.Combine(datasetDir, "fairface_val_125");
			var raceSamples = new List<ClassificationSample>(test125.Count);
			var genderSamples = new List<ClassificationSample>(test125.Count);
			var ageSamples = new List<ClassificationSample>(test125.Count);

			int detected125 = 0;
			int embTimedCount = 0;
			var swEmb = new Stopwatch();
			var swFull = new Stopwatch();
			for (int i = 0; i < test125.Count; i++)
			{
				var rec = test125[i];
				using var bmp = LoadBitmap(Path.Combine(dir125, rec.File));
				bool timeEmbedding = i < 40;
				swFull.Start();
				if (timeEmbedding) swEmb.Start();
				var obs = analyzer.AnalyzeFrameForScan(
					bmp,
					frameIndex: i,
					timestampMs: i * 1000L,
					extractEmbedding: timeEmbedding,
					estimateAgeGender: true,
					estimateRace: true);
				if (timeEmbedding)
				{
					swEmb.Stop();
					if (obs.Count > 0) embTimedCount++;
				}
				swFull.Stop();

				if (obs.Count == 0) continue;

				detected125++;
				var best = PickCenterFace(obs, bmp.Width, bmp.Height);
				var gtRace = EvalMetricsCalculator.NormalizeRace(rec.Race);
				var gtGender = EvalMetricsCalculator.NormalizeGender(rec.Gender);
				var gtAge = EvalMetricsCalculator.NormalizeAgeBucket(rec.Age);

				raceSamples.Add(BuildRaceEvalSample(best, gtRace));
				genderSamples.Add(BuildGenderEvalSample(best, gtGender, gtRace));
				ageSamples.Add(BuildAgeEvalSample(best, gtAge));
			}

			var fullReport = new AttributeEvalReport
			{
				Dataset = $"{manifest.Dataset} (config=1.25, full-frame detect+align+classify)",
				Split = $"validation[{test125.FirstOrDefault()?.RowIdx}..{test125.LastOrDefault()?.RowIdx}]",
				TotalImages = test125.Count,
				FacesDetected = detected125,
				DetectionRateCi = EvalMetricsCalculator.WilsonInterval(detected125, test125.Count),
				Race = EvalMetricsCalculator.ComputeAttributeMetrics("race", raceSamples, EvalMetricsCalculator.CanonicalRaces),
				Gender = EvalMetricsCalculator.ComputeAttributeMetrics("gender", genderSamples, EvalMetricsCalculator.CanonicalGenders),
				Age = EvalMetricsCalculator.ComputeAttributeMetrics("age", ageSamples, EvalMetricsCalculator.CanonicalAges, computeAgeMetrics: true)
			};

			var dir025 = Path.Combine(datasetDir, "fairface_val_025");
			var cropRace = new List<ClassificationSample>(test025.Count);
			var cropGender = new List<ClassificationSample>(test025.Count);
			var cropAge = new List<ClassificationSample>(test025.Count);
			int detected025 = 0;

			for (int i = 0; i < test025.Count; i++)
			{
				var rec = test025[i];
				using var bmp = LoadBitmap(Path.Combine(dir025, rec.File));
				var obs = analyzer.AnalyzeFrameForScan(
					bmp,
					frameIndex: i,
					timestampMs: i * 1000L,
					extractEmbedding: false,
					estimateAgeGender: true,
					estimateRace: true);

				if (obs.Count == 0) continue;
				detected025++;
				var best = PickCenterFace(obs, bmp.Width, bmp.Height);
				var gtRace = EvalMetricsCalculator.NormalizeRace(rec.Race);
				var gtGender = EvalMetricsCalculator.NormalizeGender(rec.Gender);
				var gtAge = EvalMetricsCalculator.NormalizeAgeBucket(rec.Age);

				cropRace.Add(BuildRaceEvalSample(best, gtRace));
				cropGender.Add(BuildGenderEvalSample(best, gtGender, gtRace));
				cropAge.Add(BuildAgeEvalSample(best, gtAge));
			}

			var cropReport = new AttributeEvalReport
			{
				Dataset = $"{manifest.Dataset} (config=0.25, tight aligned crops)",
				Split = $"validation[{test025.FirstOrDefault()?.RowIdx}..{test025.LastOrDefault()?.RowIdx}]",
				TotalImages = test025.Count,
				FacesDetected = detected025,
				DetectionRateCi = EvalMetricsCalculator.WilsonInterval(detected025, test025.Count),
				Race = EvalMetricsCalculator.ComputeAttributeMetrics("race", cropRace, EvalMetricsCalculator.CanonicalRaces),
				Gender = EvalMetricsCalculator.ComputeAttributeMetrics("gender", cropGender, EvalMetricsCalculator.CanonicalGenders),
				Age = EvalMetricsCalculator.ComputeAttributeMetrics("age", cropAge, EvalMetricsCalculator.CanonicalAges, computeAgeMetrics: true)
			};

			double embFps = embTimedCount / Math.Max(0.001, swEmb.Elapsed.TotalSeconds);
			double attrFps = detected125 / Math.Max(0.001, swFull.Elapsed.TotalSeconds);
			return (fullReport, cropReport, embFps, attrFps);
		}

		/// <summary>
		/// Evaluates 32s+ grouping clips and video edge cases strictly through the production
		/// <see cref="PlaylistFaceScanner"/> + <see cref="FfmpegVideoFrameExtractor"/> + <see cref="FaceSubjectClusterer"/>
		/// pipeline, tracking dropped observations and spurious extra subjects explicitly (App2-E1, App2-E5, D-13).
		/// </summary>
		private static async Task<(GroupingEvalReport Report, double EndToEndFps)> EvaluateGroupingThroughProductPathAsync(
			FacialAnalyzer analyzer,
			string groupingDir,
			EvalProvenance provenance)
		{
			var manifestPath = Path.Combine(groupingDir, "grouping_manifest.json");
			var manifest = JsonSerializer.Deserialize<GroupingManifest>(File.ReadAllText(manifestPath), JsonOptions)
				?? throw new InvalidDataException("Invalid grouping manifest.");

			var report = new GroupingEvalReport
			{
				Provenance = provenance,
				Dataset = manifest.Dataset
			};
			var scanner = new PlaylistFaceScanner(new FfmpegVideoFrameExtractor(), analyzer, new NoOpFaceMetadataStore());
			var scanOpts = new FaceScanOptions(
				EstimateAgeGender: true,
				EstimateRace: true,
				MaxFramesPerVideo: Constants.FaceScanDefaultMaxFramesPerVideo,
				ForceRescan: true,
				LinkAcrossVideos: false,
				DetectorModelName: analyzer.DetectorModelName,
				RecognitionModelName: analyzer.RecognitionModelName);

			int totalFramesProcessed = 0;
			var subjectRaceSamples = new List<ClassificationSample>();
			var subjectGenderSamples = new List<ClassificationSample>();
			var subjectAgeSamples = new List<ClassificationSample>();
			var sw = Stopwatch.StartNew();

			foreach (var clip in manifest.Clips)
			{
				var mp4Path = Path.Combine(groupingDir, clip.VideoFile);
				if (!File.Exists(mp4Path)) continue;

				var gtMetaByPerson = new Dictionary<string, GroupingFace>(StringComparer.OrdinalIgnoreCase);
				foreach (var frameMeta in clip.Frames)
				{
					foreach (var f in frameMeta.Faces)
					{
						gtMetaByPerson.TryAdd(f.PersonId, f);
					}
				}

				var clipSw = Stopwatch.StartNew();
				var diag = await scanner.ScanSingleVideoCoreAsync(
					mp4Path,
					clip.DurationMs,
					scanOpts,
					cancellationToken: CancellationToken.None).ConfigureAwait(false);
				clipSw.Stop();
				double clipWallMs = clipSw.Elapsed.TotalMilliseconds;
				totalFramesProcessed += diag.ScanResult.SampledFrameCount;
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
					$"[FaceEval] Clip timing: {clip.Name} ({clip.DurationMs / 1000.0:F1}s, {diag.ScanResult.SampledFrameCount} frames) = {clipWallMs / 1000.0:F2}s ({clipWallMs:F0} ms)"));

				var observations = diag.Observations;
				var subjects = diag.ScanResult.Subjects;
				var subjectIds = diag.ObservationSubjectIds;

				var clipMetrics = new ClipGroupingMetrics
				{
					ClipName = clip.Name,
					SampledFrames = diag.ScanResult.SampledFrameCount,
					WallTimeMs = Math.Round(clipWallMs, 1),
					CoverageSummary = diag.ScanResult.CoverageSummary
				};
				var matchedPairs = new List<(int PredictedCluster, string TruePerson)>();
				var matchedClusterIds = new HashSet<int>();
				int unmatched = 0;
				for (int oi = 0; oi < observations.Count; oi++)
				{
					var obs = observations[oi];
					var gtFrame = FindNearestFrameMeta(clip, obs.TimestampMs);
					var truePerson = gtFrame != null ? MatchObservationToGtPerson(obs, gtFrame) : null;
					if (!string.IsNullOrWhiteSpace(truePerson))
					{
						int assignedCluster = oi < subjectIds.Length ? subjectIds[oi] : 0;
						matchedPairs.Add((assignedCluster, truePerson!));
						if (assignedCluster > 0)
						{
							matchedClusterIds.Add(assignedCluster);
						}
					}
					else
					{
						unmatched++;
					}
				}

				// D-13: Record exact observation counts of spurious predicted subjects that matched zero GT people.
				var spuriousCounts = new List<int>();
				foreach (var subj in subjects)
				{
					if (!matchedClusterIds.Contains(subj.SubjectId))
					{
						spuriousCounts.Add(Math.Max(1, subj.AppearanceCount));
					}
				}

				EvalMetricsCalculator.ComputeClusteringMetrics(
					matchedPairs,
					clip.TrueSubjectCount,
					subjects.Count,
					clipMetrics,
					unmatchedDetections: unmatched,
					spuriousPredictedClusterObservationCounts: spuriousCounts);
				report.Clips.Add(clipMetrics);

				// Score subject-level pooled attributes by majority matched GT identity per cluster (EVL-R6, ATT-R6).
				foreach (var subj in subjects)
				{
					var clusterPeople = matchedPairs
						.Where(p => p.PredictedCluster == subj.SubjectId)
						.GroupBy(p => p.TruePerson, StringComparer.OrdinalIgnoreCase)
						.OrderByDescending(g => g.Count())
						.FirstOrDefault();
					if (clusterPeople == null || !gtMetaByPerson.TryGetValue(clusterPeople.Key, out var gt)) continue;

					var gtRace = EvalMetricsCalculator.NormalizeRace(gt.Race);
					var gtGender = EvalMetricsCalculator.NormalizeGender(gt.Gender);
					var gtAge = EvalMetricsCalculator.NormalizeAgeBucket(gt.Age);

					subjectRaceSamples.Add(new ClassificationSample
					{
						GroundTruth = gtRace,
						Predicted = EvalMetricsCalculator.NormalizeRace(subj.Race),
						Confidence = subj.RaceConfidence > 0 ? subj.RaceConfidence : null,
						IsUncertain = subj.RaceUncertain || FaceModelLabelSet.IsUncertain(subj.Race),
						Group = gtRace
					});
					subjectGenderSamples.Add(new ClassificationSample
					{
						GroundTruth = gtGender,
						Predicted = EvalMetricsCalculator.NormalizeGender(subj.Gender),
						Confidence = subj.GenderConfidence > 0 ? subj.GenderConfidence : null,
						IsUncertain = subj.GenderUncertain || FaceModelLabelSet.IsUncertain(subj.Gender),
						Group = gtRace
					});
					subjectAgeSamples.Add(new ClassificationSample
					{
						GroundTruth = gtAge,
						Predicted = EvalMetricsCalculator.NormalizeAgeBucket(string.IsNullOrWhiteSpace(subj.AgeBucket) ? subj.EstimatedAge?.ToString(CultureInfo.InvariantCulture) : subj.AgeBucket),
						Confidence = subj.AgeConfidence > 0 ? subj.AgeConfidence : null,
						IsUncertain = subj.AgeUncertain || !subj.EstimatedAge.HasValue,
						Group = gtAge,
						PredictedAgeYears = subj.EstimatedAge,
						PredictedAgeMin = subj.AgeMin,
						PredictedAgeMax = subj.AgeMax
					});
				}
			}

			if (subjectRaceSamples.Count > 0)
			{
				report.SubjectAttributes = new AttributeEvalReport
				{
					Dataset = $"{manifest.Dataset} (subject-level pooled)",
					Split = "grouping-clips",
					TotalImages = subjectRaceSamples.Count,
					FacesDetected = subjectRaceSamples.Count,
					Race = EvalMetricsCalculator.ComputeAttributeMetrics("race", subjectRaceSamples, EvalMetricsCalculator.CanonicalRaces, bootstrapResamples: 200),
					Gender = EvalMetricsCalculator.ComputeAttributeMetrics("gender", subjectGenderSamples, EvalMetricsCalculator.CanonicalGenders, bootstrapResamples: 200),
					Age = EvalMetricsCalculator.ComputeAttributeMetrics("age", subjectAgeSamples, EvalMetricsCalculator.CanonicalAges, computeAgeMetrics: true, bootstrapResamples: 200)
				};
			}

			// Evaluate real MP4 extraction + scan on video edge-case clips through PlaylistFaceScanner.
			var edgeOpts = scanOpts with { MaxFramesPerVideo = 6 };
			foreach (var edge in manifest.VideoEdgeCases)
			{
				var mp4Path = Path.Combine(groupingDir, edge.VideoFile);
				if (!File.Exists(mp4Path)) continue;

				var edgeSw = Stopwatch.StartNew();
				var edgeDiag = await scanner.ScanSingleVideoCoreAsync(
					mp4Path,
					effectiveDurationMs: 2000,
					edgeOpts,
					cancellationToken: CancellationToken.None).ConfigureAwait(false);
				edgeSw.Stop();
				double edgeWallMs = edgeSw.Elapsed.TotalMilliseconds;
				totalFramesProcessed += edgeDiag.ScanResult.SampledFrameCount;
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
					$"[FaceEval] Edge-case clip timing: {edge.Name} ({edgeDiag.ScanResult.SampledFrameCount} frames) = {edgeWallMs / 1000.0:F2}s ({edgeWallMs:F0} ms)"));

				report.VideoEdgeCases.Add(new VideoEdgeCaseResult
				{
					Name = edge.Name,
					ExpectedSubjects = edge.ExpectedSubjects,
					PredictedSubjects = edgeDiag.ScanResult.Subjects.Count,
					SampledFrames = edgeDiag.ScanResult.SampledFrameCount,
					WallTimeMs = Math.Round(edgeWallMs, 1)
				});
			}

			sw.Stop();
			double fps = totalFramesProcessed / Math.Max(0.001, sw.Elapsed.TotalSeconds);
			var clipWalls = report.Clips.Where(c => c.WallTimeMs.HasValue).Select(c => c.WallTimeMs!.Value).OrderBy(v => v).ToList();
			if (clipWalls.Count > 0)
			{
				double meanMs = clipWalls.Average();
				double medianMs = clipWalls.Count % 2 == 1
					? clipWalls[clipWalls.Count / 2]
					: (clipWalls[(clipWalls.Count / 2) - 1] + clipWalls[clipWalls.Count / 2]) / 2.0;
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
					$"[FaceEval] Clip timing summary (grouping clips n={clipWalls.Count}): mean={meanMs / 1000.0:F2}s ({meanMs:F0} ms), median={medianMs / 1000.0:F2}s ({medianMs:F0} ms), total_with_edge={sw.Elapsed.TotalSeconds:F2}s ({fps:F2} FPS, CPU={provenance.CpuModel}, OS={Environment.OSVersion.VersionString})"));
			}
			return (report, fps);
		}

		internal static GroupingFrame? FindNearestFrameMeta(GroupingClip clip, long timestampMs)
		{
			if (clip.Frames.Count == 0) return null;
			double stepMs = clip.DurationMs / (double)Math.Max(1, clip.Frames.Count);
			GroupingFrame? best = null;
			double bestDist = double.PositiveInfinity;
			foreach (var frame in clip.Frames)
			{
				double fTs = frame.TimestampMs ?? (frame.FrameIndex * stepMs);
				double dist = Math.Abs(fTs - timestampMs);
				if (dist < bestDist)
				{
					bestDist = dist;
					best = frame;
				}
			}
			return best;
		}

		internal static string? MatchObservationToGtPerson(FaceObservation obs, GroupingFrame frameMeta)
		{
			string? matchedPerson = null;
			float bestIoU = 0.25f;
			var obsRect = obs.Box.ToRectangleF();
			foreach (var gt in frameMeta.Faces)
			{
				var gtRect = new RectangleF(gt.X, gt.Y, gt.Width, gt.Height);
				float iou = FaceGeometry.IoU(obsRect, gtRect);
				if (iou >= bestIoU)
				{
					bestIoU = iou;
					matchedPerson = gt.PersonId;
				}
			}
			return matchedPerson;
		}

		internal static ClassificationSample BuildRaceEvalSample(FaceObservation best, string gtRace)
		{
			var probs = FaceAttributeAggregator.ComputeObservationRaceProbabilities(best);
			string rawPred = probs is { Length: 7 }
				? EvalMetricsCalculator.CanonicalRaces[ArgMax(probs)]
				: EvalMetricsCalculator.NormalizeRace(best.Race);
			double? conf = probs is { Length: 7 } ? probs.Max() : (best.RaceConfidence > 0 ? best.RaceConfidence : null);
			bool isUncertain = string.IsNullOrWhiteSpace(best.Race) || FaceModelLabelSet.IsUncertain(best.Race);
			return new ClassificationSample
			{
				GroundTruth = gtRace,
				Predicted = rawPred,
				Confidence = conf,
				IsUncertain = isUncertain,
				Group = gtRace
			};
		}

		internal static ClassificationSample BuildGenderEvalSample(FaceObservation best, string gtGender, string gtRace)
		{
			var probs = FaceAttributeAggregator.ComputeObservationGenderProbabilities(best);
			string rawPred = probs is { Length: 2 }
				? EvalMetricsCalculator.CanonicalGenders[ArgMax(probs)]
				: EvalMetricsCalculator.NormalizeGender(best.Gender);
			double? conf = probs is { Length: 2 } ? probs.Max() : (best.GenderConfidence > 0 ? best.GenderConfidence : null);
			bool isUncertain = string.IsNullOrWhiteSpace(best.Gender) || FaceModelLabelSet.IsUncertain(best.Gender);
			return new ClassificationSample
			{
				GroundTruth = gtGender,
				Predicted = rawPred,
				Confidence = conf,
				IsUncertain = isUncertain,
				Group = gtRace
			};
		}

		internal static ClassificationSample BuildAgeEvalSample(FaceObservation best, string gtAge)
		{
			var (probs, continuousYears) = FaceAttributeAggregator.ComputeObservationAgeEstimate(best);
			string rawPred = probs is { Length: 9 }
				? EvalMetricsCalculator.CanonicalAges[ArgMax(probs)]
				: (best.EstimatedAge.HasValue ? EvalMetricsCalculator.YearsToFairFaceBucket(best.EstimatedAge.Value) : "uncertain");
			double? conf = probs is { Length: 9 } ? probs.Max() : (best.AgeConfidence > 0 ? best.AgeConfidence : null);
			bool isUncertain = string.IsNullOrWhiteSpace(best.AgeBucket)
				? !best.EstimatedAge.HasValue
				: FaceModelLabelSet.IsUncertain(best.AgeBucket);
			return new ClassificationSample
			{
				GroundTruth = gtAge,
				Predicted = rawPred,
				Confidence = conf,
				IsUncertain = isUncertain,
				Group = gtAge,
				PredictedAgeYears = continuousYears.HasValue ? (int)Math.Round(continuousYears.Value) : best.EstimatedAge
			};
		}

		internal static FaceObservation PickCenterFace(IReadOnlyList<FaceObservation> obs, int width, int height)
		{
			float cx = width * 0.5f;
			float cy = height * 0.5f;
			return obs
				.OrderBy(o =>
				{
					float dx = (o.Box.X + o.Box.Width * 0.5f) - cx;
					float dy = (o.Box.Y + o.Box.Height * 0.5f) - cy;
					return dx * dx + dy * dy;
				})
				.First();
		}

		private static Bitmap LoadBitmap(string path)
		{
			using var ms = new MemoryStream(File.ReadAllBytes(path));
			using var img = new Bitmap(ms);
			return new Bitmap(img);
		}

		private static string ShortSha256(string path)
		{
			using var fs = File.OpenRead(path);
			return Convert.ToHexStringLower(SHA256.HashData(fs))[..16];
		}

		private static (string FullHash, string ShortHash, bool IsDirty) GetGitState()
		{
			var full = RunGit("rev-parse HEAD");
			var shortHash = RunGit("rev-parse --short HEAD");
			var status = RunGit("status --porcelain");
			return (
				string.IsNullOrWhiteSpace(full) ? "unknown" : full,
				string.IsNullOrWhiteSpace(shortHash) ? "unknown" : shortHash,
				!string.IsNullOrWhiteSpace(status));
		}

		private static string RunGit(string gitArgs)
		{
			try
			{
				var psi = new ProcessStartInfo
				{
					FileName = "git",
					Arguments = gitArgs,
					RedirectStandardOutput = true,
					UseShellExecute = false,
					CreateNoWindow = true
				};
				using var p = Process.Start(psi);
				if (p == null) return string.Empty;
				var output = p.StandardOutput.ReadToEnd().Trim();
				p.WaitForExit(3000);
				return p.ExitCode == 0 ? output : string.Empty;
			}
			catch
			{
				return string.Empty;
			}
		}

		internal static string FormatEce(double? ece, ConfidenceInterval? ci)
		{
			if (!ece.HasValue) return "not applicable";
			return ci.HasValue
				? string.Create(CultureInfo.InvariantCulture, $"{ece.Value:F3} {ci.Value.FormatDecimal("F3")}")
				: string.Create(CultureInfo.InvariantCulture, $"{ece.Value:F3}");
		}

		internal static string RenderMarkdownReport(FullEvalReport r)
		{
			var sb = new StringBuilder();
			sb.AppendLine($"# Face Analysis Evaluation — `{r.RunLabel}`");
			sb.AppendLine();
			sb.AppendLine($"- **Commit:** `{r.GitCommit}`");
			sb.AppendLine($"- **Date (UTC):** `{r.TimestampUtc}`");
			sb.AppendLine($"- **Hardware / Provider:** `{r.Speed.HardwareDescription}` / `{r.Speed.ExecutionProvider}`");
			sb.AppendLine($"- **Models (SHA-256 prefix):** {string.Join(", ", r.ModelVersions.Select(kv => $"`{kv.Key}` (`{kv.Value}`)"))}");
			sb.AppendLine();

			sb.AppendLine("## 1. Detection (IoU >= 0.50)");
			sb.AppendLine(CultureInfo.InvariantCulture,
				$"Dataset: `{r.Detection.Dataset}` ({r.Detection.TotalScenes} scenes, {r.Detection.NegativeScenes} negative scenes, {r.Detection.NegativeFalsePositives} negative FP, {r.Detection.FalsePositivesPerFrame:F3} FP/frame)");
			sb.AppendLine();
			sb.AppendLine("| Face Size Bucket | GT Faces | Predicted | TP | FP | Dup | FN | Precision (95% CI) | Recall (95% CI) | F1 (95% CI) |");
			sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
			AppendDetRow(sb, r.Detection.Overall);
			foreach (var b in r.Detection.BySize) AppendDetRow(sb, b);
			sb.AppendLine();

			AppendAttributeSection(sb, "2. Attributes — Full-Frame Pipeline (Detect + Align + Classify)", r.AttributesFullFrame);
			AppendAttributeSection(sb, "3. Attributes — Tight Aligned Crops (FairFace 0.25)", r.AttributesAlignedCrop);

			sb.AppendLine("## 4. Subject Grouping & Video Edge Cases");
			sb.AppendLine($"Dataset: `{r.Grouping.Dataset}`");
			sb.AppendLine();
			sb.AppendLine("| Clip | True Subjects | Pred Subjects | Matched Obs | Unmatched Det | Pairwise F1 | BCubed F1 | Over-Split | Over-Merge |");
			sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
			foreach (var c in r.Grouping.Clips)
			{
				sb.AppendLine(CultureInfo.InvariantCulture,
					$"| `{c.ClipName}` | {c.TrueSubjects} | {c.PredictedSubjects} | {c.MatchedObservations} | {c.UnmatchedDetections} | {c.PairwiseF1:P1} | {c.BCubedF1:P1} | {c.OverSplitRate:P1} | {c.OverMergeRate:P1} |");
			}
			sb.AppendLine(CultureInfo.InvariantCulture,
				$"| **Mean / Total** | **{r.Grouping.TotalTrueSubjects}** | **{r.Grouping.TotalPredictedSubjects}** | — | **{r.Grouping.TotalUnmatchedDetections}** | **{r.Grouping.MeanPairwiseF1:P1}** | **{r.Grouping.MeanBCubedF1:P1}** | **{r.Grouping.MeanOverSplitRate:P1}** | **{r.Grouping.MeanOverMergeRate:P1}** |");
			sb.AppendLine();

			if (r.Grouping.SubjectAttributes != null)
			{
				AppendAttributeSection(sb, "4a. Subject-Level Pooled Attributes (Grouping Clips)", r.Grouping.SubjectAttributes);
			}

			if (r.Grouping.VideoEdgeCases.Count > 0)
			{
				sb.AppendLine("### Video Geometry & Color-Space Edge Cases");
				sb.AppendLine("| Case | Sampled Frames | Expected Subjects | Predicted Subjects | Result |");
				sb.AppendLine("| --- | ---: | ---: | ---: | --- |");
				foreach (var e in r.Grouping.VideoEdgeCases)
				{
					sb.AppendLine($"| `{e.Name}` | {e.SampledFrames} | {e.ExpectedSubjects} | {e.PredictedSubjects} | {(e.Passed ? "PASS" : "FAIL")} |");
				}
				sb.AppendLine();
			}

			sb.AppendLine("## 5. Speed & Memory");
			sb.AppendLine("| Metric | Value |");
			sb.AppendLine("| --- | ---: |");
			sb.AppendLine(CultureInfo.InvariantCulture, $"| Execution provider | `{r.Speed.ExecutionProvider}` |");
			sb.AppendLine(CultureInfo.InvariantCulture, $"| Warm repetitions | {r.Speed.WarmRepetitions} |");
			sb.AppendLine(CultureInfo.InvariantCulture, $"| Image decode latency (median [min–max]) | {r.Speed.DecodeMsMedian:F2} ms [{r.Speed.DecodeMsMin:F2}–{r.Speed.DecodeMsMax:F2}] |");
			sb.AppendLine(CultureInfo.InvariantCulture, $"| Detection throughput (median [min–max]) | {r.Speed.DetectionFps:F2} FPS [{r.Speed.DetectionFpsMin:F2}–{r.Speed.DetectionFpsMax:F2}] |");
			sb.AppendLine(CultureInfo.InvariantCulture, $"| Detect + Embed + Attr throughput (1.25) | {r.Speed.EmbeddingFps:F2} FPS |");
			sb.AppendLine(CultureInfo.InvariantCulture, $"| Attribute throughput (1.25) | {r.Speed.AttributeFps:F2} FPS |");
			sb.AppendLine(CultureInfo.InvariantCulture, $"| End-to-end video grouping throughput | {r.Speed.EndToEndFrameFps:F2} FPS |");
			sb.AppendLine(CultureInfo.InvariantCulture, $"| Peak working set | {r.Speed.PeakWorkingSetMb:F1} MB |");
			sb.AppendLine(CultureInfo.InvariantCulture, $"| Managed heap | {r.Speed.PeakManagedHeapMb:F1} MB |");
			return sb.ToString();
		}

		private static void AppendDetRow(StringBuilder sb, DetectionBucketMetrics m) =>
			sb.AppendLine(CultureInfo.InvariantCulture,
				$"| {m.Bucket} | {m.GroundTruthCount} | {m.PredictedCount} | {m.TruePositives} | {m.FalsePositives} | {m.DuplicateDetections} | {m.FalseNegatives} | {m.Precision:P1} {(m.PrecisionCi?.FormatPercent() ?? string.Empty)} | {m.Recall:P1} {(m.RecallCi?.FormatPercent() ?? string.Empty)} | {m.F1:P1} {(m.F1Ci?.FormatPercent() ?? string.Empty)} |");

		private static void AppendAttributeSection(StringBuilder sb, string heading, AttributeEvalReport a)
		{
			sb.AppendLine($"## {heading}");
			sb.AppendLine(CultureInfo.InvariantCulture,
				$"Dataset: `{a.Dataset}`, split `{a.Split}` — detected {a.FacesDetected}/{a.TotalImages} faces ({a.DetectionRate:P1} {a.DetectionRateCi?.FormatPercent()}).");
			sb.AppendLine();
			sb.AppendLine("| Attribute | Evaluated | Coverage | Top-1 Acc (95% CI) | Selective Acc (95% CI) | Top-1 Macro-F1 | ECE (10-bin) | Extra |");
			sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |");
			sb.AppendLine(CultureInfo.InvariantCulture,
				$"| Race / Ethnicity (7-class) | {a.Race.TotalEvaluated} | {a.Race.Coverage:P1} ({a.Race.ConfidentCount}/{a.Race.TotalEvaluated}) | {a.Race.Top1Accuracy:P1} {a.Race.Top1AccuracyCi?.FormatPercent()} | {a.Race.SelectiveAccuracy:P1} {a.Race.SelectiveAccuracyCi?.FormatPercent()} | {a.Race.Top1MacroF1:P1} | {FormatEce(a.Race.ExpectedCalibrationError, a.Race.EceCi)} | — |");
			sb.AppendLine(CultureInfo.InvariantCulture,
				$"| Gender (2-class) | {a.Gender.TotalEvaluated} | {a.Gender.Coverage:P1} ({a.Gender.ConfidentCount}/{a.Gender.TotalEvaluated}) | {a.Gender.Top1Accuracy:P1} {a.Gender.Top1AccuracyCi?.FormatPercent()} | {a.Gender.SelectiveAccuracy:P1} {a.Gender.SelectiveAccuracyCi?.FormatPercent()} | {a.Gender.Top1MacroF1:P1} | {FormatEce(a.Gender.ExpectedCalibrationError, a.Gender.EceCi)} | — |");
			sb.AppendLine(CultureInfo.InvariantCulture,
				$"| Age (9-bucket) | {a.Age.TotalEvaluated} | {a.Age.Coverage:P1} ({a.Age.ConfidentCount}/{a.Age.TotalEvaluated}) | {a.Age.Top1Accuracy:P1} {a.Age.Top1AccuracyCi?.FormatPercent()} | {a.Age.SelectiveAccuracy:P1} {a.Age.SelectiveAccuracyCi?.FormatPercent()} | {a.Age.Top1MacroF1:P1} | {FormatEce(a.Age.ExpectedCalibrationError, a.Age.EceCi)} | ±1 bucket: {a.Age.Top1AdjacentBucketAccuracy:P1}, MAE: {a.Age.MidpointMaeYears:F2} yr{(a.Age.AgeIntervalCoverage.HasValue ? $", interval cov: {a.Age.AgeIntervalCoverage:P1}" : string.Empty)} |");
			sb.AppendLine();

			if (a.Gender.Top1PerGroupAccuracy.Count > 0)
			{
				sb.AppendLine("### Gender Accuracy by Race Group");
				sb.AppendLine("| Race Group | Top-1 Accuracy | Selective Accuracy (Confident) |");
				sb.AppendLine("| --- | ---: | ---: |");
				foreach (var kv in a.Gender.Top1PerGroupAccuracy)
				{
					double sel = a.Gender.PerGroupAccuracy.GetValueOrDefault(kv.Key);
					sb.AppendLine(CultureInfo.InvariantCulture, $"| {kv.Key} | {kv.Value:P1} | {sel:P1} |");
				}
				sb.AppendLine();
			}
		}

		internal static void PrintConsoleSummary(FullEvalReport r)
		{
			Console.WriteLine("============================================================");
			Console.WriteLine($"FaceEval Summary ({r.RunLabel} @ {r.GitCommit})");
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"  Detection (IoU>=0.5): P={r.Detection.Overall.Precision:P1} R={r.Detection.Overall.Recall:P1} F1={r.Detection.Overall.F1:P1} FP/f={r.Detection.FalsePositivesPerFrame:F3} Dup={r.Detection.Overall.DuplicateDetections} NegFP={r.Detection.NegativeFalsePositives}"));
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"  Attr Full (1.25, det={r.AttributesFullFrame.DetectionRate:P1}): Race Top1={r.AttributesFullFrame.Race.Top1Accuracy:P1}/Sel={r.AttributesFullFrame.Race.SelectiveAccuracy:P1}@Cov={r.AttributesFullFrame.Race.Coverage:P0} (ECE={FormatEce(r.AttributesFullFrame.Race.ExpectedCalibrationError, null)}) | Gender Top1={r.AttributesFullFrame.Gender.Top1Accuracy:P1}/Sel={r.AttributesFullFrame.Gender.SelectiveAccuracy:P1}@Cov={r.AttributesFullFrame.Gender.Coverage:P0} (ECE={FormatEce(r.AttributesFullFrame.Gender.ExpectedCalibrationError, null)}) | Age Top1={r.AttributesFullFrame.Age.Top1Accuracy:P1} (±1={r.AttributesFullFrame.Age.Top1AdjacentBucketAccuracy:P1}, MAE={r.AttributesFullFrame.Age.MidpointMaeYears:F2}y)"));
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"  Grouping: Pairwise F1={r.Grouping.MeanPairwiseF1:P1} | BCubed F1={r.Grouping.MeanBCubedF1:P1} | Pred/True={r.Grouping.TotalPredictedSubjects}/{r.Grouping.TotalTrueSubjects} | Unmatched={r.Grouping.TotalUnmatchedDetections} | EdgeCases={r.Grouping.EdgeCasesPassed}/{r.Grouping.VideoEdgeCases.Count}"));
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"  Speed ({r.Speed.WarmRepetitions} reps): Det={r.Speed.DetectionFps:F2} FPS [{r.Speed.DetectionFpsMin:F2}-{r.Speed.DetectionFpsMax:F2}] | Decode={r.Speed.DecodeMsMedian:F2}ms | PeakWS={r.Speed.PeakWorkingSetMb:F1} MB"));
			Console.WriteLine("============================================================");
		}

		// Manifest DTOs
		internal sealed class DetectionManifest
		{
			public string Dataset { get; set; } = string.Empty;
			public List<DetectionScene> Scenes { get; set; } = new();
		}

		internal sealed class DetectionScene
		{
			public string Id { get; set; } = string.Empty;
			public string File { get; set; } = string.Empty;
			public string Bucket { get; set; } = string.Empty;
			public List<DetectionGtBox> Boxes { get; set; } = new();
		}

		internal sealed class DetectionGtBox
		{
			public float X { get; set; }
			public float Y { get; set; }
			public float Width { get; set; }
			public float Height { get; set; }
			[JsonPropertyName("size_bucket")]
			public string SizeBucket { get; set; } = string.Empty;
		}

		private sealed class AttributesManifest
		{
			public string Dataset { get; set; } = string.Empty;
			[JsonPropertyName("calibration_125")]
			public List<AttributeRecord> Calibration125 { get; set; } = new();
			[JsonPropertyName("calibration_025")]
			public List<AttributeRecord> Calibration025 { get; set; } = new();
			[JsonPropertyName("test_125")]
			public List<AttributeRecord> Test125 { get; set; } = new();
			[JsonPropertyName("test_025")]
			public List<AttributeRecord> Test025 { get; set; } = new();
		}

		private sealed class AttributeRecord
		{
			[JsonPropertyName("row_idx")]
			public int RowIdx { get; set; }
			public string File { get; set; } = string.Empty;
			public string Age { get; set; } = string.Empty;
			public string Gender { get; set; } = string.Empty;
			public string Race { get; set; } = string.Empty;
		}

		private sealed class NoOpFaceMetadataStore : IFaceMetadataStore
		{
			public Task<VideoFileInfo?> GetCachedFileAsync(string filePath) => Task.FromResult<VideoFileInfo?>(null);
			public Task SaveFileAsync(VideoFileInfo file) => Task.CompletedTask;
		}

		private sealed class PairsCalManifest
		{
			public string Dataset { get; set; } = string.Empty;
			public int Identities { get; set; }
			[JsonPropertyName("source_rows")]
			public List<int> SourceRows { get; set; } = new();
			public List<PairsCalItem> Items { get; set; } = new();
		}

		private sealed class PairsCalItem
		{
			[JsonPropertyName("person_id")]
			public string PersonId { get; set; } = string.Empty;
			[JsonPropertyName("source_row")]
			public int SourceRow { get; set; }
			public string File { get; set; } = string.Empty;
		}

		private sealed class GroupingManifest
		{
			public string Dataset { get; set; } = string.Empty;
			[JsonPropertyName("source_rows")]
			public List<int> SourceRows { get; set; } = new();
			public List<GroupingClip> Clips { get; set; } = new();
			[JsonPropertyName("video_edge_cases")]
			public List<GroupingEdgeCase> VideoEdgeCases { get; set; } = new();
		}

		internal sealed class GroupingClip
		{
			public string Name { get; set; } = string.Empty;
			[JsonPropertyName("video_file")]
			public string VideoFile { get; set; } = string.Empty;
			[JsonPropertyName("duration_ms")]
			public long DurationMs { get; set; }
			[JsonPropertyName("true_subject_count")]
			public int TrueSubjectCount { get; set; }
			public List<GroupingFrame> Frames { get; set; } = new();
		}

		internal sealed class GroupingFrame
		{
			[JsonPropertyName("frame_index")]
			public int FrameIndex { get; set; }
			[JsonPropertyName("timestamp_ms")]
			public long? TimestampMs { get; set; }
			[JsonPropertyName("shot_index")]
			public int ShotIndex { get; set; }
			public List<GroupingFace> Faces { get; set; } = new();
		}

		internal sealed class GroupingFace
		{
			[JsonPropertyName("person_id")]
			public string PersonId { get; set; } = string.Empty;
			public string Age { get; set; } = string.Empty;
			public string Gender { get; set; } = string.Empty;
			public string Race { get; set; } = string.Empty;
			public float X { get; set; }
			public float Y { get; set; }
			public float Width { get; set; }
			public float Height { get; set; }
		}

		private sealed class GroupingEdgeCase
		{
			public string Name { get; set; } = string.Empty;
			[JsonPropertyName("video_file")]
			public string VideoFile { get; set; } = string.Empty;
			[JsonPropertyName("expected_subjects")]
			public int ExpectedSubjects { get; set; }
		}
	}
}
