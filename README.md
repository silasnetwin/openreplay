<p align="center">
  <img src="Assets/app-icon.png" width="112" alt="OpenReplay icon">
</p>

<h1 align="center">OpenReplay</h1>

<p align="center">
  <strong>Instant replay for Windows gamers.</strong><br>
  A lightweight native app that is always buffering your gameplay — press one hotkey and the last moments are saved as a clip.<br>
  No account, no cloud, no bloated overlay suite. Just FFmpeg, a hotkey, and your last 30 seconds.
</p>

<p align="center">
  <a href="https://github.com/silasnetwin/openreplay/releases/latest"><img src="https://img.shields.io/github/v/release/silasnetwin/openreplay?style=for-the-badge&color=59d977" alt="Latest release"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%2F%2011-0078D4?style=for-the-badge&logo=windows&logoColor=white" alt="Windows 10/11">
  <img src="https://img.shields.io/badge/.NET-8-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 8">
  <img src="https://img.shields.io/badge/WPF-Native%20C%23-5C2D91?style=for-the-badge" alt="Native WPF">
  <a href="LICENSE"><img src="https://img.shields.io/github/license/silasnetwin/openreplay?style=for-the-badge&color=59d977" alt="MIT license"></a>
</p>

<p align="center">
  <a href="https://github.com/silasnetwin/openreplay/releases/latest">⬇ Download the latest release</a> ·
  <a href="#quick-start">Quick start</a> ·
  <a href="#features">Features</a> ·
  <a href="#build-from-source">Build from source</a> ·
  <a href="CHANGELOG.md">Changelog</a>
</p>

---

## Why OpenReplay?

Game clips usually live in heavyweight suites that want an account, upload everything, or eat performance. OpenReplay does one job natively and quietly:

1. **It buffers.** A background FFmpeg capture keeps a rolling segment ring of your gameplay (hardware encoder when available).
2. **You press `Alt+0`.** The buffered seconds are stitched into a playable MP4 in your `Videos\OpenReplay` folder.
3. **You trim and share.** The built-in editor cuts the clip and exports a Discord-ready version — all locally.

Everything stays on your machine. There is no telemetry and no account.

## Quick start

### Requirements

- Windows 10 or 11 (64-bit)
- [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download) — the release zip is framework-dependent
- `ffmpeg.exe` — **bundled in the release zip**, or anywhere on your `PATH` for dev builds

### Install

1. Download `OpenReplay-vX.Y.Z-win-x64.zip` from the [latest release](https://github.com/silasnetwin/openreplay/releases/latest).
2. Install per-user (no admin rights, Desktop + Start Menu shortcuts, uninstall entry in Settings → Apps):

   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -FromZip .\OpenReplay-v1.5.0-win-x64.zip
   ```

   Or simply unzip anywhere and run `OpenReplay.exe`.
3. Press **`Alt+0`** in game to save a clip. Press **`Ctrl+Alt+O`** for the HUD overlay.

OpenReplay checks GitHub Releases for updates at startup (and via the tray menu
**„Nach Updates suchen“**). Newer versions download and install themselves over
`%LOCALAPPDATA%\Programs\OpenReplay`. Disable with `"AutoUpdateEnabled": false`
in `%APPDATA%\OpenReplay\config.json`.

## Features

- **Rolling replay buffer** — segmented FFmpeg capture (default 30 s), desktop or single-window mode, monitor selection.
- **Hardware encoding** — NVENC (NVIDIA), AMF (AMD) or QSV (Intel) via `Auto` detection, with a safe `libx264` fallback. Default quality: **1080p60 at 20 Mbps** (native resolution available).
- **Game + system audio** — WASAPI system mix and optional microphone, mixed or as separate tracks, with per-source gain and device selection.
- **Global hotkeys** — save clip and toggle the HUD from anywhere, fully rebindable in settings.
  | Action | Default |
  |---|---|
  | Save clip | `Alt+0` |
  | Toggle HUD overlay | `Ctrl+Alt+O` |
- **HUD overlay** — quick buffer/quality/audio controls without leaving the game; opacity and position are configurable, and it can hide itself from capture.
- **Clip library** — thumbnails, duration/size metadata, game detection with per-game filters and badges, search, sorting, rename and delete.
- **Clip editor** — maximise the preview, seek by clicking the timeline, drag or type the trim range, preview-only volume/mute, then save new, replace the original (with confirmation), or **export for Discord**.
- **Toasts** — unobtrusive save/update notifications, positionable and disableable.
- **Themes** — built-in dark themes with adjustable glass intensity.
- **Auto updates** — release zips from GitHub Releases are checked against the SHA-256 digest GitHub publishes, then swap in place and relaunch.

## Configuration & files

| What | Where |
|---|---|
| Settings | `%APPDATA%\OpenReplay\config.json` |
| Clips | `%USERPROFILE%\Videos\OpenReplay` (configurable) |
| Capture log | `%LocalAppData%\OpenReplay\capture.log` |
| FFmpeg log | `%LocalAppData%\OpenReplay\ffmpeg_last.log` |
| Update log | `%LocalAppData%\OpenReplay\update.log` |

Defaults (all changeable in the UI or the JSON): 30 s buffer · 60 FPS · 1920×1080 · 20 Mbps · encoder `Auto` · system audio on · microphone off · clips to `Videos\OpenReplay`.

## Troubleshooting

- **Black or missing capture?** Try the other capture mode (Desktop ↔ Window) and a different encoder (`Auto` → `libx264`) in settings, then check `ffmpeg_last.log`.
- **No audio in clips?** Enable system audio in settings and pick the correct output device; the microphone is a separate toggle.
- **Hotkey doesn't fire?** Another app may own the combination — rebind it in settings, and include your mapping in bug reports.
- **Something else broke?** Attach `capture.log` and `ffmpeg_last.log` to your issue (see [Reporting issues](#reporting-issues)).

## Build from source

Requirements: Windows 10/11, [.NET 8 SDK](https://dotnet.microsoft.com/download), and `ffmpeg` on `PATH` (or next to the built exe).

```powershell
dotnet build -c Debug -p:Platform=x64
.\bin\x64\Debug\net8.0-windows\win-x64\OpenReplay.exe
```

### Smoke test

The end-to-end clip-workflow test captures a synthetic window, saves a replay and verifies trim + Discord exports. It only touches isolated temp files:

```powershell
dotnet run --project tests\ClipWorkflowSmoke\ClipWorkflowSmoke.csproj -c Release -p:Platform=x64
# expect: CLIP WORKFLOW SMOKE PASS
```

### Cutting a release

```powershell
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Version 1.5.1
gh release create v1.5.1 publish\OpenReplay-v1.5.1-win-x64.zip --title "OpenReplay v1.5.1" --notes "see CHANGELOG.md"
```

Pushing a `v*` tag also builds the app in CI and attaches a release zip automatically (`.github/workflows/build.yml`); the local script additionally bundles your `ffmpeg.exe` and the Inter font.

## Project structure

```
OpenReplay.csproj        WPF app definition (version lives here)
App.xaml(.cs)            Startup, tray, single-instance, lifecycle
MainWindow.xaml(.cs)     Clip library + settings UI
ClipEditorWindow.*       Trim / preview / export editor
OverlayWindow.*          In-game HUD overlay
ToastWindow.*            Save/update notifications
Recorder.cs              FFmpeg capture, ring buffer, save/encode
GameDetector.cs          Foreground-game detection + badges
ClipLibraryService.cs    Clip listing / rename / delete (test-covered)
ClipExportService.cs     Trim + Discord export via FFmpeg
Updater.cs               GitHub Release check + in-place update
HotkeyService.cs         Global hotkey registration
Config.cs                JSON config + hotkey parsing, migrations
scripts/                 install.ps1 / publish.ps1
tests/ClipWorkflowSmoke/ End-to-end smoke test
docs/                    Architecture notes, stories, fixlog
```

## Reporting issues

Please open a [GitHub Issue](https://github.com/silasnetwin/openreplay/issues) and include:

- Windows version and GPU / encoder in use
- Steps to reproduce
- `%LocalAppData%\OpenReplay\capture.log` and `ffmpeg_last.log`
- Screenshots or a short clip if the issue is visual

## Contributing

Contributions are welcome — please read [CONTRIBUTING.md](CONTRIBUTING.md) first.
Keep changes focused, make sure the Release build and the smoke test pass, and mention the GPU/encoder you tested if you touch capture.

## License

MIT — see [LICENSE](LICENSE). Bundled assets keep their own licenses (Inter is SIL OFL; Lucide icons are ISC, see `Assets/icons-src/lucide/LUCIDE-LICENSE.txt`).
