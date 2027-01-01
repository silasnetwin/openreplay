<p align="center">
  <img src="Assets/icon.png" width="112" alt="OpenReplay icon">
</p>

<h1 align="center">OpenReplay</h1>

<p align="center">
  <strong>Instant replay for Windows gamers.</strong><br>
  Always buffering in the background — press one hotkey and the last moments are saved as a clip.<br>
  No account, no cloud, no bloated overlay suite. Just FFmpeg, a hotkey, and your last 30 seconds.
</p>

<p align="center">
  <a href="https://github.com/silasnetwin/openreplay/releases/latest"><img src="https://img.shields.io/github/v/release/silasnetwin/openreplay?style=for-the-badge&color=59d977" alt="Latest release"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%2F%2011-0078D4?style=for-the-badge&logo=windows&logoColor=white" alt="Windows 10/11">
  <img src="https://img.shields.io/badge/.NET-8-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 8">
  <a href="LICENSE"><img src="https://img.shields.io/github/license/silasnetwin/openreplay?style=for-the-badge&color=59d977" alt="AGPL-3.0 license"></a>
</p>

<p align="center">
  <a href="https://github.com/silasnetwin/openreplay/releases/latest">⬇ Download the latest release</a> ·
  <a href="CHANGELOG.md">Changelog</a> ·
  <a href="CONTRIBUTING.md">Contributing</a>
</p>

---

## Quick start

- Windows 10/11 (64-bit) · [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download) · `ffmpeg.exe` is **bundled in the release zip**

1. Download `OpenReplay-vX.Y.Z-win-x64.zip` from the [latest release](https://github.com/silasnetwin/openreplay/releases/latest) and unzip anywhere — or install per-user (shortcuts + uninstall entry, no admin rights):

   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -FromZip .\OpenReplay-vX.Y.Z-win-x64.zip
   ```

2. Press **`Alt+0`** in game to save a clip · **`Ctrl+Alt+O`** toggles the HUD overlay (both rebindable in settings; clips land in `%USERPROFILE%\Videos\OpenReplay`).

Updates are checked against GitHub Releases at startup; downloads are verified against GitHub's published SHA-256 digest before installing (updates are blocked if the digest is missing or mismatched).

## Features

- **Rolling replay buffer** — segmented FFmpeg capture (default 30 s), desktop or single-window mode.
- **Hardware encoding** — NVENC / AMF / QSV via `Auto` detection, safe `libx264` fallback (default 1080p60 · 20 Mbps).
- **Game + system audio** — WASAPI system mix plus optional microphone; mixed or as separate tracks, auto-mixed into one track for Discord exports.
- **Clip library & editor** — thumbnails, game detection, search and filters over *all* your clips; trim, rename, recoverable (Recycle Bin) delete, and one-click Discord export.
- **HUD overlay & toasts** — quick controls without leaving the game; everything local, no telemetry, no account.

## Build from source

Requirements: Windows 10/11, [.NET 8 SDK](https://dotnet.microsoft.com/download), `ffmpeg` on `PATH` (or next to the exe).

```powershell
dotnet build -c Release -p:Platform=x64
dotnet run --project tests\PureLogicTests\PureLogicTests.csproj -c Release -p:Platform=x64  # fast pure-logic tests
```

The end-to-end capture smoke test (`tests\ClipWorkflowSmoke`) additionally needs an interactive desktop.

## Troubleshooting

- **Black/missing capture?** Switch capture mode (Desktop ↔ Window) or encoder (`Auto` → `libx264`), then check `%LocalAppData%\OpenReplay\ffmpeg_last.log`.
- **No audio?** Enable system audio in settings and pick the right output device; the microphone is a separate toggle.
- **Hotkey doesn't fire?** Another app owns the combo — rebind it in settings and attach `capture.log` / `ffmpeg_last.log` to your issue.

## Thanks

Huge thanks to **[@syphon161](https://github.com/syphon161)** — for opening **17 issues and 9 pull requests** that made OpenReplay noticeably better: safer config handling, a failure-proof clip editor, SHA-256-verified updates, smarter thumbnails, a fixed Discord audio mix, a cleaner CI, and much more. Every single PR was reviewed and merged. Contributors like this are why this project exists — thank you! 🙏

Contributions are welcome — see [CONTRIBUTING.md](CONTRIBUTING.md). Keep changes focused and make sure the Release build and tests pass.

## License

**AGPL-3.0-or-later** — see [LICENSE](LICENSE). OpenReplay is free software: you may use, study, modify and share it, but distributed or network-used modified versions must stay open under the AGPL as well — nobody can just take it closed-source. Bundled assets keep their own licenses (Inter is SIL OFL; Lucide icons are ISC).
