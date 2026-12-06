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
	}

	/// <summary>
	/// Helpers for serializing L2-normalized embeddings to SQLite BLOBs and matching/merging
	/// subjects across re-scans and (when opted in) across multiple videos.
	/// </summary>
	public static class FaceSubjectRegistry
	{
		/// <summary>Minimum cosine similarity to re-link a subject across a re-scan of the same video.</summary>
		public const float SameVideoRelinkCosineThreshold = 0.50f;

		/// <summary>Stricter cosine similarity required when linking subjects across different videos (opt-in).</summary>
		public const float CrossVideoLinkCosineThreshold = 0.56f;

		public static string CreateVideoScopedKey(string filePath, int localSubjectId)
		{
			var normalized = (filePath ?? string.Empty).Trim().ToLowerInvariant();
			var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..12];
			return $"vid:{hash}:{localSubjectId}";
		}

		public static byte[] SerializeEmbedding(float[]? embedding)
		{
			if (embedding == null || embedding.Length == 0)
			{
				return Array.Empty<byte>();
			}

			var bytes = new byte[embedding.Length * sizeof(float)];
			Buffer.BlockCopy(embedding, 0, bytes, 0, bytes.Length);
			return bytes;
		}

		public static float[] DeserializeEmbedding(byte[]? bytes)
		{
			if (bytes == null || bytes.Length == 0 || bytes.Length % sizeof(float) != 0)
			{
				return Array.Empty<float>();
			}

			var floats = new float[bytes.Length / sizeof(float)];
			MemoryMarshal.Cast<byte, float>(bytes).CopyTo(floats);
			return floats;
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
