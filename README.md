<p align="center">
  <img src="Images/openpixel-logo.webp" alt="OpenPixel logo" width="180" />
</p>

<h1 align="center">OpenPixel</h1>

<p align="center">
  <strong>Dynamic Island &amp; Liquid Glass widgets for Windows, with wireless Android &amp; iOS companion apps.</strong>
</p>

<p align="center">
  <img alt="Windows 10/11" src="https://img.shields.io/badge/Windows-10%2F11-0078D4?logo=windows&logoColor=white" />
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white" />
  <img alt="Rust Native" src="https://img.shields.io/badge/Rust-Native%20Engine-DEA584?logo=rust&logoColor=black" />
  <img alt="Android 9.0+" src="https://img.shields.io/badge/Android-9.0%2B-3DDC84?logo=android&logoColor=white" />
  <img alt="iOS 15+" src="https://img.shields.io/badge/iOS-15%2B%20Web%20App-000000?logo=apple&logoColor=white" />
  <a href="https://discord.gg/wtTcA6WaaK"><img alt="Join Discord" src="https://img.shields.io/badge/Discord-Join%20Community-5865F2?logo=discord&logoColor=white" /></a>
  <a href="https://github.com/JustNightt/OpenPixel"><img alt="Star on GitHub" src="https://img.shields.io/badge/Star%20on%20GitHub-OpenPixel-181717?logo=github&logoColor=white" /></a>
  <a href="https://github.com/JustNightt/OpenPixel/releases"><img alt="Total Downloads (Windows + Android)" src="https://img.shields.io/github/downloads/JustNightt/OpenPixel/total?label=Total%20Downloads%20(Win%20%2B%20Android)&color=30D158&logo=github" /></a>
</p>

<p align="center">
  Windows app <code>v0.5.150</code> &nbsp;·&nbsp; Android deck <code>v0.5.150</code> &nbsp;·&nbsp; iOS Web Deck <code>v0.5.150</code> &nbsp;·&nbsp; <a href="https://discord.gg/wtTcA6WaaK"><strong>Join our Discord</strong></a>
</p>

**OpenPixel** is a native Windows 10/11 Dynamic Island, optical Liquid Glass desktop widget suite, and bottom-docked taskbar notch built in **C# / .NET 10 + Rust** (`openpixel_native` + `PublishReadyToRun`) for ultra-fast cold boot times, crisp high-framerate animations, and lower CPU usage, paired with **OpenPixel Deck** (`main.apk`) for wireless Android control over Private Wi-Fi.

> **OpenPixel is not affiliated with, endorsed by, or associated with NotchPixel in any way.** It is an independent, free, direct alternative built from scratch.

> **Automatic Updates Built-In (`v0.5.138+`):** Install the Windows setup or Android APK **once**. Both apps check GitHub Releases and update themselves in place from then on—there is no need to manually download future installers or APKs.

## Contents

- [Showcase](#showcase)
- [New Features (Quick Start, Quick Look & Easy Snap)](#quick-start-quick-look--easy-snap)
- [Highlights](#highlights)
- [Windows Desktop Features](#windows-desktop-features)
- [Android Companion App](#android-companion-app)
- [iPhone & iPad Companion App (iOS)](#iphone--ipad-companion-app-ios)
- [Installation](#installation)
- [Community & Contributing](#community--contributing)
- [Support the Project](#support-the-project)

---

## Showcase

### Quick Start, Quick Look & Easy Snap

#### Quick Start — Raycast-Style Rust Command Palette (`Alt + Space`)

<p align="center">
  <img src="Images/showcase-quick-start.jpg" alt="OpenPixel Quick Start Command Palette" width="100%" />
</p>
<p align="center">
  <sub>Press <code>Alt + Space</code> (customizable in Settings → Keys) to launch apps, run OpenPixel commands, calculate math &amp; units, and search instantly — powered by Rust fuzzy ranking and matched to your active theme.</sub>
</p>

#### Quick Look — macOS-Style Instant File Preview (`Space`)

<p align="center">
  <img src="Images/showcase-quick-look.jpg" alt="OpenPixel Quick Look Instant File Preview" width="100%" />
</p>
<p align="center">
  <sub>Select any supported image, video (MP4, MKV, MOV, WebM, AVI, WMV, and more), code/text file, audio file, or PDF in File Explorer and press <code>Space</code> for an instant macOS-style preview. Click anywhere outside the box or hit <code>Space</code> / <code>Esc</code> to close immediately.</sub>
</p>

#### Easy Snap — Per-Monitor Window Snapping Zones (`Shift` + Drag)

<p align="center">
  <img src="Images/showcase-easy-snap.jpg" alt="OpenPixel Easy Snap Per-Monitor Window Zones" width="100%" />
</p>
<p align="center">
  <sub>Drag any window or pulled-out browser tab and hold <code>Shift</code> (or your custom shortcut) to snap into customizable per-monitor layouts (Priority Grid, 2/3 Columns, 2×2 Grid, Focus Center, and more) computed in Rust.</sub>
</p>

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

- **Quick Start Command Palette (`Alt + Space`)**: Raycast-inspired floating command palette powered by Rust app scanning, fuzzy ranking, and expression/unit evaluation (`op_qs_*`) — follows your active OpenPixel theme with a customizable hotkey in **Settings → Keys**.
- **macOS-Style Quick Look (`Space`)**: Press `Space` over supported images, videos (`mp4`, `mkv`, `mov`, `webm`, `avi`, `wmv`, `m4v`, `flv`, `m2ts`, `mpg`, `3gp`, etc.), text/code, audio, or PDFs in File Explorer (automatically skipping `.iso`, `.apk`, `.exe`, `.zip`) for an instant preview with hardware-accelerated Media Foundation video playback and instant click-outside dismissal.
- **Easy Snap Per-Monitor Window Zones (`Shift` + Drag)**: PowerToys FancyZones-style window snapping for both normal windows and pulled-out browser tabs, with independent layouts and spacing per monitor and a customizable activation shortcut (`Shift`, `Ctrl`, `Alt`, `Right-Click`, or `Always`).
- **Online Friends Widget & Upgraded Discord RPC**: Persistent Discord OAuth2/IPC connection with voice channel quick-join, speaking rings, call timer, PTT, and volume controls, plus a new **Online Friends** desktop widget showing live friends across **Discord**, **Xbox**, and **Steam**.
- **Adaptive Liquid Glass & 11 Surface Themes**: `LiquidGlass`, `CandyGlass`, `Acrylic`, `Black`, `PureBlack`, `Graphite`, `PureWhite`, `Rose`, `Lavender`, `Peach`, and `Sakura`, including real Liquid Glass blur on the slimmer idling notch strip, locked closed-notch sizing across animations, and accurate file-type names in the File Shelf.
- **Customizable & Reorderable Notch Modules**: Toggle and reorder any module in **Settings → Island**, with automatic fullscreen hiding and a sleek idle strip over active apps.
- **Dynamic Notch & Media Controls**: Real Windows SMTC integration, transparent media app badges, blurred album-color resting wash, 6-strip distorted hover backdrop, Spotify/YouTube `↻ Loop`, single-step cover transitions, and synced LRCLIB lyrics.
- **Expanded Terminal & Full-Year GitHub Graph**: Dynamic wide notch expansion for inline PowerShell/CMD sessions and a full 53-week GitHub contribution graph with a `‹ YYYY ›` year switcher.
- **Local AI Assistant & Token Monitor**: Auto-detects installed local AI tools (`Claude`, `ChatGPT/Codex`, `Gemini`, `Freebuff`, `Ollama`), runs CLIs headlessly in the notch (or connects via Credential Manager API keys), and tracks local token usage across models with a scrollable breakdown.
- **GTA-Style Radial File Converter (Rust Liquid Glass)**: Hold `Alt+Q` (customizable) over any selected file in Windows File Explorer to summon a theme-matched radial conversion wheel with Rust-accelerated Liquid Glass backdrop blur, specular rims, and spring hit-testing, supporting Images (`.png`, `.jpg`, `.jpeg`, `.ico`, `.webp`, `.bmp`), Videos (`.mp4`, `.mkv`, `.webm`, `.mov`, `.gif`, `.mp3`), Audio (`.mp3`, `.wav`, `.flac`, `.ogg`, `.m4a`), Data/Text (`.json`, `.txt`, `.md`, `.csv`, `.tsv`, `.xml`, `.yaml`, `.html`), PDFs, and `.zip` extraction.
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
- **Phone Notification Mirroring & Auto Verification Codes**: Automatically mirrors your phone's notifications to the Windows notch, and relays SMS/app verification codes (OTPs) straight to the notch popup with a dedicated animation—even if general notification mirroring is turned off.
- **Live Presence Heartbeat & Guided Setup**: Phone Deck only displays actively connected phones, blocks duplicate pairing while already paired, uses the official OpenPixel launcher icon, and includes a guided Android 13+ notification-access setup helper.

---

## iPhone & iPad Companion App (iOS)

**OpenPixel Deck for iOS** is a full-featured installable Liquid Glass Web App served directly from your Windows PC over local Wi-Fi—matching the Android OpenPixel Deck app 1:1 with **no App Store, no sideloading, and no 7-day expiry**.

- **Audio-Synced Backdrop & Media**: Dynamic album-art color gradient + smooth 2-layer waveform backdrop, seek/volume sliders, transport controls, and iOS Lock Screen `MediaSession` controls.
- **Dot-Matrix Trackpad & Keyboard (`Pad`)**: Responsive multi-touch cursor pad with cyan dot-matrix glow and pointer trail, drag-lock, two-finger scroll/right-click, `Left` / `Right` buttons, `Copy` / `Paste` / `Undo`, and floating `Type to PC` bar.
- **Stream Deck, Modes & PC Control (`Apps`, `Modes`, `PC`)**: Launch PC apps (with real PC app icons) and fullscreen landscape mode; **Game**, **Present**, **Movie**, and **Work** decks; live CPU/GPU/RAM telemetry; Hold-to-confirm **Lock / Sleep / Restart / Shut down**; **Wake-on-LAN** info; **Clean RAM / Temp**; **PC Shelf** downloads; **PC Clipboard** & **PC To-Do** sync; and **Frosted / Auto / Dark / Light** themes.
- **Verification Codes (SMS & Emails) + Apple Shortcuts**: Paste any OTP/message to copy it straight to your PC clipboard + Dynamic Island popup, or connect Apple's built-in **Shortcuts** automation to forward incoming SMS/Email codes hands-free.

---

## Installation

### Windows (`openpixel.exe`)

1. Download **`openpixel.exe`** from [Releases](https://github.com/JustNightt/OpenPixel/releases/latest) and run it. The single self-contained executable bundles the **.NET 10** runtime, SkiaSharp, WebView2 loader, and Rust `openpixel_native` engine—no separate runtime or loose DLLs are needed.
2. OpenPixel installs per-user, creates your **Start Menu** shortcuts and **Windows Installed Apps** entry, then opens. Future releases update automatically in the background.

### Android (`main.apk`)

1. Download and install **`main.apk`** from [Releases](https://github.com/JustNightt/OpenPixel/releases/latest) (Android 9.0+ / API 28+).
2. Open **Phone → Link → Link PC** in Windows OpenPixel and scan the QR code on the same Private Wi-Fi network. Future releases update in place through the app.

### iPhone & iPad (iOS — No App Store Required)

1. Make sure **`openpixel.exe`** is running on your Windows PC and connect your iPhone/iPad to the **same Private Wi-Fi network**.
2. In Windows OpenPixel, click the **Phone** tab → click **`Link`** → select the **`iOS App`** tab at the top of the QR card.
3. Point your iPhone **Camera** at the QR code and tap the link to open OpenPixel Deck in Safari *(it pairs automatically)*.
4. In **Safari**, tap the **three dots (`···`) / Share** button → tap **Add to Home Screen** → tap **Add**. Launch **OpenPixel** from your Home Screen anytime like a native app.
5. *(Optional — Auto-Forward SMS & Email Verification Codes)*: Inside the iPhone app, open **PC → Verification Codes (SMS & All Emails)** and tap **Copy Shortcuts URL**. Open the built-in Apple **Shortcuts** app → **Automation → `+` → Message** *(or Email)* → set to **Run Immediately** → add **Get Contents of URL** and paste your link with **Shortcut Input** attached after `text=`.

---

## Community & Contributing

- **Join the OpenPixel Discord:** [https://discord.gg/wtTcA6WaaK](https://discord.gg/wtTcA6WaaK) — get support, share themes/setups, report bugs, and suggest features (also linked directly inside OpenPixel Settings).
- **Want to contribute?** Please read [CONTRIBUTING.md](CONTRIBUTING.md) first. Unsolicited pull requests are not merged—message **`justnightt`** on Discord or email **[aawab2755@gmail.com](mailto:aawab2755@gmail.com)** before opening a PR to ask for a merge.

---

## Support the Project

OpenPixel is free and local-first: no accounts, no cloud servers and no feature gates. If it is useful to you, you can [star OpenPixel on GitHub](https://github.com/JustNightt/OpenPixel) or [join our Discord](https://discord.gg/wtTcA6WaaK). Starring is optional and never unlocks or locks anything.

The source is available for inspection and private personal use under the repository's [LICENSE](LICENSE). OpenPixel is **source-available, not open-source software**. Compiled DLLs, EXEs, APKs, and ZIPs are excluded from Git and distributed through Releases.

---

<p align="center">
  <sub>OpenPixel · native Windows + Android companion · built with C# / .NET 10</sub>
</p>
