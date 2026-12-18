# Media Player Conformance Ledger

Tracks every defect (`D-1..D-21`, `D-6b`, legacy plaintext, `N-1..N-13`) and every requirement item from the conformance audit (Appendix 1: player, library, playlists, persistence, accessibility, security; Appendix 2: face analysis, evaluation, privacy, models, licences; Part A: CI, licensing, features, release hygiene) through **`v1.5.0`**.

**Rule 16 Status Vocabulary** (no other statuses are permitted):
- `open` — not yet fixed or unverified with no code change landed
- `implemented` — code/test landed on `fix/1.3.1`, awaiting final clean-tree full-suite verification record in `docs/VERIFICATION.md`
- `verified` — clean-tree run recorded in [docs/VERIFICATION.md](VERIFICATION.md) on a commit containing the change passed the guarding test (with Rule 17 revert proof where applicable)
- `closed-doc` — closed by correcting specification or documentation
- `closed` — accepted historical deviation closed by recorded owner decision
- `owner-decision` — resolved by a recorded owner decision (see [docs/VERIFICATION.md](VERIFICATION.md#owner-decisions-delegated)) or waiting on owner external action (e.g., re-enabling GitHub Actions CI / remote repository settings)

---

## Round-1 & Round-2 Defects (`D-1..D-21`, `D-6b`, Legacy Plaintext, `N-1..N-13`)

### Priority Safety, Privacy, Benchmark & Player Defects (`D-1..D-21`, `D-6b`, Legacy Plaintext)

| ID | Defect | Status | Commit | Guarding Test & Rule 17 Revert Proof (`docs/VERIFICATION.md`) |
| --- | --- | --- | --- | --- |
| D-1 | Clear / Open Playlist silently deleted all `FaceSubjects` including renamed ones | `verified` | `ecd8736` | `PrivacyAndDataLossTests.ClearAndOpenPlaylist_PreserveStoredAndRenamedFaceSubjects_D1` (Run 3; Rule 17 failing-first `step3-failing-first.trx`) |
| D-2 | Cleared or removed files resurrected on next launch after active scan finished | `verified` | `ecd8736` | `PrivacyAndDataLossTests.AddRemoveAndClearPlaylist_SyncPlaylistDatabaseImmediately_AndDoNotResurrectRemovedItems_D2_D3` (Run 3; Rule 17 revert `step3-rule17-revert-d2d3.trx`) |
| D-3 | Added files reached `playlist.db` only after scan finished | `verified` | `ecd8736` | `PrivacyAndDataLossTests.AddRemoveAndClearPlaylist_SyncPlaylistDatabaseImmediately_AndDoNotResurrectRemovedItems_D2_D3` (Run 3; Rule 17 revert `step3-rule17-revert-d2d3.trx`) |
| D-4 | First `v1.3` launch restored every historical file ever added since `v1.0` | `verified` | `ecd8736` | `PrivacyAndDataLossTests.V12SchemaFixtureMigration_MigratesCleanlyWithoutRestoringLegacyHistoricalRows_D4_Rule7` (Run 3; Rule 17 failing-first `step3-failing-first.trx`) |
| D-5 | CI smoke step used relative `MEDIAPLAYER_SMOKE_EXE_PATH` | `verified` | `4fdf499` | `SmokeTests.ResolveBuiltExecutablePath_HandlesRelativeAndAbsolutePaths` + absolute path in `ci.yml`/`release.yml` (Run 1 & Run 2) |
| D-6 | Unit suite imported `fetch_eval_data.py` requiring third-party `numpy`/`requests`/`PIL` | `verified` | `4fdf499` | `FaceEvalHarnessTests.FetchEvalDataScript_EnforcesDisjointFastSplit_AndExitsNonZeroOnSingleByteCorruption` blocks third-party imports in `sys.modules` (Run 2; Rule 17 revert failed with `ModuleNotFoundError` on `665a4da`) |
| D-6b | Scroll-time thumbnails raced coordinator on `.partial.png` | `verified` | `6194d5c` | `Step6HardeningTests.ThumbnailCache_ConcurrentRequestsForSameVideo_DeduplicateAndUseUniqueTempFiles_D6b` (Run 6; Rule 17 revert `step6-rule17-revert.trx`) |
| D-7 | Upgraded `v1.2` users bypassed consent dialog on restored face flags / live loop | `verified` | `ecd8736` | `PrivacyAndDataLossTests.UpgradedV12Settings_SuppressFaceFlagsAndBlockLiveLoopUntilConsentAccepted_D7` (Run 3; Rule 17 revert `step3-rule17-revert-4.trx`) |
| D-8 | `Clear Face Data` did not cancel running face scan or live loop | `verified` | `ecd8736` | `PrivacyAndDataLossTests.ClearAllFaceData_CancelsActiveFaceScanAndLiveLoopBeforeClearing_D8` (Run 3; Rule 17 revert `step3-rule17-revert-4.trx`) |
| D-9 | `PRAGMA wal_checkpoint(TRUNCATE)` busy flag ignored | `verified` | `ecd8736` | `PrivacyAndDataLossTests.VerifyWalCheckpointTruncate_ThrowsWhenDatabaseRemainsBusy_D9` (Run 3; Rule 17 revert `step3-rule17-revert-4.trx`) |
| Legacy plaintext | `v1.0–v1.2` plaintext embedding blobs never re-encrypted on upgrade | `verified` | `ecd8736` | `PrivacyAndDataLossTests.PlaylistDatabaseMigrationV4_ReencryptsLegacyPlaintextEmbeddingsAndVacuums` (`user_version = 4`, Run 3; Rule 17 failing-first `step3-failing-first.trx`) |
| D-10 | ArcFace 512-d → SFace 128-d switch orphaned `v1.2` custom subject names | `verified` | `ecd8736` | `PrivacyAndDataLossTests.RescanWithDifferentEmbeddingDimension_RelinksUserEditedV12SubjectByVideoRank_D10` (Run 3; Rule 17 failing-first `step3-failing-first.trx`; owner choice **5B(i)**) |
| D-11 | Whole-video scan held up to 300 decoded 1280-px `Bitmap`s (~1 GB) in memory | `verified` | `b430fc5` | `Step6HardeningTests.PlaylistFaceScanner_StreamingLongVideos_BoundsPeakLiveBitmapsToOne_D11` (30 min & 3 h clips, `peakLive <= 1`, Run 6; Rule 17 revert `step6-rule17-revert.trx`) |
| D-12 | SFace cosine thresholds not refitted on large disjoint labelled pairs | `verified` | `78f8310`, `dfe6158` | Disjoint `pairs_cal` (`80` identities, `475` genuine / `49,928` impostor pairs, `0.0020%` FMR resolution) committed in `docs/eval/v1.3.1-grouping-fit-sface.json` & `arcface.json`; guarded by `FaceEvalHarnessTests` (`impostor_pairs >= 40_000`) |
| D-13 | Dropped GT observations scored as cluster `"0"`; spurious false-positive clusters unpenalized | `verified` | `78f8310` | `FaceEvalHarnessTests.ComputeClusteringMetrics_PenalizesDroppedObservationsAndSpuriousPredictedSubjects` (Run 4) |
| D-14 | Template fitting read `test_025` instead of `calibration_025` | `verified` | `8d1eeb3`, `d128b24` | `Program.cs` enforces `calibration_025` only; clean-tree `docs/eval/v1.3.1-fairface-template-fit.json` (`n = 348`) verified by `FaceEvalHarnessTests` |
| D-15 | Accuracy floors lowered below `ead1457` and ECE ceilings raised to `0.14` | `verified` | `78f8310` | `tools/FaceEval/accuracy-floor.json` restored `>= ead1457` on all 11 original keys + `0.08`/`0.06` ECE ceilings + `0.85` gender coverage; locked by `FaceEvalHarnessTests.AccuracyFloorChecker_PassesValidFloorFile_AndRejectsMisspelledOrMissingKeys` and proven to fail on `baseline-v130-on-pinned.json` (`dfe6158`, `RC=1`) and raised-floor proof (`7affb4d`, `RC=1`) |
| D-16 | Live `PrintWindow` ran off UI thread with no black-frame check | `verified` | `b430fc5` | `Step6HardeningTests.LiveFaceAnalysis_DetectsConsecutiveBlackFramesAndSurfacesHardwareSurfaceWarning_D16` + UI-thread marshalling via `RunOnUiThreadAsync` + `CreateForLiveAnalysis` (Run 6; Rule 17 revert `step6-rule17-revert.trx`) |
| D-17 | Startup SQLite quarantine notice overwritten by `"Ready"` / missing post-open recovery in delete/clear | `verified` | `6194d5c` | `Step6HardeningTests.MainForm_PreservesStartupDatabaseQuarantineNoticeAfterReady_AndDeleteClearRecoverFromCorruption_D17` (Run 6; Rule 17 revert `step6-rule17-revert.trx`) |
| D-18 | Concurrent folder add and probe scans cancelled each other | `verified` | `6194d5c`, `742d4d1` | `Step6HardeningTests.ScanDirectoryAndAddPaths_QueueBehindActiveMediaScanWithoutCancellingFirst_D18_App1A5` (Run 6; Rule 17 revert `step6-rule17-d18-b12.trx`) |
| D-19 | JSON playlist export over 16 MB silently stripped all metadata | `verified` | `6194d5c` | `Step6HardeningTests.PlaylistFilesSave_Exceeding16Mb_ThrowsInsteadOfSilentlyStrippingMetadata_D19` (Run 6; Rule 17 revert `step6-rule17-revert.trx`) |
| D-20 | `SettingsVersion` stayed `"3"`, rewriting newer settings files as `"3"` | `verified` | `ecd8736`, `ae5fa9e`, `bb13e3c`, `ed273c7` | `PrivacyAndDataLossTests.D20_UserSettings_BumpsVersionTo7_AndPreservesNewerFileVersionWithoutDowngrade` (bumped `"4"` in v1.3.1, `"5"` in v1.4.0, `"6"` in v1.5.0, `"7"` for crop & zoom in v1.6.0; prior `To6` tag CI `48917883293`) |
| D-21 | Custom `SeekTrackBar` `AccessibleObject` risked losing native `Slider` / `RangeValue` | `verified` | `6f632d0`, `6194d5c` | `PlaybackBackendAndConformanceTests.DragSeek_RespectsPlaybackSemaphore_AndProgrammaticSeekBarChangeSeeksWithTimeAccessibleValue` + keyboard `Scroll` check (`App1-A2`) |

### Round-2 New Defects (`N-1..N-13`)

| ID | Defect | Status | Commit | Resolution & Verification |
| --- | --- | --- | --- | --- |
| N-1 | Released `v1.3.0` binary (`a142c84e`) unverified (walkthrough ran on `60a9b213`) | `verified` | `f90da4c` | Baseline smoke ran on `a142c84e` (Run 1); `v1.3.1` published zip (`971ccac1...`, `204,222,568` bytes) built from clean `f90da4c` and verified via both `SmokeTests` (`smoke-v131-f90da4c.trx`) and two-session UIA script (`uia-v131-f90da4c.log`, Run 7 & `docs/manual-testing.md`) |
| N-2 | Accuracy floors loosened to fit observed results (`0.08 → 0.14`) | `verified` | `78f8310` | Restored `>= ead1457` + `0.08`/`0.06` ECE ceilings; CI updated to full `n = 700` pinned `test_125` (`b430fc5`); verified on `v1.3.1.json` (`7affb4d`, `RC=0`) |
| N-3 | Unreported `v1.3.0` coverage/top-1 regression vs `ead1457` (gender `-11.1 pts` / `-8.7 pts`) | `verified` | `7b65c88` | Published clean-tree `baseline-ead1457.json` vs `baseline-v130-on-pinned.json`; fixed discontinuous `ScorePose` yaw cliff -> recovered `+8.9 pts` gender top-1 & coverage (`ablation-1-quality-gate.json`) |
| N-4 | Multiple accuracy changes bundled in one commit (`8d1eeb3`) without before/after | `verified` | `7b65c88..9564509` | Evaluated 4 clean-tree changes one at a time (`ablation-1`..`ablation-4`), keeping only justified changes |
| N-5 | Dependency upgrades (`Sqlite 11.0.0`/`SQLitePCLRaw 3.0.5`, `OnnxRuntime 1.32.0`, `xunit.runner 4.0.2`) unverified | `verified` | `665a4da`, `7affb4d` | Full xUnit TRX (`384/384`), SQLitePCLRaw 3.0.5 migration/corruption/erasure subset (Run 1), and all clean-tree `v1.3.1` `FaceEval` runs (`OnnxRuntimeVersion: 1.32.0.0`, `SqliteVersion: 11.0.0.0`) recorded in `docs/VERIFICATION.md` |
| N-6 | Scoring-set-tuned `<= 112 px` tile cap & center-in-box rule without cap test | `verified` | `9564509` | Reverted both (`ComputeMaxTileFacePx` restored to `max(140, min*0.28)`, `OverlapsBaseDetection` `IoMin >= 0.45` only) with unit tests; clean-tree `ablation-4-tile-revert.json` & `v1.3.1.json` (`85.7%` F1) |
| N-7 | ADR-007 credited tile cap with live-clip bokeh fix (live path has no tiling) | `closed-doc` | `fix/1.3.1` | Removed misleading claim from `docs/decision-log.md` (`ADR-007`/`ADR-008`) and `CHANGELOG.md` |
| N-8 | Eval JSON records mislabelled dirty-tree runs with `HEAD` | `verified` | `78f8310` | Added `EvalProvenance.IsDirtyTree` + dirty-tree refusal on `--write-json`; guarded by `FaceEvalHarnessTests.ValidateCleanTreeForCommittedRecord_RefusesDirtyWriteJson_UnlessAllowDirty` |
| N-9 | Enum `DlibPadding025` misnamed; `FaceAttributeAggregator` header cited nonexistent file & stale "weighted median + IQR" | `verified` | `78f8310`, `d15a9a1` | Renamed enum to `FairFaceFitted025`; updated `FaceAttributeAggregator` header to `docs/eval/v1.3.1-calibration-fit.json` and accurate pooled-CDF description |
| N-10 | `ScannerVersion` 2 → 3 forced rescan, triggering D-10 name loss | `verified` | `ecd8736` | Fixed `D-10` deterministic per-video relinking + embedding migration so forced rescan preserves `v1.2` custom names |
| N-11 | `SeekTrackBar` `AccessibleDescription` updates on every position tick | `closed-doc` | `6f632d0`, `fix/1.3.1` | Documented native percent `ValuePattern` + formatted `"mm:ss / mm:ss"` `AccessibleDescription` honestly in `docs/accessibility.md` |
| N-12 | Substring-only doc-vs-JSON test & circular floor test | `verified` | `c42eb55`, `f90da4c` | Upgraded `FaceEvalHarnessTests` to anchored Markdown table-row Regex assertions and non-circular floor assertions (`v1.3.1` passes AND `baseline-v130-on-pinned` fails); verified in full TRX `409/409` (Run 7) |
| N-13 | Unrecorded direct push / tag / release & unrecorded `v1.1.0`/`v1.2.0` note edits | `closed` | `5ab87e7` | 2026-12-10: Owner accepted the old unrecorded pushes and release-note edits as a historical deviation; published history stays as is, and the release gate now prevents a repeat. |

---

## Appendix 1: Player, Library, Playlists, Persistence, Accessibility, Security

### (B) Deviations

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App1-B1 | F1 / SEC-R5 | Reject UNC, `file://host`, device/extended paths in playlists; check extension before `File.Exists` | `verified` | `a391ff4` | `PlaylistFilesTests.Parse_RejectsUncDeviceExtendedAndRemoteFileUriPathsInAllFormats`, `NormalizeEntries_RejectsNonLocalPathsAndClampsExtremeDuration` (Run 1) |
| App1-B2 | F2 / RD-R3 | Resolve `ffprobe`/`ffmpeg` explicitly from `PATH` (no CWD / `ffmpeg.config.json`) | `verified` | `efb8d9a` | `FfmpegProcessRunnerTests.FfmpegBinaryResolver_IgnoresCurrentWorkingDirectoryAndConfigFile`, `FfmpegBinaryResolver_ReturnsNullWhenPathHasNoMatch` (Run 1) |
| App1-B3 | F3 / RD-R39 | Play order follows visible filtered playlist | `verified` | `110b7c0` | `PlaybackBackendAndConformanceTests.PlaybackNavigation_GetNextVisibleIndex_FollowsFilteredVisibleOrder`, `MainForm_PlaybackSeam_CoversTransportRepeatErrorsSeekSpeedAndTracks` (Run 1) |
| App1-B4 | F5 / RD-R50 | Queue additions / Explorer forwards during active scan without cancelling | `verified` | `110b7c0`, `6194d5c`, `742d4d1` | `PlaybackBackendAndConformanceTests.ProcessPlaylistEntries_QueuesSecondBatchWhileFirstScanIsRunning`, `Step6HardeningTests.ScanDirectoryAndAddPaths_QueueBehindActiveMediaScanWithoutCancellingFirst_D18_App1A5` (Run 6) |
| App1-B5 | F8 / ARCH-R14 | LibVLC callbacks post to UI thread before reading `IsPlaying` | `verified` | `110b7c0` | `PlaybackBackendAndConformanceTests.LibVlcCallbacks_NeverCallBackendIsPlayingOnCallbackThread` (Run 1) |
| App1-B6 | F15 / ARCH-R15 | Serialize drag seeks through `_playbackSemaphore` | `verified` | `110b7c0` | `PlaybackBackendAndConformanceTests.DragSeek_RespectsPlaybackSemaphore_AndProgrammaticSeekBarChangeSeeksWithTimeAccessibleValue` (Run 1) |
| App1-B7 | F9 / RD-R18 | Honest audio normalization labels ("Volume normalizer", "ReplayGain") | `verified` | `110b7c0` | `AudioNormalizationTests.DescribeAudioNormalization_UsesHonestNonLufsLabels` (Run 1) |
| App1-B8 | F14 / RD-R33, ARCH-R29 | Report `MaxEntries` truncation on import (incl. drag-drop/Explorer) and stop stripping JSON metadata over 16 MB | `verified` | `f149e9a`, `6194d5c` | `PlaylistFilesTests.ParseM3uWithReport_FlagsTruncationAboveMaxEntries`, `ParseJsonWithReport_FlagsTruncationAboveMaxEntries`, `Save_RejectsMoreThanMaxEntries`, `Step6HardeningTests.PlaylistFilesSave_Exceeding16Mb_ThrowsInsteadOfSilentlyStrippingMetadata_D19` (Run 6) |
| App1-B9 | F7 / A11Y-R7, A11Y-R11 | Filter `ComboBox` keeps arrow/typing keys; `WM_CONTEXTMENU` supports `lParam = -1`; Thumbnails `Left`/`Right` | `verified` | `ccdd545` | `UiInputFocusTests.ShouldDefer_WhenDropDownListComboBoxFocused`, `UiConformanceTests.PlaylistListView_KeyboardContextMenuLParamMinusOne_IsNotSuppressed_AndDropDownComboBoxKeepsKeys` (Run 1) |
| App1-B10 | F17 / RD-R1 | Target Windows 10/11 only (`TargetFramework`, `SupportedOSPlatformVersion`, `app.manifest`) | `verified` | `ccdd545` | `UiConformanceTests.AssemblyAndManifest_TargetWindows10And11Only` (Run 1) |
| App1-B11 | F29 / CON-R5 | Ellipses on dialog menu items (`Keyboard Shortcuts...`, `About Media Player...`, `Clear Playlist...`) | `verified` | `ccdd545` | `UiConformanceTests.MainMenu_SortByDuration_UpdatesSortStack_AndExposesKeyboardMenuItemsAndEllipses` (Run 1) |
| App1-B12 | F28 / SEC-R10 | Fixed-buffer bounded pipe read (4 MB total cap, 10 s timeout), synchronous pipe arming, catch-all callback guard | `verified` | `110b7c0`, `6194d5c` | `SingleInstanceChannelTests.OversizedPayloadAndThrowingCallback_DoNotCrashPipeServer`, `TrySend_WithNoArguments_StillReachesTheListener`, `Step6HardeningTests.SingleInstanceChannel_EnforcesTotalPayloadCapAndReadTimeout_App1B12` (Run 6; Rule 17 `step6-rule17-d18-b12.trx`) |

### (A) Missing Functionality

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App1-A1 | F7 / A11Y-R7 | Main-menu keyboard access: `View > Sort By`, `View > Columns`, `File > Clear Playlist...`, `File > Open File Location` | `verified` | `ccdd545` | `UiConformanceTests.MainMenu_SortByDuration_UpdatesSortStack_AndExposesKeyboardMenuItemsAndEllipses` (Run 1) |
| App1-A2 | F18 / A11Y-R15 | Seek slider operable via keyboard (`Scroll`) and UIA (`Slider` role + `"mm:ss / mm:ss"` description) & 120 px min width | `verified` | `6f632d0`, `6194d5c` | `PlaybackBackendAndConformanceTests.DragSeek_RespectsPlaybackSemaphore_AndProgrammaticSeekBarChangeSeeksWithTimeAccessibleValue`, `Step6HardeningTests.SeekTrackBar_KeyboardScroll_SeeksPlaybackAndUpdatesAccessibleTime_App1A2` (Run 6) |
| App1-A3 | F4 / RD-R83 | Restore playlist from `playlist.db` on startup; sync adds/removes/clear; preserve face subjects on Clear/Open | `verified` | `f149e9a`, `ecd8736` | `PrivacyAndDataLossTests` (`D1`, `D2_D3`, `D4_Rule7`, Run 3) |
| App1-A4 | F6 / RD-R45 | Reload evicted thumbnails for visible rows on scroll without racing `.partial.png` | `verified` | `ccdd545`, `6194d5c` | `UiConformanceTests.Thumbnails_ReloadEvictedVisibleRowsBeyond200Cap_FromDiskCache`, `Step6HardeningTests.ThumbnailCache_ConcurrentRequestsForSameVideo_DeduplicateAndUseUniqueTempFiles_D6b` (Run 6) |
| App1-A5 | F13 / RD-R28, RD-R29, ARCH-R18 | Folder enumeration (menu, drag-drop, Explorer) runs as cancellable `BackgroundWorkKind.MediaScan` job | `verified` | `110b7c0`, `6194d5c`, `742d4d1` | `Step6HardeningTests.ScanDirectoryAndAddPaths_QueueBehindActiveMediaScanWithoutCancellingFirst_D18_App1A5` (Run 6; Rule 17 `step6-rule17-d18-b12.trx`) |
| App1-A6 | F16 / RD-R55, SEC-R12 | Notify user on open-time/post-open DB quarantine and recover from codes 11 & 26 | `verified` | `110b7c0`, `6194d5c` | `PlaybackBackendAndConformanceTests.Databases_RecoverFromPostOpenCode11PageCorruption_AndNetworkCacheUsesTruncateJournal`, `Step6HardeningTests.MainForm_PreservesStartupDatabaseQuarantineNoticeAfterReady_AndDeleteClearRecoverFromCorruption_D17` (Run 6) |
| App1-A7 | F19 | Save playlist column widths alongside order and visibility (`SettingsVersion = 5`) | `verified` | `ae5fa9e`, `bb13e3c`, `ed273c7` | `ColumnWidthPersistenceTests`, `PrivacyAndDataLossTests.D20_UserSettings_BumpsVersionTo7_AndPreservesNewerFileVersionWithoutDowngrade` (introduced at `SettingsVersion = 5` in `v1.4.0`, now bumped to `7`) |
| App1-A8 | A11Y | Windows High Contrast `SystemColors` adaptation, live `UserPreferenceChanged` switching, and forced high-contrast UIA session | `verified` | `484af4d`, `1aa00d9`, `b9a28a2`, `4d6375c`, `98b4c8d` | `HighContrastThemeTests` (rendered pixel sampling on grid, seek bar, and `KeyboardShortcutsForm` named rows within `±4`, `v1.5.1` tag CI `50225061218`), `tools/Test-CleanProfileUia.ps1` forced high-contrast session (`FOCUS_VERIFIED=18/18` in `v1.5.1` tag CI `50225061218`; `v1.5.0` checked `5/12`) |
| App1-A9 | 1.5.0 | Per-file playback resume (`playlist.db` `user_version = 5`, `Playback > Resume Playback`, skip first 5 s / last 5%, `Tools > Clean Cache...` clear) | `verified` | `bb13e3c` | `PlaybackFeatures150Tests` + `ChapterAndResumeIntegrationTests` + Session 1 UIA (`USER_VER=5 RESUME=True`, tag CI `48917883293`) |
| App1-A10 | 1.5.0 | Chapter navigation (`Playback > Chapters`, `Ctrl+Shift+N` / `Ctrl+Shift+P`, hidden when media has no chapters) | `verified` | `bb13e3c`, `b9a28a2`, `98b4c8d` | `PlaybackFeatures150Tests` + `ChapterAndResumeIntegrationTests` + `tools/Test-CleanProfileUia.ps1` Session 4 (`CHAPTERS_COUNT=3`, list/next/previous via keyboard, `v1.5.1` tag CI `50225061218`) *(in `v1.5.0`, UIA only asserted `Chapters` remained hidden without chaptered media)* |
| App1-A11 | 1.5.0 | Single accessible `Picture & Sound` dialog (`Ctrl+E`, LibVLC adjust filters + 10-band EQ + presets + Reset, `SettingsVersion = 6`) | `verified` | `bb13e3c`, `b9a28a2`, `98b4c8d`, `ed273c7` | `PlaybackFeatures150Tests` + `ChapterAndResumeIntegrationTests` (live LibVLC adjust-float/EQ readback + Reset, `v1.5.1` tag CI `50225061218`) + `tools/Test-CleanProfileUia.ps1` (`21/21` controls including crop & zoom in `v1.6.0`; `19/19` in `v1.5.1` tag CI `50225061218`) |
| App1-A12 | 1.6.0 | Crop presets (`None`, `16:9`, `4:3`, `1.85:1`, `2.35:1`) and zoom-to-fill in `Picture & Sound` (`C`/`Z`, `SettingsVersion = 7`) | `verified` | `ed273c7`, `07d39ac` | `PlaybackFeatures150Tests` (`v6 -> v7` migration & round-trip), `ChapterAndResumeIntegrationTests` (live LibVLC `CropGeometry` per preset, zoom-to-fill `W:H`, Reset), `tools/Test-CleanProfileUia.ps1` (`21/21` controls, `SETTINGS_VER=7`, `v1.6.0` tag CI `50235267132`) |

### (C) Stubs & (D) Unreachable Code

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App1-C1 | F12 | Remove 4 unwired face-detection settings; bump/preserve `SettingsVersion = 7` cleanly | `verified` | `ccdd545`, `ecd8736`, `ae5fa9e`, `bb13e3c`, `ed273c7` | `UiConformanceTests.BuildUserSettingsSnapshot_RoundTripsAllNonDefaultPersistedSettings`, `PrivacyAndDataLossTests.D20_UserSettings_BumpsVersionTo7_AndPreservesNewerFileVersionWithoutDowngrade` |
| App1-C2 | F30 | Remove unreferenced string-args `RunAsync`, legacy `GetAudioNormalizationOptions`, unused `IsValidMediaPath`, unused `_disposeCts` | `verified` | `110b7c0` | Removed dead members; solution builds with 0 warnings under `TreatWarningsAsErrors` (Run 1) |
| App1-D1 | F4 / F30 | Wire `PlaylistDatabase.DeleteFileAsync` and document `SearchFilesAsync` | `verified` | `f149e9a`, `ecd8736` | `DeleteFileAsync` / `ClearAllMediaFilesAsync` wired in `MainForm.Playlist.cs`; `SearchFilesAsync` remains an indexed query API on `PlaylistDatabase` exercised by `IntegrationTests` & `PlaylistFaceScannerTests` (UI playlist filter runs in-memory on `_playlist`) |
| App1-D2 | F30 | Drop unused `-show_chapters` flag | `verified` | `efb8d9a` | Dropped unused `-show_chapters` in `FfmpegProcessRunner.AnalyseMediaAsync` (Run 1) |

### (E) Tests & CI Verification

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App1-E1 | F11 | Real `PlaylistListView` + DB scaling test (25,000 items) | `verified` | `54298cd` | `PlaylistInMemorySortIndexAndFilter_ScaleCleanlyOn25000Items`, `PlaylistListView_RefreshPlaylistViewAsync_ScalesCleanlyOn25000Items` (`Category=Scale`, Run 1) |
| App1-E2 | F11 | Remove fixed `Task.Delay` waits from coordinator/lifecycle/cache tests; assert non-overlap | `verified` | `54298cd` | `BackgroundWorkCoordinatorTests.Enqueue_NeverOverlapsConcurrentJobs`, `PlaybackLifecycleTests`, `CacheClearingTests` (Run 1) |
| App1-E3 | F11 / ARCH-R32 | Real `v1.0.0`/`v1.1.0`/`v1.2.0` migration fixtures (Rule 7) | `verified` | `54298cd`, `ecd8736` | `MigrationAndFolderEdgeCaseTests.PlaylistDatabase_MigratesV10AndV11SchemasPreservingExistingRows`, `PrivacyAndDataLossTests.V12SchemaFixtureMigration_MigratesCleanlyWithoutRestoringLegacyHistoricalRows_D4_Rule7` (Run 3) |
| App1-E4 | F11 | Playback backend seam + unit tests | `verified` | `110b7c0` | `PlaybackBackendAndConformanceTests.MainForm_PlaybackSeam_CoversTransportRepeatErrorsSeekSpeedAndTracks` (Run 1) |
| App1-E5 | F11 / RD-R75 | Key-handler tests asserting real state changes for all documented shortcuts + README sync | `verified` | `54298cd`, `6194d5c` | `RobustnessAndAccessibilityTests.KeyboardShortcuts_ListsAllDocumentedShortcutsWithoutDuplicates_AndMatchesReadmeTable`, `MainForm_KeyDownAndMenuShortcuts_HandleAllDocumentedShortcuts` (Run 6) |
| App1-E6 | F11 / ARCH-R34 | `ThumbnailCache` fake-runner tests (mtime key, `.partial.png` cleanup, LRU eviction, concurrency) | `verified` | `efb8d9a`, `6194d5c` | `FfmpegProcessRunnerTests.ThumbnailCache_KeyTracksMtime_CleansPartialOnFailure_AndEvictsLru`, `Step6HardeningTests.ThumbnailCache_ConcurrentRequestsForSameVideo_DeduplicateAndUseUniqueTempFiles_D6b` (Run 6) |
| App1-E7 | F11 / SEC-R2, SEC-R4 | Playlist format tests (100k limit, JSON depth 9, `$type`, UTF-16 M3U, metadata round-trip, locked atomic save failure) | `verified` | `54298cd`, `6194d5c` | `PlaylistFilesTests` including `Save_WhenDestinationLocked_PreservesExistingFileAndCleansTempFile` (Run 6) |
| App1-E8 | F11 / SEC-R12, ARCH-R33 | SQLite code-11 page-corruption test (both DBs) and network `TRUNCATE` journal test | `verified` | `110b7c0` | `PlaybackBackendAndConformanceTests.Databases_RecoverFromPostOpenCode11PageCorruption_AndNetworkCacheUsesTruncateJournal` (Run 1) |
| App1-E9 | F11 / ARCH-R21 | Assert killed PID exited in timeout test; synchronous `IProgress<T>` in `NegativeTests` | `verified` | `54298cd` | `FfmpegProcessRunnerTests.RunAsync_TimesOutAndKillsProcess`, `NegativeTests.SynchronousProgress<T>` (Run 1) |
| App1-E10 | F11 / A11Y-R1, A11Y-R3 | Live-control contrast across 5 themes, named `Panel` check, deterministic tab order (`Playlist < Transport < Seek < Volume`) | `verified` | `54298cd`, `6194d5c` | `RobustnessAndAccessibilityTests.MainForm_LiveControlColorsPanelsAndTabOrder_MeetAccessibilityRequirements` (Run 6) |
| App1-E11 | CI | Parse `results.trx` in `ci.yml`/`release.yml` and fail when `skipped != 0` | `verified` | `54298cd` | Workflow scripts configured; locally verified 0 skipped in `docs/VERIFICATION.md` while CI is disabled |
| App1-E12 | CI | Published single-file executable smoke test with absolute `MEDIAPLAYER_SMOKE_EXE_PATH` | `verified` | `54298cd`, `4fdf499` | `SmokeTests.BuiltExecutable_StartsReachesReadyAndShutsDownCleanly` verified on `a142c84e` (Run 1) and `v1.3.1` published zip (Run 7) |
| App1-E13 | CI / Quality | Six-job Stryker.NET mutation workflow (12 non-UI files), behavioral hardening tests, and documented equivalents (`docs/mutation-equivalents.md`) | `verified` | `5320642`, `fd310d4`, `a706aaa`, `ac7c326`, `93866b0`, `6e7d411` | `.github/workflows/mutation.yml`, `CoreLogicBehavioralTests`, `MutationHardeningTests`, `DatabaseAndMutationReviewTests`: `77.20%` (`1,585/2,053`) on `ac7c326` (`48900237723`); first 1.5 scheduled run `49427624646` on `966395d` scored `76.58%` (`1,648/2,152`, `PlaylistDatabase.cs` `64.46%`); re-reviewed `72 -> 7` entries (`65` removed) and lifted to `83.32%` (`1,793/2,152`, `PlaylistDatabase.cs` `75.14%` `816/1,086`) on `v1.5.1` tag `98b4c8d` (`50225074109`; pre-release `93866b0` scored `83.83%` `1,804/2,152`, DB `76.24%` in `50212543268`). `release.yml` embeds the tagged commit's report-only mutation summary (`tools/Format-MutationReleaseSummary.ps1`) |

### (F) Specification / Documentation Fixes

| ID | Finding / Req | Area | Status | Commit | Notes |
| --- | --- | --- | --- | --- | --- |
| App1-F1 | RD-R43 / F23 | Complete filter grammar, separators, all tags/aliases, and edge-case behavior in README | `closed-doc` | `5bd8141` | Documented in `README.md` (`### Filter Syntax`) |
| App1-F2 | MT-R1–MT-R3 / F10 | Accurate `README.md` & `docs/manual-testing.md` (honest UIA-scripted wording, exact zip SHA-256, local verification note) | `closed-doc` | `fix/1.3.1` | Updated `README.md` and `docs/manual-testing.md` |
| App1-F3 | RD-R34 / F19 | Accurate 19 default / 42 extended columns and persisted width note (`SettingsVersion = 5`) | `closed-doc` | `5bd8141`, `ae5fa9e` | Documented in `README.md` (`Playlist` & `Data Storage` sections) |
| App1-F4 | Absent features / F20 | Known Limits section in README | `closed-doc` | `5bd8141` | Documented in `README.md` (`## Known Limits`) |
| App1-F5 | A11Y-R7, A11Y-R16 | Accurate `docs/accessibility.md` matching actual `Panel` & tab-order assertions + pending Narrator audio pass | `closed-doc` | `fix/1.3.1` | Aligned `docs/accessibility.md` to `RobustnessAndAccessibilityTests` |
| App1-F6 | ARCH-R18, ARCH-R32 | Accurate `docs/architecture.md` (`CacheCleanup`, scroll thumbnails vs coordinator, `user_version = 4`, streaming `D-11`, `PrintWindow` `D-16`) | `closed-doc` | `fix/1.3.1` | Updated `docs/architecture.md` |

---

## Appendix 2: Face Analysis, Evaluation, Privacy, Models & Licences

### (A) Missing Functionality

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App2-A1 | EVL-R1, NUM-R1–R6 | Commit clean-tree JSON records with full `Provenance` under `docs/eval/` + anchored doc-vs-JSON test | `verified` | `32a137e`, `c42eb55`, `f90da4c` | Committed 15 clean-tree `v1.3.1`/baseline/ablation/fit JSONs; verified by anchored Regex assertions in `FaceEvalHarnessTests` (Run 7, `409/409`) |
| App2-A2 | EVL-R9 | 95% Wilson & bootstrap confidence intervals in `EvalMetrics.cs` + unit tests | `verified` | `501d6c9` | `FaceEvalHarnessTests.WilsonInterval_MatchesKnownReferenceValues`, `BootstrapInterval_IsDeterministicAndBracketsEstimate` (Run 1) |
| App2-A3 | GRP-R13 | Disjoint `--fit-grouping` genuine/impostor cosine distributions & F1 surface (`pairs_cal` + `grouping_cal`) | `verified` | `78f8310`, `dfe6158`, `d128b24` | `docs/eval/v1.3.1-grouping-fit-sface.json` & `arcface.json` (`49,928` impostor pairs, strictly disjoint from scoring clips) |
| App2-A4 | ALN-R6, NUM-R5 | Parameterized `--tune-align` CLI sweep committed on disjoint `calibration_125` | `verified` | `dd9d0b4`, `32a137e` | Committed clean-tree `docs/eval/v1.3.1-align-sweep.json` (`n = 699`) |
| App2-A5 | EVL-R6, ATT-R6 | Subject-level attribute evaluation through `PlaylistFaceScanner` in `FaceEval` | `verified` | `78f8310`, `7affb4d` | `docs/eval/v1.3.1.json` (`SubjectAttributes`, `n = 12`, caveat noted for small synthetic `n`) |
| App2-A6 | Behaviour 13 | First-use consent dialog blocking new AND upgraded profiles before any download or scan | `verified` | `f149e9a`, `ecd8736` | `FaceSubjectTrackingAndRegistryTests.FaceConsent_BlocksEnableAndScanUntilConfirmed`, `PrivacyAndDataLossTests.UpgradedV12Settings_SuppressFaceFlagsAndBlockLiveLoopUntilConsentAccepted_D7` (Run 3) |

### (B) Deviations

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App2-B1 | SMP-R4 | Duration-scaled streaming seek-burst sampling (`<= 1` live `Bitmap`), accurate span/density docs, `-copyts` exact PTS | `verified` | `d128b24`, `b430fc5` | `FacePipelineConformanceTests.BuildSeekBurstPlanArguments_CoversAtLeast95PercentOfDuration`, `Step6HardeningTests.PlaylistFaceScanner_StreamingLongVideos_BoundsPeakLiveBitmapsToOne_D11` (Run 6) |
| App2-B2 | GRP-R5 | Short consecutive bursts + sampling-interval-aware shot gap threshold for real tracklets | `verified` | `b4d038b` | `FacePipelineConformanceTests.ShotBoundaryDetector_IdenticalFrames12SecondsApart_AreNotSplitWhenSamplingIntervalIs12s`, `BurstTracklets_KeepConsecutiveBurstFramesInSameShotAndProduceMultiMemberTracklets` (Run 1) |
| App2-B3 | GRP-R6, Behaviour 2 | Quality-gated linkage replacing unweighted min-pair veto + minimum subject evidence | `verified` | `b4d038b` | `FacePipelineConformanceTests.Cluster_TwoTenMemberClustersWithSingleOutlierPairBelow0165_StillMerge`, `Cluster_DropsIsolatedSingleLowQualityNoise_AndOrdersEqualScreenTimeByFirstSeenAscending` (Run 1) |
| App2-B4 | ALN-R4 | Fit FairFace `padding = 0.25` template (`FairFaceFitted025`) on `calibration_025`; compare head-to-head and keep `ArcFaceScaled(1.15)` default per Rule 12 | `verified` | `dd9d0b4`, `32a137e` | `docs/eval/v1.3.1-fairface-template-fit.json`, `ablation-2-arcface-template.json`, verified in `FaceEvalHarnessTests` |
| App2-B5 | ATT-R2 | Reconcile gender ensemble weight & temperatures via committed clean-tree calibration fit | `verified` | `d15a9a1`, `32a137e` | `docs/eval/v1.3.1-calibration-fit.json` (`n = 685`, `w_FF = 0.74`, `T_ens = 0.78`), verified against `FaceAttributeAggregator` in `FaceEvalHarnessTests` |
| App2-B6 | ATT-R6 | Ensemble gender abstention curve on `calibration_125` + subject-level pooled evaluation | `verified` | `d15a9a1`, `7affb4d` | `docs/eval/v1.3.1-calibration-fit.json` & `docs/eval/v1.3.1.json` (caveat noted: curves are per-image on `calibration_125`, subject-level `n = 12`) |
| App2-B7 | ATT-R4 | Pooled 9-bucket CDF age ranges (honestly documenting scalar `genderage.onnx` fallback) | `verified` | `b4d038b`, `d15a9a1` | `FaceAttributeCalibrationAndSearchTests.AggregateAge_DerivesRangeFromPooledBucketCdfAndIgnoresLowQualityOutliers`; doc comments fixed (`N-9`) |
| App2-B8 | SMP-R6, SMP-R8 | Fixed-112×112 area-averaged sharpness (tested with real multi-pass blur), smooth pose scoring (`N-3` fix), no low-quality fallback | `verified` | `7b65c88` | `FacePipelineConformanceTests` real-blur sharpness & 3/4-pose tests (`24/24`, Run 5) + `ablation-1-quality-gate.json` |
| App2-B9 | DET-R5, DET-R6 | UI-thread in-memory `PrintWindow` live capture with 5-frame black-surface warning, smoothing, `CreateForLiveAnalysis` | `verified` | `b430fc5` | `Step6HardeningTests.LiveFaceAnalysis_DetectsConsecutiveBlackFramesAndSurfacesHardwareSurfaceWarning_D16`, `FacePipelineConformanceTests.LiveFaceAnalysis_CapturesInMemory_WritesZeroSnapshotFiles_AndSmoothsBoxes` (Run 6) |
| App2-B10 | DET-R10 | Shared physical-core `CreateOptimizedSessionOptions` in both `YuNetFaceDetector` & `ScfrdFaceDetector` | `verified` | `b4d038b`, `dfe6158` | Used in both detectors (`IntraOpNumThreads = clamp(ProcessorCount/2, 1, 4)`, spin-wait off) |
| App2-B11 | SMP-R2 | Handle `TimeoutException` in `PlaylistFaceScanner` extraction fallback | `verified` | `b4d038b` | `FacePipelineConformanceTests.FfmpegVideoFrameExtractor_TimeoutOnAdaptivePass_FallsBackToUniformSdr` (Run 1) |
| App2-B12 | GRP-R11 | Never reuse `vid:<hash>:<n>` across different people; deterministic `v1.2` ArcFace→SFace relinking (`D-10`); no `SampleCount` inflation | `verified` | `f149e9a`, `ecd8736` | `FaceSubjectTrackingAndRegistryTests.RescanIdentity_DoesNotReuseOrdinalKeyOrInheritNameForDifferentPerson_AndDoesNotInflateSampleCount`, `PrivacyAndDataLossTests.RescanWithDifferentEmbeddingDimension_RelinksUserEditedV12SubjectByVideoRank_D10` (Run 3) |
| App2-B13 | PRV-R4 | Real `Clear Face Data` (cancels active scan/live loop, `secure_delete`, `VACUUM`, verified WAL truncate `busy == 0`, `*.corrupt.*` delete, DPAPI + legacy plaintext re-encryption, Preserve on Clear/Open Playlist, export opt-in) | `verified` | `f149e9a`, `ecd8736` | `PrivacyAndDataLossTests` (`D1`, `D8`, `D9`, `MigrationV4`, Run 3) + `FaceSubjectTrackingAndRegistryTests` |
| App2-B14 | PRV-R5 | Unconditional startup sweep of `FaceAnalysisSnapshots` | `verified` | `f149e9a` | `FaceSubjectTrackingAndRegistryTests.StartupSweep_DeletesLeftoverScanDirsAndSnapshotsWithoutEnablingFaceFeatures` (Run 1) |
| App2-B15 | ATT-R12 | Map `"uncertain"` to `"?"` in `FaceOverlayForm` | `verified` | `b4d038b` | `FaceOverlayTests.BuildLabel_WithAgeGender_AbbreviatesGenderAndMapsUncertainToQuestionMark` (Run 1) |
| App2-B16 | GRP-R9 | Subject ordering (`ScreenTimeMs desc`, `FirstSeenMs asc`) | `verified` | `b4d038b` | `FacePipelineConformanceTests.Cluster_DropsIsolatedSingleLowQualityNoise_AndOrdersEqualScreenTimeByFirstSeenAscending` (Run 1) |
| App2-B17 | MOD-R3 | Uncached `VerifyModelFileStrict` inside `FacialAnalyzer.Load*`, `YuNetFaceDetector`, `ScfrdFaceDetector`, and `FaceEval` | `verified` | `b430fc5` | `Step6HardeningTests.DetectorsAndFacialAnalyzer_RejectTamperedModelEvenWhenSameSizeAndTimestamp_App2B17` (Run 6; Rule 17 `step6-rule17-revert.trx`) |
| App2-B18 | MOD-R5, MOD-R7 | Pin YuNet & SFace to immutable OpenCV Zoo commit; MIT + Apache-2.0 defaults; no color-histogram fallback | `verified` | `b4d038b` | `FaceOverlayTests.ModelManager_PinsEveryModel` (Run 1) |

### (C) Stubs & (D) Unreachable Code

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App2-C1 | EVL-R7, EVL-R11 | Download commit-pinned FairFace Parquets (`54d573cd...`) and enforce committed source-only `tools/FaceEval/fairface-source-checksums.json` by default | `verified` | `78f8310` | `FaceEvalHarnessTests.CommittedSourceChecksumManifest_ContainsPinnedSourceFilesOnly`, `FetchEvalDataScript_EnforcesDisjointFastSplit_AndExitsNonZeroOnSingleByteCorruption` (Run 4) |
| App2-D1 | Behaviour 7 | Reconciled with App1-C1 (remove unused detection settings) | `verified` | `ccdd545` | Verified lossless `BuildUserSettingsSnapshot` round-trip (Run 1) |
| App2-D2 | Behaviour 8 | Expose `Rescan Playlist for Faces` (`forceRescan: true`) menu command | `verified` | `ccdd545` | `UiConformanceTests.MainMenu_SortByDuration_UpdatesSortStack_AndExposesKeyboardMenuItemsAndEllipses` (Run 1) |

### (E) Tests & Evaluation

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App2-E1 | EVL-R5 | Product-path `--grouping-real` routed through `PlaylistFaceScanner` on `32 s+` seek-burst clips tracking dropped/spurious/unmatched | `verified` | `78f8310`, `d128b24`, `7affb4d` | `docs/eval/v1.3.1.json` & `v1.3.1-arcface-grouping.json` (`12/12`, `150` obs, `0` dropped/spurious/unmatched, `5/5` edge cases; synthetic single-portrait saturation caveat disclosed) |
| App2-E2 | EVL-R4 | Multi-scale detection benchmark (`70` scenes / `150` faces / `10` neg scenes) reporting recall by size, dup, FP/frame + `--det-manifest` custom real-frame hook | `verified` | `9564509`, `7affb4d` | `docs/eval/v1.3.1.json` (`85.7%` F1, `88.0%` R, `0` dup, `0` neg FP; documented honestly as synthetic FairFace `1.25` collages with fixed relative boxes while `--det-manifest` supports custom real-frame annotations) |
| App2-E3 | EVL-R3 | Disjoint calibration (`0..699` / `0..349`) vs held-out (`700..1399` / `700..1049`) vs `pairs_cal`/`grouping_cal` splits with assertion | `verified` | `78f8310` | `FaceEvalHarnessTests.FetchEvalDataScript_EnforcesDisjointFastSplit_AndExitsNonZeroOnSingleByteCorruption` + full `n = 700` pinned `test_125` in `ci.yml`/`release.yml` (`b430fc5`) |
| App2-E4 | EVL-R8 | Restored `>= ead1457` 21-threshold floor check (fails on unknown/missing keys & proven to reject `v1.3.0` + raised floor) | `verified` | `78f8310`, `7affb4d` | `FaceEvalHarnessTests.AccuracyFloorChecker_PassesValidFloorFile_AndRejectsMisspelledOrMissingKeys`; `v1.3.1` passes (`RC=0`), `baseline-v130-on-pinned` fails (`RC=1`), raised-floor fails (`RC=1`) |
| App2-E5 | EVL-R6 | `FaceEval` & live playback use exact product factories (`CreateForPlaylistScan` / `CreateForLiveAnalysis`, `SkipAttributesOnLowQualityFaces = true`) | `verified` | `501d6c9`, `b430fc5` | Verified in `MainForm.FaceAnalysis.cs` and `tools/FaceEval/Program.cs` |
| App2-E6 | DET-R3, DET-R8, ALN-R1, ALN-R3 | Spatially varying 4-quadrant golden preprocessing tests for YuNet/SCRFD/ArcFace/SFace/FairFace + pure `DecodeOutputs` tests | `verified` | `b4d038b`, `b430fc5` | `FacePreprocessingGoldenTests` + `Step6HardeningTests.FacePreprocessor_SpatiallyVaryingPattern_PreservesChannelOrderNormalizationAndSpatialLayout_App2E6` (Run 6) |
| App2-E7 | NUM-R7 | Multi-run warm median + spread speed benchmark (decode separate from inference) with provisional laptop hardware/date caveat | `verified` | `7affb4d` | `docs/eval/v1.3.1.json` (5 reps) & `v1.3.1-live-config.json` (3 reps) labelled provisional single-machine (`i5-1135G7`, 4 cores / 8 threads, 2026-12-07) |
| App2-E8 | NUM-R8 | Report baseline ECE as `null` / `"not applicable"` where baseline had no probabilities | `verified` | `501d6c9` | `FaceEvalHarnessTests.ComputeAttributeMetrics_ReportsNullEceWhenSamplesHaveNoProbabilities` (Run 1) |
| App2-E9 | Code quality | Remove agent-deliberation comment at `tools/FaceEval/Program.cs` | `verified` | `501d6c9` | Removed in `tools/FaceEval/Program.cs` |

### (F) Specification / Documentation Fixes

| ID | Finding / Req | Area | Status | Commit | Notes |
| --- | --- | --- | --- | --- | --- |
| App2-F1 | NUM-R3 | Remove unbacked `73.7% / 64.3%` and reconcile all doc figures to committed `docs/eval/v1.3.1*.json` | `closed-doc` | `fix/1.3.1` | Updated `README.md`, `docs/face-analysis.md`, `docs/decision-log.md`; enforced by anchored Regex checks in `FaceEvalHarnessTests` |
| App2-F2 | SMP-R4 | Document temporal span (`>= 95%`, up to 300 streamed frames, ~1% at 3 h) vs `< 30 s` `AdaptiveFrameSelector` accurately | `closed-doc` | `fix/1.3.1` | Updated `README.md`, `docs/face-analysis.md`, `CHANGELOG.md` |
| App2-F3 | GRP-R5, GRP-R6 | Remove "ByteTrack" label; document real two-stage tracklets & quality-gated clustering | `closed-doc` | `fix/1.3.1` | Updated `docs/decision-log.md` (`ADR-004`/`ADR-008`) & `docs/face-analysis.md` |
| App2-F4 | DET-R6, NUM-R7 | Retire unbacked `9.87 FPS` and unrecorded `1.40–2.03 analyses/sec`; qualify `CHANGELOG.md` `[1.2.0]` & `v1.2.0` release notes | `closed-doc` | `fix/1.3.1` | Updated `CHANGELOG.md`, `README.md`, `docs/face-analysis.md`, `docs/decision-log.md`; `v1.2.0` GitHub release note edit recorded in `docs/VERIFICATION.md` |
| App2-F5 | NUM-R1 | Publish exact evaluated/eligible counts, Wilson/bootstrap CIs, per-race parity across `test_125` & `test_025`, and `N-3` ablation table | `closed-doc` | `fix/1.3.1` | Published in `docs/face-analysis.md` Section 4 |
| App2-F6 | NUM-R9 | Disclose synthetic single-portrait grouping saturation caveat and record exact provenance for `docs/images/face-subjects.png` | `closed-doc` | `5ab87e7`, `fix/1.3.1` | Committed `docs/images/PROVENANCE.md` and disclosed caveat in `README.md` & `docs/face-analysis.md` |
| App2-F7 | PRV-R4, PRV-R5 | Fix `ProtectedData.Protect` → Win32 `CryptProtectData` P/Invoke, note legacy plaintext re-encryption & plaintext names, qualify erasure scope honestly | `closed-doc` | `fix/1.3.1` | Updated `README.md`, `SECURITY.md`, `docs/face-analysis.md`, `docs/architecture.md` |
| App2-F8 | MOD-R11 | Current tree contains no real-person photographs (history preserved per owner choice **4A**; synthetic screenshot provenance in `PROVENANCE.md`) | `closed-doc` | `5ab87e7`, `fix/1.3.1` | Qualified wording across `README.md`, `docs/face-analysis.md`, `docs/manual-testing.md` |
| App2-F9 | MOD-R9, MOD-R10 | Disclose MIT YuNet + Apache-2.0 SFace default, InsightFace research-only `genderage.onnx`, and FairFace unstated-licence status (owner choice **5C(i)**) | `closed-doc` | `5bd8141`, `5ab87e7` | Disclosed in `README.md`, `THIRD-PARTY-NOTICES.txt`, `docs/face-analysis.md`, `Get-ReleaseNotes.ps1`, consent dialog |
| App2-F10 | Comments/Docs | Fix SCRFD anchor comment and `docs/architecture.md` temporary BMP wording | `closed-doc` | `5bd8141`, `fix/1.3.1` | Fixed in `ScfrdFaceDetector.cs` and `docs/architecture.md` |

---

## Part A: CI, Licensing, Features & Release Hygiene

| ID | Section | Area | Status | Commit | Notes |
| --- | --- | --- | --- | --- | --- |
| PartA-1 | A.1 | CI workflow hardening, Dependabot dependency verification (`N-5`), live NuGet audit, and honest `v1.2.0`/`v1.3.0` release-note corrections | `verified` | `4fdf499`, `b430fc5`, `8aaf19d` | Re-enabled Actions on standard free runners; baseline CI Run `48174560745` (`8aaf19d`) PASSED live-network `Restore` + `Vulnerable package gate` (`0` advisories), `409/409` (`0` skipped), `21/21` floors, published smoke (`1/1`), and CodeQL `48174565509` (`0` alerts) — Run 8 |
| PartA-2 | A.2 | Credible evaluation pipeline, pinned Parquets, source manifest, clean-tree JSON records, anchored doc-vs-JSON checks | `verified` | `78f8310`, `32a137e`, `f90da4c` | Verified on `7affb4d` (`v1.3.1.json`, `RC=0` on all 21 restored floors) and in full TRX `409/409` (Run 5 & Run 7) |
| PartA-3 | A.3 | One-change-at-a-time accuracy remediation (`ablation-1`..`ablation-4`) & non-solid-color golden preprocessing tests | `verified` | `7b65c88..b430fc5` | Recovered `N-3` regression, kept `ArcFaceScaled(1.15)` per Rule 12, refitted calibration, reverted scoring-set tile cap, added 4-quadrant golden tests (Run 5, Run 6, Run 7) |
| PartA-4 | A.4 | Model & dataset licensing, synthetic screenshot provenance, owner choice **5C(i)** on `genderage.onnx` & FairFace | `verified` | `5ab87e7`, `78f8310` | MIT YuNet + Apache-2.0 SFace default; pinned FairFace Parquet + source manifest; `docs/images/PROVENANCE.md` committed |
| PartA-5 | A.5 | Honest UIA-scripted & smoke verification on the **exact** published `v1.3.1` zip + honest Narrator/Win11 limits | `verified` | `f90da4c` | Published `MediaPlayer-1.3.1-win-x64.zip` (`SHA-256 = 971ccac1...`, `204,222,568` bytes); passed smoke (`smoke-v131-f90da4c.trx`) and 2-session clean-profile UIA checks (`uia-v131-f90da4c.log`, Run 7 & `docs/manual-testing.md`) |
| PartA-6 | A.6 | DirectML decision (CPU-only documented cleanly) | `closed-doc` | `5bd8141`, `c42eb55` | Documented across `README.md`, `docs/face-analysis.md`, `docs/decision-log.md`, and confirmed no-go against WARP in `docs/VERIFICATION.md` (`2026-12-12`) |
| PartA-7 | A.7 | Branch protection (real job names), Dependabot alerts & security updates, and disabling Wiki/Projects | `verified` | `c42eb55`, `fix/1.3.2` | Applied & verified via GitHub API on `2026-12-08` under owner approval (`docs/VERIFICATION.md`): `main` protected (`strict: true`, `contexts: ["Build and test", "Face accuracy floor check", "Analyze (C#)"]`), Dependabot alerts + security updates enabled, Wiki & Projects disabled |
| PartA-8 | A.8 | README accuracy summary, Privacy & Legal (EU AI Act Art. 5(1)(g), BIPA), exact TRX test counts | `verified` | `c42eb55`, `f90da4c`, `78d21cb`, `8e4912e` | Stamped exact `v1.3.3` CI/Release TRX counts (`348` methods / `445` cases, `0` skipped; `72.04%` lines / `58.41%` branches; `main` CI run `48494061136`, Release run `48498126425`) in `README.md`, `AGENTS.md`, and `docs/VERIFICATION.md` |
| PartA-9 | A.9 | `v1.3.1` version bump, changelog, clean-tree publish, merge to `main`, `v1.3.1` tag & release under recorded owner chat permission | `verified` | `7affb4d`, `f90da4c` | Clean-tree `v1.3.1` build, `409/409` TRX + coverage, `21/21` restored accuracy floors, zip `971ccac1...` smoke + UIA verified (Run 7); merge/push/tag/release executed under recorded owner permission after verifying `actions/permissions.enabled == false` |
| PartA-10 | A.10 | Track selection, `SeekTrackBar`, `playlist.db` `user_version = 4`, structured subjects, `coverlet.collector`, CodeQL, pinned CI actions | `verified` | `4fdf499`, `ecd8736`, `6194d5c` | Real `coverage.cobertura.xml` verified (Run 2 & final TRX run); remote CI workflows remain disabled until owner authorizes |

---

## Applied Repository Settings (`PartA-7`, Verified `2026-12-08`)

Applied on `2026-12-08` after baseline CI (`48174560745`) and CodeQL (`48174565509`) passed green on `main` (`8aaf19d`), using standard free GitHub-hosted runners and free repository security features:

- **GitHub Actions:** Re-enabled (`enabled: true`); all workflows use standard `windows-latest` runners only.
- **Dependabot vulnerability alerts & automated security updates:** Enabled (`PUT /repos/mkduncan/Media-Player/vulnerability-alerts` → `204`, `PUT /repos/mkduncan/Media-Player/automated-security-fixes` → `204`).
- **Wiki and Projects tabs:** Disabled (`PATCH /repos/mkduncan/Media-Player` with `has_wiki=false`, `has_projects=false` → `200`).
- **Branch protection on `main`:** Enabled (`PUT /repos/mkduncan/Media-Player/branches/main/protection` → `200`) with `strict: true`, `enforce_admins: false`, `required_approving_review_count: 0`, and required PR check contexts `["Build and test", "Face accuracy floor check", "Analyze (C#)"]` (matching the 3 jobs that execute on `pull_request` events; `Publish and smoke-test win-x64` runs on `push` to `main` and `workflow_dispatch`).
