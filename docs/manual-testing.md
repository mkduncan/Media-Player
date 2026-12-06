# Manual Testing Record

This document records clean-profile manual and live-application verification runs for Media Player releases. Every check below was actually executed against a built `MediaPlayer.exe` binary under an isolated `MEDIAPLAYER_DATA_DIR` profile.

---

## Release `v1.2.0` — 2026-12-06

### Environment & Binary

- **OS:** Microsoft Windows 10 Pro x64 (`Microsoft Windows NT 10.0.19045.0`)
- **Binary tested:** Release build `src/MediaPlayer/bin/Release/net10.0-windows7.0/MediaPlayer.exe` (`FileVersion 1.2.0.0`, `ProductVersion 1.2.0+ee0ee3a...`)
  - *Honest note on self-contained publish:* The local offline NuGet cache held `10.0.14` self-contained runtime packs while the installed .NET SDK targeted `10.0.15` apphost/runtime packs, and the sandbox environment blocks online NuGet restore. The self-contained single-file `win-x64` release zip (`dotnet publish -c Release -p:PublishProfile=win-x64`) is built and verified in GitHub Actions (`.github/workflows/ci.yml` and `.github/workflows/release.yml`).
- **Profile isolation:** Fresh empty `MEDIAPLAYER_DATA_DIR` per session (zero pre-existing `settings.json`, `playlist.db`, `DiskCache`, or `Models`).
- **Sample media:** Four `CC-BY-4.0` FairFace multi-shot MP4 clips (`Four-Person Panel.mp4`, `Two-Person Dialogue.mp4`, `Single Subject Interview.mp4`, `Five-Subject Roundtable.mp4`) plus six procedural H.264/HEVC/VP9 demo clips for screenshot verification.

### Executed Walkthrough Checks

| # | Scenario | Action & Verification | Result |
| --- | --- | --- | :---: |
| 1 | **Clean-profile first launch** | Launched `MediaPlayer.exe` with an empty `MEDIAPLAYER_DATA_DIR`. Confirmed `MainForm ready` in `Logs\app.log`, `playlist.db` created, **no** `Models\` folder or automatic model downloads, and `settings.json` saved with all 5 opt-in face flags (`FaceAnalysisEnabled`, `FaceAnalysisEstimateAgeGender`, `FaceAnalysisEstimateRace`, `FaceAnalysisAutoScanPlaylist`, `FaceAnalysisLinkAcrossVideos`) set to `false`. Closed cleanly with exit code `0`. | **PASS** |
| 2 | **Add clips, probe metadata, play & seek** | Passed 4 MP4 clips to `MediaPlayer.exe`. Confirmed all 4 rows populated with `ffprobe` metadata (`1280×720`, `h264`, durations), LibVLC playback started and looped cleanly across clips, and UIA `RangeValuePattern` exercised the `Seek position` slider without error. | **PASS** |
| 3 | **Automated playlist face scan** | Enabled **View > Estimate Age and Gender** and **View > Estimate Race / Ethnicity** via Windows UI Automation, then invoked **Tools > Scan Playlist for Faces**. Confirmed `face_detection_yunet_2023mar.onnx` (640×640), `w600k_r50.onnx` (`batch=True`), `genderage.onnx`, and `fairface_ethnicity.onnx` loaded cleanly, and all `4/4` clips wrote `FaceScanHash`, calibrated `FaceSubjectsSummary`, and `14` subject records across `FaceSubjects` and `VideoFaceSubjects`. | **PASS** |
| 4 | **Playlist attribute & abstention search** | Filtered via `Playlist metadata filter`: `gender:female` returned `3` matching clips, `uncertain` returned `2` clips containing calibrated abstained attributes, and clicking **Clear** restored all `4/4` clips. | **PASS** |
| 5 | **Subject Manager rename & persistence** | Opened **Tools > Manage Face Subjects...**, selected the first stored subject, entered `Alex Rivera` in `Subject name`, clicked **Rename**, and closed the dialog. Verified `FaceSubjects` (`DisplayName = 'Alex Rivera'`, `IsUserEdited = 1`) and `MediaFiles.FaceSubjectsSummary` both persisted the custom name. (Note: exercising this workflow via UIA also uncovered and drove a fix deferring modal menu dialog launches via `BeginInvoke` so screen-reader / UIA `InvokePattern` never blocks on modal loops.) | **PASS** |
| 6 | **One-click `Clear Face Data`** | Invoked **Tools > Clear Face Data...** and confirmed `Yes`. Verified `FaceSubjects = 0`, `VideoFaceSubjects = 0`, `RemainingHashes = 0`, and `DiskCacheFaceRows = 0` across `playlist.db` and `DiskCache\*_cache.db`, while all `4` `MediaFiles` playlist rows remained intact. | **PASS** |
| 7 | **UI polish & screenshots (`1360×760`)** | Recaptured and visually inspected all five `1360×760` screenshots (`main-window.png`, `face-subjects.png`, `thumbnails-filter.png`, `light-theme.png`, `keyboard-shortcuts.png`): verified zero dotted focus rectangle on `"Playback"` in Keyboard Shortcuts, crisp WCAG-visible borders on `"All fields"` and the filter input in both Light and Dark themes, and calibrated age ranges + `"uncertain"` abstention visible in the `Face Subjects` column without transport-bar clipping. | **PASS** |
| 8 | **Clean shutdown** | Sent `WM_CLOSE` to `MainForm`; verified exit code `0` and updated `settings.json` written atomically. | **PASS** |

### Not Verified Locally (Owner Checklist Before Public Release)

The following items could not be executed in this environment and should be verified by the owner when cutting the public `v1.2.0` release:

- **Windows 11 x64:** No Windows 11 host was available in this environment (all tests ran on Windows 10 Pro `10.0.19045`); confirm DWM caption tinting (`DWMWA_CAPTION_COLOR`) and release zip extraction on Windows 11.
- **Self-contained single-file `MediaPlayer-1.2.0-win-x64.zip` cold start:** Verify the GitHub Actions release/CI artifact extracts LibVLC and passes `SHA256SUMS.txt` checksum verification cleanly.
- **Live spoken screen-reader audio pass (Narrator / NVDA):** UI Automation names, patterns, and non-blocking modal invocation were verified programmatically; perform the 5-step listening walkthrough in [docs/accessibility.md](accessibility.md#manual-screen-reader-walkthrough-narrator--nvda) with audio enabled.
