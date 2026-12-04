# Changelog

## v0.5.144 — 2026-12-04

### Fixed
- **True Self-Contained Single-File App (`OpenPixel.exe`)**: Bundles the .NET 10 Windows Desktop Runtime and all native DLLs (`libSkiaSharp.dll`, `WebView2Loader.dll`, `openpixel_native.dll`) directly inside `OpenPixel.exe` — zero separate runtime installs and zero loose DLLs.
- **Automatic Windows App Installation**: Double-clicking the downloaded `OpenPixel.exe` automatically installs OpenPixel into `%LOCALAPPDATA%\Programs\OpenPixel`, registers Start Menu shortcuts, Windows Settings → Apps → Installed Apps, and Auto-Startup, and launches cleanly.
- **Auto-Startup Fix**: Fixed `ApplyLaunchAtStartup` to use `Environment.ProcessPath` so Windows startup always launches the real installed `OpenPixel.exe`.
- **Clean Auto-Updates**: Removes any legacy loose DLLs left behind by earlier builds when updating.

## v0.5.143 — 2026-12-03

### Added
- **Per-App Volume Mixer**: Open the **Controls** tab and tap **Mixer** to adjust individual app volume sliders and mute/unmute apps directly inside the notch.
- **Themed "What's New" Update Screen**: Automatically displays the new version badge and release highlights styled to your active theme whenever OpenPixel updates.
- **Per-Wallpaper Widget Layouts**: Automatically saves and restores different widget positions and themes for each wallpaper (toggleable in **Settings → Widgets**).
- **Widget Drag Grid & Smart Alignment Guides**: Subtle 48px gray grid with blue center crosshairs and smart alignment snapping to other widgets while dragging.
- **Customizable Idle Notch Length**: Adjust idle strip width in **Settings → Appearance** — set to `0%` (`Hidden`) to hide the idle line completely until you move your mouse to the top-center of the screen.
- **AI Agent Status Outlines**: Bigger app logos without colored boxes, ringed with a green outline (finished), yellow outline (awaiting input), or red outline (stopped unexpectedly), plus a green **N** badge for simulated NotchAI alerts.
- **Live Weather & FreeBuff Credits**: Automatic real-time local weather for widgets and FreeBuff/Codebuff credit balance lookup in AI Usage.

### Improved
- **Automatic Liquid Glass Wallpaper Sync**: Fixed per-widget glass caching so desktop widgets instantly re-sample the new wallpaper without needing to drag them.
- **Real Active Mic Detection & Timer**: Queries live CoreAudio capture sessions and browser tab titles (Gemini, Discord, Google Meet, etc.), keeps the elapsed timer counting continuously, and holds for 4.5s after speech pauses.
- **AI Token Cost Calculation**: Added accurate pricing for Gemini/Neon/Antigravity, Claude, OpenAI/Codex, DeepSeek, Qwen, and Llama models.
- **Interactive Date & Song Widgets**: Working Prev / Play-Pause / Next buttons, draggable seek bars, and instant redraws when changing widget or appearance settings.
- **Home Screen Stability & Crisp Text Scaling**: Fixed desktop right-click menu auto-hide glitches, instant idle on close, fullscreen latch sticking, notification orange-dot clearing, Discord icon sizing, and dynamic button widths for larger font scales.

## v0.5.138 — 2026-11-30

### Install once, update automatically

- **Windows:** the new single-file `OpenPixel-Setup-v0.5.138.exe` contains the self-contained .NET 10 runtime, OpenPixel itself, and every managed/native dependency. No separate runtime, DLL folder, or extract step is required.
- **Android:** the latest `main.apk` is built from the same version and installed normally.
- Both apps check GitHub Releases and update in place. Once this version is installed, future Windows and Android updates are automatic; there is no need to download future installers or APKs manually.
- The Windows updater now checks every 10 minutes, stages the payload, restarts OpenPixel after a clean copy, and shows an **Update installed** notice.

### Added

- Optional daily **Star OpenPixel on GitHub** reminder. It appears in the Notifications tab, is available from the tray and Settings → About, and never locks or unlocks a feature.
- Real source-app artwork on the music card (Spotify, YouTube, Media Player, and others), with a music-note fallback when no icon is available.
- Real icons and friendly aliases for coding-agent notifications, including Claude Code, Codex, Freebuff, Antigravity, and Hermes.
- Desktop-focus-aware resting notch behavior: the full island stays on the desktop while apps, flyouts, and the Start menu use the slim strip. Auto-hide now controls the slim strip and remains clickable.
- More accurate game detection and real per-process FPS telemetry, so fullscreen browsers, chat apps, editors, and media players do not trigger the game strip.

### Improved

- Smoother notch sizing, slimmer layout behavior, and clearer FPS placeholders when telemetry is unavailable.
- Better music-card contrast on album-colour backgrounds.
- Liquid Glass rendering fixes for Settings, widgets, and screenshot mode, including avoiding self-capture artefacts.
- More reliable coding-agent completion alerts that require sustained work instead of treating an idle prompt as a finished task.
- Settings search, version labels, and notification icon caching are now kept in sync with the running build.

### Build and source

- `version.txt` is the shared source of truth for the Windows assembly, Android APK, installer, and in-app version labels.
- Added the reproducible Inno Setup installer definition at `installer/OpenPixel.iss`.
- `release.ps1` now compiles the single-file Windows setup automatically and attaches it alongside the automatic-update ZIP and optional APK. Installer version and payload path are passed into Inno Setup for each release.
- Source is published for inspection and private personal use under the repository's source-available [LICENSE](LICENSE). It is not open-source software, and compiled artifacts are excluded from the repository.
