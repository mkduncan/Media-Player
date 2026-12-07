# Manual Testing Record

This document records clean-profile manual and live-application verification runs for Media Player releases. Automated unit, database, UI-control, and smoke tests run via `dotnet test MediaPlayer.sln`; the manual runs below cover live LibVLC rendering, Windows UI Automation, and user-facing release checks that unit tests cannot cover directly.

---

## Release `v1.3.0` — Pre-Release Verification Checklist (Pending Full Run)

The following clean-profile checks from [CONTRIBUTING.md](../CONTRIBUTING.md) must be executed and recorded against the published self-contained single-file `artifacts/publish/win-x64/MediaPlayer.exe` (and `MediaPlayer-1.3.0-win-x64.zip` + `SHA256SUMS.txt`) before tagging `v1.3.0`:

- [ ] **Self-contained single-file cold start (`MediaPlayer-1.3.0-win-x64.zip`):** Verify `SHA256SUMS.txt`, extract to a fresh folder, launch with empty `MEDIAPLAYER_DATA_DIR`, confirm `MainForm ready`, `playlist.db` (`user_version = 3`), zero automatic model downloads, and clean exit code `0`.
- [ ] **Playback, tracks, and display modes:** Play local MP4/MKV clips, exercise Play/Pause/Stop/Next/Previous, keyboard & drag `Seek` (`mm:ss / mm:ss` tooltip & UIA value), speed (`0.25×`–`4×`), volume & mute, `Volume normalizer` / `ReplayGain`, `Playback > Subtitles` & `Audio Track`, 90° rotation, Fit/Stretch/Original/Full screen, and sidecar `.srt` toggle behavior.
- [ ] **Playlist persistence, filtering, and keyboard access:** Restart and verify playlist restore from `playlist.db`; verify Remove/Clear delete rows; test `View > Sort By`, `View > Columns`, `File > Clear Playlist...`, `File > Open File Location`, `ComboBox` arrow keys, `Shift+F10` keyboard context menu, drag-and-drop onto playlist and video area, and queued adds during an active scan.
- [ ] **Face analysis consent, SFace default scan, and real erasure:** Verify first-use consent dialog blocks downloads/scans until accepted; run **Tools > Scan Playlist for Faces** with only MIT YuNet + Apache-2.0 SFace (confirming no `buffalo_l` download when age/gender is off); verify live detection creates zero files under `FaceAnalysisSnapshots\` and logs measured analyses/sec; run **Tools > Clear Face Data...** and verify clean erasure.
- [ ] **Screenshots (`1360×760`):** Recapture `docs/images/face-subjects.png` using synthetic/consented media (zero unattributed real-person portraits, accurate subject counts) and refresh `docs/images/main-window.png` if needed.
- [ ] **Windows 11 x64 & Narrator/NVDA audio pass:** Verify Windows 11 DWM caption tinting (`DWMWA_CAPTION_COLOR`) and run the 5-step listening walkthrough in [docs/accessibility.md](accessibility.md#manual-screen-reader-walkthrough-narrator--nvda).

---

## Historical Record: Release `v1.2.0` (Tag `ead1457`) — 2026-12-06

### Environment & Binary

- **OS:** Microsoft Windows 10 Pro x64 (`Microsoft Windows NT 10.0.19045.0`)
- **Binary tested:** Framework-dependent Release build `src/MediaPlayer/bin/Release/net10.0-windows7.0/MediaPlayer.exe` (`FileVersion 1.2.0.0`, pre-tag commit `ee0ee3a`; release tag commit `ead1457` subsequently updated documentation/workflow files only).
  - *Scope note:* The self-contained single-file `win-x64` release zip (`dotnet publish -c Release -p:PublishProfile=win-x64`) was produced by the GitHub Actions release workflow rather than executed locally during this walkthrough.
- **Profile isolation:** Fresh empty `MEDIAPLAYER_DATA_DIR` per session (zero pre-existing `settings.json`, `playlist.db`, `DiskCache`, or `Models`).
- **Sample media:** Four `CC-BY-4.0` FairFace multi-shot MP4 clips (`Four-Person Panel.mp4`, `Two-Person Dialogue.mp4`, `Single Subject Interview.mp4`, `Five-Subject Roundtable.mp4`) plus six procedural H.264/HEVC/VP9 demo clips.

### Executed Walkthrough Checks (`v1.2.0`)

| # | Scenario | Action & Verification | Result |
| --- | --- | --- | :---: |
| 1 | **Clean-profile first launch** | Launched `MediaPlayer.exe` with an empty `MEDIAPLAYER_DATA_DIR`. Confirmed `MainForm ready` in `Logs\app.log`, `playlist.db` created, **no** `Models\` folder or automatic model downloads, and `settings.json` saved with all 5 opt-in face flags (`FaceAnalysisEnabled`, `FaceAnalysisEstimateAgeGender`, `FaceAnalysisEstimateRace`, `FaceAnalysisAutoScanPlaylist`, `FaceAnalysisLinkAcrossVideos`) set to `false`. Closed cleanly with exit code `0`. | **PASS** |
| 2 | **Add clips, probe metadata, play & seek** | Passed 4 MP4 clips to `MediaPlayer.exe`. Confirmed all 4 rows populated with `ffprobe` metadata (`1280×720`, `h264`, durations), LibVLC playback started and looped cleanly across clips, and UIA `RangeValuePattern` exercised the `Seek` slider without error. | **PASS** |
| 3 | **Automated playlist face scan** | Enabled **View > Estimate Age and Gender** and **View > Estimate Race / Ethnicity** via Windows UI Automation, then invoked **Tools > Scan Playlist for Faces**. Confirmed `face_detection_yunet_2023mar.onnx` (640×640), `w600k_r50.onnx` (`batch=True`), `genderage.onnx`, and `fairface_ethnicity.onnx` loaded cleanly, and all `4/4` clips wrote `FaceScanHash`, calibrated `FaceSubjectsSummary`, and `14` subject records across `FaceSubjects` and `VideoFaceSubjects`. | **PASS** |
| 4 | **Playlist attribute & abstention search** | Filtered via `Playlist metadata filter`: `gender:female` returned `3` matching clips, `uncertain` returned `2` clips containing calibrated abstained attributes, and clicking **Clear** restored all `4/4` clips. | **PASS** |
| 5 | **Subject Manager rename & persistence** | Opened **Tools > Manage Face Subjects...**, selected the first stored subject, entered `Alex Rivera` in `Subject name`, clicked **Rename**, and closed the dialog. Verified `FaceSubjects` (`DisplayName = 'Alex Rivera'`, `IsUserEdited = 1`) and `MediaFiles.FaceSubjectsSummary` both persisted the custom name. | **PASS** |
| 6 | **One-click `Clear Face Data`** | Invoked **Tools > Clear Face Data...** and confirmed `Yes`. Verified `FaceSubjects = 0`, `VideoFaceSubjects = 0`, `RemainingHashes = 0`, and `DiskCacheFaceRows = 0` across `playlist.db` and `DiskCache\*_cache.db`, while all `4` `MediaFiles` playlist rows remained intact. | **PASS** |
| 7 | **UI visual checks (`1360×760`)** | Captured and inspected `main-window.png`, `face-subjects.png`, `thumbnails-filter.png`, `light-theme.png`, and `keyboard-shortcuts.png` (note: `face-subjects.png` is scheduled for replacement in `v1.3.0` with synthetic/consented media). | **PASS** |
| 8 | **Clean shutdown** | Sent `WM_CLOSE` to `MainForm`; verified exit code `0` and updated `settings.json` written atomically. | **PASS** |

### Not Covered in the `v1.2.0` Run

- **Windows 11 x64:** All checks ran on Windows 10 Pro `10.0.19045`.
- **Self-contained single-file `MediaPlayer-1.2.0-win-x64.zip` cold start:** Built by GitHub Actions; not tested interactively on a clean host during this run.
- **Full `CONTRIBUTING.md` playback matrix:** Rotation, audio normalization, subtitle/audio track switching, drag-and-drop onto child controls, and live spoken Narrator/NVDA listening were not part of the `v1.2.0` face-focused run and are tracked in the `v1.3.0` checklist above.
