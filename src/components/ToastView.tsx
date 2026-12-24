import { useEffect, useState } from "react";
import type { ToastPayload } from "../types";
import { api } from "../api";

interface Props {
  toast: ToastPayload | null;
  onDone: () => void;
}

const AUTO_HIDE_MS = 5_000;

export default function ToastView({ toast, onDone }: Props) {
  const [visible, setVisible] = useState(false);

  useEffect(() => {
    if (!toast) return;
    setVisible(true);
    const t = setTimeout(async () => {
      await api.hideToast();
      onDone();
    }, AUTO_HIDE_MS);
    return () => clearTimeout(t);
  }, [toast, onDone]);

  if (!toast) return null;

  const clip = toast.kind === "saved" ? toast.clip : null;

  return (
    <div
      className={`glass-strong animate-toast-in w-[372px] p-4 cursor-pointer ${visible ? "" : "hidden"}`}
      onClick={() => {
        if (clip) {
          void api.openMain("gallery", clip.path);
          void api.hideToast();
          onDone();
        } else {
          void api.hideToast();
          onDone();
        }
      }}
    >
      {toast.kind === "saved" ? (
        <>
          <div className="text-accent font-bold">Clip Saved!</div>
          <div className="text-sm mt-1 truncate">{clip!.fileName}</div>
          <div className="text-xs text-muted">
            {clip!.sizeBytes.toLocaleString()} bytes
            {clip!.durationMs !== null ? ` · ${(clip!.durationMs / 1000).toFixed(1)} s` : ""}
          </div>
        </>
      ) : (
        <>
          <div className="text-red-300 font-bold">Save Failed</div>
          <div className="text-sm mt-1">{toast.message}</div>
        </>
      )}
    </div>
  );
}
