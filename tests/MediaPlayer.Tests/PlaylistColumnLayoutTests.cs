using System.Linq;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class PlaylistColumnLayoutTests
	{
		[Fact]
		public void Reset_DefaultOrderMatchesSpecCount()
		{
			var layout = new PlaylistColumnLayout();
			layout.Reset(extended: false);
			var visible = layout.GetVisibleSpecs(extended: false);
			Assert.Equal(PlaylistColumns.GetSpecs(false).Count, visible.Count);
		}

		[Fact]
		public void HideColumn_ExcludesFromVisibleSpecs()
		{
			var layout = new PlaylistColumnLayout();
			layout.Reset(extended: false);
			layout.HideColumn("comment");
			var visible = layout.GetVisibleSpecs(extended: false);
			Assert.DoesNotContain(visible, s => s.Key == "comment");
		}

		[Fact]
		public void MoveDisplayIndex_ReordersVisibleColumns()
		{
			var layout = new PlaylistColumnLayout();
			layout.Reset(extended: false);
			var before = layout.GetVisibleSpecs(extended: false).Select(s => s.Key).ToList();
			layout.MoveDisplayIndex(0, 2, extended: false);
			var after = layout.GetVisibleSpecs(extended: false).Select(s => s.Key).ToList();
			Assert.NotEqual(before[0], after[0]);
			Assert.Equal(before[0], after[2]);
		}
	}
}
