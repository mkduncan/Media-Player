using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using MediaPlayer.Resources;
using Microsoft.Win32;

namespace MediaPlayer
{
	internal readonly record struct KeyboardShortcut(string Group, string Keys, string Action);

	public sealed partial class MainForm
	{
		/// <summary>Every shortcut the player handles, as shown in Help > Keyboard Shortcuts. Keep in sync with
		/// <see cref="OnMainFormKeyDown"/> and the menu ShortcutKeys.</summary>
		internal static IReadOnlyList<KeyboardShortcut> KeyboardShortcuts => BuildKeyboardShortcuts();

		private static IReadOnlyList<KeyboardShortcut> BuildKeyboardShortcuts()
		{
			string grpPlayback = UiStrings.Get("Shortcut_Group_Playback");
			string grpView = UiStrings.Get("Shortcut_Group_View");
			string grpPlaylist = UiStrings.Get("Shortcut_Group_Playlist");
			string grpFiles = UiStrings.Get("Shortcut_Group_Files");
			string grpHelp = UiStrings.Get("Shortcut_Group_Help");
			return new KeyboardShortcut[]
			{
				new(grpPlayback, "Space  or  Ctrl+P", UiStrings.Get("Shortcut_PlayPause")),
				new(grpPlayback, "Ctrl+Shift+S", UiStrings.Get("Shortcut_Stop")),
				new(grpPlayback, "N  or  Ctrl+N", UiStrings.Get("Shortcut_Next")),
				new(grpPlayback, "P  or  Ctrl+B", UiStrings.Get("Shortcut_Previous")),
				new(grpPlayback, UiStrings.Get("Shortcut_MediaKeysName"), UiStrings.Get("Shortcut_MediaKeys")),
				new(grpPlayback, "Left / Right", UiStrings.Get("Shortcut_Seek5s")),
				new(grpPlayback, "Shift+Left / Shift+Right", UiStrings.Get("Shortcut_Seek30s")),
				new(grpPlayback, ", / .", UiStrings.Get("Shortcut_SeekBarPreview")),
				new(grpPlayback, "[  /  ]", UiStrings.Get("Shortcut_Speed")),
				new(grpPlayback, "Up / Down", UiStrings.Get("Shortcut_Volume")),
				new(grpPlayback, "M", UiStrings.Get("Shortcut_Mute")),
				new(grpPlayback, "Ctrl+Shift+N", UiStrings.Get("Shortcut_NextChapter")),
				new(grpPlayback, "Ctrl+Shift+P", UiStrings.Get("Shortcut_PrevChapter")),
				new(grpPlayback, "Ctrl+E", UiStrings.Get("Shortcut_PictureAndSound")),
				new(grpPlayback, "C", UiStrings.Get("Shortcut_CycleCrop")),
				new(grpPlayback, "Z", UiStrings.Get("Shortcut_ZoomToFill")),
				new(grpPlayback, "D", UiStrings.Get("Shortcut_CycleDeinterlace")),
				new(grpPlayback, "E", UiStrings.Get("Shortcut_FrameStep")),
				new(grpPlayback, "Shift+E", UiStrings.Get("Shortcut_FrameStepBack")),
				new(grpPlayback, "Shift+S", UiStrings.Get("Shortcut_SaveStillFrame")),
				new(grpPlayback, "Shift+A", UiStrings.Get("Shortcut_MarkAbA")),
				new(grpPlayback, "Shift+B", UiStrings.Get("Shortcut_MarkAbB")),
				new(grpPlayback, "Shift+C", UiStrings.Get("Shortcut_ClearAb")),
				new(grpPlayback, "Ctrl+Shift+T", UiStrings.Get("Shortcut_LoadSubtitle")),
				new(grpPlayback, "Ctrl+Shift+L", UiStrings.Get("Shortcut_FindSubtitles")),
				new(grpPlayback, "G  /  H", UiStrings.Get("Shortcut_SubtitleDelay")),
				new(grpPlayback, "J  /  K", UiStrings.Get("Shortcut_AudioDelay")),
				new(grpPlayback, "Shift+D", UiStrings.Get("Shortcut_ResetDelays")),
				new(grpPlayback, "Ctrl+D", UiStrings.Get("Shortcut_AddBookmark")),
				new(grpPlayback, "Ctrl+G", UiStrings.Get("Shortcut_GoToTime")),
				new(grpPlayback, "Ctrl+Shift+B", UiStrings.Get("Shortcut_ManageBookmarks")),
				new(grpPlayback, "Ctrl+Shift+F", UiStrings.Get("Shortcut_FindBookmark")),
				new(grpPlayback, "Ctrl+Left / Ctrl+Right", UiStrings.Get("Shortcut_BookmarksScrollHoriz")),
				new(grpPlayback, "Shift+Home / Shift+End", UiStrings.Get("Shortcut_BookmarksScrollEnds")),
				new(grpPlayback, "F2", UiStrings.Get("Shortcut_NextBookmark")),
				new(grpPlayback, "Shift+F2", UiStrings.Get("Shortcut_PrevBookmark")),
				new(grpView, "F  or  F11", UiStrings.Get("Shortcut_Fullscreen")),
				new(grpView, "Esc", UiStrings.Get("Shortcut_LeaveFullscreen")),
				new(grpView, "Tab", UiStrings.Get("Shortcut_ShowFullscreenControls")),
				new(grpView, "Shift+F10", UiStrings.Get("Shortcut_VideoMenu")),
				new(grpPlaylist, "Ctrl+F", UiStrings.Get("Shortcut_FocusFilter")),
				new(grpPlaylist, "Enter", UiStrings.Get("Shortcut_PlaySelected")),
				new(grpPlaylist, "Delete", UiStrings.Get("Shortcut_RemoveSelected")),
				new(grpPlaylist, "Alt+Up / Alt+Down", UiStrings.Get("Shortcut_MoveRows")),
				new(grpPlaylist, "Ctrl+Z", UiStrings.Get("Shortcut_UndoPlaylistEdit")),
				new(grpPlaylist, "Ctrl+Y", UiStrings.Get("Shortcut_RedoPlaylistEdit")),
				new(grpPlaylist, "Q", UiStrings.Get("Shortcut_PlayNextQueue")),
				new(grpPlaylist, "Ctrl+Shift+Q", UiStrings.Get("Shortcut_ManagePlayNextQueue")),
				new(grpPlaylist, "Ctrl+Shift+Left", UiStrings.Get("Shortcut_MoveColLeft")),
				new(grpPlaylist, "Ctrl+Shift+Right", UiStrings.Get("Shortcut_MoveColRight")),
				new(grpFiles, "Ctrl+R", UiStrings.Get("Shortcut_ContinueWatching")),
				new(grpFiles, "Ctrl+O", UiStrings.Get("Shortcut_AddFiles")),
				new(grpFiles, "Ctrl+Shift+O", UiStrings.Get("Shortcut_AddFolder")),
				new(grpFiles, "Ctrl+L", UiStrings.Get("Shortcut_OpenPlaylist")),
				new(grpFiles, "Ctrl+S", UiStrings.Get("Shortcut_SavePlaylist")),
				new(grpHelp, "F1", UiStrings.Get("Shortcut_HelpShortcuts"))
			};
		}

		private ToolStripMenuItem BuildHelpMenu()
		{
			var helpMenu = new ToolStripMenuItem(UiStrings.Get("Menu_Help"));
			helpMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Help_KeyboardShortcuts"), null, (_, __) => BeginInvoke(ShowKeyboardShortcuts))
			{
				ShortcutKeys = Keys.F1
			}, IconType.Keyboard));
			helpMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem(UiStrings.Get("Menu_Help_OpenLogFolder"), null, (_, __) => OpenLogFolder()), IconType.Document));
			helpMenu.DropDownItems.Add(new ToolStripSeparator());
			helpMenu.DropDownItems.Add(WithIcon(new ToolStripMenuItem(UiStrings.Format("Menu_Help_About", UiStrings.Get("App_Name")), null, (_, __) => ShowAbout()), IconType.Info));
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
				AccessibleName = UiStrings.Get("Shortcuts_ListAcc")
			};
			var shortcutsTitle = UiStrings.Get("Shortcuts_Title");
			var dialog = new KeyboardShortcutsForm(list, theme)
			{
				Text = shortcutsTitle,
				AccessibleName = shortcutsTitle,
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
			UiTextScale.ApplyToDialog(dialog);
			list.Font = dialog.Font;

			// WinForms does not theme native ListViewGroup headers (leaving dark blue text on dark themes),
			// so render groups as styled section rows with verified theme contrast.
			var (groupFore, groupBack) = GetShortcutGroupHeaderColors(theme);
			var groupFont = new Font(list.Font, FontStyle.Bold);
			dialog.Disposed += (_, __) => groupFont.Dispose();
			var shortcuts = KeyboardShortcuts;
			var colShortcutHeader = UiStrings.Get("Shortcuts_ColShortcut");
			var colActionHeader = UiStrings.Get("Shortcuts_ColAction");
			const TextFormatFlags measureFlags = TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
			int maxKeyWidth = TextRenderer.MeasureText(colShortcutHeader, list.Font, Size.Empty, measureFlags).Width;
			int maxActionWidth = TextRenderer.MeasureText(colActionHeader, list.Font, Size.Empty, measureFlags).Width;
			string? currentGroup = null;
			foreach (var shortcut in shortcuts)
			{
				if (!string.Equals(currentGroup, shortcut.Group, StringComparison.Ordinal))
				{
					currentGroup = shortcut.Group;
					maxKeyWidth = Math.Max(maxKeyWidth, TextRenderer.MeasureText(shortcut.Group, groupFont, Size.Empty, measureFlags).Width);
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

				maxKeyWidth = Math.Max(maxKeyWidth, TextRenderer.MeasureText(shortcut.Keys, list.Font, Size.Empty, measureFlags).Width);
				maxActionWidth = Math.Max(maxActionWidth, TextRenderer.MeasureText(shortcut.Action, list.Font, Size.Empty, measureFlags).Width);
				var item = new ListViewItem(new[] { shortcut.Keys, shortcut.Action })
				{
					ForeColor = theme.Foreground,
					BackColor = theme.ListBackground,
					UseItemStyleForSubItems = true
				};
				list.Items.Add(item);
			}

			int colPadding = dialog.LogicalToDeviceUnits(28);
			int shortcutColWidth = Math.Max(dialog.LogicalToDeviceUnits(200), maxKeyWidth + colPadding);
			int actionColWidth = Math.Max(dialog.LogicalToDeviceUnits(320), maxActionWidth + colPadding);
			list.Columns.Add(colShortcutHeader, shortcutColWidth);
			list.Columns.Add(colActionHeader, actionColWidth);

			int totalWidth = shortcutColWidth + actionColWidth + SystemInformation.VerticalScrollBarWidth + dialog.LogicalToDeviceUnits(12);
			int maxWorkingWidth = Math.Max(dialog.LogicalToDeviceUnits(540), Screen.PrimaryScreen?.WorkingArea.Width - 64 ?? 1200);
			int maxWorkingHeight = Math.Max(dialog.LogicalToDeviceUnits(420), (Screen.PrimaryScreen?.WorkingArea.Height ?? 768) - 48);
			dialog.ClientSize = new Size(Math.Min(totalWidth, maxWorkingWidth), Math.Min(dialog.LogicalToDeviceUnits(640), maxWorkingHeight));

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
				SetStatus(UiStrings.Get("Shortcuts_OpenLogError"));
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

			var appName = UiStrings.Get("App_Name");
			var page = new TaskDialogPage
			{
				Caption = UiStrings.Format("About_Caption", appName),
				Heading = $"{appName} {version}",
				Text = UiStrings.Format("About_Text", Environment.NewLine, _libVLC?.Version ?? UiStrings.Get("About_LibVlcNotLoaded"), Environment.Version),
				Footnote = new TaskDialogFootnote(UiStrings.Format("About_Footnote", copyright)),
				Buttons = { TaskDialogButton.OK }
			};
			TaskDialog.ShowDialog(this, page);
		}
	}
}
