# Security Policy

## Supported Versions

Security fixes are provided for the latest release line:

| Version | Supported |
| --- | --- |
| `1.x` | Yes |

## Reporting a Vulnerability

Please do **not** post exploit details, proof-of-concept payloads, or unpatched vulnerability specifics in public GitHub issues or pull requests.

To report a security issue privately:

1. **Primary channel (GitHub Private Vulnerability Reporting — enabled):** Submit a private advisory directly at [https://github.com/mkduncan/Media-Player/security/advisories/new](https://github.com/mkduncan/Media-Player/security/advisories/new).
2. **Fallback route:** If you cannot use GitHub's advisory form, reach out via the contact links on the maintainer's site (https://mkduncan.github.io) or open a minimal issue titled **"Security report — request private contact"** without including vulnerability details so a private channel can be established.

In your report, please share:

- A clear description of the issue and its potential impact.
- Step-by-step reproduction instructions (or a sanitized sample playlist/media file).
- The Media Player version (`Help > About Media Player`) and Windows version.

You can expect an initial acknowledgment on a best-effort basis and coordination before any public disclosure.

## Security Measures in Place

Media Player parses untrusted local playlists and media files, invokes optional external `ffmpeg`/`ffprobe` binaries, and can optionally download ONNX model files. The following safeguards are implemented in the codebase:

- **Playlist size, entry, and parsing limits** ([PlaylistFiles.cs](src/MediaPlayer/Playlist/PlaylistFiles.cs)):
  - Enforces a 16 MB file-size limit (`MaxFileBytes`) and a 100,000-entry limit (`MaxEntries`) across M3U/M3U8, XSPF, and JSON playlists.
  - Parses XSPF XML with `DtdProcessing.Prohibit`, `XmlResolver = null`, and `MaxCharactersFromEntities = 0` to block XXE and entity-expansion attacks.
  - Parses JSON playlists with `TypeNameHandling.None` and `MaxDepth = 8`.
  - Resolves playlist locations to local drive-letter filesystem paths only, rejecting UNC paths (`\\server\share`, `//server/share`), `file://host` URIs, device/extended namespaces (`\\.\`, `\\?\`), network stream schemes, and non-`file:` URIs before any filesystem probe.
- **Path and scan validation** ([PathValidator.cs](src/MediaPlayer/Library/PathValidator.cs)):
  - Restricts media discovery to an explicit allowlist of 47 video and animated-image extensions.
  - Refuses to scan reparse points (symlinks/junctions) and protected OS roots (`Windows`, `Program Files`, `Program Files (x86)`) using segment-boundary path checks.
- **Safe child-process invocation** ([FfmpegProcessRunner.cs](src/MediaPlayer/Library/FfmpegProcessRunner.cs)):
  - Resolves `ffprobe.exe` and `ffmpeg.exe` explicitly to absolute paths from absolute local directories on `PATH` once at startup (ignoring the current working directory, relative/UNC `PATH` segments, and `ffmpeg.config.json`).
  - Runs `ffmpeg` and `ffprobe` with `UseShellExecute = false`, `CreateNoWindow = true`, and `ProcessStartInfo.ArgumentList` rather than shell-interpolated command strings, with enforced timeouts and process-tree termination on cancellation or timeout.
- **Fail-closed SHA-256-pinned model downloads and local privacy safeguards** ([FaceOnnxModelManager.cs](src/MediaPlayer/FaceAnalysis/FaceOnnxModelManager.cs), [FaceSubjectRegistry.cs](src/MediaPlayer/FaceAnalysis/FaceSubjectRegistry.cs)):
  - Live face detection (`Enable Face Detection`), age/gender estimation (`Estimate Age and Gender`), race/ethnicity estimation (`Estimate Race / Ethnicity`), automatic playlist face scanning (`Auto-Scan Added Videos for Faces`), and cross-video subject linking (`Link Face Subjects Across Videos`) are all **off by default**; a first-use consent dialog explains local processing, DPAPI storage, erasure, model licences, and legal responsibilities before any model download or face scan begins.
  - Default live detection (`face_detection_yunet_2023mar.onnx`, MIT) and playlist subject recognition (`face_recognition_sface_2021dec.onnx`, Apache-2.0) download from immutable commit-pinned OpenCV Zoo URLs. Every ONNX model (`face_detection_yunet_2023mar.onnx`, `face_recognition_sface_2021dec.onnx`, `det_10g.onnx`, `w600k_r50.onnx`, `genderage.onnx`, `fairface_ethnicity.onnx`) is verified fail-closed against hardcoded SHA-256 digests both before atomic caching under `%LocalAppData%\MediaPlayer\Models\` and before every `FacialAnalyzer.Load*` / `FaceEval` session open.
  - Face embeddings stored in `playlist.db` are encrypted at rest for the current Windows user with DPAPI (`ProtectedData.Protect`, `DataProtectionScope.CurrentUser`). JSON playlist exports omit `face_*` metadata unless explicitly opted in. Live analysis captures frames strictly in memory (never writing temporary PNG snapshots to disk), and temporary offline scan folders under `FaceAnalysisSnapshots\` are deleted immediately after each video and swept unconditionally on startup.
  - **Tools > Clear Face Data...** runs `PRAGMA secure_delete = ON`, deletes face rows and `face_*` tags across `playlist.db` and `DiskCache\*_cache.db`, executes `VACUUM` and `PRAGMA wal_checkpoint(TRUNCATE)`, deletes quarantined `*.corrupt.*` database copies and temporary snapshots, and surfaces any deletion error instead of falsely reporting success.
- **Per-user single-instance IPC** ([SingleInstanceChannel.cs](src/MediaPlayer/App/SingleInstanceChannel.cs)):
  - Restricts the single-instance named pipe to the current Windows user (`PipeOptions.CurrentUserOnly`) and bounds received path counts (`10,000`), path lengths (`32,767`), and per-line read buffers (`131,072` bytes) while isolating callback exceptions.
- **Atomic file writes and corrupt-database recovery**:
  - Settings, exported playlists, generated thumbnails, and verified models are written to sibling temporary files and moved into place atomically (`File.Move(..., overwrite: true)`).
  - Corrupt SQLite cache and playlist databases (`SQLITE_CORRUPT` / `SQLITE_NOTADB`) are quarantined and recreated automatically — both at open time and on post-open query errors — with a status-bar notification.
- **Dependency auditing, static analysis, pinned CI actions, and release checksums**:
  - Builds enable `NuGetAudit` across all transitive dependencies at all severities, GitHub Actions workflows pin every action to an immutable commit SHA, CodeQL static analysis is configured in `.github/workflows/codeql.yml`, Dependabot monitors NuGet and Actions dependencies weekly, and both CI and release workflows fail if any direct or transitive package has a known vulnerability.
  - GitHub Releases publish a `SHA256SUMS.txt` file and SLSA build-provenance attestations alongside the release archive so downloads can be verified before running.

## Upstream Dependencies

Security issues originating inside LibVLC, FFmpeg, SQLite, or ONNX Runtime are tracked via upstream advisories and NuGet package updates. If you discover an upstream vulnerability that affects Media Player's bundled dependencies, please report it here as well so dependencies can be updated promptly.
