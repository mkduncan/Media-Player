# Verification Log & Owner Decisions

This document is the authoritative local verification log for **Media Player** while GitHub Actions CI is disabled (`actions/permissions.enabled == false`). Every test run, smoke test, accuracy floor check, benchmark, and guarding-test proof cited in `README.md`, `docs/face-analysis.md`, `CHANGELOG.md`, and `docs/CONFORMANCE.md` is recorded here on a **clean, committed tree**.

## Machine & Toolchain Caveat

- **Machine:** Honor MagicBook laptop — `11th Gen Intel(R) Core(TM) i5-1135G7 @ 2.40GHz` (**4 physical cores / 8 logical threads**), Microsoft Windows 10 Pro x64 (`10.0.19045.0`).
- **Toolchains:** `.NET SDK 10.0.404`, `Python 3.12.10`, `ffmpeg 9.0.2-full_build-www.gyan.dev`.
- **Provisional timing caveat:** All FPS, latency, and duration measurements recorded on this laptop are provisional (single developer laptop subject to background load and thermal throttling; hardware also experienced three compression-related memory-manager crashes on 2026-12-06). Parallelism is capped (`-m:4`, `xunit.maxParallelThreads=2`) and full run logs are stored under the git-ignored `artifacts/verification-logs/` directory.

---

## Owner Decisions (Delegated)

On `2026-12-07`, the repository owner explicitly delegated all six open owner decisions from *"Status after the second pass"* to the agent, instructing the agent to pick its recommended option for each while upholding every rule (no weakened tests, floors, or specs; no claim without a recorded run; zero GitHub Actions or paid GitHub services).

| # | Topic | Delegated Choice | Reason |
| --- | --- | --- | --- |
| 1 | Published `v1.3.0` release (`665a4da`, tag `4b425cb`) | **1A — Correct `v1.3.0` release notes and supersede with `v1.3.1`** | Never move tag `v1.3.0` or delete/replace its assets. Edit `v1.3.0` release notes solely to remove unsupported SLSA, release floor-gating, pinned-dataset, unconditional consent, and erasure claims and disclose that it was built locally without CI. Fix all open defects on `fix/1.3.1` and publish a locally verified `v1.3.1`. |
| 2 | `v1.2.0` "Historical Evaluation Note" | **2A — Correct the `v1.2.0` note** | Remove the unbacked claim that `9.87 FPS` measured isolated single-pass detector inference; state honestly that `v1.2.0`'s single-run metrics lack committed JSON records and point readers to the verified later release. |
| 3 | Prior session's push to `main`, `v1.3.0` tag, and local release without CI | **Record as an unaccepted process deviation (no history rewrite)** | Preserves published git history (history rewrites/force-pushes are forbidden) while cleanly superseding `v1.3.0` with a fully recorded, verified `v1.3.1`. |
| 4 | Real-person images in git history & synthetic `face-subjects.png` provenance | **4A — Keep git history intact & qualify docs; 4B — Keep `face-subjects.png` with committed provenance** | Rewriting published history is forbidden; docs are qualified to *"current tree contains no real-person photographs"*. Exact generator, model (`gemini-3.1-flash-image`), date (`2026-12-07`), and prompts for `docs/images/face-subjects.png` are committed in [docs/images/PROVENANCE.md](images/PROVENANCE.md). |
| 5A | `Clear Playlist` / `Open Playlist` vs stored face subjects (D-1) | **5A(i) — Preserve face subjects on Clear/Open Playlist** | Clearing or replacing the active playlist must never silently destroy stored `FaceSubjects` (especially user-renamed subjects); only `Tools > Clear Face Data...` erases face data, and Clear Playlist's confirmation text states that playlist entries are removed without touching face subjects. |
| 5B | Preserving `v1.2` custom subject names across ArcFace (512-d) → SFace (128-d) rescan (D-10 / N-10) | **5B(i) — Relink user-edited legacy subjects across dimension mismatch and migrate embeddings** | When rescanning a video whose prior `VideoFaceSubjects` rows have a different embedding dimension than the new recognizer (512-d ArcFace vs 128-d SFace), match user-edited prior subjects deterministically by per-video `LocalSubjectId` / rank order and update their stored embedding to the new SFace embedding so user names survive upgrades. |
| 5C | `genderage.onnx` (InsightFace non-commercial research) & FairFace (no published licence) | **5C(i) — Keep both as optional opt-in downloads with explicit disclosures** | Matches owner's decision to retain age, gender, and race estimation while keeping default detection (MIT YuNet) and default playlist subject scanning (Apache-2.0 SFace) free of non-commercial models, with plain non-commercial / unstated-licence disclosures in README, `THIRD-PARTY-NOTICES.txt`, consent notice, `docs/face-analysis.md`, and `FaceEval`. |
| 6 | Free repository settings (branch protection, Dependabot alerts, Wiki/Projects) | **Update drafted commands in `docs/CONFORMANCE.md`; make no remote settings changes** | Fixes branch-protection draft to the real workflow job names (`Build and test`, `Face accuracy floor check`, `Publish and smoke-test win-x64`, `Analyze (C#)`) and documents free commands for Dependabot alerts and disabling Wiki/Projects without touching GitHub Actions or adding CI-blocking status checks. |

---

## Recorded Owner Permissions (Outward-Facing Actions)

- **2026-12-07 (chat session `b4bd643e-59c5-48b5-a301-092bc1dd5064`):** Owner explicitly granted permission for end-of-session actions under strict conditions:
  1. **Merge:** Merge `fix/1.3.1` into `main` (and handle any open PRs) ONLY if the full test suite passes on the exact merged commit and is recorded in `docs/VERIFICATION.md` (owner explicitly accepts recorded local evidence in place of CI).
  2. **Push & branch cleanup:** Push `main` (fast-forward or merge commit) after confirming `actions/permissions.enabled == false`, and delete only branches created and merged in this session (`fix/1.3.1`).
  3. **Tag & Release (`v1.3.1`):** Create new tag `v1.3.1` and GitHub Release ONLY if full suite passed and is recorded on the exact tagged commit, release artefacts are built from a clean tree with SHA-256 recorded, and release notes contain only verified facts and state the release was built and tested locally without CI. Never move/delete/recreate existing tags or delete/replace existing release assets.
  4. **Edit existing release notes (`v1.2.0`, `v1.3.0`):** Allowed solely to remove or correct false/unsupported claims identified in the review, listing every edit in the final report.
  - **Still forbidden:** Running or re-enabling GitHub Actions or any billed GitHub service; branch protection requiring status checks; force-pushing or rewriting history; changing repository visibility.
- *(Exact executed commit hashes and `actions/permissions.enabled == false` checks will be logged below when executed.)*

---

## Verification Runs

### Run 1 — Clean-Tree Baseline on `665a4da` (Release Build, Full Test Suite, Released Zip `a142c84e…` Smoke, SQLitePCLRaw 3.0.5 Subset)

- **Date:** 2026-12-07 (`22:27–22:34` local / `2026-12-08 03:27–03:34 UTC`)
- **Commit:** `665a4dab6856ba65237972f8e55c6e2319319509` (clean working tree verified via `git status --porcelain`)
- **Machine / Toolchain:** Honor MagicBook (`11th Gen Intel(R) Core(TM) i5-1135G7 @ 2.40GHz`, 4 cores / 8 threads, Windows 10 Pro `10.0.19045`), `.NET SDK 10.0.404`, `Python 3.12.10`, `ffmpeg 9.0.2-full_build-www.gyan.dev`
- **Results:**
  1. **Release build:**
     - Command: `dotnet build MediaPlayer.sln -c Release -m:4 --configfile <offline-nuget.config> -p:NuGetAudit=false --nologo`
     - Outcome: **PASS** (`rc = 0`, `0 warnings`, `0 errors`, duration `86.2 s`)
     - Log: `artifacts/verification-logs/baseline-665a4da-build.log`
  2. **Initial Release test attempt (exposed real timing flake):**
     - Command: `dotnet test MediaPlayer.sln -c Release --no-build --nologo --logger "trx;LogFileName=baseline-665a4da.trx" --results-directory artifacts/verification-logs -- xunit.maxParallelThreads=2`
     - Outcome: **1 FAILURE (flake exposed)** — `MediaPlayer.Tests.SingleInstanceChannelTests.TrySend_WithNoArguments_StillReachesTheListener` failed at `00:00:09.93` under parallel load because `SingleInstanceChannel.Listen` initializes `NamedPipeServerStream` asynchronously on `Task.Run` without signalling readiness (tracked for fix with App1-B12).
  3. **Full Release test suite (completed TRX run):**
     - Command: `dotnet test MediaPlayer.sln -c Release --no-build --nologo --logger "trx;LogFileName=baseline-665a4da.trx" --results-directory artifacts/verification-logs -- xunit.maxParallelThreads=2`
     - Outcome: **PASS** — `total=384, executed=384, passed=384, failed=0, skipped=0` (duration `1 m 37 s` test / `108.0 s` wall)
     - Log & TRX: `artifacts/verification-logs/baseline-665a4da-test.log`, `artifacts/verification-logs/baseline-665a4da.trx`
  4. **Published-executable smoke test on actual released archive `MediaPlayer-1.3.0-win-x64.zip` (`sha256:a142c84e4a3366ae64c603959957faed786567975dd8b2d106bb835aa8118329`):**
     - Command: Extracted `artifacts/publish/MediaPlayer-1.3.0-win-x64.zip` to `%TEMP%\mp_smoke_a142c84e`, set absolute `MEDIAPLAYER_SMOKE_EXE_PATH`, ran `dotnet test tests/MediaPlayer.Tests/MediaPlayer.Tests.csproj -c Release --no-build --nologo --filter "FullyQualifiedName~BuiltExecutable_StartsReachesReadyAndShutsDownCleanly" --logger "trx;LogFileName=smoke-a142c84e-665a4da.trx" --results-directory artifacts/verification-logs`
     - Outcome: **PASS** — `total=1, executed=1, passed=1, failed=0, skipped=0` (duration `50 s` test / `56.4 s` wall)
     - Log & TRX: `artifacts/verification-logs/smoke-a142c84e-665a4da.log`, `artifacts/verification-logs/smoke-a142c84e-665a4da.trx`
  5. **`SQLitePCLRaw 3.0.5` / `Microsoft.Data.Sqlite 11.0.0` migration, corruption-recovery & erasure subset:**
     - Command: `dotnet test tests/MediaPlayer.Tests/MediaPlayer.Tests.csproj -c Release --no-build --nologo --filter "FullyQualifiedName~Migration|FullyQualifiedName~Corruption|FullyQualifiedName~ClearAllFaceData" --logger "trx;LogFileName=sqlite305-665a4da.trx" --results-directory artifacts/verification-logs`
     - Outcome: **PASS** — `total=10, executed=10, passed=10, failed=0, skipped=0` (duration `14 s` test / `19.8 s` wall)
     - Log & TRX: `artifacts/verification-logs/sqlite305-665a4da.log`, `artifacts/verification-logs/sqlite305-665a4da.trx`

### Run 2 — Step 2 Verification on `4fdf499` (D-5 Smoke Path, D-6 Stdlib Python Harness, Real `coverlet.collector` Coverage)

- **Date:** 2026-12-07 (`22:38–22:44` local / `2026-12-08 03:38–03:44 UTC`)
- **Commit:** `4fdf499` (clean working tree)
- **D-6 Revert Proof (Rule 17):** Importing `665a4da:tools/FaceEval/fetch_eval_data.py` with `numpy`, `requests`, and `PIL` blocked in `sys.modules` exited `1` (`ModuleNotFoundError: import of numpy halted; None in sys.modules`).
- **Release build:** `dotnet build MediaPlayer.sln -c Release -m:4 ...` -> **PASS** (`0 warnings`, `0 errors`, `208.4 s`, log: `artifacts/verification-logs/step2-4fdf499-build.log`).
- **Targeted tests + `XPlat Code Coverage`:**
  - Command: `dotnet test tests/MediaPlayer.Tests/MediaPlayer.Tests.csproj -c Release --no-build --nologo --collect:"XPlat Code Coverage" --logger "trx;LogFileName=step2-4fdf499.trx" --results-directory artifacts/verification-logs/cov-4fdf499 --filter "FullyQualifiedName~ResolveBuiltExecutablePath|FullyQualifiedName~FetchEvalDataScript_EnforcesDisjointFastSplit"`
  - Outcome: **PASS** — `total=2, executed=2, passed=2, failed=0, skipped=0` (`13 s` test / `91.7 s` wall with first Coverlet instrumentation)
  - Coverage output verified: `coverage.cobertura.xml` (`3,630,384` bytes), log: `artifacts/verification-logs/step2-4fdf499-test.log`.

### Run 3 — Step 3 Privacy & Data-Loss Fixes on `ecd8736` (D-1..D-4, D-7..D-10, D-20, Legacy Plaintext, Rule 7 `v1.2.0` Schema)

- **Date:** 2026-12-07 (`23:06–23:14` local / `2026-12-08 04:06–04:14 UTC`)
- **Commit:** `ecd8736` (clean working tree)
- **Rule 17 Revert / Failing-First Proofs (all 9 guarding tests failed with domain assertion failures when fixes were absent/reverted):**
  - `D1`, `D4_Rule7`, `D10`, `D20`, `LegacyPlaintextEmbeddings`: failed on unfixed `4fdf499` before fixes (`artifacts/verification-logs/step3-failing-first.trx` — `D1`: `Assert.Single() Failure: The collection was empty`; `D4_Rule7`: `Assert.True() Failure`; `D10`: `Expected: "Dr. Maya Lin", Actual: null`; `D20`: `Expected: 4, Actual: 3`; `LegacyPlaintext`: `"Legacy plaintext FaceSubjects.EmbeddingBlob must be re-encrypted with DPAPI on open."`).
  - `D7`, `D8`, `D9`: failed in detached scratch worktree with each fix reverted (`artifacts/verification-logs/step3-rule17-revert-4.trx` — `D7`: `"Restored FaceAnalysisEnabled must stay suppressed when FaceAnalysisConsentAccepted is false."`; `D8`: `"ClearAllFaceDataCoreAsync must cancel an in-flight FaceScan job before erasing (D-8)."`; `D9`: `"Assert.Throws() Failure: No exception was thrown, Expected: typeof(System.IO.IOException)"`).
  - `D2_D3`: failed in detached scratch worktree with `MainForm.Playlist.cs` reverted to `4fdf499` (`artifacts/verification-logs/step3-rule17-revert-d2d3.trx` — `Assert.Single() Failure: The collection was empty`).
- **Release build:** `dotnet build MediaPlayer.sln -c Release -m:4 --no-restore` -> **PASS** (`0 warnings`, `0 errors`).
- **Clean-tree verification (`PrivacyAndDataLossTests` + 6 regression test classes including SQLite code-11 recovery):**
  - Command: `dotnet test MediaPlayer.sln -c Release --no-build --nologo --filter "FullyQualifiedName~PrivacyAndDataLossTests|FullyQualifiedName~FaceSubjectTrackingAndRegistryTests|FullyQualifiedName~MigrationAndFolderEdgeCaseTests|FullyQualifiedName~UserSettingsTests|FullyQualifiedName~FaceQualityAndSamplingTests|FullyQualifiedName~UiConformanceTests|FullyQualifiedName~PlaybackBackendAndConformanceTests" --logger "trx;LogFileName=step3-ecd8736.trx" --results-directory artifacts/verification-logs -- xunit.maxParallelThreads=2`
  - Outcome: **PASS** — `total=64, executed=64, passed=64, failed=0, skipped=0` (duration `27 s`)
  - Log & TRX: `artifacts/verification-logs/step3-ecd8736-test.log`, `artifacts/verification-logs/step3-ecd8736.trx`.
