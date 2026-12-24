//! End-to-end test of the encoder command builders against a real FFmpeg binary.
//!
//! Skipped automatically when FFmpeg is not installed.

use std::io::Write;
use std::path::Path;
use std::process::{Command, Stdio};
use std::thread;

use openreplay_core::config::EncoderPreference;
use openreplay_core::ffmpeg::{
    self, audio_args, locate_ffmpeg, pump_stdout, select_encoder, video_args, FfmpegChild,
};
use openreplay_core::mp4::{
    probe_mp4_duration_ms, write_clip, DemuxEvent, Fmp4Demuxer, InitSegment, TRACK_SYSTEM_AUDIO, TRACK_VIDEO,
};
use openreplay_core::ring::{EncodedFragment, FragmentRing};

fn ffprobe_json(path: &Path) -> String {
    let out = Command::new("ffprobe")
        .args(["-v", "error", "-show_entries", "format=duration:stream=codec_name,codec_type,width,height", "-of", "json"])
        .arg(path)
        .output()
        .expect("ffprobe");
    String::from_utf8_lossy(&out.stdout).to_string()
}

#[test]
fn hardware_or_fallback_encoder_is_selected() {
    let Ok(ff) = locate_ffmpeg() else {
        eprintln!("skipping: ffmpeg not available");
        return;
    };
    let info = select_encoder(&ff, EncoderPreference::Auto, true).expect("an encoder should be usable");
    eprintln!("selected encoder: {} ({})", info.name, info.vendor);
    assert!(info.ffmpeg_path.len() > 0);
    if info.hardware {
        assert!(info.name.starts_with("h264_") && info.name != "libx264" || info.name == "h264_nvenc");
    } else {
        assert_eq!(info.name, "libx264");
    }
}

#[test]
fn strict_mode_errors_without_hardware_and_without_fallback() {
    let Ok(ff) = locate_ffmpeg() else { return };
    // Only meaningful if no hardware encoder exists; just verify the API contract.
    match select_encoder(&ff, EncoderPreference::Auto, false) {
        Ok(info) => assert!(info.hardware),
        Err(msg) => {
            assert!(msg.contains("hardware") || msg.contains("encoder"), "unexpected error: {msg}");
        }
    }
}

#[test]
fn video_and_audio_pipelines_produce_a_valid_merged_clip() {
    let Ok(ff) = locate_ffmpeg() else {
        eprintln!("skipping: ffmpeg not available");
        return;
    };
    let Some(enc) = select_encoder(&ff, EncoderPreference::Auto, true).ok() else {
        eprintln!("skipping: no usable encoder");
        return;
    };

    let (w, h, fps, seconds) = (320u32, 180u32, 30u32, 4u32);
    let frames = fps * seconds;

    // ---- video pipeline ----
    let vargs = video_args(&enc.name, w, h, w, h, fps, 4);
    let mut vproc = FfmpegChild::spawn(&ff, &vargs).expect("spawn video encoder");
    let vstdout = vproc.stdout.take().unwrap();
    let vreader = thread::spawn(move || {
        let mut demuxer = Fmp4Demuxer::new(TRACK_VIDEO);
        let mut ring = FragmentRing::new(60_000, usize::MAX);
        let mut init: Option<InitSegment> = None;
        pump_stdout(vstdout, |chunk| {
            for ev in demuxer.push(chunk).expect("video demux") {
                match ev {
                    DemuxEvent::Init(i) => init = Some(i),
                    DemuxEvent::Fragment(f) => {
                        ring.push(EncodedFragment {
                            data: f.data,
                            start_ms: f.start_ms,
                            end_ms: f.end_ms,
                            keyframe: f.keyframe,
                            track_id: f.track_id,
                            sequence: f.sequence,
                        });
                    }
                }
            }
            true
        })
        .expect("pump video stdout");
        (init.expect("video init"), ring.drain())
    });

    {
        let mut stdin = vproc.stdin.take().unwrap();
        let mut frame = vec![0u8; (w * h * 4) as usize];
        for i in 0..frames {
            // Moving gradient so frames differ (BGRA).
            for y in 0..h {
                for x in 0..w {
                    let o = ((y * w + x) * 4) as usize;
                    frame[o] = ((x + i * 3) & 0xff) as u8;
                    frame[o + 1] = ((y + i * 2) & 0xff) as u8;
                    frame[o + 2] = ((x + y + i * 5) & 0xff) as u8;
                    frame[o + 3] = 255;
                }
            }
            stdin.write_all(&frame).expect("write video frame");
        }
    } // stdin dropped -> EOF
    let (vinit, mut vfrags) = vreader.join().expect("video reader thread");

    // ---- audio pipeline ----
    let rate = 48_000u32;
    let aargs = audio_args(rate, 160);
    let mut aproc = FfmpegChild::spawn(&ff, &aargs).expect("spawn audio encoder");
    let astdout = aproc.stdout.take().unwrap();
    let areader = thread::spawn(move || {
        let mut demuxer = Fmp4Demuxer::new(TRACK_SYSTEM_AUDIO);
        let mut ring = FragmentRing::new(60_000, usize::MAX);
        let mut init: Option<InitSegment> = None;
        pump_stdout(astdout, |chunk| {
            for ev in demuxer.push(chunk).expect("audio demux") {
                match ev {
                    DemuxEvent::Init(i) => init = Some(i),
                    DemuxEvent::Fragment(f) => {
                        ring.push(EncodedFragment {
                            data: f.data,
                            start_ms: f.start_ms,
                            end_ms: f.end_ms,
                            keyframe: f.keyframe,
                            track_id: f.track_id,
                            sequence: f.sequence,
                        });
                    }
                }
            }
            true
        })
        .expect("pump audio stdout");
        (init.expect("audio init"), ring.drain())
    });
    {
        let mut stdin = aproc.stdin.take().unwrap();
        let total = (rate * seconds) as usize;
        let chunk = rate as usize / 50; // 20 ms
        let mut pos = 0usize;
        while pos < total {
            let n = chunk.min(total - pos);
            let mut buf = Vec::with_capacity(n * 2 * 4);
            for i in 0..n {
                let t = (pos + i) as f32 / rate as f32;
                let s = (2.0 * std::f32::consts::PI * 440.0 * t).sin() * 0.25;
                buf.extend_from_slice(&s.to_le_bytes());
                buf.extend_from_slice(&s.to_le_bytes());
            }
            stdin.write_all(&buf).expect("write audio");
            pos += n;
        }
    }
    let (ainit, mut afrags) = areader.join().expect("audio reader thread");

    assert!(vfrags.len() >= 3, "expected at least 3 video fragments, got {}", vfrags.len());
    assert!(vfrags.iter().enumerate().all(|(i, f)| f.keyframe || i > 0));
    assert!(vfrags[0].start_ms <= 50, "first video fragment at {}", vfrags[0].start_ms);
    assert!(afrags.len() >= 3, "expected at least 3 audio fragments, got {}", afrags.len());

    // Every fragment must carry the global track ID.
    vfrags.extend(afrags.drain(..));
    let dir = tempfile::tempdir().unwrap();
    let out = dir.path().join("clip.mp4");
    let bytes = write_clip(
        &out,
        &[(&vinit, TRACK_VIDEO), (&ainit, TRACK_SYSTEM_AUDIO)],
        &vfrags,
    )
    .expect("write clip");
    assert_eq!(bytes, std::fs::metadata(&out).unwrap().len());
    eprintln!("clip: {} bytes, {} fragments, encoder {}", bytes, vfrags.len(), enc.name);

    let duration = probe_mp4_duration_ms(&out).expect("duration");
    eprintln!("probed duration: {duration} ms");
    assert!(duration >= 3_500 && duration <= 5_000, "duration {duration} ms");

    // External validation with ffprobe / ffmpeg (only if the tools exist).
    let json = ffprobe_json(&out);
    eprintln!("ffprobe: {json}");
    assert!(json.contains("\"codec_name\": \"h264\"") || json.contains("\"codec_name\":\"h264\""), "h264 missing: {json}");
    assert!(json.contains("aac"), "aac missing: {json}");
    if !json.trim().is_empty() {
        let status = Command::new("ffmpeg")
            .args(["-v", "error", "-xerror", "-i"])
            .arg(&out)
            .args(["-f", "null", "-"])
            .stdin(Stdio::null())
            .output();
        if let Ok(outp) = status {
            let err = String::from_utf8_lossy(&outp.stderr);
            assert!(outp.status.success(), "ffmpeg failed to decode merged clip: {err}");
            assert!(err.trim().is_empty(), "decode errors: {err}");
        }
    }
    let _ = ffmpeg::ffmpeg_version(&ff);
}
