# User stories

## Clip editing

As a player, I can move through a clip, choose a cut range, and understand the preview sound and export actions so I can make the clip I want without guessing.

Status: done — the capture-to-export smoke test passes with a synthetic window and files isolated under `%TEMP%`.

Acceptance:
- The clip editor can maximize and restore from its title bar while keeping the preview usable.
- Once the buffer is full, a saved replay matches the configured buffer duration within half a second; it must not include an extra full segment.
- There is one timeline for seeking and trimming, with the current time, total duration, quarter-time marks, and selected range visible.
- Clicking the timeline seeks; larger green start and end handles are draggable and keyboard-adjustable. A focused handle has a visible focus ring, and the playhead stays visually distinct from both handles.
- “Ganzes Video” resets the selected range. Start and Ende can also be typed in seconds or set to the current playback position.
- The sound group is labeled “Clip-Ton” and “Nur Vorschau”; it shows the percentage and a visible Stummschalten/Ton einschalten action. Changing it does not change exported audio.
- Save-new, replace-original, and Discord export actions are visibly grouped and named.
- Replacing the original asks for confirmation and can be cancelled with Escape.
- Space toggles playback; Left/Right seeks 5 seconds, Shift+Left/Right seeks 1 second, and Ctrl+Left/Right seeks 10 seconds.
- During an export, the selected range cannot change; the status indicates that work is underway and reports success or failure.

UX:
- Flow: Clips → open a clip → click or drag the single timeline to seek → adjust Start and Ende by dragging, typing, or using the playback position → save a new clip or export for Discord; “Ganzes Video” resets the range and replacing the original asks for confirmation.
- Surface: existing Clip Editor window; playback and trimming stay beside the preview.
- States: current time, duration, quarter marks, and selected range are visible; the playhead and trim handles stay distinct; a busy export disables range editing; failures explain what failed.
- Words: “Timeline”, “Schnittbereich”, “Clip-Ton”, “Nur Vorschau”, “Stummschalten”, “Start hier”, “Ende hier”, “Ganzes Video”, “Als neuen Clip speichern”, “Original ersetzen”, “Für Discord exportieren”.
- Access: click or drag to seek; Left/Right seek; the focused start or end handle moves with arrows; Space toggles playback; Enter applies typed times; Escape cancels the replace confirmation.
