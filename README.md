<p align="center">
  <img src="Images/openpixel-logo.webp" alt="OpenPixel logo" width="180" />
</p>

<h1 align="center">OpenPixel</h1>

<p align="center">
  <strong>Dynamic Island & Liquid Glass widgets for Windows, with a wireless Android deck.</strong>
</p>

<p align="center">
  <img alt="Windows 10/11" src="https://img.shields.io/badge/Windows-10%2F11-0078D4?logo=windows&logoColor=white" />
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white" />
  <img alt="Rust Native" src="https://img.shields.io/badge/Rust-Native%20Engine-DEA584?logo=rust&logoColor=black" />
  <img alt="Android 9.0+" src="https://img.shields.io/badge/Android-9.0%2B-3DDC84?logo=android&logoColor=white" />
  <a href="https://github.com/JustNightt/OpenPixel"><img alt="Star on GitHub" src="https://img.shields.io/badge/Star%20on%20GitHub-OpenPixel-181717?logo=github&logoColor=white" /></a>
</p>

<p align="center">
  Windows app <code>v0.5.142</code> &nbsp;·&nbsp; Android deck <code>v0.5.138</code>
</p>

**OpenPixel** is a native Windows 10/11 Dynamic Island, optical Liquid Glass desktop widget suite, and bottom-docked taskbar notch built in **C# / .NET 10 + Rust** (`openpixel_native` + `PublishReadyToRun`) for ultra-fast cold boot times, crisp high-framerate animations, and lower CPU usage, paired with **OpenPixel Deck** (`main.apk`) for wireless Android control over Private Wi-Fi.

> **Automatic Updates Built-In (`v0.5.138+`):** Install the Windows setup or Android APK **once**. Both apps check GitHub Releases and update themselves in place from then on—there is no need to manually download future installers or APKs.

## Contents

- [Showcase](#showcase)
- [Highlights](#highlights)
- [Windows Desktop Features](#windows-desktop-features)
- [Android Companion App](#android-companion-app)
- [Installation](#installation)
- [Support the Project](#support-the-project)

---

## Showcase

### Dynamic Notch, Live Synced Lyrics & Fullscreen Lyrics Mode

<p align="center">
  <img src="Images/showcase-notch.jpg" alt="OpenPixel Dynamic Notch" width="100%" />
</p>

<table>
  <tr>
    <td align="center" width="50%">
      <strong>Seamless In-Notch Karaoke Lyrics &amp; Animated Gradient</strong><br />
      <img src="Images/showcase-lyrics-notch.jpg" alt="OpenPixel In-Notch Synced Lyrics" width="100%" />
    </td>
    <td align="center" width="50%">
      <strong>Built-In Fullscreen BetterLyrics Mode (Horizontal &amp; Vertical Monitors)</strong><br />
      <img src="Images/showcase-lyrics-fullscreen.jpg" alt="OpenPixel Fullscreen Synced Lyrics" width="100%" />
    </td>
  </tr>
</table>

### Live Interactive Settings & Appearance

<p align="center">
  <img src="Images/showcase-settings.png" alt="OpenPixel Settings and Live Preview" width="100%" />
</p>

### Optical Liquid Glass Desktop Widgets & Custom Date

<p align="center">
  <img src="Images/showcase-widgets.jpg" alt="OpenPixel Liquid Glass Widgets and Custom Date" width="100%" />
</p>

### Built-In Developer & Productivity Modules

<table>
  <tr>
    <td align="center" width="50%">
      <strong>Expanded Glass Terminal</strong><br />
      <img src="Images/showcase-terminal.png" alt="OpenPixel Expanded Glass Terminal" width="100%" />
    </td>
    <td align="center" width="50%">
      <strong>Full-Year GitHub Contributions &amp; Year Switcher</strong><br />
      <img src="Images/showcase-github.png" alt="OpenPixel Full-Year GitHub Contributions" width="100%" />
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <strong>Local AI Assistant</strong><br />
      <img src="Images/showcase-ai-chat.png" alt="OpenPixel Local AI Assistant" width="100%" />
    </td>
    <td align="center" width="50%">
      <strong>Local AI Usage &amp; Token Monitor</strong><br />
      <img src="Images/showcase-ai-usage.png" alt="OpenPixel AI Usage Monitor" width="100%" />
    </td>
  </tr>
</table>

### GTA-Style Radial File Converter

<p align="center">
  <img src="Images/showcase-radial-converter.png" alt="OpenPixel Radial File Converter Wheel" width="380" />
</p>
<p align="center">
  <sub>Select any file in Windows File Explorer and hold <code>Alt+Q</code> (customizable in Settings) to convert images, videos, audio, data/text files, PDFs, or archives right at your cursor.</sub>
</p>

---

## Highlights

- **Rust Native Accelerator + ReadyToRun**: Offloads backdrop hashing, perceptual luminance sampling, and frosted glass blur into a zero-dependency native Rust engine (`openpixel_native`) paired with `.NET 10 PublishReadyToRun` — delivering dramatically faster cold boot times, smoother high-framerate animations, and sharper visual quality.
- **Single-File Portable Windows Executable**: Everything (including the `.NET 10` runtime, SkiaSharp, and the Rust native engine) is bundled cleanly inside one self-contained `OpenPixel.exe` — zero separate `.NET` download or loose DLL clutter required.
- **100% Local-First & Private**: Zero accounts, zero cloud servers, zero telemetry. All settings, clipboard history, paired device tokens, and TLS certificates stay on your PC and phone.
- **Native Windows App + Custom Uninstaller**: Registers directly in your **Windows Start Menu** and **Settings → Apps → Installed apps** so you can open OpenPixel anytime, and ships with a built-in custom **OpenPixel Uninstaller** (`OpenPixel.exe --uninstall`).
- **Automatic OTA Updates**: Checks GitHub Releases automatically on both Windows and Android (zero Google Play Store dependency).

---

## Windows Desktop Features

- **Adaptive Liquid Glass & 11 Surface Themes**: `LiquidGlass`, `CandyGlass`, `Acrylic`, `Black`, `PureBlack`, `Graphite`, `PureWhite`, `Rose`, `Lavender`, `Peach`, and `Sakura`, with curved-bezel optical refraction and Apple-style real-time backdrop luminance adaptation so text stays razor-sharp over both dark wallpapers and bright white windows.
- **Customizable & Reorderable Notch Modules**: Toggle and reorder any module in **Settings → Island**, with automatic fullscreen hiding and a sleek idle strip over active apps.
- **Dynamic Notch & Media Controls**: Real Windows SMTC integration, transparent media app badges, blurred album-color resting wash, 6-strip distorted hover backdrop, Spotify/YouTube `↻ Loop`, single-step cover transitions, and synced LRCLIB lyrics.
- **Expanded Terminal & Full-Year GitHub Graph**: Dynamic wide notch expansion for inline PowerShell/CMD sessions and a full 53-week GitHub contribution graph with a `‹ YYYY ›` year switcher.
- **Local AI Assistant & Token Monitor**: Auto-detects installed local AI tools (`Claude`, `ChatGPT/Codex`, `Gemini`, `Freebuff`, `Ollama`), runs CLIs headlessly in the notch (or connects via Credential Manager API keys), and tracks local token usage across models with a scrollable breakdown.
- **GTA-Style Radial File Converter**: Hold `Alt+Q` (customizable) over any selected file in Windows File Explorer to summon a theme-matched radial conversion wheel supporting Images (`.png`, `.jpg`, `.jpeg`, `.ico`, `.webp`, `.bmp`), Videos (`.mp4`, `.mkv`, `.webm`, `.mov`, `.gif`, `.mp3`), Audio (`.mp3`, `.wav`, `.flac`, `.ogg`, `.m4a`), Data/Text (`.json`, `.txt`, `.md`, `.csv`, `.tsv`, `.xml`, `.yaml`, `.html`), PDFs, and `.zip` extraction.
- **Interactive Desktop Wallpaper Picker**: Press `Ctrl+Alt+W` (customizable) for a transparent Matuwall-inspired floating thumbnail carousel directly over your desktop with arrow/wheel browsing, `Apply`, `Random`, and `Fit` controls.
- **Optical Liquid Glass Desktop Widgets**: Pin **World Clock**, **Focus Timer**, **System Stats**, **Weather**, **Today**, **To-Do**, **Photos**, **Batteries**, and **Custom Date** (`Anurati` + `Quicksand`) with resize handles, direct wallpaper sampling, and `+` snap guides.
- **macOS-Style Custom Bottom Taskbar**: Matches your active notch theme with Gaussian dock magnification, whole-dock hover lift, clean UWP/system app icons without shortcut arrows, automatic native taskbar hiding, and a detached watchdog that restores your original Windows taskbar if OpenPixel is ended in Task Manager.
- **Clipboard, File Shelf & Tools**: Categorized clipboard history (`All`, `Text`, `Images`, `Snippets`), two-way drag-and-drop File Shelf, inline notch Reminders, color picker, screenshot tools, and MP4 screen recording.

---

## Android Companion App

**OpenPixel Deck** (`main.apk`) turns your Android phone into a wireless remote for your PC.

- **Private Wi-Fi QR Pairing**: Scan the QR code shown in OpenPixel on the same Private Wi-Fi network with interactive PC approval, SHA-256 TLS certificate pinning, and Android KeyStore AES-GCM token storage.
- **Frosted Deck UI**: Embedded Geist typography, song-color gradient backdrop, floating frosted bottom pill bar across **Now**, **Pad**, **Apps**, **Modes**, and **PC**.
- **Wireless Trackpad & Keyboard (`Pad`)**: Low-latency UDP trackpad with radial cyan dot-matrix touch indicator, `Left` / `Right` / Keyboard bar, and floating text input.
- **Modes (`Game`, `Present`, `Movie`, `Work`) & PC Power**: 1-tap shortcuts, slideshow clicker with live timer, live CPU/GPU/RAM telemetry, Lock/Sleep/Restart/Shut down, and Wake-on-LAN.

---

## Installation

### Windows (`OpenPixel-Setup-v0.5.138.exe`)

1. Download **`OpenPixel-Setup-v0.5.138.exe`** from [Releases](https://github.com/JustNightt/OpenPixel/releases/latest) and run it. The single setup file contains the self-contained **.NET 10** runtime and every dependency—no separate runtime or DLLs are needed.
2. OpenPixel installs per-user, creates your **Start Menu** shortcuts and **Windows Installed Apps** entry, then opens. Future releases install automatically in the background.

### Android (`main.apk`)

1. Download and install **`main.apk`** from [Releases](https://github.com/JustNightt/OpenPixel/releases/latest) (Android 9.0+ / API 28+).
2. Open **PC Deck** in Windows OpenPixel and scan the QR code on the same Private Wi-Fi network. Future releases update in place through the app.

---

## Support the Project

OpenPixel is free and local-first: no accounts, no cloud servers and no feature gates. If it is useful to you, you can [star OpenPixel on GitHub](https://github.com/JustNightt/OpenPixel). Starring is optional and never unlocks or locks anything.

The source is available for inspection and private personal use under the repository's [LICENSE](LICENSE). OpenPixel is **source-available, not open-source software**. Compiled DLLs, EXEs, APKs, and ZIPs are excluded from Git and distributed through Releases.

---

<p align="center">
  <sub>OpenPixel · native Windows + Android companion · built with C# / .NET 10</sub>
</p>
