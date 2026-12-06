# Decision Log

Architectural and model choices for Media Player, backed by measured data from `tools/FaceEval`.

---

## ADR-001: Adopt OpenCV YuNet (MIT) as Primary Face Detector Over SCRFD (`det_10g.onnx`)

- **Date:** 2026-12-06
- **Status:** Accepted (`feat/v1.2.0-face-analysis`)
- **Context:** In v1.1.0, face detection used InsightFace `buffalo_l` `det_10g.onnx` (16.9 MB, non-commercial license inside a 288 MB archive) fed raw unscaled frames. That ran at 1.06 FPS on CPU, emitted ONNX Runtime shape warnings on every frame, and forced users enabling plain face detection to download ~288 MB.
- **Experiment:** Evaluated SCRFD (`det_10g.onnx`) with reference 640×640 letterboxing, 2×2 overlapping small-face tiling, and 960×960 single-pass head-to-head against OpenCV Zoo's MIT-licensed **YuNet** (`face_detection_yunet_2023mar.onnx`, 233 KB, SHA-256 `8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4`) on the fixed 70-scene multi-scale detection benchmark (`IoU >= 0.50`, 150 faces across tiny/small/medium/large + 10 negative scenes, CPUExecutionProvider):

| Detector | Size | License | Precision | Recall | Overall F1 | Neg FP | Tiny F1 (R) | Small F1 | Medium F1 | Large F1 | CPU FPS |
| --- | ---: | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Baseline SCRFD (v1.1.0, raw frame) | 16.9 MB | Non-commercial | 76.4% | 84.0% | 80.0% | 0 | 80.5% (78%) | 86.3% | 80.6% | 70.4% | 1.06 |
| SCRFD-640 single (`th=0.55`) | 16.9 MB | Non-commercial | 79.0% | 65.3% | 71.5% | 0 | 35.7% (22%) | 83.7% | 83.9% | 74.3% | 3.61 |
| SCRFD-640 tiled (`th=0.55`) | 16.9 MB | Non-commercial | 78.1% | 83.3% | 80.6% | 0 | 74.7% (69%) | 89.4% | 85.7% | 71.4% | 0.66 |
| SCRFD-960 single (`th=0.55`) | 16.9 MB | Non-commercial | 78.4% | 80.0% | 79.2% | 0 | 70.1% (60%) | 91.5% | 80.6% | 71.4% | 1.37 |
| YuNet-640 single (`th=0.55`) | 233 KB | **MIT** | 85.3% | 77.3% | 81.1% | 0 | 63.6% (47%) | 93.2% | 88.9% | 75.4% | **9.87** |
| **YuNet-640 tiled (`th=0.65`)** | **233 KB** | **MIT** | **82.5%** | **88.0%** | **85.2%** | **0** | **82.4% (78%)** | **96.7%** | **84.4%** | **74.3%** | **2.61** |
| YuNet-640 tiled (`th=0.75`) | 233 KB | MIT | 84.9% | 86.0% | 85.4% | 0 | 80.0% (71%) | 96.7% | 84.4% | 77.6% | 2.56 |

- **Landmark Alignment Verification (`calibration_125`, `n=250`):** YuNet's 5-point landmarks produced 99.6% detection (`249/250`), 100% tight-crop detection (`50/50` on FairFace `0.25`), and **75.9%** FairFace race / **94.8%** FairFace gender / **61.0%** exact age-bucket accuracy — matching or beating SCRFD's 5-point landmarks (`74.8%` race).
- **Decision:** Adopt **OpenCV YuNet (`face_detection_yunet_2023mar.onnx`)** as the default detector: single-pass 640×640 for real-time playback (`~9.9 FPS`) and 2×2 overlapping tiled pass at threshold `0.65` for offline playlist scanning (`85.2% F1`, `88.0%` recall, `0` negative FPs, `2.61 FPS`). Keep `ScfrdFaceDetector` behind `IFaceDetector` as an automatic offline fallback when `det_10g.onnx` is already cached without YuNet.
- **Consequence:** Plain face detection now downloads only 233 KB under the MIT license instead of 288 MB; InsightFace `buffalo_l` is downloaded only when recognition embeddings (playlist subject scanning) or InsightFace `genderage.onnx` is enabled.

---

## ADR-002: Five-Point Similarity Alignment for FairFace (224×224, `zoom = 1.15`)

- **Date:** 2026-12-06
- **Status:** Accepted
- **Context:** In v1.1.0, FairFace received unaligned bounding-box crops with 20% margin (`TryCrop(box, 0.20f)`). On the baseline evaluation, FairFace achieved 73.7% race accuracy on pre-aligned `0.25` crops but dropped to 64.3% (-9.4 pts) end-to-end on full-frame `1.25` images.
- **Experiment:** Swept 5-point similarity alignment zoom (`0.65`–`1.22`) and vertical offset (`-6`–`+8` px) strictly on `calibration_125` (`n=250`, zero test-set access). Accuracy peaked at `zoom = 1.15, offsetY = 0.0` (eye span ≈ 36% of chip width, matching dlib's `padding = 0.25` chip geometry used during FairFace training), raising `calibration_125` accuracy from 53.0% (`zoom=0.65`) to **74.8%–75.9%** race, **94.8%–95.6%** gender, and **60.8%–61.0%** exact age bucket (**95.2%–96.4%** ±1 bucket).
- **Decision:** Align all FairFace inputs via 5-point similarity transform to `FaceAligner.FairFaceReference224` (`zoom = 1.15, offsetY = 0.0`), with a centered `1.45×` square-crop fallback when landmarks are absent.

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
- **Decision:**
  1. Partition sampled frames into shots with `ShotBoundaryDetector` (RGB histogram distance `>= 0.24`, luma motion diff `>= 0.22`, or timestamp gap `>= 12 s`).
  2. Within each shot, associate detections into tracklets via ByteTrack-style two-stage matching (`FaceTrackletBuilder`): Stage 1 matches high-confidence detections (`conf >= 0.70`, `quality >= 0.30`) on `0.45 * IoU + 0.55 * cosine`; Stage 2 recovers low-confidence/blurry detections (`IoU >= 0.22`, `cosine >= 0.18`). Each tracklet receives a quality-weighted (`confidence * quality`), L2-normalized embedding.
  3. Cluster tracklets across shots via average-linkage agglomerative clustering (`threshold = 0.40`) followed by a stricter centroid consolidation pass (`threshold = 0.48`, anti-chaining minimum-link guard `>= 0.22`), strictly enforcing same-frame cannot-link.
  4. Order subjects stably by estimated screen time descending, then first appearance ascending.
  5. Keep subjects scoped to one video by default (`FaceAnalysisLinkAcrossVideos = false`), persist user names and merges in `PlaylistDatabase` (`FaceSubjects`, `VideoFaceSubjects`) so edits survive re-scans, and provide one-click `Tools > Clear Face Data...` across `playlist.db`, volume caches, snapshots, and in-memory state.
- **Measured Result:** On the 4-clip multi-shot benchmark, grouping improved from `15/12` to `13/12` predicted/true subjects (`two_person_dialogue` 2/2, `panel_four_people` 4/4, `single_subject_reappearance` 1/1, `challenging_five_subjects` 6/5 due to a real background face in one source photograph), with 100.0% Pairwise F1 and 100.0% BCubed F1 on all matched observations, 5/5 video edge cases passing, and end-to-end throughput increasing from 0.30 FPS to 1.03 FPS (3.4×).

---

## ADR-005: Temperature-Scaled Calibration, FairFace + `buffalo_l` Gender Ensemble, and Honest Abstention

- **Date:** 2026-12-06
- **Status:** Accepted
- **Context:** In v1.1.0, `genderage.onnx` predicted gender (84.6% accuracy, ECE 0.154) and integer age (32.0% exact FairFace bucket, 75.9% ±1 bucket, 9.81 yr MAE, ECE 0.680), while FairFace only used its race head (64.3% accuracy, ECE 0.357). No confidences were calibrated, no uncertain estimates abstained, and age was reported as a misleading single integer.
- **Experiment (`calibration_125`, `n = 699/700`, zero test-split access):**
  1. Fitted NLL-minimizing temperature scaling per head:
     - FairFace race (`T = 1.26`): Acc `73.2%`, ECE `0.046 → 0.025`
     - FairFace gender (`T = 1.14`): Acc `93.8%`, ECE `0.023 → 0.012`
     - InsightFace `genderage.onnx` gender (`T = 2.46`): Acc `81.1%`, ECE `0.110 → 0.005`
     - FairFace 9-bucket age (`T = 1.04`): Acc `61.5%`, ±1 `96.3%`, MAE `4.71 yr`, ECE `0.029`
  2. Evaluated FairFace + `genderage.onnx` log-linear ensembles across weights `w ∈ [0, 1]`:
     - **Gender:** `0.72 * logP_FairFace + 0.28 * logP_GenderAge` (`T_ens = 0.76`) beat **both models alone** (`94.3%–94.4%` acc, NLL `0.1521`, ECE `0.014` vs FairFace alone `93.8%` / `0.1574` and `genderage.onnx` alone `81.1%` / `0.4111`). **Kept.**
     - **Age:** FairFace 9-bucket alone (`w = 1.00`, `61.5%` exact, `4.71 yr` MAE, NLL `0.8926`) beat both `genderage.onnx` alone (`28.9%`, `10.61 yr` MAE) and every blend (`w = 0.80`: `61.4%`, `4.88 yr` MAE, NLL `0.9037`). **Kept FairFace 9-bucket as primary age estimator with `genderage.onnx` as fallback.**
  3. Tuned abstention thresholds on `calibration_125` selective-accuracy curves:
     - Race `>= 0.50` (`79.5%` coverage, selective acc `80.6%`)
     - Gender `>= 0.70` (`91.6%` coverage, selective acc `96.9%`)
     - Age `>= 0.45` (`90.0%` coverage, selective acc `64.5%`)
- **Decision:** Use data-driven versioned label sets (`FaceModelLabelSet`, folded into `face_scan_hash`), quality-weighted mean log-probability temporal pooling (`FaceAttributeAggregator`), weighted median + IQR age ranges, calibrated abstention emitting `"uncertain"`, and confident-by-default search supporting `uncertain`, `include:uncertain`, age ranges, and legacy label aliases (`SE Asian`, `Latino/Hispanic`).

---

## ADR-006: CPU Execution Provider Tuning, ONNX Face Batching, Fail-Closed Model Verification, and Partial Content Hashing

- **Date:** 2026-12-06
- **Status:** Accepted
- **Context:**
  1. `Microsoft.ML.OnnxRuntime` (CPU package, v1.31.1) is the sole ONNX Runtime package pinned in `Directory.Packages.props`. `Microsoft.ML.OnnxRuntime.DirectML` is not present in the offline NuGet package cache in this environment and was not added as an unverified dependency.
  2. Multi-face frames decoded the frame bitmap repeatedly across detector, quality scorer, alignment, and attribute models, and ran separate ONNX Runtime `Run()` calls per face.
  3. `FaceOnnxModelManager.IsVerifiedModel` previously returned `true` if a caller passed an unknown model filename not listed in `ExpectedSha256`.
  4. `PlaylistFaceScanner` previously hashed `(FullPath, Length, LastWriteTimeUtc)`, which caused needless re-scans whenever a video file was moved, renamed, or touched without altering its bytes.
- **Decision:**
  1. **Execution Provider:** Keep `Microsoft.ML.OnnxRuntime` CPU execution provider honestly documented as CPU-only for v1.2.0, tuned with `GraphOptimizationLevel.ORT_ENABLE_ALL`, `InterOpNumThreads = 1`, and `IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount, 1, 8)`.
  2. **Per-Frame Conversion & ONNX Batching:** Convert each scanned video frame to `Format32bppArgb` at most once per frame in `FacialAnalyzer.AnalyzeFrameForScan`, and run batched ONNX inference (`[N, 3, H, W]`) for ArcFace (`w600k_r50.onnx`), FairFace (`fairface_ethnicity.onnx`), and `genderage.onnx` whenever `InputMetadata` advertises a dynamic batch dimension (`Dimensions[0] <= 0`) and `N > 1`, with transparent per-face fallback if a model rejects dynamic batches.
  3. **Fail-Closed Verification:** Reject any model name missing from `FaceOnnxModelManager.ExpectedSha256` (`IsVerifiedModel` returns `false`).
  4. **Partial Content Hashing:** Compute `FaceScanMetadata.ComputePartialContentHash` (SHA-256 over 8-byte file length + first, middle, and last 64 KB chunks; entire file when `<= 192 KB`) in both `MainForm` Phase 1 and `PlaylistFaceScanner`. Moving, renaming, or touching mtime preserves the scan cache while any content edit or truncation invalidates immediately.
  5. **Granular Progress:** Report both whole-playlist counts and per-video frame index (`CurrentVideoFrame / CurrentVideoTotalFrames`) via `PlaylistFaceScanProgress`.



