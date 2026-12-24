import { useCallback, useEffect, useState } from "react";
import { getCurrentWindow } from "@tauri-apps/api/window";
import { listen, UnlistenFn } from "@tauri-apps/api/event";
import {
  api,
} from "./api";
import type {
  AppConfig,
  AppInfo,
  ClipMeta,
  EngineStatus,
  OverlayMode,
  Page,
  ToastPayload,
} from "./types";
import Dashboard from "./pages/Dashboard";
import Gallery from "./pages/Gallery";
import Settings from "./pages/Settings";
import OverlayHud from "./components/OverlayHud";
import ToastView from "./components/ToastView";

// The initial data load can race the Rust `setup` hook: Tauri webviews can
// start loading before `app.manage(state)` runs, so state-based commands
// (get_config, get_status, list_clips) transiently fail. Retry briefly.
const sleep = (ms: number) => new Promise<void>((r) => setTimeout(r, ms));

async function invokeWithRetry<T>(fn: () => Promise<T>): Promise<T> {
  if (typeof (window as any).__TAURI_INTERNALS__ === "undefined") {
    // Not running inside the Tauri webview (e.g. vite dev in a browser).
    return fn();
  }
  let last: unknown;
  for (let i = 0; i < 24; i++) {
    try {
      return await fn();
    } catch (e) {
      last = e;
      await sleep(250);
    }
  }
  throw last;
}

/** `getCurrentWindow()` throws outside the Tauri webview; fall back to "main". */
function currentWindowLabel(): string {
  try {
    return getCurrentWindow().label;
  } catch {
    return "main";
  }
}

export interface Ui {
  config: AppConfig;
  status: EngineStatus | null;
  clips: ClipMeta[];
  route: Page;
  setRoute: (r: Page) => void;
  navigate: (page: Page, highlight?: string) => void;
  saveConfig: (c: AppConfig) => Promise<void>;
  startEngine: () => void;
  stopEngine: () => void;
  restartEngine: () => void;
  saveClip: (duration_ms?: number) => Promise<void>;
  refreshClips: () => Promise<ClipMeta[]>;
  removeClip: (path: string) => Promise<void>;
  trimClip: (
    path: string,
    start_ms: number,
    end_ms: number
  ) => Promise<ClipMeta | null>;
  copyClip: (path: string) => Promise<void>;
  revealClip: (path: string) => Promise<void>;
  openClip: (path: string) => Promise<void>;
  openMain: (section?: string, highlight?: string) => Promise<void>;
  overlaySetMode: (mode: OverlayMode) => Promise<void>;
  hideToast: () => Promise<void>;
  appInfo: AppInfo | null;
}

export default function App() {
  const label = currentWindowLabel();
  const [config, setConfig] = useState<AppConfig | null>(null);
  const [status, setStatus] = useState<EngineStatus | null>(null);
  const [clips, setClips] = useState<ClipMeta[]>([]);
  const [route, setRoute] = useState<Page>("dashboard");
  const [highlight, setHighlight] = useState<string | null>(null);
  const [saveError, setSaveError] = useState<string | null>(null);
  const [appInfo, setAppInfo] = useState<AppInfo | null>(null);
  const [toastPayload, setToastPayload] = useState<ToastPayload | null>(null);
  const [overlayMode, setOverlayMode] = useState<OverlayMode>("hidden");

  useEffect(() => {
    let cancelled = false;
    (async () => {
      try {
        const cfg = await invokeWithRetry(() => api.getConfig());
        if (!cancelled) setConfig(cfg);
        const info = await invokeWithRetry(() => api.getAppInfo());
        if (!cancelled) setAppInfo(info);
      } catch (e) {
        console.error("failed to load config", e);
      }
    })();
    return () => {
      cancelled = true;
    };
  }, []);

  useEffect(() => {
    if (!config) return;
    invokeWithRetry(() => api.getStatus())
      .then((s) => setStatus(s))
      .catch(() => {});
    invokeWithRetry(() => api.listClips())
      .then((list) => setClips(list))
      .catch(() => {});
    const un1 = listen("engine-status", (e) => {
      // Avoid unnecessary re-renders while the window is hidden to tray.
      if (!document.hidden) setStatus(e.payload as EngineStatus);
    });
    const un2 = listen("clip-saved", (e) => {
      const clip = e.payload as ClipMeta;
      setClips((prev) => [clip, ...prev.filter((c) => c.path !== clip.path)]);
    });
    const un3 = listen("clip-save-failed", (e) => {
      setSaveError(e.payload as string);
    });
    const un4 = listen("config-changed", (e) => setConfig(e.payload as AppConfig));
    const un5 = listen("navigate", (e) => {
      const p = e.payload as { section: Page; highlight?: string | null };
      setRoute(p.section ?? "dashboard");
      if (p.highlight) setHighlight(p.highlight);
    });
    return () => {
      un1.then((f) => f());
      un2.then((f) => f());
      un3.then((f) => f());
      un4.then((f) => f());
      un5.then((f) => f());
    };
  }, [config]);

  // Overlay window: sync mode and listen for mode changes.
  useEffect(() => {
    if (label !== "overlay") return;
    let unlisten: UnlistenFn | undefined;
    (async () => {
      try {
        setOverlayMode(await api.overlayGetMode());
      } catch {}
      unlisten = await listen("overlay-mode", (e) =>
        setOverlayMode(e.payload as OverlayMode)
      );
    })();
    return () => {
      unlisten?.();
    };
  }, [label]);

  // Toast window: listen for the targeted toast-show event.
  useEffect(() => {
    if (label !== "toast") return;
    let unlisten: UnlistenFn | undefined;
    (async () => {
      unlisten = await listen("toast-show", (e) => {
        setToastPayload(e.payload as ToastPayload);
      });
    })();
    return () => {
      unlisten?.();
    };
  }, [label]);

  const navigate = useCallback((page: Page, highlight?: string) => {
    setRoute(page);
    if (highlight) setHighlight(highlight);
  }, []);

  const ui: Ui | null = config ? {
    config,
    status,
    clips,
    route,
    setRoute,
    navigate,
    saveConfig: async (c) => {
      const result = await api.updateConfig(c);
      if (result && typeof result === "object") setConfig(result as AppConfig);
    },
    startEngine: () => api.startEngine(),
    stopEngine: () => api.stopEngine(),
    restartEngine: () => api.restartEngine(),
    saveClip: async (duration_ms?: number) => {
      try {
        await api.saveClip(duration_ms);
      } catch (e) {
        setSaveError(String(e));
      }
    },
    refreshClips: async () => {
      const list = await api.listClips();
      setClips(list);
      return list;
    },
    removeClip: async (path) => {
      await api.deleteClip(path);
      setClips((prev) => prev.filter((c) => c.path !== path));
    },
    trimClip: async (path, start_ms, end_ms) => {
      try {
        const clip = await api.trimClip(path, start_ms, end_ms);
        setClips((prev) => [clip, ...prev.filter((c) => c.path !== clip.path)]);
        return clip;
      } catch (e) {
        console.error("trim failed", e);
        return null;
      }
    },
    copyClip: async (path) => {
      await api.copyClip(path);
    },
    revealClip: async (path) => {
      await api.revealClip(path);
    },
    openClip: async (path) => {
      await api.openClip(path);
    },
    openMain: async (section, highlight) => {
      await api.openMain(section, highlight);
    },
    overlaySetMode: async (mode) => {
      await api.overlaySetMode(mode);
    },
    hideToast: async () => {
      await api.hideToast();
    },
    appInfo,
  } : null;

  if (label === "overlay") {
    if (!ui) return null;
    return <OverlayHud ui={ui} mode={overlayMode} />;
  }
  if (label === "toast") {
    return (
      <ToastView
        toast={toastPayload}
        onDone={async () => {
          setToastPayload(null);
        }}
      />
    );
  }
  if (!ui || !config) return null;
  return (
    <div className="flex h-screen">
      {/* Sidebar */}
      <aside className="w-52 shrink-0 glass m-3 flex flex-col gap-1 p-3">
        <h1 className="text-lg font-bold px-2 py-1">OpenReplay</h1>
        {(
          [
            { id: "dashboard" as Page, label: "Dashboard" },
            { id: "gallery" as Page, label: "Clips" },
            { id: "settings" as Page, label: "Settings" },
          ]
        ).map((item) => (
          <button
            key={item.id}
            onClick={() => ui.setRoute(item.id)}
            className={`text-left px-3 py-2 rounded-lg ${
              ui.route === item.id ? "bg-white/10" : "hover:bg-white/5"
            }`}
          >
            {item.label}
          </button>
        ))}
        <div className="mt-2 px-2 py-2 text-xs text-muted">
          Hotkeys: {config.clipHotkey} (save), {config.overlayHotkey} (overlay)
        </div>
      </aside>
      {/* Content */}
      <main className="flex-1 overflow-auto p-4">
        {ui.route === "dashboard" && (
          <Dashboard ui={ui} saveError={saveError} setSaveError={setSaveError} />
        )}
        {ui.route === "gallery" && <Gallery ui={ui} highlight={highlight} />}
        {ui.route === "settings" && <Settings ui={ui} />}
      </main>
    </div>
  );
}
