using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;
using Xunit;

namespace MediaPlayer.Tests
{
	[Collection("DiskDatabase")]
	public sealed class FaceSubjectTrackingAndRegistryTests
	{
		private static float[] MakeBasis(int axis, int dims = 16)
		{
			var v = new float[dims];
			v[axis % dims] = 1.0f;
			return v;
		}

		private static float[] Perturb(float[] basis, float eps, int axis2)
		{
			var v = (float[])basis.Clone();
			v[axis2 % v.Length] += eps;
			return FaceAligner.NormalizeL2(v);
		}

		// ----------------------------------------------------------------
		// ShotBoundaryDetector & ByteTrack-style Tracklet Builder
		// ----------------------------------------------------------------

		[Fact]
		public void ShotBoundaryDetector_SplitsShotsOnVisualCutsAndLongTimeGaps()
		{
			using var blue = new Bitmap(64, 36, PixelFormat.Format32bppArgb);
			using var red = new Bitmap(64, 36, PixelFormat.Format32bppArgb);
			using (var g = Graphics.FromImage(blue)) g.Clear(Color.FromArgb(20, 40, 210));
			using (var g = Graphics.FromImage(red)) g.Clear(Color.FromArgb(220, 30, 30));

			var sigB = FrameVisualSignature.Compute(blue);
			var sigR = FrameVisualSignature.Compute(red);

			var shots = ShotBoundaryDetector.DetectShots(
				new[] { sigB, sigB, sigR, sigR, sigR },
				new long[] { 0, 500, 1000, 1500, 20_000 }); // frame 2 = color cut, frame 4 = 18.5s gap

			Assert.Equal(new[] { 0, 0, 1, 1, 2 }, shots);
		}

		[Fact]
		public void TrackletBuilder_RecoversLowConfidenceBlurryFrameWithinShotAndNeverBridgesShots()
		{
			var emb = MakeBasis(0);
			var obs = new List<FaceObservation>
			{
				// Shot 0: crisp frame 0, then blurry low-conf frame 1 at overlapping box (ByteTrack Stage 2 recovery)
				new() { FrameIndex = 0, ShotId = 0, TimestampMs = 0, Confidence = 0.94f, QualityScore = 0.90f, Box = new FaceBox(100, 100, 80, 90, 0.94f), Embedding = emb },
				new() { FrameIndex = 1, ShotId = 0, TimestampMs = 500, Confidence = 0.55f, QualityScore = 0.20f, IsGoodForAttributes = false, Box = new FaceBox(104, 102, 80, 90, 0.55f), Embedding = Perturb(emb, 0.35f, 1) },
				// Shot 1: same person after camera cut -> must start a distinct tracklet (then clustered across shots later)
				new() { FrameIndex = 2, ShotId = 1, TimestampMs = 1500, Confidence = 0.93f, QualityScore = 0.88f, Box = new FaceBox(102, 100, 80, 90, 0.93f), Embedding = Perturb(emb, 0.04f, 2) }
			};

			var tracklets = FaceTrackletBuilder.BuildTracklets(obs);

			Assert.Equal(2, tracklets.Count);
			Assert.Equal(0, tracklets[0].ShotId);
			Assert.Equal(2, tracklets[0].Members.Count); // Recovered blurry frame 1!
			Assert.Equal(1, tracklets[1].ShotId);
			Assert.Single(tracklets[1].Members);

			// Agglomerative clustering across shots merges both tracklets into 1 unique subject.
			var subjects = FaceSubjectClusterer.Cluster(obs);
			Assert.Single(subjects);
			Assert.Equal(3, subjects[0].AppearanceCount);
		}

		[Fact]
		public void Cluster_OrdersSubjectsByScreenTimeDescendingThenFirstAppearanceAndFiltersLowQualityAttributes()
		{
			var embShortEarly = MakeBasis(0);
			var embLongLate = MakeBasis(1);

			var obs = new List<FaceObservation>
			{
				// Subject A appears once at t=0 (short screen time)
				new() { FrameIndex = 0, ShotId = 0, TimestampMs = 0, Confidence = 0.95f, QualityScore = 0.90f, Embedding = embShortEarly, EstimatedAge = 50, Gender = "Male", Race = "White" },
				// Subject B appears later across 4 frames (longer screen time), with 1 low-quality outlier frame excluded from attributes
				new() { FrameIndex = 1, ShotId = 1, TimestampMs = 2000, Confidence = 0.92f, QualityScore = 0.88f, IsGoodForAttributes = true, Embedding = embLongLate, EstimatedAge = 28, Gender = "Female", Race = "East Asian" },
				new() { FrameIndex = 2, ShotId = 1, TimestampMs = 3000, Confidence = 0.91f, QualityScore = 0.85f, IsGoodForAttributes = true, Embedding = Perturb(embLongLate, 0.03f, 2), EstimatedAge = 30, Gender = "Female", Race = "East Asian" },
				new() { FrameIndex = 3, ShotId = 1, TimestampMs = 4000, Confidence = 0.60f, QualityScore = 0.18f, IsGoodForAttributes = false, Embedding = Perturb(embLongLate, 0.06f, 3), EstimatedAge = 70, Gender = "Male", Race = "Black" },
				new() { FrameIndex = 4, ShotId = 1, TimestampMs = 5000, Confidence = 0.90f, QualityScore = 0.86f, IsGoodForAttributes = true, Embedding = Perturb(embLongLate, 0.04f, 4), EstimatedAge = 29, Gender = "Female", Race = "East Asian" }
			};

			var subjects = FaceSubjectClusterer.Cluster(obs);

			Assert.Equal(2, subjects.Count);
			// Longer screen time comes first even though it first appeared later.
			Assert.Equal(1, subjects[0].SubjectId);
			Assert.Equal(4, subjects[0].AppearanceCount);
			Assert.True(subjects[0].ScreenTimeMs > subjects[1].ScreenTimeMs);
			// Low-quality outlier (Age=70, Male, Black) must not pollute age min/max or attributes!
			Assert.Equal(29, subjects[0].EstimatedAge);
			Assert.Equal(28, subjects[0].AgeMin);
			Assert.Equal(30, subjects[0].AgeMax);
			Assert.Equal("Female", subjects[0].Gender);
			Assert.Equal("East Asian", subjects[0].Race);
		}

		// ----------------------------------------------------------------
		// Persistent Subject Registry, Scoping, Rename/Merge, & Clear Face Data
		// ----------------------------------------------------------------

		[Fact]
		public async Task SubjectRegistry_ScopedPerVideoByDefault_OptInLinksAcrossVideos_PreservesRenameAndMergeAcrossRescan()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_subj_reg_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var dbPath = Path.Combine(tempDir, "playlist.db");
			try
			{
				using var db = new PlaylistDatabase(dbPath);
				var embAlice = MakeBasis(0);
				var embBob = MakeBasis(1);

				var video1Subjects = new[]
				{
					new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 4, ScreenTimeMs = 4000, CentroidEmbedding = embAlice, EstimatedAge = 32, Gender = "Female", Race = "White" },
					new ClassifiedFaceSubject { SubjectId = 2, AppearanceCount = 2, ScreenTimeMs = 2000, CentroidEmbedding = embBob, EstimatedAge = 41, Gender = "Male", Race = "Black" }
				};

				// 1. Default per-video scoping: video1 and video2 get distinct subject keys even for identical embedding.
				var saved1 = await db.ResolveAndSaveVideoSubjectsAsync(@"C:\Videos\v1.mp4", video1Subjects, linkAcrossVideos: false);
				var saved2Isolated = await db.ResolveAndSaveVideoSubjectsAsync(
					@"C:\Videos\v2.mp4",
					new[] { new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 3, ScreenTimeMs = 3000, CentroidEmbedding = embAlice } },
					linkAcrossVideos: false);

				Assert.NotEqual(saved1[0].SubjectKey, saved2Isolated[0].SubjectKey);

				// 2. Rename Subject 1 in v1 -> "Alice", then re-scan v1 with slightly perturbed embedding -> name survives!
				var renamedPaths = await db.RenameFaceSubjectAsync(saved1[0].SubjectKey!, "Alice");
				Assert.Contains(@"C:\Videos\v1.mp4", renamedPaths);

				var rescanned1 = await db.ResolveAndSaveVideoSubjectsAsync(
					@"C:\Videos\v1.mp4",
					new[] { new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 5, ScreenTimeMs = 5000, CentroidEmbedding = Perturb(embAlice, 0.05f, 3) } },
					linkAcrossVideos: false);
				Assert.Equal("Alice", rescanned1[0].DisplayName);
				Assert.Equal(saved1[0].SubjectKey, rescanned1[0].SubjectKey);

				// 3. Opt-in cross-video linking links v3 (Alice) directly to Alice's canonical subject!
				var saved3Linked = await db.ResolveAndSaveVideoSubjectsAsync(
					@"C:\Videos\v3.mp4",
					new[] { new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 2, ScreenTimeMs = 2000, CentroidEmbedding = Perturb(embAlice, 0.04f, 4) } },
					linkAcrossVideos: true);
				Assert.Equal(saved1[0].SubjectKey, saved3Linked[0].SubjectKey);
				Assert.Equal("Alice", saved3Linked[0].DisplayName);

				// 4. Merge v2's isolated subject into Alice -> active subjects count drops and v2 points to Alice.
				var mergedPaths = await db.MergeFaceSubjectsAsync(saved1[0].SubjectKey!, new[] { saved2Isolated[0].SubjectKey! });
				Assert.Contains(@"C:\Videos\v2.mp4", mergedPaths);
				var allActive = await db.GetAllFaceSubjectsAsync();
				Assert.DoesNotContain(allActive, s => s.SubjectKey == saved2Isolated[0].SubjectKey);
				var alice = Assert.Single(allActive, s => s.DisplayName == "Alice");
				Assert.Equal(3, alice.VideoCount);

				// 5. ClearAllFaceDataAsync wipes subjects, links, and face_* tags while preserving non-face tags.
				var fileInfo = new VideoFileInfo
				{
					FilePath = @"C:\Videos\v1.mp4",
					Filename = "v1.mp4",
					Directory = @"C:\Videos",
					DurationMs = 10_000,
					Metadata = new Dictionary<string, string>
					{
						["encoder"] = "Lavf",
						[FaceScanMetadata.ScanHashKey] = "abc123",
						[FaceScanMetadata.SubjectsCountKey] = "1",
						[FaceScanMetadata.SubjectsSummaryKey] = "Alice (Age 32, Female)"
					}
				};
				await db.UpsertFileAsync(fileInfo);

				int cleanedRows = await db.ClearAllFaceDataAsync();
				Assert.Equal(1, cleanedRows);
				Assert.Empty(await db.GetAllFaceSubjectsAsync());

				var afterClear = await db.GetFileAsync(@"C:\Videos\v1.mp4");
				Assert.NotNull(afterClear);
				Assert.Equal("Lavf", afterClear!.Metadata["encoder"]);
				Assert.DoesNotContain(afterClear.Metadata.Keys, FaceScanMetadata.IsFaceMetadataKey);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public async Task PersistentDiskDatabase_ClearFaceMetadata_StripsFaceTagsAndKeepsContainerMetadata()
		{
			var tempDir = Path.Combine(Path.GetTempPath(), $"mp_disk_clear_{Guid.NewGuid():N}");
			Directory.CreateDirectory(tempDir);
			var dbPath = Path.Combine(tempDir, "cache.db");
			try
			{
				using var db = PersistentDiskDatabase.CreateIsolatedForTests(dbPath, tempDir);
				var clipPath = Path.Combine(tempDir, "clip.mp4");
				File.WriteAllBytes(clipPath, new byte[16]);
				var clipInfo = new FileInfo(clipPath);
				var entry = new VideoFileInfo
				{
					FilePath = clipPath,
					Filename = "clip.mp4",
					Directory = tempDir,
					FileSize = clipInfo.Length,
					LastModified = clipInfo.LastWriteTimeUtc,
					DurationMs = 5000,
					Metadata = new Dictionary<string, string>
					{
						["title"] = "Keep Me",
						[FaceScanMetadata.ScanHashKey] = "deadbeef",
						[FaceScanMetadata.GendersKey] = "Female"
					}
				};
				await db.UpsertFileAsync(entry);

				int cleaned = await db.ClearFaceMetadataAsync();
				Assert.Equal(1, cleaned);

				var loaded = await db.GetCachedFileAsync(entry.FilePath);
				Assert.NotNull(loaded);
				Assert.Equal("Keep Me", loaded!.Metadata["title"]);
				Assert.DoesNotContain(loaded.Metadata.Keys, FaceScanMetadata.IsFaceMetadataKey);
			}
			finally
			{
				try { Directory.Delete(tempDir, recursive: true); } catch { }
			}
		}

		[Fact]
		public void ManageFaceSubjectsForm_ExposesAccessibleNamesAndLoadsSubjectsOnStaThread()
		{
			StaTestHelper.Run(() =>
			{
				var tempDir = Path.Combine(Path.GetTempPath(), $"mp_manage_ui_{Guid.NewGuid():N}");
				Directory.CreateDirectory(tempDir);
				try
				{
					using var db = new PlaylistDatabase(Path.Combine(tempDir, "playlist.db"));
					db.ResolveAndSaveVideoSubjectsAsync(
						@"C:\Videos\sample.mp4",
						new[] { new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 3, ScreenTimeMs = 3000, CentroidEmbedding = MakeBasis(0), Gender = "Female" } },
						linkAcrossVideos: false).GetAwaiter().GetResult();

					using var form = new ManageFaceSubjectsForm(db);
					form.ReloadSubjectsAsync().GetAwaiter().GetResult();

					Assert.False(string.IsNullOrWhiteSpace(form.AccessibleName));
					Assert.False(string.IsNullOrWhiteSpace(form.SubjectsListView.AccessibleName));
					Assert.False(string.IsNullOrWhiteSpace(form.RenameTextBox.AccessibleName));
					Assert.False(string.IsNullOrWhiteSpace(form.RenameButton.AccessibleName));
					Assert.False(string.IsNullOrWhiteSpace(form.MergeButton.AccessibleName));
					Assert.False(string.IsNullOrWhiteSpace(form.CloseButton.AccessibleName));
					Assert.Single(form.SubjectsListView.Items);
				}
				finally
				{
					try { Directory.Delete(tempDir, recursive: true); } catch { }
				}
			});
		}
	}
}
