# OpenReplay Final Engineering Report

Date: 2026-05-13 (workspace validation run)
Branch/HEAD at validation: `6ba6e21` (local working tree contains additional uncommitted hardening changes from this session)

## Scope
Final code-level pass over recording, save/export, hotkeys, config, storage, overlay, updater/install scripts, and tests. This pass focused on reproducible fixes, build/test evidence, and risk documentation. It did **not** include real long-duration GPU/audio hardware soak tests.

## Completed improvements (this session)

### Recorder / replay buffer
- Serialized lifecycle transitions (`Start/Stop/Dispose`) with a lifecycle gate; reduced start/stop/restart race surface.
- Watchdog guarded against lifecycle transitions; restart backoff (5s → 30s) and stale-segment stall detection.
- Bounded ffmpeg shutdown (graceful `q` then kill tree + bounded wait) and safer disposal.
- Save path hardened: cancel/timeout, temp output + atomic finalize, protected segments during save, no-overlap cutoff, no cross-run segment mixing.
- Startup health check: status reports active only after ffmpeg is alive/producing output (or still alive after grace window).

### Capture / encoding
- Encoder selection uses ffmpeg listing + real lavfi encode probe (not name-only check), with fallback to libx264.
- Fallback is visible in status/log/diagnostics (`encoder_diagnostics.json`), no silent hardware→software switch.
- Quality presets (`LowOverhead/Balanced/HighQuality/MaxQuality/Custom`) wired to encoder args; config migration v6.

### Audio
- Added ffmpeg audio queue/resample options for stability (`thread_queue_size`, `aresample=async=1:first_pts=0`, mix dropout transition).
- Loopback/mic handlers hardened (empty buffer guards, ffmpeg exit guards, recording-stopped logging).

### Save / clip editor
- Multiple save requests accepted; recorder serializes actual save work; no-overlap prevents duplicate clips.
- Clip editor: fast stream-copy trim + precise re-encode trim, progress/cancel, safer replace-original flow, extra keyboard shortcuts.

### Library / storage / config / lifecycle
- Clip library metadata cache (path+mtime+size) and stale-entry invalidation; batched rendering for large lists.
- Storage stats/temp cleanup/retention config (retention opt-in only; no auto-delete of completed clips unless explicitly enabled).
- Config normalize/atomic save/backup-on-corrupt-load + migration tests; v8 lifecycle defaults.
- Optional Windows startup registration, start-minimized/auto-start-recording config flags.
- Hotkey conflict detection and clearer registration status.
- Overlay status includes encoder/buffer info; no-focus styles retained.

### Deployment / updater
- Updater blocks download/install when SHA-256 digest is missing or mismatched.
- Update apply script creates backup and attempts rollback on copy/relaunch failure.
- Publish workflow/scripts emit SHA-256 checksum file.

## Validation evidence

### Automated (passed)
- `dotnet build -c Release -p:Platform=x64` ✅ (0 warnings, 0 errors)
- `dotnet run --project tests/PureLogicTests/PureLogicTests.csproj -c Release -p:Platform=x64` ✅ (`PURE LOGIC TESTS PASS (83 checks)`)
- `dotnet build tests/ClipWorkflowSmoke/ClipWorkflowSmoke.csproj -c Release -p:Platform=x64` ✅

### Deterministic checks covered by PureLogicTests
- Hotkey parse/display/conflict.
- Config defaults/clone/normalize/migration safety.
- Game detection heuristics and clip metadata resolution/corruption handling.
- Clip library temp filtering/cache stale removal.
- Storage cleanup/stats/retention gating.
- Encoder selection/probe args/preset normalization.
- Segment selection (buffer window, no-overlap cutoff, missing segments, no run-mixing, 10k-name stress).
- Recorder lifecycle failure paths (start fail, concurrent start/stop, repeated cycles, dispose idempotence, cancel save, no-running save).

### Static/code audit (manual)
- No `Thread.Sleep`, `.Result`, `.Wait()` found in `Recorder.cs`.
- ffmpeg process paths use bounded waits/kills and `using` where appropriate.
- Temp files cleaned on save/export failure paths; config saves are atomic temp+move.
- Overlay remains non-activating (`ShowActivated=false`, `Focusable=false`, `WS_EX_NOACTIVATE`).

## Performance notes (before/after, limited)
- Before: clip refresh reread metadata/sidecars for unchanged files and rendered all cards; thumbnail generation was eager/heavier (session observation).
- After: metadata cache avoids re-reading unchanged sidecars; UI renders initial 200 cards with “Show more”; thumbnail pipeline uses poster-first/lazy sprite generation (from prior session changes, still in tree).
- Measured this pass: PureLogicTests includes deterministic 10k segment-selection case and passes in normal test run; Release build/tests/smoke build all green. No real GPU/CPU/frame-time capture benchmark was run.

## Known limitations / remaining risks
- No real hardware validation in this environment: NVENC/AMF/QSV on actual GPUs/drivers, long multi-hour capture, fullscreen exclusive/borderless, alt-tab, multi-monitor DPI, audio device hotplug/disconnect, sleep/resume, low-disk during live capture.
- Watchdog is heuristic (process exit + segment freshness), not a formal state machine; startup health check waits up to 5s.
- Audio disconnect recovery is logged; full live audio graph rebuild is not automatic.
- Clip library has in-memory cache + batched rendering, not true UI virtualization or persistent index.
- Game detection is heuristic and may mislabel unknown apps; it is fail-safe (Desktop fallback).
- Updater rollback is best-effort file backup/restore in update dir; install/update scripts were not executed end-to-end on a clean Windows VM.
- Some new config options exist without dedicated Settings UI controls.

## Release readiness
**Conditionally not production-certified for hardware capture yet.**

Evidence supports: code compiles cleanly, deterministic tests pass, smoke builds, and major safety paths were hardened (lifecycle, save atomicity, encoder fallback visibility, config migration/normalization, updater checksum gate).

Before calling production-ready for broad release, run the manual Windows hardware matrix in `docs/RELEASE_VALIDATION.md` (encoder fallback, 30+ min/long soak, fullscreen modes, device sleep/resume, low-disk, large-library UI, clean install/upgrade/rollback).
