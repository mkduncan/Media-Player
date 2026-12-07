using System.Windows.Forms;

namespace MediaPlayer
{
	internal static class UiInputFocus
	{
		internal static bool ShouldDeferToFocusedEditor(Control? activeControl)
		{
			for (var c = activeControl; c != null; c = c.Parent)
			{
				switch (c)
				{
					case TextBox:
					case ComboBox:
						return true;
					case DataGridView grid when grid.IsCurrentCellInEditMode:
						return true;
				}
			}
			return false;
		}
	}
}
