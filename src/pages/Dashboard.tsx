import { ENCODER_OPTIONS, PRESET_BUFFER_SECONDS } from "../api";
import type { Ui } from "../App";
import type { BufferStats, EncoderPreference } from "../types";

interface Props {
  ui: Ui;
  saveError: string | null;
  setSaveError: (s: string | null) => void;
}

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / 1024 / 1024).toFixed(1)} MB`;
}

export default function Dashboard({ ui, saveError, setSaveError }: Props) {
  const status = ui.status;
  const buffer: BufferStats | null = status?.buffer ?? null;

  return (
    <div className="space-y-4 max-w-4xl">
      <h2 className="text-xl font-semibold">Dashboard</h2>

      {saveError && (
        <div className="glass-strong p-3 border-red-500/40 text-red-300">
          <div className="flex items-center justify-between">
            <span>{saveError}</span>
            <button
              className="text-xs underline"
              onClick={() => setSaveError(null)}
            >
              Dismiss
            </button>
          </div>
        </div>
      )}

      {status && status.error && (
        <div className="glass-strong p-3 border-red-500/40 text-red-300 space-y-2">
          <b>Engine error:</b> {status.error}
          <div className="flex gap-2 items-center">
            {!ui.config.allowSoftwareFallback && (
              <button
                className="px-3 py-1 rounded-lg bg-white/10"
                onClick={async () => {
                  await ui.saveConfig({ ...ui.config, allowSoftwareFallback: true });
                }}
              >
                Allow software fallback
              </button>
            )}
            <select
              className="bg-black/40 rounded px-2 py-1"
              value={ui.config.preferredEncoder}
              onChange={(e) =>
                void ui.saveConfig({ ...ui.config, preferredEncoder: e.target.value as EncoderPreference })
              }
            >
              {ENCODER_OPTIONS.map((o) => (
                <option key={o.value} value={o.value}>
                  {o.label}
                </option>
              ))}
            </select>
          </div>
        </div>
      )}
      {status && status.warning && (
        <div className="glass-strong p-3 border-yellow-500/40 text-yellow-300">
          {status.warning}
        </div>
      )}
      {status && status.hotkeyErrors.length > 0 && (
        <div className="glass-strong p-3 border-yellow-500/40 text-yellow-300">
          Hotkey problems: {status.hotkeyErrors.join(", ")}
        </div>
      )}

      {/* Pipeline controls */}
      <div className="glass p-4 flex flex-wrap gap-2 items-center">
        <button
          className="px-4 py-2 rounded-lg bg-[#ff3b5c] text-white"
          onClick={() => ui.startEngine()}
        >
          Start Engine
        </button>
        <button
          className="px-4 py-2 rounded-lg glass-strong"
          onClick={() => ui.stopEngine()}
        >
          Stop Engine
        </button>
        <button
          className="px-4 py-2 rounded-lg glass-strong"
          onClick={() => ui.restartEngine()}
        >
          Restart Engine
        </button>
        <button
          className="px-4 py-2 rounded-lg glass-strong"
          onClick={() => ui.refreshClips()}
        >
          Refresh Clips
        </button>
      </div>

      {/* Save clip */}
      <div className="glass p-4">
        <h3 className="font-semibold mb-2">Save Clip</h3>
        <div className="flex gap-2 items-center">
          <select
            className="bg-black/40 rounded px-2 py-1"
            value=""
            onChange={(e) => {
              if (e.target.value !== "") {
                void ui.saveClip(Number(e.target.value));
              }
            }}
          >
            <option value="">Default ({ui.config.bufferSeconds}s)</option>
            {PRESET_BUFFER_SECONDS.filter((s) => s !== ui.config.bufferSeconds).map((s) => (
              <option key={s} value={s}>
                {s / 60 >= 1 ? `${s / 60} min` : `${s}s`}
              </option>
            ))}
          </select>
          <button
            className="px-4 py-2 rounded-lg bg-[#22d3ee] text-black font-semibold"
            onClick={() => void ui.saveClip()}
          >
            Save Clip Now
          </button>
        </div>
      </div>

      {/* Status */}
      {status ? (
        <div className="glass p-4 space-y-3">
          <h3 className="font-semibold">Engine Status</h3>
          <div className="grid grid-cols-2 md:grid-cols-4 gap-2 text-sm">
            <Stat label="State" value={status.state} />
            <Stat
              label="Encoder"
              value={status.encoder ? `${status.encoder.name}${status.encoder.hardware ? " (GPU)" : ""}` : "—"}
            />
            <Stat label="Output" value={status.buffer ? `${status.buffer.outputWidth}x${status.buffer.outputHeight}` : "—"} />
            <Stat label="Video FPS" value={status.buffer ? String(status.buffer.videoFps.toFixed(1)) : "—"} />
          </div>
          {status.encoder && (
            <div className="text-xs text-muted">
              {status.encoder.vendor} · ffmpeg {status.encoder.ffmpegVersion ?? "unknown version"}
            </div>
          )}
          {buffer && <BufferMeter buffer={buffer} />}
          <div className="text-sm text-muted grid grid-cols-2 md:grid-cols-4 gap-1">
            <div>Buffered: {buffer ? formatMs(buffer.spanMs) : "-"}</div>
            <div>Window: {buffer ? formatMs(buffer.capacityMs) : "-"}</div>
            <div>Ring buffer: {buffer ? formatBytes(buffer.bytes) : "-"}</div>
            <div>Process RAM: {buffer ? formatBytes(buffer.processMemoryBytes) : "-"}</div>
          </div>
          <div className="text-xs text-muted flex flex-wrap gap-x-4 gap-y-1">
            <span>Video RAM: {buffer ? formatBytes(buffer.videoBytes) : "-"}</span>
            <span>System audio RAM: {buffer ? formatBytes(buffer.systemAudioBytes) : "-"}</span>
            <span>Mic RAM: {buffer ? formatBytes(buffer.microphoneBytes) : "-"}</span>
          </div>
          <div className="text-sm text-muted flex flex-wrap gap-x-4 gap-y-1">
            <span>System audio: {buffer ? (buffer.systemAudioReady ? "ready" : "off") : "off"}</span>
            <span>Microphone: {buffer ? (buffer.microphoneReady ? "ready" : "off") : "off"}</span>
            <span>Tracks: {buffer ? [buffer.systemAudioTrack ? "sys" : "", buffer.microphoneTrack ? "mic" : ""].filter(Boolean).join(" + ") || "none" : "none"}</span>
          </div>
        </div>
      ) : (
        <div className="glass p-4">Waiting for status…</div>
      )}
    </div>
  );
}

function Stat({ label, value }: { label: string; value: string }) {
  return (
    <div className="glass p-2 text-center">
      <div className="text-xs text-muted">{label}</div>
      <div className="font-semibold">{value}</div>
    </div>
  );
}

function BufferMeter({ buffer }: { buffer: BufferStats }) {
  const pct = Math.min(100, (buffer.spanMs / Math.max(1, buffer.capacityMs)) * 100);
  return (
    <div>
      <div className="flex justify-between text-xs mb-1">
        <span>
          Buffer fill: {formatMs(buffer.spanMs)} / {formatMs(buffer.capacityMs)}
        </span>
        <span>{pct.toFixed(0)}%</span>
      </div>
      <div className="h-2 rounded-full bg-white/10 overflow-hidden">
        <div
          className="h-full bg-gradient-to-r from-[#ff3b5c] to-[#ff8a3d]"
          style={{ width: `${pct}%` }}
        />
      </div>
    </div>
  );
}

function formatMs(ms: number): string {
  if (ms >= 1000) return `${(ms / 1000).toFixed(1)} s`;
  return `${ms} ms`;
}
