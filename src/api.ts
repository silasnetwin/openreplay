import { invoke } from "@tauri-apps/api/core";
import type {
  AppConfig,
  AppInfo,
  AudioDeviceInfo,
  ClipMeta,
  EncoderPreference,
  EngineStatus,
  MonitorInfo,
  OverlayMode,
  Resolution,
} from "./types";

export const api = {
  getConfig: () => invoke("get_config") as Promise<AppConfig>,
  updateConfig: (config: AppConfig) => invoke("update_config", { config }),
  getStatus: () => invoke("get_status") as Promise<EngineStatus>,
  startEngine: () => invoke("start_engine"),
  stopEngine: () => invoke("stop_engine"),
  restartEngine: () => invoke("restart_engine"),
  saveClip: (duration_ms?: number) => invoke("save_clip", { duration_ms }),
  listClips: () => invoke("list_clips") as Promise<ClipMeta[]>,
  trimClip: (path: string, start_ms: number, end_ms: number) =>
    invoke("trim_clip", { path, start_ms, end_ms }) as Promise<ClipMeta>,
  deleteClip: (path: string) => invoke("delete_clip", { path }),
  copyClip: (path: string) => invoke("copy_clip", { path }),
  revealClip: (path: string) => invoke("reveal_clip", { path }),
  openClip: (path: string) => invoke("open_clip", { path }),
  openOutputFolder: () => invoke("open_output_folder"),
  listMonitors: () => invoke("list_monitors") as Promise<MonitorInfo[]>,
  listMicrophones: () => invoke("list_microphones") as Promise<AudioDeviceInfo[]>,
  overlaySetMode: (mode: OverlayMode) => invoke("overlay_set_mode", { mode }),
  overlayGetMode: () => invoke("overlay_get_mode") as Promise<OverlayMode>,
  hideToast: () => invoke("hide_toast"),
  openMain: (section?: string, highlight?: string) =>
    invoke("open_main", { section, highlight }),
  testSound: () => invoke("test_sound"),
  getAppInfo: () => invoke("get_app_info") as Promise<AppInfo>,
};

export const PRESET_BUFFER_SECONDS = [15, 30, 60, 120, 300];
export const ENCODER_OPTIONS: { value: EncoderPreference; label: string }[] = [
  { value: "Auto", label: "Auto (best available)" },
  { value: "Nvenc", label: "NVIDIA NVENC" },
  { value: "Amf", label: "AMD AMF" },
  { value: "Qsv", label: "Intel QuickSync" },
  { value: "Software", label: "Software (libx264)" },
];

export const RESOLUTION_OPTIONS: { value: Resolution; label: string }[] = [
  { value: "Native", label: "Native" },
  { value: "1080p", label: "1080p" },
  { value: "720p", label: "720p" },
];
