<div align="center">

# OpenReplay

**An ultra-lightweight instant-replay & clipping tool for Windows.**

Capture the last moments of your screen with a single hotkey — GPU-encoded, buffered in RAM, saved only when you ask.

<br/>

![Windows](https://img.shields.io/badge/Windows-10%20%2F%2011-0078D4?style=for-the-badge&logo=windows&logoColor=white)
![Rust](https://img.shields.io/badge/Rust-Core-000000?style=for-the-badge&logo=rust&logoColor=white)
![Tauri](https://img.shields.io/badge/Tauri-v2-24C8D8?style=for-the-badge&logo=tauri&logoColor=white)
![React](https://img.shields.io/badge/React-19-20232A?style=for-the-badge&logo=react&logoColor=61DAFB)
![License](https://img.shields.io/badge/License-MIT-2ea44f?style=for-the-badge)

<br/>

<sub>Replay buffer • GPU hardware encoding • Global hotkeys • In-game HUD overlay • Zero always-on disk writes</sub>

</div>

---

## Why OpenReplay?

OpenReplay is built for one job: **save the last few seconds/minutes of what just happened** — fast, reliably, and with minimal overhead.

Instead of recording huge videos to disk all the time, OpenReplay keeps an encoded rolling buffer in memory. When something clip-worthy happens, press a hotkey and the buffer is muxed into a ready-to-share MP4.

- **Instant replay workflow** — keep playing, clip after the moment happens.
- **GPU-first encoding** — NVENC / AMF / QuickSync via FFmpeg (software fallback is optional).
- **RAM ring buffer** — no constant disk recording while buffering.
- **Windows-native capture** — Windows Graphics Capture (WGC) + WASAPI audio.
- **Built for games** — global hotkeys, overlay HUD, toast/chime feedback, no-focus-steal overlay.

---

## Features

### Capture & Encoding
- **Windows Graphics Capture (WGC)** screen capture with per-monitor selection and optional cursor capture.
- **Hardware-accelerated encoding** through FFmpeg:
  - NVIDIA **NVENC** (`h264_nvenc`)
  - AMD **AMF** (`h264_amf`)
  - Intel **QuickSync** (`h264_qsv`)
  - Optional **libx264** software fallback (off by default)
- **Configurable output quality**: resolution (Native / 1080p / 720p), FPS (30 / 60), bitrate.
- **Low-overhead pacing**: capture is throttled to the configured FPS.

### Audio
- **System audio** capture via WASAPI loopback.
- **Microphone** capture (optional) as a separate track.
- Independent audio tracks muxed into the final clip (system + mic).
- Configurable audio bitrate / mic gain.

### Replay Buffer
- **Circular in-RAM GOP ring buffer** (encoded fragments only).
- **No continuous disk writes** while buffering.
- Configurable replay window (presets like 15s / 30s / 60s / 2m / 5m).
- Atomic clip writing (`.tmp` then rename) to avoid corrupt outputs.

### Clipping & Overlay UX
- **Global hotkeys** (Win32 `RegisterHotKey`) that work even in fullscreen games.
- **In-game HUD overlay** (always-on-top, transparent, click-through/pill mode, auto-hide).
- **Save toast** ("Clip Saved") with optional chime for instant confirmation.
- Overlay/toast windows are excluded from capture (`WDA_EXCLUDEFROMCAPTURE`) and configured not to steal focus (`WS_EX_NOACTIVATE`).

### Clip Gallery
- Built-in **clip gallery** with preview playback.
- **Trim without re-encoding** (stream copy) for fast edits.
- **Copy to clipboard as a real file** (`CF_HDROP`) — paste directly into Discord / Explorer.
- Reveal in Explorer / open with default app / delete.

### Desktop App Experience
- Modern dark glassmorphism UI (Tauri + React + Tailwind).
- **System tray** integration (Show / Save Clip Now / Open Clips Folder / Quit).
- Close-to-tray behavior (configurable).
- Persistent settings stored locally.
- Local log file for diagnostics.

---

## Default Hotkeys

| Action | Default | Notes |
|---|---:|---|
| Save clip | `Alt+0` | Saves the current replay buffer as an MP4 |
| Toggle overlay HUD | `Alt+9` | Show/hide the in-game overlay controls |

> Hotkeys are fully configurable in **Settings**.  
> Existing configs using the old defaults (`Alt+C` / `Alt+Z`) are migrated automatically to `Alt+0` / `Alt+9`.

---

## How It Works

```text
Windows Graphics Capture (screen) ──┐
                                    ├─> FFmpeg (GPU encoder) ──> fMP4 fragments ──┐
WASAPI loopback (system audio) ─────┤                                              ├─> In-RAM ring buffer
WASAPI mic (optional) ──────────────┘                                              │
                                                                                   │  (Alt+0)
                                                                                   └─> Mux + write MP4 clip
```

**What this means in practice:**
- While idle/buffering, OpenReplay keeps encoded segments in memory.
- No constant "recording file" is growing on disk.
- When you save, it writes only the clip you asked for.

---

## Tech Stack

| Layer | Technology |
|---|---|
| Desktop shell | **Tauri v2** (WebView2 on Windows) |
| Core engine | **Rust** (capture, encoding pipeline, ring buffer, muxing, hotkeys) |
| Frontend | **React 19 + TypeScript + Vite + Tailwind CSS** |
| Capture | **Windows Graphics Capture (WGC)** |
| Audio | **WASAPI** loopback + microphone |
| Encoding / muxing | **FFmpeg** (hardware encoders + stream copy trim) |

---

## Requirements

### To run / build
- **Windows 10 (2004+)** or **Windows 11**
- **WebView2 Runtime** (usually already installed on Windows 11 / modern Windows 10)
- **FFmpeg** available on `PATH` (or placed next to the app executable)
- A GPU/driver stack with a supported hardware encoder (recommended)

### To build from source
- **Rust** stable toolchain (MSVC recommended on Windows)
- **Node.js** LTS
- **npm**

### Recommended FFmpeg
Use a build that includes hardware encoders (NVENC / AMF / QSV).  
A popular option: [BtbN FFmpeg Builds](https://github.com/BtbN/FFmpeg-Builds/releases).

> OpenReplay detects available encoders at runtime. If no usable GPU encoder is found, it can optionally fall back to software encoding (`libx264`) when enabled in Settings.

---

## Quick Start (Development)

### 1) Clone the repository
```bash
git clone <your-repo-url>
cd openReplay
```

### 2) Install frontend dependencies
```bash
npm install
```

### 3) Run the desktop app in dev mode
```bash
npx tauri dev
```

This starts the Vite dev server and launches the Tauri app.

---

## Build (Local)

### Frontend
```bash
npm run build
```

### Rust workspace
```bash
cargo build --workspace
```

### Production bundle (Tauri)
```bash
npx tauri build
```

> The first build may take a while because Rust dependencies (and Tauri bundling tools) need to compile/download.

---

## Usage

1. Launch **OpenReplay**.
2. Pick your monitor, resolution, FPS, bitrate, and audio sources in **Settings**.
3. Let it buffer in the background (tray-friendly).
4. Press **`Alt+0`** right after something awesome happens.
5. Open **Clips** to preview, trim, copy, or share your clip.

### Overlay modes
- **Hidden**: no visible overlay (best for gameplay)
- **Controls**: quick access to presets/save
- **Pill**: compact status view

The overlay is designed to stay out of the way and avoid stealing focus from games.

---

## Project Structure

```text
.
├─ crates/
│  └─ openreplay-core/        # Rust engine (capture, audio, ffmpeg, ring buffer, muxing, hotkeys)
├─ src/                       # React + TypeScript frontend (Dashboard, Gallery, Settings, HUD, Toast)
├─ src-tauri/                 # Tauri v2 shell (windows, tray, commands, app config)
├─ .github/workflows/         # CI build workflow
├─ README.md
└─ LICENSE
```

---

## Architecture (High-Level)

The app is split into a **Tauri-independent Rust core** and a thin desktop/UI shell:

- **`openreplay-core` (Rust)**
  - WGC capture service
  - WASAPI system/mic audio capture
  - FFmpeg encoder process management
  - Fragmented MP4 demux/mux helpers
  - GOP-aligned in-memory ring buffer
  - Global hotkey registration
  - Clip save/trim/copy/open utilities

- **`src-tauri` (Tauri v2)**
  - Window lifecycle (main / overlay / toast)
  - Tray menu + commands
  - Config persistence glue
  - Native window behavior (no-activate, capture exclusion)

- **`src` (React UI)**
  - Dashboard / Gallery / Settings
  - Overlay HUD and toast UI
  - Event-driven status updates

---

## Performance Notes

OpenReplay is designed to stay lightweight during buffering:

- Encoded replay data is stored in a **bounded in-memory ring buffer** (old fragments are evicted when the window is full).
- The app writes clips to disk **only when you save**.
- Capture/encoding runs in native Rust threads/processes (not in the UI thread).
- The frontend is event-driven (no heavy polling loop), and status rendering is throttled/suppressed while the main window is hidden to tray.

> Actual RAM/CPU usage depends on your resolution, FPS, bitrate, buffer length, encoder, and WebView2/runtime overhead. The Dashboard shows live process RAM and ring-buffer usage for transparency.

---

## Troubleshooting

### "No usable GPU encoder was found"
- Confirm `ffmpeg` is installed and available on `PATH`
- Make sure your FFmpeg build includes NVENC/AMF/QSV (depending on your GPU)
- Update GPU drivers
- As a temporary fallback, enable **software fallback** in Settings (higher CPU usage)

### Hotkey does not register
- Another app may already be using the same shortcut
- Change the hotkey in **Settings**
- Check logs for registration errors

### Overlay not visible in a game
- Borderless fullscreen usually works best
- Some exclusive fullscreen modes can bypass/occlude overlay windows
- Try toggling the overlay (`Alt+9`) and check overlay settings

### No system audio / microphone in clips
- Verify the correct default playback device / mic in Windows
- Enable the relevant track in OpenReplay Settings
- WASAPI loopback records from the system's default render device

### Where are logs and config stored?
- Config: `%APPDATA%\OpenReplay\config.json`
- Logs: `%APPDATA%\OpenReplay\openreplay.log`

---

## Privacy

OpenReplay is local-first.

- Clips are saved only to the output folder you choose (default: `Videos\OpenReplay`)
- No telemetry, no cloud upload, no account required
- Overlay/toast helper windows are excluded from screen capture

---

## Roadmap Ideas

- Game/process-aware capture profiles
- Multi-audio-device selection improvements
- More encoder controls (preset, CQ/CRF modes where applicable)
- Clip naming templates / quick share actions
- Optional auto-highlight markers

---

## Contributing

Contributions are welcome.

If you're planning a larger change, open an issue first so we can align on scope and approach.

### Suggested dev workflow
```bash
npm install
npx tauri dev
```

### Before opening a PR
- Keep changes focused and well-scoped
- Prefer clear, user-facing behavior over hidden magic
- Test on Windows (capture + save + gallery + hotkeys)

---

## License

Distributed under the **MIT License**. See [`LICENSE`](./LICENSE) for details.

---

<div align="center">

**OpenReplay** — clip the moment, not your whole session.

</div>
