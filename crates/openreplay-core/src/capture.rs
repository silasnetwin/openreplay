//! Windows Graphics Capture (Direct3D 11) screen capture service.
//!
//! A capture service thread owns one WGC session on the selected monitor and
//! forwards raw BGRA frames to the video pipeline through a tiny bounded
//! channel (capacity 2), recycling frame buffers to avoid per-frame
//! allocations. Frame throttling happens before the GPU→CPU copy so high
//! refresh-rate monitors (120/144 Hz) do not waste bandwidth when capturing at
//! 30/60 fps. If the session ends unexpectedly (e.g. display mode change, UAC
//! secure desktop) it is restarted automatically with a short backoff.

use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::time::{Duration, Instant};

use crossbeam_channel::{Receiver, Sender, TrySendError, bounded, unbounded};
use parking_lot::Mutex;
use serde::Serialize;
use windows_capture::capture::{CaptureControl, Context, GraphicsCaptureApiHandler, GraphicsCaptureApiError};
use windows_capture::frame::Frame;
use windows_capture::graphics_capture_api::InternalCaptureControl;
use windows_capture::monitor::Monitor;
use windows_capture::settings::{
    ColorFormat, CursorCaptureSettings, DirtyRegionSettings, DrawBorderSettings, MinimumUpdateIntervalSettings,
    SecondaryWindowSettings, Settings,
};

type HandlerError = Box<dyn std::error::Error + Send + Sync>;
type ReplayControl = CaptureControl<ReplayCapture, HandlerError>;

/// A raw BGRA frame copied from the GPU staging texture.
#[derive(Debug)]
pub struct RawFrame {
    /// Tightly packed BGRA8 pixels, `width * height * 4` bytes.
    pub data: Vec<u8>,
    pub width: u32,
    pub height: u32,
}

/// Monitor descriptor for the UI.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct MonitorInfo {
    /// 1-based Windows Graphics Capture monitor index.
    pub index: usize,
    pub name: String,
    pub device_name: String,
    pub width: u32,
    pub height: u32,
    pub refresh_rate: u32,
    pub is_primary: bool,
}

/// Enumerates all monitors. Returns an empty list if enumeration fails.
#[must_use]
pub fn list_monitors() -> Vec<MonitorInfo> {
    let primary_device = Monitor::primary().ok().and_then(|m| m.device_name().ok());
    let Ok(monitors) = Monitor::enumerate() else {
        return Vec::new();
    };
    monitors
        .into_iter()
        .filter_map(|m| {
            let device_name = m.device_name().ok()?;
            let is_primary = primary_device.as_deref() == Some(device_name.as_str());
            Some(MonitorInfo {
                index: m.index().ok()?,
                name: m.name().unwrap_or_else(|_| device_name.clone()),
                width: m.width().unwrap_or(0),
                height: m.height().unwrap_or(0),
                refresh_rate: m.refresh_rate().unwrap_or(0),
                is_primary,
                device_name,
            })
        })
        .collect()
}

/// Resolves the configured monitor: `0` means the primary monitor, any other
/// value is a 1-based display index as returned by [`list_monitors`].
pub fn select_monitor(index: usize) -> Result<Monitor, String> {
    if index == 0 {
        Monitor::primary().map_err(|e| format!("No primary monitor available: {e}"))
    } else {
        Monitor::from_index(index).map_err(|e| format!("Monitor {index} is not available: {e}"))
    }
}

struct CaptureFlags {
    frames_tx: Sender<RawFrame>,
    frames_rx: Receiver<RawFrame>,
    free_tx: Sender<Vec<u8>>,
    free_rx: Receiver<Vec<u8>>,
    stop: Arc<AtomicBool>,
    /// Minimum time between accepted frames (tuned below the target interval
    /// so display-refresh jitter does not drop every second frame).
    min_interval: Duration,
}

struct ReplayCapture {
    flags: CaptureFlags,
    next_accept: Instant,
}

impl GraphicsCaptureApiHandler for ReplayCapture {
    type Flags = CaptureFlags;
    type Error = HandlerError;

    fn new(ctx: Context<Self::Flags>) -> Result<Self, Self::Error> {
        Ok(Self { flags: ctx.flags, next_accept: Instant::now() })
    }

    fn on_frame_arrived(&mut self, frame: &mut Frame, _capture_control: InternalCaptureControl) -> Result<(), Self::Error> {
        if self.flags.stop.load(Ordering::Relaxed) {
            return Ok(());
        }
        let now = Instant::now();
        if now < self.next_accept {
            return Ok(());
        }
        self.next_accept = now + self.flags.min_interval;

        let width = frame.width();
        let height = frame.height();
        let expected = (width as usize) * (height as usize) * 4;
        if expected == 0 {
            return Ok(());
        }

        // Take a recycled buffer, or allocate one.
        let mut data = self.flags.free_rx.try_recv().unwrap_or_default();
        data.resize(expected, 0);

        {
            let mut buffer = frame.buffer()?;
            let row_pitch = buffer.row_pitch() as usize;
            let src = buffer.as_raw_buffer();
            let row_bytes = (width as usize) * 4;
            if row_pitch == row_bytes {
                let n = row_bytes * height as usize;
                if src.len() >= n {
                    data[..n].copy_from_slice(&src[..n]);
                }
            } else {
                // Staging textures are usually tightly packed, but strip row
                // padding defensively if the driver adds any.
                for y in 0..height as usize {
                    let s = y * row_pitch;
                    let d = y * row_bytes;
                    if s + row_bytes <= src.len() {
                        data[d..d + row_bytes].copy_from_slice(&src[s..s + row_bytes]);
                    }
                }
            }
        }

        let raw = RawFrame { data, width, height };
        match self.flags.frames_tx.try_send(raw) {
            Ok(()) => {}
            Err(TrySendError::Full(raw)) => {
                // Keep the pipeline non-blocking: drop the oldest queued frame
                // (returning its buffer to the pool) and queue the fresh one.
                if let Ok(old) = self.flags.frames_rx.try_recv() {
                    let _ = self.flags.free_tx.try_send(old.data);
                }
                if let Err(TrySendError::Full(raw)) = self.flags.frames_tx.try_send(raw) {
                    let _ = self.flags.free_tx.try_send(raw.data);
                }
            }
            Err(TrySendError::Disconnected(raw)) => {
                let _ = self.flags.free_tx.try_send(raw.data);
            }
        }
        Ok(())
    }

    fn on_closed(&mut self) -> Result<(), Self::Error> {
        Ok(())
    }
}

/// Receiving end of the capture pipeline, handed to the video worker once the
/// first WGC session is healthy.
pub struct CaptureOutput {
    pub frames_rx: Receiver<RawFrame>,
    pub free_tx: Sender<Vec<u8>>,
    pub width: u32,
    pub height: u32,
}

/// Everything the capture service thread needs.
pub struct CaptureRequest {
    pub monitor_index: usize,
    pub cursor: bool,
    pub fps: u32,
    pub stop: Arc<AtomicBool>,
    /// Signals the initial start result (channels + dimensions or a user-facing error).
    pub ready_tx: std::sync::mpsc::SyncSender<Result<CaptureOutput, String>>,
    /// Set when capture has permanently failed while running.
    pub fatal: Arc<Mutex<Option<String>>>,
}

fn format_capture_error(err: GraphicsCaptureApiError<HandlerError>) -> String {
    let detail = err.to_string();
    if detail.to_ascii_lowercase().contains("unsupported") {
        format!("Windows Graphics Capture is not supported on this system ({detail}). Windows 10 1903 or newer is required.")
    } else {
        format!("Screen capture failed: {detail}")
    }
}

fn join_control_error(control: ReplayControl) -> String {
    match control.into_thread_handle().join() {
        Ok(Ok(())) => "Capture session ended unexpectedly.".to_string(),
        Ok(Err(e)) => format_capture_error(e),
        Err(_) => "Screen capture thread panicked.".to_string(),
    }
}

fn capture_service_main(req: CaptureRequest) {
    let CaptureRequest { monitor_index, cursor, fps, stop, ready_tx, fatal } = req;
    let mut ready_sent = false;
    let mut consecutive_failures = 0u32;

    // Created once and reused across automatic capture restarts.
    let (frames_tx, frames_rx) = bounded::<RawFrame>(2);
    let (free_tx, free_rx) = unbounded::<Vec<u8>>();

    let signal_fatal = |msg: String| {
        let mut guard = fatal.lock();
        if guard.is_none() {
            *guard = Some(msg);
        }
    };

    while !stop.load(Ordering::Relaxed) {
        let monitor = match select_monitor(monitor_index) {
            Ok(m) => m,
            Err(e) => {
                if !ready_sent {
                    let _ = ready_tx.try_send(Err(e));
                } else {
                    signal_fatal(e);
                }
                return;
            }
        };
        let width = monitor.width().unwrap_or(0);
        let height = monitor.height().unwrap_or(0);
        let cursor_settings = if cursor { CursorCaptureSettings::WithCursor } else { CursorCaptureSettings::WithoutCursor };
        let flags = CaptureFlags {
            frames_tx: frames_tx.clone(),
            frames_rx: frames_rx.clone(),
            free_tx: free_tx.clone(),
            free_rx: free_rx.clone(),
            stop: stop.clone(),
            min_interval: Duration::from_secs_f64(0.85 / f64::from(fps.max(1))),
        };
        let settings = Settings::<CaptureFlags, Monitor>::new(
            monitor,
            cursor_settings,
            DrawBorderSettings::WithoutBorder,
            SecondaryWindowSettings::Default,
            MinimumUpdateIntervalSettings::Default,
            DirtyRegionSettings::Default,
            ColorFormat::Bgra8,
            flags,
        );

        let started = Instant::now();
        let control = match ReplayCapture::start_free_threaded(settings) {
            Ok(c) => c,
            Err(e) => {
                let msg = format_capture_error(e);
                if !ready_sent {
                    let _ = ready_tx.try_send(Err(msg));
                } else {
                    signal_fatal(msg);
                }
                return;
            }
        };

        // Brief health check: immediate failures (unsupported OS, access
        // denied) surface here and are reported synchronously.
        std::thread::sleep(Duration::from_millis(220));
        if control.is_finished() && !stop.load(Ordering::Relaxed) {
            let msg = join_control_error(control);
            if !ready_sent {
                let _ = ready_tx.try_send(Err(msg));
                return;
            }
            consecutive_failures += 1;
            log::warn!("capture session ended ({msg}); restarting ({consecutive_failures})");
            if consecutive_failures > 8 {
                signal_fatal(msg);
                return;
            }
        } else {
            if !ready_sent {
                ready_sent = true;
                let _ = ready_tx.try_send(Ok(CaptureOutput {
                    frames_rx: frames_rx.clone(),
                    free_tx: free_tx.clone(),
                    width,
                    height,
                }));
            }
            loop {
                if stop.load(Ordering::Relaxed) {
                    let _ = control.stop();
                    return;
                }
                if control.is_finished() {
                    break;
                }
                std::thread::sleep(Duration::from_millis(25));
            }
            if stop.load(Ordering::Relaxed) {
                return;
            }
            if started.elapsed() > Duration::from_secs(8) {
                consecutive_failures = 0;
            }
            consecutive_failures += 1;
            let msg = join_control_error(control);
            log::warn!("capture session ended ({msg}); restarting ({consecutive_failures})");
            if consecutive_failures > 8 {
                signal_fatal(msg);
                return;
            }
        }

        // Backoff before restarting.
        for _ in 0..10 {
            if stop.load(Ordering::Relaxed) {
                return;
            }
            std::thread::sleep(Duration::from_millis(50));
        }
    }
}

/// Starts the capture service on a dedicated thread.
pub fn spawn_capture_service(req: CaptureRequest) -> std::thread::JoinHandle<()> {
    std::thread::Builder::new()
        .name("or-capture".into())
        .spawn(move || capture_service_main(req))
        .expect("failed to spawn capture thread")
}
