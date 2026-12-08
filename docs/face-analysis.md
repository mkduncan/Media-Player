# Face Analysis Architecture, Calibration, and Evaluation

This document describes Media Player's optional, local-only face-analysis pipeline (`v1.3.1`), its pinned models and licences, its sampling/clustering/calibration design, its reproducible evaluation harness ([`tools/FaceEval`](../tools/FaceEval/Program.cs)), and its measured `v1.3.1` benchmark results backed by committed clean-tree JSON run records under [`docs/eval/`](eval/v1.3.1.json).

> **Evaluation Provenance (`v1.3.1`, commit `7affb4d`, clean working tree):** All `v1.3.1` numbers below come directly from committed JSON records (`IsDirtyTree: false`) generated on **2026-12-07** (`2026-12-08T06:51Z`) on an Honor MagicBook laptop (**`11th Gen Intel(R) Core(TM) i5-1135G7 @ 2.40GHz`, 4 physical cores / 8 logical threads**, Microsoft Windows 10 Pro `10.0.19045`, `.NET 10.0.404`, `ONNX Runtime 1.32.0.0`, `Microsoft.Data.Sqlite 11.0.0.0`, `CPUExecutionProvider`) against commit-pinned `HuggingFaceM4/FairFace` Parquet validation files (`revision = 54d573cdb8b5af490ba8da9da2799628f6e5c496`, verified against committed [`tools/FaceEval/fairface-source-checksums.json`](../tools/FaceEval/fairface-source-checksums.json), `sha256 = 55cbd3122bf3bd4201491f6014c2088e3105f5810aacf4a9ab862d54ee152adc`), with 95% Wilson/bootstrap confidence intervals and warm multi-repetition timing separating image decode from model inference. **All timing/FPS figures measured on this single laptop are provisional** (subject to local thermal throttling and background load) until reproduced on a second machine or CI runner. Headline figures in this document and `README.md` are verified against `docs/eval/v1.3.1*.json` by anchored table-row checks in `FaceEvalHarnessTests`.

---

## 1. Pipeline Architecture (`v1.3.1`)

### Detection & Live Analysis (Zero Disk Snapshots)

- **Primary detector:** OpenCV Zoo **YuNet** (`face_detection_yunet_2023mar.onnx`, ~233 KB, **MIT License**, pinned to immutable commit `48b10fa505aeb51fbd127fc60a5c660040e823b7`). `ScfrdFaceDetector` (`det_10g.onnx`) remains available strictly as an automatic offline fallback if cached without YuNet. Both detectors share `FacialAnalyzer.CreateOptimizedSessionOptions()` (`ORT_ENABLE_ALL`, `InterOpNumThreads = 1`, `IntraOpNumThreads = clamp(ProcessorCount / 2, 1, 4)` to match physical cores without hyperthread contention, and `session.intra_op.allow_spinning = "0"`). Both constructors also verify the model file uncached via `FaceOnnxModelManager.VerifyModelFileStrict` before opening an ONNX Runtime `InferenceSession`.
- **Offline small-face tiling (`EnableSmallFaceTiling = true`):** Runs a full-frame `640×640` pass plus a `2×2` overlapping tile pass to recover small/distant faces, rejecting oversized tile detections above `maxTileFacePx = max(140, min(W, H) * 0.28)` px and suppressing tile detections that overlap full-frame faces (`OverlapsBaseDetection`, `IoMin >= 0.45`). *(The scoring-set-tuned `<= 112 px` cap and center-in-box rule added in `v1.3.0` were reverted in `v1.3.1`; see Section 4.4.)*
- **Live playback loop (`View > Enable Face Detection`):**
  - Captures video frames on the UI thread strictly in memory via Win32 `PrintWindow(PW_RENDERFULLCONTENT)` (`IPlaybackBackend.CaptureFrameInMemory`) — writing **zero** files to `FaceAnalysisSnapshots\`.
  - Checks captured frames for all-black surfaces (`MainForm.IsBlackFrame`); after 5 consecutive black frames (which can occur when LibVLC presents via a Direct3D/hardware-decoded video surface unreadable by `PrintWindow`), Media Player logs a warning and shows a clear status/summary notice instead of silently pretending no faces exist.
  - Uses `FacialAnalyzer.CreateForLiveAnalysis` (single-pass detection with explicit `Constants.FaceLiveMinDetectionScore`, no tiling), applies exponential moving average bounding-box smoothing (`alpha = 0.55`) in `FaceTrackAssigner`, applies `FaceQualityScorer` gating before running optional attribute classifiers, pools per-track attribute observations over an 8-frame sliding window (`FaceAttributeAggregator`), renders uncertain overlay values as `"?"` (`FaceOverlayForm.BuildLabel`), and periodically logs measured live analyses/sec to `Logs\app.log`.

### Offline Playlist Subject Scanning (`Tools > Scan Playlist for Faces` / `Rescan Playlist for Faces`)

1. **Streaming whole-video burst sampling & color/geometry normalization (`FfmpegProcessRunner`, `FfmpegVideoFrameExtractor`, `AdaptiveFrameSelector`):**
   - Normalizes Display Matrix rotation, anamorphic SAR (`setsar=1`), cinema letterbox bars, HDR10 PQ/HLG tone-mapping (`zscale + tonemap=hable`), and limited/full-range YUV to full-range RGB.
   - Scales the target frame budget with video duration (`ComputeTargetFrameBudget`, capped at **300 frames** on multi-hour clips). On videos `>= 30 s` with known duration, `FfmpegVideoFrameExtractor.TryStreamSeekBurstsAsync` extracts 3-frame consecutive bursts (`0.35 s` apart) across a **temporal span of `>= 95%` of total duration** (note: this is temporal span, not continuous frame density — at 300 frames across a 3-hour video, sampled frames cover roughly `~1%` of runtime) using `-copyts` + `select` + `-fps_mode vfr` + `metadata=mode=print` to record exact stream PTS timestamps. Each extracted BMP is decoded, processed, disposed, and deleted immediately via `IVideoFrameExtractor.ExtractFramesStreamingAsync`, bounding peak live decoded `Bitmap` memory to **`<= 1` frame (~3.7 MB)** regardless of video length.
   - On shorter (`< 30 s`) or unknown-duration clips, extracts adaptive scene-change candidates (`gt(scene,0.22)`) and thins uniformly across the full clip via `AdaptiveFrameSelector` (falling back to uniform SDR decode on `InvalidOperationException` or `TimeoutException`). The covered temporal span is written to `face_scan_coverage`.
2. **Scale-invariant quality scoring (`FaceQualityScorer`):**
   - Computes Laplacian focus variance, exposure/contrast, and upper/lower contrast balance on a fixed **112×112 aligned face chip** downsampled via **2×2 area averaging (`56×56` interior)**, avoiding point-sampling aliasing across face sizes, combined with detector confidence, face pixel size, smooth 5-landmark yaw/pitch/roll scoring (`0.60 * yaw + 0.22 * pitch + 0.18 * roll`, removing the discontinuous `v1.3.0` yaw-cliff multiplier that caused the `N-3` coverage regression), and edge/occlusion checks.
   - Faces failing `IsGoodForAttributes` are strictly excluded from demographic attribute pooling (no fallback to low-quality faces); if a subject has zero eligible faces, every enabled attribute emits `"uncertain"`.
3. **Permissive recognition default & within-shot tracklets (`FaceOnnxModelManager`, `FaceTrackletBuilder`):**
   - Default recognition uses **OpenCV Zoo SFace** (`face_recognition_sface_2021dec.onnx`, ~37 MB, **Apache-2.0 License**, 128-d L2-normalized embeddings, raw `[0, 255]` RGB matching OpenCV `FaceRecognizerSFImpl::feature`). No playlist scan requires a non-commercial model, and missing recognition models fail cleanly rather than falling back to a color histogram.
   - `ShotBoundaryDetector` adapts its time-gap threshold (`max(12 s, 2.5 × medianStep)`) to the video's sampling interval so sparse streams are not fragmented into 1-frame shots, while consecutive burst frames remain within the same shot for two-stage IoU + embedding tracklet association.
4. **Quality-gated clustering, stable ordering & upgrade name preservation (`FaceSubjectClusterer`, `PlaylistDatabase`):**
   - Clusters quality-gated core tracklets (`Members >= 2` or `maxQuality >= 0.30`) via quality-weighted average-linkage agglomerative clustering (`threshold = 0.40`) plus stricter centroid consolidation (`threshold = 0.48`), using a **quality-weighted 10th-percentile anti-chaining guard** (`>= 0.165` / `>= 0.22`) and enforcing same-frame cannot-link.
   - Attaches remaining low-quality tracklets above `max(0.28, matchThreshold * 0.85)`, requires minimum evidence (`>= 2` detections or `>= 1` detection with `QualityScore >= 0.45`) before promoting a cluster to a subject, and orders subjects stably by **screen time descending, then first appearance ascending, then observation count descending, then average confidence descending**.
   - When a `v1.2` user upgrades from 512-d ArcFace embeddings to 128-d SFace and rescans a video, user-edited (`IsUserEdited = 1`) prior subjects in that video whose embeddings differ in dimension are relinked deterministically by per-video `LocalSubjectId` / rank order and their stored embedding is migrated to the new 128-d SFace vector so custom subject names survive the upgrade.
5. **Calibrated attribute aggregation & pooled-CDF age ranges (`FaceAttributeAggregator`, `FaceModelLabelSet`):**
   - Aligns faces to `FaceAligner.ArcFaceScaled` (`zoom = 1.15`, default retained after held-out head-to-head comparison against `FairFaceFitted025 (zoom = 1.00)` showed all differences within overlapping 95% CIs; `FairFaceFitted025` remains available as a named enum option).
   - Applies temperature-scaled log-opinion pooling over good-quality faces (`Race`, FairFace + `genderage.onnx` `Gender` ensemble, and FairFace 9-bucket `Age`).
   - When FairFace 9-bucket probabilities are present (standard path), age ranges are derived directly from the **pooled 9-bucket CDF** (central 80% interval, 10th–90th percentile, with displayed confidence equal to the probability mass inside the interval). A weighted-quantile fallback is used only when `genderage.onnx` scalar-age observations are aggregated without FairFace bucket probabilities.
   - Predictions below calibrated abstention thresholds emit `"uncertain"`. Confident-by-default search excludes uncertain attributes unless queried explicitly (`uncertain`, `include:uncertain`, `age:uncertain`, `gender:uncertain`, `race:uncertain`).

---

## 2. Pinned ONNX Models & Licences (Fail-Closed SHA-256)

Every model is verified against a hardcoded SHA-256 digest before atomic caching under `%LocalAppData%\MediaPlayer\Models\` and verified uncached via `FaceOnnxModelManager.VerifyModelFileStrict` inside every `FacialAnalyzer.Load*`, `YuNetFaceDetector`, `ScfrdFaceDetector`, and `FaceEval` session load. Unknown filenames and digest mismatches fail closed.

| Model File | Role | Size | Source / Pinning | Licence | SHA-256 Prefix |
| --- | --- | ---: | --- | --- | --- |
| `face_detection_yunet_2023mar.onnx` | Default detector + 5 landmarks | `233 KB` | OpenCV Zoo commit `48b10fa5...` | **MIT** | `8f2383e4dd3cfbb4` |
| `face_recognition_sface_2021dec.onnx` | Default 128-d identity embeddings | `37.0 MB` | OpenCV Zoo commit `48b10fa5...` | **Apache-2.0** | `0ba9fbfa01b5270c` |
| `det_10g.onnx` | Optional offline fallback detector (`buffalo_l`) | `16.9 MB` | InsightFace `v0.7` release asset\* | Non-commercial research | `5838f7fe053675b1` |
| `w600k_r50.onnx` | Optional 512-d ArcFace fallback (`buffalo_l`) | `166.3 MB` | InsightFace `v0.7` release asset\* | Non-commercial research | `4c06341c33c2ca1f` |
| `genderage.onnx` | Optional age/gender ensemble partner (`buffalo_l`) | `1.3 MB` | InsightFace `v0.7` release asset\* | Non-commercial research | `4fde69b1c810857b` |
| `fairface_ethnicity.onnx` | Optional 7-class race, 2-class gender, 9-bucket age | `81.2 MB` | `yakhyo/fairface-onnx` release asset\* | **No published upstream licence** | `9c8c47d437cd3105` |

\* GitHub Release asset URLs for optional `buffalo_l.zip` and `fairface.onnx` depend on upstream release hosting availability; SHA-256 verification prevents silent substitution if an upstream asset ever changes. Neither archive is downloaded unless you explicitly enable **Estimate Age and Gender** or **Estimate Race / Ethnicity** and accept the first-use consent notice.

---

## 3. Benchmark Design, Split Hygiene & Reproducibility (`tools/FaceEval`)

### Pinned Parquet Datasets & Committed Source Manifest

- **Attribute dataset:** `HuggingFaceM4/FairFace` (**CC-BY-4.0**; Kärkkäinen & Joo, WACV 2021). `fetch_eval_data.py` downloads the exact validation Parquet files pinned at revision **`54d573cdb8b5af490ba8da9da2799628f6e5c496`** (`1.25/validation-00000-of-00001.parquet` and `0.25/validation-00000-of-00001.parquet`, verified `0` label/path mismatches across all 10,954 rows) and enforces the committed source-only SHA-256 manifest [`tools/FaceEval/fairface-source-checksums.json`](../tools/FaceEval/fairface-source-checksums.json) (`2,342` source files, `sha256 = 55cbd3122bf3bd4201491f6014c2088e3105f5810aacf4a9ab862d54ee152adc`) by default. Locally rendered MP4 videos and Pillow collages are excluded from the source manifest so checksums never depend on local FFmpeg/Pillow versions. **The current repository tree contains no real-person photographs** (historical commits prior to `b4d038b` are preserved without rewriting git history).
  - `calibration_125`: `validation[0..699]` (`700` rows) — used **exclusively** for alignment sweeps (`--tune-align`), quality audits (`--audit-quality`), temperature scaling, ensemble weights, and abstention curves (`--fit-calibration`).
  - `calibration_025`: `validation[0..349]` (`350` rows, strictly disjoint from `test_025`) — used **exclusively** for empirical FairFace 5-point landmark template fitting (`--fit-fairface-template`).
  - `test_125`: `validation[700..1399]` (`700` rows, strictly disjoint from calibration) — held-out end-to-end full-frame evaluation.
  - `test_025`: `validation[700..1049]` (`350` rows, strictly disjoint from calibration) — held-out tight-crop evaluation (including gender-by-race parity tables alongside `test_125`).
  - `pairs_cal`: `80` disjoint FairFace identities (`validation[1400..1479]`, 475 genuine pairs / `49,928` impostor pairs, FMR resolution `0.0020%`) + `grouping_cal` (`validation[1480..1499]`) — used **exclusively** for `--fit-grouping`, strictly disjoint from the grouping scoring clips (`validation[1500+]`).
- **Detection benchmark:** Synthetic multi-scale collages built from FairFace `1.25` crops (`70` scenes, `150` faces across `tiny`/`small`/`medium`/`large` bands with fixed relative ground-truth boxes, plus `10` negative scenes), reporting recall by size, duplicate detections, false positives per frame, and 95% Wilson/bootstrap CIs. Because these are synthetic collages with fixed relative boxes rather than independently annotated real-world frames, `--det-manifest` also accepts custom annotated real-frame manifests.
- **Product-path grouping & edge-case benchmark (`--grouping-real`):** Synthesizes `32 s+` multi-shot MP4 clips (`FairFace-1.25-MultiShot-Grouping-32s`, center-cropped source portraits so FairFace group-photo bystanders are not pasted unlabelled) and executes them through the real **`PlaylistFaceScanner.ScanSingleVideoCoreAsync`** + `FfmpegVideoFrameExtractor` (seek-burst path) + `FacialAnalyzer.CreateForPlaylistScan` (`SkipAttributesOnLowQualityFaces = true`). Tracks `DroppedGtObservations`, `SpuriousPredictedSubjects`, and `UnmatchedDetections` explicitly so dropped detections and false-positive extra clusters penalize Pairwise and BCubed F1 (`D-13`).
- **Clean-tree provenance & restored floors:** Every `FaceEval` JSON record embeds full `Provenance` (`GitCommitFull`, `IsDirtyTree`, `CommandLine`, `CpuModel`, `OperatingSystem`, `OnnxRuntimeVersion`, `SqliteVersion`, `DatasetRevision`, `SourceChecksumManifestSha256`, `ModelVersions`, and full `Configuration`). `--write-json` refuses to write on a dirty git working tree unless `--allow-dirty` is passed (`N-8`). `tools/FaceEval/accuracy-floor.json` enforces all 21 checks at or above the `v1.2.0` (`ead1457`) floors on all 11 original keys plus `<= 0.08` Race/Age ECE, `<= 0.06` Gender ECE, and `>= 0.85` Gender coverage.

### Reproducing Benchmarks & Floor Checks

```powershell
# 1. Verify / download all 6 SHA-256-pinned ONNX models
pwsh -File tools/Ensure-FaceModels.ps1

# 2. Fetch commit-pinned FairFace Parquets and verify against committed tools/FaceEval/fairface-source-checksums.json
python tools/FaceEval/fetch_eval_data.py
python tools/FaceEval/fetch_eval_data.py --out artifacts/face-eval/datasets --verify-only

# 3. Run full clean-tree evaluation and restored 21-threshold floor check
dotnet run --project tools/FaceEval -c Release -- --label v1.3.1 --rec-model sface --speed-reps 5 --out artifacts/face-eval/v131-official --floor-check tools/FaceEval/accuracy-floor.json
dotnet run --project tools/FaceEval -c Release -- --label v1.3.1-live-config --live-config --speed-reps 3 --out artifacts/face-eval/v131-official
dotnet run --project tools/FaceEval -c Release -- --label v1.3.1-arcface --grouping-real --rec-model arcface --out artifacts/face-eval/v131-official

# 4. Run calibration-only diagnostics (never touches held-out test splits)
dotnet run --project tools/FaceEval -c Release -- --audit-quality
dotnet run --project tools/FaceEval -c Release -- --fit-fairface-template
dotnet run --project tools/FaceEval -c Release -- --tune-align --align-zooms 1.00,1.15 --align-offset-y 0
dotnet run --project tools/FaceEval -c Release -- --fit-calibration
dotnet run --project tools/FaceEval -c Release -- --fit-grouping --rec-model sface
dotnet run --project tools/FaceEval -c Release -- --fit-grouping --rec-model arcface
```

---

## 4. Measured Evaluation Results (`v1.3.1`, commit `7affb4d`)

### 4.1 Committed Clean-Tree Run Records (`IsDirtyTree: false`)

| File | Commit | Purpose |
| --- | --- | --- |
| [`docs/eval/v1.3.1.json`](eval/v1.3.1.json) | `7affb4d` | Official `v1.3.1` scan-mode full benchmark (MIT YuNet tiled + Apache-2.0 SFace + `ArcFaceScaled(1.15)` + calibrated FairFace/`genderage`, 5 warm reps; **PASSES all 21 restored floor checks**) |
| [`docs/eval/v1.3.1-live-config.json`](eval/v1.3.1-live-config.json) | `7affb4d` | Official `v1.3.1` live-mode single-pass YuNet benchmark (`EnableSmallFaceTiling = false`, 3 warm reps) |
| [`docs/eval/v1.3.1-arcface-grouping.json`](eval/v1.3.1-arcface-grouping.json) | `7affb4d` | Official `v1.3.1` product-path `--grouping-real` (`32 s+` `PlaylistFaceScanner`) comparison with optional ArcFace `w600k_r50.onnx` |
| [`docs/eval/baseline-ead1457.json`](eval/baseline-ead1457.json) | `d128b24` | Clean-tree baseline of the `v1.2.0` (`ead1457`) attribute configuration (`ArcFaceScaled(1.15)`, no quality gate, `v1.2` constants) on pinned `test_125` |
| [`docs/eval/baseline-v130-on-pinned.json`](eval/baseline-v130-on-pinned.json) | `dfe6158` | Clean-tree reproduction of `v1.3.0` (`665a4da`) configuration on pinned `test_125` — **FAILS restored floors** (`N-3` coverage/top-1 regression) |
| [`docs/eval/ablation-1-quality-gate.json`](eval/ablation-1-quality-gate.json) | `7b65c88` | **Change 1:** Removed discontinuous yaw-cliff in `FaceQualityScorer.ScorePose` — recovers `N-3` regression and passes all 21 restored floors |
| [`docs/eval/ablation-2-arcface-template.json`](eval/ablation-2-arcface-template.json) | `7b65c88` | **Change 2:** Held-out head-to-head of `ArcFaceScaled(1.15)` vs `FairFaceFitted025(1.00)` (overlapping 95% CIs -> Rule 12 revert to `ArcFaceScaled(1.15)`) |
| [`docs/eval/ablation-3-calibration.json`](eval/ablation-3-calibration.json) | `d15a9a1` | **Change 3:** Refitted temperatures & gender ensemble weight on `calibration_125` (`n = 685`) for `ArcFaceScaled(1.15)` |
| [`docs/eval/ablation-4-tile-revert.json`](eval/ablation-4-tile-revert.json) | `9564509` | **Change 4:** Reverted scoring-set-tuned `<= 112 px` tile cap & center-in-box rule (`N-6`, `N-7`) |
| [`docs/eval/v1.3.1-calibration-fit.json`](eval/v1.3.1-calibration-fit.json) | `dd9d0b4` | NLL temperature scaling, gender ensemble weight (`w_FF = 0.74`, `T_ens = 0.78`), and abstention curves on `calibration_125` (`n = 685`) |
| [`docs/eval/v1.3.1-align-sweep.json`](eval/v1.3.1-align-sweep.json) | `dd9d0b4` | Committed `--tune-align` comparison of `ArcFaceScaled` vs `FairFaceFitted025` on `calibration_125` (`n = 699`) |
| [`docs/eval/v1.3.1-fairface-template-fit.json`](eval/v1.3.1-fairface-template-fit.json) | `d128b24` | Empirical 5-point YuNet medians on `calibration_025` (`n = 348` disjoint chips) |
| [`docs/eval/v1.3.1-grouping-fit-sface.json`](eval/v1.3.1-grouping-fit-sface.json) | `dfe6158` | SFace genuine/impostor cosine sweep on disjoint `pairs_cal` (`475` genuine / `49,928` impostor pairs, `0.0020%` FMR resolution) |
| [`docs/eval/v1.3.1-grouping-fit-arcface.json`](eval/v1.3.1-grouping-fit-arcface.json) | `d128b24` | ArcFace genuine/impostor cosine sweep on disjoint `pairs_cal` (`475` genuine / `49,928` impostor pairs, `0.0020%` FMR resolution) |
| [`docs/eval/v1.3.1-quality-audit-cal.json`](eval/v1.3.1-quality-audit-cal.json) | `78f8310` | Calibration-only `FaceQualityScorer` rejection audit on `calibration_125` diagnosing the `N-3` yaw-cliff failure |

Manifest SHA-256 checksums recorded in `docs/eval/v1.3.1.json`:
- `tools/FaceEval/fairface-source-checksums.json` (`2,342` pinned Parquet + source files): `55cbd3122bf3bd4201491f6014c2088e3105f5810aacf4a9ab862d54ee152adc`
- `attributes_manifest.json`: `6f226ddf7b289680b4b30fa6653dad0abc670bb01b553f8cbdb75459dfc3f93a`
- `detection/detection_manifest.json`: `4ba1af380b78fb19fca6677ae7ffbd022eb63d2f840f6c3355f78200a7f29ea1`
- `pairs_cal/pairs_cal_manifest.json`: `9d14b6b24b1b65c136c4ab89045980fe660a3171703ee216704af2cb4be193c9`
- `grouping_cal/grouping_cal_manifest.json`: `1f2dc25d6332eb1ebf6d431345bcecaa69a8f9657e7806e33bef4ef8cefe0f38`
- `grouping/grouping_manifest.json`: `49706f6d26cdb294cd73a726aaed473f46ddc709150e99d3b6d7d96dd8c33a24`

### 4.2 Face Detection (`IoU >= 0.50`, 70 Synthetic Multi-Scale Scenes, 150 Faces, 10 Negative Scenes)

#### Offline Scan Configuration (`docs/eval/v1.3.1.json`, YuNet-640 `2×2` tiled, `0` negative FP, `0.371` FP/frame)

| Face Size Bucket | GT Faces | Predicted | TP | FP | Dup | FN | Precision (95% CI) | Recall (95% CI) | F1 (95% CI) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **overall** | 150 | 158 | 132 | 26 | 0 | 18 | **83.5%** [77.0%, 88.5%] | **88.0%** [81.8%, 92.3%] | **85.7%** [81.7%, 90.4%] |
| tiny | 45 | 40 | 35 | 5 | 0 | 10 | 87.5% [73.9%, 94.5%] | 77.8% [63.7%, 87.5%] | 82.4% |
| small | 45 | 46 | 43 | 3 | 0 | 2 | 93.5% [82.5%, 97.8%] | 95.6% [85.2%, 98.8%] | 94.5% |
| medium | 30 | 33 | 28 | 5 | 0 | 2 | 84.8% [69.1%, 93.3%] | 93.3% [78.7%, 98.2%] | 88.9% |
| large | 30 | 39 | 26 | 13 | 0 | 4 | 66.7% [51.0%, 79.4%] | 86.7% [70.3%, 94.7%] | 75.4% |

#### Live Playback Configuration (`docs/eval/v1.3.1-live-config.json`, YuNet-640 single-pass, `0` negative FP, `0.243` FP/frame)

| Face Size Bucket | GT Faces | Predicted | TP | FP | Dup | FN | Precision (95% CI) | Recall (95% CI) | F1 (95% CI) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **overall** | 150 | 122 | 105 | 17 | 0 | 45 | **86.1%** [78.8%, 91.1%] | **70.0%** [62.2%, 76.8%] | **77.2%** [69.9%, 83.1%] |
| tiny | 45 | 13 | 13 | 0 | 0 | 32 | 100.0% [77.2%, 100.0%] | 28.9% [17.7%, 43.4%] | 44.8% |
| small | 45 | 41 | 39 | 2 | 0 | 6 | 95.1% [83.9%, 98.7%] | 86.7% [73.8%, 93.7%] | 90.7% |
| medium | 30 | 31 | 27 | 4 | 0 | 3 | 87.1% [71.1%, 94.9%] | 90.0% [74.4%, 96.5%] | 88.5% |
| large | 30 | 37 | 26 | 11 | 0 | 4 | 70.3% [54.2%, 82.5%] | 86.7% [70.3%, 94.7%] | 77.6% |

*Caveat:* The `large` bucket precision (`66.7%` scan / `70.3%` live) reflects fixed relative bounding-box labels on synthetic FairFace `1.25` collages, where secondary faces or tighter YuNet boxes around off-center portraits count as FPs even when visually on-face.

### 4.3 Alignment Sweep & Calibration Fit (Disjoint Calibration Splits Only)

- **Alignment sweep (`docs/eval/v1.3.1-align-sweep.json`, `calibration_125[0..699]`, `699/700` detected):**
  - `ArcFaceScaled (zoom = 1.15)`: Race `73.1%`, Gender `93.7%`, Age `61.4%` (±1 `96.3%`).
  - `FairFaceFitted025 (zoom = 1.00)` (fitted on `348` disjoint `calibration_025` chips in `docs/eval/v1.3.1-fairface-template-fit.json`): Race `73.0%`, Gender `94.0%`, Age `62.5%` (±1 `97.1%`).
  - Because the held-out head-to-head (`ablation-2-arcface-template.json` vs `ablation-1-quality-gate.json`) also showed all metric differences well inside overlapping 95% confidence intervals (and `ArcFaceScaled(1.15)` achieved lower Gender ECE `0.005` vs `0.017`), `v1.3.1` retains `ArcFaceScaled (zoom = 1.15)` as the default and keeps `FairFaceFitted025` as a named option.
- **Temperature scaling & ensemble weights (`docs/eval/v1.3.1-calibration-fit.json`, `n = 685` quality-eligible faces from `calibration_125`):**
  - `RaceTemperature = 1.26`, `FairFaceGenderTemperature = 1.16`, `GenderAgeGenderTemperature = 2.46`, `FairFaceAgeTemperature = 1.04`.
  - **Gender ensemble:** `GenderEnsembleFairFaceWeight = 0.74`, `GenderEnsembleTemperature = 0.78` (`0.74 * logP_FairFace + 0.26 * logP_GenderAge`).
  - **Age head:** FairFace 9-bucket alone (`best_age_fairface_weight = 1.00`) outperformed blends with `genderage.onnx`, which remains an automatic fallback (`best_age_gaussian_sigma = 6` on calibration; wide `11.0 yr` prior when FairFace is absent).
  - **Abstention thresholds (unchanged, verified on `calibration_125` curves):** Race `>= 0.50` (`79.9%` cal cov / `80.3%` sel acc), Gender ensemble `>= 0.70` (`92.4%` / `96.5%`), Age `>= 0.45` (`90.1%` / `64.2%`).

### 4.4 Baseline Comparison & One-Change-at-a-Time Ablation History (`test_125`, `n = 699`)

A clean-tree comparison on pinned `test_125` exposed an unreported coverage and end-to-end accuracy regression (`N-3`) in `v1.3.0`: the `v1.3.0` pose-cliff multiplier (`if (yawRatio > 1.45f) combined *= 0.35f`) rejected `79/699` faces (`11.3%`) that `v1.2.0` classified with ~95% gender accuracy, causing `v1.3.0` to **fail** the restored `ead1457` accuracy floors (`Gender Top-1 = 83.8% < 90%`, `Gender Cov = 84.7% < 85%`, `Age ±1 = 86.8% < 91%`). Each remediation change in `v1.3.1` was evaluated individually on clean trees before merging:

| Configuration / Ablation | Commit | Det F1 | Eligible | Race Top-1 / Sel @ Cov (ECE) | Gender Top-1 / Sel @ Cov (ECE) | Age Top-1 / ±1 / MAE (ECE) | Restored Floors |
| --- | --- | ---: | ---: | --- | --- | --- | --- |
| `v1.2.0` (`ead1457`) config (`baseline-ead1457.json`, no quality gate) | `d128b24` | 86.0% | 699/699 | 70.8% / 80.9% @ 70.5% (0.030) | 94.6% / 96.9% @ 83.1% (0.005) | 59.8% / 97.0% / 4.74 yr (0.034) | Reference |
| `v1.3.0` (`665a4da`) config (`baseline-v130-on-pinned.json`) | `dfe6158` | 86.0% | 620/699 | 66.2% / 82.4% @ 72.4% (0.041) | **83.8%** / 96.3% @ **84.7%** (0.019) | **52.8%** / **86.8%** / 4.74 yr (0.043) | **FAIL** (`N-3`) |
| **Change 1:** Smooth `ScorePose` (remove yaw cliff, `ablation-1-quality-gate.json`) | `7b65c88` | 86.0% | 684/699 | 71.2% / 81.1% @ 78.7% (0.033) | **92.7%** / 96.5% @ **93.6%** (0.017) | **58.4%** / **95.9%** / 4.73 yr (0.037) | **PASS** (kept) |
| **Change 2:** Revert default to `ArcFaceScaled(1.15)` (`ablation-2-arcface-template.json`) | `7b65c88` | 86.0% | 684/699 | 69.5% / 79.9% @ 77.0% (0.028) | 92.4% / 97.0% @ 91.4% (**0.005**) | 58.9% / 94.8% / 4.71 yr (0.032) | **PASS** (kept; Rule 12) |
| **Change 3:** Refit calibration on `calibration_125` (`ablation-3-calibration.json`) | `d15a9a1` | 86.0% | 684/699 | 69.5% / **81.1%** @ 74.8% (0.033) | 92.4% / **97.0%** @ 91.1% (0.006) | 58.9% / 94.8% / 4.72 yr (**0.028**) | **PASS** (kept) |
| **Change 4 / Final `v1.3.1`:** Revert scoring-set tile cap (`v1.3.1.json`) | `7affb4d` | **85.7%** | 684/699 | **69.5%** / **81.1%** @ **74.8%** (**0.033**) | **92.4%** / **97.0%** @ **91.1%** (**0.006**) | **58.9%** / **94.8%** / **4.72 yr** (**0.028**) | **PASS** (all 21) |

*Note on ECE & MAE definitions:* `ExpectedCalibrationError` and `MidpointMaeYears` are computed over quality-eligible faces with probability predictions (`684/699` in `v1.3.1`, vs `699/699` when the quality gate is off in `ead1457`). Removing the discontinuous pose cliff eliminated `64/79` erroneous rejections (`+8.9 pts` gender top-1, `+8.9 pts` gender coverage, `+9.1 pts` age ±1 bucket, all beyond the 95% CIs) while still filtering the `15` genuinely extreme/distorted faces so subjects with zero usable faces abstain as `"uncertain"`.

### 4.5 Held-Out Attributes — Full-Frame `test_125` & Tight-Crop `test_025` (`docs/eval/v1.3.1.json`)

> **Metric definition:** `Top-1 Acc (E2E)` is computed over all detected faces (`n = 699` on `test_125`, `n = 350` on `test_025`), counting faces rejected by `FaceQualityScorer.IsGoodForAttributes` as abstained (wrong for forced-choice E2E, excluded from `Selective Acc`). `Eligible Top-1` reports forced-choice accuracy strictly on the faces that passed quality gating (`684/699` on `test_125`, `339/350` on `test_025`).

#### Full-Frame Pipeline — `FairFace 1.25` (`validation[700..1399]`, `699/700` detected = `99.9% [99.2%, 100.0%]`, `684` quality-eligible)

| Attribute | Evaluated (Eligible) | Coverage | Top-1 Acc E2E (95% CI) | Eligible Top-1 | Selective Acc (95% CI) | Top-1 Macro-F1 | ECE (10-bin, 95% CI) | Extra |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **Race / Ethnicity (7-class)** | 699 (684) | **74.8%** (523/699) | **69.5%** [66.0%, 72.8%] | 71.1% | **81.1%** [77.5%, 84.2%] | 70.0% | **0.033** [0.028, 0.073] | — |
| **Gender (2-class ensemble)** | 699 (684) | **91.1%** (637/699) | **92.4%** [90.2%, 94.2%] | 94.4% | **97.0%** [95.4%, 98.1%] | 93.4% | **0.006** [0.006, 0.026] | — |
| **Age (9-bucket)** | 699 (684) | **85.0%** (594/699) | **58.9%** [55.3%, 62.5%] | 60.2% | **62.8%** [58.8%, 66.6%] | 50.5% | **0.028** [0.024, 0.074] | ±1 bucket: **94.8%** E2E (**96.9%** eligible), MAE: **4.72 yr** [4.41, 5.03] |

#### Tight Aligned Crops — `FairFace 0.25` (`validation[700..1049]`, `350/350` detected = `100.0% [98.9%, 100.0%]`, `339` quality-eligible)

| Attribute | Evaluated (Eligible) | Coverage | Top-1 Acc E2E (95% CI) | Eligible Top-1 | Selective Acc (95% CI) | Top-1 Macro-F1 | ECE (10-bin, 95% CI) | Extra |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **Race / Ethnicity (7-class)** | 350 (339) | **74.3%** (260/350) | **69.4%** [64.4%, 74.0%] | 71.7% | **81.2%** [76.0%, 85.4%] | 69.7% | **0.054** [0.043, 0.109] | — |
| **Gender (2-class ensemble)** | 350 (339) | **88.0%** (308/350) | **89.7%** [86.1%, 92.5%] | 92.6% | **96.1%** [93.3%, 97.8%] | 91.1% | **0.021** [0.014, 0.050] | — |
| **Age (9-bucket)** | 350 (339) | **86.9%** (304/350) | **56.3%** [51.0%, 61.4%] | 58.1% | **59.5%** [53.9%, 64.9%] | 48.5% | **0.061** [0.043, 0.124] | ±1 bucket: **94.6%** E2E (**97.6%** eligible), MAE: **4.82 yr** [4.36, 5.31] |

*Note:* `test_125` (`n = 699`) and `test_025` (`n = 350`) are distinct evaluation slices (`validation[700..1399]` vs `validation[700..1049]`); all differences between full-frame alignment and tight crops sit within overlapping 95% confidence intervals.

#### Gender Accuracy by Race Group (Parity Across `test_125` Full-Frame and `test_025` Tight-Crop)

| Race Group | Full-Frame `1.25` Top-1 E2E | Full-Frame `1.25` Selective | Tight-Crop `0.25` Top-1 E2E | Tight-Crop `0.25` Selective |
| --- | ---: | ---: | ---: | ---: |
| Black | 89.1% | 96.2% | 87.0% | 92.1% |
| East Asian | 90.1% | 97.5% | 92.3% | 97.1% |
| Indian | 91.1% | 96.4% | 81.4% | 94.3% |
| Latino/Hispanic | 97.1% | 99.0% | 94.9% | 98.1% |
| Middle Eastern | 98.8% | 100.0% | 91.5% | 97.7% |
| Southeast Asian | 86.3% | 94.2% | 81.1% | 93.1% |
| White | 93.0% | 95.9% | 93.7% | 97.3% |

### 4.6 Subject Grouping, 50k-Pair FMR Calibration & Video Edge Cases

#### Recognition Cosine Distributions (Disjoint `pairs_cal`, `80` Identities, `475` Genuine / `49,928` Impostor Pairs, FMR Resolution `0.0020%`)

| Recognition Model | Licence | Size | Genuine Median | Impostor Median | Best F1 (Threshold) | Threshold @ 1% FMR | Threshold @ 0.5% FMR | Threshold @ 0.1% FMR |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **SFace (`face_recognition_sface_2021dec.onnx`, default)** | **Apache-2.0** | `37.0 MB` | `0.939` | `0.079` | `99.6%` (`0.48`) | `0.301` | `0.330` | `0.391` |
| ArcFace (`w600k_r50.onnx`, optional) | Non-commercial | `166.3 MB` | `0.952` | `0.005` | `100.0%` (`0.32`) | `0.152` | `0.171` | `0.208` |

*Threshold interpretation (`D-12`):* On disjoint `pairs_cal` (`49,928` impostor pairs), SFace's `0.1%` FMR threshold is `0.391` (`0.088%` FMR at the clusterer's `0.40` average-linkage threshold, and `0.000%` FMR at the `0.48` consolidation / `0.50` cross-video registry thresholds). ArcFace exhibits a wider impostor margin (`0.005` impostor median vs `0.079` for SFace). Note that `pairs_cal` generates genuine pairs from synthetic augmentations of single FairFace portraits rather than independent multi-day photos, so real-world genuine similarities span a wider lower tail than `0.939`.

#### Product-Path Multi-Shot Grouping (`PlaylistFaceScanner`, `32 s+` Seek-Burst Clips — `docs/eval/v1.3.1.json` SFace & `docs/eval/v1.3.1-arcface-grouping.json` ArcFace)

| Clip | True Subjects | Pred Subjects | Matched Obs | Dropped GT | Spurious Pred | Unmatched Det | Pairwise F1 | BCubed F1 | Over-Split | Over-Merge |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `two_person_dialogue` | 2 | 2 | 27 | 0 | 0 | 0 | 100.0% | 100.0% | 0.0% | 0.0% |
| `panel_four_people` | 4 | 4 | 64 | 0 | 0 | 0 | 100.0% | 100.0% | 0.0% | 0.0% |
| `single_subject_reappearance` | 1 | 1 | 18 | 0 | 0 | 0 | 100.0% | 100.0% | 0.0% | 0.0% |
| `challenging_five_subjects` | 5 | 5 | 41 | 0 | 0 | 0 | 100.0% | 100.0% | 0.0% | 0.0% |
| **Mean / Total (SFace & ArcFace)** | **12** | **12** | **150** | **0** | **0** | **0** | **100.0%** | **100.0%** | **0.0%** | **0.0%** |

- **Benchmark saturation caveat:** Although `v1.3.1` executes the real `PlaylistFaceScanner` seek-burst code path on `32 s+` videos (`150` matched observations, `0` dropped, `0` spurious, `0` unmatched), each synthetic "person" is still rendered from a single portrait augmented across shots. Both Apache-2.0 SFace (`1.28 FPS`) and optional ArcFace (`1.11 FPS`) saturate at `100.0%` Pairwise/BCubed F1 (`12/12` Pred/True, `5/5` edge cases), so this synthetic suite cannot distinguish SFace from ArcFace under hard unconstrained cinema pose/lighting changes.
- **Subject-level pooled attributes (`n = 12` subjects across the 4 clips; wide CIs due to small `n`):** Race `83.3% [55.2%, 95.3%]` top-1 / `90.9% [62.3%, 98.4%]` selective (`91.7%` cov), Gender `100.0% [75.8%, 100.0%]` top-1 & selective (`100.0%` cov), Age `75.0% [46.8%, 91.1%]` top-1 / `81.8% [52.3%, 94.9%]` selective (`91.7%` cov, ±1 `91.7%`, MAE `3.83 yr`, pooled-CDF 80% interval coverage `91.7%`).
- **Video geometry & color-space edge cases (`5/5` PASS):** `rotated_90` (`1/1`), `anamorphic_sar` (`1/1`), `letterboxed` (`1/1`), `hdr10_pq` (`1/1`), and `fullrange_yuv` (`1/1`).

### 4.7 Speed & Memory (Provisional Single-Machine Local Measurement)

> **Provisional Timing Caveat (2026-12-07):** Measured locally on a single Honor MagicBook laptop (`11th Gen Intel(R) Core(TM) i5-1135G7 @ 2.40GHz`, **4 physical cores / 8 logical threads**, Microsoft Windows 10 Pro `10.0.19045`, `CPUExecutionProvider`, `IntraOpNumThreads = 4`, spin-wait disabled). Treat all throughput and latency values as provisional single-machine figures.

| Metric | Scan Mode (`v1.3.1.json`, 5 warm reps) | Live Mode (`v1.3.1-live-config.json`, 3 warm reps) |
| --- | ---: | ---: |
| Image decode latency (median [min–max]) | **20.52 ms** [17.91–50.38] | **18.47 ms** [14.08–37.74] |
| Isolated detector inference throughput (median [min–max]) | **3.22 FPS** [2.57–3.48] (tiled `2×2`) | **12.16 FPS** [10.87–12.32] (single-pass) |
| Detect + Embed + Attr throughput (`test_125`) | **5.17 FPS** | 4.85 FPS |
| Attribute head throughput (`test_125`) | **6.53 FPS** | 5.89 FPS |
| End-to-end video grouping throughput (SFace / ArcFace) | **1.28 FPS** / **1.11 FPS** | — |
| Peak working set / Managed heap (`FaceEval` harness) | **509.5 MB** / 7.9 MB | **469.4 MB** / 8.1 MB |
| Streaming playlist scan peak live frame `Bitmap`s (`D-11`) | **`<= 1` frame (~3.7 MB)** | — |

---

## 5. Known Limitations

- **CPU-only inference (`CPUExecutionProvider`):** Hardware GPU acceleration (DirectML) is not bundled in `v1.3.1`.
- **Whole-video sampling density:** Playlist scans span `>= 95%` of duration via 3-frame bursts capped at 300 streamed frames (`~1%` of frames on a 3-hour film); brief appearances between burst positions may be missed.
- **Live capture under hardware decoding (`PrintWindow`):** Live face analysis captures frames in memory via Win32 `PrintWindow`; on Direct3D/hardware-decoded video surfaces that do not render into `PrintWindow`, frames may read as black (Media Player detects 5 consecutive black frames and surfaces a warning instead of silently hiding the failure).
- **Demographic classification is approximate:** Perceived age, binary gender, and 7-class race/ethnicity outputs are statistical approximations from FairFace's training taxonomy rather than self-identified attributes. Low-quality or ambiguous faces abstain as `"uncertain"`.
- **Privacy & local data clearing:** All face toggles default to **off**, require explicit first-use consent (enforced on upgrades via `SettingsVersion = 4`), scope subjects to individual videos unless cross-video linking is enabled, encrypt stored embeddings for the current Windows user via Win32 `CryptProtectData` P/Invoke (automatically re-encrypting legacy `v1.0–v1.2` plaintext blobs and running `VACUUM` on `playlist.db` `user_version = 4` upgrade; note subject names and summary strings remain plaintext for local filtering), omit `face_*` tags from JSON exports unless opted in, and provide one-click **Tools > Clear Face Data...** (cancels active scans and live analysis, clears rows/tags with `PRAGMA secure_delete = ON`, runs `VACUUM` + verified `PRAGMA wal_checkpoint(TRUNCATE)`, and deletes `*.corrupt.*` copies and snapshots; filesystem deletion does not overwrite raw disk sectors, SSD wear-leveling blocks, OS shadow copies, or previously exported JSON/CSV files).
