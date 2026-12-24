//! FFmpeg discovery, hardware-encoder probing and process plumbing.
//!
//! OpenReplay never links libav*: each media stream is a lightweight FFmpeg
//! child process that encodes on the GPU media engine (NVENC / AMF / QuickSync)
//! and writes fragmented MP4 to stdout. The process is hidden (no console
//! window) and its stderr tail is kept for diagnostics.

use std::collections::VecDeque;
use std::io::{BufRead, BufReader, Read};
use std::path::{Path, PathBuf};
use std::process::{Child, ChildStdin, Command, Stdio};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use serde::{Deserialize, Serialize};

use crate::config::EncoderPreference;

#[cfg(windows)]
const CREATE_NO_WINDOW: u32 = 0x0800_0000;

/// Information about the GPU encoder that is actually in use.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct EncoderInfo {
    /// FFmpeg encoder name, e.g. `h264_nvenc`.
    pub name: String,
    /// Human readable vendor, e.g. `NVIDIA NVENC`.
    pub vendor: String,
    /// True when encoding runs on a GPU media engine.
    pub hardware: bool,
    /// Path of the FFmpeg executable.
    pub ffmpeg_path: String,
    /// FFmpeg version string, when detectable.
    pub ffmpeg_version: Option<String>,
}

/// Static description of an H.264 encoder candidate.
#[derive(Debug, Clone, Copy)]
pub struct EncoderCandidate {
    pub name: &'static str,
    pub vendor: &'static str,
    pub hardware: bool,
    pub preference: EncoderPreference,
}

/// Hardware candidates in Auto priority order, followed by the software encoder.
pub const CANDIDATES: &[EncoderCandidate] = &[
    EncoderCandidate { name: "h264_nvenc", vendor: "NVIDIA NVENC", hardware: true, preference: EncoderPreference::Nvenc },
    EncoderCandidate { name: "h264_amf", vendor: "AMD AMF", hardware: true, preference: EncoderPreference::Amf },
    EncoderCandidate { name: "h264_qsv", vendor: "Intel QuickSync", hardware: true, preference: EncoderPreference::Qsv },
    EncoderCandidate { name: "libx264", vendor: "Software (libx264)", hardware: false, preference: EncoderPreference::Software },
];

#[cfg(windows)]
fn hidden_command(program: &Path) -> Command {
    use std::os::windows::process::CommandExt;
    let mut cmd = Command::new(program);
    cmd.creation_flags(CREATE_NO_WINDOW);
    cmd
}

#[cfg(not(windows))]
fn hidden_command(program: &Path) -> Command {
    Command::new(program)
}

/// Finds `ffmpeg.exe`: `OPENREPLAY_FFMPEG` env var, files next to the app
/// executable, then `PATH`.
pub fn locate_ffmpeg() -> Result<PathBuf, String> {
    let mut candidates: Vec<PathBuf> = Vec::new();
    if let Some(p) = std::env::var_os("OPENREPLAY_FFMPEG") {
        candidates.push(PathBuf::from(p));
    }
    if let Ok(exe) = std::env::current_exe() {
        if let Some(dir) = exe.parent() {
            for rel in ["ffmpeg.exe", "ffmpeg/bin/ffmpeg.exe", "bin/ffmpeg.exe", "resources/ffmpeg.exe"] {
                candidates.push(dir.join(rel));
            }
        }
    }
    if let Some(path_var) = std::env::var_os("PATH") {
        for dir in std::env::split_paths(&path_var) {
            candidates.push(dir.join(if cfg!(windows) { "ffmpeg.exe" } else { "ffmpeg" }));
        }
    }
    for c in candidates {
        if c.is_file() {
            return Ok(c);
        }
    }
    Err("FFmpeg was not found. Install FFmpeg and make sure `ffmpeg.exe` is on PATH, place it next to OpenReplay.exe, or set the OPENREPLAY_FFMPEG environment variable.".into())
}

/// Returns the FFmpeg version string, e.g. `7.1.1-full_build`.
pub fn ffmpeg_version(ffmpeg: &Path) -> Option<String> {
    let out = hidden_command(ffmpeg)
        .args(["-hide_banner", "-version"])
        .stdin(Stdio::null())
        .stderr(Stdio::null())
        .output()
        .ok()?;
    if !out.status.success() {
        return None;
    }
    let text = String::from_utf8_lossy(&out.stdout);
    let first = text.lines().next()?;
    // "ffmpeg version 7.1.1-full_build-www.gyan.dev Copyright..."
    let after = first.strip_prefix("ffmpeg version ").unwrap_or(first);
    Some(after.split_whitespace().next().unwrap_or(after).to_string())
}

/// Returns the encoder names compiled into the FFmpeg build.
pub fn available_encoders(ffmpeg: &Path) -> Vec<String> {
    let Ok(out) = hidden_command(ffmpeg)
        .args(["-hide_banner", "-encoders"])
        .stdin(Stdio::null())
        .stderr(Stdio::null())
        .output()
    else {
        return Vec::new();
    };
    let text = String::from_utf8_lossy(&out.stdout);
    let mut names = Vec::new();
    for line in text.lines() {
        // " V....D h264_nvenc   NVIDIA NVENC H.264 encoder ..."
        let mut parts = line.split_whitespace();
        let (Some(flags), Some(name)) = (parts.next(), parts.next()) else { continue };
        if flags.len() == 6 && flags.starts_with('V') && !name.is_empty() {
            names.push(name.to_string());
        }
    }
    names
}

/// Runs a tiny real encode with the candidate encoder to verify that the
/// hardware (or software fallback) can actually initialize and encode.
fn probe_one(ffmpeg: &Path, enc: &str) -> bool {
    let args: Vec<String> = vec![
        "-hide_banner".into(),
        "-nostdin".into(),
        "-loglevel".into(),
        "error".into(),
        "-f".into(),
        "lavfi".into(),
        "-i".into(),
        "color=c=black:s=640x360:r=30:d=0.2".into(),
        "-frames:v".into(),
        "3".into(),
        "-c:v".into(),
        enc.into(),
        "-pix_fmt".into(),
        "yuv420p".into(),
        "-f".into(),
        "null".into(),
        "-".into(),
    ];
    let mut cmd = hidden_command(ffmpeg);
    cmd.args(&args).stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::null());
    let Ok(mut child) = cmd.spawn() else { return false };
    let deadline = Instant::now() + Duration::from_secs(12);
    loop {
        match child.try_wait() {
            Ok(Some(status)) => {
                // Drain stderr so the pipe does not linger.
                let _ = status;
                return status.success();
            }
            Ok(None) => {
                if Instant::now() > deadline {
                    let _ = child.kill();
                    let _ = child.wait();
                    return false;
                }
                std::thread::sleep(Duration::from_millis(25));
            }
            Err(_) => return false,
        }
    }
}

/// Probes available encoders in the order implied by `preference` and
/// `allow_software_fallback`. Returns a detailed, user-facing error when no
/// usable encoder exists.
pub fn select_encoder(
    ffmpeg: &Path,
    preference: EncoderPreference,
    allow_software_fallback: bool,
) -> Result<EncoderInfo, String> {
    let available = available_encoders(ffmpeg);
    let version = ffmpeg_version(ffmpeg);

    let ordered: Vec<&EncoderCandidate> = match preference {
        EncoderPreference::Auto => CANDIDATES.iter().filter(|c| c.hardware).collect(),
        other => CANDIDATES.iter().filter(|c| c.preference == other).collect(),
    };

    let mut tried: Vec<&str> = Vec::new();
    for cand in ordered {
        if !cand.hardware {
            continue;
        }
        if !available.iter().any(|n| n == cand.name) {
            tried.push(cand.name);
            continue;
        }
        tried.push(cand.name);
        if probe_one(ffmpeg, cand.name) {
            return Ok(EncoderInfo {
                name: cand.name.to_string(),
                vendor: cand.vendor.to_string(),
                hardware: true,
                ffmpeg_path: ffmpeg.to_string_lossy().to_string(),
                ffmpeg_version: version,
            });
        }
    }

    if allow_software_fallback || preference == EncoderPreference::Software {
        if available.iter().any(|n| n == "libx264") && probe_one(ffmpeg, "libx264") {
            return Ok(EncoderInfo {
                name: "libx264".into(),
                vendor: "Software (libx264 fallback)".into(),
                hardware: false,
                ffmpeg_path: ffmpeg.to_string_lossy().to_string(),
                ffmpeg_version: version,
            });
        }
    }

    let list = tried.join(", ");
    let base = if preference == EncoderPreference::Auto {
        format!(
            "No usable hardware H.264 encoder found (tried {list}). Update your GPU driver (NVIDIA / AMD / Intel) so NVENC, AMF or QuickSync is available."
        )
    } else {
        format!(
            "The preferred encoder ({list}) is not available on this system. Pick another encoder or use Auto."
        )
    };
    if !allow_software_fallback && available.iter().any(|n| n == "libx264") {
        Err(format!(
            "{base} You can enable software encoding (libx264) as a CPU fallback in Settings, or add a bundled FFmpeg build with hardware encoders."
        ))
    } else {
        Err(format!("{base} Also make sure your FFmpeg build includes the hardware encoder."))
    }
}

fn push_all(args: &mut Vec<String>, items: &[&str]) {
    for item in items {
        args.push((*item).to_string());
    }
}

/// Builds FFmpeg arguments for the video pipeline.
///
/// * input: raw BGRA frames at the capture resolution (`in_w` x `in_h`)
/// * output: fragmented H.264 MP4 at `out_w` x `out_h` on stdout
#[must_use]
pub fn video_args(
    encoder: &str,
    in_w: u32,
    in_h: u32,
    out_w: u32,
    out_h: u32,
    fps: u32,
    bitrate_mbps: u32,
) -> Vec<String> {
    let mut args: Vec<String> = Vec::new();
    push_all(
        &mut args,
        &["-hide_banner", "-nostdin", "-loglevel", "warning", "-f", "rawvideo", "-pix_fmt", "bgra", "-video_size"],
    );
    args.push(format!("{in_w}x{in_h}"));
    push_all(&mut args, &["-framerate"]);
    args.push(fps.to_string());
    push_all(&mut args, &["-i", "pipe:0"]);

    // Full-range BGRA from Windows Graphics Capture -> limited-range BT.709 YUV.
    let filter = if out_w == in_w && out_h == in_h {
        "scale=out_color_matrix=bt709:in_range=full:out_range=tv,format=yuv420p".to_string()
    } else {
        format!(
            "scale={out_w}:{out_h}:flags=bilinear:out_color_matrix=bt709:in_range=full:out_range=tv,format=yuv420p"
        )
    };
    push_all(&mut args, &["-vf"]);
    args.push(filter);
    push_all(&mut args, &["-c:v", encoder]);

    match encoder {
        "h264_nvenc" => push_all(
            &mut args,
            &["-preset", "p4", "-tune", "ll", "-rc", "vbr", "-cq", "20", "-zerolatency", "1", "-spatial-aq", "1"],
        ),
        "h264_amf" => push_all(
            &mut args,
            &["-usage", "lowlatency", "-quality", "speed", "-rc", "cbr", "-enforce_hrd", "0"],
        ),
        "h264_qsv" => push_all(&mut args, &["-preset", "veryfast", "-look_ahead", "0", "-async_depth", "1"]),
        // libx264 software fallback
        _ => push_all(&mut args, &["-preset", "ultrafast", "-tune", "zerolatency"]),
    }

    let bitrate = u64::from(bitrate_mbps) * 1_000_000;
    let maxrate = bitrate + bitrate / 2;
    let bufsize = bitrate * 2;
    let gop = fps.to_string();
    push_all(&mut args, &["-b:v"]);
    args.push(bitrate.to_string());
    push_all(&mut args, &["-maxrate"]);
    args.push(maxrate.to_string());
    push_all(&mut args, &["-bufsize"]);
    args.push(bufsize.to_string());
    push_all(&mut args, &["-g"]);
    args.push(gop.clone());
    push_all(&mut args, &["-keyint_min"]);
    args.push(gop);
    push_all(
        &mut args,
        &[
            "-bf",
            "0",
            "-force_key_frames",
            "expr:gte(t,n_forced*1)",
            "-pix_fmt",
            "yuv420p",
            "-colorspace",
            "bt709",
            "-color_primaries",
            "bt709",
            "-color_trc",
            "bt709",
            "-color_range",
            "tv",
            "-movflags",
            "frag_keyframe+empty_moov+default_base_moof",
            "-video_track_timescale",
            "90000",
            "-flush_packets",
            "1",
            "-f",
            "mp4",
            "pipe:1",
        ],
    );
    args
}

/// Builds FFmpeg arguments for an audio pipeline (float32 stereo PCM in,
/// fragmented AAC MP4 out).
#[must_use]
pub fn audio_args(sample_rate: u32, bitrate_kbps: u32) -> Vec<String> {
    let mut args: Vec<String> = Vec::new();
    push_all(&mut args, &["-hide_banner", "-nostdin", "-loglevel", "warning", "-f", "f32le", "-ar"]);
    args.push(sample_rate.to_string());
    push_all(&mut args, &["-ac", "2", "-i", "pipe:0", "-c:a", "aac", "-b:a"]);
    args.push(format!("{bitrate_kbps}k"));
    push_all(
        &mut args,
        &[
            "-movflags",
            "frag_keyframe+empty_moov+default_base_moof",
            "-frag_duration",
            "1000000",
            "-flush_packets",
            "1",
            "-f",
            "mp4",
            "pipe:1",
        ],
    );
    args
}

/// A spawned FFmpeg child with piped stdin/stdout and a captured stderr tail.
pub struct FfmpegChild {
    child: Child,
    pub stdin: Option<ChildStdin>,
    pub stdout: Option<std::process::ChildStdout>,
    stderr_tail: Arc<Mutex<VecDeque<String>>>,
}

impl FfmpegChild {
    /// Spawns FFmpeg with the given output arguments.
    pub fn spawn(ffmpeg: &Path, args: &[String]) -> Result<Self, String> {
        let mut cmd = hidden_command(ffmpeg);
        cmd.args(args)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped());
        let mut child = cmd.spawn().map_err(|e| format!("Failed to start FFmpeg ({}): {e}", ffmpeg.display()))?;
        let stdin = child.stdin.take();
        let stdout = child.stdout.take();
        let stderr = child.stderr.take();
        let stderr_tail = Arc::new(Mutex::new(VecDeque::with_capacity(40)));
        if let Some(stderr) = stderr {
            let tail = stderr_tail.clone();
            std::thread::Builder::new()
                .name("or-ffmpeg-stderr".into())
                .spawn(move || {
                    let reader = BufReader::new(stderr);
                    for line in reader.lines().map_while(Result::ok) {
                        let trimmed = line.trim();
                        if trimmed.is_empty() {
                            continue;
                        }
                        log::debug!(target: "ffmpeg", "{trimmed}");
                        let mut guard = tail.lock().unwrap_or_else(|p| p.into_inner());
                        if guard.len() >= 40 {
                            guard.pop_front();
                        }
                        guard.push_back(trimmed.to_string());
                    }
                })
                .ok();
        }
        Ok(Self { child, stdin, stdout, stderr_tail })
    }

    /// Last non-empty stderr lines, joined for display in error messages.
    #[must_use]
    pub fn stderr_tail(&self) -> String {
        let guard = self.stderr_tail.lock().unwrap_or_else(|p| p.into_inner());
        guard.iter().cloned().collect::<Vec<_>>().join(" | ")
    }

    /// Non-blocking check whether the process has exited.
    pub fn try_exit(&mut self) -> Option<std::process::ExitStatus> {
        self.child.try_wait().ok().flatten()
    }

    /// Terminates the process immediately.
    pub fn kill(&mut self) {
        let _ = self.child.kill();
        let _ = self.child.wait();
    }
}

impl Drop for FfmpegChild {
    fn drop(&mut self) {
        // Closing stdin lets FFmpeg flush and exit; kill stragglers.
        self.stdin.take();
        match self.child.try_wait() {
            Ok(Some(_)) => {}
            _ => {
                let _ = self.child.kill();
                let _ = self.child.wait();
            }
        }
    }
}

/// Reads stdout of a spawned encoder and forwards chunks to `on_chunk` until
/// EOF or until `on_chunk` returns false. Returns the I/O error, if any.
pub fn pump_stdout<F: FnMut(&[u8]) -> bool>(mut stdout: impl Read, mut on_chunk: F) -> std::io::Result<()> {
    let mut buf = vec![0u8; 256 * 1024];
    loop {
        let n = stdout.read(&mut buf)?;
        if n == 0 {
            return Ok(());
        }
        if !on_chunk(&buf[..n]) {
            return Ok(());
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn video_args_cover_all_encoders() {
        for enc in ["h264_nvenc", "h264_amf", "h264_qsv", "libx264"] {
            let args = video_args(enc, 1920, 1080, 1280, 720, 60, 20);
            assert!(args.contains(&enc.to_string()));
            let joined = args.join(" ");
            assert!(joined.contains("-video_size 1920x1080"));
            assert!(joined.contains("-framerate 60"));
            assert!(joined.contains("frag_keyframe+empty_moov+default_base_moof"));
            assert!(joined.contains("-g 60"));
            assert!(joined.contains("scale=1280:720"));
            assert!(args.last().unwrap() == "pipe:1");
        }
    }

    #[test]
    fn video_args_native_skips_dimensions_in_scale() {
        let args = video_args("h264_nvenc", 2560, 1440, 2560, 1440, 30, 12);
        let joined = args.join(" ");
        assert!(joined.contains("scale=out_color_matrix=bt709"));
        assert!(!joined.contains("scale=2560:1440"));
        assert!(joined.contains("-g 30"));
    }

    #[test]
    fn audio_args_are_well_formed() {
        let args = audio_args(48_000, 160);
        let joined = args.join(" ");
        assert!(joined.contains("-f f32le -ar 48000 -ac 2 -i pipe:0"));
        assert!(joined.contains("-c:a aac -b:a 160k"));
        assert!(joined.contains("-frag_duration 1000000"));
    }

    #[test]
    fn locate_ffmpeg_finds_path_or_explains() {
        match locate_ffmpeg() {
            Ok(p) => assert!(p.is_file()),
            Err(e) => assert!(e.contains("FFmpeg was not found")),
        }
    }
}
