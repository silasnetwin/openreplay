// TypeScript mirrors of the Rust serde shapes (camelCase for structs).

export type EngineState = "idle" | "starting" | "buffering" | "error" | "stopping";

export interface EncoderInfo {
  name: string;
  vendor: string;
  hardware: boolean;
  ffmpegPath: string;
  ffmpegVersion: string | null;
}

export interface BufferStats {
  spanMs: number;
  capacityMs: number;
  bytes: number;
  videoBytes: number;
  systemAudioBytes: number;
  microphoneBytes: number;
  processMemoryBytes: number;
  videoFps: number;
  outputWidth: number;
  outputHeight: number;
  videoReady: boolean;
  systemAudioReady: boolean;
  microphoneReady: boolean;
  systemAudioTrack: boolean;
  microphoneTrack: boolean;
  saving: boolean;
}

export interface EngineStatus {
  state: EngineState;
  encoder: EncoderInfo | null;
  error: string | null;
  warning: string | null;
  buffer: BufferStats;
  hotkeyErrors: string[];
}

export interface ClipMeta {
  path: string;
  fileName: string;
  sizeBytes: number;
  createdAtMs: number;
  durationMs: number | null;
}

export type Resolution = "Native" | "1080p" | "720p";
export type EncoderPreference = "Auto" | "Nvenc" | "Amf" | "Qsv" | "Software";
export type OverlayMode = "hidden" | "controls" | "pill";

export interface AppConfig {
  bufferSeconds: number;
  resolution: Resolution;
  fps: number;
  bitrateMbps: number;
  captureSystemAudio: boolean;
  captureMicrophone: boolean;
  microphoneDevice: string | null;
  micGain: number;
  audioBitrateKbps: number;
  outputDir: string;
  clipHotkey: string;
  overlayHotkey: string;
  overlayEnabled: boolean;
  toastEnabled: boolean;
  soundEnabled: boolean;
  monitorIndex: number;
  captureCursor: boolean;
  allowSoftwareFallback: boolean;
  preferredEncoder: EncoderPreference;
  autoStart: boolean;
  minimizeToTrayOnClose: boolean;
  onboardingDone: boolean;
}

export interface AppInfo {
  version: string;
  ffmpegPath: string | null;
  ffmpegVersion: string | null;
  configPath: string;
  dataDir: string;
}

export interface MonitorInfo {
  index: number;
  name: string;
  deviceName: string;
  width: number;
  height: number;
  refreshRate: number;
  isPrimary: boolean;
}

export interface AudioDeviceInfo {
  id: string;
  name: string;
  isDefault: boolean;
}

export type ToastPayload =
  | { kind: "saved"; clip: ClipMeta }
  | { kind: "error"; message: string };

export type Page = "dashboard" | "gallery" | "settings";
