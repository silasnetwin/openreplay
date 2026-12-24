//! The OpenReplay engine: owns the capture/encoder pipelines, the in-RAM ring
//! buffers, global hotkeys and clip saving.
//!
//! Lifecycle: [`Engine::new`] → [`Engine::set_event_handler`] →
//! [`Engine::register_hotkeys`] → [`Engine::start`]. A supervisor thread runs
//! one capture session (WGC + video encoder + WASAPI audio encoders) and all
//! state changes are pushed to the UI as [`EngineEvent`]s.

use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering};
use std::sync::{Arc, Weak};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};

use crossbeam_channel::{Receiver, RecvTimeoutError, Sender, unbounded};
use parking_lot::{Mutex, RwLock};
use serde::{Deserialize, Serialize};

use crate::audio::{self, AudioCaptureRequest};
use crate::capture::{self, CaptureOutput, CaptureRequest, RawFrame};
use crate::clips::{self, ClipMeta};
use crate::config::{self, AppConfig, EncoderPreference, Resolution};
use crate::ffmpeg::{self, EncoderInfo, FfmpegChild, audio_args, locate_ffmpeg, select_encoder, video_args};
use crate::hotkeys::{HotkeyAction, HotkeyBinding, HotkeyManager};
use crate::mp4::{self, DemuxEvent, Fmp4Demuxer, InitSegment, TRACK_MICROPHONE, TRACK_SYSTEM_AUDIO, TRACK_VIDEO};
use crate::ring::EncodedFragment;
use crate::stream::{StreamBuffer, TrackKind};

/// Extra ring capacity beyond the configured window so GOP granularity never
/// makes a saved clip come up short.
const RING_MARGIN_MS: u64 = 1_500;

/// High-level engine state.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "lowercase")]
pub enum EngineState {
    Idle,
    Starting,
    Buffering,
    Error,
    Stopping,
}

/// Live statistics about what is currently in the ring buffers.
#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct BufferStats {
    /// Buffered video duration in milliseconds.
    pub span_ms: u64,
    /// Configured replay window in milliseconds.
    pub capacity_ms: u64,
    /// Total RAM used by buffered encoded fragments.
    pub bytes: u64,
    pub video_bytes: u64,
    pub system_audio_bytes: u64,
    pub microphone_bytes: u64,
    /// Working-set memory of this process in bytes (best effort).
    pub process_memory_bytes: u64,
    /// Actual paced video frame rate.
    pub video_fps: f32,
    pub output_width: u32,
    pub output_height: u32,
    pub video_ready: bool,
    pub system_audio_ready: bool,
    pub microphone_ready: bool,
    /// Whether a system-audio track is configured and running.
    pub system_audio_track: bool,
    /// Whether a microphone track is configured and running.
    pub microphone_track: bool,
    pub saving: bool,
}

/// Full status snapshot pushed to the UI.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EngineStatus {
    pub state: EngineState,
    pub encoder: Option<EncoderInfo>,
    pub error: Option<String>,
    pub warning: Option<String>,
    pub buffer: BufferStats,
    pub hotkey_errors: Vec<String>,
}

/// Events emitted by the engine.
#[derive(Debug, Clone, Serialize)]
#[serde(tag = "type", content = "payload", rename_all = "camelCase")]
pub enum EngineEvent {
    Status(EngineStatus),
    ClipSaved(ClipMeta),
    ClipSaveFailed(String),
    OverlayToggle,
}

#[derive(Clone, Default)]
struct Streams {
    video: Option<Arc<StreamBuffer>>,
    system_audio: Option<Arc<StreamBuffer>>,
    microphone: Option<Arc<StreamBuffer>>,
}

struct SessionHandle {
    stop: Arc<AtomicBool>,
    join: Option<JoinHandle<()>>,
}

struct EncoderCache {
    key: (PathBuf, EncoderPreference, bool),
    result: Result<EncoderInfo, String>,
}

type EventHandler = Arc<dyn Fn(EngineEvent) + Send + Sync>;

struct EngineInner {
    config: RwLock<AppConfig>,
    status: RwLock<EngineStatus>,
    streams: RwLock<Streams>,
    dimensions: RwLock<(u32, u32)>,
    session: Mutex<Option<SessionHandle>>,
    hotkeys: Mutex<Option<HotkeyManager>>,
    encoder_cache: Mutex<Option<EncoderCache>>,
    handler: RwLock<Option<EventHandler>>,
    generation: AtomicU64,
    saving: AtomicU32,
    mic_gain_bits: Arc<AtomicU32>,
    sampler_stop: AtomicBool,
    sampler_join: Mutex<Option<JoinHandle<()>>>,
}

impl EngineInner {
    fn emit(&self, event: EngineEvent) {
        let handler = self.handler.read().clone();
        if let Some(handler) = handler {
            handler(event);
        }
    }

    fn build_snapshot(&self) -> EngineStatus {
        let mut snap = self.status.read().clone();
        let cfg = self.config.read().clone();
        let (out_w, out_h) = *self.dimensions.read();
        let streams = self.streams.read().clone();

        let mut buffer = BufferStats {
            capacity_ms: cfg.buffer_window_ms(),
            output_width: out_w,
            output_height: out_h,
            saving: self.saving.load(Ordering::SeqCst) > 0,
            ..BufferStats::default()
        };
        if let Some(video) = &streams.video {
            buffer.span_ms = video.span_ms();
            buffer.video_bytes = video.bytes() as u64;
            buffer.video_fps = (video.fps() * 10.0).round() / 10.0;
            buffer.video_ready = video.has_init() && video.fragment_count() > 0;
        }
        if let Some(audio) = &streams.system_audio {
            buffer.system_audio_bytes = audio.bytes() as u64;
            buffer.system_audio_ready = audio.has_init() && audio.fragment_count() > 0;
            buffer.system_audio_track = true;
        } else {
            buffer.system_audio_track = cfg.capture_system_audio && snap.state == EngineState::Buffering;
        }
        if let Some(mic) = &streams.microphone {
            buffer.microphone_bytes = mic.bytes() as u64;
            buffer.microphone_ready = mic.has_init() && mic.fragment_count() > 0;
            buffer.microphone_track = true;
        } else {
            buffer.microphone_track = cfg.capture_microphone && snap.state == EngineState::Buffering;
        }
        buffer.bytes = buffer.video_bytes + buffer.system_audio_bytes + buffer.microphone_bytes;
        buffer.process_memory_bytes = crate::winutil::process_memory_bytes();
        snap.buffer = buffer;
        snap
    }

    /// Recomputes the status snapshot and emits it when something changed.
    fn publish(&self) {
        let snap = self.build_snapshot();
        let changed = {
            let mut guard = self.status.write();
            if *guard == snap {
                false
            } else {
                *guard = snap.clone();
                true
            }
        };
        if changed {
            self.emit(EngineEvent::Status(snap));
        }
    }

    fn encoder_for(&self, ffmpeg: &Path, preference: EncoderPreference, fallback: bool) -> Result<EncoderInfo, String> {
        let key = (ffmpeg.to_path_buf(), preference, fallback);
        if let Some(cache) = self.encoder_cache.lock().as_ref() {
            if cache.key == key {
                return cache.result.clone();
            }
        }
        let result = select_encoder(ffmpeg, preference, fallback);
        *self.encoder_cache.lock() = Some(EncoderCache { key, result: result.clone() });
        result
    }

    /// Records a non-fatal warning for the current session (first one wins).
    fn warn(&self, generation: u64, message: String) {
        if self.generation.load(Ordering::SeqCst) != generation {
            return;
        }
        let mut status = self.status.write();
        if !matches!(status.state, EngineState::Starting | EngineState::Buffering) {
            return;
        }
        if status.warning.is_some() {
            return;
        }
        status.warning = Some(message);
        drop(status);
        self.publish();
    }

    fn fail(&self, generation: u64, message: String) {
        if self.generation.load(Ordering::SeqCst) != generation {
            return;
        }
        {
            let mut status = self.status.write();
            if matches!(status.state, EngineState::Idle | EngineState::Stopping) {
                return;
            }
            status.state = EngineState::Error;
            status.error = Some(message);
            status.warning = None;
        }
        *self.streams.write() = Streams::default();
        *self.dimensions.write() = (0, 0);
        self.publish();
    }

    fn save_clip(self: &Arc<Self>, duration_ms: Option<u64>) -> Result<(), String> {
        let state = self.status.read().state;
        if state != EngineState::Buffering {
            return Err(match state {
                EngineState::Starting => "Still starting up — try again in a second.".into(),
                EngineState::Stopping => "Buffering is stopping.".into(),
                EngineState::Error => "Buffering isn't running because of an error.".into(),
                _ => "Buffering is not active. Start buffering first.".into(),
            });
        }
        let cfg = self.config.read().clone();
        let target_ms = duration_ms
            .map(|d| d.clamp(1_000, 900_000))
            .unwrap_or_else(|| cfg.buffer_window_ms());
        self.saving.fetch_add(1, Ordering::SeqCst);
        self.publish();
        let inner = self.clone();
        let spawn_result = std::thread::Builder::new().name("or-save".into()).spawn(move || {
            let result = perform_save(&inner, &cfg, target_ms);
            inner.saving.fetch_sub(1, Ordering::SeqCst);
            match result {
                Ok(clip) => {
                    inner.publish();
                    inner.emit(EngineEvent::ClipSaved(clip));
                }
                Err(error) => {
                    inner.publish();
                    inner.emit(EngineEvent::ClipSaveFailed(error));
                }
            }
        });
        if let Err(e) = spawn_result {
            self.saving.fetch_sub(1, Ordering::SeqCst);
            self.publish();
            return Err(format!("Couldn't start the save worker: {e}"));
        }
        Ok(())
    }
}

/// Public engine handle. Cheap to clone? No: wrap in `Arc<Engine>` in the app.
pub struct Engine {
    inner: Arc<EngineInner>,
}

impl Engine {
    /// Creates an idle engine. Call [`Engine::start`] (or `register_hotkeys`
    /// first) to begin buffering.
    #[must_use]
    pub fn new(mut config: AppConfig) -> Self {
        config.sanitize();
        let status = EngineStatus {
            state: EngineState::Idle,
            encoder: None,
            error: None,
            warning: None,
            buffer: BufferStats {
                capacity_ms: config.buffer_window_ms(),
                ..BufferStats::default()
            },
            hotkey_errors: Vec::new(),
        };
        let mic_gain_bits = Arc::new(AtomicU32::new(config.mic_gain.to_bits()));
        let inner = Arc::new(EngineInner {
            config: RwLock::new(config),
            status: RwLock::new(status),
            streams: RwLock::new(Streams::default()),
            dimensions: RwLock::new((0, 0)),
            session: Mutex::new(None),
            hotkeys: Mutex::new(None),
            encoder_cache: Mutex::new(None),
            handler: RwLock::new(None),
            generation: AtomicU64::new(0),
            saving: AtomicU32::new(0),
            mic_gain_bits,
            sampler_stop: AtomicBool::new(false),
            sampler_join: Mutex::new(None),
        });

        // Status sampler keeps the UI's buffer meter smooth.
        let weak = Arc::downgrade(&inner);
        let sampler = std::thread::Builder::new()
            .name("or-status".into())
            .spawn(move || loop {
                let Some(inner) = weak.upgrade() else { break };
                if inner.sampler_stop.load(Ordering::Relaxed) {
                    break;
                }
                inner.publish();
                let active = matches!(
                    inner.status.read().state,
                    EngineState::Starting | EngineState::Buffering | EngineState::Stopping
                );
                drop(inner);
                let total_ms = if active { 200 } else { 800 };
                let mut slept = 0;
                while slept < total_ms {
                    std::thread::sleep(Duration::from_millis(100));
                    slept += 100;
                    if weak.upgrade().map(|i| i.sampler_stop.load(Ordering::Relaxed)).unwrap_or(true) {
                        return;
                    }
                }
            })
            .ok();
        *inner.sampler_join.lock() = sampler;

        Self { inner }
    }

    /// Installs the callback that receives status updates and clip events.
    pub fn set_event_handler<F>(&self, handler: F)
    where
        F: Fn(EngineEvent) + Send + Sync + 'static,
    {
        *self.inner.handler.write() = Some(Arc::new(handler));
    }

    #[must_use]
    pub fn config(&self) -> AppConfig {
        self.inner.config.read().clone()
    }

    #[must_use]
    pub fn status(&self) -> EngineStatus {
        self.inner.build_snapshot()
    }

    /// Starts buffering (idempotent while already starting/buffering).
    pub fn start(&self) {
        let inner = &self.inner;
        let mut session = inner.session.lock();
        if session.is_some() {
            let active = matches!(
                inner.status.read().state,
                EngineState::Starting | EngineState::Buffering | EngineState::Stopping
            );
            if active {
                return;
            }
            // Reap a finished session from a previous error before starting over.
            if let Some(mut old) = session.take() {
                old.stop.store(true, Ordering::SeqCst);
                if let Some(join) = old.join.take() {
                    let _ = join.join();
                }
            }
        }

        let generation = inner.generation.fetch_add(1, Ordering::SeqCst) + 1;
        let stop = Arc::new(AtomicBool::new(false));
        *inner.streams.write() = Streams::default();
        *inner.dimensions.write() = (0, 0);
        {
            let mut status = inner.status.write();
            status.state = EngineState::Starting;
            status.error = None;
            status.warning = None;
            status.buffer = BufferStats {
                capacity_ms: inner.config.read().buffer_window_ms(),
                ..BufferStats::default()
            };
        }
        inner.publish();

        let thread_inner = inner.clone();
        let thread_stop = stop.clone();
        let spawned = std::thread::Builder::new().name("or-session".into()).spawn(move || {
            let result = session_main(thread_inner.clone(), generation, thread_stop.clone());
            if let Err(message) = result {
                if !thread_stop.load(Ordering::SeqCst) {
                    thread_inner.fail(generation, message);
                }
            }
        });
        match spawned {
            Ok(join) => {
                *session = Some(SessionHandle { stop, join: Some(join) });
            }
            Err(e) => {
                drop(session);
                inner.fail(generation, format!("Couldn't start the engine thread: {e}"));
            }
        }
    }

    /// Stops buffering and waits for all capture/encoder threads to finish.
    pub fn stop(&self) {
        let inner = &self.inner;
        let handle = inner.session.lock().take();
        let Some(mut handle) = handle else {
            let mut status = inner.status.write();
            if matches!(status.state, EngineState::Error | EngineState::Starting | EngineState::Buffering) {
                status.state = EngineState::Idle;
                status.error = None;
                status.warning = None;
                status.buffer = BufferStats::default();
                drop(status);
                inner.publish();
            }
            return;
        };
        // Invalidate the session generation so its exit can't overwrite our state.
        inner.generation.fetch_add(1, Ordering::SeqCst);
        handle.stop.store(true, Ordering::SeqCst);
        {
            let mut status = inner.status.write();
            status.state = EngineState::Stopping;
        }
        inner.publish();
        if let Some(join) = handle.join.take() {
            let _ = join.join();
        }
        *inner.streams.write() = Streams::default();
        *inner.dimensions.write() = (0, 0);
        {
            let mut status = inner.status.write();
            status.state = EngineState::Idle;
            status.error = None;
            status.warning = None;
            status.buffer = BufferStats {
                capacity_ms: inner.config.read().buffer_window_ms(),
                ..BufferStats::default()
            };
        }
        inner.publish();
    }

    /// Stops (if running) and starts a fresh capture session.
    pub fn restart(&self) {
        self.stop();
        self.start();
    }

    /// Applies and persists new settings. Restarts the pipeline automatically
    /// when a capture/encoding setting changed, applies buffer-length and mic
    /// gain changes live, and rebinds hotkeys when they changed.
    pub fn update_config(&self, new_config: AppConfig) -> Result<AppConfig, String> {
        let mut new = new_config;
        new.sanitize();
        let old = self.inner.config.read().clone();

        let save_result = config::save_config(&new);

        self.inner.mic_gain_bits.store(new.mic_gain.to_bits(), Ordering::Relaxed);
        *self.inner.config.write() = new.clone();

        let pipeline_changed = old.preferred_encoder != new.preferred_encoder
            || old.allow_software_fallback != new.allow_software_fallback
            || old.resolution != new.resolution
            || old.fps != new.fps
            || old.bitrate_mbps != new.bitrate_mbps
            || old.capture_system_audio != new.capture_system_audio
            || old.capture_microphone != new.capture_microphone
            || old.microphone_device != new.microphone_device
            || old.audio_bitrate_kbps != new.audio_bitrate_kbps
            || old.monitor_index != new.monitor_index
            || old.capture_cursor != new.capture_cursor;
        let buffer_changed = old.buffer_seconds != new.buffer_seconds
            || old.bitrate_mbps != new.bitrate_mbps
            || old.audio_bitrate_kbps != new.audio_bitrate_kbps;
        let hotkeys_changed = old.clip_hotkey != new.clip_hotkey || old.overlay_hotkey != new.overlay_hotkey;

        if pipeline_changed {
            let state = self.inner.status.read().state;
            if matches!(state, EngineState::Starting | EngineState::Buffering | EngineState::Error) {
                self.restart();
            }
        } else if buffer_changed {
            let state = self.inner.status.read().state;
            if matches!(state, EngineState::Starting | EngineState::Buffering) {
                let capacity = ring_capacity_ms(&new);
                let streams = self.inner.streams.read().clone();
                let video_budget = new.video_ring_byte_budget();
                let audio_budget = new.audio_ring_byte_budget();
                if let Some(video) = &streams.video {
                    video.set_limits(capacity, video_budget);
                }
                if let Some(audio) = &streams.system_audio {
                    audio.set_limits(capacity, audio_budget);
                }
                if let Some(mic) = &streams.microphone {
                    mic.set_limits(capacity, audio_budget);
                }
            }
        }

        if hotkeys_changed {
            self.register_hotkeys();
        }
        self.inner.publish();

        match save_result {
            Ok(()) => Ok(new),
            Err(e) => Err(format!("Settings applied, but saving them failed: {e}")),
        }
    }

    /// Registers (or re-registers) the global hotkeys from the current config.
    /// Registration failures are non-fatal and surface via `hotkeyErrors`.
    pub fn register_hotkeys(&self) {
        let cfg = self.inner.config.read().clone();
        // Unregister previous bindings first (dropping joins the hotkey thread).
        let previous = self.inner.hotkeys.lock().take();
        drop(previous);

        let bindings = vec![
            HotkeyBinding { action: HotkeyAction::SaveClip, hotkey: cfg.clip_hotkey.clone() },
            HotkeyBinding { action: HotkeyAction::ToggleOverlay, hotkey: cfg.overlay_hotkey.clone() },
        ];
        let weak: Weak<EngineInner> = Arc::downgrade(&self.inner);
        let (manager, registration) = HotkeyManager::start_manager(bindings, move |action| {
            let Some(inner) = weak.upgrade() else { return };
            match action {
                HotkeyAction::SaveClip => {
                    // Only act while buffering; otherwise the hotkey is a no-op.
                    let state = inner.status.read().state;
                    if state != EngineState::Buffering {
                        return;
                    }
                    if let Err(error) = inner.save_clip(None) {
                        inner.emit(EngineEvent::ClipSaveFailed(error));
                    }
                }
                HotkeyAction::ToggleOverlay => inner.emit(EngineEvent::OverlayToggle),
            }
        });
        for err in &registration.errors {
            log::warn!("hotkey: {err}");
        }
        *self.inner.hotkeys.lock() = Some(manager);
        {
            let mut status = self.inner.status.write();
            status.hotkey_errors = registration.errors;
        }
        self.inner.publish();
    }

    /// Saves a clip from the current ring buffer. `duration_ms` overrides the
    /// configured buffer length for this save (e.g. HUD "Save 15 s" button).
    /// The save runs on a worker thread; completion arrives as
    /// [`EngineEvent::ClipSaved`] / [`EngineEvent::ClipSaveFailed`].
    pub fn save_clip(&self, duration_ms: Option<u64>) -> Result<(), String> {
        self.inner.save_clip(duration_ms)
    }

    /// Stops buffering, unregisters hotkeys and joins background threads.
    pub fn shutdown(&self) {
        self.stop();
        let manager = self.inner.hotkeys.lock().take();
        drop(manager);
        self.inner.sampler_stop.store(true, Ordering::Relaxed);
        if let Some(join) = self.inner.sampler_join.lock().take() {
            let _ = join.join();
        }
    }
}

impl Drop for Engine {
    fn drop(&mut self) {
        // Best effort: signal everything to stop without blocking on joins.
        self.inner.sampler_stop.store(true, Ordering::Relaxed);
        if let Some(handle) = self.inner.session.lock().as_ref() {
            handle.stop.store(true, Ordering::SeqCst);
        }
        let manager = self.inner.hotkeys.lock().take();
        drop(manager);
    }
}

fn ring_capacity_ms(cfg: &AppConfig) -> u64 {
    cfg.buffer_window_ms() + RING_MARGIN_MS
}

/// Computes the encoded output dimensions for a capture size and resolution
/// setting. Output dimensions are always even (required by yuv420p H.264).
#[must_use]
pub fn target_dimensions(cap_w: u32, cap_h: u32, resolution: Resolution) -> (u32, u32) {
    let even = |v: u32| (v / 2 * 2).max(2);
    let Some(max_h) = resolution.max_height() else {
        return (even(cap_w), even(cap_h));
    };
    if cap_h <= max_h {
        return (even(cap_w), even(cap_h));
    }
    let new_h = max_h & !1;
    let new_w = ((u64::from(cap_w) * u64::from(new_h) / u64::from(cap_h.max(1))) as u32) & !1;
    (new_w.max(2), new_h)
}

struct AudioTrack {
    stop: Arc<AtomicBool>,
    worker: JoinHandle<()>,
}

/// Runs one capture session until `stop` is set or a fatal error occurs.
fn session_main(inner: Arc<EngineInner>, generation: u64, stop: Arc<AtomicBool>) -> Result<(), String> {
    let cfg = inner.config.read().clone();
    let ffmpeg = locate_ffmpeg()?;
    let encoder = inner.encoder_for(&ffmpeg, cfg.preferred_encoder, cfg.allow_software_fallback)?;
    if inner.generation.load(Ordering::SeqCst) != generation {
        return Ok(());
    }
    inner.status.write().encoder = Some(encoder.clone());
    inner.publish();

    // ---------- screen capture (WGC) ----------
    let capture_fatal: Arc<Mutex<Option<String>>> = Arc::new(Mutex::new(None));
    let (ready_tx, ready_rx) = std::sync::mpsc::sync_channel::<Result<CaptureOutput, String>>(1);
    let capture_handle = capture::spawn_capture_service(CaptureRequest {
        monitor_index: cfg.monitor_index,
        cursor: cfg.capture_cursor,
        fps: cfg.fps,
        stop: stop.clone(),
        ready_tx,
        fatal: capture_fatal.clone(),
    });
    let capture_output = match ready_rx.recv_timeout(Duration::from_secs(10)) {
        Ok(Ok(output)) => output,
        Ok(Err(e)) => {
            stop.store(true, Ordering::SeqCst);
            let _ = capture_handle.join();
            return Err(e);
        }
        Err(_) => {
            stop.store(true, Ordering::SeqCst);
            let _ = capture_handle.join();
            return Err("Screen capture did not start in time.".into());
        }
    };
    let CaptureOutput { frames_rx, free_tx, width: cap_w, height: cap_h } = capture_output;
    let (out_w, out_h) = target_dimensions(cap_w, cap_h, cfg.resolution);

    // ---------- ring buffers ----------
    let capacity = ring_capacity_ms(&cfg);
    let video = Arc::new(StreamBuffer::new(TrackKind::Video, capacity, cfg.video_ring_byte_budget(), true));
    let system_audio = cfg
        .capture_system_audio
        .then(|| Arc::new(StreamBuffer::new(TrackKind::SystemAudio, capacity, cfg.audio_ring_byte_budget(), false)));
    let microphone = cfg
        .capture_microphone
        .then(|| Arc::new(StreamBuffer::new(TrackKind::Microphone, capacity, cfg.audio_ring_byte_budget(), false)));
    {
        *inner.streams.write() = Streams {
            video: Some(video.clone()),
            system_audio: system_audio.clone(),
            microphone: microphone.clone(),
        };
        *inner.dimensions.write() = (out_w, out_h);
    }

    // Helper: stop everything that has been started so far when a setup step fails.
    let abort = |stop: &Arc<AtomicBool>, capture_handle: JoinHandle<()>| {
        stop.store(true, Ordering::SeqCst);
        let _ = capture_handle.join();
    };

    // ---------- video encoder ----------
    let vargs = video_args(&encoder.name, cap_w, cap_h, out_w, out_h, cfg.fps, cfg.bitrate_mbps);
    let mut vproc = match FfmpegChild::spawn(&ffmpeg, &vargs) {
        Ok(p) => p,
        Err(e) => {
            abort(&stop, capture_handle);
            return Err(e);
        }
    };
    let (Some(vstdin), Some(vstdout)) = (vproc.stdin.take(), vproc.stdout.take()) else {
        abort(&stop, capture_handle);
        return Err("Video encoder did not expose stdio pipes.".into());
    };

    let demux_stream = video.clone();
    let vdemux = match std::thread::Builder::new().name("or-vdemux".into()).spawn(move || {
        demux_stdout(vstdout, TRACK_VIDEO, demux_stream, "video");
    }) {
        Ok(h) => h,
        Err(e) => {
            drop(vproc);
            abort(&stop, capture_handle);
            return Err(format!("Couldn't start the video demux thread: {e}"));
        }
    };

    let (first_frame_tx, first_frame_rx) = crossbeam_channel::bounded::<()>(1);
    let worker_stream = video.clone();
    let worker_stop = stop.clone();
    let vworker = match std::thread::Builder::new().name("or-video".into()).spawn(move || {
        video_input_loop(vstdin, &mut vproc, frames_rx, free_tx, cap_w, cap_h, cfg.fps, &worker_stop, &worker_stream, first_frame_tx)
    }) {
        Ok(h) => h,
        Err(e) => {
            let _ = vdemux.join();
            abort(&stop, capture_handle);
            return Err(format!("Couldn't start the video worker thread: {e}"));
        }
    };

    // Wait for the first paced frame so audio starts on the same timeline.
    let first_frame_deadline = Instant::now() + Duration::from_secs(5);
    let mut first_frame_seen = false;
    while Instant::now() < first_frame_deadline {
        if first_frame_rx.try_recv().is_ok() {
            first_frame_seen = true;
            break;
        }
        if vworker.is_finished() {
            break;
        }
        std::thread::sleep(Duration::from_millis(10));
    }

    // ---------- audio encoders (non-fatal per track) ----------
    let mut audio_tracks: Vec<AudioTrack> = Vec::new();
    if first_frame_seen && !stop.load(Ordering::SeqCst) {
        if let Some(stream) = system_audio.clone() {
            match start_audio_track(
                &ffmpeg,
                &stream,
                TRACK_SYSTEM_AUDIO,
                true,
                None,
                Arc::new(AtomicU32::new(1.0f32.to_bits())),
                cfg.audio_bitrate_kbps,
                stop.clone(),
                inner.clone(),
                generation,
            ) {
                Ok(track) => audio_tracks.push(track),
                Err(e) => {
                    inner.warn(generation, format!("System audio unavailable: {e}"));
                    if let Some(s) = inner.streams.write().system_audio.take() {
                        drop(s);
                    }
                }
            }
        }
        if let Some(stream) = microphone.clone() {
            let device = cfg.microphone_device.clone().filter(|s| !s.is_empty());
            match start_audio_track(
                &ffmpeg,
                &stream,
                TRACK_MICROPHONE,
                false,
                device,
                inner.mic_gain_bits.clone(),
                cfg.audio_bitrate_kbps,
                stop.clone(),
                inner.clone(),
                generation,
            ) {
                Ok(track) => audio_tracks.push(track),
                Err(e) => {
                    inner.warn(generation, format!("Microphone unavailable: {e}"));
                    if let Some(s) = inner.streams.write().microphone.take() {
                        drop(s);
                    }
                }
            }
        }
    }

    // ---------- buffering ----------
    let mut fatal: Option<String> = None;
    if first_frame_seen && !stop.load(Ordering::SeqCst) {
        {
            let mut status = inner.status.write();
            if status.state == EngineState::Starting {
                status.state = EngineState::Buffering;
            }
        }
        inner.publish();

        // Supervise capture and the video worker until stop or failure.
        loop {
            if stop.load(Ordering::SeqCst) {
                break;
            }
            if let Some(msg) = capture_fatal.lock().clone() {
                fatal = Some(msg);
                break;
            }
            if vworker.is_finished() {
                break;
            }
            if capture_handle.is_finished() && capture_fatal.lock().is_none() {
                std::thread::sleep(Duration::from_millis(15));
                if stop.load(Ordering::SeqCst) {
                    break;
                }
                fatal = Some(capture_fatal.lock().clone().unwrap_or_else(|| "Screen capture stopped unexpectedly.".into()));
                break;
            }
            std::thread::sleep(Duration::from_millis(50));
        }
    } else if !stop.load(Ordering::SeqCst) {
        fatal = Some(capture_fatal.lock().clone().unwrap_or_else(|| {
            "Screen capture is not delivering frames. Is the selected monitor turned off or disconnected?".into()
        }));
    }

    // ---------- shutdown ----------
    let requested_stop = stop.load(Ordering::SeqCst);
    stop.store(true, Ordering::SeqCst);
    for track in &audio_tracks {
        track.stop.store(true, Ordering::SeqCst);
    }
    let video_result = match vworker.join() {
        Ok(res) => res,
        Err(_) => Err("Video pipeline thread panicked.".into()),
    };
    let _ = capture_handle.join();
    let _ = vdemux.join();
    for track in audio_tracks {
        let _ = track.worker.join();
    }

    if requested_stop {
        return Ok(());
    }
    let message = fatal
        .or_else(|| video_result.err())
        .unwrap_or_else(|| "The capture session ended unexpectedly.".into());
    Err(message)
}

/// Reads an encoder's fMP4 stdout and pushes fragments into a stream buffer.
fn demux_stdout(mut stdout: impl std::io::Read, track_id: u32, stream: Arc<StreamBuffer>, label: &'static str) {
    let mut demuxer = Fmp4Demuxer::new(track_id);
    let mut parse_error: Option<String> = None;
    let io_result = ffmpeg::pump_stdout(&mut stdout, |chunk| match demuxer.push(chunk) {
        Ok(events) => {
            for event in events {
                match event {
                    DemuxEvent::Init(init) => stream.set_init(init),
                    DemuxEvent::Fragment(fragment) => stream.push(fragment),
                }
            }
            true
        }
        Err(e) => {
            parse_error = Some(e.to_string());
            false
        }
    });
    if let Err(e) = io_result {
        log::warn!("{label} demux read error: {e}");
    }
    if let Some(e) = parse_error {
        log::error!("{label} demux parse error: {e}");
    }
}

fn stderr_suffix(proc: &FfmpegChild) -> String {
    let tail = proc.stderr_tail();
    if tail.is_empty() {
        String::new()
    } else {
        let parts: Vec<&str> = tail.split(" | ").collect();
        let start = parts.len().saturating_sub(3);
        format!(" ({})", parts[start..].join(" | "))
    }
}

/// Wall-clock paced raw frame writer. Frames arrive at the monitor's refresh
/// rate; on every 1/fps tick the newest frame (or the previous one, duplicated)
/// is written to FFmpeg so the video timeline stays constant-rate and aligned
/// with real time and the audio tracks.
#[allow(clippy::too_many_arguments)]
fn video_input_loop(
    mut stdin: std::process::ChildStdin,
    proc: &mut FfmpegChild,
    frames_rx: Receiver<RawFrame>,
    free_tx: Sender<Vec<u8>>,
    cap_w: u32,
    cap_h: u32,
    fps: u32,
    stop: &AtomicBool,
    stream: &StreamBuffer,
    first_frame_tx: Sender<()>,
) -> Result<(), String> {
    use std::io::Write;

    let fps = fps.max(1);
    let frame_ns = 1_000_000_000u64 / u64::from(fps);
    let start = Instant::now();
    let mut tick: u64 = 0;
    let mut current: Option<Vec<u8>> = None;
    let expected = (cap_w as usize) * (cap_h as usize) * 4;
    let mut capture_alive = true;
    let mut result: Result<(), String> = Ok(());
    let mut frames_written: u64 = 0;
    let mut first_frame_sent = false;
    let mut last_stat = Instant::now();

    'outer: loop {
        if stop.load(Ordering::SeqCst) {
            break;
        }
        let deadline = start + Duration::from_nanos(frame_ns.saturating_mul(tick));

        // Collect the newest frame until this tick's deadline.
        while Instant::now() < deadline {
            match frames_rx.recv_deadline(deadline) {
                Ok(frame) => {
                    if frame.width == cap_w && frame.height == cap_h && frame.data.len() == expected {
                        if let Some(prev) = current.replace(frame.data) {
                            let _ = free_tx.try_send(prev);
                        }
                    } else {
                        let _ = free_tx.try_send(frame.data);
                    }
                }
                Err(RecvTimeoutError::Timeout) => break,
                Err(RecvTimeoutError::Disconnected) => {
                    capture_alive = false;
                    break;
                }
            }
        }
        // Drain any extra frames that arrived right at the deadline.
        while let Ok(frame) = frames_rx.try_recv() {
            if frame.width == cap_w && frame.height == cap_h && frame.data.len() == expected {
                if let Some(prev) = current.replace(frame.data) {
                    let _ = free_tx.try_send(prev);
                }
            } else {
                let _ = free_tx.try_send(frame.data);
            }
        }

        if let Some(frame) = &current {
            if let Err(e) = stdin.write_all(frame) {
                if !stop.load(Ordering::SeqCst) {
                    result = Err(format!("Video encoder stopped accepting frames: {e}{}", stderr_suffix(proc)));
                }
                break 'outer;
            }
            frames_written += 1;
            if !first_frame_sent {
                first_frame_sent = true;
                let _ = first_frame_tx.try_send(());
            }
        } else if !capture_alive && !stop.load(Ordering::SeqCst) {
            result = Err("Screen capture ended before delivering a frame.".into());
            break;
        }

        tick += 1;

        if !capture_alive && !stop.load(Ordering::SeqCst) {
            result = Err("Screen capture ended unexpectedly.".into());
            break;
        }

        if tick % u64::from(fps) == 0 {
            if last_stat.elapsed() >= Duration::from_secs(1) {
                let elapsed = start.elapsed().as_secs_f64();
                if elapsed > 0.3 {
                    stream.set_fps_milli(((frames_written as f64 / elapsed) * 1000.0) as u64);
                }
                last_stat = Instant::now();
            }
            if let Some(status) = proc.try_exit() {
                if !stop.load(Ordering::SeqCst) {
                    result = Err(format!("Video encoder exited unexpectedly ({status}).{}", stderr_suffix(proc)));
                }
                break;
            }
        }
    }

    // Close stdin so FFmpeg flushes its last fragment and exits cleanly.
    drop(stdin);
    let wait_until = Instant::now() + Duration::from_secs(3);
    loop {
        match proc.try_exit() {
            Some(_) => break,
            None => {
                if Instant::now() >= wait_until {
                    proc.kill();
                    break;
                }
                std::thread::sleep(Duration::from_millis(10));
            }
        }
    }
    result
}

/// Starts a WASAPI capture + AAC encoder pipeline for one audio track.
#[allow(clippy::too_many_arguments)]
fn start_audio_track(
    ffmpeg: &Path,
    stream: &Arc<StreamBuffer>,
    track_id: u32,
    loopback: bool,
    device_id: Option<String>,
    gain_bits: Arc<AtomicU32>,
    bitrate_kbps: u32,
    session_stop: Arc<AtomicBool>,
    inner: Arc<EngineInner>,
    generation: u64,
) -> Result<AudioTrack, String> {
    let label: &'static str = if loopback { "System audio" } else { "Microphone" };
    let (chunks_tx, chunks_rx) = unbounded::<Vec<f32>>();
    let track_stop = Arc::new(AtomicBool::new(false));
    let (ready_tx, ready_rx) = std::sync::mpsc::sync_channel(1);
    let capture = audio::spawn_audio_capture(AudioCaptureRequest {
        loopback,
        device_id,
        gain_bits,
        stop: track_stop.clone(),
        chunks_tx,
        ready_tx,
    });
    let ready = match ready_rx.recv_timeout(Duration::from_secs(3)) {
        Ok(r) => r,
        Err(_) => Err(format!("{label} capture did not start in time.")),
    };
    let info = match ready {
        Ok(info) => info,
        Err(e) => {
            track_stop.store(true, Ordering::SeqCst);
            let _ = capture.join();
            return Err(e);
        }
    };
    let aargs = audio_args(info.sample_rate, bitrate_kbps);
    let mut proc = match FfmpegChild::spawn(ffmpeg, &aargs) {
        Ok(p) => p,
        Err(e) => {
            track_stop.store(true, Ordering::SeqCst);
            let _ = capture.join();
            return Err(e);
        }
    };
    let (Some(mut stdin), Some(stdout)) = (proc.stdin.take(), proc.stdout.take()) else {
        drop(proc);
        track_stop.store(true, Ordering::SeqCst);
        let _ = capture.join();
        return Err("Audio encoder did not expose stdio pipes.".into());
    };

    let demux_stream = stream.clone();
    let demux = match std::thread::Builder::new().name("or-ademux".into()).spawn(move || {
        demux_stdout(stdout, track_id, demux_stream, if loopback { "system audio" } else { "microphone" });
    }) {
        Ok(h) => h,
        Err(e) => {
            drop(proc);
            track_stop.store(true, Ordering::SeqCst);
            let _ = capture.join();
            return Err(format!("Couldn't start the audio demux thread: {e}"));
        }
    };

    let worker_track_stop = track_stop.clone();
    let demux_slot = Arc::new(Mutex::new(Some(demux)));
    let worker_demux = demux_slot.clone();
    let worker = match std::thread::Builder::new().name("or-audio".into()).spawn(move || {
        use std::io::Write;

        let mut error: Option<String> = None;
        loop {
            if session_stop.load(Ordering::SeqCst) || worker_track_stop.load(Ordering::SeqCst) {
                break;
            }
            match chunks_rx.recv_timeout(Duration::from_millis(25)) {
                Ok(chunk) => {
                    // SAFETY: f32 has no padding/invalid bit patterns; native endianness
                    // matches the "f32le" FFmpeg input on little-endian Windows.
                    let bytes = unsafe { std::slice::from_raw_parts(chunk.as_ptr().cast::<u8>(), chunk.len() * 4) };
                    if let Err(e) = stdin.write_all(bytes) {
                        if !session_stop.load(Ordering::SeqCst) && !worker_track_stop.load(Ordering::SeqCst) {
                            error = Some(format!("{label} encoder stopped accepting audio: {e}"));
                        }
                        break;
                    }
                }
                Err(RecvTimeoutError::Timeout) => {}
                Err(RecvTimeoutError::Disconnected) => {
                    if !session_stop.load(Ordering::SeqCst) && !worker_track_stop.load(Ordering::SeqCst) {
                        error = Some(format!("{label} capture stopped unexpectedly."));
                    }
                    break;
                }
            }
        }
        worker_track_stop.store(true, Ordering::SeqCst);
        drop(stdin);
        let wait_until = Instant::now() + Duration::from_secs(2);
        loop {
            match proc.try_exit() {
                Some(_) => break,
                None => {
                    if Instant::now() >= wait_until {
                        proc.kill();
                        break;
                    }
                    std::thread::sleep(Duration::from_millis(10));
                }
            }
        }
        drop(proc);
        if let Some(handle) = worker_demux.lock().take() {
            let _ = handle.join();
        }
        let _ = capture.join();
        if let Some(e) = error {
            log::warn!("{e}");
            inner.warn(generation, e);
        }
    }) {
        Ok(h) => h,
        Err(e) => {
            track_stop.store(true, Ordering::SeqCst);
            if let Some(handle) = demux_slot.lock().take() {
                let _ = handle.join();
            }
            return Err(format!("Couldn't start the audio worker thread: {e}"));
        }
    };

    Ok(AudioTrack { stop: track_stop, worker })
}

/// Builds a unique clip file path in `dir` (timestamped, local time).
fn unique_clip_path(dir: &Path) -> PathBuf {
    let now = chrono::Local::now();
    let base = format!("OpenReplay_{}", now.format("%Y-%m-%d_%H-%M-%S"));
    let mut candidate = dir.join(format!("{base}.mp4"));
    let mut n = 2;
    while candidate.exists() {
        candidate = dir.join(format!("{base}_{n}.mp4"));
        n += 1;
    }
    candidate
}

/// Snapshots the ring buffers, selects fragments for the requested window and
/// writes the clip on disk. Runs on the save worker thread.
fn perform_save(inner: &Arc<EngineInner>, cfg: &AppConfig, target_ms: u64) -> Result<ClipMeta, String> {
    let streams = inner.streams.read().clone();
    let video = streams.video.clone().ok_or_else(|| "No video stream is buffering yet.".to_string())?;

    let (vinit, all_video) = video.snapshot();
    let vinit = vinit.ok_or_else(|| "Nothing buffered yet — the encoder is still warming up.".to_string())?;
    if all_video.is_empty() {
        return Err("Nothing buffered yet — try again in a moment.".into());
    }
    let latest_end = all_video.iter().map(|f| f.end_ms).max().unwrap_or(0);
    let want_start = latest_end.saturating_sub(target_ms);
    // Keep the tail of the buffer, then drop leading fragments until a keyframe
    // so the clip is decodable from its very first frame.
    let video_fragments: Vec<EncodedFragment> = all_video
        .into_iter()
        .filter(|f| f.end_ms > want_start)
        .skip_while(|f| !f.keyframe)
        .collect();
    if video_fragments.is_empty() {
        return Err("No complete GOP is buffered yet — wait a second and try again.".into());
    }
    let vstart = video_fragments.first().map(|f| f.start_ms).unwrap_or(0);
    let vend = video_fragments.iter().map(|f| f.end_ms).max().unwrap_or(latest_end);

    // Per-track selection: (init, global track id, fragments).
    let mut tracks: Vec<(InitSegment, u32, Vec<EncodedFragment>)> = vec![(vinit, TRACK_VIDEO, video_fragments)];

    for (maybe_stream, track_id) in [
        (&streams.system_audio, TRACK_SYSTEM_AUDIO),
        (&streams.microphone, TRACK_MICROPHONE),
    ] {
        let Some(stream) = maybe_stream else { continue };
        let (init, audio_fragments) = stream.snapshot();
        let Some(init) = init else { continue };
        let selected: Vec<EncodedFragment> = audio_fragments
            .into_iter()
            .filter(|f| f.end_ms > vstart && f.start_ms < vend)
            .collect();
        if selected.is_empty() {
            continue;
        }
        tracks.push((init, track_id, selected));
    }

    // Rebase every track so its first kept fragment starts at decode time 0.
    // Players then show the exact clip length and start playing immediately.
    let mut fragments: Vec<EncodedFragment> = Vec::new();
    let mut inits: Vec<InitSegment> = Vec::with_capacity(tracks.len());
    let mut track_ids: Vec<u32> = Vec::with_capacity(tracks.len());
    for (init, track_id, track_fragments) in tracks {
        let timescale = init.timescale().unwrap_or(90_000).max(1);
        let base_ticks = track_fragments
            .first()
            .and_then(|f| mp4::fragment_base_decode_time(&f.data))
            .unwrap_or(0);
        let base_ms = mp4::ticks_to_ms(base_ticks, timescale);
        for fragment in &track_fragments {
            match mp4::rebase_fragment(fragment, base_ticks, base_ms) {
                Ok(rebased) => fragments.push(rebased),
                Err(e) => return Err(format!("Couldn't prepare clip timestamps: {e}")),
            }
        }
        inits.push(init);
        track_ids.push(track_id);
    }

    let output_dir = PathBuf::from(&cfg.output_dir);
    fs::create_dir_all(&output_dir).map_err(|e| format!("Couldn't create output folder {}: {e}", output_dir.display()))?;
    let path = unique_clip_path(&output_dir);
    let stream_refs: Vec<(&InitSegment, u32)> = inits.iter().zip(track_ids.iter().copied()).collect();
    if let Err(e) = mp4::write_clip(&path, &stream_refs, &fragments) {
        let _ = fs::remove_file(path.with_extension("mp4.part"));
        return Err(format!("Couldn't write clip: {e}"));
    }
    clips::clip_meta(&path, true).ok_or_else(|| "Clip was saved but couldn't be read back.".to_string())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn target_dimensions_scales_evenly() {
        assert_eq!(target_dimensions(1920, 1080, Resolution::Native), (1920, 1080));
        assert_eq!(target_dimensions(2560, 1440, Resolution::P1080), (1920, 1080));
        assert_eq!(target_dimensions(1280, 1024, Resolution::P1080), (1280, 1024));
        assert_eq!(target_dimensions(1280, 1024, Resolution::P720), (900, 720));
        assert_eq!(target_dimensions(3440, 1440, Resolution::P1080), (2580, 1080));
        assert_eq!(target_dimensions(1366, 768, Resolution::Native), (1366, 768));
        assert_eq!(target_dimensions(1919, 1079, Resolution::Native), (1918, 1078));
        assert_eq!(target_dimensions(3840, 2160, Resolution::P720), (1280, 720));
    }

    #[test]
    fn unique_clip_path_avoids_collisions() {
        let dir = tempfile::tempdir().unwrap();
        let a = unique_clip_path(dir.path());
        assert!(a.file_name().unwrap().to_string_lossy().starts_with("OpenReplay_"));
        fs::write(&a, b"x").unwrap();
        let b = unique_clip_path(dir.path());
        assert_ne!(a, b);
        assert!(b.file_name().unwrap().to_string_lossy().contains("_2.mp4"));
    }

    #[test]
    fn engine_starts_idle_and_replies_to_status() {
        let cfg = AppConfig { buffer_seconds: 20, ..AppConfig::default() };
        let engine = Engine::new(cfg);
        let status = engine.status();
        assert_eq!(status.state, EngineState::Idle);
        assert_eq!(status.buffer.capacity_ms, 20_000);
        assert!(status.encoder.is_none());
        engine.shutdown();
    }

    #[test]
    fn save_clip_reports_not_buffering_when_idle() {
        let engine = Engine::new(AppConfig::default());
        let err = engine.save_clip(None).unwrap_err();
        assert!(err.contains("not active"), "unexpected error: {err}");
        engine.shutdown();
    }

    #[test]
    fn engine_events_serialize_with_type_tag() {
        let engine = Engine::new(AppConfig::default());
        let json = serde_json::to_string(&EngineEvent::Status(engine.status())).unwrap();
        assert!(json.contains("\"type\":\"status\""));
        assert!(json.contains("\"state\":\"idle\""));
        let overlay = serde_json::to_string(&EngineEvent::OverlayToggle).unwrap();
        assert_eq!(overlay, "{\"type\":\"overlayToggle\"}");
        engine.shutdown();
    }
}
