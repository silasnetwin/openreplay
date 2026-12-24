//! OpenReplay core engine.
//!
//! Pure Rust (no Tauri dependency) so it can be unit-tested and reused:
//!
//! * [`ring`] — GOP-aligned circular buffer of encoded fragments
//! * [`stream`] — thread-safe per-stream buffer (init segment + ring)
//! * [`mp4`] — fragmented MP4 demux/merge/write utilities
//! * [`ffmpeg`] — hardware encoder discovery and FFmpeg process plumbing
//! * [`capture`] — Windows Graphics Capture service
//! * [`audio`] — WASAPI loopback and microphone capture
//! * [`hotkeys`] — global hotkeys via `RegisterHotKey`
//! * [`clips`] — gallery operations (list, trim, clipboard, Explorer)
//! * [`engine`] — orchestrates capture, encoders, buffering and saving
//! * [`config`] — persisted settings

pub mod audio;
pub mod capture;
pub mod clips;
pub mod config;
pub mod engine;
pub mod ffmpeg;
pub mod hotkeys;
pub mod mp4;
pub mod ring;
pub mod stream;
pub mod winutil;
