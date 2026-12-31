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
| Toggle HUD overlay | `Ctrl+Alt+O` |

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

## Install & updates

Per-user install (no admin rights; shortcuts on Desktop + Start Menu, entry in
Settings → Apps for uninstall):

```powershell
powershell -ExecutionPolicy Bypass -File scripts\install.ps1 -FromZip publish\OpenReplay-v1.4.2-win-x64.zip
```

The app checks GitHub Releases (`silasnetwin/openreplay`) at startup and via
tray menu **„Nach Updates suchen“**. If a newer version exists, a toast offers
the update; the app downloads the release zip, swaps the files in
`%LOCALAPPDATA%\Programs\OpenReplay` and relaunches itself.
Disable with `"AutoUpdateEnabled": false` in `%APPDATA%\OpenReplay\config.json`.
Update log: `%LOCALAPPDATA%\OpenReplay\update.log`.

New release:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\publish.ps1 -Version 1.4.3
gh release create v1.4.3 publish\OpenReplay-v1.4.3-win-x64.zip --title "OpenReplay v1.4.3" --notes "…"
```

Requires the .NET 8 Desktop Runtime and `ffmpeg` (bundled into release zips).

## Reporting issues

Use GitHub Issues and include:

- Windows version
- GPU/encoder
- Steps to reproduce
- Relevant logs/screenshots

## License

See [LICENSE](LICENSE).
