import { useState } from "react";
import { open } from "@tauri-apps/plugin-dialog";
import type { Ui } from "../App";
import type { AppConfig, EncoderPreference, Resolution } from "../types";
import { ENCODER_OPTIONS, RESOLUTION_OPTIONS } from "../api";

interface Props {
  ui: Ui;
}

export default function Settings({ ui }: Props) {
  const [cfg, setCfg] = useState<AppConfig | null>(ui.config ? { ...ui.config } : null);


  if (!cfg) return null;

  const update = (patch: Partial<AppConfig>) => {
    setCfg({ ...cfg, ...patch });
  };

  const save = async () => {
    if (!cfg) return;
    await ui.saveConfig(cfg);
  };

  return (
    <div className="max-w-2xl space-y-4">
      <h2 className="text-xl font-semibold">Settings</h2>
      <div className="glass p-4 space-y-4">
        <div className="grid grid-cols-2 gap-3">
          <NumField label="Buffer length (s)" value={cfg.bufferSeconds} min={5} max={900} onChange={(v) => update({ bufferSeconds: v })} />
          <SelField
            label="Resolution"
            value={cfg.resolution}
            options={RESOLUTION_OPTIONS.map((o) => ({ value: o.value, label: o.label }))}
            onChange={(v) => update({ resolution: v as Resolution })}
          />
          <SelField
            label="FPS"
            value={String(cfg.fps)}
            options={[
              { value: "30", label: "30 fps" },
              { value: "60", label: "60 fps" },
            ]}
            onChange={(v) => update({ fps: Number(v) })}
          />
          <NumField label="Video bitrate (Mbps)" value={cfg.bitrateMbps} min={4} max={80} onChange={(v) => update({ bitrateMbps: v })} />
          <NumField label="Audio bitrate (kbps)" value={cfg.audioBitrateKbps} min={64} max={320} onChange={(v) => update({ audioBitrateKbps: v })} />
          <NumField label="Mic gain (×)" value={cfg.micGain} min={0} max={2} step={0.1} onChange={(v) => update({ micGain: v })} />
        </div>

        <div className="flex items-center gap-4 flex-wrap">
          <Toggle label="Capture system audio" checked={cfg.captureSystemAudio} onChange={(v) => update({ captureSystemAudio: v })} />
          <Toggle label="Capture microphone" checked={cfg.captureMicrophone} onChange={(v) => update({ captureMicrophone: v })} />
          <Toggle label="Overlay HUD" checked={cfg.overlayEnabled} onChange={(v) => update({ overlayEnabled: v })} />
          <Toggle label="Clip toast" checked={cfg.toastEnabled} onChange={(v) => update({ toastEnabled: v })} />
          <Toggle label="Sound on save" checked={cfg.soundEnabled} onChange={(v) => update({ soundEnabled: v })} />
          <Toggle label="Minimize to tray on close" checked={cfg.minimizeToTrayOnClose} onChange={(v) => update({ minimizeToTrayOnClose: v })} />
          <Toggle label="Auto start" checked={cfg.autoStart} onChange={(v) => update({ autoStart: v })} />
          <Toggle label="Capture cursor" checked={cfg.captureCursor} onChange={(v) => update({ captureCursor: v })} />
          <Toggle label="Allow software fallback" checked={cfg.allowSoftwareFallback} onChange={(v) => update({ allowSoftwareFallback: v })} />
        </div>

        <div className="grid grid-cols-2 gap-3">
          <SelField
            label="Preferred encoder"
            value={cfg.preferredEncoder}
            options={ENCODER_OPTIONS}
            onChange={(v) => update({ preferredEncoder: v as EncoderPreference })}
          />
          <TextField label="Clip hotkey" value={cfg.clipHotkey} onChange={(v) => update({ clipHotkey: v })} />
          <TextField label="Overlay hotkey" value={cfg.overlayHotkey} onChange={(v) => update({ overlayHotkey: v })} />
          <TextField label="Output folder" value={cfg.outputDir} onChange={(v) => update({ outputDir: v })} />
        </div>
        <button
          className="px-4 py-2 rounded-lg glass-strong"
          onClick={async () => {
            const path = await open({ directory: true, canSelectFolders: true });
            if (path) update({ outputDir: String(path) });
          }}
        >
          Browse Output Folder
        </button>

        <div className="flex gap-2">
          <button className="px-4 py-2 rounded-lg bg-[#ff3b5c] text-white" onClick={() => void save()}>
            Save Settings
          </button>
          <button className="px-4 py-2 rounded-lg glass-strong" onClick={() => setCfg({ ...cfg })}>
            Reset
          </button>
        </div>
      </div>
    </div>
  );
}

function Toggle({ label, checked, onChange }: { label: string; checked: boolean; onChange: (v: boolean) => void }) {
  return (
    <label className="flex items-center gap-2 text-sm cursor-pointer">
      <input
        type="checkbox"
        className="accent-[#ff3b5c]"
        checked={checked}
        onChange={(e) => onChange(e.target.checked)}
      />
      {label}
    </label>
  );
}

function NumField({
  label,
  value,
  min,
  max,
  step,
  onChange,
}: {
  label: string;
  value: number;
  min: number;
  max: number;
  step?: number;
  onChange: (v: number) => void;
}) {
  return (
    <div>
      <div className="text-xs text-muted mb-1">{label}</div>
      <input
        className="w-full bg-black/40 rounded px-2 py-1"
        type="number"
        value={value}
        min={min}
        max={max}
        step={step ?? 1}
        onChange={(e) => onChange(Number(e.target.value))}
      />
    </div>
  );
}

function SelField({
  label,
  value,
  options,
  onChange,
}: {
  label: string;
  value: string;
  options: { value: string; label: string }[];
  onChange: (v: string) => void;
}) {
  return (
    <div>
      <div className="text-xs text-muted mb-1">{label}</div>
      <select
        className="w-full bg-black/40 rounded px-2 py-1"
        value={value}
        onChange={(e) => onChange(e.target.value)}
      >
        {options.map((o) => (
          <option key={o.value} value={o.value}>
            {o.label}
          </option>
        ))}
      </select>
    </div>
  );
}

function TextField({
  label,
  value,
  onChange,
}: {
  label: string;
  value: string;
  onChange: (v: string) => void;
}) {
  return (
    <div>
      <div className="text-xs text-muted mb-1">{label}</div>
      <input
        className="w-full bg-black/40 rounded px-2 py-1"
        value={value}
        onChange={(e) => onChange(e.target.value)}
      />
    </div>
  );
}
