# OpenReplay

**An ultra-lightweight instant-replay & clipping tool for Windows** — pure native C# / .NET 8 / WPF.
No web technologies, no WebView2, no Electron. GPU-encoded replay buffer, global hotkeys,
in-game HUD overlay, and a built-in clip library.

![Windows](https://img.shields.io/badge/Windows-10.0.19041%2B-0078D4?style=for-the-badge&logo=windows&logoColor=white)
![.NET](https://img.shields.io/badge/.NET-8-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)
![WPF](https://img.shields.io/badge/WPF-Native-5C2D91?style=for-the-badge)

## Features

- **Zero-overhead replay buffer** — FFmpeg captures via Desktop Duplication (Direct3D 11),
  WASAPI loopback system audio (plus optional microphone, mixed in) is piped straight to FFmpeg,
  and a hardware GPU encoder (`h264_nvenc` → `h264_amf` → `h264_qsv` → `libx264`, auto-detected
  with live fallback) writes 2-second MP4 segments into a pruned temp ring. Pressing the save
  hotkey stream-copy concats the newest segments — no re-encode, minimal disk writes while buffering.
- **Default 1080p @ 60 FPS, 20 Mbps** — crisp, smooth clips out of the box; fully adjustable
  (buffer 15s–5m, 30/60/120 FPS, Native/1080p/720p, 8–35 Mbps, per-source audio volume).
- **Global hotkeys** that work inside fullscreen and borderless games.
- **Draggable HUD overlay** — solid high-contrast card, `WS_EX_NOACTIVATE` (never steals focus,
  excluded from capture), centered on first open, position remembered. Quick pills for buffer,
  resolution, FPS, bitrate, audio/mic toggles, output folder, hotkey rebinding, and Save.
- **"Clip Saved" toast** — clean card bottom-right above the taskbar (position & sound customizable).
- **Flagship main window** — dark gaming UI with sidebar navigation, clip library with
  FFmpeg-generated thumbnails, duration badges, search & sort, built-in video player
  (play/pause, scrubber, volume), lossless trim (`-c copy`), and one-click
  **Copy for Discord** (pastes the actual video file with Ctrl+V).
- **System tray** — starts on launch, close hides to tray, single-click reopens the main window.
  Optional auto-start with Windows.

## Default Hotkeys

| Action | Hotkey |
|---|---|
| Save clip | `Alt+0` |
| Toggle HUD overlay | `Alt+9` |

Both are rebindable in Settings / HUD and persisted to `%APPDATA%\OpenReplay\config.json`.

## Requirements

- Windows 10 (version 2004 / build 19041) or Windows 11
- [.NET 8 SDK](https://dotnet.microsoft.com/download) to build
- [FFmpeg](https://ffmpeg.org/download.html) on `PATH` (or `ffmpeg.exe` next to the executable);
  a hardware H.264 encoder (NVIDIA NVENC / AMD AMF / Intel QSV) is recommended — software
  `libx264` fallback is automatic

## Build & Run

```powershell
dotnet build -c Release
bin\Release\net8.0-windows\OpenReplay.exe
```

Clips are saved to `Videos\OpenReplay` by default. Settings live in
`%APPDATA%\OpenReplay\config.json`; the temporary segment ring lives in
`%TEMP%\OpenReplay\segments` and is cleaned up automatically.

## Project Structure

```text
OpenReplay.csproj      .NET 8 WPF project (single dependency: NAudio)
App.xaml(.cs)          Tray lifecycle, hotkey dispatch, recorder restart
Recorder.cs            FFmpeg capture/encode pipeline + segment ring + save/trim
Config.cs              Settings, defaults (1080p60) & migration, JSON persistence
HotkeyService.cs       Win32 RegisterHotKey on a message-only window
MainWindow.xaml(.cs)   Sidebar app: Clips Library + player/trimmer + Settings
OverlayWindow.xaml(.cs) Draggable HUD (WS_EX_NOACTIVATE, capture-excluded)
ToastWindow.xaml(.cs)  "Clip Saved" toast
Assets/                App icon (png/ico + OpenFrame SVG source), nav icons (png/svg)
```

## License

Distributed under the **MIT License**. See [`LICENSE`](LICENSE) for details.
