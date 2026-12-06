# Face Analysis Evaluation — `baseline`

- **Commit:** `501ab16`
- **Date (UTC):** `2026-12-06T20:03:21.2814272Z`
- **OS / Provider:** `Microsoft Windows NT 10.0.19045.0` / `CPUExecutionProvider`
- **Models (SHA-256 prefix):** `det_10g.onnx` (`5838f7fe053675b1`), `w600k_r50.onnx` (`4c06341c33c2ca1f`), `genderage.onnx` (`4fde69b1c810857b`), `fairface_ethnicity.onnx` (`9c8c47d437cd3105`)

## 1. Detection (IoU >= 0.50)
Dataset: `FairFace-1.25-MultiScale-Detection` (70 scenes, 10 negative scenes, 0 false positives on negatives)

| Face Size Bucket | GT Faces | Predicted | TP | FP | FN | Precision | Recall | F1 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| overall | 150 | 165 | 126 | 39 | 24 | 76.4 % | 84.0 % | 80.0 % |
| tiny | 45 | 42 | 35 | 7 | 10 | 83.3 % | 77.8 % | 80.5 % |
| small | 45 | 50 | 41 | 9 | 4 | 82.0 % | 91.1 % | 86.3 % |
| medium | 30 | 32 | 25 | 7 | 5 | 78.1 % | 83.3 % | 80.6 % |
| large | 30 | 41 | 25 | 16 | 5 | 61.0 % | 83.3 % | 70.4 % |

## 2. Attributes — Full-Frame Pipeline (Detect + Align + Classify)
Dataset: `HuggingFaceM4/FairFace (config=1.25, full-frame detect+align+classify)`, split `validation[700..1399]` — detected 697/700 faces (99.6%).

| Attribute | Evaluated | Confident | Uncertain | Overall Acc | Selective Acc | Macro-F1 | ECE (10-bin) | Extra |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| Race / Ethnicity (7-class) | 697 | 697 | 0 | 64.3 % | 64.3 % | 62.8 % | 0.357 | — |
| Gender (2-class) | 697 | 697 | 0 | 84.6 % | 84.6 % | 84.4 % | 0.154 | — |
| Age (9-bucket) | 697 | 697 | 0 | 32.0 % | 32.0 % | 26.7 % | 0.680 | ±1 bucket: 75.9 %, midpoint MAE: 9.81 yr |

### Gender Accuracy by Race Group
| Race Group | Gender Accuracy |
| --- | ---: |
| Black | 77.2 % |
| East Asian | 86.8 % |
| Indian | 80.0 % |
| Latino/Hispanic | 89.2 % |
| Middle Eastern | 90.7 % |
| Southeast Asian | 80.0 % |
| White | 86.5 % |

### Race / Ethnicity Confusion Matrix (Rows = Ground Truth, Columns = Predicted)
| GT \ Pred | White | Black | Latino/Hispanic | East Asian | Southeast Asian | Indian | Middle Eastern | uncertain |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| White | 111 | 1 | 24 | 15 | 0 | 2 | 3 | 0 |
| Black | 0 | 84 | 2 | 1 | 3 | 2 | 0 | 0 |
| Latino/Hispanic | 17 | 2 | 52 | 3 | 12 | 8 | 8 | 0 |
| East Asian | 1 | 0 | 5 | 68 | 16 | 0 | 1 | 0 |
| Southeast Asian | 1 | 3 | 1 | 19 | 53 | 3 | 0 | 0 |
| Indian | 5 | 12 | 9 | 4 | 3 | 52 | 5 | 0 |
| Middle Eastern | 21 | 6 | 19 | 3 | 3 | 6 | 28 | 0 |

## 3. Attributes — Tight Aligned Crops (FairFace 0.25)
Dataset: `HuggingFaceM4/FairFace (config=0.25, tight aligned crops)`, split `validation[700..1049]` — detected 350/350 faces (100.0%).

| Attribute | Evaluated | Confident | Uncertain | Overall Acc | Selective Acc | Macro-F1 | ECE (10-bin) | Extra |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| Race / Ethnicity (7-class) | 350 | 350 | 0 | 73.7 % | 73.7 % | 73.0 % | 0.263 | — |
| Gender (2-class) | 350 | 350 | 0 | 75.1 % | 75.1 % | 75.0 % | 0.249 | — |
| Age (9-bucket) | 350 | 350 | 0 | 29.7 % | 29.7 % | 25.9 % | 0.703 | ±1 bucket: 71.1 %, midpoint MAE: 11.38 yr |

### Gender Accuracy by Race Group
| Race Group | Gender Accuracy |
| --- | ---: |
| Black | 67.4 % |
| East Asian | 76.9 % |
| Indian | 67.4 % |
| Latino/Hispanic | 79.7 % |
| Middle Eastern | 83.0 % |
| Southeast Asian | 73.0 % |
| White | 75.9 % |

### Race / Ethnicity Confusion Matrix (Rows = Ground Truth, Columns = Predicted)
| GT \ Pred | White | Black | Latino/Hispanic | East Asian | Southeast Asian | Indian | Middle Eastern | uncertain |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| White | 63 | 0 | 4 | 2 | 0 | 2 | 8 | 0 |
| Black | 0 | 43 | 1 | 1 | 0 | 1 | 0 | 0 |
| Latino/Hispanic | 7 | 3 | 37 | 1 | 4 | 3 | 4 | 0 |
| East Asian | 1 | 1 | 2 | 27 | 8 | 0 | 0 | 0 |
| Southeast Asian | 0 | 0 | 2 | 9 | 26 | 0 | 0 | 0 |
| Indian | 2 | 4 | 3 | 1 | 1 | 30 | 2 | 0 |
| Middle Eastern | 6 | 1 | 6 | 1 | 0 | 1 | 32 | 0 |

## 4. Subject Grouping & Video Edge Cases
Dataset: `FairFace-1.25-MultiShot-Grouping`

| Clip | True Subjects | Pred Subjects | Matched Obs | Pairwise P | Pairwise R | Pairwise F1 | BCubed P | BCubed R | BCubed F1 | Over-Split | Over-Merge |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| `two_person_dialogue` | 2 | 3 | 20 | 100.0 % | 100.0 % | 100.0 % | 100.0 % | 100.0 % | 100.0 % | 0.0 % | 0.0 % |
| `panel_four_people` | 4 | 4 | 40 | 100.0 % | 100.0 % | 100.0 % | 100.0 % | 100.0 % | 100.0 % | 0.0 % | 0.0 % |
| `single_subject_reappearance` | 1 | 1 | 10 | 100.0 % | 100.0 % | 100.0 % | 100.0 % | 100.0 % | 100.0 % | 0.0 % | 0.0 % |
| `challenging_five_subjects` | 5 | 7 | 31 | 100.0 % | 100.0 % | 100.0 % | 100.0 % | 100.0 % | 100.0 % | 0.0 % | 0.0 % |
| **Mean / Total** | **12** | **15** | — | **100.0 %** | **100.0 %** | **100.0 %** | **100.0 %** | **100.0 %** | **100.0 %** | **0.0 %** | **0.0 %** |

### Video Geometry & Color-Space Edge Cases
| Case | Sampled Frames | Expected Subjects | Predicted Subjects | Result |
| --- | ---: | ---: | ---: | --- |
| `rotated_90` | 4 | 1 | 1 | PASS |
| `anamorphic_sar` | 4 | 1 | 1 | PASS |
| `letterboxed` | 4 | 1 | 1 | PASS |
| `hdr10_pq` | 4 | 1 | 1 | PASS |
| `fullrange_yuv` | 4 | 1 | 1 | PASS |

## 5. Speed & Memory
| Metric | Value |
| --- | ---: |
| Execution provider | `CPUExecutionProvider` |
| Detection throughput | 1.06 FPS |
| Detect + Embed + Attr throughput (1.25) | 0.90 FPS |
| Attribute throughput (0.25) | 2.04 FPS |
| End-to-end video grouping throughput | 0.30 FPS |
| Peak working set | 946.2 MB |
| Managed heap | 4.8 MB |
