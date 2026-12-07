# Face Analysis Architecture, Calibration, and Evaluation

This document describes Media Player's optional, local-only face-analysis pipeline (`v1.3.0`), its pinned models and licences, its sampling/clustering/calibration design, and its reproducible evaluation harness ([`tools/FaceEval`](../tools/FaceEval/Program.cs)).

> **v1.3.0 Evaluation Record Status:** The `v1.3.0` benchmark harness (`tools/FaceEval`) has been upgraded with commit-pinned `HuggingFaceM4/FairFace` parquet downloads (`54d573cdb8b5af490ba8da9da2799628f6e5c496`), SHA-256 image verification, disjoint calibration/test/CI splits, 95% Wilson and bootstrap confidence intervals, warm multi-repetition median/min/max timing (separating image decode from inference), strict floor validation, and product-path `--grouping-real` scoring. Earlier `v1.2.0` single-run figures without committed JSON records (including the unbacked `9.87 FPS` live claim, single-run speed-up ratios, baseline ECE deltas where the baseline emitted no probabilities, and the saturated 4-clip synthetic grouping F1) have been retired. Final `v1.3.0` tables backed by committed `docs/eval/*.json` records will be populated here once the full `FaceEval` benchmark run is executed.

---

## 1. Pipeline Architecture (`v1.3.0`)

### Detection & Live Analysis (Zero Disk Snapshots)

- **Primary detector:** OpenCV Zoo **YuNet** (`face_detection_yunet_2023mar.onnx`, ~233 KB, **MIT License**, pinned to commit `48b10fa505aeb51fbd127fc60a5c660040e823b7`). `ScfrdFaceDetector` (`det_10g.onnx`) remains available strictly as an automatic offline fallback if cached without YuNet. Both detectors share `FacialAnalyzer.CreateOptimizedSessionOptions()` (`ORT_ENABLE_ALL`, `InterOpNumThreads = 1`, `IntraOpNumThreads = min(ProcessorCount, 8)`).
- **Live playback loop (`View > Enable Face Detection`):**
  - Captures video frames strictly in memory via Win32 `PrintWindow(PW_RENDERFULLCONTENT)` (`IPlaybackBackend.CaptureFrameInMemory`) — writing **zero** files to `FaceAnalysisSnapshots\`.
  - Runs single-pass detection with explicit `Constants.FaceLiveMinDetectionScore` (no tiling).
  - Applies exponential moving average bounding-box smoothing (`alpha = 0.55`) in `FaceTrackAssigner`, applies `FaceQualityScorer` gating before running optional attribute classifiers, pools per-track attribute observations over an 8-frame sliding window (`FaceAttributeAggregator`), renders uncertain overlay values as `"?"` (`FaceOverlayForm.BuildLabel`), and periodically logs measured live analyses/sec to `Logs\app.log`.

### Offline Playlist Subject Scanning (`Tools > Scan Playlist for Faces` / `Rescan Playlist for Faces`)

1. **Whole-video burst sampling & color/geometry normalization (`FfmpegProcessRunner`, `FfmpegVideoFrameExtractor`, `AdaptiveFrameSelector`):**
   - Normalizes Display Matrix rotation, anamorphic SAR (`setsar=1`), cinema letterbox bars, HDR10 PQ/HLG tone-mapping (`zscale + tonemap=hable`), and limited/full-range YUV to full-range RGB.
   - Scales target frame budget with video duration (`ComputeTargetFrameBudget`, up to 300 frames on multi-hour clips). On videos `>= 30 s` with known duration, extracts 3-frame consecutive bursts (`0.35 s` apart) across `>= 95%` of total duration via fast keyframe input seeking (`BuildSeekBurstPlanArguments`). On shorter/unknown-duration clips, runs adaptive scene-change sampling (`gt(scene,0.22)`) with no 12 s interval cap, falling back to uniform SDR decode on `InvalidOperationException` or `TimeoutException`.
   - `AdaptiveFrameSelector` anchors both start and end and thins uniformly across the entire time span rather than greedily from the beginning. The covered span is written to `face_scan_coverage`.
2. **Scale-invariant quality scoring (`FaceQualityScorer`):**
   - Computes Laplacian focus variance, exposure/contrast, and upper/lower contrast balance on a fixed **112×112 aligned face chip** downsampled via **2×2 area averaging (`56×56` interior)**, avoiding point-sampling aliasing across face sizes, combined with detector confidence, face pixel size, 5-landmark yaw/pitch/roll, and edge/occlusion checks.
   - Faces failing `IsGoodForAttributes` are strictly excluded from demographic attribute pooling (no fallback to low-quality faces); if a subject has zero eligible faces, every enabled attribute emits `"uncertain"`.
3. **Permissive recognition default & within-shot tracklets (`FaceOnnxModelManager`, `FaceTrackletBuilder`):**
   - Default recognition uses **OpenCV Zoo SFace** (`face_recognition_sface_2021dec.onnx`, ~37 MB, **Apache-2.0 License**, 128-d L2-normalized embeddings, raw `[0, 255]` RGB matching OpenCV `FaceRecognizerSFImpl::feature`). No playlist scan requires a non-commercial model, and missing recognition models fail cleanly rather than falling back to a color histogram.
   - `ShotBoundaryDetector` adapts its time-gap threshold (`max(12 s, 2.5 × medianStep)`) to the video's sampling interval so sparse streams are not fragmented into 1-frame shots, while consecutive burst frames remain within the same shot for two-stage IoU + embedding tracklet association.
4. **Quality-gated clustering & stable ordering (`FaceSubjectClusterer`):**
   - Clusters quality-gated core tracklets (`Members >= 2` or `maxQuality >= 0.30`) via quality-weighted average-linkage agglomerative clustering (`threshold = 0.40`) plus stricter centroid consolidation (`threshold = 0.48`), replacing the v1.2.0 unweighted all-pairs minimum veto with a **quality-weighted 10th-percentile anti-chaining guard** (`>= 0.165` / `>= 0.22`) and enforcing same-frame cannot-link.
   - Attaches remaining low-quality tracklets above `max(0.28, matchThreshold * 0.85)`, requires minimum evidence (`>= 2` detections or `>= 1` detection with `QualityScore >= 0.45`) before promoting a cluster to a subject, and orders subjects stably by **screen time descending, then first appearance ascending, then observation count descending, then average confidence descending**.
5. **Calibrated attribute aggregation & pooled-CDF age ranges (`FaceAttributeAggregator`, `FaceModelLabelSet`):**
   - Temperature-scaled log-opinion pooling over good-quality faces (`Race`, FairFace + `genderage.onnx` `Gender` ensemble, and FairFace 9-bucket `Age`).
   - Age ranges are **always derived from the pooled 9-bucket CDF** (central 80% interval, 10th–90th percentile, with displayed confidence equal to the probability mass inside the interval) rather than quantiles of per-frame point means.
   - Predictions below calibrated abstention thresholds emit `"uncertain"`. Confident-by-default search excludes uncertain attributes unless queried explicitly (`uncertain`, `include:uncertain`, `age:uncertain`, `gender:uncertain`, `race:uncertain`).

---

## 2. Pinned ONNX Models & Licences (Fail-Closed SHA-256)

Every model is verified against a hardcoded SHA-256 digest before atomic caching under `%LocalAppData%\MediaPlayer\Models\` and again inside every `FacialAnalyzer.Load*` and `FaceEval` load call. Unknown filenames and digest mismatches fail closed.

| Model File | Role | Size | Source / Pinning | Licence | SHA-256 Prefix |
| --- | --- | ---: | --- | --- | --- |
| `face_detection_yunet_2023mar.onnx` | Default detector + 5 landmarks | `233 KB` | OpenCV Zoo commit `48b10fa5...` | **MIT** | `8f2383e4dd3cfbb4` |
| `face_recognition_sface_2021dec.onnx` | Default 128-d identity embeddings | `37.0 MB` | OpenCV Zoo commit `48b10fa5...` | **Apache-2.0** | `0ba9fbfa01b5270c` |
| `det_10g.onnx` | Optional offline fallback detector (`buffalo_l`) | `16.9 MB` | InsightFace `v0.7` release asset\* | Non-commercial research | `5838f7fe053675b1` |
| `w600k_r50.onnx` | Optional 512-d ArcFace fallback (`buffalo_l`) | `166.3 MB` | InsightFace `v0.7` release asset\* | Non-commercial research | `4c06341c33c2ca1f` |
| `genderage.onnx` | Optional age/gender ensemble partner (`buffalo_l`) | `1.3 MB` | InsightFace `v0.7` release asset\* | Non-commercial research | `4fde69b1c810857b` |
| `fairface_ethnicity.onnx` | Optional 7-class race, 2-class gender, 9-bucket age | `81.2 MB` | `yakhyo/fairface-onnx` release asset\* | **No published upstream licence** | `9c8c47d437cd3105` |

\* GitHub Release asset URLs for optional `buffalo_l.zip` and `fairface.onnx` depend on upstream release hosting availability; SHA-256 verification prevents silent substitution if an upstream asset ever changes. Neither archive is downloaded unless you explicitly enable **Estimate Age and Gender** or **Estimate Race / Ethnicity**.

---

## 3. Benchmark Design, Split Hygiene & Reproducibility (`tools/FaceEval`)

### Pinned Datasets & Strict Disjoint Splits

- **Attribute dataset:** `HuggingFaceM4/FairFace` (**CC-BY-4.0**; Kärkkäinen & Joo, WACV 2021), fetched from pinned revision **`54d573cdb8b5af490ba8da9da2799628f6e5c496`** parquet files (never the live unpinned rows API) with per-file SHA-256 verification (`fetch_eval_data.py` exits non-zero if a single byte of any cached image is altered). No real-person photographs are committed to Git.
  - `calibration_125`: `validation[0..699]` (`700` rows) — used **exclusively** for alignment sweeps (`--fit-fairface-template`, `--tune-align`), temperature scaling, ensemble weights, and abstention curves (`--fit-calibration`).
  - `test_125`: `validation[700..1399]` (`700` rows, strictly disjoint from calibration) — held-out end-to-end full-frame evaluation.
  - `test_025`: `validation[700..1049]` (`350` rows, strictly disjoint from calibration) — held-out tight-crop evaluation (including gender-by-race parity tables alongside `test_125`).
  - `--fast` CI split: `validation[700..839]` (`140` rows, asserted disjoint from `0..699`).
- **Detection benchmark:** Multi-scale detection manifest with per-face boxes, duplicate-detection scoring, false positives per frame, negative scenes, and recall by size band (`tiny`, `small`, `medium`, `large`) with 95% Wilson/bootstrap CIs (`--det-manifest` supports custom annotated real-frame manifests).
- **Product-path grouping & edge-case benchmark (`--grouping-real`):** Exercises the real `FfmpegVideoFrameExtractor` + `PlaylistFaceScanner` + `FacialAnalyzer.CreateForPlaylistScan` pipeline (including `SkipAttributesOnLowQualityFaces = true`), scores unmatched detections as their own error class (`UnmatchedDetections`), evaluates subject-level pooled attributes, and runs `--fit-grouping` for genuine/impostor cosine distributions.
- **Timing & calibration rigor:** `--speed-reps` (default 5 warm repetitions after an untimed warm-up) reports median, min, and max FPS separately from image decoding, together with CPU hardware metadata. Baseline ECE is reported as `"not applicable"` whenever a baseline emits no calibrated probabilities.

### Reproducing Benchmarks & Floor Checks

```powershell
# 1. Verify / download all 6 SHA-256-pinned ONNX models
pwsh -File tools/Ensure-FaceModels.ps1

# 2. Fetch commit-pinned FairFace validation splits & build manifests (verifies SHA-256)
python tools/FaceEval/fetch_eval_data.py

# 3. Run full evaluation and write structured JSON + Markdown run records
dotnet run --project tools/FaceEval -c Release -- --label v1.3.0 --speed-reps 5 --write-json docs/eval/v1.3.0.json

# 4. Run optional tuning / ablation diagnostics (strictly on calibration split)
dotnet run --project tools/FaceEval -c Release -- --compare-detectors
dotnet run --project tools/FaceEval -c Release -- --fit-fairface-template
dotnet run --project tools/FaceEval -c Release -- --tune-align --align-zooms 0.95,1.00,1.08,1.15 --align-offset-y -4,0,4
dotnet run --project tools/FaceEval -c Release -- --fit-calibration
dotnet run --project tools/FaceEval -c Release -- --fit-grouping
dotnet run --project tools/FaceEval -c Release -- --grouping-real

# 5. Run disjoint CI accuracy floor gate (fails on unknown or missing floor keys)
python tools/FaceEval/fetch_eval_data.py --fast
dotnet run --project tools/FaceEval -c Release -- --label ci-floor --max-attr 120 --floor-check tools/FaceEval/accuracy-floor.json
```

---

## 4. Known Limitations

- **CPU-only inference (`CPUExecutionProvider`):** Hardware GPU acceleration (DirectML) is not bundled in `v1.3.0`.
- **Demographic classification is approximate:** Perceived age, binary gender, and 7-class race/ethnicity outputs are statistical approximations from FairFace's training taxonomy rather than self-identified attributes. Low-quality or ambiguous faces abstain as `"uncertain"`.
- **Small, heavily occluded, or extreme-profile faces:** Detections below `28 px`, extreme side profiles, or dark/motion-blurred frames fail `FaceQualityScorer.IsGoodForAttributes` and do not vote on attributes (producing `"uncertain"` when no eligible face exists).
- **Privacy & local erasure:** All face toggles default to **off**, require explicit first-use consent, scope subjects to individual videos unless cross-video linking is enabled, encrypt stored embeddings with Windows DPAPI (`CurrentUser`), omit `face_*` tags from JSON exports unless opted in, and provide one-click **Tools > Clear Face Data...** (`PRAGMA secure_delete = ON`, `VACUUM`, WAL truncation, `*.corrupt.*` cleanup).
