# Architecture

## Projects and dependency direction

- `OpenReplay.csproj` is the .NET 8 WPF application. Windows and app
  lifecycle code live here.
- `tests/ClipWorkflowSmoke` is a Windows/WPF console smoke test that
  references the app assembly and exercises real FFmpeg paths with temporary
  files.
- There is no separate Core project yet. Pure app rules should move out of
  window code when they need independent tests; do not make a new project
  until the module needs a non-WPF target or a second consumer.

## Modules

- `App` owns process lifetime, the single-instance mutex, hotkeys, tray,
  recorder lifecycle, and cross-window notifications.
- `MainWindow` owns WPF navigation, clip cards, search/filter presentation,
  settings controls, and user confirmations.
- `ClipLibraryService` owns clip-file listing, temporary-file filtering,
  metadata rename, and deletion of a video plus its sidecar. It takes paths
  as method arguments so tests can use an isolated directory.
- `Recorder` owns FFmpeg capture, device setup, segment pruning, and replay
  assembly. It remains a reliability hot spot because capture and segment
  lifecycle are coupled.
- `ClipExportService` owns FFmpeg trim and Discord export commands.
- `GameDetector` resolves foreground-app labels and clip metadata.

## Threading

- WPF controls and their state are accessed on the dispatcher thread.
- Recorder startup, clip export, and thumbnail generation are asynchronous;
  FFmpeg work uses child processes.
- `ClipLibraryService.List` is currently called synchronously from
  `MainWindow.RefreshClips`. If clip-library scale makes refresh slow, move
  listing off the UI thread before adding more work there.

## Verification seams

- `Recorder` accepts optional segment and log paths; the smoke test uses a
  unique directory under `%TEMP%` and does not share the app's active buffer.
- The smoke test captures a synthetic window, checks saved duration and
  decoded frames, then checks trim and Discord exports with a silent audio
  fixture.
- The smoke test does not validate real GPU encoders, microphone devices,
  or global hotkey delivery.
