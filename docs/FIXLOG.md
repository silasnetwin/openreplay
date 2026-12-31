# Fix log

## Saved replay exceeded the configured buffer

Symptom: with a 6-second buffer, the saved replay could contain 8 seconds.
Cause: after excluding the segment that FFmpeg was still writing, the saver
kept one additional complete segment.
Fix: select only `ceil(buffer duration / segment duration)` closed segments;
always exclude the newest segment, even when it is the only one, because that
MP4 may still be incomplete. The clip workflow smoke test checks duration and
decoded frames.
Rule: never include the currently written segment or add an extra segment after excluding it.

## Overlay hotkey documentation disagreed with the app

Symptom: the README advertised `Alt+9`, while a fresh app configuration used
`Ctrl+Alt+O`.
Cause: the documented default was stale.
Fix: align the README with the configuration and test both defaults and their
parsed virtual keys in the smoke run.
Rule: keep user-facing hotkey documentation aligned with the actual defaults.
