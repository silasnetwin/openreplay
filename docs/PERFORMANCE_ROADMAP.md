# OpenReplay Performance & Engineering Roadmap

**Date:** 2026-12-31 (audit baseline)
**Scope:** Full static audit of OpenReplay (C#, WPF, .NET 8, FFmpeg) + build/test baseline. No functional changes made in this audit.
**Baseline (verified):** `dotnet build -c Release -p:Platform=x64` passes (0 warnings, 0 errors). `tests/PureLogicTests` passes (**28/28** checks). `tests/ClipWorkflowSmoke` builds but is not run in CI and is not a fast automated assertion suite.

> Rule for this roadmap: do **not** claim an item is fixed unless it is implemented and verified (build + tests/manual evidence).

## Current architecture (as-is)

- `App.xaml.cs` (620 lines): process lifetime, single-instance mutex, tray, hotkeys, recorder lifecycle, save/update orchestration, toast routing.
- `MainWindow.xaml.cs` (1623 lines): main UI, clip list rendering/filter/search/sort, settings UI, dialogs, thumbnail loading, export actions.
- `Recorder.cs` (857 lines): FFmpeg capture process, audio/mic piping, segment ring, save concat, watchdog, device/window enumeration.
- `ClipEditorWindow.xaml.cs` (664 lines): MediaElement preview, trim/export UI, FFmpeg trim/discord export orchestration.
- `ClipExportService.cs` (205), `ThumbnailService.cs` (198), `ClipLibraryService.cs` (125), `GameDetector.cs` (257), `Config.cs` (222), `Updater.cs` (240), `HotkeyService.cs` (130), `ToastWindow.xaml.cs` (505), `OverlayWindow.xaml.cs` (747).
- Storage: config `%LOCALAPPDATA%\OpenReplay\config.json`; segments `%LOCALAPPDATA%\OpenReplay\segments\seg_%06d.mp4`; clips in configured output folder; sidecars `*.json`; thumbs `%LOCALAPPDATA%\OpenReplay\thumbs\`.
- CI (`.github/workflows/build.yml`): build + smoke build + pure-logic tests + artifact + tag release zip. No lint/static analysis, no runtime smoke execution.

## Prioritized roadmap (impact / effort)

| Priority | Item | Impact | Effort | Risk |
|---|---|---:|---:|---:|
| P0 | Recorder lifecycle/thread-safety hardening | crash/hang/leak prevention | M | Med |
| P0 | Save/FFmpeg hang & disk-safety bounds | data-loss/hang prevention | M | Med |
| P1 | Clip library perf (virtualize + thumbnail pipeline) | CPU/RAM/disk/UI jank | M/L | Med |
| P1 | Recording arg correctness & capture reliability | wrong capture/black output | M | Med |
| P1 | Config/log/metadata robustness & atomicity gaps | corruption/diagnosability | S/M | Low |
| P2 | Updater/install trust & operational safety | security/reliability | M | Med |
| P2 | UI responsiveness & memory (MediaElement/bitmaps) | RAM/GPU/UI stalls | M | Med |
| P2 | Test coverage & CI gates | regression prevention | M | Low |
| P3 | Code dedup / maintainability | change cost | S/M | Low |

## 1) CPU, GPU, RAM and disk consumption

### Findings
- **Clip list renders every clip as a full WPF element tree (no virtualization).** `MainWindow.RefreshClipsAsync()` (`MainWindow.xaml.cs:361-379`) replaces `_allClips` and `ApplyClipFilter()` (`664-705`) clears `ClipListPanel.Children` and creates a card per clip via `CreateClipCard()` (`768+`). `ClipsHost` is a `UniformGrid` (`MainWindow.xaml`: clip area around `ClipsHost`/`ClipListPanel`) so all cards stay realized. Large libraries => high CPU/RAM, slow refresh, GC pressure.
- **Thumbnail generation launches FFmpeg per clip, sequentially, on refresh.** Each card calls `LoadThumbsAsync()` (`MainWindow.xaml.cs:904-935`) which does `await Task.Run(() => ThumbnailService.EnsureThumbnailsAsync(videoPath))`. `ThumbnailService.EnsureThumbnailsAsync()` (`ThumbnailService.cs:41-105`) probes duration (`ffprobe`), generates poster (`ffmpeg`) and sprite (`ffmpeg`) with `Process.Start` + `WaitForExit` and no timeout/concurrency limit. Refreshing N unclipped clips can spawn up to 3N processes over time and hammer disk/GPU decode.
- **Thumbnail cache scan is O(files_in_thumb_dir) per clip.** `CleanStaleCache()` (`ThumbnailService.cs:74-90`) enumerates `ThumbDir` for every `EnsureThumbnailsAsync` call.
- **Mouse-move scrub allocates a new `CroppedBitmap` per movement.** `preview.MouseMove` (`MainWindow.xaml.cs:858-883`) creates `new CroppedBitmap(...)` and assigns it on every mouse move; sprite image is also decoded/held per card.
- **Game detection is process-scan on UI path.** `MainWindow.SetStatus()` calls `GameDetector.GetActiveGameName()` (`MainWindow.xaml.cs:239-247`) which enumerates processes and reads `MainModule` (`GameDetector.cs:75-133`). Can add UI-thread CPU spikes and exceptions.
- **Recorder segment pruning scans directory every 2s.** `Prune()` (`Recorder.cs:573-583`) enumerates all `*.mp4` in `SegmentDir`, sorts, deletes; timer-driven (`StartCapture` sets `_pruneTimer`).
- **Save path re-enumerates/stats segments.** `SaveClipAsync()` (`Recorder.cs:600-620`) enumerates and `FileInfo`s segments on each save.
- **`gdigrab` fallback captures full desktop (`-i desktop`)** (`Recorder.cs:471-475`) rather than selected window/monitor; can cost CPU/GPU and capture wrong source.
- **Clip editor uses `MediaElement`** (`ClipEditorWindow.xaml`/`.cs`), which keeps decode resources and file handles; timeline/thumb work also runs on UI thread.

### Measurable targets
- Opening a library of 500 clips: initial UI interactive < 1.5s; steady-state RAM delta < 150 MB over empty library (measure with `dotnet-counters`/Process.WorkingSet).
- Refresh with warm thumbnail cache: 0 ffmpeg/ffprobe processes spawned.
- Hover scrub: no per-mousemove allocations visible above baseline in a 10s ETW/PerfView sample; frame time < 16ms on 60Hz.
- Idle recording (buffering, no save): no unbounded RAM growth over 30 min; segment folder size <= `(BufferSeconds/2 + 3) * segment_size`.

## 2) Memory leaks and unnecessary allocations

### Findings
- **FFmpeg process objects not fully deterministic.** `StopInternal()` kills and waits 2s then disposes (`Recorder.cs:741-752`), but on some paths (start failure / watchdog restart) prior process references may be replaced; `SaveClipAsync()` starts ffmpeg and awaits exit (`641-647`) but has no timeout/cancellation and no `Kill` on cancel.
- **Watchdog task lifetime not observed.** `EnsureWatchdog()` starts `_ = Task.Run(() => WatchdogLoop(cfg))` (`Recorder.cs:803-808`); task is not stored/awaited; only flag stops loop.
- **Card image/bitmap retention.** Poster/sprite `BitmapImage`s are loaded per card (`MainWindow.xaml.cs:914-935`), frozen (good) but retained by realized card elements; no virtualization means all retained.
- **`CroppedBitmap` allocations on mouse move** (`MainWindow.xaml.cs:866-875`).
- **String/collection churn in hot paths.** `Prune()` allocates list/sorts every 2s (`Recorder.cs:578-581`); `SaveClipAsync()` allocates list and strings (`600-638`); `ThumbnailService.CleanStaleCache` allocates directory listing per clip (`76-88`).
- **Editor playhead timer ticks 100ms** (`ClipEditorWindow.xaml.cs`, timer created around init; updates UI every tick) even when paused/hidden in some states.

### Measurable targets
- 0 orphan `ffmpeg.exe` processes after app exit / recorder restart / failed start (manual + smoke test).
- No steady managed-heap growth over 10 min idle buffer + 50 open/close editor cycles (PerfView/`dotnet-gcdump` diff).
- Mouse scrub: allocation rate near 0 B/s excluding WPF input infrastructure (PerfView allocation tick).

## 3) Threading and synchronization problems

### Findings
- **Recorder capture lifecycle is not locked.** `_gate` protects only `Status` and is not used around `StartCaptureAsync`/`StopInternal`/field mutation (`Recorder.cs`: `_gate` at 28, Status 77-87, save 586+ uses no lock). Fields `_ffmpeg`, `_loopback`, `_mic`, `_micPipe`, `_pruneTimer`, `_watchdogEnabled` are mutated from start/stop/watchdog paths.
- **Watchdog races with manual restart/dispose.** Watchdog reads `_ffmpeg`/flags without lock (`Recorder.cs:814-833`) and may call `StartAsync()` while `App.RestartRecorder()` is also disposing/restarting (`App.xaml.cs:312-356`). `App` serializes restart with `_restartGate` but watchdog runs inside `Recorder` and is unaware.
- **`StartAsync`/Stop ordering is fragile.** `RestartRecorder()` disposes recorder and subscribes to new recorder status handlers (`App.xaml.cs:317-347`); old recorder watchdog can still log/restart if not fully stopped.
- **UI-thread work in status path.** `MainWindow.SetStatus()` does process lookup + UI updates (`MainWindow.xaml.cs:224-327`), called via `Dispatcher.Invoke` from recorder status events (`App.xaml.cs:323,343`) - safe for WPF but can block UI.
- **`SaveClipAsync` not synchronized against stop/dispose.** Save enumerates segments while prune timer may delete; save has no lock and recorder may be disposed/restarted (`App` guards save with `_saving` but not recorder restart).
- **Toast/overlay closed-state handling is improved** (`HasBeenClosed` guards), but window recreation still requires discipline for all call sites.

### Measurable targets
- Add stress test: 100 restart cycles + concurrent save requests => no deadlock, no `InvalidOperationException` from closed windows, no orphan ffmpeg.
- Single-writer invariant for recorder state documented/enforced (lock or state machine).
- No UI-thread blocking > 100ms during status updates (ETW UI delay).

## 4) FFmpeg process lifecycle problems

### Findings
- **No timeout for save/concat ffmpeg.** `SaveClipAsync()` waits forever on `WaitForExitAsync()` (`Recorder.cs:645`) and stderr read.
- **No timeout for probe/thumbnail ffmpeg.** `ThumbnailService` uses `Process.Start`/`WaitForExit` with no timeout (`ThumbnailService.cs:56-133`); a stuck ffmpeg blocks thumbnail generation task.
- **Export/trim ffmpeg helpers lack explicit timeout/cancel.** `ClipExportService.RunFfmpegAsync` (see `ClipExportService.cs`) should be audited for timeout/kill on cancel.
- **Stop uses fixed 2s wait then gives up.** `StopInternal()` (`Recorder.cs:741-752`) kills then waits 2000ms; no follow-up if still running; no handle to startup probe/encoder test processes beyond local scope.
- **Temp output cleanup is partial.** Save deletes temp on ffmpeg failure (`Recorder.cs:655`) but not on exceptions before move; concat list `concat.txt` remains.
- **Orphan cleanup exists only for legacy-named processes** (`Recorder.CleanupOrphanedFfmpegProcesses` referenced in App startup) - name-based; may miss or over-match.

### Measurable targets
- Every ffmpeg invocation has a timeout and guaranteed kill-on-timeout/cancel path.
- After forced kill of ffmpeg during save/export, temp files cleaned and UI shows actionable error.
- `tasklist | findstr ffmpeg` empty after app close in smoke run.

## 5) Recording reliability risks

### Findings
- **Window capture depends on exact title string.** `BuildArgs` uses `gdigrab -i title={CaptureWindowTitle}` (`Recorder.cs:469`); title changes/localization breaks capture. `ListWindows()` returns titles only (`700-719`).
- **GDI desktop fallback uses `-i desktop` not selected monitor** (`Recorder.cs:474`) and ignores `CaptureMonitor`.
- **Encoder probing starts real ffmpeg processes** (`StartCaptureAsync` tries candidates) with minimal validation; failures rely on parsing stderr tail.
- **Segment boundary race.** Save skips newest segment (`Recorder.cs:604`) to avoid unfinished MP4 - correct, but means up to ~2s of newest buffer not saveable; also prune may delete old segments while save reads.
- **No health metric for "segments actually advancing".** Watchdog only restarts when ffmpeg exits (`Recorder.cs:819-829`), not when ffmpeg hangs/produces no new segments.
- **Mic pipe connect has no timeout** (`_micPipe?.WaitForConnectionAsync()` in start path) - can block startup.
- **`LastSaveError` for "no finished segments" still German** (`Recorder.cs:612`) while other messages were moved to English - inconsistent.

### Measurable targets
- Add segment-freshness watchdog: if no new closed segment for > (SegmentSeconds*2 + grace), restart capture.
- Window capture stores stable identifier (HWND/class/process+title heuristic) where possible; title-only as fallback.
- Startup/connect timeouts: mic pipe connect <= 2s; encoder probe <= 5s each.

## 6) Audio/video synchronization risks

### Findings
- **Separate input pipes/process clocks.** System audio comes via WASAPI loopback to ffmpeg stdin (`-i pipe:0`), mic via named pipe (`-i \\.\pipe\...`) (`Recorder.cs:482-487`, 362-429 for loops). No explicit A/V sync mapping beyond ffmpeg defaults; loopback startup can lag (200ms sleep in start path).
- **`amix` uses `duration=longest:normalize=0`** (`Recorder.cs:498`) - can extend audio tail; no drift correction.
- **No timestamp/offset validation after save.** No automated check that audio stream duration is within tolerance of video.
- **Mic format conversion uses NAudio `MediaFoundationResampler` in callback** (`Recorder.cs:402-417`) - per-buffer allocation/processing on capture thread.

### Measurable targets
- Automated smoke: saved clip audio/video stream durations differ by <= 250ms for 30s buffer.
- Measure drift over 5-minute buffer run; document acceptable bound.

## 7) Unnecessary background tasks

### Findings
- **Watchdog loop per recorder instance runs forever (2s polling)** (`Recorder.cs:810-839`) even when capture is healthy.
- **Prune timer every 2s** (`Recorder.cs:573-583`) even when segment count stable.
- **Thumbnail generation runs eagerly for every visible card** (`MainWindow.xaml.cs:894-935`) including offscreen cards (no virtualization/lazy load).
- **GameDetector scans processes on status update** (`MainWindow.xaml.cs:239-247`, `GameDetector.cs:107-133`).

### Measurable targets
- Idle CPU < 1% averaged over 60s while buffering with stable scene.
- No ffmpeg thumbnail process unless clip card is near viewport / user opens editor.

## 8) Slow filesystem operations

### Findings
- **Full clip directory scan + sidecar JSON read for every refresh** (`ClipLibraryService.List` 11-31, called by `MainWindow.RefreshClipsAsync` 361-379). Done on background thread (good), but still O(n) per refresh.
- **`FileInfo`/`Exists`/`GetFiles` repeated.** `SaveClipAsync` stats each segment (`617-620`); `UpdateStorageInfo` sums `FileInfo.Length` (`MainWindow.xaml.cs:707-722`).
- **Thumbnail stale-cache cleanup scans thumb dir per clip** (`ThumbnailService.cs:74-90`).
- **Config saves on slider changes immediately** (`MainWindow.xaml.cs:60-69` saves on Glass slider `ValueChanged`) - frequent small writes; atomic write exists (`Config.Save` 195-206), which is good.
- **Log files can grow unbounded.** `Recorder.WriteFfmpegLog` overwrites last run (good) but `AppendCaptureLog` / `App.Log` append without size cap (`Recorder.cs:766-779`, `App` log helpers).

### Measurable targets
- Clip refresh (1000 clips, warm metadata cache) < 300ms off UI thread; UI remains responsive.
- Thumb cache cleanup O(1) per clip (check known keys only).
- Log files capped (e.g. 1-5 MB ring/trim).

## 9) UI responsiveness problems

### Findings
- **No list virtualization** (major; see §1).
- **`GameDetector.GetActiveGameName()` on status path** may block UI dispatcher callback (`MainWindow.xaml.cs:239`).
- **Synchronous dialog/build patterns** for delete/rename use modal WPF windows (acceptable) but block UI thread.
- **Editor `MediaElement`** load/seek is UI-coupled and codec-dependent; no progress/cancel for long ffmpeg export except busy cursor.
- **Status detail click opens Notepad synchronously** (`MainWindow.xaml.cs:74-89`) - minor.
- **Many German/English mixed strings remain** (consistency defect): e.g. `MainWindow.xaml.cs` "Pausiert", "Aufnahme-Fehler", "Startet .", "Bereit", "Klick: capture.log öffnen" (`260-327`), "Speichern: ..." (`334`), `OverlayWindow.xaml.cs` "Gestoppt" (`500-507`), `App.xaml.cs` "Keine Updates...", "Update verfügbar..." (`242-254`), "Start fehlgeschlagen/Unbekannter Fehler/Logs öffnen" (`407-421`), `ClipEditorWindow.xaml.cs` "Original ersetzt."/"Clip getrimmt"/"Exportiere..." (`407-561`), `ToastWindow.xaml` default text `"Buffer ist aus"` (`59-70`).
- **Overlay drag uses mouse capture/manual polling** (`OverlayWindow.xaml.cs:113-170`) - ok but should be profiled.

### Measurable targets
- UI input latency < 100ms during refresh/export.
- No "not responding" during 10MB/25MB Discord export (export already backgrounded; verify).
- Language consistency: 0 German user-facing strings in EN build (or full `.resx` localization with language switch).

## 10) Architectural duplication and technical debt

### Findings
- **`MainWindow.xaml.cs` is a 1623-line God class** mixing navigation, settings binding/validation, clip rendering, thumbnail loading, export, dialogs, file ops, formatting, theming.
- **Duplicate dialog/button styling code** in `MainWindow` and `ClipEditorWindow` (both build dark modal dialogs manually).
- **Duplicate DWM/Win32 interop patterns** (`SetWindowLong/GetWindowLong` in `OverlayWindow`, `ToastWindow`, `SnapTargetsWindow`).
- **Status mapping duplicated** across `MainWindow.SetStatus` and `OverlayWindow.SetStatus` with diverging strings/states.
- **`Recorder` mixes concerns**: device enumeration, arg building, process lifecycle, audio piping, pruning, saving, watchdog, logging.
- **`App.xaml.cs` owns too much orchestration** (update flow + recorder lifecycle + tray + hotkeys + toast decisions).
- **No core/domain project boundary** (noted in `docs/ARCHITECTURE.md`); pure rules still embedded in UI classes.
- **Dead/compatibility remnants**: `MainWindow.ApplyGlassIntensity()` is a no-op stub (`MainWindow.xaml.cs:1074-1082`); `HotkeyChanged` event in overlay kept for compat (`OverlayWindow.xaml.cs:26-28`).

### Measurable targets
- Extract `ClipCardViewModel`/virtualized list + `ClipLibraryPresenter`; move FFmpeg arg builder into testable unit; move status model to shared type.
- Reduce `MainWindow.xaml.cs` below 800 lines by extracting settings/dialog/clip-card components (no feature loss).

## 11) Missing tests and untested edge cases

### Findings
- **Only 28 pure-logic checks** (`tests/PureLogicTests/Program.cs`) cover: hotkey parsing, clip-name parsing, disk-space decision, config normalization/migration, clip metadata/rename/list/delete. Good start.
- **No tests for:** `Recorder` arg building (desktop/window/gdi fallback/monitor index/audio/mic/separate tracks), segment selection/prune math, save concat command construction, ffmpeg exit/error handling, watchdog restart conditions, temp-file cleanup.
- **No tests for:** `ClipExportService` trim/discord export argument generation, duration clamping, failure paths.
- **No tests for:** `ThumbnailService` duration parsing/keying/stale cleanup, probe failure.
- **No tests for:** `Updater` version parsing, digest verification, ZIP extraction safety (zip-slip), install script generation.
- **No tests for:** `Config.Load/Save` unreadable JSON backup behavior (partially), atomic save failure.
- **No tests for:** `GameDetector` title matching/sidecar fallback.
- **No UI/automation tests in CI.** Smoke test is build-only in CI (`build.yml` builds it, does not run it).
- **Edge cases not covered:** 0-byte/locked segments, ffmpeg hang, disk full mid-write, duplicate filenames, very long paths, Unicode titles, missing ffmpeg, mic device unplug, audio device change, monitor disconnect, window title with quotes, config partial write.

### Measurable targets
- Add deterministic unit tests for FFmpeg arg builder + segment selection + updater digest/zip-slip guard.
- CI runs pure-logic + new unit tests; smoke test runs in a scheduled/manual Windows workflow with artifact capture.
- Coverage target for extracted pure logic: >= 80% line coverage (Core/logic assemblies).

## 12) Security and reliability weaknesses

### Findings
- **Updater install script is PowerShell command-string based.** `Updater.BeginInstallAndRelaunch()` (`Updater.cs:121-179`) embeds paths in a `-EncodedCommand` PowerShell script and uses `WebClient/Expand-Archive`. Paths are quoted, but command composition is inherently fragile; script kills `OpenReplay` processes by name (`taskkill /IM OpenReplay.exe` / `Get-Process -Name OpenReplay`).
- **Download integrity check is SHA-256 digest (good), but no Authenticode/signature verification.** `DownloadAsync` verifies digest (`Updater.cs:71-116`); release workflow also emits digest.
- **ZIP extraction trusts archive contents.** `ZipFile.ExtractToDirectory` (`Updater.cs:118-126`) should defend against zip-slip/absolute paths before extraction.
- **No size/time bounds on download/process operations.** `HttpClient` has 30s timeout (`Updater.cs:13`) but no explicit max download size; ffmpeg processes lack timeouts.
- **Log injection/PII risk is low but logs are unbounded** and may include window titles / paths.
- **Config/metadata JSON deserialization uses default System.Text.Json** (safe, no type-name handling) - good.
- **Named pipe name includes PID only** (`Recorder.cs:223-235`) - predictable local name; low risk but could be hardened with random suffix + ACL.
- **`GameDetector` reads process `MainModule`** (`GameDetector.cs:107-133`) which can throw under access restrictions; handled by catch but noisy/expensive.
- **No explicit validation of ffmpeg path provenance beyond local file existence.**

### Measurable targets
- Zip-slip guard: reject entries with rooted/`..` paths before extraction; unit-tested.
- Updater installs only digest-verified package and (next step) Authenticode-signed binaries.
- Bound download size to release asset size + small overhead; bound ffmpeg runtime for non-capture tasks.

## Proposed architecture (incremental, no rewrite)

1. **Extract pure logic first (no behavior change):**
   - `RecorderArgsBuilder` (input config + probe info -> ffmpeg args) - unit-testable.
   - `SegmentSelector` (segment list + buffer seconds -> selected files) - unit-testable.
   - `UpdateVerifier` (digest/zip path safety/version parse).
2. **Introduce a recorder state machine:** single owner thread/task for start/stop/restart; watchdog becomes a health signal, not a second starter.
3. **Virtualize clip library:** `ItemsControl`/`ListView` with virtualization + async thumbnail loader with bounded concurrency (e.g. 2) and cancellation on refresh/scroll.
4. **Unify status model:** one `CaptureStatus` enum + detail string mapped once for main window/overlay/tray.
5. **Keep WPF shell thin:** XAML views + small view models/services; no new frameworks required.

## Suggested execution order (small PRs)

1. P0: recorder process lifecycle (timeouts, kill-on-cancel, locked state transitions, watchdog health check).
2. P0: save reliability (timeout, temp cleanup, segment freshness, consistent error strings).
3. P1: clip library virtualization + thumbnail queue/cancel + stale-cache fix.
4. P1: ffmpeg arg builder extraction + tests (desktop/window/gdi/monitor/audio).
5. P1: config/log bounds + remaining string consistency.
6. P2: updater zip-slip/size/signature hardening.
7. P2: MediaElement/bitmap memory improvements.
8. P2: CI test expansion.

## Verification checklist (for future fixes)

- `dotnet build -c Release -p:Platform=x64` passes.
- `dotnet run --project tests/PureLogicTests/PureLogicTests.csproj -c Release -p:Platform=x64` passes.
- New/changed logic has automated tests.
- Manual smoke (Windows): start app, buffer records, save clip, open editor, trim, export, restart recorder, update check, exit => no orphan ffmpeg, no crash.
- Perf smoke: 500-clip library scroll/refresh remains responsive; idle CPU/RAM stable.

## Baseline / after measurements (2027-01-01, local machine, single sample)

Environment: Windows, x64 Release build, same PC/config, active replay buffer running (desktop capture), FFmpeg present.

| Metric | Before (installed v1.6.1, old build, active recording) | After (optimized build, active recording, ~15s warmup) | Notes |
|---|---:|---:|---|
| App RAM (WorkingSet) | 100-188 MB (samples) | 162 MB | WPF warmup varies; not a controlled long-run benchmark. |
| App CPU (5s sample, active recording) | ~0.00% | ~0.01% | App mostly idle while ffmpeg captures; CPU dominated by ffmpeg. |
| FFmpeg RAM | 276-290 MB | 270 MB | Capture workload-dependent. |
| App threads / handles | 26 / 557 | 31 / 873 | Snapshot at different warmup points. |
| Build/tests | pass (28/28) | pass (28/28) | Verified after changes. |

Not measured (needs dedicated harness): idle-no-recording CPU/RAM, disk write MB/s, deterministic startup-to-ready, clip-save latency p50/p95. These require a scripted smoke harness (start paused, fixed workload, save N clips).

## Optimizations implemented in this pass (verified by build+tests)

- `ThumbnailService.cs`: poster-only fast path (`EnsurePosterAsync`) + lazy sprite generation (`EnsureSpriteAsync`) for hover; bounded FFmpeg concurrency (`SemaphoreSlim(2,2)`); 15s FFmpeg/ffprobe timeout with kill-on-timeout/cancel.
- `MainWindow.xaml.cs`: cards load poster only; sprite is generated/decoded on hover (not for every card on refresh); hover scrub avoids re-cropping when sprite frame index unchanged; glass slider config save debounced (400ms); active-game name cached/refreshed off UI thread (max every 5s) instead of process scan on every status update.
- `Recorder.cs`: prune uses `GetFiles` + `Array.Sort` + bounded delete loop (no LINQ sort/copy per 2s tick); capture/error log append capped (trim when >1MB, keep tail).
- `App.xaml.cs`: error log capped (trim when >1MB).
