# Accessibility

This document records the accessibility checks, keyboard navigation coverage, contrast verification, and known limits for Media Player.

## Automated Checks (`tests/MediaPlayer.Tests`)

1. **Theme WCAG contrast verification** (`IconRendererTests.ThemePalette_MeetsWcagContrastTargetsInEveryTheme`):
   - Verified across all five themes (**Dark**, **Light**, **Cyberpunk**, **Retro**, and **Frost**):
     - Text foreground against window background, menu bar, control panel, playlist, filter input, hover/selected/pressed blends, empty-playlist hint, Keyboard Shortcuts group headers (`MainForm.GetShortcutGroupHeaderColors`), and the missing-FFmpeg notice banner all meet **WCAG AA >= 4.5:1**.
     - Active-mode icon accents and primary transport glyphs meet **WCAG 1.4.11 >= 3.0:1**.
2. **Keyboard Shortcuts dialog** (`RobustnessAndAccessibilityTests.KeyboardShortcutsDialog_RendersAllGroupsAndShortcutsWithAccessibleContrast`):
   - Constructs `MainForm.CreateKeyboardShortcutsDialog` for every `UITheme` and verifies that every group header and shortcut row meets **>= 4.5:1** contrast and that the list exposes a non-empty `AccessibleName`.
3. **Interactive control accessible names**:
   - `MainForm_AllInteractiveControlsHaveAccessibleNames_AndFfmpegNoticeDismisses` initializes `MainForm` in an isolated data directory and verifies that every `Button`, `TransportButton`, `TrackBar`, `ListView`, `TextBox`, `ComboBox`, `ProgressBar`, `MenuStrip`, and `StatusStrip` exposes a non-empty `AccessibleName` (including the missing-FFmpeg notice banner and its `Dismiss` button).
   - `DatabaseViewerForm_AllInteractiveControlsHaveAccessibleNames` verifies every `Button`, `TextBox`, `ComboBox`, and `DataGridView` in `DatabaseViewerForm` exposes a non-empty `AccessibleName`.

## Live UI Automation Inspection

Inspected the running published single-file `MediaPlayer.exe` (`Windows 10 Pro x64 10.0.19045`) through Windows UI Automation (`System.Windows.Automation`, the accessibility tree consumed by Windows Narrator and NVDA):

- **Main window:** 21 interactive UIA elements (`Button`, `Edit`, `ComboBox`, `Slider`, `List`, `MenuBar`, `MenuItem`) inspected — **21 named, 0 unnamed**.
- **View menu face toggles:** Verified named menu items `Enable Face Detection`, `Show Face Bounding Boxes`, `Estimate Age and Gender`, and `Estimate Race / Ethnicity`, all keyboard- and UIA-invokable.
- **Missing-FFmpeg notice:** Confirmed `FFmpeg unavailable notice` and `Dismiss FFmpeg notice` appear in the UIA tree when `ffprobe` is absent on `PATH`, and invoking `Dismiss` removes the banner cleanly.

## Keyboard-Only Operation

Every primary workflow can be driven without a mouse:

| Area | Keys | Behavior |
| --- | --- | --- |
| Menu bar | `Alt`, `Alt+F`, `Alt+P`, `Alt+V`, `Alt+T`, `Alt+H` | Opens File, Playback, View, Tools, and Help menus |
| Playback transport | `Space` / `Ctrl+P`, `Ctrl+Shift+S`, `N` / `Ctrl+N`, `P` / `Ctrl+B`, `Left`/`Right`, `Shift+Left`/`Shift+Right`, `[`/`]`, `Up`/`Down`, `M` | Full playback, seek, speed, volume, and mute control; `Space` respects focused buttons instead of hijacking activation |
| Transport mode pickers | `Tab` to Mute / Shuffle / Repeat + `Shift+F10` or `Apps` | Opens the mode context menu via keyboard |
| Playlist & filter | `Ctrl+F`, `Tab`, `Up`/`Down`, `Enter`, `Delete`, `Ctrl+Up`/`Ctrl+Down` | Focuses filter box (suppressing single-key playback hotkeys while typing), navigates/plays/removes items, adjusts volume without losing playlist focus |
| Full screen & dialogs | `F` / `F11`, `Esc`, `F1` | Enters/exits full screen even while the menu bar is hidden; `F1` opens Keyboard Shortcuts; `Esc` closes Keyboard Shortcuts and Database Viewer |
| Dismissible FFmpeg notice | `Tab` to `Dismiss` + `Space` / `Enter` | Dismisses the banner for the session |

## Known Limits

- **Live screen-reader audio pass:** Automated UI Automation tree verification confirms the exact names, roles, and invokable patterns Windows Narrator consumes, but live spoken announcement quality and reading cadence with Windows Narrator audio enabled have not been verified by ear in an interactive desktop session.
- **Native WinForms `TrackBar` value announcements:** Seek and volume sliders rely on standard WinForms `TrackBar` UIA providers; time/percentage tooltips appear on pointer interaction while UIA exposes the numeric slider value.
