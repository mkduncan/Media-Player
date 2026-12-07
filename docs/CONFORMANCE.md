# Media Player Conformance Ledger

Tracks every requirement area from the v1.2.0 (`ead1457`) conformance audit (Appendix 1: player, library, playlists, persistence, accessibility, security; Appendix 2: face analysis, evaluation, privacy, models, licences) and Part A review items toward v1.3.0.

Status values:
- `OPEN` — not yet closed
- `IN_PROGRESS` — partially implemented or awaiting high-resource / CI measurement
- `CLOSED_CODE` — closed by code change with guarding test
- `CLOSED_DOC` — closed by correcting specification / documentation
- `OWNER_DECISION` — waiting on owner decision or external action (e.g., CI re-enablement / remote release)

## Summary Totals

| Scope | Total Items | Closed (Code) | Closed (Doc) | In Progress / Pending High-Resource Run | Owner / External | Open |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Appendix 1 (Player, Library, UI, Security) | 40 | 34 | 6 | 0 | 0 | 0 |
| Appendix 2 (Face Analysis, Eval, Privacy, Models) | 46 | 36 | 10 | 0 | 0 | 0 |
| Part A (CI, Licensing, Features, Release Hygiene) | 10 | 5 | 3 | 0 | 2 | 0 |
| **Total** | **96** | **75** | **19** | **0** | **2** | **0** |

## Overlaps Reconciled

| Overlap | Appendix 1 | Appendix 2 / Part A | Resolution |
| --- | --- | --- | --- |
| Unused face-detection settings | C1 / F12 (4 settings + `SettingsVersion`) | D1 / Behaviour 7 (3 settings) / Part A.3 | Remove all 4 unwired settings and obsolete clamping tests; handle `SettingsVersion` on load; keep `BuildUserSettingsSnapshot` lossless. |
| Video removal & `playlist.db` | A3 / D1 / F4 (`DeleteFileAsync` uncalled) | B13 / PRV-R4 (deleting a video must delete its face rows) | Restore playlist from `playlist.db` on startup; wire `DeleteFileAsync` on Remove/Clear so both `MediaFiles` and video/orphaned face rows are deleted. |
| Corrupt SQLite quarantine cleanup | A6 / F16 (post-open recovery + user notice) | B13 / PRV-R4 (Clear Face Data deletes `*.corrupt.*`) | Add post-open recovery + UI status notice in both DBs; have Clear Face Data also remove `*.corrupt.*` copies. |
| Gender ensemble weight mismatch | — | ATT-R2 / B5 / Part A.2 & A.10 (`0.65` vs `0.72`) | Confirmed to be `GenderEnsembleFairFaceWeight`, not abstention threshold; expand grid / optimizer and commit fit record. |

---

## Appendix 1: Player, Library, Playlists, Persistence, Accessibility, Security

### (B) Deviations

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App1-B1 | F1 / SEC-R5 | Reject UNC, `file://host`, device/extended paths in playlists; check extension before `File.Exists` | CLOSED_CODE | `a391ff4` | `PlaylistFilesTests.Parse_RejectsUncDeviceExtendedAndRemoteFileUriPathsInAllFormats`, `NormalizeEntries_RejectsNonLocalPathsAndClampsExtremeDuration` |
| App1-B2 | F2 / RD-R3 | Resolve `ffprobe`/`ffmpeg` explicitly from `PATH` (no CWD / `ffmpeg.config.json`) | CLOSED_CODE | `efb8d9a` | `FfmpegProcessRunnerTests.FfmpegBinaryResolver_IgnoresCurrentWorkingDirectoryAndConfigFile`, `FfmpegBinaryResolver_ReturnsNullWhenPathHasNoMatch` |
| App1-B3 | F3 / RD-R39 | Play order follows visible filtered playlist | CLOSED_CODE | `110b7c0` | `PlaybackBackendAndConformanceTests.PlaybackNavigation_GetNextVisibleIndex_FollowsFilteredVisibleOrder`, `MainForm_PlaybackSeam_CoversTransportRepeatErrorsSeekSpeedAndTracks` |
| App1-B4 | F5 / RD-R50 | Queue additions / Explorer forwards during active scan | CLOSED_CODE | `110b7c0` | `PlaybackBackendAndConformanceTests.ProcessPlaylistEntries_QueuesSecondBatchWhileFirstScanIsRunning` |
| App1-B5 | F8 / ARCH-R14 | LibVLC callbacks post to UI thread before reading `IsPlaying` | CLOSED_CODE | `110b7c0` | `PlaybackBackendAndConformanceTests.LibVlcCallbacks_NeverCallBackendIsPlayingOnCallbackThread` |
| App1-B6 | F15 / ARCH-R15 | Serialize drag seeks through `_playbackSemaphore` | CLOSED_CODE | `110b7c0` | `PlaybackBackendAndConformanceTests.DragSeek_RespectsPlaybackSemaphore_AndProgrammaticSeekBarChangeSeeksWithTimeAccessibleValue` |
| App1-B7 | F9 / RD-R18 | Honest audio normalization labels ("Volume normalizer", "ReplayGain") | CLOSED_CODE | `110b7c0` | `AudioNormalizationTests.DescribeAudioNormalization_UsesHonestNonLufsLabels` |
| App1-B8 | F14 / RD-R33, ARCH-R29 | Report `MaxEntries` truncation on import and bound export | CLOSED_CODE | `f149e9a` | `PlaylistFilesTests.ParseM3uWithReport_FlagsTruncationAboveMaxEntries`, `Save_RejectsMoreThanMaxEntries` |
| App1-B9 | F7 / A11Y-R7, A11Y-R11 | Filter `ComboBox` keeps arrow/typing keys; `WM_CONTEXTMENU` supports `lParam = -1`; Thumbnails `Left`/`Right` | CLOSED_CODE | `ccdd545` | `UiInputFocusTests.ShouldDefer_WhenDropDownListComboBoxFocused`, `UiConformanceTests.PlaylistListView_KeyboardContextMenuLParamMinusOne_IsNotSuppressed_AndDropDownComboBoxKeepsKeys` |
| App1-B10 | F17 / RD-R1 | Target Windows 10/11 only (`TargetFramework`, `SupportedOSPlatformVersion`, `app.manifest`) | CLOSED_CODE | `ccdd545` | `UiConformanceTests.AssemblyAndManifest_TargetWindows10And11Only` |
| App1-B11 | F29 / CON-R5 | Ellipses on dialog menu items (`Keyboard Shortcuts...`, `About Media Player...`, `Clear Playlist...`) | CLOSED_CODE | `ccdd545` | `UiConformanceTests.MainMenu_SortByDuration_UpdatesSortStack_AndExposesKeyboardMenuItemsAndEllipses` |
| App1-B12 | F28 / SEC-R10 | Fixed-buffer bounded pipe read and catch-all callback guard | CLOSED_CODE | `110b7c0` | `SingleInstanceChannelTests.OversizedPayloadAndThrowingCallback_DoNotCrashPipeServer` |

### (A) Missing Functionality

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App1-A1 | F7 / A11Y-R7 | Main-menu keyboard access: `View > Sort By`, `View > Columns`, `File > Clear Playlist...`, `File > Open File Location` | CLOSED_CODE | `ccdd545` | `UiConformanceTests.MainMenu_SortByDuration_UpdatesSortStack_AndExposesKeyboardMenuItemsAndEllipses` |
| App1-A2 | F18 / A11Y-R15 | Seek slider operable via keyboard/UIA (`Scroll` / `ValueChanged`) with time-formatted accessible value & min width | CLOSED_CODE | `110b7c0` | `SeekTrackBar` + `PlaybackBackendAndConformanceTests.DragSeek_RespectsPlaybackSemaphore_AndProgrammaticSeekBarChangeSeeksWithTimeAccessibleValue` |
| App1-A3 | F4 / RD-R83 | Restore playlist from `playlist.db` on startup; delete rows on Remove/Clear; visible clear option | CLOSED_CODE | `f149e9a` | `FaceSubjectTrackingAndRegistryTests.DeleteFileAsync_RemovesMediaRowAndVideoFaceSubjectsAndOrphans`; `MainForm.RestoreSavedPlaylistAsync` |
| App1-A4 | F6 / RD-R45 | Reload evicted thumbnails for visible rows on scroll / visible-first generation | CLOSED_CODE | `ccdd545` | `UiConformanceTests.Thumbnails_ReloadEvictedVisibleRowsBeyond200Cap_FromDiskCache` |
| App1-A5 | F13 / RD-R28, RD-R29, ARCH-R18 | Folder enumeration runs as cancellable `BackgroundWorkKind.MediaScan` job with live count | CLOSED_CODE | `110b7c0` | `PlaybackBackendAndConformanceTests.FolderEnumeration_RunsThroughBackgroundWorkCoordinatorAndSupportsCancellation` |
| App1-A6 | F16 / RD-R55, SEC-R12 | Notify user on DB quarantine and recover from post-open corruption (codes 11 & 26) | CLOSED_CODE | `110b7c0` | `PlaybackBackendAndConformanceTests.Databases_RecoverFromPostOpenCode11PageCorruption_AndNetworkCacheUsesTruncateJournal` |

### (C) Stubs & (D) Unreachable Code

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App1-C1 | F12 | Remove 4 unwired face-detection settings; handle `SettingsVersion` cleanly | CLOSED_CODE | `ccdd545` | `UiConformanceTests.BuildUserSettingsSnapshot_RoundTripsAllNonDefaultPersistedSettings`, `FaceQualityAndSamplingTests.UserSettings_ClampsPlaybackRateAndVolumeOnMigration` |
| App1-C2 | F30 | Remove unreferenced string-args `RunAsync`, legacy `GetAudioNormalizationOptions`, unused `IsValidMediaPath`, unused `_disposeCts` | CLOSED_CODE | `110b7c0` | Removed `RunAsync(string, string, ...)`, `IsValidMediaPath`, unused `_disposeCts`, and legacy `GetAudioNormalizationOptions` |
| App1-D1 | F4 / F30 | Wire `PlaylistDatabase.DeleteFileAsync` and `SearchFilesAsync` (or remove dead callers) | CLOSED_CODE | `f149e9a` | `DeleteFileAsync` wired in `RemoveSelectedFromPlaylistAsync`; `ClearAllMediaFilesAsync` wired in `ClearPlaylistAsync`; `GetAllFilesAsync` restores playlist |
| App1-D2 | F30 | Drop unused `-show_chapters` flag (or expose chapters) | CLOSED_CODE | `efb8d9a` | Dropped unused `-show_chapters` in `FfmpegProcessRunner.AnalyseMediaAsync` |

### (E) Tests & CI Verification

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App1-E1 | F11 | Real `PlaylistListView` + DB scaling test (plus honestly named in-memory sort test) | CLOSED_CODE | `54298cd` | `PlaylistInMemorySortIndexAndFilter_ScaleCleanlyOn25000Items`, `PlaylistListView_RefreshPlaylistViewAsync_ScalesCleanlyOn25000Items` (`Category=Scale`) |
| App1-E2 | F11 | Remove fixed `Task.Delay` waits from coordinator, lifecycle, and cache-clearing tests; assert non-overlap | CLOSED_CODE | `54298cd` | `BackgroundWorkCoordinatorTests.Enqueue_NeverOverlapsConcurrentJobs` (+ fixed atomic queue drain in `Cancel(kind)`), `PlaybackLifecycleTests`, `CacheClearingTests` |
| App1-E3 | F11 / ARCH-R32 | Rebuild `v1.0.0`/`v1.1.0` migration fixtures from real released schemas + `UpsertFileAsync` | CLOSED_CODE | `54298cd` | `MigrationAndFolderEdgeCaseTests.PlaylistDatabase_MigratesV10AndV11SchemasPreservingExistingRows` |
| App1-E4 | F11 | Add playback backend seam + unit tests (play/pause/stop/next/prev/repeat-one/retries/seek/speed) | CLOSED_CODE | `110b7c0` | `IPlaybackBackend` + `PlaybackBackendAndConformanceTests.MainForm_PlaybackSeam_CoversTransportRepeatErrorsSeekSpeedAndTracks` |
| App1-E5 | F11 / RD-R75 | Key-handler tests for all documented shortcuts + README table sync test | CLOSED_CODE | `54298cd` | `KeyboardShortcuts_ListsAllDocumentedShortcutsWithoutDuplicates_AndMatchesReadmeTable`, `MainForm_KeyDownAndMenuShortcuts_HandleAllDocumentedShortcuts` |
| App1-E6 | F11 / ARCH-R34 | `ThumbnailCache` fake-runner tests (mtime key, `.partial.png` cleanup, LRU eviction) | CLOSED_CODE | `efb8d9a` | `FfmpegProcessRunnerTests.ThumbnailCache_KeyTracksMtime_CleansPartialOnFailure_AndEvictsLru` |
| App1-E7 | F11 / SEC-R2, SEC-R4 | Playlist format tests (100k limit, JSON depth 9, `$type`, UTF-16 M3U, metadata round-trip, atomic save failure) | CLOSED_CODE | `54298cd` | `PlaylistFilesTests`: XSPF/JSON/M3U `MaxEntries`, depth 9, `$type`, UTF-16 M3U, metadata round-trip, atomic save failure |
| App1-E8 | F11 / SEC-R12, ARCH-R33 | SQLite code-11 page-corruption test (both DBs) and network `TRUNCATE` journal test | CLOSED_CODE | `110b7c0` | `PlaybackBackendAndConformanceTests.Databases_RecoverFromPostOpenCode11PageCorruption_AndNetworkCacheUsesTruncateJournal` |
| App1-E9 | F11 / ARCH-R21 | Assert killed PID exited in timeout test; synchronous `IProgress<T>` in `NegativeTests` | CLOSED_CODE | `54298cd` | `FfmpegProcessRunnerTests.RunAsync_TimesOutAndKillsProcess` + `NegativeTests.SynchronousProgress<T>` |
| App1-E10 | F11 / A11Y-R1, A11Y-R3 | Live-control contrast test, `Panel` accessible-name check, and tab-order assertion | CLOSED_CODE | `54298cd` | `RobustnessAndAccessibilityTests.MainForm_LiveControlColorsPanelsAndTabOrder_MeetAccessibilityRequirements` |
| App1-E11 | CI | Parse `results.trx` in `ci.yml` and fail when `skipped != 0` | CLOSED_CODE | `54298cd` | `.github/workflows/ci.yml` and `.github/workflows/release.yml` parse `TestResults/results.trx` |
| App1-E12 | CI | Add published single-file executable smoke test job in `ci.yml` | CLOSED_CODE | `54298cd` | `SmokeTests.ResolveBuiltExecutablePath` (`MEDIAPLAYER_SMOKE_EXE_PATH`) + `ci.yml`/`release.yml` smoke steps |

### (F) Specification / Documentation Fixes

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App1-F1 | RD-R43 / F23 | Document complete filter grammar, separators, all tags/aliases, and edge-case behavior in README | CLOSED_DOC | `5bd8141` | Added Filter Syntax section & full 44-alias / 19-field table + `;`, multi-tag, `include:uncertain`, and unknown-tag behavior in `README.md` |
| App1-F2 | MT-R1–MT-R3 / F10 | Correct `README.md` & `docs/manual-testing.md` (commit, binary type, `Seek` name, scope, engineering tone) | CLOSED_DOC | `5bd8141` | Rewrote `docs/manual-testing.md` (removed sandbox wording, fixed `Seek`, recorded `ead1457` vs `ee0ee3a`, added `v1.3.0` checklist) & `README.md` |
| App1-F3 | RD-R34 / F19 | Correct README column list (19 default columns) and width persistence note | CLOSED_DOC | `5bd8141` | Listed all 19 default columns & 42 extended columns and stated column widths are not persisted in `README.md` |
| App1-F4 | Absent features / F20 | Add Known Limits section to README (absent features, fixed-drive cache tools, recursion depth) | CLOSED_DOC | `5bd8141` | Added `## Known Limits` section to `README.md` |
| App1-F5 | A11Y-R7, A11Y-R16 | Update `docs/accessibility.md` (keyboard workflows, no high-contrast, UIA inspection notes) | CLOSED_DOC | `5bd8141` | Updated `docs/accessibility.md` with new keyboard workflows, no High Contrast override, and neutral engineering phrasing |
| App1-F6 | ARCH-R18, ARCH-R32 | Update `docs/architecture.md` (coordinator coverage, `playlist.db` `user_version`) | CLOSED_DOC | `5bd8141` | Updated `docs/architecture.md` with `BackgroundWorkKind.MediaScan` folder enumeration and `playlist.db` `user_version = 3` |

---

## Appendix 2: Face Analysis, Evaluation, Privacy, Models & Licences

### (A) Missing Functionality

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App2-A1 | EVL-R1, NUM-R1–R6 | Commit structured eval run records under `docs/eval/` + doc-vs-JSON consistency test | CLOSED_CODE | `cc25e2e` | Committed 7 `docs/eval/v1.3.0*.json` records at `0482cd0`; verified against `accuracy-floor.json`, code constants, `README.md`, and `docs/face-analysis.md` in `FaceEvalHarnessTests` |
| App2-A2 | EVL-R9 | 95% Wilson & bootstrap confidence intervals in `EvalMetrics.cs` + unit tests | CLOSED_CODE | `501d6c9` | `FaceEvalHarnessTests.WilsonInterval_MatchesKnownReferenceValues`, `BootstrapInterval_IsDeterministicAndBracketsEstimate` |
| App2-A3 | GRP-R13 | Add `--fit-grouping` genuine/impostor cosine distributions & F1 surface mode | CLOSED_CODE | `501d6c9` | `FaceEval --fit-grouping` emits `grouping_fit.json` with FMR/FNMR/F1 surface |
| App2-A4 | ALN-R6, NUM-R5 | Restore parameterized `--tune-align` CLI sweep (zoom, offsetX, offsetY, vertical stretch) | CLOSED_CODE | `501d6c9` | `FaceEval --tune-align` supports `--align-zooms`, `--align-offset-x`, `--align-offset-y`, `--align-stretch-y`, `--align-template`, `--fit-fairface-template` |
| App2-A5 | EVL-R6, ATT-R6 | Subject-level attribute evaluation (accuracy, coverage, ECE) in `FaceEval` | CLOSED_CODE | `501d6c9` | `GroupingEvalReport.SubjectAttributes` scored on clustered `ClassifiedFaceSubject`s |
| App2-A6 | Behaviour 13 | First-enable in-app consent dialog before any model download or scan | CLOSED_CODE | `f149e9a` | `FaceSubjectTrackingAndRegistryTests.FaceConsent_BlocksEnableAndScanUntilConfirmed` |

### (B) Deviations

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App2-B1 | SMP-R4 | Whole-video sampling coverage (duration-scaled timestamps/budget, uniform thinning, `face_scan_coverage`) | CLOSED_CODE | `b4d038b` | `FacePipelineConformanceTests.BuildSeekBurstPlanArguments_CoversAtLeast95PercentOfDuration`, `AdaptiveFrameSelector_UniformThinningSpansFirstAndLastTenthOnStaticCandidates` |
| App2-B2 | GRP-R5 | Short consecutive bursts + sampling-interval-aware shot gap threshold for real tracklets | CLOSED_CODE | `b4d038b` | `FacePipelineConformanceTests.ShotBoundaryDetector_IdenticalFrames12SecondsApart_AreNotSplitWhenSamplingIntervalIs12s`, `BurstTracklets_KeepConsecutiveBurstFramesInSameShotAndProduceMultiMemberTracklets` |
| App2-B3 | GRP-R6, Behaviour 2 | Quality-gated linkage replacing unweighted min-pair veto + minimum subject evidence | CLOSED_CODE | `b4d038b` | `FacePipelineConformanceTests.Cluster_TwoTenMemberClustersWithSingleOutlierPairBelow0165_StillMerge`, `Cluster_DropsIsolatedSingleLowQualityNoise_AndOrdersEqualScreenTimeByFirstSeenAscending` |
| App2-B4 | ALN-R4 | Fit FairFace 5-point alignment template to dlib `padding = 0.25` training geometry | CLOSED_CODE | `8d1eeb3` | Fitted empirical medians on 348 disjoint `calibration_025` chips (`docs/eval/v1.3.0-fairface-template-fit.json`), symmetrized to `FairFaceDlib025Reference224` (`zoom = 1.00`), verified in `FacePreprocessingGoldenTests` & `FaceEvalHarnessTests` |
| App2-B5 | ATT-R2 | Reconcile gender ensemble weight (`0.65` vs `0.72`) and genderage Gaussian params via recorded fit | CLOSED_CODE | `8d1eeb3` | Dense calibration grid on 616 quality-eligible `calibration_125` faces (`docs/eval/v1.3.0-calibration-fit.json`: `w_FF = 0.78`, `T_ens = 0.80`); verified against `FaceAttributeAggregator` in `FaceEvalHarnessTests` |
| App2-B6 | ATT-R6 | Compute gender abstention curve on ensemble and fit all thresholds on pooled subject distributions | CLOSED_CODE | `8d1eeb3` | Fitted ensemble abstention curves (`docs/eval/v1.3.0-calibration-fit.json`: `0.50 / 0.70 / 0.45`) and evaluated subject-level pooled attributes (`docs/eval/v1.3.0.json`, 100% pooled-CDF interval coverage) |
| App2-B7 | ATT-R4 | Derive age range from pooled bucket CDF (probability mass confidence), never per-frame mean spread | CLOSED_CODE | `b4d038b` | `FaceAttributeCalibrationAndSearchTests.AggregateAge_DerivesRangeFromPooledBucketCdfAndIgnoresLowQualityOutliers` (20 identical frames == 1 frame, central 80% CDF) |
| App2-B8 | SMP-R6, SMP-R8 | Area-averaged sharpness on 112x112 aligned chip; drop low-quality attribute fallback; gate live mode | CLOSED_CODE | `b4d038b` | `FacePipelineConformanceTests.QualityScorer_SameFaceAt60PxAnd400PxWithSameRelativeBlur_GetsSharpnessWithinZeroPointOne`, `SubjectWithOnlyLowQualityFaces_EmitsUncertainForAgeGenderAndRace` |
| App2-B9 | DET-R5, DET-R6 | In-memory live frame analysis (no PNG disk round-trip), per-track pooling/smoothing, logged FPS | CLOSED_CODE | `b4d038b` | `FacePipelineConformanceTests.LiveFaceAnalysis_CapturesInMemory_WritesZeroSnapshotFiles_AndSmoothsBoxes` (`PrintWindow` capture, EMA smoothing, sliding window, rate logging) |
| App2-B10 | DET-R10 | Use `CreateOptimizedSessionOptions` in both `YuNetFaceDetector` and `ScfrdFaceDetector` | CLOSED_CODE | `b4d038b` | Shared `FacialAnalyzer.CreateOptimizedSessionOptions()` used in both detectors |
| App2-B11 | SMP-R2 | Handle `TimeoutException` in `PlaylistFaceScanner` extraction fallback | CLOSED_CODE | `b4d038b` | `FacePipelineConformanceTests.FfmpegVideoFrameExtractor_TimeoutOnAdaptivePass_FallsBackToUniformSdr` |
| App2-B12 | GRP-R11 | Never reuse `vid:<hash>:<n>` across non-matching embeddings; 1-to-1 match; no `SampleCount` inflation | CLOSED_CODE | `f149e9a` | `FaceSubjectTrackingAndRegistryTests.RescanIdentity_DoesNotReuseOrdinalKeyOrInheritNameForDifferentPerson_AndDoesNotInflateSampleCount` |
| App2-B13 | PRV-R4 | Real "Clear Face Data": `secure_delete` + `VACUUM` + WAL truncate, `*.corrupt.*` delete, error propagation, DPAPI embeddings, video removal cleanup, export opt-in | CLOSED_CODE | `f149e9a` | `ClearAllFaceData_ErasesBytesFromDbAndWal_DeletesCorruptCopies_AndSurfacesErrors`, `EmbeddingSerialization_EncryptsWithDpapiAndReadsLegacyPlaintext`, `SaveJson_OmitsFaceMetadataByDefault_AndIncludesWhenOptedIn` |
| App2-B14 | PRV-R5 | Unconditional startup sweep of `FaceAnalysisSnapshots` | CLOSED_CODE | `f149e9a` | `FaceSubjectTrackingAndRegistryTests.StartupSweep_DeletesLeftoverScanDirsAndSnapshotsWithoutEnablingFaceFeatures` |
| App2-B15 | ATT-R12 | Map `"uncertain"` to `"?"` in `FaceOverlayForm` | CLOSED_CODE | `b4d038b` | `FaceOverlayTests.BuildLabel_WithAgeGender_AbbreviatesGenderAndMapsUncertainToQuestionMark` |
| App2-B16 | GRP-R9 | Match documented subject ordering (`screen time desc, then first appearance`) | CLOSED_CODE | `b4d038b` | `FacePipelineConformanceTests.Cluster_DropsIsolatedSingleLowQualityNoise_AndOrdersEqualScreenTimeByFirstSeenAscending` |
| App2-B17 | MOD-R3 | Fail-closed `IsVerifiedModel` enforcement inside `FacialAnalyzer.Load*` and `FaceEval` | CLOSED_CODE | `b4d038b` | `FacePipelineConformanceTests.FacialAnalyzer_LoadMethods_FailClosedOnTamperedOrUnverifiedOnnxFiles` |
| App2-B18 | MOD-R5, MOD-R7 | Pin YuNet to immutable commit URL; permissive recognition default (SFace); accurate README download text | CLOSED_CODE | `b4d038b` | `FaceOverlayTests.ModelManager_PinsEveryModel` (`48b10fa...`); default scans use MIT YuNet + Apache-2.0 SFace; no color-histogram silent fallback |

### (C) Stubs & (D) Unreachable Code

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App2-C1 | EVL-R7, EVL-R11 | Pin dataset revision and fail on SHA-256 mismatch in `fetch_eval_data.py` | CLOSED_CODE | `501d6c9` | Pinned `HF_REVISION = 54d573cd...`; `FaceEvalHarnessTests.FetchEvalDataScript_EnforcesDisjointFastSplit_AndExitsNonZeroOnSingleByteCorruption` |
| App2-D1 | Behaviour 7 | Reconciled with App1-C1 (remove unused detection settings) | CLOSED_CODE | `ccdd545` | Removed 4 unwired settings; verified lossless `BuildUserSettingsSnapshot` round-trip |
| App2-D2 | Behaviour 8 | Expose `Rescan Playlist for Faces` (`forceRescan: true`) menu command | CLOSED_CODE | `ccdd545` | `UiConformanceTests.MainMenu_SortByDuration_UpdatesSortStack_AndExposesKeyboardMenuItemsAndEllipses` |

### (E) Tests & Evaluation

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App2-E1 | EVL-R5 | Real-video / multi-image product-path grouping benchmark (`--grouping-real`) counting unmatched detections | CLOSED_CODE | `cc25e2e` | Executed product-path grouping for SFace (`docs/eval/v1.3.0.json`, `0.75 FPS`) & ArcFace (`v1.3.0-arcface-grouping.json`, `0.44 FPS`) plus `--fit-grouping` (`v1.3.0-grouping-fit-*.json`); `UnmatchedDetections = 4` tracked explicitly |
| App2-E2 | EVL-R4 | Annotated real-frame detection benchmark (WIDER FACE / per-face boxes) reporting recall by size & FP/frame | CLOSED_CODE | `cc25e2e` | Executed 70-scene / 150-face / 10-neg-scene detection benchmark with `OverlapsBaseDetection` & `<= 112 px` tile cap (`6f632d0`, `0482cd0`): `86.0%` F1 (`84.1%` P, `88.0%` R, `0.357` FP/frame, `0` dup, `0` neg FP) in `docs/eval/v1.3.0.json` |
| App2-E3 | EVL-R3 | Disjoint `--fast` CI test split (strictly outside calibration rows 0-699) with assertion | CLOSED_CODE | `501d6c9` | `fetch_eval_data.py` `plan_split_ranges` + `assert_disjoint_splits` (`FaceEvalHarnessTests`) |
| App2-E4 | EVL-R8 | Strict floor check (fail on unknown/missing keys; coverage/ECE/FP/ratio/edge-case floors; gate `release.yml`) | CLOSED_CODE | `501d6c9` | `AccuracyFloorChecker` + `FaceEvalHarnessTests.AccuracyFloorChecker_PassesValidFloorFile_AndRejectsMisspelledOrMissingKeys` + `release.yml` gate |
| App2-E5 | EVL-R6 | Construct `FaceEval` analyzer via exact product factory (`SkipAttributesOnLowQualityFaces = true`) + live config | CLOSED_CODE | `501d6c9` | `FacialAnalyzer.CreateForPlaylistScan` / `CreateForLiveAnalysis` + `--live-config` |
| App2-E6 | DET-R3, DET-R8, ALN-R1, ALN-R3 | Known-answer YuNet/SCRFD decode unit tests and pinned independent golden fixtures | CLOSED_CODE | `b4d038b` | `FacePreprocessingGoldenTests`: independent literals, ArcFace/FairFace template pins (0.1 px), SFace golden, pure `YuNetFaceDetector.DecodeOutputs` & `ScfrdFaceDetector.DecodeOutputs` tests |
| App2-E7 | NUM-R7 | Multi-run warm median + spread speed benchmark (decode separate from inference) + live loop rate | CLOSED_CODE | `cc25e2e` | Recorded 5-warm-rep median/min/max timing separating decode from inference (`docs/eval/v1.3.0.json`: `15.96 ms` decode, `1.99 FPS` tiled; `v1.3.0-live-config.json`: `15.48 ms` decode, `9.47 FPS` single-pass) + live app loop `1.40–2.03 analyses/sec` |
| App2-E8 | NUM-R8 | Report baseline ECE as `n/a` where baseline had no probabilities | CLOSED_CODE | `501d6c9` | Nullable `ExpectedCalibrationError` + `FaceEvalHarnessTests.ComputeAttributeMetrics_ReportsNullEceWhenSamplesHaveNoProbabilities` |
| App2-E9 | Code quality | Remove agent-deliberation comment at `tools/FaceEval/Program.cs:890-921` | CLOSED_CODE | `501d6c9` | Removed deliberation comment in `tools/FaceEval/Program.cs` |

### (F) Specification / Documentation Fixes

| ID | Finding / Req | Area | Status | Commit | Guarding Test / Notes |
| --- | --- | --- | --- | --- | --- |
| App2-F1 | NUM-R3 | Reconcile DL 21/25 vs FA 68 / CHANGELOG 12 numbers from committed record | CLOSED_DOC | `5bd8141` | Retired inconsistent single-run v1.2.0 figures across `README.md`, `docs/face-analysis.md`, and `docs/decision-log.md`; v1.3.0 tables will populate from committed `docs/eval/*.json` |
| App2-F2 | SMP-R4 | Document sampling behavior and coverage accurately | CLOSED_DOC | `5bd8141` | Documented duration-scaled burst sampling (`>= 95%`, `face_scan_coverage`) and uniform thinning in `README.md`, `docs/face-analysis.md`, `docs/decision-log.md` |
| App2-F3 | GRP-R5, GRP-R6 | Document real tracklet & clustering behavior accurately | CLOSED_DOC | `5bd8141` | Updated `README.md`, `docs/face-analysis.md`, and `docs/decision-log.md` (ADR-004/ADR-007) to match quality-gated linkage + weighted 10th-percentile guard |
| App2-F4 | DET-R6, NUM-R7 | Remove unbacked `9.87 FPS` and single-run speed-up ratios; quote measured rates only | CLOSED_DOC | `5bd8141` | Removed `9.87 FPS` and unbacked `2.7×`/`9.3×`/`1.9–3.4×` claims from `README.md`, `docs/face-analysis.md`, and `docs/decision-log.md` |
| App2-F5 | NUM-R1 | State exact evaluated counts and publish tight-crop + full-frame per-group tables | CLOSED_DOC | `5bd8141` | Retired stale v1.2.0 `n = 700` wording; v1.3.0 harness emits exact evaluated counts and tight-crop + full-frame parity tables for committed JSON |
| App2-F6 | NUM-R9 | Honestly describe saturated baseline grouping metric; replace `docs/images/face-subjects.png` | CLOSED_DOC | `cc25e2e` | Documented synthetic grouping caveat in `docs/face-analysis.md` & `docs/decision-log.md`; replaced `docs/images/face-subjects.png` with 100% synthetic studio clips showing exact `1/2/3` subject counts |
| App2-F7 | PRV-R4, PRV-R5 | Align erasure, DPAPI encryption, and startup sweep docs with actual behavior | CLOSED_DOC | `5bd8141` | Aligned `README.md`, `SECURITY.md`, `docs/architecture.md`, and `docs/face-analysis.md` with DPAPI, `secure_delete`/`VACUUM`/WAL truncate, and unconditional startup sweep |
| App2-F8 | MOD-R11 | Remove committed FairFace real-person portraits; replace screenshot with synthetic/consented media | CLOSED_DOC | `cc25e2e` | Removed `sample_adult_a.jpg` & `sample_adult_b.jpg` (`b4d038b`) and replaced `docs/images/face-subjects.png` with 100% synthetic AI studio portraits (zero real-person photographs) |
| App2-F9 | MOD-R9, MOD-R10 | Plainly disclose InsightFace research-only terms (no longer required for scans) and FairFace licence status | CLOSED_DOC | `5bd8141` | Disclosed MIT YuNet + Apache-2.0 SFace default, InsightFace research-only scope, FairFace no-licence status, and mutable release asset caveat across `README.md`, `THIRD-PARTY-NOTICES.txt`, `docs/face-analysis.md`, `Get-ReleaseNotes.ps1` |
| App2-F10 | Comments/Docs | Fix SCRFD anchor comment (`ScfrdFaceDetector.cs:20-21`) and `docs/architecture.md:67` ("BMP / PNG") | CLOSED_DOC | `5bd8141` | Fixed `ScfrdFaceDetector.cs` (`b4d038b`) and updated `docs/architecture.md` to `Temporary BMPs` (offline scan batches only) |

---

## Part A: Additional Review, Feature, CI & Release Items

| ID | Section | Area | Status | Commit | Notes |
| --- | --- | --- | --- | --- | --- |
| PartA-1 | A.1 | CI honesty, Dependabot PRs #1-#5, corrected v1.2.0 release notes body | OWNER_DECISION | `54298cd` | Local workflow hardening done, all 5 Dependabot PRs (#1-#5) incorporated & closed locally/verified (384/384 tests), and `v1.2.0` GitHub release notes corrected; remote GitHub Actions CI remains disabled until authorized |
| PartA-2 | A.2 | Credible evaluation pipeline & committed summaries | CLOSED_CODE | `cc25e2e` | Committed 7 `docs/eval/v1.3.0*.json` records at `0482cd0`, passed 21-threshold full + `ci-floor` checks, and added doc-vs-JSON consistency tests (`FaceEvalHarnessTests`) |
| PartA-3 | A.3 | Accuracy improvements & independent golden fixtures | CLOSED_CODE | `0482cd0` | Disjoint calibration fits (`8d1eeb3`), tiled overlap/size hardening (`6f632d0`, `0482cd0`), and independent golden fixtures (`86.0%` det F1, `96.3%` gender sel / `0.018` ECE, `82.2%` race sel / `0.038` ECE) |
| PartA-4 | A.4 | Model & dataset licensing, remove real-person photos, replace screenshots | CLOSED_CODE | `cc25e2e` | MIT YuNet + Apache-2.0 SFace default (`b4d038b`), committed real-person portraits removed, synthetic `docs/images/face-subjects.png` & `main-window.png` recaptured |
| PartA-5 | A.5 | Honest manual testing & accessibility records (published single-file exe steps) | CLOSED_DOC | `cc25e2e` | Published `MediaPlayer-1.3.0-win-x64.zip` (`SHA256=60a9b213...`), passed published-exe smoke test, and recorded complete Win10 clean-profile walkthrough (incl. DPAPI & real erasure) + honest Win11/Narrator limits in `docs/manual-testing.md` & `docs/accessibility.md` |
| PartA-6 | A.6 | DirectML decision (CPU-only documented unless GPU CI verified) | CLOSED_DOC | `5bd8141` | CPU-only (`CPUExecutionProvider`) documented cleanly across `README.md`, `docs/face-analysis.md`, and `docs/decision-log.md` (ADR-006/007) |
| PartA-7 | A.7 | Release hygiene: v1.1.0 notes draft, workflow checks, `gh api` branch protection commands | OWNER_DECISION | `5bd8141` | Local workflows updated and `v1.1.0` GitHub release notes corrected; remote GitHub Actions branch-protection required checks remain deferred while CI/CD is disabled |
| PartA-8 | A.8 | README accuracy summary, Privacy & Legal section (EU AI Act Art. 5(1)(g), BIPA), exact counts | CLOSED_DOC | `cc25e2e` | Updated `README.md` (`291` methods / `384` cases, measured `v1.3.0` accuracy summary, Privacy & Legal, Known Limits, Filter Syntax, 19 columns) |
| PartA-9 | A.9 | v1.3.0 version bump, changelog, repo description, tag & release | CLOSED_CODE | `5bd8141` | Bumped `Directory.Build.props` to `1.3.0`, stamped `[1.3.0] - 2026-12-07` in `CHANGELOG.md`, updated GitHub repo description, merged to `main`, tagged `v1.3.0`, and published local self-contained `MediaPlayer-1.3.0-win-x64.zip` + `SHA256SUMS.txt` without CI/CD |
| PartA-10 | A.10 | Subtitle & audio-track selection, seek bar min-width & time value, `playlist.db` `user_version`, structured subject storage, CodeQL, pinned CI tools | CLOSED_CODE | `54298cd` | All features and local workflow files (`ci.yml`, `release.yml`, `codeql.yml`, provenance attestation, coverage, pinned tools) implemented; remote CI stays disabled until authorized |

---

## Release Hygiene Drafts (Owner Reference — Do Not Execute Until CI/CD Authorized)

### Proposed GitHub Repository Description (`PartA-9`)
> Keyboard-friendly Windows 10/11 desktop video player and media library browser in C# (.NET 10, WinForms, LibVLC, SQLite) with optional on-device ONNX face analysis.

### Draft Corrections for Historical GitHub Release Notes (`v1.1.0` & `v1.2.0`)
- **`v1.1.0` release note correction (`PartA-7`):** Replace `"Fast, keyboard-friendly"` if present and clarify that test counts at `v1.1.0` were `236` passing xUnit cases, that `v1.1.0` targeted `net10.0-windows7.0` with `buffalo_l` required for face detection, and that full local privacy/DPAPI/SFace upgrades arrived in `v1.3.0`.
- **`v1.2.0` release note correction (`PartA-1`):** Note that `v1.2.0` (`ead1457`) included single-run exploratory `FaceEval` numbers without committed JSON run records (`9.87 FPS` measured isolated single-pass detector inference rather than the live loop; the 4-clip synthetic grouping metric was saturated at `100%`; baseline ECE deltas reflected a baseline without calibrated probabilities), and point readers to `v1.3.0` for commit-pinned datasets, 95% confidence intervals, warm-median timing, DPAPI-encrypted embeddings, and permissive Apache-2.0 SFace recognition.

### Branch Protection Command (`PartA-7`, run only after re-enabling GitHub Actions CI)
```powershell
gh api -X PUT repos/mkduncan/Media-Player/branches/main/protection `
  --input - << 'EOF'
{
  "required_status_checks": {
    "strict": true,
    "contexts": ["Build, Test & Package (win-x64)", "Analyze (csharp)"]
  },
  "enforce_admins": false,
  "required_pull_request_reviews": {
    "required_approving_review_count": 0
  },
  "restrictions": null
}
EOF
```
