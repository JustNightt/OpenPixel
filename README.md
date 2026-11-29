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
  <img alt="Android 9.0+" src="https://img.shields.io/badge/Android-9.0%2B-3DDC84?logo=android&logoColor=white" />
  <a href="https://github.com/JustNightt/NotchPixel-New"><img alt="GitHub" src="https://img.shields.io/badge/GitHub-NotchPixel--New-181717?logo=github&logoColor=white" /></a>
</p>

<p align="center">
  Windows app <code>v0.5.137</code> &nbsp;·&nbsp; Android deck <code>v0.5.137</code>
</p>

**OpenPixel** is a native Windows 10/11 Dynamic Island, optical Liquid Glass desktop widget suite, and bottom-docked taskbar notch built in C# / .NET 10, paired with **OpenPixel Deck** (`main.apk`) for wireless Android control over Private Wi-Fi.

> **Automatic Updates Built-In (`v0.5.137+`):** Both the Windows app and Android app (`main.apk`) automatically check GitHub Releases and update in-place—after installing this release, you will not need to manually download future updates.

## Contents

- [Showcase](#showcase)
- [Highlights](#highlights)
- [Windows Desktop Features](#windows-desktop-features)
- [Android Companion App](#android-companion-app)
- [Installation](#installation)

---

## Showcase

### Dynamic Notch & Media Controls

<p align="center">
  <img src="Images/showcase-notch.jpg" alt="OpenPixel Dynamic Notch" width="100%" />
</p>

### Live Interactive Settings & Appearance

<p align="center">
  <img src="Images/showcase-settings.png" alt="OpenPixel Settings and Live Preview" width="100%" />
</p>

### Optical Liquid Glass Desktop Widgets & Custom Date

<p align="center">
  <img src="Images/showcase-widgets.jpg" alt="OpenPixel Liquid Glass Widgets and Custom Date" width="100%" />
</p>

---

## Highlights

- **100% Local-First & Private**: Zero accounts, zero cloud servers, zero telemetry. All settings, clipboard history, paired device tokens, and TLS certificates stay on your PC and phone.
- **Native Windows App + Custom Uninstaller**: Registers directly in your **Windows Start Menu** and **Settings → Apps → Installed apps** so you can open OpenPixel anytime, and ships with a built-in custom **OpenPixel Uninstaller** (`OpenPixel.exe --uninstall`).
- **Self-Contained Windows Bundle**: Includes the `.NET 10` runtime and all native DLLs—no separate `.NET` download required, with accurate runtime detection built in.
- **Automatic OTA Updates**: Checks GitHub Releases automatically on both Windows and Android (zero Google Play Store dependency).

---

## Windows Desktop Features

- **Liquid Glass & 11 Surface Themes**: `LiquidGlass`, `CandyGlass`, `Acrylic`, `Black`, `PureBlack`, `Graphite`, `PureWhite`, `Rose`, `Lavender`, `Peach`, and `Sakura`, with curved-bezel optical refraction and instant zero-cooldown rendering.
- **Dynamic Notch & Media Controls**: Real Windows SMTC integration, blurred album-color resting wash, 6-strip distorted hover backdrop, high-contrast playback controls, Spotify/YouTube `↻ Loop`, smooth directional cover swoosh, and synced LRCLIB lyrics.
- **Optical Liquid Glass Desktop Widgets**: Pin **World Clock**, **Focus Timer**, **System Stats**, **Weather**, **Today**, **To-Do**, **Photos**, **Batteries**, and **Custom Date** (`Anurati` + `Quicksand`) with resize handles, direct wallpaper sampling, and `+` snap guides.
- **Flush Bottom-Docked Taskbar Notch**: Matches your active notch theme (including Liquid Glass) with 60fps hover transitions, window previews, system tray, and searchable All-Apps Start Menu.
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

### Windows (`OpenPixel-v0.5.137-win-x64.zip`)

1. Download **`OpenPixel-v0.5.137-win-x64.zip`** from [Releases](https://github.com/JustNightt/OpenPixel/releases/latest) and extract it.
2. Run **`OpenPixel.exe`** (or **`Install-OpenPixel.bat`**) — OpenPixel automatically registers itself in your **Start Menu** and **Windows Installed Apps** so you can launch it anytime or remove it cleanly with the built-in **OpenPixel Uninstaller**.

### Android (`main.apk`)

1. Download and install **`main.apk`** from [Releases](https://github.com/JustNightt/OpenPixel/releases/latest) (Android 9.0+ / API 28+).
2. Open **PC Deck** in Windows OpenPixel and scan the QR code on the same Private Wi-Fi network.

---

<p align="center">
  <sub>OpenPixel · native Windows + Android companion · built with C# / .NET 10</sub>
</p>
