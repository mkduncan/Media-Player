using System.Windows.Forms;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class PlaylistSortStackTests
	{
		[Fact]
		public void Compare_UsesSecondaryKeyOnTie()
		{
			var stack = new PlaylistSortStack();
			stack.SetLevel(1, "artist", SortOrder.Ascending);
			stack.SetLevel(2, "album", SortOrder.Ascending);

			var a = new VideoFileInfo { Artist = "Same", Album = "A" };
			var b = new VideoFileInfo { Artist = "Same", Album = "B" };

			Assert.True(stack.Compare(a, b, extended: false) < 0);
		}

		[Fact]
		public void Apply_IsStableForEqualKeys()
		{
			var stack = new PlaylistSortStack();
			stack.SetLevel(1, "duration", SortOrder.Descending);
			var first = new VideoFileInfo { Filename = "first", DurationMs = 1000 };
			var second = new VideoFileInfo { Filename = "second", DurationMs = 1000 };
			var longest = new VideoFileInfo { Filename = "longest", DurationMs = 5000 };

			var sorted = stack.Apply(new[] { first, second, longest }, extended: false);

			Assert.Equal(new[] { "longest", "first", "second" }, sorted.ConvertAll(f => f.Filename));
		}

		[Fact]
		public void Apply_WithEmptyStack_KeepsOrder()
		{
			var files = new[] { new VideoFileInfo { Filename = "b" }, new VideoFileInfo { Filename = "a" } };
			var sorted = new PlaylistSortStack().Apply(files, extended: false);
			Assert.Equal(new[] { "b", "a" }, sorted.ConvertAll(f => f.Filename));
		}

		[Fact]
		public void SetLevel_CapsAtMaxLevels()
		{
			var stack = new PlaylistSortStack();
			stack.SetLevel(1, "artist", SortOrder.Ascending);
			stack.SetLevel(2, "album", SortOrder.Ascending);
			stack.SetLevel(3, "title", SortOrder.Ascending);
			stack.SetLevel(4, "genre", SortOrder.Ascending);
			Assert.Equal(3, stack.Entries.Count);
		}
	}
}
