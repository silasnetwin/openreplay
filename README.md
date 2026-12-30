# OpenReplay

**Lightweight instant-replay / clipping tool for Windows** — native C# / .NET 8 / WPF.

OpenReplay keeps a replay buffer running in the background and saves the last moments when you press a hotkey.

![Windows](https://img.shields.io/badge/Windows-10%2F11-0078D4?style=for-the-badge&logo=windows&logoColor=white)
![.NET](https://img.shields.io/badge/.NET-8-512BD4?style=for-the-badge&logo=dotnet&logoColor=white)
![WPF](https://img.shields.io/badge/WPF-Native-5C2D91?style=for-the-badge)

## Features

- **Replay buffer capture** with FFmpeg (desktop/window capture, hardware encoder when available, fallback to `libx264`).
- **Global hotkeys** for saving clips and toggling the HUD.
- **HUD overlay** with quick controls (buffer, audio/mic toggles, save).
- **Clip library** in the main window (thumbnails, metadata, open/edit/export actions).
- **Clip editor** (trim/export flow).
- **Configurable** FPS/resolution/bitrate/audio devices/output folder.

## Default hotkeys

| Action | Hotkey |
|---|---|
| Save clip | `Alt+0` |
| Toggle HUD overlay | `Alt+9` |

Hotkeys can be changed in settings.

## Requirements

- Windows 10/11
- [.NET 8 SDK](https://dotnet.microsoft.com/download) (to build)
- [FFmpeg](https://ffmpeg.org/download.html) on `PATH` (or `ffmpeg.exe` next to the app)

## Build

```powershell
dotnet build -c Debug -p:Platform=x64
```

Run:

```powershell
.\bin\x64\Debug\net8.0-windows\OpenReplay.exe
```

## Logs (for bug reports)

- `%LocalAppData%\OpenReplay\capture.log`
- `%LocalAppData%\OpenReplay\ffmpeg_last.log`

Config is stored in `%APPDATA%\OpenReplay\config.json`.

## Contributing

Contributions are welcome. Please read [CONTRIBUTING.md](CONTRIBUTING.md) before opening a PR.

## Reporting issues

Use GitHub Issues and include:

- Windows version
- GPU/encoder
- Steps to reproduce
- Relevant logs/screenshots

## License

See [LICENSE](LICENSE).
