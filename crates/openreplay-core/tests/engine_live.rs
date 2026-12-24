//! Live end-to-end test: real Windows Graphics Capture + WASAPI loopback +
//! hardware encoder + ring buffer + clip save. Requires an interactive desktop
//! session and FFmpeg; skipped when FFmpeg is missing.

use std::path::Path;
use std::process::{Command, Stdio};
use std::sync::mpsc;
use std::time::{Duration, Instant};

use openreplay_core::config::{AppConfig, Resolution};
use openreplay_core::engine::{Engine, EngineEvent, EngineState};
use openreplay_core::ffmpeg::locate_ffmpeg;

fn ffprobe(path: &Path) -> String {
    let out = Command::new("ffprobe")
        .args(["-v", "error", "-show_entries", "format=duration:stream=codec_name,codec_type,width,height", "-of", "json"])
        .arg(path)
        .output()
        .expect("ffprobe");
    String::from_utf8_lossy(&out.stdout).to_string()
}

#[test]
fn live_capture_buffer_and_save_clip() {
    if locate_ffmpeg().is_err() {
        eprintln!("skipping: ffmpeg not available");
        return;
    }
    let dir = tempfile::tempdir().unwrap();
    let cfg = AppConfig {
        buffer_seconds: 6,
        resolution: Resolution::P720,
        fps: 30,
        bitrate_mbps: 8,
        output_dir: dir.path().to_string_lossy().to_string(),
        clip_hotkey: "Ctrl+Alt+Shift+F18".into(),
        overlay_hotkey: "Ctrl+Alt+Shift+F19".into(),
        capture_system_audio: true,
        capture_microphone: false,
        allow_software_fallback: true,
        ..AppConfig::default()
    };
    let engine = Engine::new(cfg);
    let (tx, rx) = mpsc::channel::<EngineEvent>();
    engine.set_event_handler(move |event| {
        let _ = tx.send(event);
    });
    engine.register_hotkeys();

    // Collect events in a background thread so the engine never blocks on us.
    let collector = std::thread::spawn(move || {
        let mut last_status = None;
        let mut saved = None;
        let mut failed = None;
        let deadline = Instant::now() + Duration::from_secs(60);
        while Instant::now() < deadline && (saved.is_none() && failed.is_none()) {
            match rx.recv_timeout(Duration::from_millis(200)) {
                Ok(EngineEvent::Status(s)) => last_status = Some(s),
                Ok(EngineEvent::ClipSaved(clip)) => saved = Some(clip),
                Ok(EngineEvent::ClipSaveFailed(err)) => failed = Some(err),
                Ok(_) => {}
                Err(_) => {}
            }
            if let Some(status) = &last_status {
                if saved.is_none()
                    && failed.is_none()
                    && status.state == EngineState::Buffering
                    && status.buffer.span_ms >= 4_000
                {
                    // Trigger the save from inside the engine (via hotkey path would need input);
                    // the test thread below watches the saved flag via the shared channel instead.
                }
            }
        }
        (last_status, saved, failed)
    });

    engine.start();

    // Wait for buffering and enough buffered media, checking events on a side channel.
    // Simpler: poll engine.status() directly while the collector drains events.
    let wait_deadline = Instant::now() + Duration::from_secs(30);
    let mut buffering_status = None;
    while Instant::now() < wait_deadline {
        let s = engine.status();
        if s.state == EngineState::Error {
            panic!("engine entered error state: {:?} (hotkey errors: {:?})", s.error, s.hotkey_errors);
        }
        if s.state == EngineState::Buffering && s.buffer.span_ms >= 4_500 {
            buffering_status = Some(s);
            break;
        }
        std::thread::sleep(Duration::from_millis(150));
    }
    let status = buffering_status.expect("engine should reach buffering with >= 4.5 s buffered");
    eprintln!(
        "buffering: span={}ms bytes={} fps={} out={}x{} video_ready={} audio_ready={} warning={:?} encoder={:?}",
        status.buffer.span_ms,
        status.buffer.bytes,
        status.buffer.video_fps,
        status.buffer.output_width,
        status.buffer.output_height,
        status.buffer.video_ready,
        status.buffer.system_audio_ready,
        status.warning,
        status.encoder.as_ref().map(|e| e.name.clone())
    );
    assert!(status.buffer.output_height <= 720);
    assert!(status.buffer.output_width > 0);
    assert!(status.buffer.video_fps > 20.0 && status.buffer.video_fps < 40.0, "fps {}", status.buffer.video_fps);
    assert!(status.buffer.bytes > 10_000);
    assert!(status.hotkey_errors.is_empty(), "hotkey errors: {:?}", status.hotkey_errors);

    // Save a 3 second clip through the engine.
    engine.save_clip(Some(3_000)).expect("save_clip should be accepted");

    // Wait for the ClipSaved event by polling the output directory (events go to collector).
    let save_deadline = Instant::now() + Duration::from_secs(20);
    let mut saved_path = None;
    while Instant::now() < save_deadline {
        if let Some(entry) = std::fs::read_dir(dir.path()).ok().and_then(|rd| {
            rd.filter_map(Result::ok)
                .map(|e| e.path())
                .find(|p| p.extension().map(|e| e == "mp4").unwrap_or(false))
        }) {
            saved_path = Some(entry);
            break;
        }
        std::thread::sleep(Duration::from_millis(100));
    }
    let path = saved_path.expect("a clip file should be written to the output folder");
    // Give the atomic rename a moment to complete if we saw the .part? (only .mp4 is matched)
    let size = std::fs::metadata(&path).unwrap().len();
    eprintln!("saved clip: {} ({} bytes)", path.display(), size);
    assert!(size > 20_000);

    let json = ffprobe(&path);
    eprintln!("ffprobe: {json}");
    assert!(json.contains("h264"), "video stream missing: {json}");
    if status.buffer.system_audio_ready {
        assert!(json.contains("aac"), "system audio stream missing: {json}");
    }

    // Full decode check with FFmpeg (catches corrupt fragments / bad timestamps).
    let decode = Command::new("ffmpeg")
        .args(["-v", "error", "-xerror", "-i"])
        .arg(&path)
        .args(["-f", "null", "-"])
        .stdin(Stdio::null())
        .output()
        .expect("run ffmpeg decode");
    let err = String::from_utf8_lossy(&decode.stderr);
    assert!(decode.status.success(), "ffmpeg decode failed: {err}");
    assert!(err.trim().is_empty(), "decode errors: {err}");

    engine.stop();
    assert_eq!(engine.status().state, EngineState::Idle);
    assert_eq!(engine.status().buffer.bytes, 0);
    engine.shutdown();
    let _ = collector.join();
}
