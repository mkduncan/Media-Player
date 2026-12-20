using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;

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
			new("Playback", "Ctrl+Shift+N", "Next chapter"),
			new("Playback", "Ctrl+Shift+P", "Previous chapter"),
			new("Playback", "Ctrl+E", "Picture & Sound"),
			new("Playback", "C", "Cycle crop preset"),
			new("Playback", "Z", "Toggle zoom to fill"),
			new("Playback", "D", "Cycle deinterlace mode"),
			new("Playback", "E", "Step forward one frame (while paused)"),
			new("Playback", "Shift+S", "Save still frame (PNG)"),
			new("Playback", "Shift+A", "Mark A-B repeat start (A)"),
			new("Playback", "Shift+B", "Mark A-B repeat end (B)"),
			new("Playback", "Shift+C", "Clear A-B repeat"),
			new("Playback", "Ctrl+Shift+T", "Load subtitle file"),
			new("Playback", "G  /  H", "Subtitle delay -50 ms / +50 ms"),
			new("Playback", "J  /  K", "Audio delay -50 ms / +50 ms"),
			new("Playback", "Shift+D", "Reset subtitle and audio delays"),
			new("Playback", "Ctrl+D", "Add bookmark"),
			new("Playback", "Ctrl+Shift+B", "Manage bookmarks"),
			new("Playback", "F2", "Next bookmark"),
			new("Playback", "Shift+F2", "Previous bookmark"),
			new("View", "F  or  F11", "Full screen"),
			new("View", "Esc", "Leave full screen"),
			new("Playlist", "Ctrl+F", "Focus playlist filter"),
			new("Playlist", "Enter", "Play the selected file"),
			new("Playlist", "Delete", "Remove the selected file"),
			new("Playlist", "Ctrl+Shift+Left", "Move playlist column left"),
			new("Playlist", "Ctrl+Shift+Right", "Move playlist column right"),
			new("Files", "Ctrl+O", "Add files"),
			new("Files", "Ctrl+Shift+O", "Add a folder"),
			new("Files", "Ctrl+L", "Open a playlist"),
			new("Files", "Ctrl+S", "Save the playlist"),
			new("Help", "F1", "Keyboard shortcuts")
		};

		private ToolStripMenuItem BuildHelpMenu()
		{
			var helpMenu = new ToolStripMenuItem("&Help");
			helpMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem("Keyboard Shortcuts...", null, (_, __) => BeginInvoke(ShowKeyboardShortcuts))
			{
				ShortcutKeys = Keys.F1
			}, IconType.Keyboard));
			helpMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem("Open Log Folder", null, (_, __) => OpenLogFolder()), IconType.Document));
			helpMenu.DropDownItems.Add(new ToolStripSeparator());
			helpMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem($"About {Constants.AppName}...", null, (_, __) => ShowAbout()), IconType.Info));
			return helpMenu;
		}

		/// <summary>Computes WCAG AA (&gt;= 4.5:1) foreground and background colors for shortcut group headers.</summary>
		internal static (Color Foreground, Color Background) GetShortcutGroupHeaderColors(ThemeColors theme)
		{
			if (theme.IsHighContrast)
			{
				return (theme.HighlightText, theme.Highlight);
			}
			var background = ThemeManager.Blend(theme.ListBackground, theme.ControlBackground, 0.55f);
			var foreground = ThemeManager.EnsureContrast(theme.Accent, background, 4.5);
			return (foreground, background);
		}

		internal sealed class KeyboardShortcutsForm : Form, IThemeAwareForm
		{
			private readonly PlaylistListView _list;
			private ThemeColors _theme;
			private ThemeColors _baseCustomTheme;
			private bool _userPreferenceSubscribed;

			public KeyboardShortcutsForm(PlaylistListView list, ThemeColors theme)
			{
				_list = list;
				_theme = theme;
				_baseCustomTheme = theme.IsHighContrast
					? ThemeManager.GetThemeColors(UITheme.ModernDark)
					: theme;
				SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
				_userPreferenceSubscribed = true;
			}

			internal ThemeColors ActiveThemeForTests => _theme;

			public void ApplyTheme(ThemeColors theme)
			{
				_theme = theme;
				if (!theme.IsHighContrast)
				{
					_baseCustomTheme = theme;
				}
				BackColor = theme.Background;
				ForeColor = theme.Foreground;
				_list.ApplyTheme(theme);
				var (groupFore, groupBack) = GetShortcutGroupHeaderColors(theme);
				foreach (ListViewItem item in _list.Items)
				{
					if (ReferenceEquals(item.Tag, "group"))
					{
						item.ForeColor = groupFore;
						item.BackColor = groupBack;
					}
					else
					{
						item.ForeColor = theme.Foreground;
						item.BackColor = theme.ListBackground;
					}
				}
				if (IsHandleCreated)
				{
					WindowTheming.ApplyTitleBar(this, theme);
				}
			}

			private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
			{
				if (!ThemeManager.ShouldRefreshThemeOnPreferenceChange(e.Category)) return;
				UiHelpers.SafeInvoke(this, () =>
				{
					var effective = ThemeManager.IsHighContrastActive()
						? ThemeManager.ResolveThemeColors(UITheme.ModernDark, true, ThemeManager.GetCurrentSystemColors())
						: _baseCustomTheme;
					ApplyTheme(effective);
				}, "ShortcutsPreferenceChanged");
			}

			protected override void Dispose(bool disposing)
			{
				if (disposing && _userPreferenceSubscribed)
				{
					SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
					_userPreferenceSubscribed = false;
				}
				base.Dispose(disposing);
			}
		}

		internal static Form CreateKeyboardShortcutsDialog(ThemeColors theme)
		{
			var list = new PlaylistListView
			{
				Dock = DockStyle.Fill,
				View = View.Details,
				FullRowSelect = true,
				HeaderStyle = ColumnHeaderStyle.Nonclickable,
				BorderStyle = BorderStyle.None,
				ShowGroups = false,
				AccessibleName = "Keyboard shortcuts"
			};
			var dialog = new KeyboardShortcutsForm(list, theme)
			{
				Text = "Keyboard Shortcuts",
				Icon = AppIcon.Get(),
				FormBorderStyle = FormBorderStyle.FixedDialog,
				StartPosition = FormStartPosition.CenterParent,
				MinimizeBox = false,
				MaximizeBox = false,
				ShowInTaskbar = false,
				BackColor = theme.Background,
				ForeColor = theme.Foreground,
				KeyPreview = true
			};
			dialog.ClientSize = new Size(dialog.LogicalToDeviceUnits(540), dialog.LogicalToDeviceUnits(640));

			list.Columns.Add("Shortcut", dialog.LogicalToDeviceUnits(200));
			list.Columns.Add("Action", dialog.LogicalToDeviceUnits(320));

			// WinForms does not theme native ListViewGroup headers (leaving dark blue text on dark themes),
			// so render groups as styled section rows with verified theme contrast.
			var (groupFore, groupBack) = GetShortcutGroupHeaderColors(theme);
			var groupFont = new Font(list.Font, FontStyle.Bold);
			string? currentGroup = null;
			foreach (var shortcut in KeyboardShortcuts)
			{
				if (!string.Equals(currentGroup, shortcut.Group, StringComparison.Ordinal))
				{
					currentGroup = shortcut.Group;
					var headerItem = new ListViewItem(new[] { shortcut.Group, string.Empty })
					{
						Font = groupFont,
						ForeColor = groupFore,
						BackColor = groupBack,
						UseItemStyleForSubItems = true,
						Tag = "group"
					};
					list.Items.Add(headerItem);
				}

				var item = new ListViewItem(new[] { shortcut.Keys, shortcut.Action })
				{
					ForeColor = theme.Foreground,
					BackColor = theme.ListBackground,
					UseItemStyleForSubItems = true
				};
				list.Items.Add(item);
			}

			list.ItemSelectionChanged += (_, e) =>
			{
				if (e.IsSelected && ReferenceEquals(e.Item?.Tag, "group"))
				{
					e.Item.Selected = false;
				}
			};
			list.ApplyTheme(theme);
			list.HandleCreated += (_, __) => WindowTheming.HideInitialFocusCue(list);
			dialog.HandleCreated += (_, __) =>
			{
				WindowTheming.ApplyTitleBar(dialog, theme);
				WindowTheming.HideInitialFocusCue(dialog);
			};
			dialog.Shown += (_, __) =>
			{
				// Never leave the initial focus cue parked on the "Playback" section header row.
				if (list.Items.Count > 1)
				{
					list.Items[0].Focused = false;
					list.Items[0].Selected = false;
					list.Items[1].Focused = true;
				}
				WindowTheming.HideInitialFocusCue(dialog);
				WindowTheming.HideInitialFocusCue(list);
			};
			dialog.Disposed += (_, __) => groupFont.Dispose();
			dialog.KeyDown += (_, e) =>
			{
				if (e.KeyCode == Keys.Escape) dialog.Close();
			};
			dialog.Controls.Add(list);
			return dialog;
		}

		private void ShowKeyboardShortcuts()
		{
			using var dialog = CreateKeyboardShortcutsDialog(_themeColors);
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
