//! Persistent configuration for OpenReplay.
//!
//! Serialized as JSON (camelCase so the React frontend can consume it as-is).

use std::fs;
use std::path::PathBuf;

use serde::{Deserialize, Serialize};

/// Buffer window presets offered in the HUD.
pub const BUFFER_PRESETS_SECONDS: [u32; 5] = [15, 30, 60, 120, 300];

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum Resolution {
    /// Capture at the monitor's native resolution.
    Native,
    /// Downscale so the height is at most 1080 (preserving aspect ratio).
    #[serde(rename = "1080p")]
    P1080,
    /// Downscale so the height is at most 720 (preserving aspect ratio).
    #[serde(rename = "720p")]
    P720,
}

impl Resolution {
    /// Target height, `None` for native.
    #[must_use]
    pub const fn max_height(self) -> Option<u32> {
        match self {
            Self::Native => None,
            Self::P1080 => Some(1080),
            Self::P720 => Some(720),
        }
    }

    #[must_use]
    pub const fn label(self) -> &'static str {
        match self {
            Self::Native => "Native",
            Self::P1080 => "1080p",
            Self::P720 => "720p",
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum EncoderPreference {
    /// Pick the best available hardware encoder (NVENC -> AMF -> QuickSync).
    Auto,
    Nvenc,
    Amf,
    Qsv,
    /// CPU encoding (libx264), only useful on machines without GPU encoders.
    Software,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct AppConfig {
    /// Replay buffer length in seconds (5..=900).
    pub buffer_seconds: u32,
    pub resolution: Resolution,
    pub fps: u32,
    pub bitrate_mbps: u32,
    pub capture_system_audio: bool,
    pub capture_microphone: bool,
    /// WASAPI capture device id for the microphone; `None` uses the default device.
    pub microphone_device: Option<String>,
    /// Microphone gain multiplier (0.0..=2.0).
    pub mic_gain: f32,
    pub audio_bitrate_kbps: u32,
    pub output_dir: String,
    pub clip_hotkey: String,
    pub overlay_hotkey: String,
    pub overlay_enabled: bool,
    pub toast_enabled: bool,
    pub sound_enabled: bool,
    /// 0-based monitor index (0 = primary monitor).
    pub monitor_index: usize,
    pub capture_cursor: bool,
    /// Allow falling back to libx264 when no GPU encoder is usable.
    pub allow_software_fallback: bool,
    pub preferred_encoder: EncoderPreference,
    pub auto_start: bool,
    pub minimize_to_tray_on_close: bool,
    /// Informational: shows the overlay HUD hint once on first run.
    pub onboarding_done: bool,
}

impl Default for AppConfig {
    fn default() -> Self {
        Self {
            buffer_seconds: 30,
            resolution: Resolution::P1080,
            fps: 60,
            bitrate_mbps: 20,
            capture_system_audio: true,
            capture_microphone: false,
            microphone_device: None,
            mic_gain: 1.0,
            audio_bitrate_kbps: 160,
            output_dir: default_output_dir(),
            clip_hotkey: "Alt+0".into(),
            overlay_hotkey: "Alt+9".into(),
            overlay_enabled: true,
            toast_enabled: true,
            sound_enabled: true,
            monitor_index: 0,
            capture_cursor: true,
            allow_software_fallback: false,
            preferred_encoder: EncoderPreference::Auto,
            auto_start: true,
            minimize_to_tray_on_close: true,
            onboarding_done: false,
        }
    }
}

impl AppConfig {
    /// Clamps all numeric values into supported ranges and normalizes paths.
    pub fn sanitize(&mut self) {
        self.buffer_seconds = self.buffer_seconds.clamp(5, 900);
        if self.fps != 30 && self.fps != 60 {
            self.fps = 60;
        }
        self.bitrate_mbps = self.bitrate_mbps.clamp(4, 80);
        self.audio_bitrate_kbps = self.audio_bitrate_kbps.clamp(64, 320);
        self.mic_gain = self.mic_gain.clamp(0.0, 2.0);
        if !self.mic_gain.is_finite() {
            self.mic_gain = 1.0;
        }
        self.clip_hotkey = self.clip_hotkey.trim().to_string();
        self.overlay_hotkey = self.overlay_hotkey.trim().to_string();
        if self.clip_hotkey.is_empty() {
            self.clip_hotkey = "Alt+0".into();
        }
        if self.overlay_hotkey.is_empty() {
            self.overlay_hotkey = "Alt+9".into();
        }
        if self.output_dir.trim().is_empty() {
            self.output_dir = default_output_dir();
        }
        self.output_dir = self.output_dir.trim().to_string();
    }

    /// Runtime buffer time window in milliseconds (with a little headroom so
    /// a saved clip never ends short because of GOP granularity).
    #[must_use]
    pub fn buffer_window_ms(&self) -> u64 {
        u64::from(self.buffer_seconds) * 1_000
    }

    /// Conservative ring byte budget for a stream with the given bitrate.
    #[must_use]
    pub fn video_ring_byte_budget(&self) -> usize {
        // seconds * bitrate bytes * 1.6 headroom for VBR peaks and keyframe spikes.
        let bytes_per_sec = u64::from(self.bitrate_mbps) * 1_000_000 / 8;
        let total = bytes_per_sec.saturating_mul(u64::from(self.buffer_seconds));
        usize::try_from(total.saturating_mul(16) / 10).unwrap_or(usize::MAX)
    }

    /// Byte budget for an audio ring (AAC + framing overhead + headroom).
    #[must_use]
    pub fn audio_ring_byte_budget(&self) -> usize {
        let bytes_per_sec = u64::from(self.audio_bitrate_kbps) * 1_000 / 8;
        let total = bytes_per_sec.saturating_mul(u64::from(self.buffer_seconds));
        usize::try_from(total.saturating_mul(3) / 2).unwrap_or(usize::MAX).max(1 << 20)
    }
}

/// Default clip folder: `<Videos>/OpenReplay`.
#[must_use]
pub fn default_output_dir() -> String {
    let base = dirs::video_dir()
        .or_else(dirs::home_dir)
        .unwrap_or_else(|| PathBuf::from("."));
    base.join("OpenReplay").to_string_lossy().to_string()
}

/// `%APPDATA%/OpenReplay/config.json`.
#[must_use]
pub fn config_path() -> PathBuf {
    dirs::config_dir()
        .unwrap_or_else(|| PathBuf::from("."))
        .join("OpenReplay")
        .join("config.json")
}

/// Loads the config, falling back to defaults when the file is missing or
/// corrupt. Returns the config and an optional warning about a corrupt file.
#[must_use]
pub fn load_config() -> (AppConfig, Option<String>) {
    let path = config_path();
    let mut warning = None;
    let mut cfg = match fs::read_to_string(&path) {
        Ok(text) => match serde_json::from_str::<AppConfig>(&text) {
            Ok(mut cfg) => {
                if migrate_legacy_hotkeys(&mut cfg) {
                    if let Err(e) = save_config(&cfg) {
                        warning = Some(format!("Could not persist migrated hotkey defaults: {e}"));
                    }
                }
                cfg
            }
            Err(err) => {
                warning = Some(format!("Config file was unreadable ({err}); defaults restored."));
                AppConfig::default()
            }
        },
        Err(_) => AppConfig::default(),
    };
    cfg.sanitize();
    (cfg, warning)
}

/// Replaces the pre-0.2 hotkey defaults (`Alt+C` / `Alt+Z`) with the new
/// defaults (`Alt+0` / `Alt+9`). Returns true when something changed.
fn migrate_legacy_hotkeys(cfg: &mut AppConfig) -> bool {
    let mut changed = false;
    if cfg.clip_hotkey.trim() == "Alt+C" {
        cfg.clip_hotkey = "Alt+0".into();
        changed = true;
    }
    if cfg.overlay_hotkey.trim() == "Alt+Z" {
        cfg.overlay_hotkey = "Alt+9".into();
        changed = true;
    }
    changed
}

/// Persists the config atomically (write temp file, then rename).
pub fn save_config(cfg: &AppConfig) -> Result<(), String> {
    let path = config_path();
    if let Some(parent) = path.parent() {
        fs::create_dir_all(parent).map_err(|e| format!("Failed to create config folder: {e}"))?;
    }
    let json = serde_json::to_string_pretty(cfg).map_err(|e| format!("Failed to serialize config: {e}"))?;
    let tmp = path.with_extension("json.tmp");
    fs::write(&tmp, json).map_err(|e| format!("Failed to write config: {e}"))?;
    fs::rename(&tmp, &path).map_err(|e| format!("Failed to save config: {e}"))?;
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sanitize_clamps_values() {
        let mut cfg = AppConfig {
            buffer_seconds: 9999,
            fps: 144,
            bitrate_mbps: 1,
            mic_gain: f32::NAN,
            clip_hotkey: "  ".into(),
            output_dir: "   ".into(),
            ..AppConfig::default()
        };
        cfg.sanitize();
        assert_eq!(cfg.buffer_seconds, 900);
        assert_eq!(cfg.fps, 60);
        assert_eq!(cfg.bitrate_mbps, 4);
        assert_eq!(cfg.mic_gain, 1.0);
        assert_eq!(cfg.clip_hotkey, "Alt+0");
        assert!(!cfg.output_dir.trim().is_empty());
    }

    #[test]
    fn serde_roundtrip_uses_camel_case() {
        let cfg = AppConfig::default();
        let json = serde_json::to_string(&cfg).unwrap();
        assert!(json.contains("\"bufferSeconds\":30"));
        assert!(json.contains("\"resolution\":\"1080p\""));
        let back: AppConfig = serde_json::from_str(&json).unwrap();
        assert_eq!(cfg, back);
    }

    #[test]
    fn ring_budget_scales_with_bitrate() {
        let mut cfg = AppConfig::default();
        cfg.bitrate_mbps = 20;
        cfg.buffer_seconds = 30;
        // 20 Mbps * 30 s = 75 MB, with 1.6x headroom = 120 MB
        assert_eq!(cfg.video_ring_byte_budget(), 120_000_000);
        cfg.buffer_seconds = 60;
        assert_eq!(cfg.video_ring_byte_budget(), 240_000_000);
    }

    #[test]
    fn defaults_use_new_hotkeys() {
        let cfg = AppConfig::default();
        assert_eq!(cfg.clip_hotkey, "Alt+0");
        assert_eq!(cfg.overlay_hotkey, "Alt+9");
    }

    #[test]
    fn migrate_legacy_hotkeys_replaces_old_defaults() {
        let mut cfg = AppConfig::default();
        cfg.clip_hotkey = "Alt+C".into();
        cfg.overlay_hotkey = "Alt+Z".into();
        assert!(migrate_legacy_hotkeys(&mut cfg));
        assert_eq!(cfg.clip_hotkey, "Alt+0");
        assert_eq!(cfg.overlay_hotkey, "Alt+9");
        // Already-migrated values must not be touched.
        let mut cfg = AppConfig::default();
        assert!(!migrate_legacy_hotkeys(&mut cfg));
    }
}
