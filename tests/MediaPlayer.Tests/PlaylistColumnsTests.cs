using MediaPlayer;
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
	}
}
