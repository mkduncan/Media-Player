using System.Collections.Generic;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class PlaylistPathIndexTests
	{
		[Fact]
		public void Rebuild_MapsPathsToIndices()
		{
			var playlist = new List<VideoFileInfo>
			{
				new() { FilePath = @"C:\a.mp4" },
				new() { FilePath = @"C:\b.mkv" }
			};
			var index = new Dictionary<string, int>(System.StringComparer.OrdinalIgnoreCase);

			PlaylistPathIndex.Rebuild(playlist, index);

			Assert.True(PlaylistPathIndex.TryGetIndex(index, @"C:\a.mp4", out var aIndex));
			Assert.Equal(0, aIndex);
			Assert.True(PlaylistPathIndex.TryGetIndex(index, @"c:\b.mkv", out var bIndex));
			Assert.Equal(1, bIndex);
		}

		[Fact]
		public void RemovePath_DropsEntry()
		{
			var index = new Dictionary<string, int>(System.StringComparer.OrdinalIgnoreCase)
			{
				[@"C:\a.mp4"] = 0
			};

			PlaylistPathIndex.RemovePath(index, @"c:\a.mp4");

			Assert.False(PlaylistPathIndex.TryGetIndex(index, @"C:\a.mp4", out _));
		}

		[Fact]
		public void SetIndex_AddsOrUpdatesEntry()
		{
			var index = new Dictionary<string, int>();

			PlaylistPathIndex.SetIndex(index, @"C:\x.webm", 3);
			PlaylistPathIndex.SetIndex(index, @"C:\x.webm", 5);

			Assert.True(PlaylistPathIndex.TryGetIndex(index, @"C:\x.webm", out var idx));
			Assert.Equal(5, idx);
		}
	}
}
