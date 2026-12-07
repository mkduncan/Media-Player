# Decision Log

Architectural and model choices for Media Player, backed by measured data from `tools/FaceEval`.

---

## ADR-001: Adopt OpenCV YuNet (MIT) as Primary Face Detector Over SCRFD (`det_10g.onnx`)

- **Date:** 2026-12-06 *(superseded in part by ADR-007 for v1.3.0 timing methodology and recognition default)*
- **Status:** Accepted (`v1.2.0`; detector selection retained in `v1.3.0`)
- **Context:** In v1.1.0, face detection used InsightFace `buffalo_l` `det_10g.onnx` (16.9 MB, non-commercial license inside a 288 MB archive) fed raw unscaled frames. That ran slowly on CPU, emitted ONNX Runtime shape warnings on every frame, and forced users enabling plain face detection to download ~288 MB.
- **Experiment (historical v1.2.0 single-pass comparison; superseded by warm-median v1.3.0 `FaceEval` runs):** Evaluated SCRFD (`det_10g.onnx`) with reference 640×640 letterboxing, 2×2 overlapping small-face tiling, and 960×960 single-pass head-to-head against OpenCV Zoo's MIT-licensed **YuNet** (`face_detection_yunet_2023mar.onnx`, 233 KB, SHA-256 `8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4`, pinned in v1.3.0 to commit `48b10fa505aeb51fbd127fc60a5c660040e823b7`) on the synthetic 70-scene multi-scale detection set (`IoU >= 0.50`, 150 faces + 10 negative scenes, CPUExecutionProvider):
  - Single-pass YuNet-640 beat SCRFD-640 on overall F1 and small-face recall with `0` negative false positives while cutting plain-detection download size by >99% and moving detection to the MIT license.
  - Note: Single-run FPS values recorded during v1.2.0 exploration (and the previously quoted single-pass `9.87 FPS` figure, which measured isolated synthetic inference rather than the live playback loop) are retired in v1.3.0 in favor of warm multi-repetition median/min/max timing (`--speed-reps`) and logged live-loop throughput (see ADR-007).
- **Decision:** Keep **OpenCV YuNet (`face_detection_yunet_2023mar.onnx`)** as the default detector (`EnableSmallFaceTiling = false` with explicit `Constants.FaceLiveMinDetectionScore` for live playback; `2×2` overlapping tiling at `Constants.FaceScanMinDetectionScore` for offline playlist scanning), with `ScfrdFaceDetector` retained behind `IFaceDetector` as an automatic offline fallback when `det_10g.onnx` is cached without YuNet. Both detectors share `FacialAnalyzer.CreateOptimizedSessionOptions()` in v1.3.0.
- **Consequence:** Plain face detection downloads only 233 KB under the MIT license; combined with Apache-2.0 SFace in ADR-007, neither live detection nor playlist subject scanning requires InsightFace `buffalo_l`.

---

## ADR-002: Five-Point Similarity Alignment for FairFace (`224×224`, Empirical `DlibPadding025`)

- **Date:** 2026-12-06 *(updated 2026-12-07 in `v1.3.0` with empirical `padding = 0.25` template fit)*
- **Status:** Accepted (`v1.3.0`)
- **Context:** In v1.1.0, FairFace received unaligned bounding-box crops with 20% margin (`TryCrop(box, 0.20f)`). On the baseline evaluation, FairFace achieved 73.7% race accuracy on pre-aligned `0.25` crops but dropped to 64.3% (-9.4 pts) end-to-end on full-frame `1.25` images.
- **Experiment (`v1.3.0`, strictly on disjoint calibration splits — zero test-set access):**
  1. Fitted empirical 5-point YuNet landmark medians on `348` disjoint FairFace `calibration_025` chips (`docs/eval/v1.3.0-fairface-template-fit.json`), symmetrized around `x = 112.0` to `FaceAligner.FairFaceDlib025Reference224`: `(71.56, 67.89)`, `(152.44, 67.89)`, `(112.00, 115.03)`, `(78.18, 150.19)`, `(145.82, 150.19)`.
  2. Swept `ArcFaceScaled` vs `DlibPadding025` templates across zoom and vertical offset (`--tune-align`) on `calibration_125` (`699/700` detected): `DlibPadding025 (zoom = 1.00, offsetY = 0.0)` matched gender (`93.8%`) and race (`73.1%`) while improving exact age (`61.5% → 62.7%`) and ±1 bucket (`96.3% → 97.1%`) without extra zoom/offset tuning parameters.
  3. On held-out `test_125` (`docs/eval/v1.3.0.json`), full-frame eligible accuracy (`74.4%` race, `94.5%` gender, `59.5%` age, `4.75 yr` MAE) matched or exceeded pre-aligned `test_025` tight crops (`72.3%`, `93.9%`, `58.8%`, `4.84 yr`).
- **Decision:** Align all FairFace inputs via 5-point similarity transform to `FaceAligner.FairFaceDlib025Reference224` (`DefaultFairFaceTemplate = DlibPadding025`, `DefaultFairFaceZoom = 1.00`), pinned to `0.1 px` in `FacePreprocessingGoldenTests`, with a centered `1.45×` square-crop fallback when landmarks are absent.

---

## ADR-003: Adaptive Scene-Change Frame Sampling & Per-Face Quality Gating

- **Date:** 2026-12-06
- **Status:** Accepted
- **Context:** Fixed uniform low-rate sampling missed brief cutaways and wasted budget on identical frames during static shots, while blurry, dark, occluded, or profile frames corrupted subject attribute votes.
- **Decision:**
  1. Extract candidate frames with FFmpeg's `select='eq(n,0)+gt(scene,0.22)*gte(t-prev_selected_t,0.35)+gte(t-prev_selected_t,baseInterval)'` + `metadata=print:file=pts.txt` (falling back to uniform SDR extraction if unsupported), then thin candidates exceeding `MaxFramesPerVideo` with `AdaptiveFrameSelector` (prioritizing shot boundaries and motion while thinning static runs).
  2. Score every detected face with `FaceQualityScorer` (detector confidence, Laplacian focus variance, face pixel size, 5-landmark yaw/pitch/roll, exposure/contrast, and boundary/occlusion heuristics). Low-quality faces still participate in tracking and down-weighted embedding grouping, but are excluded from demographic attribute votes.

---

## ADR-004: Shot-Aware ByteTrack Tracklets, Average-Linkage Agglomerative Clustering, and Scoped Subjects

- **Date:** 2026-12-06
- **Status:** Accepted
- **Context:** In v1.1.0, `FaceSubjectClusterer` grouped single-frame detections greedily across the entire video without shot boundaries, spatial tracking, or quality weighting, producing 15 predicted subjects vs 12 ground-truth subjects on the 4-clip grouping benchmark (3 spurious splits/ghosts on `two_person_dialogue` and `challenging_five_subjects`).
- **Decision (updated in v1.3.0 — see ADR-007):**
  1. Partition sampled frames into shots with `ShotBoundaryDetector` (RGB histogram distance `>= 0.24`, luma motion diff `>= 0.22`, or adaptive timestamp gap `max(12 s, 2.5 × medianStep)` so sparse sampling intervals do not split identical scenes into 1-frame shots).
  2. Within each shot, associate consecutive burst detections into tracklets via two-stage matching (`FaceTrackletBuilder`): Stage 1 matches high-confidence detections (`conf >= 0.70`, `quality >= 0.30`) on `0.45 * IoU + 0.55 * cosine`; Stage 2 recovers low-confidence/blurry detections (`IoU >= 0.22`, `cosine >= 0.18`). Each tracklet receives a quality-weighted (`confidence * quality`), L2-normalized embedding.
  3. Cluster quality-gated core tracklets (`Members >= 2` or `maxQuality >= 0.30`) across shots via quality-weighted average-linkage agglomerative clustering (`threshold = 0.40`) followed by a stricter centroid consolidation pass (`threshold = 0.48`), replacing the v1.2.0 unweighted all-pairs minimum veto with a **quality-weighted 10th-percentile anti-chaining guard** (`>= 0.165` pass 1 / `>= 0.22` pass 2) and enforcing same-frame cannot-link. Attach remaining low-quality tracklets above `max(0.28, matchThreshold * 0.85)`, and require minimum evidence (`>= 2` detections or `>= 1` detection with `QualityScore >= 0.45`) before promoting a cluster to a subject.
  4. Order subjects stably by estimated screen time descending, then first appearance ascending, then observation count descending, then average confidence descending.
  5. Keep subjects scoped to one video by default (`FaceAnalysisLinkAcrossVideos = false`), persist user names, merges, DPAPI-encrypted embeddings, and structured attribute columns in `PlaylistDatabase` (`user_version = 3`) so edits survive re-scans without ordinal key reuse or `SampleCount` inflation, and provide one-click `Tools > Clear Face Data...` with `PRAGMA secure_delete = ON`, `VACUUM`, `PRAGMA wal_checkpoint(TRUNCATE)`, and `*.corrupt.*` cleanup.
- **Note on v1.2.0 synthetic grouping metric:** The v1.2.0 synthetic 4-clip grouping metric (`100.0%` Pairwise/BCubed F1 on matched observations for both v1.1.0 and v1.2.0) was saturated; v1.3.0 adds `--grouping-real` through the production `FfmpegVideoFrameExtractor` + `PlaylistFaceScanner` path with separate `UnmatchedDetections` tracking and 95% confidence intervals (see ADR-007).

---

## ADR-005: Temperature-Scaled Calibration, FairFace + `buffalo_l` Gender Ensemble, and Honest Abstention

- **Date:** 2026-12-06 *(re-fitted 2026-12-07 in `v1.3.0` on `DlibPadding025` alignment and quality-gated `calibration_125`)*
- **Status:** Accepted (`v1.3.0`)
- **Context:** In v1.1.0, `genderage.onnx` predicted gender and integer age without calibrated confidences, FairFace only used its race head, no uncertain estimates abstained, and age was reported as a single integer.
- **Experiment (`calibration_125`, `n = 616` quality-eligible faces from `validation[0..699]`, zero test-split access; committed in `docs/eval/v1.3.0-calibration-fit.json`):**
  1. Fitted NLL-minimizing temperature scaling per head:
     - FairFace race (`RaceTemperature = 1.20`)
     - FairFace gender (`FairFaceGenderTemperature = 1.10`)
     - InsightFace `genderage.onnx` gender (`GenderAgeGenderTemperature = 2.46`)
     - FairFace 9-bucket age (`FairFaceAgeTemperature = 1.06`)
  2. Dense-grid search over FairFace + `genderage.onnx` log-linear ensembles (`w ∈ [0, 1]`):
     - **Gender:** `0.78 * logP_FairFace + 0.22 * logP_GenderAge` (`GenderEnsembleTemperature = 0.80`) minimized calibration NLL and achieved **96.3%** selective accuracy (`94.5%` eligible top-1, `83.8%` E2E top-1, **ECE `0.018`**) on held-out `test_125`. **Kept.**
     - **Age:** FairFace 9-bucket alone (`best_age_fairface_weight = 1.00`) outperformed every blend with `genderage.onnx`. **Kept FairFace 9-bucket as primary age estimator with `genderage.onnx` as automatic fallback.**
  3. Tuned abstention thresholds on the `calibration_125` selective-accuracy vs coverage curves (`docs/eval/v1.3.0-calibration-fit.json`):
     - Race `>= 0.50` (`84.4%` cal coverage / `79.0%` selective acc; held-out `test_125`: `72.4%` E2E cov / `82.2%` selective acc, ECE `0.038`)
     - Gender ensemble `>= 0.70` (`94.2%` cal coverage / `96.4%` selective acc; held-out `test_125`: `84.7%` E2E cov / `96.3%` selective acc, ECE `0.018`)
     - Age `>= 0.45` (`91.6%` cal coverage / `64.9%` selective acc; held-out `test_125`: `81.0%` E2E cov / `61.3%` selective acc, ±1 `86.7%` E2E / `97.7%` eligible, MAE `4.75 yr`, ECE `0.043`)
- **Decision:** Use data-driven versioned label sets (`FaceModelLabelSet`, folded into `face_scan_hash` with `ScannerVersion = 3`), quality-weighted mean log-probability temporal pooling (`FaceAttributeAggregator`), pooled 9-bucket CDF age ranges (central 80% interval, confidence = interval probability mass), calibrated abstention emitting `"uncertain"`, and confident-by-default search supporting `uncertain`, `include:uncertain`, age ranges, and legacy label aliases (`SE Asian`, `Latino/Hispanic`).

---

## ADR-006: CPU Execution Provider Tuning, ONNX Face Batching, Fail-Closed Model Verification, and Partial Content Hashing

- **Date:** 2026-12-06
- **Status:** Accepted
- **Context:**
  1. `Microsoft.ML.OnnxRuntime` (CPU package, v1.32.0) is the sole ONNX Runtime package pinned in `Directory.Packages.props`. DirectML GPU acceleration (`Microsoft.ML.OnnxRuntime.DirectML`) is deferred until cross-vendor GPU driver parity and CI verification are available.
  2. Multi-face frames decoded the frame bitmap repeatedly across detector, quality scorer, alignment, and attribute models, and ran separate ONNX Runtime `Run()` calls per face.
  3. `FaceOnnxModelManager.IsVerifiedModel` previously returned `true` if a caller passed an unknown model filename not listed in `ExpectedSha256`.
  4. `PlaylistFaceScanner` previously hashed `(FullPath, Length, LastWriteTimeUtc)`, which caused needless re-scans whenever a video file was moved, renamed, or touched without altering its bytes.
- **Decision:**
  1. **Execution Provider:** Keep `Microsoft.ML.OnnxRuntime` CPU execution provider honestly documented as CPU-only for `v1.2.0` and `v1.3.0`, tuned with `GraphOptimizationLevel.ORT_ENABLE_ALL`, `InterOpNumThreads = 1`, and `IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount, 1, 8)` across all sessions (including both `YuNetFaceDetector` and `ScfrdFaceDetector`).
  2. **Per-Frame Conversion & ONNX Batching:** Convert each scanned video frame to `Format32bppArgb` at most once per frame in `FacialAnalyzer.AnalyzeFrameForScan`, and run batched ONNX inference (`[N, 3, H, W]`) for SFace (`face_recognition_sface_2021dec.onnx`), ArcFace (`w600k_r50.onnx`), FairFace (`fairface_ethnicity.onnx`), and `genderage.onnx` whenever `InputMetadata` advertises a dynamic batch dimension (`Dimensions[0] <= 0`) and `N > 1`, with transparent per-face fallback if a model rejects dynamic batches.
  3. **Fail-Closed Verification:** Reject any model name missing from `FaceOnnxModelManager.ExpectedSha256` (`IsVerifiedModel` returns `false`), enforced both at download/cache commit time and inside every `FacialAnalyzer.Load*` and `FaceEval` load path.
  4. **Partial Content Hashing:** Compute `FaceScanMetadata.ComputePartialContentHash` (SHA-256 over 8-byte file length + first, middle, and last 64 KB chunks; entire file when `<= 192 KB`) in both `MainForm` Phase 1 and `PlaylistFaceScanner`. Moving, renaming, or touching mtime preserves the scan cache while any content edit or truncation invalidates immediately.
  5. **Granular Progress:** Report both whole-playlist counts and per-video frame index (`CurrentVideoFrame / CurrentVideoTotalFrames`) via `PlaylistFaceScanProgress`.

---

## ADR-007: v1.3.0 Conformance, Permissive Recognition Default (SFace), Pipeline Hardening, and Privacy Guarantees

- **Date:** 2026-12-07
- **Status:** Accepted (`v1.3.0`)
- **Context:** A full conformance audit of `v1.2.0` (`ead1457`) identified critical licensing, sampling, clustering, age-interval, quality-scale, live-loop, privacy, and evaluation defects:
  1. Playlist face scans required InsightFace `w600k_r50.onnx` (non-commercial research licence), and missing recognition models silently fell back to a 192-d color histogram.
  2. Adaptive sampling capped intervals at 12 s and `-frames:v`, causing 30 min / 3 h videos to stop sampling well before the end, while greedy start-biased thinning skipped tail frames and fixed 12 s shot gaps shattered sparse streams into 1-frame tracklets.
  3. Unweighted all-pairs minimum-similarity vetoes split valid multi-shot clusters on a single noisy pair; age ranges computed quantiles of per-frame means (collapsing on repeated identical frames); quality scoring point-sampled raw ROIs (aliasing at 400 px vs 60 px) and fell back to low-quality faces instead of abstaining.
  4. Live analysis wrote PNG snapshots to `FaceAnalysisSnapshots\` on every tick, lacked per-track sliding-window pooling and box smoothing, and mapped `"uncertain"` to `'u'` on the overlay.
  5. Stored embeddings were plaintext floats in SQLite, `Clear Face Data` did not run `secure_delete` / `VACUUM` / WAL truncation or delete `*.corrupt.*` copies, and two real-person FairFace photographs were committed in `tests/MediaPlayer.Tests/TestData/`.
- **Decision:**
  1. **Permissive Default Stack (MIT + Apache-2.0):** Pin OpenCV Zoo YuNet (`face_detection_yunet_2023mar.onnx`, MIT) and **OpenCV Zoo SFace** (`face_recognition_sface_2021dec.onnx`, Apache-2.0, 128-d L2-normalized, raw `[0, 255]` RGB matching OpenCV `FaceRecognizerSFImpl::feature`) to immutable commit `48b10fa505aeb51fbd127fc60a5c660040e823b7` and SHA-256 digests. Make SFace the default recognition model so **no playlist scan requires research-only `buffalo_l`**, and remove the silent color-histogram fallback (fail cleanly if no verified recognition model is loaded).
  2. **Whole-Video Burst Sampling & Real Tracklets:** Scale frame budgets with duration (`ComputeTargetFrameBudget`), extract short 3-frame bursts (`0.35 s` spacing) via fast keyframe seeking across `>= 95%` of duration on 30 s+ clips (`BuildSeekBurstPlanArguments`), record `face_scan_coverage`, thin uniformly across the full time span (`AdaptiveFrameSelector`), derive adaptive shot time gaps (`max(12 s, 2.5 × medianStep)`), and catch `TimeoutException` alongside `InvalidOperationException` in extraction fallback.
  3. **Outlier-Resistant Clustering, Pooled CDF Age Ranges & Area-Averaged Quality:** Replace the unweighted min-pair veto with quality-gated core clustering + weighted 10th-percentile anti-chaining guard + minimum evidence (`>= 2` detections or `>= 1` detection with `QualityScore >= 0.45`) and `ScreenTimeMs desc, FirstSeenMs asc` ordering. Always derive age ranges from the pooled 9-bucket CDF (central 80% interval, confidence = probability mass inside the range). Compute sharpness/lighting on a fixed 112×112 aligned chip with 2×2 area averaging (`56×56` interior), drop the low-quality attribute fallback so subjects with zero eligible faces emit `"uncertain"`, and apply the quality gate in live analysis.
  4. **Zero-Disk Live Loop & Honest Overlay:** Capture live frames strictly in memory via Win32 `PrintWindow(PW_RENDERFULLCONTENT)` (`IPlaybackBackend.CaptureFrameInMemory`), apply EMA box smoothing (`alpha = 0.55`), pool per-track attributes over an 8-frame sliding window, pass `Constants.FaceLiveMinDetectionScore` explicitly, map `"uncertain"` to `"?"` in `FaceOverlayForm`, and log measured analyses/sec.
  5. **Privacy, Security, Tiled Detection & Evaluation Hygiene:** Encrypt stored embeddings with Windows DPAPI (`CurrentUser`, `MPDP` v1 envelope), add first-use consent notice, implement real SQLite erasure (`secure_delete`, `VACUUM`, `wal_checkpoint(TRUNCATE)`, `*.corrupt.*` cleanup, error propagation), omit `face_*` tags from JSON exports unless opted in, remove committed real-person portraits, bound small-face tile boxes to `maxTileFacePx <= 112 px` with `OverlapsBaseDetection` deduplication (lifting `v1.3.0` detection F1 to `86.0%` with `0` negative FPs and eliminating bokeh false subjects in live studio clips), preserve native WinForms `TrackBar` `ControlType.Slider` on `SeekTrackBar`, and commit structured `docs/eval/v1.3.0*.json` benchmark records verified against `README.md` and `docs/face-analysis.md` by `FaceEvalHarnessTests`.
- **Measured `v1.3.0` Results (`docs/eval/v1.3.0.json`, commit `0482cd0`, 5 warm reps, `CPUExecutionProvider`):**
  - Detection (tiled scan): **`86.0%` F1** (`84.1%` P, `88.0%` R, `0` neg FP, `0` dup, `1.99 FPS [1.61–2.11]`); Live single-pass: `77.2%` F1 (`86.1%` P, `70.0%` R, `0` neg FP, `9.47 FPS [8.93–10.39]` isolated / `1.40–2.03 analyses/sec` full UI live loop).
  - Full-frame `test_125` (`699/700` detected, `620` eligible): Race `82.2%` selective @ `72.4%` cov (`74.4%` eligible, ECE `0.038`); Gender `96.3%` selective @ `84.7%` cov (`94.5%` eligible, ECE `0.018`); Age `61.3%` selective @ `81.0%` cov (`86.7%` E2E / `97.7%` eligible ±1, MAE `4.75 yr`, ECE `0.043`).
  - Grouping & edge cases: SFace (`0.75 FPS`, Apache-2.0) and ArcFace (`0.44 FPS`, non-commercial) matched at `100.0%` Pairwise/BCubed F1, `13/12` Pred/True, `4` unmatched detections, and `5/5` video edge cases; all 21 floor checks in `tools/FaceEval/accuracy-floor.json` passed.



