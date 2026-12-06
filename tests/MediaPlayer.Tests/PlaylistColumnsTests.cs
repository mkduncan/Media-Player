using System.Collections.Generic;
using MediaPlayer;
using MediaPlayer.FaceAnalysis;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class PlaylistColumnsTests
	{
		[Fact]
		public void DefaultRow_ColumnCount_MatchesSpecs()
		{
			var file = new VideoFileInfo { Filename = "clip.mp4", Title = "Clip", VideoCodec = "h264" };
			Assert.Equal(PlaylistColumns.GetSpecs(extended: false).Count, PlaylistColumns.BuildRow(file, extended: false).Count);
		}

		[Fact]
		public void MatchesFilter_TagSyntax_FiltersVideoCodec()
		{
			var file = new VideoFileInfo { Filename = "a.mp4", VideoCodec = "hevc", AudioCodec = "aac" };
			Assert.True(PlaylistColumns.MatchesFilter(file, "codec:hevc", PlaylistFilterField.All));
			Assert.False(PlaylistColumns.MatchesFilter(file, "codec:h264", PlaylistFilterField.All));
		}

		[Fact]
		public void MatchesFilter_AllFields_FindsGenre()
		{
			var file = new VideoFileInfo { Filename = "a.mp4", Genre = "Documentary" };
			Assert.True(PlaylistColumns.MatchesFilter(file, "docu", PlaylistFilterField.All));
		}

		[Fact]
		public void MatchesFilter_ScopedField_RespectsSelection()
		{
			var file = new VideoFileInfo { Filename = "a.mp4", Title = "Nature", Artist = "BBC" };
			Assert.True(PlaylistColumns.MatchesFilter(file, "BBC", PlaylistFilterField.Artist));
			Assert.False(PlaylistColumns.MatchesFilter(file, "BBC", PlaylistFilterField.Title));
		}

		[Fact]
		public void MatchesFilter_FaceSubjectTags_FilterByGenderAgeRaceAndCompoundClauses()
		{
			var videoFemaleOnly = CreateTaggedVideo("interview.mp4",
				new ClassifiedFaceSubject
				{
					SubjectId = 1,
					AppearanceCount = 6,
					EstimatedAge = 31,
					AgeMin = 29,
					AgeMax = 33,
					Gender = "Female",
					Race = "East Asian"
				});

			var videoMixed = CreateTaggedVideo("panel.mp4",
				new ClassifiedFaceSubject
				{
					SubjectId = 1,
					AppearanceCount = 8,
					EstimatedAge = 45,
					Gender = "Male",
					Race = "White"
				},
				new ClassifiedFaceSubject
				{
					SubjectId = 2,
					AppearanceCount = 5,
					EstimatedAge = 24,
					Gender = "Female",
					Race = "Black"
				});

			// Exact gender token matching prevents "gender:male" from falsely matching "Female".
			Assert.True(PlaylistColumns.MatchesFilter(videoFemaleOnly, "gender:female", PlaylistFilterField.All));
			Assert.False(PlaylistColumns.MatchesFilter(videoFemaleOnly, "gender:male", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(videoMixed, "gender:male", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(videoMixed, "gender:f", PlaylistFilterField.All));

			// Exact age, range, and comparator filtering.
			Assert.True(PlaylistColumns.MatchesFilter(videoFemaleOnly, "age:31", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(videoFemaleOnly, "age:25-35", PlaylistFilterField.All));
			Assert.False(PlaylistColumns.MatchesFilter(videoFemaleOnly, "age:40-50", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(videoMixed, "age:>=40", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(videoMixed, "age:<25", PlaylistFilterField.All));

			// Race / ethnicity filtering (including multi-word labels).
			Assert.True(PlaylistColumns.MatchesFilter(videoFemaleOnly, "race:east asian", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(videoFemaleOnly, "ethnicity:asian", PlaylistFilterField.All));
			Assert.False(PlaylistColumns.MatchesFilter(videoFemaleOnly, "race:white", PlaylistFilterField.All));

			// Compound multi-tag AND queries (both space-separated and semicolon-separated).
			Assert.True(PlaylistColumns.MatchesFilter(videoFemaleOnly, "gender:female race:east asian age:25-35", PlaylistFilterField.All));
			Assert.False(PlaylistColumns.MatchesFilter(videoFemaleOnly, "gender:female race:white", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(videoMixed, "gender:male; race:white; age:>=40", PlaylistFilterField.All));

			// Subject and All-fields search.
			Assert.True(PlaylistColumns.MatchesFilter(videoMixed, "subject:Subject 2", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(videoFemaleOnly, "East Asian", PlaylistFilterField.All));
			Assert.True(PlaylistColumns.MatchesFilter(videoFemaleOnly, "East Asian", PlaylistFilterField.FaceSubjects));
		}

		[Fact]
		public void FaceSubjectsColumn_DisplaysCountAndSortsByUniqueSubjectCount()
		{
			var unscanned = new VideoFileInfo { Filename = "a.mp4" };
			var zero = CreateTaggedVideo("b.mp4");
			var two = CreateTaggedVideo("c.mp4",
				new ClassifiedFaceSubject { SubjectId = 1, AppearanceCount = 4, EstimatedAge = 28, Gender = "Male" },
				new ClassifiedFaceSubject { SubjectId = 2, AppearanceCount = 2, EstimatedAge = 34, Gender = "Female" });

			var colIndex = PlaylistColumns.IndexOfKey("faceSubjects", extended: false);
			Assert.True(colIndex >= 0);

			Assert.Equal(string.Empty, FaceScanMetadata.GetSubjectsDisplay(unscanned));
			Assert.Equal("0 subjects", FaceScanMetadata.GetSubjectsDisplay(zero));
			Assert.Contains("2 subjects:", FaceScanMetadata.GetSubjectsDisplay(two));

			Assert.True(PlaylistColumns.Compare(unscanned, zero, colIndex, extended: false, System.Windows.Forms.SortOrder.Ascending) < 0);
			Assert.True(PlaylistColumns.Compare(zero, two, colIndex, extended: false, System.Windows.Forms.SortOrder.Ascending) < 0);
		}

		private static VideoFileInfo CreateTaggedVideo(string filename, params ClassifiedFaceSubject[] subjects)
		{
			var metadata = new Dictionary<string, string>();
			FaceScanMetadata.ApplyScanResult(
				metadata,
				"filehash-" + filename,
				new FaceScanOptions(EstimateAgeGender: true, EstimateRace: true),
				new VideoFaceScanResult { SampledFrameCount = 10, TotalDetections = subjects.Length, Subjects = subjects });
			return new VideoFileInfo { Filename = filename, Metadata = metadata };
		}
	}
}
