# Contributing to OpenReplay

Thanks for helping improve OpenReplay.

## Before you start

- For bugs, please include reproduction steps, Windows version, GPU/encoder, and logs.
- For larger features, open an issue first so the direction is clear.

## Local setup

Requirements:

- Windows 10/11
- [.NET 8 SDK](https://dotnet.microsoft.com/download)
- [FFmpeg](https://ffmpeg.org/download.html) available on `PATH` (or next to the built exe)

Build:

```powershell
dotnet build -c Debug -p:Platform=x64
```

Run:

```powershell
.\bin\x64\Debug\net8.0-windows\OpenReplay.exe
```

## Logs

When reporting capture issues, attach:

- `%LocalAppData%\OpenReplay\capture.log`
- `%LocalAppData%\OpenReplay\ffmpeg_last.log`

## Pull requests

- Keep PRs focused and small when possible.
- Do not include unrelated refactors.
- If you change capture/encoding behavior, mention GPU/encoder tested.
- If you change UI, include screenshots or a short clip.
- Make sure the app builds before opening the PR.

## Code style

- Follow the existing C# / WPF style in the project.
- Prefer small, safe changes over large rewrites.
- Avoid breaking existing hotkey/capture/save flows.
