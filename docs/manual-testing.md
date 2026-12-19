# Clean-Profile & UI-Automation Verification Record

This document records clean-profile UI-Automation-scripted and live-application verification runs for Media Player releases. Automated unit, database, UI-control, and smoke tests run via `dotnet test MediaPlayer.sln`; the clean-profile runs below cover live LibVLC rendering, Windows UI Automation (`System.Windows.Automation`), and user-facing release checks against the published single-file executable.

---

## Automated CI & Release Clean-Profile UI Automation Check (`windows-2025`, `v1.9.0` tag `2d1fcaf`) — 2026-12-19

- **Script:** [`tools/Test-CleanProfileUia.ps1`](../tools/Test-CleanProfileUia.ps1) executed inside `Publish and smoke-test win-x64` (`windows-2025`) of `v1.9.0` tagged-commit `main` push CI https://github.com/mkduncan/Media-Player/actions/runs/50426062657 (Job `155595907835`) and Release https://github.com/mkduncan/Media-Player/actions/runs/50430110976 (Job `155601200983`, against extracted `MediaPlayer-1.9.0-win-x64.zip`).
- **Sessions 1–4:** All four sessions passed with `USER_VER=7`, `SETTINGS_VER=9`, deterministic `UIA_CHECKED=18`, `UIA_EXCLUDED=4`, `UIA_UNNAMED=0`, `FOCUS_VERIFIED=18`, `FOCUS_TOTAL=18`, `PIC_SOUND_UIA=22`, `PIC_SOUND_FOCUS=22` (`Tab` to `Crop preset`, `Zoom to fill`, and `Deinterlace mode`), `Playback > Bookmarks` verified with 4 disabled items in S1 and 4 enabled items in S4 (`Add Bookmark...`, `Manage Bookmarks...`, `Next Bookmark`, `Previous Bookmark`), and Session 4 `BOOKMARK_NAV_KB_OK=True` exercising `Shift+F2` and `F2` via keyboard and verifying the elapsed-time label after each jump.
- **Result:** **`ALL_UIA_CHECKS_PASSED=True`**.

---

## Automated CI & Release Clean-Profile UI Automation Check (`windows-2025`, `v1.8.1` tag `06150bc`) — 2026-12-19

- **Script:** [`tools/Test-CleanProfileUia.ps1`](../tools/Test-CleanProfileUia.ps1) executed inside `Publish and smoke-test win-x64` (`windows-2025`) of `v1.8.1` tagged-commit `main` push CI https://github.com/mkduncan/Media-Player/actions/runs/50415941640 (Job `155558574739`) and Release https://github.com/mkduncan/Media-Player/actions/runs/50420012360 (Job `155567671819`, against extracted `MediaPlayer-1.8.1-win-x64.zip`).
- **Sessions 1–4:** All four sessions reported deterministic `UIA_CHECKED=18`, `UIA_EXCLUDED=4` (Sessions 2 and 4 stop playback and settle `Seek` at `0` before auditing), `UIA_UNNAMED=0`, `FOCUS_VERIFIED=18`, `FOCUS_TOTAL=18`, `USER_VER=6`, `SETTINGS_VER=9`, `PIC_SOUND_UIA=22`, `PIC_SOUND_FOCUS=22` (including `Tab` to `Crop preset`, `Zoom to fill`, and `Deinterlace mode`), matching the `10/10` dispatched CI determinism runs on PR #44 (`3ba8426`).
- **Result:** **`ALL_UIA_CHECKS_PASSED=True`**.

---

## Automated CI & Release Clean-Profile UI Automation Check (`windows-2025`, `v1.8.0` tag `a26a6ef`) — 2026-12-18

- **Script:** [`tools/Test-CleanProfileUia.ps1`](../tools/Test-CleanProfileUia.ps1) executed inside `Publish and smoke-test win-x64` (`windows-2025`) of `v1.8.0` tagged-commit `main` push CI https://github.com/mkduncan/Media-Player/actions/runs/50320647818 (Job `155229603575`) and Release https://github.com/mkduncan/Media-Player/actions/runs/50327461706 (Job `155246029323`, against extracted `MediaPlayer-1.8.0-win-x64.zip`).
- **Session 1 (clean empty `MEDIAPLAYER_DATA_DIR`):** `S1_PASS=True EXIT=0 USER_VER=6 SETTINGS_VER=9 RESUME=True CONSENT=False FACE_ON=False MODELS_COUNT=0 UIA_CHECKED=18 UIA_EXCLUDED=4 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 PIC_SOUND_UIA=22 PIC_SOUND_FOCUS=22 PIC_SOUND_TAB_160=True PLAYBACK_SUBMENUS_OK=True SEEK_SLIDER=True SEEK_PATTERNS=ValuePatternIdentifiers.Pattern` (reaches `Crop preset`, `Zoom to fill`, and `Deinterlace mode` strictly via `Tab`; opens `A-B Repeat`, `Timing & Delay`, `Subtitles`, `Deinterlace`, and `Bookmarks` submenus via keyboard; verifies `Bookmarks` table in `playlist.db`).
- **Session 2:** `S2_PASS=True EXIT=0 UIA_CHECKED=18 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 MEDIA_ADD=1 SUBJ_DECLINE=0 SUBJ_SCAN=2 HAS_MPDP=True DPAPI_PREFIX=4D5044500100000001000000D08C9DDF MODELS=face_detection_yunet_2023mar.onnx,face_recognition_sface_2021dec.onnx MEDIA_AFTER_CLEAR_PL=0 SUBJ_AFTER_CLEAR_PL=2 SUBJ_AFTER_CLEAR_FACE=0 VFS_AFTER_CLEAR_FACE=0`.
- **Session 3 (a forced high-contrast session via `MEDIAPLAYER_FORCE_HIGH_CONTRAST=1`):** `S3_HC_PASS=True EXIT=0 UIA_CHECKED=18 UIA_UNNAMED=0 SEEK_SLIDER=True FOCUS_VERIFIED=18 FOCUS_TOTAL=18`.
- **Session 4 (three-chapter MKV clip, keyboard chapters, playback tools, deinterlace & bookmarks):** `S4_CHAP_PASS=True EXIT=0 UIA_CHECKED=18 UIA_EXCLUDED=5 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 CHAPTERS_COUNT=3 CHAPTER_LIST_OK=True CHAPTER_NEXT_OK=True CHAPTER_PREV_OK=True CHAP_FOCUS_ASSERTED=True TOOLS_170_KB_OK=True` (including `D`, `Ctrl+D`, and `Ctrl+Shift+B`; note `UIA_EXCLUDED` still read `5` here vs `4` on `v1.7.1` / PR `#41` depending on `Seek`'s thumb position).
- **Result:** **`ALL_UIA_CHECKS_PASSED=True`**.

---

## Automated CI & Release Clean-Profile UI Automation Check (`windows-2025`, `v1.7.1` tag `787cf0d`) — 2026-12-18

- **Script:** [`tools/Test-CleanProfileUia.ps1`](../tools/Test-CleanProfileUia.ps1) executed inside `Publish and smoke-test win-x64` (`windows-2025`) of `v1.7.1` tagged-commit `main` push CI https://github.com/mkduncan/Media-Player/actions/runs/50305817393 (Job `155185700811`).
- **Session 1 (clean empty `MEDIAPLAYER_DATA_DIR`):** `S1_PASS=True EXIT=0 USER_VER=5 SETTINGS_VER=8 RESUME=True CONSENT=False FACE_ON=False MODELS_COUNT=0 UIA_CHECKED=18 UIA_EXCLUDED=4 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 PIC_SOUND_UIA=21 PIC_SOUND_FOCUS=21 PIC_SOUND_TAB_160=True PLAYBACK_SUBMENUS_OK=True SEEK_SLIDER=True SEEK_PATTERNS=ValuePatternIdentifiers.Pattern`.
- **Sessions 2–4:** All passed (`ALL_UIA_CHECKS_PASSED=True`; `S4_CHAP_PASS=True EXIT=0 UIA_CHECKED=18 UIA_EXCLUDED=4 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 CHAPTERS_COUNT=3 CHAPTER_LIST_OK=True CHAPTER_NEXT_OK=True CHAPTER_PREV_OK=True CHAP_FOCUS_ASSERTED=True TOOLS_170_KB_OK=True`).

---

## Automated CI & Release Clean-Profile UI Automation Check (`windows-2025`, `v1.7.0` tag `e87b85a`) — 2026-12-18

- **Script:** [`tools/Test-CleanProfileUia.ps1`](../tools/Test-CleanProfileUia.ps1) executed inside `Publish and smoke-test win-x64` (`windows-2025`) of `v1.7.0` tagged-commit `main` push CI https://github.com/mkduncan/Media-Player/actions/runs/50250120883 (Job `154991950358`).
- **Session 1 (clean empty `MEDIAPLAYER_DATA_DIR`):** `S1_PASS=True EXIT=0 USER_VER=5 SETTINGS_VER=8 RESUME=True CONSENT=False FACE_ON=False MODELS_COUNT=0 UIA_CHECKED=22 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 PIC_SOUND_UIA=21 PIC_SOUND_FOCUS=21 SEEK_SLIDER=True SEEK_PATTERNS=ValuePatternIdentifiers.Pattern`, confirming the `6` top-level `Playback` items (`Frame Step`, `Save Still Frame`, `Set Still Frame Folder...`, `A-B Repeat`, `Timing & Delay`, `Subtitles`) are enabled and keyboard-focusable *(nested submenus were not opened and `E`/`Shift+A`/`Shift+B`/`G`/`H` were not exercised in `v1.7.0`; `18/18` was a fixed list out of `22`–`23` counted elements)*.
- **Sessions 2–4:** All passed (`ALL_UIA_CHECKS_PASSED=True`; `S4_CHAP_PASS=True EXIT=0 UIA_CHECKED=22 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 CHAPTERS_COUNT=3 CHAPTER_LIST_OK=True CHAPTER_NEXT_OK=True CHAPTER_PREV_OK=True`).

---

## Automated CI & Release Clean-Profile UI Automation Check (`windows-2025`, `v1.6.0` tag `07d39ac`) — 2026-12-18

- **Script:** [`tools/Test-CleanProfileUia.ps1`](../tools/Test-CleanProfileUia.ps1) executed inside `Publish and smoke-test win-x64` (`windows-2025`) of `v1.6.0` tagged-commit `main` push CI https://github.com/mkduncan/Media-Player/actions/runs/50235267132 (Job `154939109329`).
- **Session 1 (clean empty `MEDIAPLAYER_DATA_DIR`):** `S1_PASS=True EXIT=0 USER_VER=5 SETTINGS_VER=7 RESUME=True CONSENT=False FACE_ON=False MODELS_COUNT=0 UIA_CHECKED=22 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 PIC_SOUND_UIA=21 PIC_SOUND_FOCUS=21 SEEK_SLIDER=True SEEK_PATTERNS=ValuePatternIdentifiers.Pattern` (including `Crop preset` and `Zoom to fill` in `Picture & Sound`, reached via `SetFocus()` rather than `Tab` in `v1.6.0`).
- **Sessions 2–4:** All passed (`ALL_UIA_CHECKS_PASSED=True`), matching the 4-session structure below (`18/18` focus in every session, `CHAPTERS_COUNT=3` keyboard list/next/previous in Session 4).

---

## Automated CI & Release Clean-Profile UI Automation Check (`windows-2025`, `v1.5.1` tag `98b4c8d`) — 2026-12-18

- **Script:** [`tools/Test-CleanProfileUia.ps1`](../tools/Test-CleanProfileUia.ps1) executed inside `Publish and smoke-test win-x64` (`windows-2025`) of `v1.5.1` tagged-commit `main` push CI https://github.com/mkduncan/Media-Player/actions/runs/50225061218 (Job `154915850749`). Every session confirmed focus via `SetFocus()` on a fixed list of `18` main-window controls (`12` core HWND controls + `6` `MenuBar` items) out of `22`–`23` counted interactive elements; the remaining `4`–`5` non-focusable elements were `Main menu` (`MenuBar`), internal Win32 `Slider` page-step buttons (`Large increase` / `Large decrease`, shifting between `1` and `2` on `Seek` when playback moves off zero), and `Metadata filter field`'s `Open` (`Button`). *(Status and time labels are `ControlType.Text` and are excluded by the counted control types.)*
- **Session 1 (clean empty `MEDIAPLAYER_DATA_DIR`):** Expanded `Playback` (`Resume Playback` and `Picture & Sound...` enabled/focusable; `Chapters` hidden without chaptered media), opened `Picture & Sound` via `Ctrl+E`, verified all `19` controls (`0` unnamed, enabled/focusable) with `AutomationElement.FocusedElement` landing on all `19/19`, closed via `Esc`, and recorded `S1_PASS=True EXIT=0 USER_VER=5 SETTINGS_VER=6 RESUME=True CONSENT=False FACE_ON=False MODELS_COUNT=0 UIA_CHECKED=22 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 PIC_SOUND_UIA=19 PIC_SOUND_FOCUS=19 SEEK_SLIDER=True SEEK_PATTERNS=ValuePatternIdentifiers.Pattern`.
- **Session 2 (consent gating, SFace-only scan, `MPDP` DPAPI encryption, `Clear Playlist`, `Clear Face Data`):** `S2_PASS=True EXIT=0 UIA_CHECKED=22 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 MEDIA_ADD=1 SUBJ_DECLINE=0 SUBJ_SCAN=2 HAS_MPDP=True DPAPI_PREFIX=4D5044500100000001000000D08C9DDF MODELS=face_detection_yunet_2023mar.onnx,face_recognition_sface_2021dec.onnx MEDIA_AFTER_CLEAR_PL=0 SUBJ_AFTER_CLEAR_PL=2 SUBJ_AFTER_CLEAR_FACE=0 VFS_AFTER_CLEAR_FACE=0`.
- **Session 3 (a forced high-contrast session via `MEDIAPLAYER_FORCE_HIGH_CONTRAST=1`):** `S3_HC_PASS=True EXIT=0 UIA_CHECKED=22 UIA_UNNAMED=0 SEEK_SLIDER=True FOCUS_VERIFIED=18 FOCUS_TOTAL=18`.
- **Session 4 (three-chapter MKV clip, keyboard chapter navigation):** Opened the generated 24 s 3-chapter MKV clip and exercised **Playback > Chapters** via keyboard (list selection, Next Chapter, Previous Chapter) -> `S4_CHAP_PASS=True EXIT=0 UIA_CHECKED=23 UIA_UNNAMED=0 FOCUS_VERIFIED=18 FOCUS_TOTAL=18 CHAPTERS_COUNT=3 CHAPTER_LIST_OK=True CHAPTER_NEXT_OK=True CHAPTER_PREV_OK=True`.
- **Result:** **`ALL_UIA_CHECKS_PASSED=True`**.

---

## Automated CI & Release Clean-Profile UI Automation Check (`windows-2025`, `v1.5.0` tag `bb13e3c`) — 2026-12-12

- **Script:** [`tools/Test-CleanProfileUia.ps1`](../tools/Test-CleanProfileUia.ps1) executed inside `Publish and smoke-test win-x64` (`windows-2025`) of `v1.5.0` tagged-commit `main` push CI https://github.com/mkduncan/Media-Player/actions/runs/48917883293 (Job `150452871638`).
- **Session 1 (clean empty `MEDIAPLAYER_DATA_DIR`):** Expanded `Playback` (`Resume Playback` and `Picture & Sound...` enabled/focusable; `Chapters` asserted hidden without chaptered media), opened `Picture & Sound` via `Ctrl+E`, verified all `19` controls (`0` unnamed, enabled/focusable) with `AutomationElement.FocusedElement` landing on `5` of `19` controls (`Brightness`, `Enable Equalizer`, `Equalizer preset`, `Reset Picture and Sound`, `Close`), closed via `Esc`, and recorded `S1_PASS=True EXIT=0 USER_VER=5 SETTINGS_VER=6 RESUME=True CONSENT=False FACE_ON=False MODELS_COUNT=0 UIA_CHECKED=22 UIA_UNNAMED=0 PIC_SOUND_UIA=19 PIC_SOUND_FOCUS=5 SEEK_SLIDER=True SEEK_PATTERNS=ValuePatternIdentifiers.Pattern`. (Recorded `v1.4.0` baseline at `1aa00d9` / `48893831483`: `USER_VER=4 SETTINGS_VER=5 CONSENT=False FACE_ON=False MODELS_COUNT=0 UIA_CHECKED=22 UIA_UNNAMED=0 SEEK_SLIDER=True SEEK_PATTERNS=ValuePatternIdentifiers.Pattern`.)
- **Session 2 (consent gating, SFace-only scan, `MPDP` DPAPI encryption, `Clear Playlist`, `Clear Face Data`):** `S2_PASS=True EXIT=0 MEDIA_ADD=1 SUBJ_DECLINE=0 SUBJ_SCAN=2 HAS_MPDP=True DPAPI_PREFIX=4D5044500100000001000000D08C9DDF MODELS=face_detection_yunet_2023mar.onnx,face_recognition_sface_2021dec.onnx MEDIA_AFTER_CLEAR_PL=0 SUBJ_AFTER_CLEAR_PL=2 SUBJ_AFTER_CLEAR_FACE=0 VFS_AFTER_CLEAR_FACE=0`. *(Note: Session 2 did not run per-control focus checks in `v1.5.0`.)*
- **Session 3 (a forced high-contrast session via `MEDIAPLAYER_FORCE_HIGH_CONTRAST=1`):** Verified `'High Contrast theme active (SystemColors)'` in `app.log`, `UIA_CHECKED=22 UIA_UNNAMED=0 SEEK_SLIDER=True`, enabled/keyboard-focusable status on 12 named controls, and `AutomationElement.FocusedElement` landing inside `5` of `12` targeted controls (`Playlist metadata filter`, `Play`, `Seek`, `Volume`, `Playlist`) -> `S3_HC_PASS=True EXIT=0 FOCUS_VERIFIED=5`.
- **Result:** **`ALL_UIA_CHECKS_PASSED=True`**. Runs in `.github/workflows/ci.yml` (`push` / `workflow_dispatch`) and `.github/workflows/release.yml` against the extracted self-contained `win-x64` archive.

---

## Automated CI & Release Clean-Profile UI Automation Check (`windows-2025`, `v1.3.3` `78d21cb`) — 2026-12-10

- **Script:** [`tools/Test-CleanProfileUia.ps1`](../tools/Test-CleanProfileUia.ps1) executed inside `Publish and smoke-test win-x64` (`windows-2025`) of `main` push CI https://github.com/mkduncan/Media-Player/actions/runs/48494061136 (Job `148982535631`) and inside `release.yml` https://github.com/mkduncan/Media-Player/actions/runs/48498126425 (Job `148985404828`, against extracted `MediaPlayer-1.3.3-win-x64.zip`, `sha256:7b8deaf86f6cd13d63fc81b00d35183f9c298aee53be70b36f16c76e72bfdb47`; first verified on `feat/1.3.3` `3ad6074` in CI https://github.com/mkduncan/Media-Player/actions/runs/48488696937).
- **Session 1 (clean empty `MEDIAPLAYER_DATA_DIR`):** `S1_PASS=True EXIT=0 USER_VER=4 SETTINGS_VER=4 CONSENT=False FACE_ON=False MODELS_COUNT=0 UIA_CHECKED=21 UIA_UNNAMED=0 SEEK_SLIDER=True SEEK_PATTERNS=ValuePatternIdentifiers.Pattern`.
- **Session 2 (consent gating, SFace-only scan, `MPDP` DPAPI encryption, `Clear Playlist`, `Clear Face Data`):** `S2_PASS=True EXIT=0 MEDIA_ADD=1 SUBJ_DECLINE=0 SUBJ_SCAN=2 HAS_MPDP=True DPAPI_PREFIX=4D5044500100000001000000D08C9DDF MODELS=face_detection_yunet_2023mar.onnx,face_recognition_sface_2021dec.onnx MEDIA_AFTER_CLEAR_PL=0 SUBJ_AFTER_CLEAR_PL=2 SUBJ_AFTER_CLEAR_FACE=0 VFS_AFTER_CLEAR_FACE=0`.
- **Result:** **`ALL_UIA_CHECKS_PASSED=True`**. Runs in every push/workflow_dispatch CI build and in `.github/workflows/release.yml` against the extracted self-contained `win-x64` release archive.

---

## Release `v1.3.1` (UI-Automation-Scripted Clean-Profile Verification on Exact Published Zip, Commit `f90da4c`) — 2026-12-07

### Environment & Published Binary

- **OS / Machine:** Microsoft Windows 10 Pro x64 (`10.0.19045.0`), Honor MagicBook laptop (`Intel Core i5-1135G7`, 4 physical cores / 8 logical threads).
- **Exact release archive verified:** `artifacts/publish/v1.3.1/MediaPlayer-1.3.1-win-x64.zip` (**`204,222,568` bytes**, **`SHA-256 = 971ccac1b6320058d8af17125a6e3ebe1b05dee9bf7ee831823ed2d8568d9f0a`**), built from clean commit `f90da4c` (application sources unchanged through the tagged release commit; zero diff under `src/`, `Directory.Build.props`, `Directory.Packages.props`, `LICENSE`, `THIRD-PARTY-NOTICES.txt`) and verified against `SHA256SUMS.txt`. Extracted contents: `MediaPlayer.exe` (`210,534,220` bytes), `LICENSE` (`1,065` bytes), `THIRD-PARTY-NOTICES.txt` (`44,745` bytes).
- **Automated published-exe smoke test:** `SmokeTests.BuiltExecutable_StartsReachesReadyAndShutsDownCleanly` with absolute `MEDIAPLAYER_SMOKE_EXE_PATH` pointing to the extracted `MediaPlayer.exe` — **PASS** (`1/1 passed, 0 skipped`, `26 s`, `artifacts/verification-logs/smoke-v131-f90da4c.trx`).
- **Verification method:** Automated clean-profile **Windows UI Automation (`System.Windows.Automation`) + Win32 modal dialog script** (not a manual sighted/narrator walkthrough; see `artifacts/verification-logs/uia-v131-f90da4c.log`).
- **Profile isolation & sample media:** Fresh empty `MEDIAPLAYER_DATA_DIR` per session; Session 2 used a locally rendered 4-second H.264 clip synthesized from the synthetic AI studio portrait documented in [docs/images/PROVENANCE.md](images/PROVENANCE.md).

### Executed UI-Automation-Scripted Checks (`v1.3.1`, Exact Archive `971ccac1...`)

| # | Scenario | Action & Verification | Result |
| --- | --- | --- | :---: |
| 1 | **Clean-profile cold start, schema v4, settings v4 & UIA tree audit** | Launched extracted `MediaPlayer.exe` with an empty `MEDIAPLAYER_DATA_DIR`. Confirmed `MainForm ready` in `Logs\app.log`, inspected `30` UIA interactive controls (`Button`, `Edit`, `ComboBox`, `Slider`, `List`, `MenuBar`, `MenuItem`) in the local `v1.3.1` Windows 10 run with **`0` unnamed controls** (compared against `21` interactive controls with `0` unnamed in the `v1.3.3` CI run and `22` interactive controls with `0` unnamed in `1aa00d9`), verified `Seek` exposes native `ControlType.Slider` and `ValuePatternIdentifiers.Pattern`, closed cleanly (`exit code 0`), verified `playlist.db` `PRAGMA user_version = 4`, `Models\` absent (`0` automatic downloads), and `settings.json` saved with `SettingsVersion = "4"`, `FaceAnalysisConsentAccepted = false`, and `FaceAnalysisEnabled = false`. | **PASS** |
| 2 | **Clip probe, live LibVLC playback & consent decline block** | Launched extracted `MediaPlayer.exe` with the synthetic studio clip (`MediaFiles = 1`, `ffprobe` metadata populated, LibVLC played to `EndReached`). Invoked `Tools > Scan Playlist for Faces` via UIA and clicked `No` on the first-use consent dialog; confirmed scanning was blocked (`FaceSubjects = 0`). | **PASS** |
| 3 | **Consent acceptance, SFace-only scan & DPAPI `MPDP` encryption** | Re-invoked `Tools > Scan Playlist for Faces` and clicked `Yes`. Confirmed only MIT YuNet (`face_detection_yunet_2023mar.onnx`) and Apache-2.0 SFace (`face_recognition_sface_2021dec.onnx`) loaded (`0` `buffalo_l` models), `FaceSubjects = 1`, and stored `EmbeddingBlob` began with `4D5044500100000001000000D08C9DDF` (`"MPDP"` v1 + Win32 `CryptProtectData` blob). | **PASS** |
| 4 | **`Clear Playlist` preserves face subjects (`D-1`)** | Invoked `File > Clear Playlist...` and clicked `Yes`. Confirmed `MediaFiles = 0` while stored `FaceSubjects = 1` remained intact. | **PASS** |
| 5 | **`Clear Face Data` clears face rows & clean exit** | Invoked `Tools > Clear Face Data...` and clicked `Yes`. Confirmed `FaceSubjects = 0` and `VideoFaceSubjects = 0`, then closed cleanly (`exit code 0`). | **PASS** |

### Not Covered in the Local `v1.3.1` Win10 Run

- **Windows 11 x64 (`DWMWA_CAPTION_COLOR`):** All local checks ran on Windows 10 Pro `10.0.19045`.
- **Live spoken Narrator / NVDA audio pass:** Automated UI Automation tree verification confirms names, roles, and patterns, but live spoken announcement cadence with Narrator/NVDA audio enabled has not yet been audited by ear (see [docs/accessibility.md](accessibility.md#manual-screen-reader-walkthrough-narrator--nvda)).

---

## Historical Record: Release `v1.3.0` (UI-Automation-Scripted Pre-Tag Run on `0482cd0`, NOT the Released `665a4da` Archive) — 2026-12-07

> **Post-release accuracy note (2026-12-07):** This walkthrough was UI-Automation-scripted against an earlier archive built at commit `0482cd0` (`SHA-256 = 60a9b213...`, pre-upgrade `ONNX Runtime 1.31.1` / `Microsoft.Data.Sqlite 10`). The archive later uploaded to GitHub Releases for `v1.3.0` (`SHA-256 = a142c84e...`, commit `665a4da`, `ONNX Runtime 1.32.0` / `Microsoft.Data.Sqlite 11.0.0`) was subsequently smoke-tested in [docs/VERIFICATION.md](VERIFICATION.md) Run 1 (`PASS`) and superseded by **`v1.3.1`** below.

### Environment & Binary Tested (`0482cd0`)

- **OS:** Microsoft Windows 10 Pro x64 (`Microsoft Windows NT 10.0.19045.0`)
- **Binary tested:** Pre-tag archive `MediaPlayer-1.3.0-win-x64.zip` (`188.8 MB`, `SHA-256 = 60a9b213c4c8fe0645541bced6c45c61baabd08f86afbf229789f8d51b7b2c8d`, commit `0482cd0`), extracted to a fresh directory (`MediaPlayer.exe`, `204.2 MB`, `LICENSE`, `THIRD-PARTY-NOTICES.txt`).
- **Automated smoke check:** `SmokeTests.BuiltExecutable_StartsReachesReadyAndShutsDownCleanly` (`PASS` on `0482cd0` locally; later also verified on the actual released `a142c84e...` archive with an absolute `MEDIAPLAYER_SMOKE_EXE_PATH` in `docs/VERIFICATION.md` Run 1).
- **Profile isolation:** Fresh empty `MEDIAPLAYER_DATA_DIR` per session (zero pre-existing `settings.json`, `playlist.db`, `DiskCache`, or `Models`).
- **Sample media:** Four procedural H.264 abstract clips (`Mandelbrot Deep Zoom.mp4`, `Aurora Radial Pulse.mp4`, `Horizon Gradient Study.mp4`, `SMPTE HD Reference.mp4`) plus three studio multi-shot MP4 clips synthesized from synthetic AI-generated studio portraits (see [docs/images/PROVENANCE.md](images/PROVENANCE.md); `Single Subject Interview.mp4`, `Two-Person Dialogue.mp4` with dual English/Spanish audio tracks and `.srt` sidecar, and `Three-Person Studio Panel.mp4`).

### Executed Walkthrough Checks (`v1.3.0`)

| # | Scenario | Action & Verification | Result |
| --- | --- | --- | :---: |
| 1 | **Self-contained zip checksum & clean-profile cold start** | Verified `MediaPlayer-1.3.0-win-x64.zip` against `SHA256SUMS.txt`, extracted to a fresh folder, and launched `MediaPlayer.exe` with an empty `MEDIAPLAYER_DATA_DIR`. Confirmed `MainForm ready` in `Logs\app.log`, `playlist.db` initialized at `PRAGMA user_version = 3`, **0** automatic model downloads, `settings.json` saved with all 5 opt-in face flags and `FaceAnalysisConsentAccepted` set to `false`, and clean exit code `0`. | **PASS** |
| 2 | **Playback, native UIA `Seek` slider, menus & playlist restore** | Loaded the 4 procedural clips, verified live LibVLC playback, `Repeat` (`Loop One`), UIA `Seek` (`ControlType.Slider`, `ValuePattern('50')`), and keyboard menus (`View > Sort By`, `View > Columns`, `File > Clear Playlist...`, `File > Open File Location`, `Playback > Audio Normalization > Volume normalizer / ReplayGain`, `Playback > Subtitles`, `Playback > Audio Track`). Relaunched with no CLI arguments and confirmed all 4 rows restored automatically from `playlist.db`. | **PASS** |
| 3 | **Multi-track audio & sidecar subtitle menus** | Loaded `Two-Person Dialogue.mp4` (dual audio + `.srt`). Confirmed **Playback > Audio Track** listed `Disable`, `Studio Mix (Silent) - [English]`, and `Reference Tone (440 Hz) - [Spanish]`, and **Playback > Subtitles** listed `Disable` and `Track 1`. | **PASS** |
| 4 | **First-use consent & permissive SFace-only scan** | Invoked **Tools > Scan Playlist for Faces**: declining the first-use consent dialog blocked scanning (`FaceSubjects = 0`); accepting proceeded with **only** MIT YuNet + Apache-2.0 SFace cached (zero `buffalo_l` download) and produced exact subject counts (`Single Subject Interview.mp4` -> `1 subject`, `Two-Person Dialogue.mp4` -> `2 subjects`, `Three-Person Studio Panel.mp4` -> `3 subjects`). | **PASS** |
| 5 | **Zero-disk live face analysis & logged rate** | Enabled **View > Enable Face Detection** during live playback across 3 runs. Confirmed **0** files written under `FaceAnalysisSnapshots\` and observed `Live face analysis throughput: 1.40–2.03 analyses/sec` in `Logs\app.log` (`2.03` over 20 frames / 9.84 s; `1.81` over 19 frames / 10.51 s; `1.40` over 14 frames / 10.00 s). | **PASS** |
| 6 | **Full-attribute rescan & compound metadata filter** | Enabled **View > Estimate Age and Gender** and **View > Estimate Race / Ethnicity**, invoked **Tools > Rescan Playlist for Faces**, and verified exact `1 / 2 / 3` subject counts with pooled-CDF age intervals and calibrated confidences. Exercised `Playlist metadata filter`: `gender:female` -> `3`, `gender:male` -> `2`, `race:east` -> `1`, **Clear playlist filter** -> `3`. | **PASS** |
| 7 | **Subject Manager rename & DPAPI embedding encryption** | Opened **Tools > Manage Face Subjects...**, renamed the first subject to `Elena Vance`, closed the dialog, and inspected `playlist.db`. Confirmed `FaceSubjects` persisted `DisplayName = 'Elena Vance'` (`IsUserEdited = 1`) and verified stored `EmbeddingBlob` headers begin with `4D5044500100000001000000D08C9DDF` (`"MPDP"` v1 envelope + Windows DPAPI `CRYPTPROTECT_BLOB`). | **PASS** |
| 8 | **One-click `Clear Face Data` byte-level erasure & clean exit** | Invoked **Tools > Clear Face Data...** and confirmed `Yes`, then closed via `WM_CLOSE`. Confirmed exit code `0`, `FaceSubjects = 0`, `VideoFaceSubjects = 0`, `RemainingHashes = 0`, all `3` `MediaFiles` rows intact, and a raw binary scan of `playlist.db` confirmed `'Elena Vance'` was absent (`RawDbContainsDeletedName = False`). | **PASS** |
| 9 | **Recaptured `1360×760` screenshots** | Captured and visually inspected refreshed `docs/images/main-window.png` (`Mandelbrot Deep Zoom.mp4`) and `docs/images/face-subjects.png` (synthetic AI studio portrait documented in [docs/images/PROVENANCE.md](images/PROVENANCE.md) with accurate `1 / 2 / 3` subject counts and wide `SeekTrackBar`). | **PASS** |

### Not Covered in the Local `v1.3.0` Win10 Run

- **Windows 11 x64 (`DWMWA_CAPTION_COLOR`):** All local checks ran on Windows 10 Pro `10.0.19045`.
- **Live spoken Narrator / NVDA audio pass:** Windows UI Automation tree roles, names, patterns, and keyboard navigation were verified interactively and in automated tests, but live spoken announcement cadence with Narrator/NVDA audio enabled has not yet been audited by ear (see [docs/accessibility.md](accessibility.md#manual-screen-reader-walkthrough-narrator--nvda)).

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
| 7 | **UI visual checks (`1360×760`)** | Captured and inspected `main-window.png`, `face-subjects.png`, `thumbnails-filter.png`, `light-theme.png`, and `keyboard-shortcuts.png` (`face-subjects.png` was subsequently replaced in `v1.3.0` with synthetic studio media). | **PASS** |
| 8 | **Clean shutdown** | Sent `WM_CLOSE` to `MainForm`; verified exit code `0` and updated `settings.json` written atomically. | **PASS** |

### Not Covered in the `v1.2.0` Run

- **Windows 11 x64:** All checks ran on Windows 10 Pro `10.0.19045`.
- **Self-contained single-file `MediaPlayer-1.2.0-win-x64.zip` cold start:** Built by GitHub Actions; not tested interactively on a clean host during that run (covered in `v1.3.0` above).
- **Full `CONTRIBUTING.md` playback matrix:** Rotation, audio normalization, subtitle/audio track switching, drag-and-drop onto child controls, and live spoken Narrator/NVDA listening were not part of the `v1.2.0` face-focused run.
