import { useEffect, useRef } from "react";
import type { Ui } from "../App";
import type { OverlayMode } from "../types";
import { PRESET_BUFFER_SECONDS } from "../api";

interface Props {
  ui: Ui;
  mode: OverlayMode;
}

const AUTO_HIDE_MS = 10_000;

export default function OverlayHud({ ui, mode }: Props) {
  const buffer = ui.status?.buffer ?? null;
  const cfg = ui.config;

  // Auto-hide the expanded overlay after a while without interaction.
  const autoHide = useRef<ReturnType<typeof setTimeout> | null>(null);
  useEffect(() => {
    if (mode === "controls") {
      if (autoHide.current) clearTimeout(autoHide.current);
      autoHide.current = setTimeout(() => {
        void ui.overlaySetMode("hidden");
      }, AUTO_HIDE_MS);
    } else if (autoHide.current) {
      clearTimeout(autoHide.current);
      autoHide.current = null;
    }
    return () => {
      if (autoHide.current) clearTimeout(autoHide.current);
    };
  }, [mode, ui]);

  if (mode === "hidden" || !cfg) return null;

  const updateCfg = async (patch: Partial<typeof cfg>) => {
    const next = { ...cfg, ...patch };
    await ui.saveConfig(next);
  };

  return (
    <div className="pointer-events-auto">
      {mode === "pill" ? (
        <div className="glass-strong px-4 py-2 flex items-center gap-3 text-sm w-[680px]">
          <span className="text-accent animate-pulse-dot">●</span>
          <span>BUFFERING</span>
          <span>{cfg.bufferSeconds}s</span>
          <span>{cfg.resolution}</span>
          <span>{cfg.fps} fps</span>
          <span>{cfg.bitrateMbps} Mbps</span>
          <span className="ml-auto text-xs text-muted">{cfg.clipHotkey} save · {cfg.overlayHotkey} hide</span>
        </div>
      ) : (
        <div className="glass-strong p-4 w-[760px] space-y-3">
          <div className="flex items-center gap-2">
            <b>OPENREPLAY HUD</b>
            <span className="text-xs text-muted flex-1 truncate">
              {buffer
                ? `${buffer.spanMs} ms / ${buffer.capacityMs} ms · ${buffer.videoFps.toFixed(1)} fps`
                : "waiting for frames…"}
            </span>
            <button
              className="px-2 py-1 text-xs rounded glass"
              onClick={() => void ui.overlaySetMode("pill")}
            >
              Pin
            </button>
            <button
              className="px-2 py-1 text-xs rounded glass"
              onClick={() => void ui.overlaySetMode("hidden")}
            >
              ✕
            </button>
          </div>
          <div className="flex gap-2 flex-wrap">
            {PRESET_BUFFER_SECONDS.map((s) => (
              <button
                key={s}
                className={`px-2 py-1 text-xs rounded-lg ${
                  cfg.bufferSeconds === s ? "bg-white/15" : "glass"
                }`}
                onClick={() => void updateCfg({ bufferSeconds: s })}
              >
                {s}s
              </button>
            ))}
          </div>
          <div className="flex gap-2 flex-wrap items-center">
            <select
              className="bg-black/40 rounded px-2 py-1 text-xs"
              value={cfg.resolution}
              onChange={(e) => void updateCfg({ resolution: e.target.value as typeof cfg.resolution })}
            >
              <option value="Native">Native</option>
              <option value="1080p">1080p</option>
              <option value="720p">720p</option>
            </select>
            <select
              className="bg-black/40 rounded px-2 py-1 text-xs"
              value={String(cfg.fps)}
              onChange={(e) => void updateCfg({ fps: Number(e.target.value) })}
            >
              <option value="30">30 fps</option>
              <option value="60">60 fps</option>
            </select>
            <input
              className="w-20 bg-black/40 rounded px-2 py-1 text-xs"
              type="number"
              value={cfg.bitrateMbps}
              onChange={(e) => void updateCfg({ bitrateMbps: Number(e.target.value) })}
            />
            <span className="text-xs text-muted">Mbps</span>
          </div>
          <div className="flex gap-2 items-center text-xs">
            <label>
              <input
                type="checkbox"
                className="accent-[#ff3b5c]"
                checked={cfg.captureSystemAudio}
                onChange={(e) => void updateCfg({ captureSystemAudio: e.target.checked })}
              />{" "}
              System audio
            </label>
            <label>
              <input
                type="checkbox"
                className="accent-[#ff3b5c]"
                checked={cfg.captureMicrophone}
                onChange={(e) => void updateCfg({ captureMicrophone: e.target.checked })}
              />{" "}
              Mic
            </label>
            <span className="ml-auto">
              Output: {cfg.outputDir.split(/[\\/]/).pop()}
            </span>
          </div>
          <button
            className="px-4 py-2 rounded-lg bg-[#ff3b5c] text-white"
            onClick={() => void ui.saveClip()}
          >
            Save Clip
          </button>
        </div>
      )}
    </div>
  );
}
