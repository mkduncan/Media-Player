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

## ADR-002: Five-Point Similarity Alignment for FairFace (`224×224`, `ArcFaceScaled` Default & `FairFaceFitted025` Option)

- **Date:** 2026-12-06 *(re-evaluated 2026-12-07 in `v1.3.1` with committed calibration sweep & held-out head-to-head)*
- **Status:** Accepted (`v1.3.1`)
- **Context:** In v1.1.0, FairFace received unaligned bounding-box crops with 20% margin (`TryCrop(box, 0.20f)`). Similarity alignment using 5 facial landmarks removes head tilt and inconsistent framing before FairFace `224×224` classification.
- **Experiment (`v1.3.1`, clean committed runs on disjoint calibration and held-out splits):**
  1. Fitted empirical 5-point YuNet landmark medians on `348` disjoint FairFace `calibration_025` chips (`docs/eval/v1.3.1-fairface-template-fit.json`), symmetrized around `x = 112.0` to `FaceAligner.FairFaceDlib025Reference224` (exposed as `FairFaceAlignmentTemplate.FairFaceFitted025`): `(71.56, 67.89)`, `(152.44, 67.89)`, `(112.00, 115.03)`, `(78.18, 150.19)`, `(145.82, 150.19)`.
  2. Swept `ArcFaceScaled` vs `FairFaceFitted025` on `calibration_125` (`699/700` detected, committed in `docs/eval/v1.3.1-align-sweep.json`): `ArcFaceScaled (zoom = 1.15)` scored `73.1%` race, `93.7%` gender, `61.4%` age (±1 `96.3%`) vs `FairFaceFitted025 (zoom = 1.00)` at `73.0%` race, `94.0%` gender, `62.5%` age (±1 `97.1%`) — well inside the ±3.3 pt interval.
  3. On held-out `test_125` head-to-head (`docs/eval/ablation-2-arcface-template.json` vs `docs/eval/ablation-1-quality-gate.json` on identical commit `7b65c88`), `ArcFaceScaled (zoom = 1.15)` scored `69.5% [66.0%, 72.8%]` race, `92.4% [90.2%, 94.2%]` gender (`97.0%` sel @ `91.4%` cov, **ECE `0.005`**), `58.9% [55.3%, 62.5%]` age (MAE `4.71 yr`) vs `FairFaceFitted025 (zoom = 1.00)` at `71.2% [67.8%, 74.5%]` race, `92.7% [90.5%, 94.4%]` gender (`96.5%` sel, ECE `0.017`), `58.4% [54.7%, 62.0%]` age (MAE `4.73 yr`). Every accuracy difference sat inside overlapping 95% CIs.
- **Decision:** Keep **`ArcFaceScaled` (`zoom = 1.15`)** as the default (`DefaultFairFaceTemplate = ArcFaceScaled`, `DefaultFairFaceZoom = 1.15f`) because `FairFaceFitted025` did not improve held-out accuracy beyond its confidence interval; retain `FairFaceFitted025` as a named enum option pinned to `0.2 px` against `docs/eval/v1.3.1-fairface-template-fit.json` in `FaceEvalHarnessTests`, with a centered `1.45×` square-crop fallback when landmarks are absent.

---

## ADR-003: Adaptive Scene-Change Frame Sampling & Per-Face Quality Gating

- **Date:** 2026-12-06
- **Status:** Accepted
- **Context:** Fixed uniform low-rate sampling missed brief cutaways and wasted budget on identical frames during static shots, while blurry, dark, occluded, or profile frames corrupted subject attribute votes.
- **Decision:**
  1. Extract candidate frames with FFmpeg's `select='eq(n,0)+gt(scene,0.22)*gte(t-prev_selected_t,0.35)+gte(t-prev_selected_t,baseInterval)'` + `metadata=print:file=pts.txt` (falling back to uniform SDR extraction if unsupported), then thin candidates exceeding `MaxFramesPerVideo` with `AdaptiveFrameSelector` (prioritizing shot boundaries and motion while thinning static runs).
  2. Score every detected face with `FaceQualityScorer` (detector confidence, Laplacian focus variance, face pixel size, 5-landmark yaw/pitch/roll, exposure/contrast, and boundary/occlusion heuristics). Low-quality faces still participate in tracking and down-weighted embedding grouping, but are excluded from demographic attribute votes.

---

## ADR-004: Shot-Aware Two-Stage Tracklets, Average-Linkage Agglomerative Clustering, and Scoped Subjects

- **Date:** 2026-12-06 *(updated 2026-12-07 in `v1.3.1`)*
- **Status:** Accepted
- **Context:** In v1.1.0, `FaceSubjectClusterer` grouped single-frame detections greedily across the entire video without shot boundaries, spatial tracking, or quality weighting, producing spurious splits on multi-shot videos.
- **Decision (updated in `v1.3.1` — see ADR-008):**
  1. Partition sampled frames into shots with `ShotBoundaryDetector` (RGB histogram distance `>= 0.24`, luma motion diff `>= 0.22`, or adaptive timestamp gap `max(12 s, 2.5 × medianStep)` so sparse sampling intervals do not split identical scenes into 1-frame shots).
  2. Within each shot, associate consecutive burst detections into tracklets via two-stage IoU + embedding matching (`FaceTrackletBuilder`): Stage 1 matches high-confidence detections (`conf >= 0.70`, `quality >= 0.30`) on `0.45 * IoU + 0.55 * cosine`; Stage 2 recovers low-confidence/blurry detections (`IoU >= 0.22`, `cosine >= 0.18`). Each tracklet receives a quality-weighted (`confidence * quality`), L2-normalized embedding.
  3. Cluster quality-gated core tracklets (`Members >= 2` or `maxQuality >= 0.30`) across shots via quality-weighted average-linkage agglomerative clustering (`threshold = 0.40`) followed by a stricter centroid consolidation pass (`threshold = 0.48`), replacing the v1.2.0 unweighted all-pairs minimum veto with a **quality-weighted 10th-percentile anti-chaining guard** (`>= 0.165` pass 1 / `>= 0.22` pass 2) and enforcing same-frame cannot-link. Attach remaining low-quality tracklets above `max(0.28, matchThreshold * 0.85)`, and require minimum evidence (`>= 2` detections or `>= 1` detection with `QualityScore >= 0.45`) before promoting a cluster to a subject.
  4. Order subjects stably by estimated screen time descending, then first appearance ascending, then observation count descending, then average confidence descending.
  5. Keep subjects scoped to one video by default (`FaceAnalysisLinkAcrossVideos = false`), persist user names, merges, DPAPI-encrypted embeddings (`Win32 CryptProtectData`, with legacy plaintext blobs re-encrypted automatically on `playlist.db` `user_version = 4` upgrade), and structured attribute columns in `PlaylistDatabase` so edits survive re-scans (including `v1.2` ArcFace 512-d → SFace 128-d relinking) without ordinal key reuse or `SampleCount` inflation, preserve stored face subjects on `Clear Playlist` / `Open Playlist`, and provide one-click `Tools > Clear Face Data...` (cancelling active scans/live loop, running `PRAGMA secure_delete = ON`, `VACUUM`, verified `PRAGMA wal_checkpoint(TRUNCATE)`, and `*.corrupt.*` cleanup).
- **Note on grouping benchmark:** `v1.3.1` routes `--grouping-real` through the real `PlaylistFaceScanner.ScanSingleVideoCoreAsync` seek-burst pipeline on `32 s+` synthetic clips (`FairFace-1.25-MultiShot-Grouping-32s`) with explicit `DroppedGtObservations`, `SpuriousPredictedSubjects`, and `UnmatchedDetections` scoring, plus disjoint `pairs_cal` (`49,928` impostor pairs, `0.0020%` FMR resolution) in `--fit-grouping` (see ADR-008).

---

## ADR-005: Temperature-Scaled Calibration, FairFace + `buffalo_l` Gender Ensemble, and Honest Abstention

- **Date:** 2026-12-06 *(re-fitted 2026-12-07 in `v1.3.1` on `ArcFaceScaled(1.15)` and smooth-pose `calibration_125`)*
- **Status:** Accepted (`v1.3.1`)
- **Context:** In v1.1.0, `genderage.onnx` predicted gender and integer age without calibrated confidences, FairFace only used its race head, no uncertain estimates abstained, and age was reported as a single integer.
- **Experiment (`calibration_125`, `n = 685` quality-eligible faces from `validation[0..699]`, zero test-split access; committed in `docs/eval/v1.3.1-calibration-fit.json`):**
  1. Fitted NLL-minimizing temperature scaling per head:
     - FairFace race (`RaceTemperature = 1.26`)
     - FairFace gender (`FairFaceGenderTemperature = 1.16`)
     - InsightFace `genderage.onnx` gender (`GenderAgeGenderTemperature = 2.46`)
     - FairFace 9-bucket age (`FairFaceAgeTemperature = 1.04`)
  2. Dense-grid search over FairFace + `genderage.onnx` log-linear ensembles (`w ∈ [0, 1]`):
     - **Gender:** `0.74 * logP_FairFace + 0.26 * logP_GenderAge` (`GenderEnsembleTemperature = 0.78`) minimized calibration NLL and achieved **97.0%** selective accuracy (`94.4%` eligible top-1, `92.4%` E2E top-1, **ECE `0.006`**) on held-out `test_125`. **Kept.**
     - **Age:** FairFace 9-bucket alone (`best_age_fairface_weight = 1.00`) outperformed every blend with `genderage.onnx`. **Kept FairFace 9-bucket as primary age estimator with `genderage.onnx` as automatic fallback.**
  3. Verified abstention thresholds on `calibration_125` selective-accuracy vs coverage curves (`docs/eval/v1.3.1-calibration-fit.json`):
     - Race `>= 0.50` (`79.9%` cal coverage / `80.3%` selective acc; held-out `test_125`: `74.8%` E2E cov / `81.1%` selective acc, ECE `0.033`)
     - Gender ensemble `>= 0.70` (`92.4%` cal coverage / `96.5%` selective acc; held-out `test_125`: `91.1%` E2E cov / `97.0%` selective acc, ECE `0.006`)
     - Age `>= 0.45` (`90.1%` cal coverage / `64.2%` selective acc; held-out `test_125`: `85.0%` E2E cov / `62.8%` selective acc, ±1 `94.8%` E2E / `96.9%` eligible, MAE `4.72 yr`, ECE `0.028`)
- **Decision:** Use data-driven versioned label sets (`FaceModelLabelSet`, folded into `face_scan_hash` with `ScannerVersion = 3`), quality-weighted mean log-probability temporal pooling (`FaceAttributeAggregator`), pooled 9-bucket CDF age ranges (central 80% interval, confidence = interval probability mass, with a weighted-quantile fallback only for scalar `genderage.onnx` fallback observations), calibrated abstention emitting `"uncertain"`, and confident-by-default search supporting `uncertain`, `include:uncertain`, age ranges, and legacy label aliases (`SE Asian`, `Latino/Hispanic`).

---

## ADR-006: CPU Execution Provider Tuning, ONNX Face Batching, Fail-Closed Model Verification, and Partial Content Hashing

- **Date:** 2026-12-06 *(updated 2026-12-07 in `v1.3.1` with physical-core threading & uncached strict verification)*
- **Status:** Accepted
- **Context:**
  1. `Microsoft.ML.OnnxRuntime` (CPU package, v1.32.0) is the sole ONNX Runtime package pinned in `Directory.Packages.props`. DirectML GPU acceleration (`Microsoft.ML.OnnxRuntime.DirectML`) is deferred until cross-vendor GPU driver parity and CI verification are available.
  2. Multi-face frames decoded the frame bitmap repeatedly across detector, quality scorer, alignment, and attribute models, and ran separate ONNX Runtime `Run()` calls per face.
  3. `FaceOnnxModelManager.IsVerifiedModel` previously trusted cached metadata (length + mtime) and detector constructors did not verify ONNX files directly.
  4. `PlaylistFaceScanner` previously hashed `(FullPath, Length, LastWriteTimeUtc)`, which caused needless re-scans whenever a video file was moved, renamed, or touched without altering its bytes.
- **Decision:**
  1. **Execution Provider:** Keep `Microsoft.ML.OnnxRuntime` CPU execution provider honestly documented as CPU-only, tuned with `GraphOptimizationLevel.ORT_ENABLE_ALL`, `InterOpNumThreads = 1`, `IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4)`, and `session.intra_op.allow_spinning = "0"` across all sessions (eliminating hyperthread contention on 4-core/8-thread CPUs).
  2. **Per-Frame Conversion & ONNX Batching:** Convert each scanned video frame to `Format32bppArgb` at most once per frame in `FacialAnalyzer.AnalyzeFrameForScan`, and run batched ONNX inference (`[N, 3, H, W]`) for SFace (`face_recognition_sface_2021dec.onnx`), ArcFace (`w600k_r50.onnx`), FairFace (`fairface_ethnicity.onnx`), and `genderage.onnx` whenever `InputMetadata` advertises a dynamic batch dimension (`Dimensions[0] <= 0`) and `N > 1`, with transparent per-face fallback if a model rejects dynamic batches.
  3. **Strict Fail-Closed Verification:** Reject any model name missing from `FaceOnnxModelManager.ExpectedSha256`, and enforce uncached SHA-256 hashing (`FaceOnnxModelManager.VerifyModelFileStrict`) before atomic cache commit and inside every `FacialAnalyzer.Load*`, `YuNetFaceDetector`, `ScfrdFaceDetector`, and `FaceEval` load path.
  4. **Partial Content Hashing:** Compute `FaceScanMetadata.ComputePartialContentHash` (SHA-256 over 8-byte file length + first, middle, and last 64 KB chunks; entire file when `<= 192 KB`) in both `MainForm` Phase 1 and `PlaylistFaceScanner`. Moving, renaming, or touching mtime preserves the scan cache while any content edit or truncation invalidates immediately.
  5. **Granular Progress:** Report both whole-playlist counts and per-video frame index (`CurrentVideoFrame / CurrentVideoTotalFrames`) via `PlaylistFaceScanProgress`.

---

## ADR-007: v1.3.0 Conformance Baseline & Permissive Recognition Default (SFace) — Superseded in Part by ADR-008 (`v1.3.1`)

- **Date:** 2026-12-07
- **Status:** Superseded in part by **ADR-008** (`v1.3.1`)
- **Context:** `v1.3.0` (`665a4da`) introduced the MIT YuNet + Apache-2.0 SFace default stack, DPAPI embedding encryption, first-use consent UI, burst sampling, quality-gated clustering, pooled-CDF age ranges, and in-memory live capture. However, a post-release line-by-line review identified open privacy/data-loss defects (`D-1..D-11`, `D-16`, `D-20`), an unreported pose-cliff coverage/accuracy regression (`N-3`, causing `v1.3.0` to fail the `v1.2.0` accuracy floors), scoring-set-tuned tiling changes (`N-6`, `N-7`), an unpinned FairFace rows-API dataset (`App2-C1`), and an unverified local release build (`N-1`).
- **Decision:** Retain `v1.3.0`'s permissive MIT YuNet + Apache-2.0 SFace stack, structured `VideoFaceSubjects` schema, and pooled-CDF age intervals while superseding its regressed quality gate, scoring-set tile cap, unpinned evaluation harness, and privacy/player defects in **ADR-008 (`v1.3.1`)**.

---

## ADR-008: v1.3.1 Remediation, One-Change-at-a-Time Ablations, Streaming Scans, Privacy & Local Verification

- **Date:** 2026-12-07
- **Status:** Accepted (`v1.3.1`, commit `7affb4d`)
- **Context:** Remediating every open defect (`D-1..D-21`, `N-1..N-13`, legacy plaintext re-encryption) before shipping `v1.3.1` locally while GitHub Actions CI remains disabled.
- **Decision:**
  1. **Privacy & Data Integrity (`ecd8736`):** Enforce first-use consent across upgrades (`SettingsVersion = 4`, `D-7`/`D-20`); preserve stored & renamed face subjects across `Clear Playlist` and `Open Playlist` (`D-1`); cancel active `FaceScan` jobs and the live loop before `Clear Face Data` (`D-8`); read and verify `PRAGMA wal_checkpoint(TRUNCATE)` `busy == 0` (`D-9`); re-encrypt legacy `v1.0–v1.2` plaintext embedding blobs with Win32 `CryptProtectData` and run `VACUUM` once on `playlist.db` `user_version = 4` upgrade; relink `v1.2` user-edited subjects across ArcFace 512-d → SFace 128-d rescans (`D-10`); keep `MediaFiles` synchronized on add/remove/clear and prevent `v1.3` first-launch restoration of historical removed rows (`D-2..D-4`).
  2. **Credible Evaluation & Restored Floors (`78f8310`, `d128b24`):** Download pinned FairFace Parquet files (`54d573cd...`) enforced by committed source-only `tools/FaceEval/fairface-source-checksums.json` (`2,342` files); restore `tools/FaceEval/accuracy-floor.json` to `>= ead1457` on all 11 original keys plus `0.08`/`0.06` ECE ceilings and `0.85` gender coverage; separate disjoint `pairs_cal` (`49,928` impostor pairs, `0.0020%` FMR resolution) and `grouping_cal` from `32 s+` `PlaylistFaceScanner` grouping scoring clips; fix seek-burst PTS drift via `-copyts` + `metadata=mode=print`; penalize dropped GT observations and spurious extra clusters (`D-13`); embed clean-tree `Provenance` in every JSON record and refuse `--write-json` on dirty trees (`N-8`).
  3. **One-Change-at-a-Time Accuracy Remediation (`7b65c88`, `dd9d0b4`, `d15a9a1`, `9564509`):**
     - **Change 1 (`7b65c88`):** Removed the discontinuous `yawRatio > 1.45` cliff multiplier in `FaceQualityScorer.ScorePose` -> recovered `+8.9 pts` gender top-1 (`83.8% → 92.7%`), `+8.9 pts` gender coverage (`84.7% → 93.6%`), and `+9.1 pts` age ±1 (`86.8% → 95.9%`), passing all 21 restored floors.
     - **Change 2 (`dd9d0b4`):** Ran clean held-out head-to-head of `ArcFaceScaled(1.15)` vs `FairFaceFitted025(1.00)` -> all diffs within overlapping 95% CIs -> kept `ArcFaceScaled(1.15)` as default per Rule 12.
     - **Change 3 (`d15a9a1`):** Refitted temperatures and gender ensemble weight on `calibration_125` (`n = 685`, `docs/eval/v1.3.1-calibration-fit.json`: `1.26, 1.16, 2.46, 0.74, 0.78, 1.04`) -> lifted race selective accuracy `79.9% → 81.1%` and lowered age ECE `0.032 → 0.028` while holding gender ECE at `0.006`.
     - **Change 4 (`9564509`):** Reverted the scoring-set-tuned `<= 112 px` tile cap and center-in-box rule (`N-6`/`N-7`); detection F1 moved `86.0% → 85.7%` (1 FP, well inside ±4.5 pt CI) without discarding valid tile recoveries.
  4. **Streaming Memory Bound, Live Capture Safety & Player Hardening (`b430fc5`, `6194d5c`, `742d4d1`):** Stream seek-burst frames one at a time via `IVideoFrameExtractor.ExtractFramesStreamingAsync` (`<= 1` live `Bitmap`, `D-11`); run `PrintWindow` capture on the UI thread with 5-frame black-surface warning (`D-16`); deduplicate `ThumbnailCache` concurrent writes with unique temp filenames (`D-6b`); preserve startup DB quarantine notice after `"Ready"` (`D-17`); route drag-drop/Explorer folder walks through `BackgroundWorkCoordinator` without cancelling queued scans (`D-18`/`App1-A5`); stop stripping JSON metadata above 16 MB (`D-19`); and cap total IPC pipe payload at 4 MB with a 10 s read timeout and deterministic pipe arming (`App1-B12`).
- **Measured Clean-Tree `v1.3.1` Results (`docs/eval/v1.3.1.json`, commit `7affb4d`, provisional single-machine measurement on 2026-12-07, Intel Core i5-1135G7 4 cores / 8 threads, Windows 10 Pro `10.0.19045`, `CPUExecutionProvider`):**
  - Detection (tiled scan, 5 warm reps): **`85.7%` F1** (`83.5%` P, `88.0%` R, `0` neg FP, `0` dup, `3.22 FPS [2.57–3.48]`); Live single-pass (3 warm reps): **`77.2%` F1** (`86.1%` P, `70.0%` R, `0` neg FP, `12.16 FPS [10.87–12.32]`).
  - Full-frame `test_125` (`699/700` detected, `684` eligible): Race `81.1%` sel @ `74.8%` cov (`69.5%` E2E, ECE `0.033`); Gender `97.0%` sel @ `91.1%` cov (`92.4%` E2E, ECE `0.006`); Age `62.8%` sel @ `85.0%` cov (`58.9%` E2E, `94.8%` E2E / `96.9%` eligible ±1, MAE `4.72 yr`, ECE `0.028`).
  - Grouping (`PlaylistFaceScanner` `32 s+` synthetic clips): SFace (`1.28 FPS`, Apache-2.0) and ArcFace (`1.11 FPS`, non-commercial) both reached `100.0%` Pairwise/BCubed F1, `12/12` Pred/True, `0` unmatched/dropped/spurious, and `5/5` video edge cases; **all 21 restored floor checks passed**.

---

## ADR-009: Several Ranges Become One File Through Matroska Parts

- **Context:** The list of the Save Clip dialog can be saved as one file (`1.20.0`). FFmpeg can take the ranges out of the source in one run (`inpoint` and `outpoint` in its list of files, or `trim` and `concat` filters), or join files that each hold one range.
- **Decision:** Write each range to a Matroska file of its own, and join these with FFmpeg's list of files without encoding anything again.
  - Matroska keeps a track that has nothing in a range. MP4 leaves it out, and the parts would no longer have the same tracks.
  - The list says how long each part is. The next one begins where the last track of the part ends, so sound and picture stay together at every seam.
  - The text subtitles are cut to the range before. One that lasts longer than its range would push the next part back.
  - A copied part has only the pictures that are shown from its key frame to the first place from B on at which nothing is missing and nothing is left over. FFmpeg cuts by decoding time, and what it adds would be seen twice, or out of order.
- **When the video is encoded again:** All parts need the same encoder settings, so one part with an exact start decides for all. A copy also needs a key frame at which the decoder forgets what was before (an IDR picture in H.264 and HEVC), one video track, and no rotation.
- **Rejected:** `inpoint` and `outpoint` begin at key frames only and keep the pictures that are too many. The `trim` and `concat` filters cannot copy, and have no place for subtitles.
