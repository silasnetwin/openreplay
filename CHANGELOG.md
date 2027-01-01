# Changelog

All notable changes to OpenReplay are documented here.
Format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
versioning follows [Semantic Versioning](https://semver.org/).

## [1.6.1] - 2027-01-01

### Fixed
- Crash dialog ("Visibility … after a Window has been closed") when closing
  the main window with the X button and then using the tray icon: the main
  window is now hidden to the tray on close instead of being closed for
  good, and tray/hotkey entry points recreate windows instead of ever
  showing a closed one. Same guards applied to overlay and toasts.

## [1.6.0] - 2027-01-01

### Added
- Deleted clips (and their metadata sidecars) now move to the Windows
  Recycle Bin instead of being permanently deleted — recoverable from there.
- Fast pure-logic tests (`tests/PureLogicTests`, 21 checks) run in CI;
  the clip-workflow smoke-test project is now built in CI too.

### Changed
- License: MIT → AGPL-3.0-or-later. OpenReplay stays free software, but
  distributed/network-used modified versions must stay open under the AGPL.
- Clip library shows **all** clips (the newest-60 silent cap is gone).
- Tray menu is now consistently English ("Check for Updates").
- Removed the non-functional Theme selector and unused settings/dead code
  (auto-clip/overlay-style config, `DualRangeSlider`, `WindowBlurHelper`,
  unused `Recorder.TrimAsync`).

### Fixed
- Startup ffmpeg cleanup only kills true orphans from OpenReplay's own
  folders — a shared PATH ffmpeg owned by another app is never touched.
- Config: atomic writes, timestamped backup + log for corrupt configs,
  null-safe load (one bad field no longer resets all settings).
- Thumbnails: fresh cache after replace-original, cached durations (no
  ffmpeg probe per card/refresh), cache cleanup on delete.
- Clip editor replace-original is failure-safe (backup outside the
  library scan, restore on failed swap, temp cleanup).
- Discord export mixes SeparateTracks audio into one stereo track.
- Auto-updater verifies the downloaded zip against GitHub's published
  SHA-256 digest before installing; uninstaller stops orphan ffmpeg,
  retries removal and cleans the per-user Inter font.
- Typed capture settings are validated before saving (invalid values
  keep the previous valid setting instead of breaking ffmpeg).
- Visible keyboard-focus ring on all controls (focus indicator is no
  longer suppressed globally).
- Audio loopback: probe and capture resolve the same device; a missing
  configured device or format mismatch fails cleanly instead of
  corrupting the raw audio pipe.

### Verified
- Release build 0 warnings/errors; pure-logic tests pass (21 checks);
  smoke-test project builds; CI green on this release.

Special thanks to @syphon161 for the 17 issues and 9 pull requests
behind most of the fixes above — every PR was reviewed and merged.

## [1.5.0] - 2027-01-01

### Added
- Clip editor: maximise/restore the preview from the title bar.
- Game-aware clip library: per-game filter pills and badges, search, sort,
  rename, thumbnails and metadata.
- Dark Medal-style UI: icon rail, capture chips in the title bar, toolbar and
  flat clip cards (Inter typeface, lime brand accent).

### Changed
- Clip library file operations extracted into `ClipLibraryService`
  (list/rename/delete), covered by the clip-workflow smoke test.
- Replay buffer defaults: 1080p60 at 20 Mbps, 30 s buffer, save on `Alt+0`.

### Fixed
- Saved replays no longer include an extra full segment past the configured
  buffer duration.
- Auto-updater/install helpers kill orphaned `ffmpeg.exe` processes before
  copying files, so installs and updates no longer fail on locked binaries.

### Verified
- Release build with 0 warnings/errors.
- Capture → save → trim → Discord-export smoke test passes end to end
  (`tests/ClipWorkflowSmoke`).

## [1.4.2] - 2026-12-31

- Calm dark design system, compact status line, responsive clip grid.
- HUD overlay and toasts restyled to match; dark context menus.
- In-app auto updater via GitHub Releases (startup + tray menu check),
  per-user installer via `scripts/install.ps1`.

[1.6.1]: https://github.com/silasnetwin/openreplay/compare/v1.6.0...v1.6.1
[1.6.0]: https://github.com/silasnetwin/openreplay/compare/v1.5.0...v1.6.0
[1.5.0]: https://github.com/silasnetwin/openreplay/compare/v1.4.2...v1.5.0
[1.4.2]: https://github.com/silasnetwin/openreplay/releases/tag/v1.4.2
