# Face Analysis Architecture, Calibration, and Evaluation

This document describes Media Player's optional, local-only face-analysis pipeline (`v1.3.0`), its pinned models and licences, its sampling/clustering/calibration design, its reproducible evaluation harness ([`tools/FaceEval`](../tools/FaceEval/Program.cs)), and its measured `v1.3.0` benchmark results backed by committed JSON run records under [`docs/eval/`](eval/v1.3.0.json).

> **Evaluation Provenance (`v1.3.0`, commit `0482cd0`):** All numbers below come directly from committed JSON records generated on `8-core X64 (Microsoft Windows 10.0.19045)` using `CPUExecutionProvider` against commit-pinned `HuggingFaceM4/FairFace` splits (`54d573cdb8b5af490ba8da9da2799628f6e5c496`, SHA-256 verified), with 95% Wilson/bootstrap confidence intervals and 5 warm repetitions separating image decode from model inference. Earlier `v1.2.0` single-run figures without committed JSON records (including the unbacked `9.87 FPS` live-loop claim, single-run speed-up ratios, and baseline ECE deltas where the baseline emitted no probabilities) were retired in `v1.3.0`. Headline figures in this document and `README.md` are verified against `docs/eval/*.json` by `FaceEvalHarnessTests`.

---

## 1. Pipeline Architecture (`v1.3.0`)

### Detection & Live Analysis (Zero Disk Snapshots)

- **Primary detector:** OpenCV Zoo **YuNet** (`face_detection_yunet_2023mar.onnx`, ~233 KB, **MIT License**, pinned to commit `48b10fa505aeb51fbd127fc60a5c660040e823b7`). `ScfrdFaceDetector` (`det_10g.onnx`) remains available strictly as an automatic offline fallback if cached without YuNet. Both detectors share `FacialAnalyzer.CreateOptimizedSessionOptions()` (`ORT_ENABLE_ALL`, `InterOpNumThreads = 1`, `IntraOpNumThreads = min(ProcessorCount, 8)`).
- **Offline small-face tiling (`EnableSmallFaceTiling = true`):** Runs a full-frame `640×640` pass plus a `2×2` overlapping tile pass to recover small/distant faces while capping tile-only detections to `maxTileFacePx = clamp(min(W, H) * 0.16, 64, 112)` px and suppressing tile detections overlapping full-frame faces (`OverlapsBaseDetection`, `IoMin >= 0.45` or center-in-box) so close-up background bokeh cannot produce phantom duplicate subjects.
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
   - Aligns faces to the empirically fitted FairFace `padding = 0.25` 5-point template (`FaceAligner.FairFaceDlib025Reference224`, `zoom = 1.00`).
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

- **Attribute dataset:** `HuggingFaceM4/FairFace` (**CC-BY-4.0**; Kärkkäinen & Joo, WACV 2021), fetched from pinned revision **`54d573cdb8b5af490ba8da9da2799628f6e5c496`** with per-file SHA-256 manifest verification (`checksums.json`; `fetch_eval_data.py --verify-only` exits non-zero if a single byte of any cached image is altered). No real-person photographs are committed to Git.
  - `calibration_125`: `validation[0..699]` (`700` rows) — used **exclusively** for alignment sweeps (`--tune-align`), temperature scaling, ensemble weights, and abstention curves (`--fit-calibration`).
  - `calibration_025`: `validation[0..349]` (`350` rows, strictly disjoint from `test_025`) — used **exclusively** for empirical FairFace 5-point landmark template fitting (`--fit-fairface-template`).
  - `test_125`: `validation[700..1399]` (`700` rows, strictly disjoint from calibration) — held-out end-to-end full-frame evaluation.
  - `test_025`: `validation[700..1049]` (`350` rows, strictly disjoint from calibration) — held-out tight-crop evaluation (including gender-by-race parity tables alongside `test_125`).
  - `--fast` CI split: `validation[700..839]` (`140` rows, asserted disjoint from `0..699`).
- **Detection benchmark:** Multi-scale detection manifest (`70` scenes, `150` faces across `tiny`/`small`/`medium`/`large` bands, `10` negative scenes) with per-face boxes, duplicate-detection scoring, false positives per frame, and 95% Wilson/bootstrap CIs (`--det-manifest` also accepts custom annotated real-frame manifests).
- **Product-path grouping & edge-case benchmark (`--grouping-real`):** Exercises the real `FfmpegVideoFrameExtractor` + `PlaylistFaceScanner` + `FacialAnalyzer.CreateForPlaylistScan` pipeline (including `SkipAttributesOnLowQualityFaces = true`), scores unmatched detections as their own error class (`UnmatchedDetections`), evaluates subject-level pooled attributes, and runs `--fit-grouping` for genuine/impostor cosine distributions.
- **Timing & calibration rigor:** `--speed-reps 5` (5 warm repetitions after an untimed warm-up) reports median, min, and max FPS separately from image decoding, together with CPU hardware metadata. Baseline ECE is reported as `"not applicable"` whenever a baseline emits no calibrated probabilities.

### Reproducing Benchmarks & Floor Checks

```powershell
# 1. Verify / download all 6 SHA-256-pinned ONNX models
pwsh -File tools/Ensure-FaceModels.ps1

# 2. Fetch commit-pinned FairFace validation splits & build manifests (verifies SHA-256)
python tools/FaceEval/fetch_eval_data.py
python tools/FaceEval/fetch_eval_data.py --out artifacts/face-eval/datasets --verify-only --checksum-manifest artifacts/face-eval/datasets/checksums.json

# 3. Run full evaluation and write structured JSON + Markdown run records
dotnet run --project tools/FaceEval -c Release -- --label v1.3.0 --rec-model sface --speed-reps 5 --write-json docs/eval/v1.3.0.json --floor-check tools/FaceEval/accuracy-floor.json
dotnet run --project tools/FaceEval -c Release -- --label v1.3.0-live --live-config --rec-model sface --max-attr 140 --speed-reps 5 --write-json docs/eval/v1.3.0-live-config.json

# 4. Run optional calibration / alignment / grouping diagnostics (strictly on calibration splits)
dotnet run --project tools/FaceEval -c Release -- --compare-detectors
dotnet run --project tools/FaceEval -c Release -- --fit-fairface-template
dotnet run --project tools/FaceEval -c Release -- --tune-align --align-zooms 0.95,1.00,1.08,1.15 --align-offset-y -4,0,4
dotnet run --project tools/FaceEval -c Release -- --fit-calibration
dotnet run --project tools/FaceEval -c Release -- --fit-grouping --rec-model sface
dotnet run --project tools/FaceEval -c Release -- --grouping-real --rec-model arcface

# 5. Run disjoint CI accuracy floor gate (fails on unknown or missing floor keys)
python tools/FaceEval/fetch_eval_data.py --fast
dotnet run --project tools/FaceEval -c Release -- --label ci-floor --max-attr 120 --speed-reps 1 --floor-check tools/FaceEval/accuracy-floor.json
```

---

## 4. Measured Evaluation Results (`v1.3.0`, commit `0482cd0`)

### 4.1 Committed Run Records & Dataset Checksums

| File | Purpose |
| --- | --- |
| [`docs/eval/v1.3.0.json`](eval/v1.3.0.json) | Primary `v1.3.0` scan-mode full benchmark (MIT YuNet tiled + Apache-2.0 SFace + calibrated FairFace/`genderage`, 5 warm reps; passes all 21 floor checks in [`tools/FaceEval/accuracy-floor.json`](../tools/FaceEval/accuracy-floor.json)) |
| [`docs/eval/v1.3.0-live-config.json`](eval/v1.3.0-live-config.json) | Live-mode single-pass YuNet benchmark (`EnableSmallFaceTiling = false`, 5 warm reps) |
| [`docs/eval/v1.3.0-arcface-grouping.json`](eval/v1.3.0-arcface-grouping.json) | Product-path `--grouping-real` comparison using optional ArcFace `w600k_r50.onnx` vs default SFace |
| [`docs/eval/v1.3.0-calibration-fit.json`](eval/v1.3.0-calibration-fit.json) | NLL temperature scaling, gender ensemble weight (`w_FF = 0.78`, `T_ens = 0.80`), and abstention curves fitted on `calibration_125` (`n = 616` eligible) |
| [`docs/eval/v1.3.0-fairface-template-fit.json`](eval/v1.3.0-fairface-template-fit.json) | Empirical 5-point FairFace `padding = 0.25` landmark medians fitted on `calibration_025` (`n = 348` disjoint chips) |
| [`docs/eval/v1.3.0-grouping-fit-sface.json`](eval/v1.3.0-grouping-fit-sface.json) | Genuine/impostor cosine distribution and FMR/FNMR/F1 sweep for Apache-2.0 SFace (`126` genuine / `376` impostor pairs) |
| [`docs/eval/v1.3.0-grouping-fit-arcface.json`](eval/v1.3.0-grouping-fit-arcface.json) | Genuine/impostor cosine distribution and FMR/FNMR/F1 sweep for optional ArcFace (`126` genuine / `376` impostor pairs) |

Manifest SHA-256 checksums recorded in `docs/eval/v1.3.0.json`:
- `attributes_manifest.json`: `49aff86b2f2d2ee62f866726e3de6bd8f40fd626a0917e5077f5b491f164dcda`
- `detection/detection_manifest.json`: `84f62a916feacc98bfe393a7d4af1da2e0d3d675fc755889fccbbc1d0a8c307c`
- `grouping/grouping_manifest.json`: `bfdb81005f56e149201032c775333d91641f4df3864b5c908cb9f742440beed6`

### 4.2 Face Detection (`IoU >= 0.50`, 70 Scenes, 150 Faces, 10 Negative Scenes)

#### Offline Scan Configuration (`docs/eval/v1.3.0.json`, YuNet-640 `2×2` tiled, `0` negative FP, `0.357` FP/frame)

| Face Size Bucket | GT Faces | Predicted | TP | FP | Dup | FN | Precision (95% CI) | Recall (95% CI) | F1 (95% CI) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **overall** | 150 | 157 | 132 | 25 | 0 | 18 | **84.1%** [77.5%, 89.0%] | **88.0%** [81.8%, 92.3%] | **86.0%** [81.8%, 90.7%] |
| tiny | 45 | 40 | 35 | 5 | 0 | 10 | 87.5% [73.9%, 94.5%] | 77.8% [63.7%, 87.5%] | 82.4% |
| small | 45 | 46 | 43 | 3 | 0 | 2 | 93.5% [82.5%, 97.8%] | 95.6% [85.2%, 98.8%] | 94.5% |
| medium | 30 | 33 | 28 | 5 | 0 | 2 | 84.8% [69.1%, 93.3%] | 93.3% [78.7%, 98.2%] | 88.9% |
| large | 30 | 38 | 26 | 12 | 0 | 4 | 68.4% [52.5%, 80.9%] | 86.7% [70.3%, 94.7%] | 76.5% |

#### Live Playback Configuration (`docs/eval/v1.3.0-live-config.json`, YuNet-640 single-pass, `0` negative FP, `0.243` FP/frame)

| Face Size Bucket | GT Faces | Predicted | TP | FP | Dup | FN | Precision (95% CI) | Recall (95% CI) | F1 (95% CI) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **overall** | 150 | 122 | 105 | 17 | 0 | 45 | **86.1%** [78.8%, 91.1%] | **70.0%** [62.2%, 76.8%] | **77.2%** [69.9%, 83.1%] |
| tiny | 45 | 13 | 13 | 0 | 0 | 32 | 100.0% [77.2%, 100.0%] | 28.9% [17.7%, 43.4%] | 44.8% |
| small | 45 | 41 | 39 | 2 | 0 | 6 | 95.1% [83.9%, 98.7%] | 86.7% [73.8%, 93.7%] | 90.7% |
| medium | 30 | 31 | 27 | 4 | 0 | 3 | 87.1% [71.1%, 94.9%] | 90.0% [74.4%, 96.5%] | 88.5% |
| large | 30 | 37 | 26 | 11 | 0 | 4 | 70.3% [54.2%, 82.5%] | 86.7% [70.3%, 94.7%] | 77.6% |

### 4.3 Alignment Template & Calibration Fit (Disjoint Calibration Splits Only)

- **Empirical FairFace `padding = 0.25` 5-point template (`docs/eval/v1.3.0-fairface-template-fit.json`):** Fitted strictly on `348` disjoint `calibration_025` chips (empirical medians: `(70.31, 68.69)`, `(151.18, 67.08)`, `(110.93, 115.03)`, `(78.49, 150.99)`, `(146.13, 149.39)`), symmetrized around `x = 112.0` to `FaceAligner.FairFaceDlib025Reference224`: `(71.56, 67.89)`, `(152.44, 67.89)`, `(112.00, 115.03)`, `(78.18, 150.19)`, `(145.82, 150.19)` at `zoom = 1.00`. On `calibration_125` (`699/700` detected), `DlibPadding025 (zoom = 1.00)` matched or outperformed scaled ArcFace templates with zero extra offset parameters (`93.8%` gender, `73.1%` race, `62.7%` exact age, `97.1%` ±1 bucket).
- **Temperature scaling & ensemble weights (`docs/eval/v1.3.0-calibration-fit.json`, `n = 616` quality-eligible faces from `calibration_125`):**
  - `RaceTemperature = 1.20`, `FairFaceGenderTemperature = 1.10`, `GenderAgeGenderTemperature = 2.46`, `FairFaceAgeTemperature = 1.06`.
  - **Gender ensemble:** `GenderEnsembleFairFaceWeight = 0.78`, `GenderEnsembleTemperature = 0.80` (`0.78 * logP_FairFace + 0.22 * logP_GenderAge`).
  - **Age head:** FairFace 9-bucket alone (`best_age_fairface_weight = 1.00`) outperformed blends with `genderage.onnx`, which remains an automatic fallback (`best_age_gaussian_sigma = 6` on calibration; wide `11.0 yr` prior used when FairFace is absent).
  - **Abstention thresholds:** Race `>= 0.50` (`84.4%` eligible coverage / `79.0%` selective acc on calibration), Gender ensemble `>= 0.70` (`94.2%` / `96.4%`), Age `>= 0.45` (`91.6%` / `64.9%`).

### 4.4 Held-Out Attributes — Full-Frame `test_125` & Tight-Crop `test_025` (`docs/eval/v1.3.0.json`)

> **Important metric definition:** `Top-1 Acc (E2E)` is computed over all detected faces (`n = 699` on `test_125`, `n = 350` on `test_025`), counting faces rejected by `FaceQualityScorer.IsGoodForAttributes` as abstained (wrong for forced-choice E2E, excluded from `Selective Acc`). `Eligible Top-1` reports forced-choice accuracy strictly on the faces that passed quality gating (`620/699` on `test_125`, `328/350` on `test_025`).

#### Full-Frame Pipeline — `FairFace 1.25` (`validation[700..1399]`, `699/700` detected = `99.9% [99.2%, 100.0%]`, `620` quality-eligible)

| Attribute | Evaluated (Eligible) | Coverage | Top-1 Acc E2E (95% CI) | Eligible Top-1 | Selective Acc (95% CI) | Top-1 Macro-F1 | ECE (10-bin, 95% CI) | Extra |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **Race / Ethnicity (7-class)** | 699 (620) | **72.4%** (506/699) | **66.0%** [62.4%, 69.4%] | 74.4% | **82.2%** [78.6%, 85.3%] | 69.7% | **0.038** [0.028, 0.077] | — |
| **Gender (2-class ensemble)** | 699 (620) | **84.7%** (592/699) | **83.8%** [80.9%, 86.4%] | 94.5% | **96.3%** [94.4%, 97.5%] | 88.9% | **0.018** [0.009, 0.037] | — |
| **Age (9-bucket)** | 699 (620) | **81.0%** (566/699) | **52.8%** [49.1%, 56.5%] | 59.5% | **61.3%** [57.2%, 65.2%] | 48.0% | **0.043** [0.025, 0.086] | ±1 bucket: **86.7%** E2E (**97.7%** eligible), MAE: **4.75 yr** [4.40, 5.06] |

#### Tight Aligned Crops — `FairFace 0.25` (`validation[700..1049]`, `350/350` detected = `100.0% [98.9%, 100.0%]`, `328` quality-eligible)

| Attribute | Evaluated (Eligible) | Coverage | Top-1 Acc E2E (95% CI) | Eligible Top-1 | Selective Acc (95% CI) | Top-1 Macro-F1 | ECE (10-bin, 95% CI) | Extra |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **Race / Ethnicity (7-class)** | 350 (328) | **74.9%** (262/350) | **67.7%** [62.6%, 72.4%] | 72.3% | **81.7%** [76.5%, 85.9%] | 69.6% | **0.034** [0.031, 0.090] | — |
| **Gender (2-class ensemble)** | 350 (328) | **87.7%** (307/350) | **88.0%** [84.2%, 91.0%] | 93.9% | **95.1%** [92.1%, 97.0%] | 90.8% | **0.024** [0.015, 0.050] | — |
| **Age (9-bucket)** | 350 (328) | **87.1%** (305/350) | **55.1%** [49.9%, 60.3%] | 58.8% | **59.3%** [53.7%, 64.7%] | 47.4% | **0.080** [0.052, 0.135] | ±1 bucket: **91.7%** E2E (**97.9%** eligible), MAE: **4.84 yr** [4.42, 5.24] |

Full-frame `test_125` with the empirically fitted `DlibPadding025` alignment matches or slightly exceeds pre-aligned `test_025` crops on every quality-eligible head (`74.4%` vs `72.3%` Race, `94.5%` vs `93.9%` Gender, `59.5%` vs `58.8%` Age, `4.75 yr` vs `4.84 yr` MAE), confirming elimination of the `v1.1.0` bounding-box alignment gap.

#### Gender Accuracy by Race Group (Parity Across Both `test_125` Full-Frame and `test_025` Tight-Crop)

| Race Group | Full-Frame `1.25` Top-1 E2E | Full-Frame `1.25` Selective | Tight-Crop `0.25` Top-1 E2E | Tight-Crop `0.25` Selective |
| --- | ---: | ---: | ---: | ---: |
| Black | 80.4% | 94.6% | 82.6% | 87.5% |
| East Asian | 82.4% | 96.2% | 87.2% | 100.0% |
| Indian | 80.0% | 95.9% | 81.4% | 92.1% |
| Latino/Hispanic | 91.3% | 98.9% | 96.6% | 98.2% |
| Middle Eastern | 88.4% | 98.7% | 95.7% | 97.7% |
| Southeast Asian | 78.7% | 92.3% | 78.4% | 90.0% |
| White | 84.1% | 96.2% | 88.6% | 97.1% |

### 4.5 Subject Grouping, SFace vs ArcFace Comparison & Video Edge Cases

#### Recognition Cosine Distributions (`--fit-grouping`, `126` genuine / `376` impostor pairs)

| Recognition Model | Licence | Size | Genuine Median | Impostor Median | Best F1 (Threshold) | Threshold @ 1% FMR | Threshold @ 0.1% FMR |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| **SFace (`face_recognition_sface_2021dec.onnx`, default)** | **Apache-2.0** | `37.0 MB` | `0.894` | `0.131` | `100.0%` (`0.40`) | `0.369` | `0.393` |
| ArcFace (`w600k_r50.onnx`, optional) | Non-commercial | `166.3 MB` | `0.938` | `0.014` | `100.0%` (`0.26`) | `0.241` | `0.253` |

#### Product-Path Multi-Shot Grouping (`docs/eval/v1.3.0.json` SFace & `docs/eval/v1.3.0-arcface-grouping.json` ArcFace)

| Clip | True Subjects | Pred Subjects | Matched Obs | Unmatched Det | Pairwise F1 | BCubed F1 | Over-Split | Over-Merge |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `two_person_dialogue` | 2 | 2 | 12 | 1 | 100.0% | 100.0% | 0.0% | 0.0% |
| `panel_four_people` | 4 | 4 | 22 | 0 | 100.0% | 100.0% | 0.0% | 0.0% |
| `single_subject_reappearance` | 1 | 1 | 6 | 0 | 100.0% | 100.0% | 0.0% | 0.0% |
| `challenging_five_subjects` | 5 | 6 | 20 | 3 | 100.0% | 100.0% | 0.0% | 0.0% |
| **Mean / Total (SFace & ArcFace)** | **12** | **13** | — | **4** | **100.0%** | **100.0%** | **0.0%** | **0.0%** |

- **SFace vs ArcFace parity:** Default Apache-2.0 SFace (`0.75 FPS` end-to-end) and optional non-commercial ArcFace (`0.44 FPS` end-to-end) produced identical grouping accuracy (`100.0%` Pairwise F1, `100.0%` BCubed F1, `13/12` Pred/True, `4` unmatched detections, `5/5` edge cases) while cutting the required recognition download by `78%` and eliminating any non-commercial dependency for playlist scans.
- **Caveat on benchmark difficulty:** These four synthetic FairFace-composited clips remain simpler than unconstrained real-world cinema footage (where extreme pose/occlusion, heavy motion blur, or lighting shifts increase false splits); unmatched detections (`4` total, producing `1` extra predicted subject in `challenging_five_subjects`) are reported explicitly alongside matched-pair F1.
- **Subject-level pooled attributes (`n = 12` subjects across the 4 clips; wide CIs due to small `n`):** Race `83.3% [55.2%, 95.3%]` top-1 / `90.9% [62.3%, 98.4%]` selective (`91.7%` cov), Gender `66.7% [39.1%, 86.2%]` top-1 / `80.0% [49.0%, 94.3%]` selective (`83.3%` cov), Age `41.7% [19.3%, 68.0%]` top-1 / `62.5% [30.6%, 86.3%]` selective (`66.7%` cov, MAE `4.27 yr`, **pooled-CDF 80% interval coverage `100.0%`**).
- **Video geometry & color-space edge cases (`5/5` PASS):** `rotated_90` (`1/1`), `anamorphic_sar` (`1/1`), `letterboxed` (`1/1`), `hdr10_pq` (`1/1`), and `fullrange_yuv` (`1/1`).

### 4.6 Speed & Memory (5 Warm Repetitions, `8-core X64`, `CPUExecutionProvider`)

| Metric | Scan Mode (`v1.3.0.json`) | Live Mode (`v1.3.0-live-config.json`) |
| --- | ---: | ---: |
| Image decode latency (median [min–max]) | **15.96 ms** [9.92–57.88] | **15.48 ms** [13.03–29.88] |
| Isolated detector inference throughput (median [min–max]) | **1.99 FPS** [1.61–2.11] (tiled `2×2`) | **9.47 FPS** [8.93–10.39] (single-pass) |
| Full live UI loop (`PrintWindow` capture + YuNet + overlay, app log) | — | **1.40–2.03 analyses/sec** (`0` disk snapshots) |
| Detect + Embed + Attr throughput (`test_125`) | **1.17 FPS** | 1.15 FPS |
| Attribute head throughput (`test_125`) | **1.82 FPS** | 1.82 FPS |
| End-to-end video grouping throughput (SFace / ArcFace) | **0.75 FPS** / 0.44 FPS | — |
| Peak working set / Managed heap | **506.4 MB** / 9.1 MB | **469.5 MB** / 9.2 MB |

---

## 5. Known Limitations

- **CPU-only inference (`CPUExecutionProvider`):** Hardware GPU acceleration (DirectML) is not bundled in `v1.3.0`.
- **Demographic classification is approximate:** Perceived age, binary gender, and 7-class race/ethnicity outputs are statistical approximations from FairFace's training taxonomy rather than self-identified attributes. Low-quality or ambiguous faces abstain as `"uncertain"`.
- **Small, heavily occluded, or extreme-profile faces:** Detections below `28 px`, extreme side profiles, or dark/motion-blurred frames fail `FaceQualityScorer.IsGoodForAttributes` and do not vote on attributes (producing `"uncertain"` when no eligible face exists).
- **Privacy & local erasure:** All face toggles default to **off**, require explicit first-use consent, scope subjects to individual videos unless cross-video linking is enabled, encrypt stored embeddings with Windows DPAPI (`CurrentUser`), omit `face_*` tags from JSON exports unless opted in, and provide one-click **Tools > Clear Face Data...** (`PRAGMA secure_delete = ON`, `VACUUM`, WAL truncation, `*.corrupt.*` cleanup).
