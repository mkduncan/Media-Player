# Face Analysis Architecture, Calibration, and Evaluation

This document reports the measured before-and-after accuracy, calibration, demographic parity, subject grouping, video edge-case handling, throughput, and memory footprint of Media Player's optional, local-only face-analysis pipeline.

All numbers below come from real executions of [`tools/FaceEval`](../tools/FaceEval/Program.cs) against fixed **CC-BY-4.0** FairFace validation splits and synthetic multi-shot FFmpeg clips. No metrics are estimated or hand-adjusted.

---

## 1. Before-and-After Summary (`v1.1.0` vs `v1.2.0`)

| Metric | `v1.1.0` Baseline (`501ab16`) | `v1.2.0` Final (`b2b88c7`) | Change |
| --- | ---: | ---: | ---: |
| **Default face detector** | SCRFD `det_10g.onnx` (16.9 MB, in 288 MB non-commercial zip) | **OpenCV YuNet** `face_detection_yunet_2023mar.onnx` (233 KB, **MIT**) | **-99.9%** download for plain detection |
| **Detection F1** (`IoU >= 0.50`, 70 scenes, 150 faces) | `80.0%` (`P=76.4%, R=84.0%`) | **`85.1%`** (`P=82.9%, R=87.3%`) | **+5.1 pts** |
| **Small-face Detection F1** (`small` bucket) | `86.3%` | **`96.7%`** | **+10.4 pts** |
| **Negative scenes false positives** (10 non-face scenes) | `0` | **`0`** | `0` |
| **Detection CPU throughput** (tiled scan / single-pass live) | `1.06 FPS` | **`2.87 FPS`** tiled / **`9.87 FPS`** live | **2.7×** / **9.3×** |
| **Race Top-1 Accuracy** (`test_125`, `n=700`) | `64.3%` (`F1=62.8%`) | **`71.0%`** (`F1=70.7%`) | **+6.7 pts** (`+7.9` F1) |
| **Race Selective Accuracy @ Coverage** (`conf >= 0.50`) | — *(no abstention)* | **`80.7%` @ `76.5%` coverage** | Honest abstention |
| **Race Calibration Error (10-bin ECE)** | `0.357` | **`0.031`** | **-91%** |
| **Gender Top-1 Accuracy** (`test_125`, `n=700`) | `84.6%` (`F1=84.4%`) | **`94.8%`** (`F1=94.8%`) | **+10.2 pts** |
| **Gender Selective Accuracy @ Coverage** (`conf >= 0.70`) | — *(no abstention)* | **`97.1%` @ `93.4%` coverage** | Honest abstention |
| **Gender Calibration Error (10-bin ECE)** | `0.154` | **`0.010`** | **-94%** |
| **Age Exact-Bucket Accuracy** (9 FairFace buckets, `test_125`) | `32.0%` | **`59.7%`** | **+27.7 pts** |
| **Age ±1 Bucket Accuracy** (`test_125`) | `75.9%` | **`97.0%`** (`98.0%` selective) | **+21.1 pts** |
| **Age MAE (bucket midpoint, years)** | `9.81 yr` | **`4.74 yr`** | **-5.07 yr (-52%)** |
| **Age Calibration Error (10-bin ECE)** | `0.680` | **`0.033`** | **-95%** |
| **Multi-shot Subject Grouping** (`Pred / True`, 4 clips) | `15 / 12` (3 spurious splits) | **`13 / 12`** (`100.0%` Pairwise & BCubed F1) | `-2` spurious subjects |
| **Video geometry & color-space edge cases** | `5 / 5` *(synthetic)* | **`5 / 5`** *(real Display Matrix -90° & HDR10 PQ)* | Verified |
| **End-to-end video grouping throughput** | `0.30 FPS` | **`0.58–1.03 FPS`** | **1.9–3.4×** |
| **Peak Working Set RAM** | `946.2 MB` | **`631.0 MB`** | **-315.2 MB (-33%)** |

> **Environment & execution provider:** Measured on `Microsoft Windows NT 10.0.19045.0` (Windows 10 Pro x64) using `Microsoft.ML.OnnxRuntime` (`1.31.1`) **`CPUExecutionProvider`**. DirectML GPU acceleration is not bundled in `v1.2.0` (see [ADR-006](decision-log.md#adr-006-cpu-execution-provider-tuning-onnx-face-batching-fail-closed-model-verification-and-partial-content-hashing)).

---

## 2. Benchmark Datasets, Split Hygiene, and Pinned Models

### Datasets & Split Separation

- **Attribute benchmark:** [`HuggingFaceM4/FairFace`](https://huggingface.co/datasets/HuggingFaceM4/FairFace) validation split (**CC-BY-4.0**; Kärkkäinen & Joo, WACV 2021).
  - **Calibration / tuning split (`calibration_125`):** `validation[0..699]` (`700` images, `padding = 1.25`). Used **exclusively** for FairFace 5-point alignment zoom sweep (`zoom = 1.15`), temperature-scaling optimization (`T`), gender ensemble weight fitting (`0.72 / 0.28`), and abstention threshold selection.
  - **Held-out full-frame test split (`test_125`):** `validation[700..1399]` (`700` images, `padding = 1.25`). Untouched during tuning; evaluated end-to-end (detect → 5-point align → classify).
  - **Held-out tight-crop test split (`test_025`):** `validation[700..1049]` (`350` images, `padding = 0.25`). Tests detector + classifier behavior on tightly framed faces.
- **Detection benchmark:** `FairFace-1.25-MultiScale-Detection` — `70` synthetic `1280×720` scenes built from `CC-BY-4.0` FairFace validation faces across `4` scale buckets (`tiny`, `small`, `medium`, `large`; `150` ground-truth faces total) plus `10` non-face negative scenes.
- **Subject grouping & video edge cases:** `4` multi-shot `MP4` clips (`two_person_dialogue`, `panel_four_people`, `single_subject_reappearance`, `challenging_five_subjects`; `12` primary ground-truth subjects) plus `5` video edge-case clips (`rotated_90` with real Display Matrix `-90°`, `anamorphic_sar` 4:3 SAR on 16:9 pixels, `letterboxed` with cinema matte bars, `hdr10_pq` tagged `bt2020/smpte2084/bt2020nc`, and `fullrange_yuv` `yuvj420p`).

### Pinned ONNX Models (SHA-256 Verified, Fail-Closed)

| Model File | Role | Size | License | SHA-256 Prefix |
| --- | --- | ---: | --- | --- |
| `face_detection_yunet_2023mar.onnx` | Primary face detector + 5 landmarks | `233 KB` | **MIT** (OpenCV Zoo) | `8f2383e4dd3cfbb4` |
| `det_10g.onnx` | Offline fallback face detector (`buffalo_l`) | `16.9 MB` | Non-commercial research | `5838f7fe053675b1` |
| `w600k_r50.onnx` | 512-d ArcFace identity embeddings (`buffalo_l`) | `166.3 MB` | Non-commercial research | `4c06341c33c2ca1f` |
| `genderage.onnx` | Gender ensemble partner + fallback age (`buffalo_l`) | `1.3 MB` | Non-commercial research | `4fde69b1c810857b` |
| `fairface_ethnicity.onnx` | 7-class race, 2-class gender, 9-bucket age | `81.2 MB` | No upstream license published | `9c8c47d437cd3105` |

All model loading fails closed: `FaceOnnxModelManager.IsVerifiedModel` rejects any file whose SHA-256 digest mismatches or whose filename is not in the hardcoded pin table.

---

## 3. Detection Performance (`IoU >= 0.50`)

OpenCV YuNet (`640×640` with `2×2` overlapping small-face tiling at score threshold `0.65` for offline scans; single-pass `640×640` at `9.87 FPS` for real-time playback) replaced SCRFD (`det_10g.onnx`) after head-to-head benchmarking ([ADR-001](decision-log.md#adr-001-adopt-opencv-yunet-mit-as-primary-face-detector-over-scrfd-det_10gonnx)):

| Face Size Bucket | GT Faces | Predicted | TP | FP | FN | Precision | Recall | F1 (`v1.2.0`) | F1 (`v1.1.0`) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **Overall** | 150 | 158 | 131 | 27 | 19 | **82.9%** | **87.3%** | **85.1%** | 80.0% |
| `tiny` | 45 | 40 | 35 | 5 | 10 | 87.5% | 77.8% | **82.4%** | 80.5% |
| `small` | 45 | 46 | 44 | 2 | 1 | 95.7% | 97.8% | **96.7%** | 86.3% |
| `medium` | 30 | 33 | 27 | 6 | 3 | 81.8% | 90.0% | **85.7%** | 80.6% |
| `large` | 30 | 39 | 25 | 14 | 5 | 64.1% | 83.3% | **72.5%** | 70.4% |
| **Negative scenes (10)** | 0 | 0 | 0 | **0** | 0 | — | — | **0 FP** | 0 FP |

---

## 4. Attribute Accuracy, Calibration, and Demographic Parity

### Key Pipeline Improvements (`v1.2.0`)

1. **Five-point similarity alignment for FairFace (`zoom = 1.15`):** Matches dlib's `padding = 0.25` training framing instead of unaligned bounding-box crops ([ADR-002](decision-log.md#adr-002-five-point-similarity-alignment-for-fairface-224224-zoom--115)).
2. **All three FairFace heads decoded:** Uses `race_output [7]`, `gender_output [2]` (swapped from FairFace's `[Male, Female]` order to canonical `[Female, Male]`), and `age_output [9]` from one forward pass, while strictly gating race output on explicit opt-in (`Estimate Race / Ethnicity`).
3. **Temperature scaling + Gender ensemble (`ADR-005`):** Fitted strictly on `calibration_125`:
   - Race temperature `T = 1.26`
   - Gender log-linear ensemble `0.72 * logP(FairFace, T=1.14) + 0.28 * logP(genderage.onnx, T=2.46)` (`T_ens = 0.76`) — outperformed both models individually on `calibration_125` and held-out `test_125`.
   - Age: FairFace 9-bucket (`T = 1.04`) reported as weighted median + IQR range (with `genderage.onnx` as fallback when FairFace is not loaded).
4. **Honest abstention (`"uncertain"`):** Predictions whose calibrated posterior falls below threshold (`Race < 0.50`, `Gender < 0.70`, `Age < 0.45`) emit `"uncertain"` instead of guessing. Confident-by-default search excludes uncertain attributes unless queried explicitly (`uncertain`, `include:uncertain`, `gender:uncertain`, `race:uncertain`, `age:uncertain`).

### Held-Out Full-Frame Test Split (`FairFace 1.25`, `validation[700..1399]`)

Detected `699 / 700` faces (`99.9%`):

| Attribute | Evaluated | Coverage | Top-1 Acc | Selective Acc | Top-1 Macro-F1 | ECE (10-bin) | Extra |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **Race / Ethnicity (7-class)** | 699 | 76.5% (535/699) | **71.0%** | **80.7%** | 70.7% | **0.031** | Baseline: 64.3%, ECE 0.357 |
| **Gender (2-class ensemble)** | 699 | 93.4% (653/699) | **94.8%** | **97.1%** | 94.8% | **0.010** | Baseline: 84.6%, ECE 0.154 |
| **Age (9-bucket FairFace)** | 699 | 87.1% (609/699) | **59.7%** | **61.7%** | 50.5% | **0.033** | **±1 bucket: 97.0%** (sel 98.0%), **MAE: 4.74 yr** |

### Held-Out Tight-Crop Test Split (`FairFace 0.25`, `validation[700..1049]`)

Detected `350 / 350` faces (`100.0%`):

| Attribute | Evaluated | Coverage | Top-1 Acc | Selective Acc | Top-1 Macro-F1 | ECE (10-bin) | Extra |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| **Race / Ethnicity (7-class)** | 350 | 76.6% (268/350) | 70.9% | 81.0% | 70.2% | 0.049 | — |
| **Gender (2-class ensemble)** | 350 | 91.7% (321/350) | 92.6% | 95.3% | 92.5% | 0.027 | Baseline: 75.1% |
| **Age (9-bucket FairFace)** | 350 | 88.9% (311/350) | 59.1% | 60.1% | 49.8% | 0.045 | **±1 bucket: 97.7%** (sel 98.4%), **MAE: 4.81 yr** |

### Gender Accuracy by Race Group (`test_125`, `n=699`)

Replacing `genderage.onnx`-only inference with the calibrated FairFace + `genderage.onnx` ensemble raised every single demographic group above **91% top-1** and **94% selective accuracy**, cutting the worst-to-best parity gap nearly in half (`13.5` pts → `6.9` pts top-1 / `5.6` pts selective):

| Race Group | `v1.1.0` Baseline | `v1.2.0` Top-1 Accuracy | `v1.2.0` Selective Accuracy | Improvement (Top-1) |
| --- | ---: | ---: | ---: | ---: |
| Black | 77.2% | **91.3%** | **96.3%** | **+14.1 pts** |
| East Asian | 86.8% | **93.4%** | **97.6%** | **+6.6 pts** |
| Indian | 80.0% | **96.7%** | **96.6%** | **+16.7 pts** |
| Latino/Hispanic | 89.2% | **98.1%** | **99.0%** | **+8.9 pts** |
| Middle Eastern | 90.7% | **97.7%** | **100.0%** | **+7.0 pts** |
| Southeast Asian | 80.0% | **91.2%** | **94.4%** | **+11.2 pts** |
| White | 86.5% | **94.9%** | **96.0%** | **+8.4 pts** |

### Race / Ethnicity Confusion Matrix (`test_125`, `n=699`)

Rows are FairFace ground-truth labels; columns are calibrated predictions (including abstained `uncertain` outputs):

| GT \ Pred | White | Black | Latino/Hispanic | East Asian | Southeast Asian | Indian | Middle Eastern | `uncertain` |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| **White** | **104** | 1 | 9 | 2 | 0 | 2 | 12 | 27 |
| **Black** | 0 | **80** | 3 | 1 | 2 | 0 | 0 | 6 |
| **Latino/Hispanic** | 8 | 1 | **38** | 0 | 3 | 2 | 1 | 50 |
| **East Asian** | 0 | 0 | 0 | **67** | 10 | 0 | 0 | 14 |
| **Southeast Asian** | 1 | 2 | 0 | 18 | **43** | 0 | 0 | 16 |
| **Indian** | 3 | 4 | 5 | 0 | 2 | **49** | 0 | 27 |
| **Middle Eastern** | 6 | 0 | 3 | 0 | 0 | 2 | **51** | 24 |

Notice that visually overlapping groups (`Latino/Hispanic`, `Southeast Asian` vs `East Asian`, `Middle Eastern` vs `White`) naturally receive higher `"uncertain"` abstention rates rather than emitting overconfident misclassifications.

---

## 5. Subject Grouping & Video Edge Cases

### Multi-Shot Subject Grouping (`FairFace-1.25-MultiShot-Grouping`)

Shot boundary detection (`ShotBoundaryDetector`), two-stage ByteTrack-style within-shot tracklet association (`FaceTrackletBuilder`), and average-linkage agglomerative clustering (`FaceSubjectClusterer`) with quality-weighted L2 embeddings and same-frame cannot-link constraints eliminated all spurious splits on `two_person_dialogue` and reduced total predicted subjects from `15/12` to `13/12`:

| Clip | True Subjects | Pred Subjects (`v1.2.0`) | Pred (`v1.1.0`) | Matched Obs | Pairwise F1 | BCubed F1 | Over-Split | Over-Merge |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `two_person_dialogue` | 2 | **2** | 3 | 20 | 100.0% | 100.0% | 0.0% | 0.0% |
| `panel_four_people` | 4 | **4** | 4 | 40 | 100.0% | 100.0% | 0.0% | 0.0% |
| `single_subject_reappearance` | 1 | **1** | 1 | 10 | 100.0% | 100.0% | 0.0% | 0.0% |
| `challenging_five_subjects` | 5 | **6*** | 7 | 31 | 100.0% | 100.0% | 0.0% | 0.0% |
| **Total / Mean** | **12** | **13** | 15 | — | **100.0%** | **100.0%** | **0.0%** | **0.0%** |

\* The 6th detected subject in `challenging_five_subjects` is an unlabelled real background face present inside one of the source FairFace photographs.

### Video Geometry & Color-Space Edge Cases

| Edge Case | Encoding Details | Sampled Frames | Expected / Pred | Result |
| --- | --- | ---: | :---: | :---: |
| `rotated_90` | Real Display Matrix `-90°` metadata (auto-oriented by FFmpeg) | 3 | `1 / 1` | **PASS** |
| `anamorphic_sar` | Non-square SAR (`4:3` on `16:9` raster), normalized via `scale=trunc(iw*sar/2)*2:ih,setsar=1` | 3 | `1 / 1` | **PASS** |
| `letterboxed` | Black cinema matte bars stripped before detector canvas placement | 3 | `1 / 1` | **PASS** |
| `hdr10_pq` | Tagged `bt2020 / smpte2084 / bt2020nc`, tone-mapped via `zscale + tonemap=hable` | 3 | `1 / 1` | **PASS** |
| `fullrange_yuv` | `yuvj420p` full-range pixels normalized via `scale=in_range=auto:out_range=full,format=rgb24` | 3 | `1 / 1` | **PASS** |

---

## 6. Reproducing These Benchmarks

```powershell
# 1. Download the CC-BY-4.0 FairFace validation splits & generate synthetic detection/grouping/edge clips
python tools/FaceEval/fetch_eval_data.py

# 2. Run the full evaluation suite (writes JSON + Markdown to artifacts/face-eval/)
dotnet run --project tools/FaceEval -c Release -- --label final

# 3. Verify CI accuracy floors (used in GitHub Actions)
python tools/FaceEval/fetch_eval_data.py --fast
dotnet run --project tools/FaceEval -c Release -- --label ci-floor --max-attr 120 --floor-check tools/FaceEval/accuracy-floor.json
```

---

## 7. Known Limitations

- **CPU-only inference in `v1.2.0`:** All local ONNX models run on `CPUExecutionProvider` (`InterOpNumThreads=1`, `IntraOpNumThreads=min(ProcessorCount, 8)`), with dynamic batching across multi-face frames for ArcFace and FairFace. Hardware GPU acceleration via DirectML is deferred to a future release.
- **Demographic classification is inherently approximate:** Perceived age, binary gender, and 7-class race/ethnicity categories are statistical neural-network outputs reflecting FairFace's training taxonomy, not ground-truth self-identification. Even after calibration, single-frame race accuracy is `71.0%` (`80.7%` when confident) and exact age-bucket accuracy is `59.7%` (`97.0%` within ±1 decade bucket).
- **Extreme poses, heavy occlusion, and very small faces:** Faces smaller than `28 px`, extreme side profiles, or dark/motion-blurred frames are scored low by `FaceQualityScorer` and excluded from attribute voting (or marked `"uncertain"`).
- **Opt-in, local, and reversible:** All face analysis switches default to **off**, cross-video subject linking defaults to **off**, no frames or embeddings ever leave the device, and **Tools > Clear Face Data...** deletes every stored subject, embedding, link, metadata tag, and temporary snapshot in one action.
