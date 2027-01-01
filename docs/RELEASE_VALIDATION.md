# OpenReplay Release Validation (Repeatable)

## Scope
This checklist validates the shipped Windows build (x64) without claiming hardware-specific capture reliability beyond what was actually tested.

## 1) Automated checks (required)
Run from repo root:

```powershell
dotnet build -c Release -p:Platform=x64
dotnet run --project tests/PureLogicTests/PureLogicTests.csproj -c Release -p:Platform=x64
dotnet build tests/ClipWorkflowSmoke/ClipWorkflowSmoke.csproj -c Release -p:Platform=x64
```

Expected:
- Build succeeds (0 errors)
- PureLogicTests passes
- ClipWorkflowSmoke builds

## 2) Local install smoke (Windows)
```powershell
powershell -ExecutionPolicy Bypass -File scripts/publish.ps1 -Version <version>
powershell -ExecutionPolicy Bypass -File scripts/install.ps1 -FromZip .\publish\OpenReplay-v<version>-win-x64.zip
```

Manual smoke:
- App starts (single instance enforced)
- Tray icon appears; main window opens/hides
- Overlay toggles via hotkey and does not steal focus
- Recording status becomes active only when ffmpeg is running
- Save hotkey creates a clip
- Clip appears in Library; thumbnail loads; open/edit works
- Export (fast/precise) completes/cancels cleanly

## 3) Hardware-dependent validation (manual, not CI)
Run on target GPU/driver/audio setups:
- Encoders: NVENC/AMF/QSV/libx264 fallback (check `encoder_diagnostics.json`)
- Long recording (30+ min, then hours) for drift/stalls
- Fullscreen/borderless/windowed + alt-tab + multi-monitor + DPI scaling
- Mic/system-audio device disconnect/reconnect, sleep/resume
- Low-disk-space save behavior
- 10k+ clip library responsiveness

## 4) Known limitations / risks
- PureLogicTests are deterministic logic tests; they do **not** prove real GPU/driver/ffmpeg capture reliability.
- Encoder probe validates ffmpeg encoder init/encode (lavfi), not every capture path/device/driver combination.
- No true UI virtualization for clip list (batch rendering + metadata cache used).
- Audio disconnect recovery is logged; full automatic live-graph rebuild is limited (restart/recovery path is the safe fallback).
- Game detection is heuristic (foreground window/process metadata only) and may mislabel unknown apps; it must never break recording.
- Retention cleanup deletes completed clips only when explicitly enabled and limits are configured.
