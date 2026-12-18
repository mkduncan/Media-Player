# Mutation Equivalents (Re-reviewed 2026-12-18)

- **Official `v1.8.0` tagged-commit run (manual `workflow_dispatch`):** commit `a26a6ef` ([run 50320651480](https://github.com/mkduncan/Media-Player/actions/runs/50320651480), `2026-12-18`, 6/6 jobs) — **`85.66%` killed** (`1,726 / 2,015`, `38` timeouts; `87.54%` detected `1,764 / 2,015`): Filter/CSV `93.60%` (`161/172`, `148` killed, `13` timeout), Default Cols `96.55%` (`84/87`, `84` killed, `0` timeout), Extended Cols `99.32%` (`147/148`, `145` killed, `2` timeout), Playlist I/O `82.35%` (`210/255`, `205` killed, `5` timeout), Settings/Models `91.48%` (`376/411`, `371` killed, `5` timeout), **`PlaylistDatabase.cs` `82.06%` killed** (`773/942`, `13` timeouts, `135` survived, `21` no-coverage; `83.44%` detected `786/942`).
- **Official `v1.7.1` tagged-commit run (manual `workflow_dispatch`):** commit `787cf0d` ([run 50305819814](https://github.com/mkduncan/Media-Player/actions/runs/50305819814), `2026-12-18`, 6/6 jobs) — **`85.87%` killed** (`1,683 / 1,960`, `35` timeouts; `87.65%` detected `1,718 / 1,960`): Filter/CSV `93.60%` (`161/172`, `148` killed, `13` timeout), Default Cols `96.55%` (`84/87`, `82` killed, `2` timeout), Extended Cols `99.32%` (`147/148`, `147` killed, `0` timeout), Playlist I/O `82.35%` (`210/255`, `208` killed, `2` timeout), Settings/Models `91.48%` (`376/411`, `372` killed, `4` timeout), **`PlaylistDatabase.cs` `81.85%` killed** (`726/887`, `14` timeouts, `126` survived, `21` no-coverage; `83.43%` detected `740/887`).
- **Pre-release `1.7.1` acceptance runs (two manual `workflow_dispatch` runs on PR #39 head `5b8b3b8`, `2026-12-18`, 6/6 jobs each):**
  - [run 50283885518](https://github.com/mkduncan/Media-Player/actions/runs/50283885518) — **`85.87%` killed** (`1,683 / 1,960`, `33` timeouts; `87.55%` detected `1,716 / 1,960`): Filter/CSV `93.60%` (`161/172`, `148` killed, `13` timeout), Default Cols `96.55%` (`84/87`, `84` killed, `0` timeout), Extended Cols `100.00%` (`148/148`, `147` killed, `1` timeout), Playlist I/O `82.35%` (`210/255`, `208` killed, `2` timeout), Settings/Models `91.48%` (`376/411`, `372` killed, `4` timeout), **`PlaylistDatabase.cs` `81.62%` killed** (`724/887`, `13` timeouts, `129` survived, `21` no-coverage; `83.09%` detected `737/887`).
  - [run 50290956569](https://github.com/mkduncan/Media-Player/actions/runs/50290956569) — **`85.97%` killed** (`1,685 / 1,960`, `31` timeouts; `87.55%` detected `1,716 / 1,960`): Filter/CSV `93.60%` (`161/172`, `148` killed, `13` timeout), Default Cols `96.55%` (`84/87`, `84` killed, `0` timeout), Extended Cols `99.32%` (`147/148`, `147` killed, `0` timeout), Playlist I/O `82.35%` (`210/255`, `209` killed, `1` timeout), Settings/Models `91.73%` (`377/411`, `370` killed, `7` timeout), **`PlaylistDatabase.cs` `81.96%` killed** (`727/887`, `10` timeouts, `129` survived, `21` no-coverage; `83.09%` detected `737/887`).
- **Official `v1.7.0` tagged-commit run (manual `workflow_dispatch`):** commit `e87b85a` ([run 50250125019](https://github.com/mkduncan/Media-Player/actions/runs/50250125019), `2026-12-18`, 6/6 jobs) — **83.23%** (`1,797 / 2,159` detected; **`1,720 / 2,159 = 79.67%` killed**, `77` timeouts): Filter/CSV `93.60%` `161/172`, Default Cols `96.55%` `84/87`, Extended Cols `99.32%` `147/148`, Playlist I/O `82.35%` `210/255`, Settings/Models `91.73%` `377/411`, Database `75.32%` `818/1,086` (**`763/1,086 = 70.26%` killed**, `55` timeouts).
- **Official `v1.6.0` tagged-commit run (manual `workflow_dispatch`):** commit `07d39ac` ([run 50235269827](https://github.com/mkduncan/Media-Player/actions/runs/50235269827), `2026-12-18`, 6/6 jobs) — **83.32%** (`1,793 / 2,152` detected; **`1,712 / 2,152 = 79.55%` killed**, `81` timeouts; Database `75.32%` `818/1,086`, **`766/1,086 = 70.53%` killed**, `52` timeouts).
- **Official `v1.5.1` tagged-commit run (manual `workflow_dispatch`):** commit `98b4c8d` ([run 50225074109](https://github.com/mkduncan/Media-Player/actions/runs/50225074109), `2026-12-18`, 6/6 jobs) — **83.32%** (`1,793 / 2,152` detected; **`1,717 / 2,152 = 79.79%` killed**, `76` timeouts): Filter/CSV `93.60%` `161/172`, Default Cols `97.70%` `85/87`, Extended Cols `100.00%` `148/148`, Playlist I/O `82.35%` `210/255`, Settings/Models `92.33%` `373/404`, Database `75.14%` `816/1,086` (**`771/1,086 = 70.99%` killed**, `45` timeouts).
- **Pre-release `1.5.1` branch run (manual `workflow_dispatch`):** commit `93866b0` ([run 50212543268](https://github.com/mkduncan/Media-Player/actions/runs/50212543268), `2026-12-18`, 6/6 jobs) — **83.83%** (`1,804 / 2,152` detected: Filter/CSV `93.60%` `161/172`, Default Cols `96.55%` `84/87`, Extended Cols `100.00%` `148/148`, Playlist I/O `82.35%` `210/255`, Settings/Models `92.33%` `373/404`, Database `76.24%` `828/1,086`).
- **First `1.5` code run (scheduled):** commit `966395d` ([run 49427624646](https://github.com/mkduncan/Media-Player/actions/runs/49427624646), `schedule`, `2026-12-15`, 6/6 jobs) — **76.58%** (`1,648 / 2,152` detected: Filter/CSV `93.02%`, Default Cols `97.70%`, Extended Cols `99.32%`, Playlist I/O `77.65%`, Settings/Models `88.61%`, Database `64.46%` `700/1,086`).
- **Prior `1.4` baseline:** commit `ac7c326` ([run 48900237723](https://github.com/mkduncan/Media-Player/actions/runs/48900237723), 6/6 jobs) — **77.20%** (`1,585 / 2,053` detected; `PlaylistDatabase.cs` `64.82%`).
- **Strict equivalence policy (updated 2026-12-18):** An entry stays in this file **only if no input can distinguish the mutant from the original** (including return values, thrown exceptions and their messages, file bytes, SQLite PRAGMAs, synchronization-context scheduling, and logged diagnostics). Previously this file listed **72** entries, including `PRAGMA secure_delete = ON`, `VACUUM`, `busy_timeout`, `uri.Host`, `ConfigureAwait(false)`, and `Logger.Log` calls; **65 of 72 entries were removed** on re-review because observable behavior distinguishes the mutant from the original.

## Verified Equivalent Entries (`6` kept of original `72`)

### `PlaylistColumns.cs`

- `PlaylistColumns.cs:117` — `map.TryAdd(spec.Key, spec.Key);` -> `;`: Every key in `DefaultSpecs` is also present with identical casing in `PlaylistExtendedColumns.Specs` added immediately afterward (lines 119–122), so `CanonicalColumnKeys` is identical for every input.

### `PathValidator.cs`

- `PathValidator.cs:75` — `uri.IsFile && !uri.IsUnc && string.IsNullOrEmpty(uri.Host)` -> `uri.IsFile && !uri.IsUnc || string.IsNullOrEmpty(uri.Host)` / `uri.IsFile || !uri.IsUnc` / `(uri.Host != null)`: `IsLocalAbsolutePath(fullPath)` on line 71 guarantees a local drive-letter root (`X:\...`), so `new Uri(fullPath, UriKind.Absolute)` always has `IsFile == true`, `IsUnc == false`, and `Host == ""` (non-null).

### `PlaylistFilterParser.cs`

- `PlaylistFilterParser.cs:86` — `while (pos < text.Length)` -> `while (pos <= text.Length)`: When `pos == text.Length` enters the loop, line 88 does not advance and line 89 breaks immediately without altering `markers` or throwing.
- `PlaylistFilterParser.cs:89` — `if (pos >= text.Length) break;` -> `if (pos > text.Length) break;` / `;`: With `pos == text.Length`, `tokenStart == tokenEnd == text.Length`, `text.IndexOf(':', tokenStart, 0)` returns `-1`, `colon > tokenStart` is `false`, and the outer loop exits immediately with identical `markers`.

### `PlaylistFiles.cs`

- `PlaylistFiles.cs:150` — `continue;` -> `;`: When `#EXTINF:` appears on a line, `line.StartsWith('#')` is always `true`, so line 152 (`if (line.StartsWith('#')) continue;`) skips the exact same line with no intermediate state change.

### `PlaylistDatabase.cs`

- `PlaylistDatabase.cs:1636` *(formerly line 1637 / 1550 / 1734 / 1585)* — `GC.SuppressFinalize(this);` -> `;`: `PlaylistDatabase` is `sealed` and declares no finalizer (`~PlaylistDatabase`), so finalization suppression is a no-op for every instance.
- *(Removed: former `PlaylistDatabase.cs:1156` `txn.Commit()` -> `;` in `GetVideoFaceSubjectsAsync` — the unnecessary read-only transaction was dropped in `1.7.1`, calling `LoadVideoFaceSubjectsCore(filePath, txn: null)` directly.)*

## Removed Non-Equivalent Entries (`65` removed on 2026-12-18)

The following **65** entries from the prior 72-entry list were removed because the mutant is distinguishable by an input or observer (and belong under behavioral tests, not an equivalents list):

- `PathValidator.cs:96` (`1` entry): `uri.Scheme.Length >= 1` misclassifies drive-relative paths such as `"C:clip.mp4"` as absolute URIs.
- `PlaylistFilterParser.cs:261` (`1` entry): `_ => string.Empty` -> `"Stryker was here!"` is observable when an undefined `PlaylistFilterField` enum value is cast and passed to `Matches`.
- `PlaylistColumnLayout.cs:100, 109, 176` (`3` entries): `i <= specs.Count` is observable when calling a method with `extended: false` after loading with `extended: true`.
- `PlaylistFiles.cs:55, 115` (`2` entries): `InvalidDataException.Message` size text (MB formatting) is directly observable by callers.
- `PlaylistFiles.cs:371` (`1` entry): `!string.IsNullOrEmpty(uri.Host)` -> `!(uri.Host != null)` delegates the host check to `PathValidator.TryGetLocalFilePath` on line 375 instead of rejecting host-bearing `file://` URIs at line 371; kept out of the equivalents list and directly covered by behavioral tests for `file:///`, `file://localhost/`, and `file://server/` locations.
- `PlaylistDatabase.cs:88` and `1481` *(formerly 1332)* (`2` entries): `Constants.DatabaseCommandTimeoutSeconds * 1000` -> `/ 1000` changes `PRAGMA busy_timeout` from `30,000 ms` (`DatabaseCommandTimeoutSeconds = 30`) to `0 ms`, observable via `PRAGMA busy_timeout` and under lock contention.
- `PlaylistDatabase.cs:125` (`1` entry): `priorSchemaVersion <= 3` is distinguishable on a v3 database missing the `InPlaylist` column.
- `PlaylistDatabase.cs:266/268`, `573/575`, `1387/1389` *(formerly 256, 563, 1238)* (`3` entries): Removing `PRAGMA secure_delete = ON` leaves deleted bytes in the SQLite file and leaves `PRAGMA secure_delete` unset.
- `PlaylistDatabase.cs:304/306`, `1455/1457` *(formerly 294, 1306)* (`2` entries): Removing `VACUUM;` leaves uncompacted freelist pages and residual bytes in the SQLite file after erasure/migration.
- `ConfigureAwait(false)` -> `ConfigureAwait(true)` (`19` entries: `2` in `UserSettings.cs`, `17` in `PlaylistDatabase.cs`): Observable via a custom `SynchronizationContext` (continuation posting and potential deadlock on blocking callers).
- `Logger.Log(...)` -> `;` / `$""` (`30` entries: `4` in `UserSettings.cs`, `26` in `PlaylistDatabase.cs`): Untested diagnostic logging is observable in the log file, not an equivalent mutant.
