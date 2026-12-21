using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MediaPlayer.Resources;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>
	/// Downloads, verifies, and caches the ONNX models used by optional face detection, recognition, and attribute estimation.
	///
	/// Default detection and playlist subject scans use permissively licensed OpenCV Zoo models pinned to an
	/// immutable commit SHA:
	///   • <c>face_detection_yunet_2023mar.onnx</c> (YuNet detector, MIT, ~233 KB)
	///   • <c>face_recognition_sface_2021dec.onnx</c> (SFace 128-d identity embeddings, Apache-2.0, ~37 MB)
	///
	/// Optional demographic classifiers are downloaded only when explicitly opted in:
	///   • InsightFace <c>buffalo_l</c> (<c>det_10g.onnx</c>, <c>genderage.onnx</c>, <c>w600k_r50.onnx</c>,
	///     ~288 MB ZIP, non-commercial research licence — only downloaded when age/gender estimation is enabled)
	///   • FairFace (<c>fairface_ethnicity.onnx</c>, ~81 MB, no published upstream licence — only downloaded
	///     when race/ethnicity or age/gender estimation is enabled)
	///
	/// Every model is pinned to a SHA-256 digest. Files are written to a temporary path, verified, and
	/// only then moved into place, and verified again before every session load (fail-closed).
	/// </summary>
	public sealed class FaceOnnxModelManager : IDisposable
	{
		public const string OpenCvZooCommitSha = "48b10fa505aeb51fbd127fc60a5c660040e823b7";
		public const string YuNetFileName = "face_detection_yunet_2023mar.onnx";
		public const string SFaceRecognitionFileName = "face_recognition_sface_2021dec.onnx";
		public const string BuffaloDetFileName = "det_10g.onnx";
		public const string BuffaloGenderAgeFileName = "genderage.onnx";
		public const string BuffaloRecognitionFileName = "w600k_r50.onnx";
		public const string FairFaceEthnicityFileName = "fairface_ethnicity.onnx";

		public static readonly string YuNetDownloadUrl =
			$"https://github.com/opencv/opencv_zoo/raw/{OpenCvZooCommitSha}/models/face_detection_yunet/face_detection_yunet_2023mar.onnx";

		public static readonly string SFaceDownloadUrl =
			$"https://github.com/opencv/opencv_zoo/raw/{OpenCvZooCommitSha}/models/face_recognition_sface/face_recognition_sface_2021dec.onnx";

		private const string BuffaloZipUrl =
			"https://github.com/deepinsight/insightface/releases/download/v0.7/buffalo_l.zip";

		public static readonly string FairFaceDownloadUrl =
			"https://github.com/yakhyo/fairface-onnx/releases/download/weights/fairface.onnx";

		/// <summary>Expected SHA-256 digests (lowercase hex). Update these when model versions change.</summary>
		internal static readonly IReadOnlyDictionary<string, string> ExpectedSha256 =
			new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
			{
				[YuNetFileName] = "8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4",
				[SFaceRecognitionFileName] = "0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79",
				[BuffaloDetFileName] = "5838f7fe053675b1c7a08b633df49e7af5495cee0493c7dcf6697200b85b5b91",
				[BuffaloGenderAgeFileName] = "4fde69b1c810857b88c64a335084f1c3fe8f01246c9a191b48c7bb756d6652fb",
				[BuffaloRecognitionFileName] = "4c06341c33c2ca1f86781dab0e829f88ad5b64be9fba56e56bc9ebdefc619e43",
				[FairFaceEthnicityFileName] = "9c8c47d437cd310538d233f2465f9ed0524cb7fb51882a37f74e8bc22437fdbf",
			};

		// Verified (path, length, last-write) tuples so large models are hashed once per process.
		private static readonly ConcurrentDictionary<string, (long Length, DateTime WriteUtc)> VerifiedFiles =
			new(StringComparer.OrdinalIgnoreCase);

		public static string GetModelsRootDirectory() => AppPaths.ModelsDirectory;

		public static string GetModelPath(string fileName) =>
			Path.Combine(GetModelsRootDirectory(), fileName);

		/// <summary>
		/// Returns the detector filename expected for cache-key checks: YuNet when verified or not yet downloaded,
		/// or SCRFD when only a verified SCRFD model is cached locally.
		/// </summary>
		public static string GetPreferredCachedDetectorFileName()
		{
			if (IsVerifiedModel(GetModelPath(YuNetFileName), YuNetFileName))
			{
				return YuNetFileName;
			}
			if (IsVerifiedModel(GetModelPath(BuffaloDetFileName), BuffaloDetFileName))
			{
				return BuffaloDetFileName;
			}
			return YuNetFileName;
		}

		/// <summary>
		/// Returns the recognition model filename expected for cache-key checks: Apache-2.0 SFace when verified
		/// or not yet downloaded, or ArcFace when only a verified ArcFace model is cached locally.
		/// </summary>
		public static string GetPreferredCachedRecognitionFileName()
		{
			if (IsVerifiedModel(GetModelPath(SFaceRecognitionFileName), SFaceRecognitionFileName))
			{
				return SFaceRecognitionFileName;
			}
			if (IsVerifiedModel(GetModelPath(BuffaloRecognitionFileName), BuffaloRecognitionFileName))
			{
				return BuffaloRecognitionFileName;
			}
			return SFaceRecognitionFileName;
		}

		/// <summary>
		/// Cheap structural check: the file exists, is larger than 4 KB, and is not a Git-LFS pointer.
		/// </summary>
		public static bool IsValidOnnxFile(string? path)
		{
			try
			{
				if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
				if (new FileInfo(path).Length < 4096) return false;
				using var fs = File.OpenRead(path);
				Span<byte> head = stackalloc byte[16];
				if (fs.Read(head) < 6) return false;
				return !(head[0] == 'v' && head[1] == 'e' && head[2] == 'r' && head[3] == 's');
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				return false;
			}
		}

		/// <summary>
		/// True when <paramref name="path"/> holds a pinned model whose filename matches a known SHA-256 digest.
		/// Fails closed for unknown or modified files.
		/// </summary>
		public static bool IsVerifiedModel(string? path) =>
			!string.IsNullOrWhiteSpace(path) && IsVerifiedModel(path, Path.GetFileName(path));

		/// <summary>
		/// Strictly re-hashes <paramref name="path"/> from disk (bypassing the in-memory metadata cache)
		/// and verifies its SHA-256 digest against the pinned value for <paramref name="modelFileName"/>.
		/// Used before every ONNX session creation and detector constructor (App2-B17).
		/// </summary>
		public static bool VerifyModelFileStrict(string? path, string? modelFileName = null)
		{
			if (string.IsNullOrWhiteSpace(path)) return false;
			var resolvedName = string.IsNullOrWhiteSpace(modelFileName) ? Path.GetFileName(path) : modelFileName;
			return IsVerifiedModelCore(path, resolvedName, bypassCache: true);
		}

		/// <summary>
		/// True when <paramref name="path"/> holds the pinned model <paramref name="modelFileName"/>.
		/// Fails closed: unknown model names without a pinned SHA-256 digest are always rejected.
		/// </summary>
		public static bool IsVerifiedModel(string path, string modelFileName) =>
			IsVerifiedModelCore(path, modelFileName, bypassCache: false);

		private static bool IsVerifiedModelCore(string path, string modelFileName, bool bypassCache)
		{
			if (!IsValidOnnxFile(path)) return false;
			if (string.IsNullOrWhiteSpace(modelFileName) ||
				!ExpectedSha256.TryGetValue(modelFileName, out var expected))
			{
				Logger.Log(Logger.Level.Warning, $"Model '{modelFileName}' has no pinned SHA-256 digest; refusing to load.");
				return false;
			}
			try
			{
				var info = new FileInfo(path);
				var stamp = (info.Length, info.LastWriteTimeUtc);
				if (!bypassCache && VerifiedFiles.TryGetValue(path, out var known) && known == stamp) return true;

				using var stream = File.OpenRead(path);
				var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
				if (!string.Equals(actual, expected, StringComparison.Ordinal))
				{
					VerifiedFiles.TryRemove(path, out _);
					Logger.Log(Logger.Level.Warning, $"Model {modelFileName} failed SHA-256 verification (got {actual}).");
					return false;
				}
				VerifiedFiles[path] = stamp;
				return true;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				return false;
			}
		}

		private readonly HttpClient _httpClient;
		private readonly bool _ownsHttpClient;

		public FaceOnnxModelManager(HttpClient? httpClient = null)
		{
			_httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(60) };
			_ownsHttpClient = httpClient == null;
		}

		/// <summary>
		/// Ensures the primary MIT-licensed OpenCV YuNet detector (<c>face_detection_yunet_2023mar.onnx</c>, ~233 KB)
		/// is cached and SHA-256 verified, returning its path (or falling back to a verified cached SCRFD detector
		/// if offline and SCRFD is already present).
		/// </summary>
		public async Task<string> EnsureDetectorModelPresentAsync(
			Action<string>? progressCallback,
			CancellationToken cancellationToken)
		{
			var yunetPath = GetModelPath(YuNetFileName);
			if (IsVerifiedModel(yunetPath, YuNetFileName))
			{
				return yunetPath;
			}

			try
			{
				await EnsureModelPresentAsync(
					YuNetFileName,
					YuNetDownloadUrl,
					cancellationToken,
					progressCallback,
					statusLabel: UiStrings.Get("Face_ModelLabelYuNet")).ConfigureAwait(false);
				return yunetPath;
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex)
			{
				var scfrdPath = GetModelPath(BuffaloDetFileName);
				if (IsVerifiedModel(scfrdPath, BuffaloDetFileName))
				{
					Logger.Log(Logger.Level.Warning, $"YuNet download failed ({ex.Message}); falling back to verified cached SCRFD detector.");
					return scfrdPath;
				}
				throw;
			}
		}

		/// <summary>
		/// Ensures the default Apache-2.0 OpenCV SFace recognition model (<c>face_recognition_sface_2021dec.onnx</c>, ~37 MB)
		/// is cached and SHA-256 verified so playlist face scans never require a non-commercial model.
		/// Falls back to a verified cached ArcFace model only if offline and SFace cannot be downloaded.
		/// </summary>
		public async Task<string> EnsureRecognitionModelPresentAsync(
			Action<string>? progressCallback,
			CancellationToken cancellationToken)
		{
			var sfacePath = GetModelPath(SFaceRecognitionFileName);
			if (IsVerifiedModel(sfacePath, SFaceRecognitionFileName))
			{
				return sfacePath;
			}

			try
			{
				await EnsureModelPresentAsync(
					SFaceRecognitionFileName,
					SFaceDownloadUrl,
					cancellationToken,
					progressCallback,
					statusLabel: UiStrings.Get("Face_ModelLabelSFace")).ConfigureAwait(false);
				return sfacePath;
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex)
			{
				var arcFacePath = GetModelPath(BuffaloRecognitionFileName);
				if (IsVerifiedModel(arcFacePath, BuffaloRecognitionFileName))
				{
					Logger.Log(Logger.Level.Warning, $"SFace download failed ({ex.Message}); falling back to verified cached ArcFace recognition model.");
					return arcFacePath;
				}
				throw;
			}
		}

		/// <summary>
		/// Ensures <c>det_10g.onnx</c> (plus <c>genderage.onnx</c> when <paramref name="requireGenderAge"/> is
		/// true and <c>w600k_r50.onnx</c> when <paramref name="requireRecognition"/> is true) is present and
		/// verified. Whenever <c>buffalo_l.zip</c> (~288 MB) must be downloaded, all three models are extracted
		/// and verified together so enabling additional modules later never re-downloads the archive.
		/// </summary>
		public async Task EnsureBuffaloModelsPresentAsync(
			bool requireGenderAge,
			Action<string>? progressCallback,
			CancellationToken cancellationToken,
			bool requireRecognition = false)
		{
			Directory.CreateDirectory(GetModelsRootDirectory());

			bool detReady = IsVerifiedModel(GetModelPath(BuffaloDetFileName), BuffaloDetFileName);
			bool gaReady = IsVerifiedModel(GetModelPath(BuffaloGenderAgeFileName), BuffaloGenderAgeFileName);
			bool recReady = IsVerifiedModel(GetModelPath(BuffaloRecognitionFileName), BuffaloRecognitionFileName);
			if (detReady && (!requireGenderAge || gaReady) && (!requireRecognition || recReady)) return;

			var zipTemp = Path.Combine(GetModelsRootDirectory(), $"buffalo_l.{Guid.NewGuid():N}.zip.tmp");
			try
			{
				progressCallback?.Invoke(UiStrings.Get("Face_DownloadingInsightFace"));
				Logger.Log(Logger.Level.Info, $"Downloading buffalo_l.zip from {BuffaloZipUrl}");
				await DownloadToFileAsync(BuffaloZipUrl, zipTemp, pct =>
					progressCallback?.Invoke(UiStrings.Format("Face_DownloadingInsightFacePct", pct)), cancellationToken).ConfigureAwait(false);

				progressCallback?.Invoke(UiStrings.Get("Face_ExtractingModels"));
				using (var archive = ZipFile.OpenRead(zipTemp))
				{
					foreach (var entry in archive.Entries)
					{
						cancellationToken.ThrowIfCancellationRequested();
						string? modelName = null;
						if (!detReady && entry.Name.Equals(BuffaloDetFileName, StringComparison.OrdinalIgnoreCase))
							modelName = BuffaloDetFileName;
						else if (!gaReady && entry.Name.Equals(BuffaloGenderAgeFileName, StringComparison.OrdinalIgnoreCase))
							modelName = BuffaloGenderAgeFileName;
						else if (!recReady && entry.Name.Equals(BuffaloRecognitionFileName, StringComparison.OrdinalIgnoreCase))
							modelName = BuffaloRecognitionFileName;
						if (modelName == null) continue;

						var dest = GetModelPath(modelName);
						var temp = dest + ".extract.tmp";
						try
						{
							entry.ExtractToFile(temp, overwrite: true);
							CommitVerifiedFile(temp, dest, modelName);
						}
						finally
						{
							TryDelete(temp);
						}
					}
				}

				var required = new List<string>(3) { BuffaloDetFileName };
				if (requireGenderAge) required.Add(BuffaloGenderAgeFileName);
				if (requireRecognition) required.Add(BuffaloRecognitionFileName);
				foreach (var name in required)
				{
					if (!IsVerifiedModel(GetModelPath(name), name))
					{
						throw new InvalidOperationException($"'{name}' was not found in the buffalo_l archive.");
					}
				}
			}
			finally
			{
				TryDelete(zipTemp);
			}
		}

		/// <summary>Ensures a standalone model is present and verified, downloading it when needed.</summary>
		public async Task EnsureModelPresentAsync(
			string fileName,
			string downloadUrl,
			CancellationToken cancellationToken,
			Action<string>? progressCallback = null,
			string? statusLabel = null)
		{
			Directory.CreateDirectory(GetModelsRootDirectory());
			var path = GetModelPath(fileName);
			if (IsVerifiedModel(path, fileName)) return;

			var label = string.IsNullOrWhiteSpace(statusLabel) ? UiStrings.Get("Face_ModelLabelFairFace") : statusLabel;
			Logger.Log(Logger.Level.Info, $"Downloading model: {fileName} from {downloadUrl}");
			progressCallback?.Invoke(UiStrings.Format("Face_DownloadingModel", label));
			var temp = $"{path}.{Guid.NewGuid():N}.download";
			try
			{
				await DownloadToFileAsync(downloadUrl, temp, pct =>
					progressCallback?.Invoke(UiStrings.Format("Face_DownloadingModelPct", label, pct)), cancellationToken).ConfigureAwait(false);
				CommitVerifiedFile(temp, path, fileName);
			}
			finally
			{
				TryDelete(temp);
			}
		}

		private async Task DownloadToFileAsync(string url, string destination, Action<int>? percentCallback, CancellationToken cancellationToken)
		{
			using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
			response.EnsureSuccessStatusCode();
			long? total = response.Content.Headers.ContentLength;

			await using var netStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
			await using var fs = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
			var buffer = new byte[81920];
			long copied = 0;
			int lastPct = -1;
			int read;
			while ((read = await netStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
			{
				await fs.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
				copied += read;
				if (percentCallback != null && total is > 0)
				{
					int pct = (int)(copied * 100L / total.Value);
					if (pct != lastPct && pct % 5 == 0)
					{
						lastPct = pct;
						percentCallback(pct);
					}
				}
			}
		}

		private static void CommitVerifiedFile(string tempPath, string destination, string modelName)
		{
			if (!IsVerifiedModel(tempPath, modelName))
			{
				throw new InvalidDataException($"Downloaded model '{modelName}' failed integrity verification.");
			}
			File.Move(tempPath, destination, overwrite: true);
			VerifiedFiles.TryRemove(tempPath, out _);
			Logger.Log(Logger.Level.Info, $"Model ready: {modelName}");
		}

		private static void TryDelete(string path)
		{
			try
			{
				if (File.Exists(path)) File.Delete(path);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				Logger.Log(Logger.Level.Debug, $"Could not delete temporary file {path}: {ex.Message}");
			}
		}

		public void Dispose()
		{
			if (_ownsHttpClient) _httpClient.Dispose();
		}
	}
}
