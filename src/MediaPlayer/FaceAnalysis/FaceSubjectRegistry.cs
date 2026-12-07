using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MediaPlayer.FaceAnalysis
{
	/// <summary>Persistent face subject record stored in <see cref="PlaylistDatabase"/>.</summary>
	public sealed class StoredFaceSubject
	{
		public string SubjectKey { get; init; } = string.Empty;
		public string DisplayName { get; init; } = string.Empty;
		public string? MergedIntoKey { get; init; }
		public float[] Embedding { get; init; } = Array.Empty<float>();
		public int SampleCount { get; init; }
		public bool IsUserEdited { get; init; }
		public int VideoCount { get; init; }
		public int TotalAppearances { get; init; }
		public long TotalScreenTimeMs { get; init; }
		public string SampleVideoName { get; init; } = string.Empty;
		public string AttributesSummary { get; init; } = string.Empty;

		public string EffectiveName => string.IsNullOrWhiteSpace(DisplayName) ? SubjectKey : DisplayName.Trim();
	}

	/// <summary>Per-video link between a local clustered subject ID and a canonical <see cref="StoredFaceSubject"/>.</summary>
	public sealed class VideoFaceSubjectRecord
	{
		public string FilePath { get; init; } = string.Empty;
		public int LocalSubjectId { get; init; }
		public string SubjectKey { get; init; } = string.Empty;
		public string DisplayName { get; init; } = string.Empty;
		public float[] Embedding { get; init; } = Array.Empty<float>();
		public int AppearanceCount { get; init; }
		public long ScreenTimeMs { get; init; }
		public long FirstSeenMs { get; init; }
		public long LastSeenMs { get; init; }
		public int? EstimatedAge { get; init; }
		public int? AgeMin { get; init; }
		public int? AgeMax { get; init; }
		public string? AgeBucket { get; init; }
		public float AgeConfidence { get; init; }
		public bool AgeUncertain { get; init; }
		public string? Gender { get; init; }
		public float GenderConfidence { get; init; }
		public bool GenderUncertain { get; init; }
		public string? Race { get; init; }
		public float RaceConfidence { get; init; }
		public bool RaceUncertain { get; init; }
		public bool HasStructuredAttributes =>
			EstimatedAge.HasValue || AgeUncertain ||
			!string.IsNullOrWhiteSpace(Gender) || GenderUncertain ||
			!string.IsNullOrWhiteSpace(Race) || RaceUncertain;

		public ClassifiedFaceSubject ToClassifiedSubject() => new()
		{
			SubjectId = LocalSubjectId,
			SubjectKey = SubjectKey,
			DisplayName = string.IsNullOrWhiteSpace(DisplayName) ? null : DisplayName,
			AppearanceCount = AppearanceCount,
			ScreenTimeMs = ScreenTimeMs,
			FirstSeenMs = FirstSeenMs,
			LastSeenMs = LastSeenMs,
			CentroidEmbedding = Embedding,
			EstimatedAge = EstimatedAge,
			AgeMin = AgeMin,
			AgeMax = AgeMax,
			AgeBucket = AgeBucket,
			AgeConfidence = AgeConfidence,
			AgeUncertain = AgeUncertain,
			Gender = Gender,
			GenderConfidence = GenderConfidence,
			GenderUncertain = GenderUncertain,
			Race = Race,
			RaceConfidence = RaceConfidence,
			RaceUncertain = RaceUncertain
		};
	}

	/// <summary>
	/// Helpers for serializing L2-normalized embeddings to SQLite BLOBs (encrypted at rest using
	/// Windows DPAPI scoped to the current user, with transparent read support for legacy plaintext
	/// v1.0-v1.2 blobs) and matching/merging subjects across re-scans and across videos.
	/// </summary>
	public static class FaceSubjectRegistry
	{
		/// <summary>Minimum cosine similarity to re-link a subject across a re-scan of the same video.</summary>
		public const float SameVideoRelinkCosineThreshold = 0.50f;

		/// <summary>Stricter cosine similarity required when linking subjects across different videos (opt-in).</summary>
		public const float CrossVideoLinkCosineThreshold = 0.56f;

		private static readonly byte[] DpapiMagic = { (byte)'M', (byte)'P', (byte)'D', (byte)'P', 1, 0, 0, 0 };
		private const uint CryptProtectUiForbidden = 0x1;

		[StructLayout(LayoutKind.Sequential)]
		private struct DataBlob
		{
			public int CbData;
			public nint PbData;
		}

		[DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool CryptProtectData(
			ref DataBlob pDataIn,
			string? szDataDescr,
			nint pOptionalEntropy,
			nint pvReserved,
			nint pPromptStruct,
			uint dwFlags,
			out DataBlob pDataOut);

		[DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
		[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
		[return: MarshalAs(UnmanagedType.Bool)]
		private static extern bool CryptUnprotectData(
			ref DataBlob pDataIn,
			nint ppszDataDescr,
			nint pOptionalEntropy,
			nint pvReserved,
			nint pPromptStruct,
			uint dwFlags,
			out DataBlob pDataOut);

		[DllImport("kernel32.dll", SetLastError = true)]
		[DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
		private static extern nint LocalFree(nint hMem);

		public static string CreateVideoScopedKey(string filePath, int localSubjectId)
		{
			var normalized = (filePath ?? string.Empty).Trim().ToLowerInvariant();
			var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..12];
			return $"vid:{hash}:{localSubjectId}";
		}

		/// <summary>Creates a fresh collision-free video-scoped key when an ordinal key already belongs to another identity.</summary>
		public static string CreateUniqueVideoScopedKey(string filePath)
		{
			var normalized = (filePath ?? string.Empty).Trim().ToLowerInvariant();
			var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..12];
			return $"vid:{hash}:{Guid.NewGuid():N}"[..25];
		}

		public static bool IsProtectedEmbeddingBlob(byte[]? bytes) =>
			bytes != null &&
			bytes.Length > DpapiMagic.Length &&
			bytes.AsSpan(0, DpapiMagic.Length).SequenceEqual(DpapiMagic);

		public static byte[] SerializeEmbedding(float[]? embedding) =>
			SerializeEmbedding(embedding, protectWithDpapi: true);

		internal static byte[] SerializeEmbedding(float[]? embedding, bool protectWithDpapi)
		{
			if (embedding == null || embedding.Length == 0)
			{
				return Array.Empty<byte>();
			}

			var raw = new byte[embedding.Length * sizeof(float)];
			Buffer.BlockCopy(embedding, 0, raw, 0, raw.Length);
			if (!protectWithDpapi || !OperatingSystem.IsWindows())
			{
				return raw;
			}

			var encrypted = ProtectCurrentUserBytes(raw);
			var wrapped = new byte[DpapiMagic.Length + encrypted.Length];
			Buffer.BlockCopy(DpapiMagic, 0, wrapped, 0, DpapiMagic.Length);
			Buffer.BlockCopy(encrypted, 0, wrapped, DpapiMagic.Length, encrypted.Length);
			return wrapped;
		}

		public static float[] DeserializeEmbedding(byte[]? bytes)
		{
			if (bytes == null || bytes.Length == 0)
			{
				return Array.Empty<float>();
			}

			byte[] plain;
			if (IsProtectedEmbeddingBlob(bytes))
			{
				if (!OperatingSystem.IsWindows())
				{
					return Array.Empty<float>();
				}

				var payload = new byte[bytes.Length - DpapiMagic.Length];
				Buffer.BlockCopy(bytes, DpapiMagic.Length, payload, 0, payload.Length);
				plain = UnprotectCurrentUserBytes(payload);
			}
			else
			{
				// Backward compatibility with legacy v1.0-v1.2 plaintext little-endian float32 blobs.
				plain = bytes;
			}

			if (plain.Length == 0 || plain.Length % sizeof(float) != 0)
			{
				return Array.Empty<float>();
			}

			var floats = new float[plain.Length / sizeof(float)];
			MemoryMarshal.Cast<byte, float>(plain).CopyTo(floats);
			return floats;
		}

		private static byte[] ProtectCurrentUserBytes(byte[] plain)
		{
			var handle = GCHandle.Alloc(plain, GCHandleType.Pinned);
			DataBlob outBlob = default;
			try
			{
				var inBlob = new DataBlob { CbData = plain.Length, PbData = handle.AddrOfPinnedObject() };
				if (!CryptProtectData(ref inBlob, "MediaPlayer.FaceEmbedding", 0, 0, 0, CryptProtectUiForbidden, out outBlob))
				{
					throw new CryptographicException(Marshal.GetLastWin32Error());
				}

				var result = new byte[outBlob.CbData];
				Marshal.Copy(outBlob.PbData, result, 0, outBlob.CbData);
				return result;
			}
			finally
			{
				handle.Free();
				if (outBlob.PbData != 0) LocalFree(outBlob.PbData);
			}
		}

		private static byte[] UnprotectCurrentUserBytes(byte[] cipher)
		{
			var handle = GCHandle.Alloc(cipher, GCHandleType.Pinned);
			DataBlob outBlob = default;
			try
			{
				var inBlob = new DataBlob { CbData = cipher.Length, PbData = handle.AddrOfPinnedObject() };
				if (!CryptUnprotectData(ref inBlob, 0, 0, 0, 0, CryptProtectUiForbidden, out outBlob))
				{
					Logger.Log(Logger.Level.Warning, $"Failed to decrypt stored face embedding (Win32 error {Marshal.GetLastWin32Error()}).");
					return Array.Empty<byte>();
				}

				var result = new byte[outBlob.CbData];
				Marshal.Copy(outBlob.PbData, result, 0, outBlob.CbData);
				return result;
			}
			finally
			{
				handle.Free();
				if (outBlob.PbData != 0) LocalFree(outBlob.PbData);
			}
		}

		/// <summary>Follows <see cref="StoredFaceSubject.MergedIntoKey"/> pointers with cycle protection.</summary>
		public static string ResolveCanonicalKey(
			string subjectKey,
			IReadOnlyDictionary<string, StoredFaceSubject> allSubjects)
		{
			var current = subjectKey;
			var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			while (visited.Add(current) &&
				allSubjects.TryGetValue(current, out var record) &&
				!string.IsNullOrWhiteSpace(record.MergedIntoKey))
			{
				current = record.MergedIntoKey!;
			}

			return current;
		}

		/// <summary>Blends two L2-normalized embeddings weighted by their sample counts and re-normalizes.</summary>
		public static float[] BlendEmbeddings(float[] a, int weightA, float[] b, int weightB)
		{
			if (a.Length == 0) return b.Length > 0 ? (float[])b.Clone() : Array.Empty<float>();
			if (b.Length == 0 || a.Length != b.Length) return (float[])a.Clone();

			double wa = Math.Max(1, weightA);
			double wb = Math.Max(1, weightB);
			var merged = new float[a.Length];
			double normSq = 0.0;
			for (int i = 0; i < a.Length; i++)
			{
				double v = (a[i] * wa) + (b[i] * wb);
				merged[i] = (float)v;
				normSq += v * v;
			}

			if (normSq > 1e-12)
			{
				float inv = (float)(1.0 / Math.Sqrt(normSq));
				for (int i = 0; i < merged.Length; i++) merged[i] *= inv;
			}

			return merged;
		}
	}
}
