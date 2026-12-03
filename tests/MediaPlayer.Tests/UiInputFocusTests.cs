using System.Windows.Forms;
using MediaPlayer;
using Xunit;

namespace MediaPlayer.Tests
{
	public sealed class UiInputFocusTests
	{
		[Fact]
		public void ShouldDefer_WhenTextBoxFocused()
		{
			using var textBox = new TextBox();
			Assert.True(UiInputFocus.ShouldDeferToFocusedEditor(textBox));
		}

		[Fact]
		public void ShouldDefer_WhenEditableComboBoxFocused()
		{
			using var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDown };
			Assert.True(UiInputFocus.ShouldDeferToFocusedEditor(combo));
		}

		[Fact]
		public void ShouldNotDefer_WhenDropDownListComboBoxFocused()
		{
			using var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList };
			Assert.False(UiInputFocus.ShouldDeferToFocusedEditor(combo));
		}

		[Fact]
		public void ShouldDefer_WhenNestedTextBoxInsidePanel()
		{
			using var panel = new Panel();
			using var textBox = new TextBox();
			panel.Controls.Add(textBox);
			Assert.True(UiInputFocus.ShouldDeferToFocusedEditor(textBox));
		}

		[Fact]
		public void ShouldDefer_WhenToolStripTextBoxInnerTextBoxFocused()
		{
			using var stripText = new ToolStripTextBox();
			Assert.True(UiInputFocus.ShouldDeferToFocusedEditor(stripText.TextBox));
		}

		[Fact]
		public void ShouldNotDefer_WhenButtonFocused()
		{
			using var button = new Button();
			Assert.False(UiInputFocus.ShouldDeferToFocusedEditor(button));
		}

		[Fact]
		public void ShouldNotDefer_WhenActiveControlIsNull()
		{
			Assert.False(UiInputFocus.ShouldDeferToFocusedEditor(null));
		}
	}
}
