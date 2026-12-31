# Architecture review — 2026-12-31

## Clip library operations [Strong]

Files: `MainWindow.xaml.cs` (1,578 lines), `MainWindow.xaml` (636 lines),
`GameDetector.cs` (241 lines).

Signal: the clip-library window mixes WPF construction and filtering with
filesystem enumeration, metadata mutation, deletion, and export process
launches. `MainWindow.xaml.cs` is the most frequently changed source file in
the last 30 days and is over the 1,000-line check-in threshold.

Problem: a UI change to the clip library can accidentally change file
behavior, while file behavior cannot be tested without building the WPF
window. For example, rename and delete both mutate sidecar metadata directly
inside event-driven window code.

Proposal: extract a small `ClipLibraryService` that lists clips, resolves
their display game, renames metadata, and deletes a clip with its sidecar.
Keep card construction, filtering, dialogs, and navigation in
`MainWindow`. Give the service a directory path per call so the smoke test
can use a fresh temporary folder.

Benefits: file operations become callable without WPF, test artifacts stay
isolated, and future library behavior changes have one home.

Proof of same behavior: test list ordering and temporary-file filtering,
rename and sidecar persistence, and delete behavior in the smoke executable;
then run the capture/export smoke test, Release build, and the existing clip
editor screenshots. No visual behavior should change.

Plan: extract list and metadata operations in one commit; route the window
through the service and test rename/delete in the same commit; record project
layers in `docs/ARCHITECTURE.md`.

Status: implemented. The smoke executable verifies list order, `.tmp` file
filtering, the item limit, rename metadata, and deletion of the video and
sidecar.

## Replay capture lifecycle [Worth exploring]

Files: `Recorder.cs` (815 lines), `App.xaml.cs` (573 lines),
`HotkeyService.cs` (130 lines).

Signal: `Recorder` combines FFmpeg arguments, audio-device probing, process
lifecycle, watchdog restarts, segment pruning, and clip concatenation.

Problem: the current smoke test covers software window capture and export,
but not desktop/GPU encoders or real WASAPI/microphone hardware. A change to
one capture concern can affect several others.

Proposal: after adding broader capture regression coverage, separate the
segment-ring/save operations from the capture-process lifecycle behind a
small testable module.

Benefits: lets segment retention, duration, and save failure cases be tested
without opening capture devices.

Proof of same behavior: existing end-to-end smoke plus tests for completed
segment selection; later add device/encoder-specific checks on hardware that
is actually available.

Plan: defer until the clip-library seam is established and hardware coverage
is available.

## Top recommendation

Implement `ClipLibraryService` first. It has a low-risk boundary around
existing filesystem behavior and creates a test surface without changing the
UI.

## Considered, not recommended now

- Split `MainWindow.xaml` or card rendering into controls: this would reduce
  file size but would not itself improve testability of file behavior.
- Split all of `Recorder` at once: high risk until desktop/GPU/audio paths
  have additional representative tests.
