using System;
using System.Collections.Generic;
using System.Linq;
using MediaPlayer.FaceAnalysis;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class FaceSyntheticEdgeCaseTests
	{
		[Fact]
		public void Cluster_ZeroFaces_ReturnsEmptySubjectList()
		{
			var subjects = FaceSubjectClusterer.Cluster(Array.Empty<FaceObservation>());
			Assert.Empty(subjects);
		}

		[Fact]
		public void Cluster_SingleFaceSingleFrame_ReturnsOneSubjectWithMetadata()
		{
			var obs = new FaceObservation
			{
				FrameIndex = 0,
				ShotId = 0,
				TimestampMs = 2500,
				Confidence = 0.94f,
				QualityScore = 0.85f,
				IsGoodForAttributes = true,
				Box = new FaceBox(100, 80, 120, 140, 0.94f),
				Embedding = MakeUnitBasis(0),
				EstimatedAge = 34,
				Gender = "Female",
				Race = "East Asian"
			};

			var subjects = FaceSubjectClusterer.Cluster(new[] { obs });
			var subject = Assert.Single(subjects);
			Assert.Equal(1, subject.SubjectId);
			Assert.Equal(1, subject.AppearanceCount);
			Assert.Equal(2500, subject.FirstSeenMs);
			Assert.Equal(2500, subject.LastSeenMs);
			Assert.Equal(34, subject.EstimatedAge);
			Assert.Equal("Female", subject.Gender);
			Assert.Equal("East Asian", subject.Race);
		}

		[Fact]
		public void Cluster_IdenticalTwinsInSameFrameAndSeparatePositions_StayDistinctSubjects()
		{
			// Two physical people with identical embeddings appearing together in Frame 0, then in separate boxes
			// on Frames 1 and 2 of the same shot — same-frame cannot-link and spatial tracklets keep them separate.
			var twinEmbedding = MakeUnitBasis(0);
			var leftBox = new FaceBox(40, 100, 110, 130, 0.95f);
			var rightBox = new FaceBox(420, 100, 110, 130, 0.94f);

			var observations = new List<FaceObservation>
			{
				// Frame 0: both twins visible simultaneously
				MakeObs(frame: 0, shot: 0, tsMs: 0, box: leftBox, emb: twinEmbedding, age: 27, gender: "Male", race: "White"),
				MakeObs(frame: 0, shot: 0, tsMs: 0, box: rightBox, emb: twinEmbedding, age: 27, gender: "Male", race: "White"),
				// Frame 1: left twin stays on left
				MakeObs(frame: 1, shot: 0, tsMs: 1000, box: leftBox, emb: twinEmbedding, age: 28, gender: "Male", race: "White"),
				// Frame 2: right twin stays on right
				MakeObs(frame: 2, shot: 0, tsMs: 2000, box: rightBox, emb: twinEmbedding, age: 26, gender: "Male", race: "White")
			};

			var subjects = FaceSubjectClusterer.Cluster(observations);

			Assert.Equal(2, subjects.Count);
			Assert.All(subjects, s => Assert.Equal(2, s.AppearanceCount));
		}

		[Fact]
		public void Cluster_LongOcclusionGapAcrossManyShots_ReassociatesSameSubject()
		{
			// Subject A appears in Shot 0 (0-4s), disappears for 60 seconds across 4 unrelated cutaway shots
			// featuring Subject B, then reappears in Shot 5 (64-68s) with moderate pose drift (cos ~0.78).
			var embA = MakeUnitBasis(0);
			var embADrifted = Perturb(embA, 0.25f, seed: 11);
			var embB = MakeUnitBasis(1);

			var observations = new List<FaceObservation>
			{
				MakeObs(0, shot: 0, tsMs: 1000, new FaceBox(120, 90, 110, 130, 0.95f), embA, 35, "Female", "Black"),
				MakeObs(1, shot: 0, tsMs: 3000, new FaceBox(124, 92, 110, 130, 0.93f), Perturb(embA, 0.06f, 2), 36, "Female", "Black"),
				// Long occlusion: 60 seconds of Subject B across Shots 1..4
				MakeObs(2, shot: 1, tsMs: 15_000, new FaceBox(200, 80, 120, 140, 0.92f), embB, 51, "Male", "Indian"),
				MakeObs(3, shot: 2, tsMs: 30_000, new FaceBox(210, 82, 120, 140, 0.91f), Perturb(embB, 0.04f, 3), 50, "Male", "Indian"),
				MakeObs(4, shot: 3, tsMs: 45_000, new FaceBox(195, 85, 120, 140, 0.94f), Perturb(embB, 0.05f, 4), 52, "Male", "Indian"),
				// Subject A returns in Shot 5 after a 61-second gap
				MakeObs(5, shot: 5, tsMs: 64_000, new FaceBox(300, 100, 105, 125, 0.90f), embADrifted, 34, "Female", "Black"),
				MakeObs(6, shot: 5, tsMs: 66_000, new FaceBox(304, 102, 105, 125, 0.91f), Perturb(embA, 0.08f, 5), 35, "Female", "Black")
			};

			var subjects = FaceSubjectClusterer.Cluster(observations);

			Assert.Equal(2, subjects.Count);
			var subjectA = Assert.Single(subjects, s => s.Gender == "Female");
			var subjectB = Assert.Single(subjects, s => s.Gender == "Male");
			Assert.Equal(4, subjectA.AppearanceCount);
			Assert.Equal(1000, subjectA.FirstSeenMs);
			Assert.Equal(66_000, subjectA.LastSeenMs);
			Assert.Equal(3, subjectB.AppearanceCount);
		}

		[Fact]
		public void Cluster_ManyPeopleFifteenSubjects_RecoversAllFifteenOrderedByScreenTime()
		{
			const int personCount = 15;
			var observations = new List<FaceObservation>();
			int frameIdx = 0;

			// Person p appears (p + 1) times across distinct shots so screen time strictly increases with p.
			for (int p = 0; p < personCount; p++)
			{
				var baseEmb = MakeUnitBasis(p, dim: 32);
				int appearances = p + 1;
				for (int a = 0; a < appearances; a++)
				{
					long tsMs = (frameIdx + 1) * 1000L;
					observations.Add(MakeObs(
						frame: frameIdx,
						shot: p,
						tsMs: tsMs,
						box: new FaceBox(60 + (p % 5) * 90, 80, 70, 90, 0.92f),
						emb: Perturb(baseEmb, 0.03f, seed: p * 100 + a),
						age: 20 + p * 2,
						gender: p % 2 == 0 ? "Female" : "Male",
						race: FaceModelLabelSet.FairFace.RaceLabels[p % FaceModelLabelSet.FairFace.RaceLabels.Count]));
					frameIdx++;
				}
			}

			var subjects = FaceSubjectClusterer.Cluster(observations);

			Assert.Equal(personCount, subjects.Count);
			// Subject 1 must be the person with the most screen time / appearances (person 14 -> 15 appearances).
			Assert.Equal(15, subjects[0].AppearanceCount);
			Assert.Equal(1, subjects[^1].AppearanceCount);
			for (int i = 1; i < subjects.Count; i++)
			{
				Assert.True(subjects[i - 1].ScreenTimeMs >= subjects[i].ScreenTimeMs,
					$"Subjects must be stably ordered by screen time descending (idx {i - 1}: {subjects[i - 1].ScreenTimeMs}ms < idx {i}: {subjects[i].ScreenTimeMs}ms).");
			}
		}

		private static FaceObservation MakeObs(
			int frame,
			int shot,
			long tsMs,
			FaceBox box,
			float[] emb,
			int? age,
			string? gender,
			string? race) => new()
		{
			FrameIndex = frame,
			ShotId = shot,
			TimestampMs = tsMs,
			Confidence = box.Score,
			QualityScore = 0.85f,
			IsGoodForAttributes = true,
			Box = box,
			Embedding = emb,
			EstimatedAge = age,
			Gender = gender,
			Race = race
		};

		private static float[] MakeUnitBasis(int axis, int dim = 16)
		{
			var v = new float[dim];
			v[axis % dim] = 1f;
			return v;
		}

		private static float[] Perturb(float[] basis, float noiseScale, int seed)
		{
			var rng = new Random(seed);
			var v = new float[basis.Length];
			for (int i = 0; i < v.Length; i++)
			{
				v[i] = basis[i] + ((float)rng.NextDouble() * 2f - 1f) * noiseScale;
			}
			return FaceAligner.NormalizeL2(v);
		}
	}
}
