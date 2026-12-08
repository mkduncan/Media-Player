# Screenshot & Visual Asset Provenance

This document records the exact origin, generation method, and licensing status of images committed under `docs/images/`.

| File | Dimensions | Source & Provenance |
| --- | --- | --- |
| `docs/images/main-window.png` | `1360×760` | Captured via Win32 `PrintWindow(PW_RENDERFULLCONTENT)` of Media Player rendering a procedurally generated H.264 Mandelbrot zoom clip (`ffmpeg` `mandelbrot` filter, no external source footage). |
| `docs/images/face-subjects.png` | `1360×760` | Captured via Win32 `PrintWindow(PW_RENDERFULLCONTENT)` of Media Player playing synthetic studio clips composited with `ffmpeg` from three AI-generated portraits of non-existent people created on `2026-12-07` via the Antigravity built-in `image-generator` (`generate_image`, model `gemini-3.1-flash-image`). Prompts requested three frontal 16:9 dark-studio headshots (a ~35-year-old woman in a navy blazer with glasses, a ~48-year-old man with salt-and-pepper hair/beard in a charcoal sweater, and a ~26-year-old East Asian woman in a gray shirt) with no watermarks or text. No third-party copyright licence file accompanies AI-generated outputs; no real-person photographs are present in the current working tree (earlier real-person FairFace portraits remain in git history at `b50785e` and earlier). |
| `docs/images/thumbnails-filter.png` | `1360×760` | Captured of Media Player's Thumbnails view displaying procedurally generated abstract clips filtered by `codec:h264`. |
| `docs/images/light-theme.png` | `1360×760` | Captured of Media Player in Light theme playing a procedurally generated abstract clip. |
| `docs/images/keyboard-shortcuts.png` | `1360×760` | Captured of Media Player's `Help > Keyboard Shortcuts...` (`F1`) dialog. |
