# Changelog

All notable changes to OpenReplay are documented here.
Format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
versioning follows [Semantic Versioning](https://semver.org/).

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

[1.5.0]: https://github.com/silasnetwin/openreplay/compare/v1.4.2...v1.5.0
[1.4.2]: https://github.com/silasnetwin/openreplay/releases/tag/v1.4.2
