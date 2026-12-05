using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

namespace MediaPlayer
{
	internal readonly record struct KeyboardShortcut(string Group, string Keys, string Action);

	public sealed partial class MainForm
	{
		/// <summary>Every shortcut the player handles, as shown in Help > Keyboard Shortcuts. Keep in sync with
		/// <see cref="OnMainFormKeyDown"/> and the menu ShortcutKeys.</summary>
		internal static readonly IReadOnlyList<KeyboardShortcut> KeyboardShortcuts = new KeyboardShortcut[]
		{
			new("Playback", "Space  or  Ctrl+P", "Play / pause"),
			new("Playback", "Ctrl+Shift+S", "Stop"),
			new("Playback", "N  or  Ctrl+N", "Next"),
			new("Playback", "P  or  Ctrl+B", "Previous"),
			new("Playback", "Left / Right", "Seek 5 seconds"),
			new("Playback", "Shift+Left / Shift+Right", "Seek 30 seconds"),
			new("Playback", "[  /  ]", "Slower / faster"),
			new("Playback", "Up / Down", "Volume (Ctrl+Up / Ctrl+Down in the playlist)"),
			new("Playback", "M", "Mute"),
			new("View", "F  or  F11", "Full screen"),
			new("View", "Esc", "Leave full screen"),
			new("Playlist", "Ctrl+F", "Focus playlist filter"),
			new("Playlist", "Enter", "Play the selected file"),
			new("Playlist", "Delete", "Remove the selected file"),
			new("Files", "Ctrl+O", "Add files"),
			new("Files", "Ctrl+Shift+O", "Add a folder"),
			new("Files", "Ctrl+L", "Open a playlist"),
			new("Files", "Ctrl+S", "Save the playlist"),
			new("Help", "F1", "Keyboard shortcuts")
		};

		private ToolStripMenuItem BuildHelpMenu()
		{
			var helpMenu = new ToolStripMenuItem("&Help");
			helpMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem("Keyboard Shortcuts", null, (_, __) => ShowKeyboardShortcuts())
			{
				ShortcutKeys = Keys.F1
			}, IconType.Keyboard));
			helpMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem("Open Log Folder", null, (_, __) => OpenLogFolder()), IconType.Document));
			helpMenu.DropDownItems.Add(new ToolStripSeparator());
			helpMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem($"About {Constants.AppName}", null, (_, __) => ShowAbout()), IconType.Info));
			return helpMenu;
		}

		private void ShowKeyboardShortcuts()
		{
			using var dialog = new Form
			{
				Text = "Keyboard Shortcuts",
				Icon = AppIcon.Get(),
				FormBorderStyle = FormBorderStyle.FixedDialog,
				StartPosition = FormStartPosition.CenterParent,
				MinimizeBox = false,
				MaximizeBox = false,
				ShowInTaskbar = false,
				ClientSize = new Size(LogicalToDeviceUnits(520), LogicalToDeviceUnits(470)),
				BackColor = _themeColors.Background,
				ForeColor = _themeColors.Foreground,
				KeyPreview = true
			};
			var list = new ListView
			{
				Dock = DockStyle.Fill,
				View = View.Details,
				FullRowSelect = true,
				HeaderStyle = ColumnHeaderStyle.Nonclickable,
				BorderStyle = BorderStyle.None,
				BackColor = _themeColors.ListBackground,
				ForeColor = _themeColors.Foreground,
				ShowGroups = true,
				AccessibleName = "Keyboard shortcuts"
			};
			list.Columns.Add("Shortcut", LogicalToDeviceUnits(190));
			list.Columns.Add("Action", LogicalToDeviceUnits(300));
			var groups = new Dictionary<string, ListViewGroup>();
			foreach (var shortcut in KeyboardShortcuts)
			{
				if (!groups.TryGetValue(shortcut.Group, out var group))
				{
					group = new ListViewGroup(shortcut.Group);
					groups[shortcut.Group] = group;
					list.Groups.Add(group);
				}
				list.Items.Add(new ListViewItem(new[] { shortcut.Keys, shortcut.Action }, group));
			}
			list.HandleCreated += (_, __) => WindowTheming.ApplyListView(list, _themeColors);
			dialog.HandleCreated += (_, __) => WindowTheming.ApplyTitleBar(dialog, _themeColors);
			dialog.KeyDown += (_, e) =>
			{
				if (e.KeyCode == Keys.Escape) dialog.Close();
			};
			dialog.Controls.Add(list);
			dialog.ShowDialog(this);
		}

		private void OpenLogFolder()
		{
			try
			{
				Directory.CreateDirectory(Program.LogDirectory);
				Process.Start(new ProcessStartInfo { FileName = Program.LogDirectory, UseShellExecute = true });
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
			{
				Logger.Log(Logger.Level.Warning, $"Open log folder failed: {ex.Message}");
				SetStatus("Couldn't open the log folder");
			}
		}

		private void ShowAbout()
		{
			var assembly = Assembly.GetExecutingAssembly();
			var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
				?? assembly.GetName().Version?.ToString()
				?? "unknown";
			// Strip the source-revision suffix ("1.0.0+abc123") for display.
			var plus = version.IndexOf('+', StringComparison.Ordinal);
			if (plus > 0) version = version[..plus];
			var copyright = assembly.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? string.Empty;

			var page = new TaskDialogPage
			{
				Caption = $"About {Constants.AppName}",
				Heading = $"{Constants.AppName} {version}",
				Text = $"A keyboard-friendly video player and library browser.{Environment.NewLine}{Environment.NewLine}" +
					$"LibVLC {_libVLC?.Version ?? "not loaded"} (LGPL-2.1-or-later){Environment.NewLine}" +
					$".NET {Environment.Version}",
				Footnote = new TaskDialogFootnote($"{copyright} | MIT License (see LICENSE and THIRD-PARTY-NOTICES.txt)"),
				Buttons = { TaskDialogButton.OK }
			};
			TaskDialog.ShowDialog(this, page);
		}
	}
}
