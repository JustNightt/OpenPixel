<p align="center">
  <img src="Images/openpixel-logo.webp" alt="OpenPixel logo" width="160" />
</p>

<h1 align="center">OpenPixel</h1>

<p align="center">
  <strong>Dynamic Island, Liquid Glass widgets &amp; macOS Dock for Windows — with wireless Android &amp; iOS companion apps.</strong>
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
  Windows app <code>v0.5.152</code> &nbsp;·&nbsp; Android deck <code>v0.5.152</code> &nbsp;·&nbsp; iOS Web Deck <code>v0.5.152</code> &nbsp;·&nbsp; <a href="https://discord.gg/wtTcA6WaaK"><strong>Join our Discord</strong></a>
</p>

**OpenPixel** is a native Windows 10/11 Dynamic Island, optical Liquid Glass desktop widget suite, and custom bottom taskbar / macOS Dock built in **C# / .NET 10 + Rust** (`openpixel_native`) for fast boot times, smooth high-refresh-rate animations, and low memory usage, paired with **OpenPixel Deck** (`main.apk` for Android and the local Wi-Fi Web Deck for iOS).

> **OpenPixel is not affiliated with, endorsed by, or associated with NotchPixel or Apple Inc. in any way.** It is an independent, free, direct alternative built from scratch.

> **Automatic Updates Built-In:** Install the Windows app or Android APK **once**. Both apps check GitHub Releases and update themselves in place from then on—no need to manually download future builds.

## Contents

- [Showcase](#showcase)
  - [macOS Dock](#macos-dock)
  - [Desktop Widgets](#desktop-widgets)
  - [Media, Web & Widgets](#media-web--widgets)
  - [Productivity & Quick Tools](#productivity--quick-tools)
  - [Phone, Calls, Discord & Memory](#phone-calls-discord--memory)
  - [Developer & AI Suite](#developer--ai-suite)
  - [Wallpapers](#wallpapers)
- [Highlights](#highlights)
- [Windows Desktop Features](#windows-desktop-features)
- [Android Companion App](#android-companion-app)
- [iPhone & iPad Companion App (iOS)](#iphone--ipad-companion-app-ios)
- [Installation](#installation)
- [Community & Contributing](#community--contributing)
- [Support the Project](#support-the-project)

---

## Showcase

### macOS Dock

<p align="center">
  <img src="Images/taskbar-macos-dock.jpg" alt="OpenPixel Liquid Glass macOS Dock" width="95%" />
</p>
<p align="center">
  <sub>Smoked Liquid Glass macOS Dock with Gaussian magnification, live hover previews, exact Windows taskbar pinning order, and optional Recycle Bin.</sub>
</p>

### Desktop Widgets

<p align="center">
  <img src="Images/showcase-widgets.jpg" alt="OpenPixel Optical Liquid Glass Desktop Widgets" width="95%" />
</p>
<p align="center">
  <sub>Optical Liquid Glass desktop widgets with Custom Date, Minimal Clock, Vinyl Player, Album Cover, Live Lyrics, Weather, Focus Timer, System Stats, Batteries, and more.</sub>
</p>

### Media, Web & Widgets

<table>
  <tr>
    <td align="center" width="50%">
      <strong>Music Player</strong><br />
      <img src="Images/notch-music.jpg" alt="OpenPixel Music Player Tab" width="100%" /><br />
      <sub>SMTC media controls, Loop, volume, lyrics &amp; fullscreen mode</sub>
    </td>
    <td align="center" width="50%">
      <strong>Web Apps (Mini Browser)</strong><br />
      <img src="Images/notch-web.jpg" alt="OpenPixel Web Apps Tab" width="100%" /><br />
      <sub>YouTube Music, YouTube, Spotify &amp; custom sites with favicons</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <strong>Widgets Grid</strong><br />
      <img src="Images/notch-widgets.jpg" alt="OpenPixel Widgets Grid Tab" width="100%" /><br />
      <sub>Live clock, network throughput, calendar &amp; countdown — pin any widget</sub>
    </td>
    <td align="center" width="50%">
      <strong>Notifications</strong><br />
      <img src="Images/notch-notifications.jpg" alt="OpenPixel Notifications Tab" width="100%" /><br />
      <sub>Native Windows toast replacement, phone alerts &amp; AI agent status</sub>
    </td>
  </tr>
</table>

### Productivity & Quick Tools

<table>
  <tr>
    <td align="center" width="50%">
      <strong>File Shelf</strong><br />
      <img src="Images/notch-shelf.jpg" alt="OpenPixel File Shelf Tab" width="100%" /><br />
      <sub>Two-way drag-and-drop shelf with instant Send to Phone QR</sub>
    </td>
    <td align="center" width="50%">
      <strong>Clipboard History</strong><br />
      <img src="Images/notch-clipboard.jpg" alt="OpenPixel Clipboard History Tab" width="100%" /><br />
      <sub>Categorized text, image &amp; snippet history — click to copy back</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <strong>Quick Launcher &amp; Capture</strong><br />
      <img src="Images/notch-launcher.jpg" alt="OpenPixel Quick Launcher Tab" width="100%" /><br />
      <sub>Screenshot, Snip, Record, 6 Quick Launch slots &amp; recent captures</sub>
    </td>
    <td align="center" width="50%">
      <strong>Wallpapers</strong><br />
      <img src="Images/notch-wallpapers.jpg" alt="OpenPixel Wallpapers Tab" width="100%" /><br />
      <sub>Desktop Picker, per-monitor video wallpapers, fit modes &amp; rotation</sub>
    </td>
  </tr>
</table>

### Phone, Calls, Discord & Memory

<table>
  <tr>
    <td align="center" width="50%">
      <strong>Phone Deck</strong><br />
      <img src="Images/notch-phone-deck.jpg" alt="OpenPixel Phone Deck Tab" width="100%" /><br />
      <sub>Private Wi-Fi pairing code, QR link &amp; quick deck mode controls</sub>
    </td>
    <td align="center" width="50%">
      <strong>Calls &amp; Microphone</strong><br />
      <img src="Images/notch-calls.jpg" alt="OpenPixel Calls and Microphone Tab" width="100%" /><br />
      <sub>Live mic level, one-click mute, device checks &amp; camera test</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <strong>Discord Voice</strong><br />
      <img src="Images/notch-discord.jpg" alt="OpenPixel Discord Tab" width="100%" /><br />
      <sub>Quick-join voice channels, Mute, Deafen, VAD/PTT, Krisp &amp; output volume</sub>
    </td>
    <td align="center" width="50%">
      <strong>Memory &amp; Storage Optimizer</strong><br />
      <img src="Images/notch-memory.jpg" alt="OpenPixel Memory and Storage Tab" width="100%" /><br />
      <sub>One-click RAM trim, top memory apps &amp; temp/cache cleaner</sub>
    </td>
  </tr>
</table>

### Developer & AI Suite

<table>
  <tr>
    <td align="center" width="50%">
      <strong>Integrated Terminal</strong><br />
      <img src="Images/notch-terminal.jpg" alt="OpenPixel Terminal Tab" width="100%" /><br />
      <sub>Tabbed PowerShell &amp; CMD sessions right inside the notch</sub>
    </td>
    <td align="center" width="50%">
      <strong>GitHub Contributions</strong><br />
      <img src="Images/notch-github.jpg" alt="OpenPixel GitHub Tab" width="100%" /><br />
      <sub>Full 53-week contribution graph, year switcher &amp; pinned repos</sub>
    </td>
  </tr>
  <tr>
    <td align="center" width="50%">
      <strong>AI Assistant</strong><br />
      <img src="Images/notch-ai-assistant.jpg" alt="OpenPixel AI Assistant Tab" width="100%" /><br />
      <sub>Claude, ChatGPT, Gemini, Freebuff, Ollama &amp; See Screen support</sub>
    </td>
    <td align="center" width="50%">
      <strong>AI Usage &amp; Token Monitor</strong><br />
      <img src="Images/notch-ai-usage.jpg" alt="OpenPixel AI Usage Tab" width="100%" /><br />
      <sub>Today / 7 Days / All-Time token &amp; cost breakdown by model</sub>
    </td>
  </tr>
</table>

---

## Highlights

- **Rust Native Accelerator**: Offloads backdrop hashing, perceptual luminance sampling, and frosted glass blur into a zero-dependency native Rust engine (`openpixel_native`) paired with `.NET 10` for crisp high-refresh animations and low resource usage.
- **Single-File Portable Windows Executable**: Everything (including the `.NET 10` runtime, SkiaSharp, and the Rust native engine) is bundled cleanly inside one self-contained `openpixel.exe` — zero separate `.NET` download or loose DLL clutter required.
- **100% Local-First & Private**: Zero accounts, zero cloud servers, zero telemetry. All settings, clipboard history, paired device tokens, and TLS certificates stay on your PC and phone.
- **Native Windows App + Custom Uninstaller**: Registers directly in your **Windows Start Menu** and **Settings → Apps → Installed apps**, with a built-in custom uninstaller (`openpixel.exe --uninstall`).
- **Automatic OTA Updates**: Checks GitHub Releases automatically on both Windows and Android.

---

## Windows Desktop Features

- **Quick Start Command Palette (`Alt + Space`)**: Raycast-inspired floating command palette powered by Rust app scanning, fuzzy ranking, and expression/unit evaluation.
- **macOS-Style Quick Look (`Space`)**: Press `Space` over supported images, videos, text/code, audio, or PDFs in File Explorer for an instant preview with click-outside dismissal.
- **Easy Snap Per-Monitor Window Zones (`Shift` + Drag)**: Customizable per-monitor window snapping layouts computed in Rust.
- **Native Windows Toast Replacement & Auto-Hide Polish**: Replaces native Windows 10/11 banners inside the notch, with toggleable top-left mic indicator dot and rock-steady auto-hide.
- **High-Hz VSync Animations & Liquid Glass**: Hardware `DwmFlush()` animation pump supporting 120Hz/144Hz/240Hz+ monitors across 11 surface themes (`LiquidGlass`, `CandyGlass`, `Acrylic`, `Black`, `PureBlack`, `Graphite`, `PureWhite`, `Rose`, `Lavender`, `Peach`, `Sakura`).
- **Custom Bottom Taskbar & macOS Dock**: Switch between OpenPixel Taskbar and floating macOS Dock with Gaussian magnification, multi-window hover previews, exact Windows pinned order, drag-to-reorder, and live Recycle Bin.
- **Dynamic Notch & Media Controls**: Real Windows SMTC integration, transparent media app badges, Spotify/YouTube `↻ Loop`, Vinyl Player, Album Cover, and synced LRCLIB lyrics.
- **Peripheral & Laptop Batteries**: Smart desktop detection (never shows a fake laptop battery on desktops) plus wireless peripheral battery scanning via Windows PnP & XInput.
- **Expanded Terminal & Full-Year GitHub Graph**: Tabbed PowerShell/CMD terminal and 53-week GitHub contribution graph with `‹ YYYY ›` year switcher and pinned repositories.
- **Local AI Assistant & Token Monitor**: Auto-detects local AI tools (`Claude`, `ChatGPT/Codex`, `Gemini`, `Freebuff`, `Ollama`) and tracks token usage/costs across models in the background.
- **GTA-Style Radial File Converter (`Alt + Q`)**: Theme-matched radial conversion wheel for images, videos, audio, data/text, PDFs, and `.zip` archives.
- **Wallpapers & Live Video**: Interactive desktop wallpaper carousel (`Ctrl + Alt + W`), per-monitor live video wallpapers, fit modes, and automatic rotation.
- **Clipboard, File Shelf & Tools**: Categorized clipboard history (`All`, `Text`, `Images`, `Snippets`), two-way drag-and-drop File Shelf, color picker, screenshot/snip tools, and screen recording.

---

## Android Companion App

**OpenPixel Deck** (`main.apk`) turns your Android phone into a wireless remote for your PC.

- **Private Wi-Fi QR Pairing**: Scan the QR code shown in OpenPixel on the same Private Wi-Fi network with interactive PC approval, SHA-256 TLS certificate pinning, and Android KeyStore AES-GCM token storage.
- **Frosted Deck UI**: Song-color gradient backdrop with floating pill bar across **Now**, **Pad**, **Apps**, **Modes**, and **PC**.
- **Wireless Trackpad & Keyboard (`Pad`)**: Low-latency UDP trackpad with cyan dot-matrix indicator, `Left` / `Right` / Keyboard bar, and floating text input.
- **Phone Notification Mirroring & Auto Verification Codes**: Relays phone notifications and SMS/app verification codes (OTPs) straight to the Windows notch.

---

## iPhone & iPad Companion App (iOS)

**OpenPixel Deck for iOS** is an installable Liquid Glass Web App served directly from your Windows PC over local Wi-Fi—matching the Android OpenPixel Deck app with **no App Store, no sideloading, and no 7-day expiry**.

- **Audio-Synced Backdrop & Media**: Dynamic album-art color gradient + smooth waveform backdrop, seek/volume sliders, transport controls, and iOS Lock Screen `MediaSession` controls.
- **Dot-Matrix Trackpad & Keyboard (`Pad`)**: Responsive multi-touch cursor pad, drag-lock, two-finger scroll/right-click, `Left` / `Right` buttons, `Copy` / `Paste` / `Undo`, and floating `Type to PC` bar.
- **Apps, Modes & PC Control**: Launch PC apps with real icons; **Game**, **Present**, **Movie**, and **Work** decks; live CPU/GPU/RAM telemetry; **Lock / Sleep / Restart / Shut down**; **Wake-on-LAN**; **Clean RAM / Temp**; **PC Shelf**; **PC Clipboard** & **PC To-Do** sync.
- **Verification Codes (SMS & Emails) + Apple Shortcuts**: Paste any OTP/message or connect Apple's built-in **Shortcuts** automation to forward incoming SMS/Email codes hands-free.

---

## Installation

### Windows (`openpixel.exe`)

1. Download **`openpixel.exe`** from [Releases](https://github.com/JustNightt/OpenPixel/releases/latest) and run it. The single self-contained executable bundles the **.NET 10** runtime, SkiaSharp, WebView2 loader, and Rust `openpixel_native` engine—no separate runtime or loose DLLs needed.
2. OpenPixel installs per-user, creates your **Start Menu** shortcuts and **Windows Installed Apps** entry, then opens. Future releases update automatically in the background.

### Android (`main.apk`)

1. Download and install **`main.apk`** from [Releases](https://github.com/JustNightt/OpenPixel/releases/latest) (Android 9.0+ / API 28+).
2. Open **Phone → Link → Link PC** in Windows OpenPixel and scan the QR code on the same Private Wi-Fi network.

### iPhone & iPad (iOS — No App Store Required)

1. Make sure **`openpixel.exe`** is running on your Windows PC and connect your iPhone/iPad to the **same Private Wi-Fi network**.
2. In Windows OpenPixel, click the **Phone** tab → click **`Link`** → select the **`iOS App`** tab at the top of the QR card.
3. Point your iPhone **Camera** at the QR code and tap the link to open OpenPixel Deck in Safari *(it pairs automatically)*.
4. In **Safari**, tap the **three dots (`···`) / Share** button → tap **Add to Home Screen** → tap **Add**. Launch **OpenPixel** from your Home Screen anytime like a native app.
5. *(Optional — Auto-Forward SMS & Email Verification Codes)*: Inside the iPhone app, open **PC → Verification Codes (SMS & All Emails)** and tap **Copy Shortcuts URL**. Open Apple **Shortcuts** → **Automation → `+` → Message** *(or Email)* → set to **Run Immediately** → add **Get Contents of URL** and paste your link with **Shortcut Input** attached after `text=`.

---

## Community & Contributing

- **Join the OpenPixel Discord:** [https://discord.gg/wtTcA6WaaK](https://discord.gg/wtTcA6WaaK) — get support, share themes/setups, report bugs, and suggest features.
- **Want to contribute?** Please read [CONTRIBUTING.md](CONTRIBUTING.md) first. Unsolicited pull requests are not merged—message **`justnightt`** on Discord or email **[aawab2755@gmail.com](mailto:aawab2755@gmail.com)** before opening a PR.

---

## Support the Project

OpenPixel is free and local-first: no accounts, no cloud servers, and no feature gates. If it is useful to you, you can [star OpenPixel on GitHub](https://github.com/JustNightt/OpenPixel) or [join our Discord](https://discord.gg/wtTcA6WaaK).

The source is available for inspection and private personal use under the repository's [LICENSE](LICENSE). OpenPixel is **source-available, not open-source software**. Compiled DLLs, EXEs, APKs, and ZIPs are excluded from Git and distributed through Releases.

---

<p align="center">
  <sub>OpenPixel · native Windows + Android &amp; iOS companion · built with C# / .NET 10 + Rust</sub>
</p>
