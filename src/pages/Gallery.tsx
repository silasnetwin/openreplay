import { useEffect, useState } from "react";
import { convertFileSrc } from "@tauri-apps/api/core";
import type { Ui } from "../App";
import type { ClipMeta } from "../types";

interface Props {
  ui: Ui;
  highlight: string | null;
}

function formatBytes(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / 1024 / 1024).toFixed(1)} MB`;
}

function formatMs(ms: number | null): string {
  if (ms === null || ms === undefined) return "—";
  if (ms >= 1000) return `${(ms / 1000).toFixed(1)} s`;
  return `${ms} ms`;
}

export default function Gallery({ ui, highlight }: Props) {
  const [clips, setClips] = useState<ClipMeta[]>([]);
  const [selected, setSelected] = useState<ClipMeta | null>(null);
  const [startMs, setStartMs] = useState(0);
  const [endMs, setEndMs] = useState(5000);
  const [message, setMessage] = useState<string | null>(null);

  useEffect(() => {
    let cancelled = false;
    ui.refreshClips().then((list) => {
      if (!cancelled) setClips(list);
    });
    return () => {
      cancelled = true;
    };
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, []);

  useEffect(() => {
    if (highlight) {
      const clip = clips.find((c) => c.path === highlight);
      if (clip) setSelected(clip);
    }
  }, [highlight, clips]);

  const load = async () => {
    const list = await ui.refreshClips();
    setClips(list);
  };

  return (
    <div className="space-y-4 max-w-5xl">
      <h2 className="text-xl font-semibold">Clip Gallery</h2>
      {message && (
        <div className="glass-strong p-3 text-sm">{message}</div>
      )}

      <div className="grid grid-cols-3 gap-4">
        {/* List */}
        <div className="glass p-3 space-y-2 max-h-[60vh] overflow-auto">
          {clips.length === 0 && <div className="text-sm text-muted p-2">No clips yet.</div>}
          {clips.map((c) => (
            <button
              key={c.path}
              className={`w-full text-left p-2 rounded-lg ${
                selected?.path === c.path ? "bg-white/10" : "hover:bg-white/5"
              }`}
              onClick={() => setSelected(c)}
            >
              <div className="text-sm font-medium truncate">{c.fileName}</div>
              <div className="text-xs text-muted">
                {formatBytes(c.sizeBytes)} · {formatMs(c.durationMs)}
              </div>
            </button>
          ))}
        </div>

        {/* Preview + actions */}
        <div className="col-span-2 space-y-4">
          {selected ? (
            <>
              <div className="glass p-3">
                <video
                  controls
                  className="w-full rounded-lg bg-black"
                  src={convertFileSrc(selected.path)}
                />
              </div>
              <div className="glass p-3 flex flex-wrap gap-2 items-center">
                <input
                  className="w-24 bg-black/40 rounded px-2 py-1"
                  value={startMs}
                  onChange={(e) => setStartMs(Number(e.target.value))}
                  placeholder="start ms"
                />
                <span>—</span>
                <input
                  className="w-24 bg-black/40 rounded px-2 py-1"
                  value={endMs}
                  onChange={(e) => setEndMs(Number(e.target.value))}
                  placeholder="end ms"
                />
                <button
                  className="px-4 py-2 rounded-lg bg-[#ff3b5c] text-white"
                  onClick={async () => {
                    const clip = await ui.trimClip(selected.path, startMs, endMs);
                    if (clip) {
                      setMessage(`Trimmed to ${clip.fileName}`);
                      await load();
                    }
                  }}
                >
                  Trim (stream copy)
                </button>
                <button
                  className="px-4 py-2 rounded-lg glass-strong"
                  onClick={() => void ui.copyClip(selected.path)}
                >
                  Copy
                </button>
                <button
                  className="px-4 py-2 rounded-lg glass-strong"
                  onClick={() => void ui.revealClip(selected.path)}
                >
                  Reveal
                </button>
                <button
                  className="px-4 py-2 rounded-lg glass-strong"
                  onClick={() => void ui.openClip(selected.path)}
                >
                  Open
                </button>
                <button
                  className="px-4 py-2 rounded-lg glass-strong text-red-300"
                  onClick={async () => {
                    await ui.removeClip(selected.path);
                    setSelected(null);
                    await load();
                  }}
                >
                  Delete
                </button>
              </div>
            </>
          ) : (
            <div className="glass p-6 text-muted">Select a clip to preview it.</div>
          )}
        </div>
      </div>
    </div>
  );
}
