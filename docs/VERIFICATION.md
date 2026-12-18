# Verification Log & Owner Decisions

This document is the authoritative verification log for **Media Player** covering both local runs (from when GitHub Actions CI was paused during `v1.3.1`) and GitHub Actions CI runs (after Actions was re-enabled on `2026-12-08` on standard free GitHub-hosted runners). Every test run, smoke test, NuGet audit, accuracy floor check, benchmark, and guarding-test proof cited in `README.md`, `docs/face-analysis.md`, `CHANGELOG.md`, and `docs/CONFORMANCE.md` is recorded here on a **clean, committed tree**.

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
- **2026-12-08 (chat session `b4bd643e-59c5-48b5-a301-092bc1dd5064` — "CI is back"):**
  - Owner lifted the no-Actions rule for `mkduncan/Media-Player` on **standard free GitHub-hosted runners only** (never larger/self-hosted runners, Codespaces, Git LFS, or paid Packages storage), authorized re-enabling Actions on this repository (`PUT /repos/mkduncan/Media-Player/actions/permissions -F enabled=true`), authorized pushing branch `fix/1.3.2` and running/re-running workflows on it without asking, and confirmed *"Follow your own best recommendations for all decisions during this session"* for the presented ledger `owner-decision` rows (`PartA-7`: **1a-A** branch protection on `main` requiring `Build and test`, `Face accuracy floor check`, `Analyze (C#)` after green baseline CI; **1b-A** enable Dependabot vulnerability alerts & automated security updates; **1c-A** disable unused Wiki & Projects; `PartA-1`: close to `verified` after green baseline CI + live NuGet audit; `N-13`: keep resolved as `owner-decision` with no history rewrite).
  - **Executed & verified (`2026-12-08`):**
    - `PUT /repos/mkduncan/Media-Player/actions/permissions` (`enabled: true`) -> confirmed via `GET`: `{"enabled": true, "allowed_actions": "all", "sha_pinning_required": false}`.
    - `PUT /repos/mkduncan/Media-Player/vulnerability-alerts` -> `204` (`GET` returns `204`, enabled).
    - `PUT /repos/mkduncan/Media-Player/automated-security-fixes` -> `204` (`dependabot_security_updates.status == "enabled"`).
    - `PATCH /repos/mkduncan/Media-Player` (`has_wiki: false, has_projects: false`) -> `200` (confirmed `has_wiki: false, has_projects: false`).
    - `PUT /repos/mkduncan/Media-Player/branches/main/protection` -> `200` (confirmed `strict: true`, `contexts: ["Build and test", "Face accuracy floor check", "Analyze (C#)"]`, `enforce_admins: false`, `required_approving_review_count: 0`).
  - **Still requires separate explicit yes each time:** pushing to `main`, merging to `main`, creating a tag, publishing a release, editing release notes, or any further repository settings change.
- **2026-12-08 (`18:47` local / `23:47 UTC`, chat session `b4bd643e-59c5-48b5-a301-092bc1dd5064` — explicit approval for PR merge & `v1.3.2` CI release):**
  - After reviewing green CI runs `48180006315` / `48182312407` and CodeQL runs `48180010090` / `48182316804` on `fix/1.3.2`, the owner explicitly replied *"You have my explicit approval for both 1. and 2."*, authorizing:
    1. Opening a PR from `fix/1.3.2` -> `main`, merging to `main` once all required protected status checks (`Build and test`, `Face accuracy floor check`, `Analyze (C#)`) are green on the exact commit, verifying `main` CI, and deleting `fix/1.3.2`.
    2. Bumping `<Version>` to `1.3.2` in `Directory.Build.props`, adding the `1.3.2` section to `CHANGELOG.md`, embedding the release workflow CI run URL in `tools/Get-ReleaseNotes.ps1` / `.github/workflows/release.yml`, verifying green CI on that exact commit, merging to `main`, and pushing tag `v1.3.2` so GitHub Actions `release.yml` builds, tests, floor-gates, smoke-tests, SLSA-attests, and publishes `MediaPlayer-1.3.2-win-x64.zip`.

---

## CI Verification Ledger

| Date (UTC) | Commit | Workflow | Run URL | Jobs | Key Counts |
| --- | --- | --- | --- | :---: | --- |
| 2026-12-08 | `7d81592` | CI (`v1.3.2` `main`) | https://github.com/mkduncan/Media-Player/actions/runs/48191719352 | 3/3 | `427/427` passed (`0` skipped); `66.56%` lines / `53.32%` branches; `21/21` floors; `0` advisories |
| 2026-12-08 | `7d81592` | CodeQL (`v1.3.2` `main`) | https://github.com/mkduncan/Media-Player/actions/runs/48191719345 | 1/1 | `0` open alerts |
| 2026-12-08 | `7d81592` | Release (`v1.3.2`) | https://github.com/mkduncan/Media-Player/actions/runs/48194006502 | 1/1 | `427/427` passed; `21/21` floors; ZIP `sha256:531938fb...` + SLSA attestation |
| 2026-12-10 | `3ad6074` | CI (`feat/1.3.3`) | https://github.com/mkduncan/Media-Player/actions/runs/48488696937 | 3/3 | `445/445` passed (`0` skipped); `72.00%` lines / `58.39%` branches; `21/21` floors; `windows-2025` UIA `PASS`; `0` advisories |
| 2026-12-10 | `3ad6074` | CodeQL (`feat/1.3.3`) | https://github.com/mkduncan/Media-Player/actions/runs/48488699862 | 1/1 | `0` open alerts |
| 2026-12-10 | `78d21cb` | CI (`v1.3.3` `main`) | https://github.com/mkduncan/Media-Player/actions/runs/48494061136 | 3/3 | `445/445` passed (`0` skipped); `72.04%` lines / `58.41%` branches; `21/21` floors; `windows-2025` UIA `PASS`; `0` advisories; attempt 2/2 (attempt 1 failed on 1 FFmpeg process-timeout test) |
| 2026-12-10 | `78d21cb` | CodeQL (`v1.3.3` `main`) | https://github.com/mkduncan/Media-Player/actions/runs/48494061012 | 1/1 | `0` open alerts |
| 2026-12-10 | `78d21cb` | Release (`v1.3.3`) | https://github.com/mkduncan/Media-Player/actions/runs/48498126425 | 1/1 | `445/445` passed (`0` skipped); `72.04%` lines / `58.41%` branches; `21/21` floors; `windows-2025` UIA `PASS`; ZIP `sha256:7b8deaf8...` == `SHA256SUMS.txt` + SLSA attestation |
| 2026-12-11 | `894869a` | CI (`main`, PR #9 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48731423997 | 3/3 | `445/445` passed (`0` skipped); `72.05%` lines / `58.41%` branches; `21/21` floors; `windows-2025` UIA `PASS`; `0` advisories |
| 2026-12-11 | `894869a` | CodeQL (`main`, PR #9 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48731424060 | 1/1 | `0` open alerts |
| 2026-12-11 | `f5b67d8` | CI (PR #10 dispatch) | https://github.com/mkduncan/Media-Player/actions/runs/48730852641 | 2/3 | Failed in `Publish and smoke-test win-x64`: `'Playlist'` `ControlType.Table` missing from `$interactiveTypes` in Session 3 UIA script |
| 2026-12-11 | `f5b67d8` | CI (PR #10) | https://github.com/mkduncan/Media-Player/actions/runs/48730856238 | 1/3 | Cancelled when superseded by PR #10 push `1b239d2` |
| 2026-12-11 | `ae5fa9e` | CI (`main`, PR #11 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48736702297 | 3/3 | `450/450` passed (`0` skipped); `72.21%` lines / `58.73%` branches; `21/21` floors; `windows-2025` UIA `PASS`; `0` advisories |
| 2026-12-11 | `ae5fa9e` | CodeQL (`main`, PR #11 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48736702377 | 1/1 | `0` open alerts |
| 2026-12-11 | `5320642` | CI (`main`, PR #12 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48738214860 | 3/3 | `509/509` passed (`0` skipped); `77.77%` lines / `64.90%` branches; `21/21` floors; `windows-2025` UIA `PASS`; `0` advisories |
| 2026-12-11 | `5320642` | CodeQL (`main`, PR #12 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48738214879 | 1/1 | `0` open alerts |
| 2026-12-11 | `5320642` | Mutation (`main`) | https://github.com/mkduncan/Media-Player/actions/runs/48738223429 | 1/2 | Cancelled at 35m timeout on 9-file `mutation-core`; `PlaylistDatabase` `56.75%` (`563/992`) |
| 2026-12-11 | `484af4d` | CI (`main`) | https://github.com/mkduncan/Media-Player/actions/runs/48740709834 | 3/3 | `536/536` passed (`0` skipped); `77.87%` lines / `64.85%` branches; `21/21` floors; `windows-2025` 3-session UIA (forced high-contrast session `PASS`, `22` controls, `0` unnamed); `0` advisories |
| 2026-12-11 | `484af4d` | CodeQL (`main`) | https://github.com/mkduncan/Media-Player/actions/runs/48740709791 | 1/1 | `0` open alerts |
| 2026-12-11 | `da47e42` | Mutation (PR #13) | https://github.com/mkduncan/Media-Player/actions/runs/48744443906 | 3/4 | Cancelled at 40m timeout on `PlaylistColumns.cs` static initializers; `playlist-io` `50.59%`, `settings-model` `53.63%`, `database` `57.16%` |
| 2026-12-11 | `637f481` | Mutation baseline (PR #13) | https://github.com/mkduncan/Media-Player/actions/runs/48751419117 | 6/6 | **52.65%** (`1081/2053` detected across 12 non-UI files): Filter/CSV `80.81%`, Default Cols `41.38%`, Extended Cols `1.35%`, Playlist I/O `50.59%`, Settings/Models `53.13%`, Database `56.75%` |
| 2026-12-11 | `fd310d4` | CI (`main`) | https://github.com/mkduncan/Media-Player/actions/runs/48759473184 | 3/3 | `536/536` passed (`0` skipped); `77.82%` lines / `64.80%` branches; `21/21` floors; `windows-2025` 3-session UIA (forced high-contrast session `PASS`, `22` controls, `0` unnamed); `0` advisories |
| 2026-12-11 | `fd310d4` | CodeQL (`main`) | https://github.com/mkduncan/Media-Player/actions/runs/48759473034 | 1/1 | `0` open alerts |
| 2026-12-11 | `bb1aaed` | Mutation (PR #14) | https://github.com/mkduncan/Media-Player/actions/runs/48760087259 | 6/6 | **65.56%** (`1346/2053` detected across 12 non-UI files): Filter/CSV `90.12%`, Default Cols `74.71%`, Extended Cols `60.81%`, Playlist I/O `60.00%`, Settings/Models `72.68%`, Database `59.78%` |
| 2026-12-11 | `a706aaa` | CI (`main`, PR #14 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48884302885 | 3/3 | `543/543` passed (`0` skipped); `77.95%` lines / `65.65%` branches; `21/21` floors; `windows-2025` 3-session UIA `PASS`; `0` advisories |
| 2026-12-11 | `a706aaa` | CodeQL (`main`, PR #14 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48884302650 | 1/1 | `0` open alerts |
| 2026-12-11 | `a706aaa` | Mutation baseline (`main`) | https://github.com/mkduncan/Media-Player/actions/runs/48884305255 | 6/6 | **65.12%** (`1337/2053` detected across 12 non-UI files): Filter/CSV `90.12%`, Default Cols `71.26%`, Extended Cols `61.49%`, Playlist I/O `60.00%`, Settings/Models `71.93%`, Database `59.38%` |
| 2026-12-11 | `a006878` | CI (PR #15 dispatch) | https://github.com/mkduncan/Media-Player/actions/runs/48884778276 | 2/3 | Failed in `Publish and smoke-test win-x64`: `tools/Test-CleanProfileUia.ps1` referenced nonexistent `[UiaHelpers.NativeWin32]` instead of `[UiaWin32Helper]` |
| 2026-12-11 | `142edb5` | CI (PR #15 dispatch) | https://github.com/mkduncan/Media-Player/actions/runs/48890351516 | 3/3 | `544/544` passed (`0` skipped); `78.10%` lines / `65.94%` branches; `21/21` floors; `windows-2025` 3-session UIA (`ALL_UIA_CHECKS_PASSED=True`, forced high-contrast session `FOCUS_VERIFIED=5`); `0` advisories |
| 2026-12-11 | `142edb5` | CodeQL (PR #15) | https://github.com/mkduncan/Media-Player/actions/runs/48890360539 | 1/1 | `0` open alerts |
| 2026-12-11 | `1aa00d9` | CI (`main`, PR #15 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48893831483 | 3/3 | `544/544` passed (`0` skipped); `78.10%` lines / `65.94%` branches; `21/21` floors; `windows-2025` 3-session UIA (`ALL_UIA_CHECKS_PASSED=True`, forced high-contrast session `FOCUS_VERIFIED=5`); `0` advisories |
| 2026-12-11 | `1aa00d9` | CodeQL (`main`, PR #15 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48893831685 | 1/1 | `0` open alerts |
| 2026-12-11 | `8e632c3` | Mutation (PR #16) | https://github.com/mkduncan/Media-Player/actions/runs/48894678873 | 6/6 | **77.20%** (`1585/2053` detected across 12 non-UI files): Filter/CSV `93.02%`, Default Cols `96.55%`, Extended Cols `99.32%`, Playlist I/O `77.65%`, Settings/Models `88.72%`, Database `64.72%` |
| 2026-12-11 | `ac7c326` | CI (`main`, PR #16 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48900235042 | 3/3 | `555/555` passed (`0` skipped); `78.17%` lines / `66.24%` branches; `21/21` floors; `windows-2025` 3-session UIA (`ALL_UIA_CHECKS_PASSED=True`, forced high-contrast session `FOCUS_VERIFIED=5`); `0` advisories |
| 2026-12-11 | `ac7c326` | CodeQL (`main`, PR #16 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48900234752 | 1/1 | `0` open alerts |
| 2026-12-11 | `ac7c326` | Mutation (`main`, PR #16 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48900237723 | 6/6 | **77.20%** (`1585/2053` detected across 12 non-UI files): Filter/CSV `93.02%`, Default Cols `96.55%`, Extended Cols `99.32%`, Playlist I/O `77.65%`, Settings/Models `88.47%`, Database `64.82%` |
| 2026-12-11 | `d4c992c` | CI (`v1.4.0` `main`, PR #17 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48906825633 | 3/3 | `555/555` passed (`0` skipped); `78.19%` lines / `66.26%` branches (`MediaPlayer` `82.65%`/`69.58%`); `21/21` floors; `windows-2025` 3-session UIA (`ALL_UIA_CHECKS_PASSED=True`, forced high-contrast session `FOCUS_VERIFIED=5`); `0` advisories |
| 2026-12-11 | `d4c992c` | CodeQL (`v1.4.0` `main`, PR #17 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48906825530 | 1/1 | `0` open alerts |
| 2026-12-12 | `d4c992c` | Release (`v1.4.0`) | https://github.com/mkduncan/Media-Player/actions/runs/48908742092 | 1/1 | `555/555` passed (`0` skipped); `78.19%` lines / `66.26%` branches; `21/21` floors; `windows-2025` 3-session UIA `PASS` (5 of 12 controls in S3); ZIP (`204,470,816` bytes) `sha256:3ae5e3e7...` == `SHA256SUMS.txt` + SLSA attestation; published `2026-12-12T01:00:42Z` |
| 2026-12-12 | `c41d6f9` | CI (PR #18 dispatch) | https://github.com/mkduncan/Media-Player/actions/runs/48912710493 | 2/3 | `570/570` passed (`0` skipped); `78.83%` lines / `66.59%` branches; `21/21` floors; smoke `PASS`; failed in Session 1 UIA line 699 due to backslash-escaped inner quotes in PowerShell Python snippet |
| 2026-12-12 | `073048e` | CI (PR #18 dispatch) | https://github.com/mkduncan/Media-Player/actions/runs/48914728286 | 3/3 | `570/570` passed (`0` skipped); `78.83%` lines / `66.61%` branches; `21/21` floors; `windows-2025` 3-session UIA (`ALL_UIA_CHECKS_PASSED=True`, `PIC_SOUND_UIA=19`, `PIC_SOUND_FOCUS=5`, forced high-contrast session `FOCUS_VERIFIED=5`); `0` advisories |
| 2026-12-12 | `073048e` | CodeQL (PR #18) | https://github.com/mkduncan/Media-Player/actions/runs/48914733926 | 1/1 | `0` open alerts |
| 2026-12-12 | `bb13e3c` | CI (`v1.5.0` `main`, PR #18 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48917883293 | 3/3 | `570/570` passed (`0` skipped); `78.83%` lines / `66.59%` branches; `21/21` floors; `windows-2025` 3-session UIA (`ALL_UIA_CHECKS_PASSED=True`, `PIC_SOUND_UIA=19`, `PIC_SOUND_FOCUS=5`, forced high-contrast session `FOCUS_VERIFIED=5`); `0` advisories |
| 2026-12-12 | `bb13e3c` | CodeQL (`v1.5.0` `main`, PR #18 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48917883245 | 1/1 | `0` open alerts |
| 2026-12-12 | `bb13e3c` | Release (`v1.5.0`) | https://github.com/mkduncan/Media-Player/actions/runs/48919705095 | 1/1 | `570/570` passed (`0` skipped); `78.86%` lines / `66.61%` branches; `21/21` floors; `windows-2025` 3-session UIA `PASS`; ZIP (`204,488,414` bytes) `sha256:6d2b5626...` == `SHA256SUMS.txt` + SLSA attestation |
| 2026-12-12 | `6137405` | CI (PR #19 dispatch, Win11 ARM Attempt 1) | https://github.com/mkduncan/Media-Player/actions/runs/48921930383 | 3/4 | `windows-2025` jobs 3/3 `PASS`; `windows-11-arm` (`10.0.26200` ARM64) FFmpeg 7.1.1 + smoke launch `PASS` (`PE_MACHINE=0x8664`); failed in Session 1 UIA line 583 because WinForms `SendKeys` (`^e`) did not open `Picture & Sound` under Windows 11 ARM |
| 2026-12-12 | `f61b6e1` | CI (PR #19 dispatch, Win11 ARM Attempt 2) | https://github.com/mkduncan/Media-Player/actions/runs/48924055028 | 3/4 | `windows-2025` jobs 3/3 `PASS` (incl. Win32 `SendInput` UIA); `windows-11-arm` (`10.0.26200` ARM64) smoke `PASS` (`PE_MACHINE=0x8664`); failed in Session 1 UIA line 681 because another window held foreground focus (`fg=66052` vs `MainForm` `524970`), blocking `SetForegroundWindow`/`Play.SetFocus()`; job removed after 2 attempts |
| 2026-12-12 | `966395d` | CI (`main`, PR #19 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48927812912 | 3/3 | `570/570` passed (`0` skipped); `78.86%` lines (`14,460/18,336`) / `66.61%` branches (`6,218/9,334`); `21/21` floors; `windows-2025` 3-session UIA (`ALL_UIA_CHECKS_PASSED=True`, `UIA_CHECKED=22`, `UIA_UNNAMED=0`, `PIC_SOUND_UIA=19`, `PIC_SOUND_FOCUS=5` of 19, S3 `FOCUS_VERIFIED=5` of 12); `0` advisories |
| 2026-12-12 | `966395d` | CodeQL (`main`, PR #19 merge) | https://github.com/mkduncan/Media-Player/actions/runs/48927812865 | 1/1 | `0` open alerts |
| 2026-12-13 | `dc98e25` | CodeQL (PR #20, `codeql-action/init` 4.39.6) | https://github.com/mkduncan/Media-Player/actions/runs/49108982615 | 0/1 | Failed: `Loaded a configuration file for version '4.39.6', but running version '4.39.5'` (split Dependabot bump) |
| 2026-12-13 | `9c2f541` | CodeQL (PR #21, `codeql-action/analyze` 4.39.6) | https://github.com/mkduncan/Media-Player/actions/runs/49108990180 | 0/1 | Failed: `Loaded a configuration file for version '4.39.6', but running version '4.39.5'` (split Dependabot bump) |
| 2026-12-14 | `966395d` | CodeQL (`main`, `schedule`) | https://github.com/mkduncan/Media-Player/actions/runs/49395026013 | 1/1 | `0` open alerts (first recorded scheduled CodeQL run) |
| 2026-12-15 | `966395d` | Mutation (`main`, `schedule`) | https://github.com/mkduncan/Media-Player/actions/runs/49427624646 | 6/6 | **76.58%** (`1,648/2,152` detected; first run on 1.5 code): Filter/CSV `93.02%` (`160/172`), Default Cols `97.70%` (`85/87`), Extended Cols `99.32%` (`147/148`), Playlist I/O `77.65%` (`198/255`), Settings/Models `88.61%` (`358/404`), Database `64.46%` (`700/1,086`) |
| 2026-12-18 | `bed44a9` | CI (`main`, PR #22 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50207281132 | 3/3 | `Microsoft.Data.Sqlite` `11.0.0 -> 11.0.1`; `570/570` passed (`0` skipped); `78.86%` lines (`14,460/18,336`) / `66.61%` branches (`6,218/9,334`); `21/21` floors; `windows-2025` 3-session UIA `PASS`; `0` advisories |
| 2026-12-18 | `bed44a9` | CodeQL (`main`, PR #22 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50207281152 | 1/1 | `0` open alerts |
| 2026-12-18 | `0e00b3d` | CI (PR #23, `Microsoft.NET.Test.Sdk` 18.13.0) | https://github.com/mkduncan/Media-Player/actions/runs/50207765631 | 2/2 | `Build and test` + `Face accuracy floor check` `PASS` (`Publish` skipped on `pull_request`) |
| 2026-12-18 | `0e00b3d` | CodeQL (PR #23) | https://github.com/mkduncan/Media-Player/actions/runs/50207765613 | 1/1 | `0` open alerts |
| 2026-12-18 | `a6017bf` | CI (`main`, PR #23 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50209845261 | 3/3 | `Microsoft.NET.Test.Sdk` `18.12.0 -> 18.13.0`; `570/570` passed (`0` skipped); `78.83%` lines (`14,456/18,336`) / `66.59%` branches (`6,216/9,334`); `21/21` floors; `windows-2025` 3-session UIA `PASS`; `0` advisories |
| 2026-12-18 | `a6017bf` | CodeQL (`main`, PR #23 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50209845142 | 1/1 | `0` open alerts |
| 2026-12-18 | `0f5e0c4` | CI (PR #24, `codeql-action/*` 4.39.6) | https://github.com/mkduncan/Media-Player/actions/runs/50209872234 | 2/2 | `Build and test` + `Face accuracy floor check` `PASS` (`Publish` skipped on `pull_request`) |
| 2026-12-18 | `0f5e0c4` | CodeQL (PR #24) | https://github.com/mkduncan/Media-Player/actions/runs/50209872238 | 1/1 | `0` open alerts (both `init` and `analyze` on `4.39.6`) |
| 2026-12-18 | `72e9902` | CI (`main`, PR #24 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50212382814 | 3/3 | `570/570` passed (`0` skipped); `78.87%` lines (`14,462/18,336`) / `66.61%` branches (`6,218/9,334`); `21/21` floors; `windows-2025` 3-session UIA `PASS`; `0` advisories |
| 2026-12-18 | `72e9902` | CodeQL (`main`, PR #24 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50212382914 | 1/1 | `0` open alerts |
| 2026-12-18 | `93866b0` | Mutation (`test/mutation-honest-1.5.1`, `workflow_dispatch`) | https://github.com/mkduncan/Media-Player/actions/runs/50212543268 | 6/6 | **83.83%** (`1,804/2,152` detected across 12 files, `+156` vs `49427624646`): Filter/CSV `93.60%` (`161/172`), Default Cols `96.55%` (`84/87`), Extended Cols `100.00%` (`148/148`), Playlist I/O `82.35%` (`210/255`), Settings/Models `92.33%` (`373/404`), Database `76.24%` (`828/1,086`, up from `64.46%` `700/1,086`) |
| 2026-12-18 | `58f0c06` | CodeQL (PR #25, initial head) | https://github.com/mkduncan/Media-Player/actions/runs/50212501917 | 1/1 | `0` open alerts (superseded by `76c3b8d` after PR #26 merged) |
| 2026-12-18 | `58f0c06` | CI (PR #25, initial head) | https://github.com/mkduncan/Media-Player/actions/runs/50212501959 | 1/2 | `Build and test` `PASS`; cancelled during `Face accuracy floor check` when PR #25 updated to `76c3b8d` via `gh pr update-branch` |
| 2026-12-18 | `c142e07` | CI (PR #26, grouped `codeql-action` 4.39.7) | https://github.com/mkduncan/Media-Player/actions/runs/50213821576 | 2/2 | `570/570` passed (`0` skipped); `78.86%` lines (`14,460/18,336`) / `66.61%` branches (`6,218/9,334`); `21/21` floors; `0` advisories (`Publish` skipped on `pull_request`) |
| 2026-12-18 | `c142e07` | CodeQL (PR #26) | https://github.com/mkduncan/Media-Player/actions/runs/50213821516 | 1/1 | `0` open alerts (both `init` and `analyze` on `4.39.7`) |
| 2026-12-18 | `90ffb18` | CI (`main`, PR #26 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50217870764 | 3/3 | `570/570` passed (`0` skipped); `78.86%` lines (`14,460/18,336`) / `66.62%` branches (`6,219/9,334`); `21/21` floors; `windows-2025` 3-session UIA `PASS`; `0` advisories |
| 2026-12-18 | `90ffb18` | CodeQL (`main`, PR #26 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50217870826 | 1/1 | `0` open alerts |
| 2026-12-18 | `76c3b8d` | CI (PR #25, updated head) | https://github.com/mkduncan/Media-Player/actions/runs/50217886969 | 2/2 | `570/570` passed (`0` skipped); `78.86%` lines (`14,460/18,336`) / `66.61%` branches (`6,218/9,334`); `21/21` floors; `0` advisories (`Publish` skipped on `pull_request`) |
| 2026-12-18 | `76c3b8d` | CodeQL (PR #25, updated head) | https://github.com/mkduncan/Media-Player/actions/runs/50217886915 | 1/1 | `0` open alerts |
| 2026-12-18 | `afe0828` | CI (`main`, PR #25 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50220637893 | 3/3 | `570/570` passed (`0` skipped); `78.83%` lines (`14,456/18,336`) / `66.59%` branches (`6,216/9,334`); `21/21` floors; `windows-2025` 3-session UIA `PASS`; `0` advisories |
| 2026-12-18 | `afe0828` | CodeQL (`main`, PR #25 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50220638009 | 1/1 | `0` open alerts |
| 2026-12-18 | `bed32ef` | CI (PR #27 dispatch, `release/1.5.1`) | https://github.com/mkduncan/Media-Player/actions/runs/50222700454 | 3/3 | `580/580` passed (`0` skipped); `79.11%` lines (`14,537/18,375`) / `66.94%` branches (`6,254/9,342`); `21/21` floors; `windows-2025` 4-session UIA `PASS` (`S1/S2/S3` `22` checked, `S4` `23` checked, `0` unnamed, `18/18` focus in all 4 sessions, `PIC_SOUND_FOCUS=19/19`, `CHAPTERS_COUNT=3` list/next/prev OK); `0` advisories |
| 2026-12-18 | `bed32ef` | CI (PR #27 `pull_request`) | https://github.com/mkduncan/Media-Player/actions/runs/50222703136 | 2/2 | `580/580` passed (`0` skipped); `79.10%` lines (`14,535/18,375`) / `66.94%` branches (`6,254/9,342`); `21/21` floors; `0` advisories (`Publish` skipped on `pull_request`) |
| 2026-12-18 | `bed32ef` | CodeQL (PR #27) | https://github.com/mkduncan/Media-Player/actions/runs/50222703135 | 1/1 | `0` open alerts |
| 2026-12-18 | `98b4c8d` | CI (`v1.5.1` `main`, PR #27 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50225061218 | 3/3 | `580/580` passed (`0` skipped); `79.12%` lines (`14,539/18,375`) / `66.96%` branches (`6,256/9,342`); `21/21` floors; `windows-2025` 4-session UIA `PASS` (`S1/S2/S3` `22` checked, `S4` `23` checked, `0` unnamed, `18/18` focus in all 4 sessions, `PIC_SOUND_FOCUS=19/19`, `CHAPTERS_COUNT=3` list/next/prev OK); `0` advisories |
| 2026-12-18 | `98b4c8d` | CodeQL (`v1.5.1` `main`, PR #27 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50225061182 | 1/1 | `0` open alerts |
| 2026-12-18 | `98b4c8d` | Mutation (`v1.5.1` `main`, `workflow_dispatch`) | https://github.com/mkduncan/Media-Player/actions/runs/50225074109 | 6/6 | **83.32%** (`1,793/2,152` detected across 12 files): Filter/CSV `93.60%` (`161/172`), Default Cols `97.70%` (`85/87`), Extended Cols `100.00%` (`148/148`), Playlist I/O `82.35%` (`210/255`), Settings/Models `92.33%` (`373/404`), Database `75.14%` (`816/1,086`, killed `771`, timeout `45`, `>= 75%`) |
| 2026-12-18 | `98b4c8d` | Release (`v1.5.1`) | https://github.com/mkduncan/Media-Player/actions/runs/50231871636 | 1/1 | `580/580` passed (`0` skipped); `79.12%` lines (`14,539/18,375`) / `66.96%` branches (`6,256/9,342`); `21/21` floors; `windows-2025` 4-session UIA `PASS`; ZIP (`204,489,285` bytes) `sha256:25ac2de21ded0a2eed937e2e8f0b4d7e2ea3c5e14f256398a996f3bf11003b21` == `SHA256SUMS.txt` + SLSA attestation; published `2026-12-18T05:30:40Z` |
| 2026-12-18 | `de362cb` | CI (PR #28 dispatch, `release/1.6.0`) | https://github.com/mkduncan/Media-Player/actions/runs/50232901645 | 3/3 | `580/580` passed (`0` skipped); `79.25%` lines (`14,658/18,495`) / `67.02%` branches (`6,294/9,390`); `21/21` floors; `windows-2025` 4-session UIA `PASS` (`SETTINGS_VER=7`, `PIC_SOUND_FOCUS=21/21`, `18/18` focus in all 4 sessions); `0` advisories |
| 2026-12-18 | `de362cb` | CI (PR #28 `pull_request`) | https://github.com/mkduncan/Media-Player/actions/runs/50232904857 | 2/2 | `580/580` passed (`0` skipped); `79.25%` lines (`14,658/18,495`) / `67.02%` branches (`6,294/9,390`); `21/21` floors; `0` advisories (`Publish` skipped on `pull_request`) |
| 2026-12-18 | `de362cb` | CodeQL (PR #28) | https://github.com/mkduncan/Media-Player/actions/runs/50232904737 | 1/1 | `0` open alerts |
| 2026-12-18 | `07d39ac` | CI (`v1.6.0` `main`, PR #28 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50235267132 | 3/3 | `580/580` passed (`0` skipped); `79.23%` lines (`14,654/18,495`) / `67.00%` branches (`6,292/9,390`); `21/21` floors; `windows-2025` 4-session UIA `PASS` (`SETTINGS_VER=7`, `PIC_SOUND_FOCUS=21/21`, `18/18` focus in all 4 sessions); `0` advisories |
| 2026-12-18 | `07d39ac` | CodeQL (`v1.6.0` `main`, PR #28 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50235267120 | 1/1 | `0` open alerts |
| 2026-12-18 | `07d39ac` | Mutation (`v1.6.0` `main`, `workflow_dispatch`) | https://github.com/mkduncan/Media-Player/actions/runs/50235269827 | 6/6 | **83.32%** (`1,793/2,152` detected across 12 files): Filter/CSV `93.60%` (`161/172`), Default Cols `96.55%` (`84/87`), Extended Cols `99.32%` (`147/148`), Playlist I/O `82.35%` (`210/255`), Settings/Models `92.33%` (`373/404`), Database `75.32%` (`818/1,086`, killed `766`, timeout `52`, `>= 75%`) |
| 2026-12-18 | `07d39ac` | Release (`v1.6.0`) | https://github.com/mkduncan/Media-Player/actions/runs/50241383730 | 1/1 | `580/580` passed (`0` skipped); `79.25%` lines (`14,658/18,495`) / `67.02%` branches (`6,294/9,390`); `21/21` floors; `windows-2025` 4-session UIA `PASS` (`SETTINGS_VER=7`, `PIC_SOUND_FOCUS=21/21`); ZIP (`204,491,032` bytes) `sha256:2f9186ea26fc10904f7303001bff60c8a1a0b2febeb1aea9d5db5ddcbd86cb9b` == `SHA256SUMS.txt` + SLSA attestation; published `2026-12-18T06:49:33Z` |
| 2026-12-18 | `ec20385` | CI (PR #29, `perf/faceeval-clip-timing-v2`) | https://github.com/mkduncan/Media-Player/actions/runs/50243255901 | 2/2 | `580/580` passed (`0` skipped); `79.14%` lines (`14,654/18,516`) / `66.97%` branches (`6,292/9,394`); `21/21` floors; `FaceEval` grouping clip mean `9.56s`, median `9.15s`, total w/ edge `43.32s` (`2.47 FPS`, `Xeon 6973P-C`, `Windows NT 10.0.26100.0`); `0` advisories (`Publish` skipped on `pull_request`) |
| 2026-12-18 | `ec20385` | CodeQL (PR #29) | https://github.com/mkduncan/Media-Player/actions/runs/50243256071 | 1/1 | `0` open alerts |
| 2026-12-18 | `308f8bb` | CI (`main`, PR #29 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50245238630 | 3/3 | `580/580` passed (`0` skipped); `79.16%` lines (`14,658/18,516`) / `66.98%` branches (`6,293/9,394`); `21/21` floors; `FaceEval` grouping clip mean `11.48s`, median `10.81s`, total w/ edge `51.70s` (`2.07 FPS`, `Xeon Platinum 8370C`, `Windows NT 10.0.26100.0`); `windows-2025` 4-session UIA `PASS`; `0` advisories |
| 2026-12-18 | `308f8bb` | CodeQL (`main`, PR #29 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50245238466 | 1/1 | `0` open alerts |
| 2026-12-18 | `0f5a10b` | CI (PR #30 dispatch, `release/1.7.0`) | https://github.com/mkduncan/Media-Player/actions/runs/50247806706 | 3/3 | `585/585` passed (`0` skipped); `79.31%` lines (`15,120/19,064`) / `66.87%` branches (`6,454/9,651`); `21/21` floors; `windows-2025` 4-session UIA `PASS` (`SETTINGS_VER=8`, `PIC_SOUND_FOCUS=21/21`, `18/18` focus in all 4 sessions, `CHAPTERS_COUNT=3`, all 6 new `Playback` menu items verified); `0` advisories |
| 2026-12-18 | `0f5a10b` | CI (PR #30 `pull_request`) | https://github.com/mkduncan/Media-Player/actions/runs/50247809952 | 2/2 | `585/585` passed (`0` skipped); `79.33%` lines (`15,124/19,064`) / `66.89%` branches (`6,456/9,651`); `21/21` floors; `0` advisories (`Publish` skipped on `pull_request`) |
| 2026-12-18 | `0f5a10b` | CodeQL (PR #30) | https://github.com/mkduncan/Media-Player/actions/runs/50247809954 | 1/1 | `0` open alerts |
| 2026-12-18 | `e87b85a` | CI (`v1.7.0` `main`, PR #30 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50250120883 | 3/3 | `585/585` passed (`0` skipped); `79.33%` lines (`15,124/19,064`) / `66.89%` branches (`6,456/9,651`); `21/21` floors; `windows-2025` 4-session UIA `PASS` (`SETTINGS_VER=8`, `PIC_SOUND_FOCUS=21/21`, `18/18` focus in all 4 sessions, `CHAPTERS_COUNT=3`); `0` advisories |
| 2026-12-18 | `e87b85a` | CodeQL (`v1.7.0` `main`, PR #30 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50250120963 | 1/1 | `0` open alerts |
| 2026-12-18 | `e87b85a` | Mutation (`v1.7.0` `main`, `workflow_dispatch`) | https://github.com/mkduncan/Media-Player/actions/runs/50250125019 | 6/6 | **83.23%** (`1,797/2,159` detected across 12 files): Filter/CSV `93.60%` (`161/172`), Default Cols `96.55%` (`84/87`), Extended Cols `99.32%` (`147/148`), Playlist I/O `82.35%` (`210/255`), Settings/Models `91.73%` (`377/411`), Database `75.32%` (`818/1,086`, killed `763`, timeout `55`, `>= 75%`) |
| 2026-12-18 | `e87b85a` | Release (`v1.7.0`) | https://github.com/mkduncan/Media-Player/actions/runs/50254125146 | 1/1 | `585/585` passed (`0` skipped); `79.33%` lines (`15,124/19,064`) / `66.89%` branches (`6,456/9,651`); `21/21` floors; `windows-2025` 4-session UIA `PASS` (`SETTINGS_VER=8`, `PIC_SOUND_FOCUS=21/21`, `CHAPTERS_COUNT=3`); ZIP (`204,502,802` bytes) `sha256:2b0736ecc8bcc30bb5deb79d89cbe7844c4c883b2d215b6c59e6952c2e8f7ad5` == `SHA256SUMS.txt` + SLSA attestation; published `2026-12-18T08:21:06Z` |
| 2026-12-18 | `8920b0f` | CI (PR #31, `docs/record-v1.7.0`) | https://github.com/mkduncan/Media-Player/actions/runs/50256103414 | 2/2 | Docs-only `v1.7.0` ledger update (`Build and test` + `Face accuracy floor check` `PASS`; `Publish` skipped on `pull_request`) |
| 2026-12-18 | `8920b0f` | CodeQL (PR #31) | https://github.com/mkduncan/Media-Player/actions/runs/50256103336 | 1/1 | `0` open alerts |
| 2026-12-18 | `2a3ced8` | CI (`main`, PR #31 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50257750684 | 3/3 | `585/585` passed (`0` skipped); `79.31%` lines (`15,120/19,064`) / `66.87%` branches (`6,454/9,651`); `21/21` floors; `windows-2025` 4-session UIA `PASS` (`UIA_CHECKED=22` S1–S4, `0` unnamed, `18/18` focus, `PIC_SOUND_FOCUS=21/21`, `CHAPTERS_COUNT=3`); `0` advisories |
| 2026-12-18 | `2a3ced8` | CodeQL (`main`, PR #31 merge) | https://github.com/mkduncan/Media-Player/actions/runs/50257750751 | 1/1 | `0` open alerts |
| 2026-12-18 | `a510d2f` | CI (PR #32 dispatch, initial head) | https://github.com/mkduncan/Media-Player/actions/runs/50265016279 | 0/1 | `587/588` passed (`0` skipped); all strengthened LibVLC tests passed; failed only in `ReleaseNotesScriptTests.cs:216` expecting old `"27 named main-window controls"` after `Get-ReleaseNotes.ps1` wording update |
| 2026-12-18 | `a510d2f` | CI (PR #32 `pull_request`, initial head) | https://github.com/mkduncan/Media-Player/actions/runs/50265019003 | 0/1 | Same single `ReleaseNotesScriptTests.cs:216` failure (`587/588`); superseded by updated PR #32 head |
| 2026-12-18 | `a510d2f` | CodeQL (PR #32, initial head) | https://github.com/mkduncan/Media-Player/actions/runs/50265019048 | 1/1 | `0` open alerts (superseded by `9f6a999`) |
| 2026-12-18 | `a14e6aa` | CI (PR #33 revert-proof dispatch, closed unmerged) | https://github.com/mkduncan/Media-Player/actions/runs/50265091979 | 0/1 | Revert-proof (`NextFrame`, `ZoomToFill`, `SetAdjustInt(Enable, 0)`, `SetEqualizer`): `582/588`; failed all 4 strengthened tests — frame step `expected FFmpeg frame 7, got idx=6 (bestMAD=0.00, secondMAD=54.00)`, zoom-to-fill `expected 784x626 (1.2524), got '<null>'`, equalizer `LibVLC SetEqualizer returned false`, reset `post-Reset snapshot luma 52.1` vs dark `53.4 + 40` (plus `ReleaseNotesScriptTests` and `RobustnessAndAccessibilityTests`) |
| 2026-12-18 | `013bae8` | CI (PR #34 revert-proof dispatch, closed unmerged) | https://github.com/mkduncan/Media-Player/actions/runs/50265102261 | 0/2 | Revert-proof (`CropPreset.TabStop = false`, `publish` unblocked on throwaway branch): `windows-2025` UIA failed at `Focus did not land on Picture & Sound control 'Crop preset' via Tab (FocusedElement=Zoom to fill [ControlType.CheckBox])`; `build-test` also failed `PlaybackFeatures150Tests` `TabStop` check |
| 2026-12-18 | `029ee96` | CI (PR #35 revert-proof dispatch, closed unmerged) | https://github.com/mkduncan/Media-Player/actions/runs/50265111095 | 0/2 | Revert-proof (`Keys.G` disabled, `publish` unblocked on throwaway branch): `windows-2025` UIA passed S1–S3, S4 Chapters, and S4 `Subtitles` submenu (`S4` logged `UIA_CHECKED=18`, `UIA_EXCLUDED=5` with both `Seek` `Large decrease` and `Large increase`), then failed at `Timed out waiting for status bar to contain 'Sub -50 ms' (G key). Last status texts: [Chapter 2 / 3]` |
| 2026-12-18 | `9f6a999` | CI (PR #32 dispatch, `test/strengthen-160-170`) | https://github.com/mkduncan/Media-Player/actions/runs/50266011237 | 3/3 | `588/588` passed (`0` skipped); `79.34%` lines (`15,123/19,061`) / `66.92%` branches (`6,460/9,653`); `21/21` floors; `windows-2025` 4-session UIA `PASS` (`UIA_CHECKED=18` S1–S4, `18/18` focus, `PIC_SOUND_TAB_160=True`, `PLAYBACK_SUBMENUS_OK=True`, `CHAP_FOCUS_ASSERTED=True`, `TOOLS_170_KB_OK=True`); `0` advisories |
| 2026-12-18 | `9f6a999` | CI (PR #32 `pull_request`) | https://github.com/mkduncan/Media-Player/actions/runs/50266021448 | 2/2 | `588/588` passed (`0` skipped); `79.34%` lines (`15,123/19,061`) / `66.92%` branches (`6,460/9,653`); `21/21` floors; `0` advisories (`Publish` skipped on `pull_request`) |
| 2026-12-18 | `9f6a999` | CodeQL (PR #32) | https://github.com/mkduncan/Media-Player/actions/runs/50266021362 | 1/1 | `0` open alerts |

### Post-Release & Record Corrections (`2026-12-18 UTC`)

- **`v1.4.0` GitHub Release notes:** Appended a dated correction (`2026-12-18 UTC`, preserving all original text verbatim) disclosing that `MainForm_WithForcedHighContrastEnv_RendersGridSeekBarAndDialogInSystemColors` compared `BackColor`/`ForeColor` properties without inspecting pixels, the forced high-contrast UIA session verified focus on 5 of 12 targeted controls (and Session 2 ran no per-control focus checks), `tools/Get-ReleaseNotes.ps1` hard-coded session and control counts, and `v1.4.0` was published on `2026-12-12 UTC`.
- **`v1.5.1`, `v1.6.0`, and `v1.7.0` GitHub Release notes:** Appended dated corrections (`2026-12-18 UTC`, preserving all original text verbatim, verified via prefix comparison) disclosing: (`v1.5.1`) exact tagged-commit mutation run `50225074109` (`83.32%` `1,793/2,152` detected, `79.79%` killed; `PlaylistDatabase.cs` `75.14%` `816/1,086` detected, `70.99%` killed, `45` timeouts) instead of branch run `50212543268`, the fixed `18`-control UIA list out of `22`–`23` counted elements and missing focus assertion before `Right`/`Enter` in Chapters, that the equalizer check inspects the backend's own active `Equalizer` handle (LibVLC has no getter), and that pre-disable `1.0f` adjust-float writes had no visible effect; (`v1.6.0`) that zoom-to-fill only checked `CropGeometry` contained `:`, `Crop preset`/`Zoom to fill` used `SetFocus()` rather than `Tab`, and killed-only mutation counts (`79.55%` overall, `70.53%` `PlaylistDatabase.cs`); (`v1.7.0`) that frame step's `+200 ms` was the app's tracked paused offset and only PNG byte diff was checked, UIA checked only the `6` top-level `Playback` items (not nested submenus or shortcuts), and killed-only mutation counts (`79.67%` overall, `70.26%` `PlaylistDatabase.cs`).
- **`docs/mutation-equivalents.md`:** Re-reviewed all 72 entries under a strict "no input can distinguish mutant from original" rule; removed `65` entries (including `PRAGMA secure_delete`, `VACUUM`, `busy_timeout`, `uri.Host`, `ConfigureAwait(false)`, and `Logger.Log`) and retained `7`.
- **Repository settings (`2026-12-18`):** Enabled `delete_branch_on_merge: true` via `PATCH /repos/mkduncan/Media-Player` (within allowed repository settings).

### Branch Disposition

| Branch | Head Commit | Pull Request | Disposition |
| --- | --- | :---: | --- |
| `dependabot/nuget/Microsoft.Data.Sqlite-11.0.1` | `180091e` | #22 | Merged to `main` (`bed44a9`); remote branch deleted |
| `dependabot/nuget/Microsoft.NET.Test.Sdk-18.13.0` | `0e00b3d` | #23 | Rebased on `main` (from `7481e7a`), merged to `main` (`a6017bf`); remote branch deleted |
| `dependabot/github_actions/github/codeql-action/init-4.39.6` | `dc98e25` | #20 | Closed unmerged (failed CodeQL `49108982615` due to split `4.39.5`/`4.39.6` version mismatch); replaced by PR #24; remote branch deleted |
| `dependabot/github_actions/github/codeql-action/analyze-4.39.6` | `9c2f541` | #21 | Closed unmerged (failed CodeQL `49108990180` due to split `4.39.5`/`4.39.6` version mismatch); replaced by PR #24; remote branch deleted |
| `ci/codeql-4.39.6-grouped` | `0f5e0c4` | #24 | Combined bump of both `github/codeql-action/*` steps to `4.39.6` + Dependabot group; merged to `main` (`72e9902`); remote branch deleted |
| `dependabot/github_actions/codeql-action-e3816ebe21` | `c142e07` | #26 | Grouped Dependabot bump of both `github/codeql-action/*` steps (`4.39.6 -> 4.39.7`); merged to `main` (`90ffb18`); remote branch deleted |
| `docs/correct-records-1.5.1` | `76c3b8d` | #25 | Docs-only record corrections (Item 1); merged to `main` (`afe0828`); remote branch deleted |
| `test/mutation-honest-1.5.1` | `93866b0` | #27 | Behavioral tests for removed non-equivalent mutants and `PlaylistDatabase` (mutation run `50212543268`); merged into `release/1.5.1` (`eec4615`) preserving commit ancestry; `git cherry origin/main` empty; remote branch deleted |
| `release/1.5.1` | `bed32ef` | #27 | `v1.5.1` maintenance release (Items 2–3 + release prep); merged to `main` (`98b4c8d`); remote branch deleted |
| `release/1.6.0` | `de362cb` | #28 | `v1.6.0` release (Item 5 crop presets & zoom-to-fill + release prep); merged to `main` (`07d39ac`); remote branch deleted |
| `perf/faceeval-clip-timing-v2` | `ec20385` | #29 | Item 6 `FaceEval` per-clip wall time logging + `v1.6.0` ledger records; merged to `main` (`308f8bb`); remote branch deleted |
| `release/1.7.0` | `0f5a10b` | #30 | `v1.7.0` release (Item 7 playback tools + hosted-runner timing records + release prep); merged to `main` (`e87b85a`); remote branch deleted |
| `docs/record-v1.7.0` | `8920b0f` | #31 | Recorded `v1.7.0` CI, mutation, and release runs and promoted `App1-A13` to `verified`; merged to `main` (`2a3ced8`); remote branch deleted |
| `test/revert-proof-160-170` | `a14e6aa` | #33 | Throwaway revert-proof (Item 1 xUnit reverts; CI `50265091979`); closed unmerged to keep `refs/pull/33/head`; remote branch deleted |
| `test/revert-proof-uia-tab` | `013bae8` | #34 | Throwaway revert-proof (Item 1 `CropPreset.TabStop = false`; CI `50265102261`); closed unmerged to keep `refs/pull/34/head`; remote branch deleted |
| `test/revert-proof-uia-keys` | `029ee96` | #35 | Throwaway revert-proof (Item 1 `Keys.G` disabled; CI `50265111095`); closed unmerged to keep `refs/pull/35/head`; remote branch deleted |
| `test/strengthen-160-170` | `9f6a999` | #32 | Strengthened 1.6.0/1.7.0 tests & UIA, removed pre-disable `1.0f` adjust writes, exposed live `ToolStripStatusLabel` text; merged to `main` (`1d061bb`); remote branch deleted |

### Hosted-Runner `FaceEval` Per-Clip Timing (2026-12-18)

Hosted-runner, **CPU-only** (`CPUExecutionProvider`) measurement from **one run** on `main` commit `308f8bb` ([CI 50245238630](https://github.com/mkduncan/Media-Player/actions/runs/50245238630), job `154968823234`, `windows-latest` / `Microsoft Windows NT 10.0.26100.0`, `Intel(R) Xeon(R) Platinum 8370C CPU @ 2.80GHz`, `--speed-reps 1`, `PlaylistFaceScanner` product path). **Scope:** this single-run measurement provides a second timing data point alongside the `i5-1135G7` laptop figures in `README.md`; it does **not** replace the laptop figures and is **not** a benchmark claim (hosted-runner hardware varies between runs — for example, PR #29 head run `50243255901` landed on an `Intel(R) Xeon(R) 6973P-C` and recorded `9.56s` mean / `43.32s` total).

| Clip | Kind | Duration | Sampled Frames | Wall Time |
| --- | --- | ---: | ---: | ---: |
| `two_person_dialogue` | Grouping | `36.0s` | `23` | `9.45s` (`9,452 ms`) |
| `panel_four_people` | Grouping | `32.0s` | `23` | `16.06s` (`16,062 ms`) |
| `single_subject_reappearance` | Grouping | `32.0s` | `23` | `8.22s` (`8,223 ms`) |
| `challenging_five_subjects` | Grouping | `34.0s` | `23` | `12.17s` (`12,167 ms`) |
| `rotated_90` | Edge case | `2.0s` | `3` | `1.22s` (`1,218 ms`) |
| `anamorphic_sar` | Edge case | `2.0s` | `3` | `1.12s` (`1,120 ms`) |
| `letterboxed` | Edge case | `2.0s` | `3` | `1.15s` (`1,151 ms`) |
| `hdr10_pq` | Edge case | `2.0s` | `3` | `1.20s` (`1,198 ms`) |
| `fullrange_yuv` | Edge case | `2.0s` | `3` | `1.09s` (`1,088 ms`) |

- **Summary (grouping clips `n = 4`):** mean **`11.48s`** (`11,476 ms`), median **`10.81s`** (`10,810 ms`), total including edge-case clips **`51.70s`** (**`2.07 FPS`**).

### Upstream LibVLC 3.0.24 Verification Notes

- **`libvlc_media_player_next_frame()` (commit `6de05adcbaf2e8b85fe86aad4169393098628119`):** In LibVLC 3.0.24, `next_frame` (`lib/media_player.c`) advances the displayed video frame pixels while keeping `libvlc_media_player_get_time()` frozen on the paused input clock. `MainForm` (`MainForm.PlaybackTools.cs` / `GetPlaybackTimeMs()`) tracks `_pausedFrameStepOffsetMs` (`Math.Round(1000.0 / fps)` when raw `Time` stays unchanged while paused, cleared on `Playing`, seek, raw time change, or file change) so the elapsed-time readout, seek bar, and saved still-frame timestamps advance visually. Starting in PR #32, `PlaybackTools170Tests.LibVlcPlayback_FrameStep_MatchesConsecutiveFfmpegExtractedFrames` compares LibVLC snapshots after one and two steps against FFmpeg-extracted frames (`idx0 + 1` and `idx0 + 2`) of a parity-coded 5 fps clip (in `v1.7.0`, it checked only that PNG bytes differed alongside the app's own tracked offset).

- **`libvlc_video_get_adjust_int(Enable)` ([`vlc/lib/video.c:1070`](https://code.videolan.org/videolan/vlc/-/blob/6de05adcbaf2e8b85fe86aad4169393098628119/lib/video.c#L1070), commit `6de05adcbaf2e8b85fe86aad4169393098628119`):** `get_int` queries `"sub-source"` via `find_sub_source_by_name` instead of `"video-filter"`, so reading `VideoAdjustOption.Enable` back returns `0` even when the `"adjust"` filter is enabled. `ChapterAndResumeIntegrationTests` therefore verifies all four `AdjustFloat` values (`Brightness`, `Contrast`, `Saturation`, `Gamma`, `lib/video.c:1085`, which read `var_GetFloat` directly) when enabled, and (starting in PR #32, after removing the no-op pre-disable `1.0f` writes) verifies `Reset` disables the filter by measuring live LibVLC snapshot pixel luminance recovery from `Brightness = 0.20` (re-enabling one channel also confirms unchanged channels write `1.00`). For the equalizer, LibVLC 3.0.x exposes **no** getter for the equalizer attached to a media player; `LibVlcPlayback_Equalizer_ChecksSetEqualizerReturnAndManagedHandleValues` checks `SetEqualizer`/`UnsetEqualizer` return status and inspects the backend's own active `Equalizer` handle via `TryInspectActiveEqualizerHandle` (not a player-side readback).

### Windows 11 on ARM (`windows-11-arm`) Evaluation (2026-12-12)

- **Scope tested:** Published self-contained `win-x64` binary (`PE_MACHINE=0x8664`) on standard GitHub-hosted runner `windows-11-arm` (`Microsoft Windows 11 Enterprise` `10.0.26200`, `ARM 64-bit Processor`) across two CI runs ([48921930383](https://github.com/mkduncan/Media-Player/actions/runs/48921930383), job [150467661495](https://github.com/mkduncan/Media-Player/actions/runs/48921930383/job/150467661495); [48924055028](https://github.com/mkduncan/Media-Player/actions/runs/48924055028), job [150473716807](https://github.com/mkduncan/Media-Player/actions/runs/48924055028/job/150473716807)).
- **Result:** Clean-profile smoke launch under x64 emulation **passed on both attempts** (`SMOKE_PASS=True EXIT=0 PE_MACHINE=0x8664 OS_ARCH=ARM 64-bit Processor SETTINGS_VER=6`). Session 1 of `tools/Test-CleanProfileUia.ps1` **failed on both attempts** — Attempt 1 via `SendKeys` (`Ctrl+E did not open 'Picture & Sound' dialog within 10s`), and Attempt 2 even after switching to Win32 `SendInput` (`Failed to focus 'Play' button inside MainForm before sending Ctrl+E (fg=66052, expected=524970)`) because the hosted `windows-11-arm` desktop retained foreground lock on another window (`HWND=66052`), preventing keyboard/UIA focus attachment to `MainForm` (while the same Win32 `SendInput` script passed 3/3 sessions on `windows-2025` job [150472727122](https://github.com/mkduncan/Media-Player/actions/runs/48924055028/job/150472727122)).
- **Decision:** Per Work Item 7's two-attempt cap (and no `continue-on-error` rule), removed the `smoke-uia-windows-11-arm` job and made no Windows 11 ARM UI Automation claim in `README.md`.

### DirectML Face Inference Evaluation — No-Go (2026-12-12)

- **Evidence checked:** ONNX Runtime's [DirectML Execution Provider documentation](https://github.com/microsoft/onnxruntime/blob/d6123fb9a4805b31ab060edc764b7a070abcc56c/docs/execution-providers/DirectML-ExecutionProvider.md) (`gh-pages` commit `d6123fb9a4805b31ab060edc764b7a070abcc56c`) and [`onnxruntime/core/providers/dml/dml_provider_factory.cc`](https://github.com/microsoft/onnxruntime/blob/c884195afb02fcb1231ea2d70301cb743871c4cc/onnxruntime/core/providers/dml/dml_provider_factory.cc#L149-L185) (commit `c884195afb02fcb1231ea2d70301cb743871c4cc`, blob SHA `c0ddc44d0ca57f5f127b3d1a238d40cf28badefd`, lines 149–185 and lines 469, 517–522).
- **Finding:** DirectML EP requires a DirectX 12 hardware GPU (and is in sustained engineering in favor of WinML). `dml_provider_factory.cc` explicitly rejects software adapters (`DXGI_ADAPTER_FLAG_SOFTWARE`), the Microsoft Basic Render Driver / WARP adapter (`VendorId == 0x1414 && DeviceId == 0x8c`), and non-hardware DXCore adapters (`!IsHardwareAdapter`). Because free standard GitHub-hosted Windows runners expose only software rendering / WARP with no physical GPU, `DirectML` cannot execute ONNX models or verify all 21 `FaceEval` floors in CI.
- **Decision:** **No-go.** Do not bundle or ship DirectML; retain `CPUExecutionProvider` and keep the CPU-only limit in `README.md` with zero GPU benchmark figures.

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

### Run 4 — Step 4 Credible Benchmark, Source Manifest & Restored Floors (`78f8310`, `dfe6158`, `d128b24`)

- **Date:** 2026-12-07 (`23:18–23:45` local / `2026-12-08 04:18–04:45 UTC`)
- **Commits:** `78f8310`, `dfe6158`, `d128b24` (clean working trees)
- **Results:**
  1. **Pinned Parquet verification:** `fetch_eval_data.py` downloaded `1.25` & `0.25` Parquets at revision `54d573cdb8b5af490ba8da9da2799628f6e5c496` (`0` label/path mismatches across all `10,954` rows) and enforced committed `tools/FaceEval/fairface-source-checksums.json` (`2,342` source files, `sha256 = 55cbd3122bf3bd4201491f6014c2088e3105f5810aacf4a9ab862d54ee152adc`).
  2. **Harness & floor tests (`78f8310`):** `FaceEvalHarnessTests` (`D-13`, `N-8`, `D-15`, source manifest, stdlib Python) — **PASS**.
  3. **50k-impostor-pair FMR fits (`D-12`):**
     - SFace (`dfe6158`, `docs/eval/v1.3.1-grouping-fit-sface.json`, `IsDirtyTree: false`): `475` genuine / `49,928` impostor pairs (`0.0020%` FMR res), `BestF1 = 99.6%@0.48`, `FMR@1% = 0.301`, `FMR@0.5% = 0.330`, `FMR@0.1% = 0.391`.
     - ArcFace (`d128b24`, `docs/eval/v1.3.1-grouping-fit-arcface.json`, `IsDirtyTree: false`): `475` genuine / `49,928` impostor pairs (`0.0020%` FMR res), `BestF1 = 100.0%@0.32`, `FMR@1% = 0.152`, `FMR@0.5% = 0.171`, `FMR@0.1% = 0.208`.
  4. **Clean-tree baselines & real floor failure proof:**
     - `v1.3.0` config on pinned `test_125` (`dfe6158`, `docs/eval/baseline-v130-on-pinned.json`, `IsDirtyTree: false`): **FAIL (`RC = 1`)** against restored `tools/FaceEval/accuracy-floor.json` (`gender_accuracy = 83.83% < 90%`, `gender_coverage = 84.69% < 85%`, `age_adjacent_accuracy = 86.84% < 91%`).
     - `v1.2.0` (`ead1457`) config on pinned `test_125` (`d128b24`, `docs/eval/baseline-ead1457.json`, `IsDirtyTree: false`): Race `70.8%` / `80.9%` sel, Gender `94.6%` / `96.9%` sel, Age `59.8%` (±1 `97.0%`, MAE `4.74 yr`), Grouping (`32 s+` `PlaylistFaceScanner` after `-copyts` PTS fix) `100.0% / 100.0%` (`12/12`, `0` unmatched).

### Run 5 — Step 5 One-Change-at-a-Time Ablations & Official Clean-Tree `v1.3.1` FaceEval (`7b65c88`, `dd9d0b4`, `d15a9a1`, `9564509`, `7affb4d`)

- **Date:** 2026-12-08 (`00:40–02:05` local / `05:40–07:05 UTC`)
- **All records have `IsDirtyTree: false`, `OnnxRuntimeVersion: 1.32.0.0`, `SqliteVersion: 11.0.0.0`, and are committed under `docs/eval/`:**
  1. **Change 1 (`7b65c88`, `docs/eval/ablation-1-quality-gate.json`):** Removed discontinuous `yawRatio > 1.45` cliff in `FaceQualityScorer.ScorePose` (+ 24/24 unit tests with real multi-pass blur) -> **PASS (`RC = 0`, all 21 restored floors)**: Race `71.2%`, Gender `92.7%` (`93.6%` cov, `96.5%` sel), Age `58.4%` (±1 `95.9%`).
  2. **Change 2 (`7b65c88` → `dd9d0b4`, `docs/eval/ablation-2-arcface-template.json` + `v1.3.1-align-sweep.json`):** Held-out head-to-head of `ArcFaceScaled(1.15)` vs `FairFaceFitted025(1.00)` -> all differences inside overlapping 95% CIs (`ArcFaceScaled(1.15)` Gender ECE `0.005` vs `0.017`) -> reverted default to `ArcFaceScaled(1.15)` per Rule 12 (`31/31` unit tests pass).
  3. **Change 3 (`d15a9a1`, `docs/eval/ablation-3-calibration.json` + `v1.3.1-calibration-fit.json`):** Refitted `FaceAttributeAggregator` constants on `calibration_125` (`n = 685`: `1.26, 1.16, 2.46, 0.74, 0.78, 1.04`) -> **PASS (`RC = 0`)**: Race sel `81.1%` (+1.2), Gender sel `97.0%` (ECE `0.006`), Age ECE `0.028`.
  4. **Change 4 (`9564509`, `docs/eval/ablation-4-tile-revert.json`):** Reverted scoring-set-tuned `<= 112 px` tile cap & center-in-box rule (`15/15` unit tests pass) -> Det F1 `85.7%` (`132 TP / 26 FP / 18 FN`, `-0.3 pts` inside ±4.5 pt CI).
  5. **Official Clean-Tree `v1.3.1` Suite (`7affb4d`, total wall `687.6 s`, logs `artifacts/verification-logs/v131-official-{scan,live,arcface}.log`):**
     - **Scan mode (`docs/eval/v1.3.1.json`, 5 warm reps, `--floor-check tools/FaceEval/accuracy-floor.json`):** **PASS (`RC = 0`, all 21 restored floors)** — Det `85.7%` F1 (`83.5%` P, `88.0%` R, `0` dup, `0` neg FP, `3.22 FPS [2.57–3.48]`, decode `20.52 ms`, PeakWS `509.5 MB`); Full-Frame `test_125` (`699/700`, `684` eligible): Race `69.5%` E2E / `81.1%` sel @ `74.8%` cov (ECE `0.033`), Gender `92.4%` E2E / `97.0%` sel @ `91.1%` cov (ECE `0.006`), Age `58.9%` E2E / `62.8%` sel @ `85.0%` cov (±1 `94.8%` E2E / `96.9%` elig, MAE `4.72 yr`, ECE `0.028`); Grouping (`PlaylistFaceScanner` `32 s+` clips): `100.0% / 100.0%` (`12/12`, `150` obs, `0` dropped/spurious/unmatched, `5/5` edge cases, `1.28 FPS`).
     - **Live mode (`docs/eval/v1.3.1-live-config.json`, 3 warm reps):** **PASS (`RC = 0`)** — Det `77.2%` F1 (`86.1%` P, `70.0%` R, `0` neg FP, `12.16 FPS [10.87–12.32]`, decode `18.47 ms`, PeakWS `469.4 MB`).
     - **ArcFace grouping (`docs/eval/v1.3.1-arcface-grouping.json`):** **PASS (`RC = 0`)** — `100.0% / 100.0%` (`12/12`, `0` dropped/spurious/unmatched, `5/5` edge cases, `1.11 FPS`).
  6. **Deliberately raised floor failure proof (`7affb4d`, `artifacts/verification-logs/floor-fail-proof-7affb4d.log`):** Set `gender_accuracy = 0.99` in temporary floor JSON -> **FAILED AS EXPECTED (`RC = 1`, `97.3 s`)** reporting `gender_accuracy: actual 0.8500 < floor 0.9900`.

### Run 6 — Step 6 Streaming, Live Capture, Strict Models & Player Hardening (`b430fc5`, `6194d5c`, `742d4d1`)

- **Date:** 2026-12-08 (`01:10–01:48` local / `06:10–06:48 UTC`)
- **Commits:** `b430fc5` (Step 6A: `D-11`, `D-16`, `App2-B17`, `App2-E6`, CI full `n = 700` floor check), `6194d5c` & `742d4d1` (Step 6B: `D-6b`, `D-17`, `D-18`, `D-19`, `App1-A2`, `App1-A5`, `App1-B12`, `App1-E5`, `App1-E7`, `App1-E10`)
- **Rule 17 Revert Proofs (9/9 genuine domain failures when each fix was reverted in scratch worktree):**
  - `artifacts/verification-logs/step6-rule17-revert.trx` (7/7 failed on revert): `D-11` (30 min & 3 h streaming live-bitmap bound), `App2-B17` (strict uncached detector verification), `D-19` (16 MB JSON throw), `D-16` (5-frame black-surface warning), `D-6b` (thumbnail concurrency dedup), `D-17` (startup quarantine notice preservation).
  - `artifacts/verification-logs/step6-rule17-d18-b12.trx` (2/2 failed on revert): `D-18`/`App1-A5` (folder scan queueing behind active `MediaScan` with real `MediaScanner` attached), `App1-B12` (4 MB total IPC payload cap & 10 s timeout).
- **Clean-tree verification:**
  - Step 6A (`b430fc5`): Release build `0 warnings`, targeted suite **50/50 passed, 0 skipped**.
  - Step 6B (`6194d5c` / `742d4d1`): Release build `0 warnings`, targeted suite **69/69 passed, 0 skipped**.

### Run 7 — Full Clean-Tree Release Test Suite, Code Coverage, `v1.3.1` Publish, Smoke & UIA Verification (`f90da4c`)

- **Date:** 2026-12-08 (`02:21–02:42` local / `07:21–07:42 UTC`)
- **Commit:** `f90da4ccd77281f6f15213bfc9432f2c822039e3` (clean working tree; zero `src/` / `Directory.Build.props` / `Directory.Packages.props` changes in subsequent docs commit)
- **Results:**
  1. **Release build:**
     - Command: `dotnet build MediaPlayer.sln -c Release -m:4 --no-restore -p:NuGetAudit=false --nologo` *(offline NuGet cache; TLS date prevents live `api.nuget.org` audit on this host)*
     - Outcome: **PASS** (`rc = 0`, `0 warnings`, `0 errors`, duration `47.9 s`, log: `artifacts/verification-logs/v131-f90da4c-build.log`)
  2. **Full unfiltered xUnit test suite + `XPlat Code Coverage`:**
     - Command: `dotnet test MediaPlayer.sln -c Release --no-build --nologo --collect:"XPlat Code Coverage" --logger "trx;LogFileName=v131-f90da4c.trx" --results-directory artifacts/verification-logs/v131-f90da4c -- xunit.maxParallelThreads=2`
     - Outcome: **PASS** — **`315` distinct test methods / `409` test cases: `passed=409, failed=0, skipped=0`** (duration `55 s` test / `70.3 s` wall)
     - Coverage: `coverage.cobertura.xml` (`3,872,017` bytes, **Line rate = `64.46%`**, **Branch rate = `50.05%`**)
     - Logs & TRX: `artifacts/verification-logs/v131-f90da4c-test.log`, `artifacts/verification-logs/v131-f90da4c/v131-f90da4c.trx`
  3. **Self-contained single-file `win-x64` release archive publish:**
     - Command: `dotnet publish src/MediaPlayer/MediaPlayer.csproj -c Release -p:PublishProfile=win-x64 -p:Version=1.3.1 -p:PublishDir="artifacts/publish/v1.3.1/win-x64/" --configfile <offline-nuget.config> -p:NuGetAudit=false -m:4 --nologo`
     - Outcome: **PASS** (`rc = 0`, `70.5 s`, log: `artifacts/verification-logs/v131-f90da4c-publish.log`)
     - Artefacts (`artifacts/publish/v1.3.1/`):
       - **`MediaPlayer-1.3.1-win-x64.zip`:** **`204,222,568` bytes**, **`SHA-256 = 971ccac1b6320058d8af17125a6e3ebe1b05dee9bf7ee831823ed2d8568d9f0a`** (containing `MediaPlayer.exe` `210,534,220` B, `LICENSE` `1,065` B, `THIRD-PARTY-NOTICES.txt` `44,745` B)
       - **`SHA256SUMS.txt`:** `971ccac1b6320058d8af17125a6e3ebe1b05dee9bf7ee831823ed2d8568d9f0a  MediaPlayer-1.3.1-win-x64.zip`
  4. **Published-executable smoke test on exact extracted release zip `971ccac1...`:**
     - Command: Extracted `MediaPlayer-1.3.1-win-x64.zip` to `%TEMP%\mp_smoke_v131_f90da4c`, set absolute `MEDIAPLAYER_SMOKE_EXE_PATH`, ran `SmokeTests.BuiltExecutable_StartsReachesReadyAndShutsDownCleanly`
     - Outcome: **PASS** — `total=1, passed=1, failed=0, skipped=0` (`26 s` test / `34.1 s` wall, `artifacts/verification-logs/smoke-v131-f90da4c.trx`)
  5. **Clean-profile Windows UI Automation verification on exact extracted release zip `971ccac1...`:**
     - Log: `artifacts/verification-logs/uia-v131-f90da4c.log`
     - Outcome: **PASS (`ALL_UIA_CHECKS_PASSED=True`)** — Session 1: `exit=0`, `user_version=4`, `SettingsVersion=4`, `FaceAnalysisConsentAccepted=False`, `FaceAnalysisEnabled=False`, `0` model downloads, `30` UIA interactive controls checked with `0` unnamed, `Seek` native `Slider` + `ValuePattern`; Session 2: `MediaFiles=1`, consent decline blocked scan (`FaceSubjects=0`), consent accept ran MIT YuNet + Apache-2.0 SFace only (`0` `buffalo_l`, `FaceSubjects=1`, DPAPI `MPDP` prefix `4D5044500100000001000000D08C9DDF`), `File > Clear Playlist...` cleared `MediaFiles=0` while preserving `FaceSubjects=1` (`D-1`), `Tools > Clear Face Data...` cleared `FaceSubjects=0` & `VideoFaceSubjects=0`, `exit=0`.

### Run 8 — Baseline GitHub Actions CI, Live NuGet Vulnerability Audit, Independent `FaceEval` Floor & CodeQL on `main` (`8aaf19d`, `v1.3.1` Tag Commit)

- **Date:** 2026-12-08 (`22:16–22:27 UTC`)
- **Commit:** `8aaf19ddaf5f08c158a4092206cf27606724b80a` (`main` / `v1.3.1`, clean tree)
- **Runner:** Standard GitHub-hosted `windows-latest` (`AMD EPYC 9V45 96-Core Processor`, 4 logical vCPUs, Microsoft Windows `10.0.26100`), `.NET 10`, `ONNX Runtime 1.32.0.0`, `Microsoft.Data.Sqlite 11.0.0.0`
- **CI Run (`workflow_dispatch` on `main`):** https://github.com/mkduncan/Media-Player/actions/runs/48174560745 — **SUCCESS** (`10 m 44 s` total; local archived logs & artifacts under `artifacts/verification-logs/ci-48174560745/`)
  1. **`Build and test`** (Job `147861032618`, `2 m 48 s`): **PASS**
     - **Live-network NuGet vulnerability audit (`Restore` + `Vulnerable package gate`):** `dotnet restore MediaPlayer.sln` (`NuGetAudit` enabled) + `dotnet list MediaPlayer.sln package --vulnerable --include-transitive --format json` -> **`No known vulnerable packages.` (`0` advisories, `0` `NU190*` warnings)**.
     - **Release build:** `0` warnings, `0` errors.
     - **Full unfiltered xUnit suite (`results.trx`):** **`total=409, passed=409, failed=0, skipped=0`** (`21 s`).
     - **Coverage (`coverage.cobertura.xml`, `3,871,911` bytes):** **Line rate = `64.44%`**, **Branch rate = `50.00%`**.
  2. **`Face accuracy floor check`** (Job `147862854850`, `4 m 39 s`): **PASS (`21/21` restored thresholds)**
     - Pinned FairFace Parquets (`54d573cd...`) verified against committed `tools/FaceEval/fairface-source-checksums.json`; `IsDirtyTree: false`.
     - Independent runner metrics (`ci-floor.json`, 1 rep): Detection `85.7%` F1 (`83.5%` P, `88.0%` R, `0` dup, `0` neg FP); Full-Frame `1.25`: Race `69.7%` E2E / `80.6%` sel @ `75%` cov (ECE `0.036`), Gender `92.1%` E2E / `97.0%` sel @ `91%` cov (ECE `0.012`), Age `59.2%` E2E (±1 `94.8%`, MAE `4.74 yr`); Grouping (`PlaylistFaceScanner` `32 s+`): `100.0% / 100.0%` (`12/12`, `0` unmatched, `5/5` edge cases); Speed (1 rep, `AMD EPYC 9V45` 4 vCPU): `7.57 FPS` tiled det, `7.53 ms` decode, `522.5 MB` PeakWS.
  3. **`Publish and smoke-test win-x64`** (Job `147866227362`, `2 m 29 s`): **PASS** — published `MediaPlayer.exe` and passed `BuiltExecutable_StartsReachesReadyAndShutsDownCleanly` (`1/1`, `0` skipped, `8 s`).
- **CodeQL Run (`workflow_dispatch` on `main`):** https://github.com/mkduncan/Media-Player/actions/runs/48174565509 (`Analyze (C#)`, Job `147861041197`, `4 m 17 s`) — **SUCCESS** (`0` open code-scanning alerts).

### Run 9 — `fix/1.3.2` Weak-Coverage Hardening Tests, Workflow Concurrency/Retention Hardening, Full CI & CodeQL (`6886f13`)

- **Date:** 2026-12-08 (`22:46–22:56 UTC`)
- **Commit:** `6886f1393bb469c684c31489c6a8f0fec17f7ae1` (`fix/1.3.2`, clean tree)
- **Changes verified:**
  - `a99218f`: Preserved `main` runs in `.github/workflows/ci.yml` (`cancel-in-progress: ${{ github.ref != 'refs/heads/main' }}`), added matching concurrency group to `.github/workflows/codeql.yml`, and reduced `MediaPlayer-win-x64` artifact retention from `30` to `7` days.
  - `6886f13`: Added `tests/MediaPlayer.Tests/WeakCoverageHardeningTests.cs` (`+14` distinct test methods / `+17` test cases targeting low-coverage areas from Run 8's Cobertura report: `PlaybackNavigation`, `MainForm.PlaylistColumns`, `MainForm.MediaOptions` rotation/reload, `MainForm.FaceAnalysis` consent switches, `MainForm.Misc` `AddPathsAsync`, `FaceOverlayForm`, `VideoFaceLayoutMapper`, `FaceOnnxModelManager`, `TrackedFace`, `PlaylistColumns` extended specs & tag aliases, and `PersistentDiskDatabase` query/stats/CSV export) and updated exact counts in `README.md` and `AGENTS.md`.
- **Runner:** Standard GitHub-hosted `windows-latest` (`AMD EPYC 9V45 96-Core Processor`, 4 logical vCPUs, Microsoft Windows `10.0.26100`), `.NET 10`, `ONNX Runtime 1.32.0.0`, `Microsoft.Data.Sqlite 11.0.0.0`
- **CI Run (`workflow_dispatch` on `fix/1.3.2`):** https://github.com/mkduncan/Media-Player/actions/runs/48180006315 — **SUCCESS** (`9 m 32 s` total; archived logs & artifacts under `artifacts/verification-logs/ci-48180006315/`)
  1. **`Build and test`** (Job `147880116498`, `2 m 42 s`): **PASS**
     - **Live-network NuGet vulnerability audit (`Restore` + `Vulnerable package gate`):** **`No known vulnerable packages.` (`0` advisories, `0` `NU190*` warnings)**.
     - **Release build:** `0` warnings, `0` errors.
     - **Full unfiltered xUnit suite (`results.trx`):** **`329` distinct test methods / `426` test cases: `total=426, passed=426, failed=0, skipped=0`** (`21 s`).
     - **Coverage (`coverage.cobertura.xml`):** **Line rate = `66.64%`** (`11,297 / 16,951`, `+2.20` pp vs Run 8's `64.44%`), **Branch rate = `53.38%`** (`4,634 / 8,680`, `+3.38` pp vs Run 8's `50.00%`). No artificial coverage floor was added.
  2. **`Face accuracy floor check`** (Job `147881776348`, `4 m 19 s`): **PASS (`21/21` restored thresholds)**
     - `IsDirtyTree: false`; pinned FairFace Parquets (`54d573cd...`) verified against `tools/FaceEval/fairface-source-checksums.json`.
     - Independent runner metrics (`ci-floor.json`, 1 rep): Detection `85.7%` F1 (`83.5%` P, `88.0%` R, `0` dup, `0` neg FP); Full-Frame `1.25`: Race `69.7%` E2E / `80.6%` sel @ `75%` cov (ECE `0.036`), Gender `92.1%` E2E / `97.0%` sel @ `91%` cov (ECE `0.012`), Age `59.2%` E2E (`±1` `94.8%` E2E / `98.1%` sel, MAE `4.74 yr`); Grouping (`PlaylistFaceScanner` `32 s+`): `100.0% / 100.0%` (`12/12`, `0` unmatched, `5/5` edge cases); Speed (1 rep, `AMD EPYC 9V45` 4 vCPU): `7.80 FPS` tiled det, `7.24 ms` decode, `522.4 MB` PeakWS.
  3. **`Publish and smoke-test win-x64`** (Job `147884404094`, `2 m 20 s`): **PASS** — `BuiltExecutable_StartsReachesReadyAndShutsDownCleanly` (`total=1, passed=1, failed=0, skipped=0`, `7 s`); `MediaPlayer-win-x64` artifact (`204,433,386` bytes) verified with 7-day expiry (`2026-12-15T22:56:10Z`).
- **CodeQL Run (`workflow_dispatch` on `fix/1.3.2`):** https://github.com/mkduncan/Media-Player/actions/runs/48180010090 (`Analyze (C#)`, Job `147880129035`, `3 m 43 s`) — **SUCCESS** (`0` open code-scanning alerts).
- **Post-docs verification on `fix/1.3.2` (`4a07268`):** CI https://github.com/mkduncan/Media-Player/actions/runs/48182312407 (**SUCCESS**, `Build and test` `426/426`, `0` skipped, `66.60%` line / `53.35%` branch; `Face accuracy floor check` `21/21`; `Publish and smoke-test win-x64` `1/1`) and CodeQL https://github.com/mkduncan/Media-Player/actions/runs/48182316804 (**SUCCESS**, `0` open alerts).
