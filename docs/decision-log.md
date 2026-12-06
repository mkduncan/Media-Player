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

