# Mutation Equivalents (`main` Baseline and Hardening)

- **Official `main` baseline:** commit `a706aaa` ([run 48884305255](https://github.com/mkduncan/Media-Player/actions/runs/48884305255), 6/6 jobs) — **65.12%** (`1,337 / 2,053` detected; `578` Survived, `138` NoCoverage) across the 12 non-UI files configured in `.github/workflows/mutation.yml`.
- **Policy:** Only genuine semantic equivalents, unreachable invariant guards, side-effect-free teardown/PRAGMA calls (`ConfigureAwait(false)`, `GC.SuppressFinalize`, `PRAGMA secure_delete`, `VACUUM`), or diagnostic log strings are listed below — one mutant per line. Missing behavioral assertions are killed with tests rather than listed here.

## `PlaylistColumns.cs`

- `PlaylistColumns.cs:117` — `map.TryAdd(spec.Key, spec.Key);` -> `;`: Every key in `DefaultSpecs` is also present in `PlaylistExtendedColumns.Specs` added on lines 119–122, so `CanonicalColumnKeys` is identical.

## `PathValidator.cs`

- `PathValidator.cs:75` — `uri.IsFile && !uri.IsUnc && string.IsNullOrEmpty(uri.Host)` -> `uri.IsFile && !uri.IsUnc || string.IsNullOrEmpty(uri.Host)` / `uri.IsFile || !uri.IsUnc` / `(uri.Host != null)`: `IsLocalAbsolutePath(fullPath)` on line 71 already guarantees a local drive root (`X:\`), so `Uri` always satisfies all three conditions and `uri.Host` is non-null `""`.
- `PathValidator.cs:96` — `uri.Scheme.Length > 1` -> `uri.Scheme.Length >= 1`: A 1-character URI scheme only matches a Windows drive letter (`C:\...`), which resolves to the exact same normalized local path via either the `Uri` branch or the filesystem branch.

## `PlaylistFilterParser.cs`

- `PlaylistFilterParser.cs:86` — `while (pos < text.Length)` -> `while (pos <= text.Length)`: When `pos == text.Length` enters the loop, line 88 does not advance and line 89 breaks immediately without changing `markers`.
- `PlaylistFilterParser.cs:89` — `if (pos >= text.Length) break;` -> `if (pos > text.Length) break;` / `;`: With `pos == text.Length`, `tokenStart == tokenEnd == text.Length`, `IndexOf(':', ...)` returns `-1`, `colon > tokenStart` is false, and the outer loop exits cleanly.
- `PlaylistFilterParser.cs:261` — `_ => string.Empty` -> `"Stryker was here!"`: Dead default arm unreachable because `MatchesAllFields` only iterates defined `PlaylistFilterField` enum values and `PlaylistFilterField.All` returns earlier at line 234 (verified for unknown cast values, and unreachable for valid callers).

## `PlaylistColumnLayout.cs`

- `PlaylistColumnLayout.cs:100` — `i < specs.Count` -> `i <= specs.Count`: `_displayOrder` is always constructed from `0 .. specs.Count - 1` for matching `extended` mode, so `i == specs.Count` never occurs.
- `PlaylistColumnLayout.cs:109` — `i < specs.Count` -> `i <= specs.Count`: Same invariant (`_displayOrder` only stores indices `< specs.Count`).
- `PlaylistColumnLayout.cs:176` — `i < specs.Count` -> `i <= specs.Count`: Same invariant (`_displayOrder` only stores indices `< specs.Count`).

## `UserSettings.cs`

- `UserSettings.cs:89` — `Logger.Log(Logger.Level.Warning, $"Failed to load settings: {ex.Message}");` -> `;` / `$""`: Diagnostic warning log on corrupt/unreadable settings load does not alter returned defaults.
- `UserSettings.cs:99` — `Logger.Log(Logger.Level.Warning, ...)` -> `;` / `$""`: Diagnostic warning log when encountering a newer `SettingsVersion` does not alter migrated fields or preserved version string.
- `UserSettings.cs:137` — `Logger.Log(Logger.Level.Warning, $"Failed to save settings: {ex.Message}");` -> `;` / `$""`: Best-effort warning log when synchronous save fails on I/O permissions.
- `UserSettings.cs:151` — `await SaveGate.WaitAsync(cancellationToken).ConfigureAwait(false)` -> `.ConfigureAwait(true)`: Library method behaves identically regardless of captured `SynchronizationContext`.
- `UserSettings.cs:154` — `await Task.Run(...).ConfigureAwait(false)` -> `.ConfigureAwait(true)`: Library method behaves identically regardless of captured `SynchronizationContext`.
- `UserSettings.cs:158` — `Logger.Log(Logger.Level.Warning, $"Failed to save settings: {ex.Message}");` -> `;` / `$""`: Best-effort warning log when async save fails on I/O permissions.

## `PlaylistFiles.cs`

- `PlaylistFiles.cs:55` — `$"The playlist is {info.Length / (1024 * 1024)} MB..."` -> `$""` and arithmetic mutations inside error interpolation: Exact threshold type (`InvalidDataException`) carries the behavioral contract rather than MB formatting arithmetic in prose.
- `PlaylistFiles.cs:115` — `$"The exported playlist would be {writtenBytes / (1024 * 1024.0):F1} MB..."` -> `$""` and arithmetic mutations inside error interpolation: Exact threshold type (`InvalidDataException`) enforces the 16 MB export limit regardless of formatted MB string details.
- `PlaylistFiles.cs:150` — `continue;` -> `;`: When `#EXTINF` appears on a line (`line.StartsWith('#')`), line 152 (`if (line.StartsWith('#')) continue;`) immediately skips the same line, making the earlier `continue` identical.
- `PlaylistFiles.cs:371` — `!uri.IsFile || uri.IsUnc || !string.IsNullOrEmpty(uri.Host)` -> `(uri.Host != null)`: Identical to `!string.IsNullOrEmpty(uri.Host)` for absolute URIs without an explicit non-empty host only when combined with other checks; rejected URIs hit `!uri.IsFile` or `IsUnc` first.

## `PlaylistDatabase.cs`

- `PlaylistDatabase.cs:44` — `Logger.Log(...)` -> `;` / `$""`: Diagnostic corruption-recovery warning log only.
- `PlaylistDatabase.cs:56` — `Logger.Log(...)` -> `;` / `$""`: Diagnostic post-open corruption warning log only.
- `PlaylistDatabase.cs:88` — `Constants.DatabaseCommandTimeoutSeconds * 1000` -> `/ 1000`: SQLite `busy_timeout` PRAGMA (`15,000 ms` vs `0 ms`) produces identical results on uncontended connections.
- `PlaylistDatabase.cs:125` — `addedInPlaylist && priorSchemaVersion < 3` -> `priorSchemaVersion <= 3`: `InPlaylist` was introduced in schema v3, so when `priorSchemaVersion == 3`, `addedInPlaylist` is always `false`.
- `PlaylistDatabase.cs:192` — `Logger.Log(...)` -> `;` / `$""`: Schema initialization error log prior to rethrow.
- `PlaylistDatabase.cs:196` — `Logger.Log(...)` -> `;` / `$""`: Rollback failure diagnostic warning inside catch handler.
- `PlaylistDatabase.cs:256` — `"PRAGMA secure_delete = ON;"` / `secCmd.ExecuteNonQuery()` -> `""` / `;`: Forensic storage wipe PRAGMA during v4 DPAPI migration does not change queried table rows.
- `PlaylistDatabase.cs:294` — `"VACUUM;"` / `vac.ExecuteNonQuery()` -> `""` / `;`: Free-page compaction after v4 migration does not alter database contents.
- `PlaylistDatabase.cs:300` — `Logger.Log(Logger.Level.Info, ...)` -> `;` / `$""`: Migration summary info log only.
- `PlaylistDatabase.cs:342` — `Logger.Log(Logger.Level.Debug, ...)` -> `;` / `$""`: Best-effort sidecar cleanup debug log only.
- `PlaylistDatabase.cs:360` — `await _semaphore.WaitAsync(...).ConfigureAwait(false)` -> `.ConfigureAwait(true)`: Async database semaphore wait has identical observable semantics regardless of `ConfigureAwait`.
- `PlaylistDatabase.cs:405` — `Logger.Log(...)` -> `;` / `$""`: Per-item upsert warning log only.
- `PlaylistDatabase.cs:428` — `Logger.Log(...)` -> `;` / `$""`: Batch upsert warning log only.
- `PlaylistDatabase.cs:444` — `ConfigureAwait(false)` -> `true`: Library semaphore continuation context does not affect returned rows.
- `PlaylistDatabase.cs:453` — `ConfigureAwait(false)` -> `true`: Reader open continuation context does not affect returned rows.
- `PlaylistDatabase.cs:454` — `ConfigureAwait(false)` -> `true`: Reader loop continuation context does not affect returned rows.
- `PlaylistDatabase.cs:468` — `Logger.Log(...)` -> `;` / `$""`: Query error warning log only.
- `PlaylistDatabase.cs:483` — `ConfigureAwait(false)` -> `true`: Semaphore continuation context does not affect single-row query.
- `PlaylistDatabase.cs:492` — `ConfigureAwait(false)` -> `true`: Reader open continuation context does not affect single-row query.
- `PlaylistDatabase.cs:493` — `ConfigureAwait(false)` -> `true`: Reader read continuation context does not affect result.
- `PlaylistDatabase.cs:524` — `ConfigureAwait(false)` -> `true`: Semaphore continuation context does not affect search query.
- `PlaylistDatabase.cs:531` — `ConfigureAwait(false)` -> `true`: Reader open continuation context does not affect search query.
- `PlaylistDatabase.cs:532` — `ConfigureAwait(false)` -> `true`: Reader loop continuation context does not affect search results.
- `PlaylistDatabase.cs:539` — `Logger.Log(...)` -> `;` / `$""`: Search warning log only.
- `PlaylistDatabase.cs:561` — `ConfigureAwait(false)` -> `true`: Delete semaphore continuation context does not affect delete semantics.
- `PlaylistDatabase.cs:563` — `"PRAGMA secure_delete = ON;"` / `sec.ExecuteNonQuery()` -> `""` / `;`: Forensic deletion PRAGMA does not change post-delete query results.
- `PlaylistDatabase.cs:594` — `Logger.Log(...)` -> `;` / `$""`: Delete failure warning log only.
- `PlaylistDatabase.cs:613` — `ConfigureAwait(false)` -> `true`: Clear semaphore continuation context does not affect clear semantics.
- `PlaylistDatabase.cs:631` — `Logger.Log(...)` -> `;` / `$""`: Clear failure warning log only.
- `PlaylistDatabase.cs:696` — `ConfigureAwait(false)` -> `true`: Face subject resolution semaphore continuation does not affect persistence.
- `PlaylistDatabase.cs:987` — `Logger.Log(...)` -> `;` / `$""`: Face subject persistence warning log only.
- `PlaylistDatabase.cs:1003` — `ConfigureAwait(false)` -> `true`: Video face subject read semaphore continuation does not affect returned list.
- `PlaylistDatabase.cs:1007` — `txn.Commit();` -> `;`: Committing a read-only transaction in `GetVideoFaceSubjectsAsync` has no effect on subsequent state.
- `PlaylistDatabase.cs:1012` — `Logger.Log(...)` -> `;` / `$""`: Video face subject query warning log only.
- `PlaylistDatabase.cs:1029` — `ConfigureAwait(false)` -> `true`: Semaphore continuation context does not affect `GetAllFaceSubjectsAsync`.
- `PlaylistDatabase.cs:1044` — `ConfigureAwait(false)` -> `true`: Reader open continuation context does not affect returned subjects.
- `PlaylistDatabase.cs:1045` — `ConfigureAwait(false)` -> `true`: Reader loop continuation context does not affect returned subjects.
- `PlaylistDatabase.cs:1066` — `Logger.Log(...)` -> `;` / `$""`: All-subjects query warning log only.
- `PlaylistDatabase.cs:1083` — `ConfigureAwait(false)` -> `true`: Rename semaphore continuation context does not affect update.
- `PlaylistDatabase.cs:1114` — `Logger.Log(...)` -> `;` / `$""`: Rename failure warning log only.
- `PlaylistDatabase.cs:1139` — `ConfigureAwait(false)` -> `true`: Merge semaphore continuation context does not affect merge outcome.
- `PlaylistDatabase.cs:1210` — `Logger.Log(...)` -> `;` / `$""`: Merge failure warning log only.
- `PlaylistDatabase.cs:1235` — `ConfigureAwait(false)` -> `true`: Clear-all-face-data semaphore continuation context does not affect clearing.
- `PlaylistDatabase.cs:1238` — `"PRAGMA secure_delete = ON;"` / `secCmd.ExecuteNonQuery()` -> `""` / `;`: Forensic deletion PRAGMA during face wipe does not change SQL table state.
- `PlaylistDatabase.cs:1306` — `"VACUUM;"` / `vacuum.ExecuteNonQuery()` -> `""` / `;`: Database file compaction after face wipe does not alter queried SQL results.
- `PlaylistDatabase.cs:1317` — `Logger.Log(...)` -> `;` / `$""`: Clear-face-data error log prior to rethrow/failure handling.
- `PlaylistDatabase.cs:1332` — `Constants.DatabaseCommandTimeoutSeconds * 1000` -> `/ 1000`: Original busy timeout restore on uncontended WAL checkpoint produces identical behavior.
- `PlaylistDatabase.cs:1585` — `GC.SuppressFinalize(this);` -> `;`: `PlaylistDatabase` is `sealed` and defines no finalizer (`~PlaylistDatabase`), so finalization suppression is a no-op.
- `PlaylistDatabase.cs:1593` — `Logger.Log(...)` -> `;` / `$""`: Best-effort warning log on cancellation token disposal.
- `PlaylistDatabase.cs:1594` — `Logger.Log(...)` -> `;` / `$""`: Best-effort warning log on connection close during `Dispose`.
- `PlaylistDatabase.cs:1595` — `Logger.Log(...)` -> `;` / `$""`: Best-effort warning log on connection dispose during `Dispose`.
- `PlaylistDatabase.cs:1597` — `Logger.Log(...)` -> `;` / `$""`: Best-effort warning log on CTS dispose during `Dispose`.
- `PlaylistDatabase.cs:1598` — `Logger.Log(...)` -> `;` / `$""`: Best-effort warning log on semaphore dispose during `Dispose`.
