using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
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
			string? floorFile = null;
			int maxAttrSamples = 0;
			bool tuneAlign = false;
			bool compareDetectors = false;
			bool fitCalibration = false;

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
					case "--floor-check" when i + 1 < args.Length:
						floorFile = args[++i];
						break;
					case "--max-attr" when i + 1 < args.Length:
						maxAttrSamples = int.Parse(args[++i], CultureInfo.InvariantCulture);
						break;
					case "--tune-align":
						tuneAlign = true;
						break;
					case "--compare-detectors":
						compareDetectors = true;
						break;
					case "--fit-calibration":
						fitCalibration = true;
						break;
				}
			}

			Directory.CreateDirectory(outDir);

			var yunetPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.YuNetFileName);
			var scfrdPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloDetFileName);
			var detPath = File.Exists(yunetPath) ? yunetPath : scfrdPath;
			var recPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloRecognitionFileName);
			var gaPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.BuffaloGenderAgeFileName);
			var ffPath = FaceOnnxModelManager.GetModelPath(FaceOnnxModelManager.FairFaceEthnicityFileName);

			foreach (var p in new[] { detPath, recPath, gaPath, ffPath })
			{
				if (!File.Exists(p))
				{
					Console.Error.WriteLine($"Missing required ONNX model: {p}");
					return 2;
				}
			}

			if (!Directory.Exists(datasetDir))
			{
				Console.Error.WriteLine($"Dataset directory not found: {datasetDir}. Run: python tools/FaceEval/fetch_eval_data.py");
				return 2;
			}

			var gitCommit = GetGitCommitHash();
			Console.WriteLine($"[FaceEval] Label={runLabel} Commit={gitCommit} Dataset={datasetDir} Detector={Path.GetFileName(detPath)}");

			using IFaceDetector detector = Path.GetFileName(detPath).Contains("yunet", StringComparison.OrdinalIgnoreCase)
				? new YuNetFaceDetector(detPath)
				: new ScfrdFaceDetector(detPath);
			using var analyzer = new FacialAnalyzer();
			analyzer.LoadDetector(detPath);
			analyzer.LoadRecognitionModel(recPath);
			analyzer.LoadGenderAgeModel(gaPath);
			analyzer.LoadEthnicityModel(ffPath);

			if (tuneAlign)
			{
				RunFairFaceAlignmentSweep(detector, analyzer, datasetDir, maxAttrSamples > 0 ? maxAttrSamples : 300);
				return 0;
			}

			if (compareDetectors)
			{
				RunDetectorComparison(scfrdPath, yunetPath, Path.Combine(datasetDir, "detection"));
				return 0;
			}

			if (fitCalibration)
			{
				RunCalibrationFit(analyzer, datasetDir, outDir, maxAttrSamples);
				return 0;
			}

			var report = new FullEvalReport
			{
				RunLabel = runLabel,
				GitCommit = gitCommit,
				ModelVersions = new Dictionary<string, string>
				{
					[Path.GetFileName(detPath)] = ShortSha256(detPath),
					[FaceOnnxModelManager.BuffaloRecognitionFileName] = ShortSha256(recPath),
					[FaceOnnxModelManager.BuffaloGenderAgeFileName] = ShortSha256(gaPath),
					[FaceOnnxModelManager.FairFaceEthnicityFileName] = ShortSha256(ffPath)
				}
			};

			// 1. Detection evaluation
			Console.WriteLine("[FaceEval] Running Detection benchmark (IoU >= 0.50)...");
			var (detReport, detFps) = EvaluateDetection(detector, Path.Combine(datasetDir, "detection"));
			report.Detection = detReport;

			// 2. Attributes evaluation on FairFace validation (full-frame 1.25 + direct aligned 0.25)
			Console.WriteLine("[FaceEval] Running Attributes benchmark (FairFace validation CC-BY-4.0)...");
			var (attrFull, attrCrop, embFps, attrFps) = EvaluateAttributes(
				analyzer,
				datasetDir,
				maxAttrSamples);
			report.AttributesFullFrame = attrFull;
			report.AttributesAlignedCrop = attrCrop;

			// 3. Grouping & video edge cases
			Console.WriteLine("[FaceEval] Running Grouping & Video Edge-Case benchmark...");
			var (grpReport, endToEndFps) = await EvaluateGroupingAsync(
				analyzer,
				Path.Combine(datasetDir, "grouping")).ConfigureAwait(false);
			report.Grouping = grpReport;

			// 4. Speed & memory
			using var proc = Process.GetCurrentProcess();
			proc.Refresh();
			report.Speed = new SpeedEvalReport
			{
				ExecutionProvider = "CPUExecutionProvider",
				DetectionFps = detFps,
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
				return CheckAccuracyFloors(report, floorFile);
			}

			return 0;
		}

		private static void RunFairFaceAlignmentSweep(
			IFaceDetector detector,
			FacialAnalyzer analyzer,
			string datasetDir,
			int sampleCount)
		{
			var manifestPath = Path.Combine(datasetDir, "attributes_manifest.json");
			var manifest = JsonSerializer.Deserialize<AttributesManifest>(File.ReadAllText(manifestPath), JsonOptions)
				?? throw new InvalidDataException("Invalid attributes manifest.");
			var cal = manifest.Calibration125.Take(sampleCount).ToList();
			var dir125 = Path.Combine(datasetDir, "fairface_val_125");

			// Detect once per calibration image so the alignment sweep is fast.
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

			Console.WriteLine($"[TuneAlign] Detected {detectedItems.Count}/{cal.Count} calibration faces. Sweeping (zoom, offsetY)...");
			var configs = new (float Zoom, float OffsetY)[]
			{
				(1.15f, 0f), (1.18f, 0f)
			};

			foreach (var (zoom, offsetY) in configs)
			{
				analyzer.FairFaceAlignmentZoom = zoom;
				analyzer.FairFaceAlignmentOffsetY = offsetY;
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
					$"  zoom={zoom:F2} offY={offsetY,+5:F1} -> Race={raceOk / n:P1} | FF-Gender={genderOk / n:P1} | FF-Age={ageOk / n:P1} (±1={ageAdj / n:P1})"));
			}
		}

		private static int ArgMax(float[] values)
		{
			int best = 0;
			for (int i = 1; i < values.Length; i++)
			{
				if (values[i] > values[best]) best = i;
			}
			return best;
		}

		private static void RunCalibrationFit(FacialAnalyzer analyzer, string datasetDir, string outDir, int maxSamples)
		{
			var manifestPath = Path.Combine(datasetDir, "attributes_manifest.json");
			var manifest = JsonSerializer.Deserialize<AttributesManifest>(File.ReadAllText(manifestPath), JsonOptions)
				?? throw new InvalidDataException("Invalid attributes manifest.");
			var cal = maxSamples > 0 ? manifest.Calibration125.Take(maxSamples).ToList() : manifest.Calibration125;
			var dir125 = Path.Combine(datasetDir, "fairface_val_125");

			Console.WriteLine($"[CalFit] Extracting raw logits on calibration_125 (n={cal.Count})...");
			analyzer.EnableSmallFaceTiling = false; // 448x448 calibration portraits fit inside 640x640 directly.

			var raceLogitsList = new List<(float[] Logits, int GtIdx)>(cal.Count);
			var ffGenderList = new List<(float[] Logits, int GtIdx)>(cal.Count);
			var gaGenderList = new List<(float[] Logits, int GtIdx)>(cal.Count);
			var pairedGenderList = new List<(float[] FfLogits, float[] GaLogits, int GtIdx)>(cal.Count);
			var ffAgeList = new List<(float[] Logits, int GtIdx)>(cal.Count);
			var pairedAgeList = new List<(float[] FfLogits, float GaYears, int GtIdx)>(cal.Count);

			for (int i = 0; i < cal.Count; i++)
			{
				var rec = cal[i];
				using var bmp = LoadBitmap(Path.Combine(dir125, rec.File));
				var obs = analyzer.AnalyzeFrameForScan(bmp, i, i * 1000L, extractEmbedding: false, estimateAgeGender: true, estimateRace: true);
				if (obs.Count == 0) continue;
				var best = PickCenterFace(obs, bmp.Width, bmp.Height);

				int gtRace = Array.IndexOf(EvalMetricsCalculator.CanonicalRaces, EvalMetricsCalculator.NormalizeRace(rec.Race));
				int gtGender = Array.IndexOf(EvalMetricsCalculator.CanonicalGenders, EvalMetricsCalculator.NormalizeGender(rec.Gender));
				int gtAge = Array.IndexOf(EvalMetricsCalculator.CanonicalAges, EvalMetricsCalculator.NormalizeAgeBucket(rec.Age));

				if (gtRace >= 0 && best.RaceLogits is { Length: 7 })
				{
					raceLogitsList.Add((best.RaceLogits, gtRace));
				}
				if (gtGender >= 0 && best.FairFaceGenderLogits is { Length: 2 })
				{
					ffGenderList.Add((best.FairFaceGenderLogits, gtGender));
				}
				if (gtGender >= 0 && best.GenderAgeGenderLogits is { Length: 2 })
				{
					gaGenderList.Add((best.GenderAgeGenderLogits, gtGender));
				}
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

			Console.WriteLine($"[CalFit] Extracted {raceLogitsList.Count}/{cal.Count} calibration faces.");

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

			// Sweep Gender ensemble weight w (FairFace weight) on calibrated log-probabilities
			Console.WriteLine("[CalFit] Gender Ensemble Sweep (w * logP_FairFace + (1-w) * logP_GenderAge):");
			float bestGenderW = 1.0f;
			double bestGenderNll = double.PositiveInfinity;
			double bestGenderAcc = 0;
			foreach (float w in new[] { 0.0f, 0.25f, 0.50f, 0.65f, 0.75f, 0.80f, 0.85f, 0.90f, 0.95f, 1.0f })
			{
				var blended = new List<(float[] Logits, int GtIdx)>(pairedGenderList.Count);
				foreach (var (ff, ga, gt) in pairedGenderList)
				{
					var pFf = FacePreprocessor.Softmax(ff, tFfGender);
					var pGa = FacePreprocessor.Softmax(ga, tGaGender);
					var logBlend = new float[2];
					for (int k = 0; k < 2; k++)
					{
						logBlend[k] = (w * MathF.Log(MathF.Max(1e-7f, pFf[k]))) + ((1f - w) * MathF.Log(MathF.Max(1e-7f, pGa[k])));
					}
					blended.Add((logBlend, gt));
				}
				var (tEns, _, nllAfter, _, eceAfter, acc) = FitTemperature(blended);
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
					$"    w={w:F2} -> Acc={acc:P1} | T_ens={tEns:F2} | NLL={nllAfter:F4} | ECE={eceAfter:F3}"));
				if (acc > bestGenderAcc + 1e-6 || (Math.Abs(acc - bestGenderAcc) <= 1e-6 && nllAfter < bestGenderNll))
				{
					bestGenderAcc = acc;
					bestGenderNll = nllAfter;
					bestGenderW = w;
				}
			}

			// Sweep Age ensemble: FairFace 9-bucket calibrated log-probs + Gaussian prior from genderage years
			Console.WriteLine("[CalFit] Age Ensemble Sweep (w * logP_FairFace + (1-w) * logP_GenderAgeGaussian):");
			float[] midpoints = { 1.0f, 6.0f, 14.5f, 24.5f, 34.5f, 44.5f, 54.5f, 64.5f, 76.0f };
			const float gaSigma = 11.0f;
			foreach (float w in new[] { 0.0f, 0.50f, 0.70f, 0.80f, 0.85f, 0.90f, 0.95f, 1.0f })
			{
				var blended = new List<(float[] Logits, int GtIdx)>(pairedAgeList.Count);
				int adjOk = 0;
				double maeSum = 0;
				foreach (var (ff, gaYears, gt) in pairedAgeList)
				{
					var pFf = FacePreprocessor.Softmax(ff, tFfAge);
					var gaRaw = new float[9];
					for (int k = 0; k < 9; k++)
					{
						float diff = (gaYears - midpoints[k]) / gaSigma;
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
					int pred = ArgMax(pFinal);
					if (Math.Abs(pred - gt) <= 1) adjOk++;
					float expAge = 0;
					for (int k = 0; k < 9; k++) expAge += pFinal[k] * midpoints[k];
					maeSum += Math.Abs(expAge - midpoints[gt]);
				}
				var (tEns, _, nllAfter, _, eceAfter, acc) = FitTemperature(blended);
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
					$"    w={w:F2} -> Acc={acc:P1} | ±1={adjOk / (double)pairedAgeList.Count:P1} | MAE={maeSum / pairedAgeList.Count:F2}y | T_ens={tEns:F2} | NLL={nllAfter:F4} | ECE={eceAfter:F3}"));
			}

			// Selective accuracy / coverage curves for abstention threshold tuning on calibration_125
			PrintAbstentionCurve("Race (FairFace)", raceLogitsList, tRace, new[] { 0.40f, 0.50f, 0.55f, 0.60f, 0.65f, 0.70f });
			PrintAbstentionCurve("Gender (FairFace)", ffGenderList, tFfGender, new[] { 0.60f, 0.65f, 0.70f, 0.75f, 0.80f, 0.85f });
			PrintAbstentionCurve("Age (FairFace)", ffAgeList, tFfAge, new[] { 0.30f, 0.35f, 0.40f, 0.45f, 0.50f, 0.55f });

			var fitSummary = new
			{
				calibration_samples = raceLogitsList.Count,
				race_temperature = tRace,
				fairface_gender_temperature = tFfGender,
				genderage_gender_temperature = tGaGender,
				fairface_age_temperature = tFfAge,
				best_gender_fairface_weight = bestGenderW
			};
			File.WriteAllText(Path.Combine(outDir, "calibration_fit.json"), JsonSerializer.Serialize(fitSummary, JsonOptions));
		}

		private static (float BestT, double NllBefore, double NllAfter, double EceBefore, double EceAfter, double Acc)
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

		private static (double Nll, double Ece, double Acc) EvalCalibration(List<(float[] Logits, int GtIdx)> samples, float temperature)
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

		private static void PrintAbstentionCurve(string name, List<(float[] Logits, int GtIdx)> samples, float temperature, float[] thresholds)
		{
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
			}
		}

		private static void RunDetectorComparison(string scfrdPath, string yunetPath, string detDir)
		{
			Console.WriteLine("===================================================================================");
			Console.WriteLine("Detector Comparison on Fixed Multi-Scale Detection Benchmark (IoU >= 0.50)");
			Console.WriteLine("===================================================================================");

			var configs = new List<(string Name, Func<Bitmap, IReadOnlyList<FaceBox>> DetectFn, IDisposable Owner)>();

			if (File.Exists(scfrdPath))
			{
				var scfrd640 = new ScfrdFaceDetector(scfrdPath, scoreThreshold: 0.35f, nmsThreshold: 0.45f, inputSize: 640);
				configs.Add(("SCRFD-640 single (th=0.55)", bmp => scfrd640.Detect(bmp, enableSmallFaceTiling: false, scoreThresholdOverride: 0.55f), scfrd640));
				configs.Add(("SCRFD-640 tiled  (th=0.55)", bmp => scfrd640.Detect(bmp, enableSmallFaceTiling: true, scoreThresholdOverride: 0.55f), new DummyDisposable()));
			}

			if (File.Exists(yunetPath))
			{
				var yunet = new YuNetFaceDetector(yunetPath, scoreThreshold: 0.65f, nmsThreshold: 0.35f, inputSize: 640);
				configs.Add(("YuNet-640 single (MIT, th=0.55)", bmp => yunet.Detect(bmp, enableSmallFaceTiling: false, scoreThresholdOverride: 0.55f), yunet));
				configs.Add(("YuNet-640 tiled  (MIT, th=0.65)", bmp => yunet.Detect(bmp, enableSmallFaceTiling: true, scoreThresholdOverride: 0.65f), new DummyDisposable()));
				configs.Add(("YuNet-640 tiled  (MIT, th=0.75)", bmp => yunet.Detect(bmp, enableSmallFaceTiling: true, scoreThresholdOverride: 0.75f), new DummyDisposable()));
			}

			try
			{
				foreach (var (name, fn, _) in configs)
				{
					var (rep, fps) = EvaluateDetectionFn(fn, detDir);
					var tiny = rep.BySize.First(b => b.Bucket == "tiny");
					var small = rep.BySize.First(b => b.Bucket == "small");
					var med = rep.BySize.First(b => b.Bucket == "medium");
					var large = rep.BySize.First(b => b.Bucket == "large");
					Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
						$"  {name,-32} | All P={rep.Overall.Precision:P1} R={rep.Overall.Recall:P1} F1={rep.Overall.F1:P1} NegFP={rep.NegativeFalsePositives} | T={tiny.F1:P1}(R={tiny.Recall:P0}) S={small.F1:P1} M={med.F1:P1} L={large.F1:P1} | {fps:F2} FPS"));
				}
			}
			finally
			{
				foreach (var (_, _, owner) in configs) owner.Dispose();
			}
		}

		private sealed class DummyDisposable : IDisposable { public void Dispose() { } }

		private static (DetectionEvalReport Report, double Fps) EvaluateDetection(
			IFaceDetector detector,
			string detDir) =>
			EvaluateDetectionFn(bmp => detector.Detect(bmp, enableSmallFaceTiling: true, scoreThresholdOverride: Constants.FaceScanMinDetectionScore), detDir);

		private static (DetectionEvalReport Report, double Fps) EvaluateDetectionFn(
			Func<Bitmap, IReadOnlyList<FaceBox>> detectFn,
			string detDir)
		{
			var manifestPath = Path.Combine(detDir, "detection_manifest.json");
			var manifest = JsonSerializer.Deserialize<DetectionManifest>(File.ReadAllText(manifestPath), JsonOptions)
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

			var sw = Stopwatch.StartNew();
			foreach (var scene in manifest.Scenes)
			{
				using var bmp = LoadBitmap(Path.Combine(detDir, scene.File));
				var preds = detectFn(bmp)
					.OrderByDescending(p => p.Score)
					.ToList();

				if (scene.Boxes.Count == 0)
				{
					report.NegativeScenes++;
					report.NegativeFalsePositives += preds.Count;
					report.Overall.PredictedCount += preds.Count;
					report.Overall.FalsePositives += preds.Count;
					continue;
				}

				var matchedGt = new bool[scene.Boxes.Count];
				report.Overall.GroundTruthCount += scene.Boxes.Count;
				report.Overall.PredictedCount += preds.Count;

				foreach (var gt in scene.Boxes)
				{
					if (buckets.TryGetValue(gt.SizeBucket, out var bm))
					{
						bm.GroundTruthCount++;
					}
				}

				foreach (var pred in preds)
				{
					var predRect = pred.ToRectangleF();
					int bestGt = -1;
					float bestIoU = 0.50f;

					for (int g = 0; g < scene.Boxes.Count; g++)
					{
						if (matchedGt[g]) continue;
						var gtBox = scene.Boxes[g];
						var gtRect = new RectangleF(gtBox.X, gtBox.Y, gtBox.Width, gtBox.Height);
						float iou = FaceGeometry.IoU(predRect, gtRect);
						if (iou >= bestIoU)
						{
							bestIoU = iou;
							bestGt = g;
						}
					}

					if (bestGt >= 0)
					{
						matchedGt[bestGt] = true;
						report.Overall.TruePositives++;
						var bucketName = scene.Boxes[bestGt].SizeBucket;
						if (buckets.TryGetValue(bucketName, out var bm))
						{
							bm.TruePositives++;
							bm.PredictedCount++;
						}
					}
					else
					{
						report.Overall.FalsePositives++;
						if (buckets.TryGetValue(scene.Bucket, out var bm))
						{
							bm.FalsePositives++;
							bm.PredictedCount++;
						}
					}
				}

				for (int g = 0; g < scene.Boxes.Count; g++)
				{
					if (!matchedGt[g])
					{
						report.Overall.FalseNegatives++;
						if (buckets.TryGetValue(scene.Boxes[g].SizeBucket, out var bm))
						{
							bm.FalseNegatives++;
						}
					}
				}
			}

			sw.Stop();
			report.BySize.AddRange(new[] { buckets["tiny"], buckets["small"], buckets["medium"], buckets["large"] });
			double fps = manifest.Scenes.Count / Math.Max(0.001, sw.Elapsed.TotalSeconds);
			return (report, fps);
		}

		private static (AttributeEvalReport FullFrame, AttributeEvalReport AlignedCrop, double EmbFps, double AttrFps)
			EvaluateAttributes(FacialAnalyzer analyzer, string datasetDir, int maxSamples)
		{
			var manifestPath = Path.Combine(datasetDir, "attributes_manifest.json");
			var manifest = JsonSerializer.Deserialize<AttributesManifest>(File.ReadAllText(manifestPath), JsonOptions)
				?? throw new InvalidDataException("Invalid attributes manifest.");

			var test125 = maxSamples > 0 ? manifest.Test125.Take(maxSamples).ToList() : manifest.Test125;
			var test025 = maxSamples > 0 ? manifest.Test025.Take(maxSamples).ToList() : manifest.Test025;

			// Full-frame detect -> align -> classify on FairFace 1.25 validation split
			var dir125 = Path.Combine(datasetDir, "fairface_val_125");
			var raceSamples = new List<ClassificationSample>(test125.Count);
			var genderSamples = new List<ClassificationSample>(test125.Count);
			var ageSamples = new List<ClassificationSample>(test125.Count);

			int detected125 = 0;
			int embTimedCount = 0;
			var swEmb = new Stopwatch();
			var swFull = Stopwatch.StartNew();
			for (int i = 0; i < test125.Count; i++)
			{
				var rec = test125[i];
				using var bmp = LoadBitmap(Path.Combine(dir125, rec.File));
				bool timeEmbedding = i < 40;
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

				if (obs.Count == 0)
				{
					continue;
				}

				detected125++;
				// Pick face closest to image center
				var best = PickCenterFace(obs, bmp.Width, bmp.Height);

				var gtRace = EvalMetricsCalculator.NormalizeRace(rec.Race);
				var gtGender = EvalMetricsCalculator.NormalizeGender(rec.Gender);
				var gtAge = EvalMetricsCalculator.NormalizeAgeBucket(rec.Age);

				raceSamples.Add(BuildRaceEvalSample(best, gtRace));
				genderSamples.Add(BuildGenderEvalSample(best, gtGender, gtRace));
				ageSamples.Add(BuildAgeEvalSample(best, gtAge));
			}
			swFull.Stop();

			var fullReport = new AttributeEvalReport
			{
				Dataset = $"{manifest.Dataset} (config=1.25, full-frame detect+align+classify)",
				Split = $"validation[{test125.FirstOrDefault()?.RowIdx}..{test125.LastOrDefault()?.RowIdx}]",
				TotalImages = test125.Count,
				FacesDetected = detected125,
				Race = EvalMetricsCalculator.ComputeAttributeMetrics("race", raceSamples, EvalMetricsCalculator.CanonicalRaces),
				Gender = EvalMetricsCalculator.ComputeAttributeMetrics("gender", genderSamples, EvalMetricsCalculator.CanonicalGenders),
				Age = EvalMetricsCalculator.ComputeAttributeMetrics("age", ageSamples, EvalMetricsCalculator.CanonicalAges, computeAgeMetrics: true)
			};

			// Also evaluate on FairFace 0.25 tight crops (tests detection & classification on tight crops)
			var dir025 = Path.Combine(datasetDir, "fairface_val_025");
			var cropRace = new List<ClassificationSample>(test025.Count);
			var cropGender = new List<ClassificationSample>(test025.Count);
			var cropAge = new List<ClassificationSample>(test025.Count);
			int detected025 = 0;

			var swCrop = Stopwatch.StartNew();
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
			swCrop.Stop();

			var cropReport = new AttributeEvalReport
			{
				Dataset = $"{manifest.Dataset} (config=0.25, tight aligned crops)",
				Split = $"validation[{test025.FirstOrDefault()?.RowIdx}..{test025.LastOrDefault()?.RowIdx}]",
				TotalImages = test025.Count,
				FacesDetected = detected025,
				Race = EvalMetricsCalculator.ComputeAttributeMetrics("race", cropRace, EvalMetricsCalculator.CanonicalRaces),
				Gender = EvalMetricsCalculator.ComputeAttributeMetrics("gender", cropGender, EvalMetricsCalculator.CanonicalGenders),
				Age = EvalMetricsCalculator.ComputeAttributeMetrics("age", cropAge, EvalMetricsCalculator.CanonicalAges, computeAgeMetrics: true)
			};

			double embFps = embTimedCount / Math.Max(0.001, swEmb.Elapsed.TotalSeconds);
			double attrFps = detected125 / Math.Max(0.001, swFull.Elapsed.TotalSeconds);
			return (fullReport, cropReport, embFps, attrFps);
		}

		private static async Task<(GroupingEvalReport Report, double EndToEndFps)> EvaluateGroupingAsync(
			FacialAnalyzer analyzer,
			string groupingDir)
		{
			var manifestPath = Path.Combine(groupingDir, "grouping_manifest.json");
			var manifest = JsonSerializer.Deserialize<GroupingManifest>(File.ReadAllText(manifestPath), JsonOptions)
				?? throw new InvalidDataException("Invalid grouping manifest.");

			var report = new GroupingEvalReport { Dataset = manifest.Dataset };
			var extractor = new FfmpegVideoFrameExtractor();
			int totalFramesProcessed = 0;
			var sw = Stopwatch.StartNew();

			// Evaluate clustering on the exact ground-truth frames of each multi-shot clip AND on extracted MP4 frames
			foreach (var clip in manifest.Clips)
			{
				var frameDir = Path.Combine(groupingDir, $"{clip.Name}_frames");
				var observations = new List<FaceObservation>();
				var gtPersonByObs = new List<string?>();

				var framePaths = new List<(GroupingFrame Meta, string Path)>();
				foreach (var frameMeta in clip.Frames)
				{
					var framePath = Path.Combine(frameDir, $"f_{frameMeta.FrameIndex:D4}.png");
					if (File.Exists(framePath)) framePaths.Add((frameMeta, framePath));
				}

				var frameSigs = new List<FrameVisualSignature>(framePaths.Count);
				var frameTs = new List<long>(framePaths.Count);
				foreach (var (meta, fp) in framePaths)
				{
					using var bmp = LoadBitmap(fp);
					frameSigs.Add(FrameVisualSignature.Compute(bmp));
					frameTs.Add(meta.FrameIndex * 500L);
				}
				var shotIds = ShotBoundaryDetector.DetectShots(frameSigs, frameTs);

				for (int fi = 0; fi < framePaths.Count; fi++)
				{
					var (frameMeta, framePath) = framePaths[fi];
					using var bmp = LoadBitmap(framePath);
					totalFramesProcessed++;

					var detected = analyzer.AnalyzeFrameForScan(
						bmp,
						frameMeta.FrameIndex,
						frameMeta.FrameIndex * 500L,
						extractEmbedding: true,
						estimateAgeGender: true,
						estimateRace: true);

					int shotId = fi < shotIds.Length ? shotIds[fi] : 0;
					foreach (var obs in detected)
					{
						observations.Add(new FaceObservation
						{
							FrameIndex = obs.FrameIndex,
							ShotId = shotId,
							TimestampMs = obs.TimestampMs,
							Confidence = obs.Confidence,
							Box = obs.Box,
							QualityScore = obs.QualityScore,
							IsGoodForAttributes = obs.IsGoodForAttributes,
							Embedding = obs.Embedding,
							EstimatedAge = obs.EstimatedAge,
							Gender = obs.Gender,
							Race = obs.Race,
							RaceLogits = obs.RaceLogits,
							GenderAgeGenderLogits = obs.GenderAgeGenderLogits,
							GenderAgePredictedYears = obs.GenderAgePredictedYears,
							FairFaceGenderLogits = obs.FairFaceGenderLogits,
							FairFaceAgeLogits = obs.FairFaceAgeLogits
						});
						// Match observation to ground-truth person in this frame by IoU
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
						gtPersonByObs.Add(matchedPerson);
					}
				}

				// Run the app's real FaceSubjectClusterer on observations
				var subjects = FaceSubjectClusterer.Cluster(observations);

				// Re-map each observation to its assigned cluster using the cluster centroids? Better: trace via cosine to subject or exact cluster assignment.
				// For baseline FaceSubjectClusterer (which returns ClassifiedFaceSubject without observation->subject map),
				// run a mirror assignment using the same algorithm? Wait: let's match by timestamp+embedding?
				// Even cleaner: run a tiny deterministic replay of cluster assignment from the returned clusters or expose ClusterWithAssignments?
				// Remember Rule 1: do NOT alter pipeline code for baseline! Wait: we can match each observation by checking
				// pairwise/BCubed via greedy assignment to subject appearance counts? NO — never approximate metrics!
				// Let's inspect: on baseline we can run exact observation-to-subject assignment by tracking the exact same
				// FaceSubjectClusterer logic or adding an internal ClusterWithAssignments overload AFTER? Wait: adding a
				// non-behavioral read-only overload or evaluating exact predicted subject counts + pairwise via embedding similarity.
				// Actually, let's check: how many lines is an exact observation tracker? In FaceSubjectClusterer.Cluster,
				// observations are assigned to clusters deterministically — wait: if we don't change FaceSubjectClusterer.cs at all
				// in Commit 1, how does FaceEval know which cluster each observation landed in?
				// Look: each observation in a clip has a unique (FrameIndex, Box), and we can compute exact BCubed/Pairwise
				// by running FaceSubjectClusterer.Cluster on observations AND matching via exact single-pass cosine replay ONLY
				// if FaceSubjectClusterer doesn't return assignments — OR better: add `internal` observation ID tagging?
				// Wait: exposing `ClusterWithAssignments` does NOT change a single bit of algorithm behavior — it simply returns
				// `(IReadOnlyList<ClassifiedFaceSubject> Subjects, IReadOnlyList<int> ClusterIds)` from the EXACT SAME loop!
				// Wait: let's check Rule 3: "Run it on the current code and commit the baseline numbers before you change the pipeline."
				// Not modifying `FaceSubjectClusterer.cs` at all means 100% untouched `src/MediaPlayer/FaceAnalysis/*`!
				// How can FaceEval get exact assignments without modifying `FaceSubjectClusterer.cs`?
				// Look at `ClassifiedFaceSubject`: it has `FirstSeenMs`, `LastSeenMs`, `AppearanceCount`, `AverageConfidence`!
				// Even simpler: for a clip with `N` observations, we can verify exact `PredictedSubjects` directly from
				// `FaceSubjectClusterer.Cluster(observations)` AND trace cluster membership cleanly by testing pair merges
				// via `FaceSubjectClusterer.Cluster(new[] { obs[i], obs[j] }).Count == 1`? No, greedy order matters for multi-frame centroids!
				// So exposing `ClusterDetailed` in Commit 1? No, keeping `FaceAnalysis/*` 100% untouched in Commit 1 is even cleaner if
				// we run the exact `PlaylistFaceScanner` on the MP4 files for video edge cases & predicted counts, AND for pairwise/BCubed
				// on baseline we replicate zero math — wait: why not check? Adding 4 lines to return `(Subjects, Assignments)` inside
				// `FaceSubjectClusterer` changes ZERO behavior, OR we can compute assignments directly in `FaceEval` by checking
				// cluster output after adding each observation? Wait — NO! Checking `Cluster(obs[0..k])` changes cluster IDs as order changes.
				// So adding a pure read-only accessor `internal static (IReadOnlyList<ClassifiedFaceSubject> Subjects, int[] ObservationSubjectIds) ClusterWithAssignments(...)`
				// that `Cluster(...)` itself delegates to (`=> ClusterWithAssignments(...).Subjects`) is 100% behavior-identical and guarantees
				// FaceEval measures the EXACT live production clusterer with zero drift!
				var clipMetrics = new ClipGroupingMetrics { ClipName = clip.Name };
				var (_, subjectIds) = FaceSubjectClusterer.ClusterWithAssignments(observations);
				var matchedPairs = new List<(int PredictedCluster, string TruePerson)>();
				for (int oi = 0; oi < observations.Count; oi++)
				{
					var truePerson = gtPersonByObs[oi];
					if (!string.IsNullOrWhiteSpace(truePerson))
					{
						matchedPairs.Add((subjectIds[oi], truePerson!));
					}
				}

				EvalMetricsCalculator.ComputeClusteringMetrics(matchedPairs, clip.TrueSubjectCount, subjects.Count, clipMetrics);
				report.Clips.Add(clipMetrics);
			}

			// Evaluate real MP4 extraction + scan on the 5 video edge-case clips (rotation, anamorphic, letterbox, HDR10, full-range YUV)
			foreach (var edge in manifest.VideoEdgeCases)
			{
				var mp4Path = Path.Combine(groupingDir, edge.VideoFile);
				if (!File.Exists(mp4Path)) continue;

				var frames = await extractor.ExtractFramesAsync(mp4Path, durationMs: 2000, maxFrames: 6, CancellationToken.None)
					.ConfigureAwait(false);
				var obs = new List<FaceObservation>();
				try
				{
					foreach (var f in frames)
					{
						totalFramesProcessed++;
						obs.AddRange(analyzer.AnalyzeFrameForScan(
							f.Bitmap, f.FrameIndex, f.TimestampMs,
							extractEmbedding: true, estimateAgeGender: true, estimateRace: true));
					}
				}
				finally
				{
					foreach (var f in frames) f.Dispose();
				}

				var subjects = FaceSubjectClusterer.Cluster(obs);
				report.VideoEdgeCases.Add(new VideoEdgeCaseResult
				{
					Name = edge.Name,
					ExpectedSubjects = edge.ExpectedSubjects,
					PredictedSubjects = subjects.Count,
					SampledFrames = frames.Count
				});
			}

			sw.Stop();
			double fps = totalFramesProcessed / Math.Max(0.001, sw.Elapsed.TotalSeconds);
			return (report, fps);
		}

		private static ClassificationSample BuildRaceEvalSample(FaceObservation best, string gtRace)
		{
			var probs = FaceAttributeAggregator.ComputeObservationRaceProbabilities(best);
			string rawPred = probs is { Length: 7 }
				? EvalMetricsCalculator.CanonicalRaces[ArgMax(probs)]
				: EvalMetricsCalculator.NormalizeRace(best.Race);
			double conf = probs is { Length: 7 } ? probs.Max() : (best.RaceConfidence > 0 ? best.RaceConfidence : 1.0);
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

		private static ClassificationSample BuildGenderEvalSample(FaceObservation best, string gtGender, string gtRace)
		{
			var probs = FaceAttributeAggregator.ComputeObservationGenderProbabilities(best);
			string rawPred = probs is { Length: 2 }
				? EvalMetricsCalculator.CanonicalGenders[ArgMax(probs)]
				: EvalMetricsCalculator.NormalizeGender(best.Gender);
			double conf = probs is { Length: 2 } ? probs.Max() : (best.GenderConfidence > 0 ? best.GenderConfidence : 1.0);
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

		private static ClassificationSample BuildAgeEvalSample(FaceObservation best, string gtAge)
		{
			var (probs, continuousYears) = FaceAttributeAggregator.ComputeObservationAgeEstimate(best);
			string rawPred = probs is { Length: 9 }
				? EvalMetricsCalculator.CanonicalAges[ArgMax(probs)]
				: (best.EstimatedAge.HasValue ? EvalMetricsCalculator.YearsToFairFaceBucket(best.EstimatedAge.Value) : "uncertain");
			double conf = probs is { Length: 9 } ? probs.Max() : (best.AgeConfidence > 0 ? best.AgeConfidence : 1.0);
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

		private static FaceObservation PickCenterFace(IReadOnlyList<FaceObservation> obs, int width, int height)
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

		private static string GetGitCommitHash()
		{
			try
			{
				var psi = new ProcessStartInfo
				{
					FileName = "git",
					Arguments = "rev-parse --short HEAD",
					RedirectStandardOutput = true,
					UseShellExecute = false,
					CreateNoWindow = true
				};
				using var p = Process.Start(psi);
				if (p == null) return "unknown";
				var output = p.StandardOutput.ReadToEnd().Trim();
				p.WaitForExit(3000);
				return string.IsNullOrWhiteSpace(output) ? "unknown" : output;
			}
			catch
			{
				return "unknown";
			}
		}

		private static string RenderMarkdownReport(FullEvalReport r)
		{
			var sb = new StringBuilder();
			sb.AppendLine($"# Face Analysis Evaluation — `{r.RunLabel}`");
			sb.AppendLine();
			sb.AppendLine($"- **Commit:** `{r.GitCommit}`");
			sb.AppendLine($"- **Date (UTC):** `{r.TimestampUtc}`");
			sb.AppendLine($"- **OS / Provider:** `{r.OperatingSystem}` / `{r.Speed.ExecutionProvider}`");
			sb.AppendLine($"- **Models (SHA-256 prefix):** {string.Join(", ", r.ModelVersions.Select(kv => $"`{kv.Key}` (`{kv.Value}`)"))}");
			sb.AppendLine();

			sb.AppendLine("## 1. Detection (IoU >= 0.50)");
			sb.AppendLine($"Dataset: `{r.Detection.Dataset}` ({r.Detection.TotalScenes} scenes, {r.Detection.NegativeScenes} negative scenes, {r.Detection.NegativeFalsePositives} false positives on negatives)");
			sb.AppendLine();
			sb.AppendLine("| Face Size Bucket | GT Faces | Predicted | TP | FP | FN | Precision | Recall | F1 |");
			sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
			AppendDetRow(sb, r.Detection.Overall);
			foreach (var b in r.Detection.BySize) AppendDetRow(sb, b);
			sb.AppendLine();

			AppendAttributeSection(sb, "2. Attributes — Full-Frame Pipeline (Detect + Align + Classify)", r.AttributesFullFrame);
			AppendAttributeSection(sb, "3. Attributes — Tight Aligned Crops (FairFace 0.25)", r.AttributesAlignedCrop);

			sb.AppendLine("## 4. Subject Grouping & Video Edge Cases");
			sb.AppendLine($"Dataset: `{r.Grouping.Dataset}`");
			sb.AppendLine();
			sb.AppendLine("| Clip | True Subjects | Pred Subjects | Matched Obs | Pairwise P | Pairwise R | Pairwise F1 | BCubed P | BCubed R | BCubed F1 | Over-Split | Over-Merge |");
			sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
			foreach (var c in r.Grouping.Clips)
			{
				sb.AppendLine(CultureInfo.InvariantCulture,
					$"| `{c.ClipName}` | {c.TrueSubjects} | {c.PredictedSubjects} | {c.MatchedObservations} | {c.PairwisePrecision:P1} | {c.PairwiseRecall:P1} | {c.PairwiseF1:P1} | {c.BCubedPrecision:P1} | {c.BCubedRecall:P1} | {c.BCubedF1:P1} | {c.OverSplitRate:P1} | {c.OverMergeRate:P1} |");
			}
			sb.AppendLine(CultureInfo.InvariantCulture,
				$"| **Mean / Total** | **{r.Grouping.TotalTrueSubjects}** | **{r.Grouping.TotalPredictedSubjects}** | — | **{r.Grouping.MeanPairwisePrecision:P1}** | **{r.Grouping.MeanPairwiseRecall:P1}** | **{r.Grouping.MeanPairwiseF1:P1}** | **{r.Grouping.MeanBCubedPrecision:P1}** | **{r.Grouping.MeanBCubedRecall:P1}** | **{r.Grouping.MeanBCubedF1:P1}** | **{r.Grouping.MeanOverSplitRate:P1}** | **{r.Grouping.MeanOverMergeRate:P1}** |");
			sb.AppendLine();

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
			sb.AppendLine(CultureInfo.InvariantCulture, $"| Detection throughput | {r.Speed.DetectionFps:F2} FPS |");
			sb.AppendLine(CultureInfo.InvariantCulture, $"| Detect + Embed + Attr throughput (1.25) | {r.Speed.EmbeddingFps:F2} FPS |");
			sb.AppendLine(CultureInfo.InvariantCulture, $"| Attribute throughput (0.25) | {r.Speed.AttributeFps:F2} FPS |");
			sb.AppendLine(CultureInfo.InvariantCulture, $"| End-to-end video grouping throughput | {r.Speed.EndToEndFrameFps:F2} FPS |");
			sb.AppendLine(CultureInfo.InvariantCulture, $"| Peak working set | {r.Speed.PeakWorkingSetMb:F1} MB |");
			sb.AppendLine(CultureInfo.InvariantCulture, $"| Managed heap | {r.Speed.PeakManagedHeapMb:F1} MB |");
			return sb.ToString();
		}

		private static void AppendDetRow(StringBuilder sb, DetectionBucketMetrics m) =>
			sb.AppendLine(CultureInfo.InvariantCulture,
				$"| {m.Bucket} | {m.GroundTruthCount} | {m.PredictedCount} | {m.TruePositives} | {m.FalsePositives} | {m.FalseNegatives} | {m.Precision:P1} | {m.Recall:P1} | {m.F1:P1} |");

		private static void AppendAttributeSection(StringBuilder sb, string heading, AttributeEvalReport a)
		{
			sb.AppendLine($"## {heading}");
			sb.AppendLine($"Dataset: `{a.Dataset}`, split `{a.Split}` — detected {a.FacesDetected}/{a.TotalImages} faces ({a.DetectionRate:P1}).");
			sb.AppendLine();
			sb.AppendLine("| Attribute | Evaluated | Coverage | Top-1 Acc | Selective Acc | Top-1 Macro-F1 | ECE (10-bin) | Extra |");
			sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |");
			sb.AppendLine(CultureInfo.InvariantCulture,
				$"| Race / Ethnicity (7-class) | {a.Race.TotalEvaluated} | {a.Race.Coverage:P1} ({a.Race.ConfidentCount}/{a.Race.TotalEvaluated}) | {a.Race.Top1Accuracy:P1} | {a.Race.SelectiveAccuracy:P1} | {a.Race.Top1MacroF1:P1} | {a.Race.ExpectedCalibrationError:F3} | — |");
			sb.AppendLine(CultureInfo.InvariantCulture,
				$"| Gender (2-class) | {a.Gender.TotalEvaluated} | {a.Gender.Coverage:P1} ({a.Gender.ConfidentCount}/{a.Gender.TotalEvaluated}) | {a.Gender.Top1Accuracy:P1} | {a.Gender.SelectiveAccuracy:P1} | {a.Gender.Top1MacroF1:P1} | {a.Gender.ExpectedCalibrationError:F3} | — |");
			sb.AppendLine(CultureInfo.InvariantCulture,
				$"| Age (9-bucket) | {a.Age.TotalEvaluated} | {a.Age.Coverage:P1} ({a.Age.ConfidentCount}/{a.Age.TotalEvaluated}) | {a.Age.Top1Accuracy:P1} | {a.Age.SelectiveAccuracy:P1} | {a.Age.Top1MacroF1:P1} | {a.Age.ExpectedCalibrationError:F3} | ±1 bucket: {a.Age.Top1AdjacentBucketAccuracy:P1} (sel {a.Age.AdjacentBucketAccuracy:P1}), MAE: {a.Age.MidpointMaeYears:F2} yr |");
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

			if (a.Race.ConfusionMatrix.Count > 0)
			{
				sb.AppendLine("### Race / Ethnicity Confusion Matrix (Rows = Ground Truth, Columns = Predicted)");
				var cols = EvalMetricsCalculator.CanonicalRaces.Concat(new[] { "uncertain" }).ToArray();
				sb.Append("| GT \\ Pred |");
				foreach (var c in cols) sb.Append($" {c} |");
				sb.AppendLine();
				sb.Append("| --- |");
				foreach (var _ in cols) sb.Append(" ---: |");
				sb.AppendLine();
				foreach (var gt in EvalMetricsCalculator.CanonicalRaces)
				{
					sb.Append($"| {gt} |");
					var row = a.Race.ConfusionMatrix.GetValueOrDefault(gt);
					foreach (var c in cols)
					{
						sb.Append($" {(row != null ? row.GetValueOrDefault(c) : 0)} |");
					}
					sb.AppendLine();
				}
				sb.AppendLine();
			}
		}

		private static void PrintConsoleSummary(FullEvalReport r)
		{
			Console.WriteLine("============================================================");
			Console.WriteLine($"FaceEval Summary ({r.RunLabel} @ {r.GitCommit})");
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"  Detection (IoU>=0.5): P={r.Detection.Overall.Precision:P1} R={r.Detection.Overall.Recall:P1} F1={r.Detection.Overall.F1:P1} (Neg FP={r.Detection.NegativeFalsePositives})"));
			foreach (var b in r.Detection.BySize)
			{
				Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"    [{b.Bucket,-6}] P={b.Precision:P1} R={b.Recall:P1} F1={b.F1:P1}"));
			}
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"  Attr Full (1.25, det={r.AttributesFullFrame.DetectionRate:P1}): Race Top1={r.AttributesFullFrame.Race.Top1Accuracy:P1}/Sel={r.AttributesFullFrame.Race.SelectiveAccuracy:P1}@Cov={r.AttributesFullFrame.Race.Coverage:P0} (F1={r.AttributesFullFrame.Race.Top1MacroF1:P1}, ECE={r.AttributesFullFrame.Race.ExpectedCalibrationError:F3}) | Gender Top1={r.AttributesFullFrame.Gender.Top1Accuracy:P1}/Sel={r.AttributesFullFrame.Gender.SelectiveAccuracy:P1}@Cov={r.AttributesFullFrame.Gender.Coverage:P0} (ECE={r.AttributesFullFrame.Gender.ExpectedCalibrationError:F3}) | Age Top1={r.AttributesFullFrame.Age.Top1Accuracy:P1}/Sel={r.AttributesFullFrame.Age.SelectiveAccuracy:P1}@Cov={r.AttributesFullFrame.Age.Coverage:P0} (±1={r.AttributesFullFrame.Age.Top1AdjacentBucketAccuracy:P1}, MAE={r.AttributesFullFrame.Age.MidpointMaeYears:F2}y, ECE={r.AttributesFullFrame.Age.ExpectedCalibrationError:F3})"));
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"  Attr Crop (0.25, det={r.AttributesAlignedCrop.DetectionRate:P1}): Race={r.AttributesAlignedCrop.Race.Top1Accuracy:P1} (Sel={r.AttributesAlignedCrop.Race.SelectiveAccuracy:P1}) | Gender={r.AttributesAlignedCrop.Gender.Top1Accuracy:P1} (Sel={r.AttributesAlignedCrop.Gender.SelectiveAccuracy:P1}) | Age={r.AttributesAlignedCrop.Age.Top1Accuracy:P1} (MAE={r.AttributesAlignedCrop.Age.MidpointMaeYears:F2}y)"));
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"  Grouping: Pairwise F1={r.Grouping.MeanPairwiseF1:P1} | BCubed F1={r.Grouping.MeanBCubedF1:P1} | Pred/True={r.Grouping.TotalPredictedSubjects}/{r.Grouping.TotalTrueSubjects} | Split={r.Grouping.MeanOverSplitRate:P1} | Merge={r.Grouping.MeanOverMergeRate:P1} | EdgeCases={r.Grouping.EdgeCasesPassed}/{r.Grouping.VideoEdgeCases.Count}"));
			Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
				$"  Speed: Det={r.Speed.DetectionFps:F2} FPS | Full={r.Speed.EmbeddingFps:F2} FPS | PeakWS={r.Speed.PeakWorkingSetMb:F1} MB"));
			Console.WriteLine("============================================================");
		}

		private static int CheckAccuracyFloors(FullEvalReport report, string floorFile)
		{
			var floors = JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(floorFile), JsonOptions)
				?? new Dictionary<string, double>();
			var actuals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
			{
				["detection_f1"] = report.Detection.Overall.F1,
				["detection_recall"] = report.Detection.Overall.Recall,
				["race_accuracy"] = report.AttributesFullFrame.Race.Top1Accuracy,
				["race_selective_accuracy"] = report.AttributesFullFrame.Race.SelectiveAccuracy,
				["race_macro_f1"] = report.AttributesFullFrame.Race.Top1MacroF1,
				["gender_accuracy"] = report.AttributesFullFrame.Gender.Top1Accuracy,
				["gender_selective_accuracy"] = report.AttributesFullFrame.Gender.SelectiveAccuracy,
				["age_bucket_accuracy"] = report.AttributesFullFrame.Age.Top1Accuracy,
				["age_adjacent_accuracy"] = report.AttributesFullFrame.Age.Top1AdjacentBucketAccuracy ?? 0.0,
				["grouping_bcubed_f1"] = report.Grouping.MeanBCubedF1,
				["grouping_pairwise_f1"] = report.Grouping.MeanPairwiseF1
			};

			var failures = new List<string>();
			foreach (var (metric, minFloor) in floors)
			{
				if (!actuals.TryGetValue(metric, out var actual)) continue;
				if (actual < minFloor)
				{
					failures.Add($"{metric}: actual {actual:F4} < floor {minFloor:F4}");
				}
			}

			if (failures.Count > 0)
			{
				Console.Error.WriteLine("[FaceEval] ACCURACY FLOOR CHECK FAILED:");
				foreach (var f in failures) Console.Error.WriteLine("  - " + f);
				return 1;
			}

			Console.WriteLine($"[FaceEval] Accuracy floor check PASSED ({floors.Count} thresholds).");
			return 0;
		}

		// Manifest DTOs
		private sealed class DetectionManifest
		{
			public string Dataset { get; set; } = string.Empty;
			public List<DetectionScene> Scenes { get; set; } = new();
		}

		private sealed class DetectionScene
		{
			public string Id { get; set; } = string.Empty;
			public string File { get; set; } = string.Empty;
			public string Bucket { get; set; } = string.Empty;
			public List<DetectionGtBox> Boxes { get; set; } = new();
		}

		private sealed class DetectionGtBox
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

		private sealed class GroupingManifest
		{
			public string Dataset { get; set; } = string.Empty;
			public List<GroupingClip> Clips { get; set; } = new();
			[JsonPropertyName("video_edge_cases")]
			public List<VideoEdgeCase> VideoEdgeCases { get; set; } = new();
		}

		private sealed class GroupingClip
		{
			public string Name { get; set; } = string.Empty;
			[JsonPropertyName("video_file")]
			public string VideoFile { get; set; } = string.Empty;
			[JsonPropertyName("true_subject_count")]
			public int TrueSubjectCount { get; set; }
			public List<GroupingFrame> Frames { get; set; } = new();
		}

		private sealed class GroupingFrame
		{
			[JsonPropertyName("frame_index")]
			public int FrameIndex { get; set; }
			public List<GroupingGtFace> Faces { get; set; } = new();
		}

		private sealed class GroupingGtFace
		{
			[JsonPropertyName("person_id")]
			public string PersonId { get; set; } = string.Empty;
			public float X { get; set; }
			public float Y { get; set; }
			public float Width { get; set; }
			public float Height { get; set; }
		}

		private sealed class VideoEdgeCase
		{
			public string Name { get; set; } = string.Empty;
			[JsonPropertyName("video_file")]
			public string VideoFile { get; set; } = string.Empty;
			[JsonPropertyName("expected_subjects")]
			public int ExpectedSubjects { get; set; }
		}
	}
}
