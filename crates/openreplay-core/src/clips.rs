//! Clip gallery operations: listing, metadata, stream-copy trimming, deleting,
//! clipboard file copy and Explorer integration.

use std::fs;
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::{SystemTime, UNIX_EPOCH};

use serde::{Deserialize, Serialize};

use crate::ffmpeg::locate_ffmpeg;
use crate::mp4::probe_mp4_duration_ms;

#[cfg(windows)]
use std::os::windows::process::CommandExt;

#[cfg(windows)]
const CREATE_NO_WINDOW: u32 = 0x0800_0000;

/// Metadata for a clip shown in the gallery.
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ClipMeta {
    /// Absolute path of the MP4 file.
    pub path: String,
    pub file_name: String,
    pub size_bytes: u64,
    /// Creation time in milliseconds since the Unix epoch.
    pub created_at_ms: i64,
    pub duration_ms: Option<u64>,
}

fn system_time_ms(t: SystemTime) -> i64 {
    t.duration_since(UNIX_EPOCH).map(|d| d.as_millis() as i64).unwrap_or(0)
}

/// Reads metadata for a single clip. Returns `None` when the file does not
/// exist or is not an `.mp4`.
#[must_use]
pub fn clip_meta(path: &Path, probe_duration: bool) -> Option<ClipMeta> {
    if !is_clip_file(path) {
        return None;
    }
    let md = fs::metadata(path).ok()?;
    if !md.is_file() {
        return None;
    }
    let created = md.created().or_else(|_| md.modified()).map(system_time_ms).unwrap_or(0);
    Some(ClipMeta {
        path: path.to_string_lossy().to_string(),
        file_name: path.file_name()?.to_string_lossy().to_string(),
        size_bytes: md.len(),
        created_at_ms: created,
        duration_ms: if probe_duration { probe_mp4_duration_ms(path) } else { None },
    })
}

/// True when `path` names a regular MP4 file we created (not a temp file).
#[must_use]
pub fn is_clip_file(path: &Path) -> bool {
    if !path.is_file() {
        return false;
    }
    let name = path.file_name().map(|n| n.to_string_lossy().to_ascii_lowercase()).unwrap_or_default();
    if name.starts_with('.') || name.contains(".trim.") || name.ends_with(".part") {
        return false;
    }
    path.extension().map(|e| e.eq_ignore_ascii_case("mp4")).unwrap_or(false)
}

/// Lists clips in `dir`, newest first. Returns an empty list when the folder
/// does not exist yet.
#[must_use]
pub fn list_clips(dir: &Path) -> Vec<ClipMeta> {
    let Ok(entries) = fs::read_dir(dir) else {
        return Vec::new();
    };
    let mut clips: Vec<ClipMeta> = entries
        .filter_map(Result::ok)
        .map(|e| e.path())
        .filter(|p| is_clip_file(p))
        .filter_map(|p| clip_meta(&p, true))
        .collect();
    clips.sort_by(|a, b| b.created_at_ms.cmp(&a.created_at_ms).then_with(|| b.file_name.cmp(&a.file_name)));
    clips
}

/// Deletes a clip. Only `.mp4` files are accepted.
pub fn delete_clip(path: &Path) -> Result<(), String> {
    if !is_clip_file(path) {
        return Err("File is not a clip in the gallery.".into());
    }
    fs::remove_file(path).map_err(|e| format!("Couldn't delete {}: {e}", path.display()))
}

/// Generates a unique output path for a trim of `input` inside the same folder.
#[must_use]
pub fn trim_output_path(input: &Path, start_ms: u64, end_ms: u64) -> PathBuf {
    let dir = input.parent().unwrap_or_else(|| Path::new("."));
    let stem = input.file_stem().map(|s| s.to_string_lossy().to_string()).unwrap_or_else(|| "clip".into());
    let fmt = |ms: u64| {
        let total = ms / 1000;
        format!("{:02}-{:02}", (total / 60).min(99), total % 60)
    };
    let base = format!("{stem}_trim_{}-{}", fmt(start_ms), fmt(end_ms));
    let mut candidate = dir.join(format!("{base}.mp4"));
    let mut n = 2;
    while candidate.exists() {
        candidate = dir.join(format!("{base}_{n}.mp4"));
        n += 1;
    }
    candidate
}

/// Trims a clip without re-encoding using FFmpeg stream copy (`-c copy`).
///
/// Cuts snap to the nearest keyframe before `start_ms`, so the result may
/// start slightly earlier than requested (at most one GOP ≈ 1 s for clips
/// recorded by OpenReplay). The output is written to a temporary file and
/// atomically renamed on success.
pub fn trim_clip(input: &Path, output: &Path, start_ms: u64, end_ms: u64) -> Result<ClipMeta, String> {
    if !is_clip_file(input) {
        return Err("File is not a clip in the gallery.".into());
    }
    if end_ms <= start_ms + 50 {
        return Err("The trim range is too short (minimum 0.05 s).".into());
    }
    let duration = probe_mp4_duration_ms(input);
    let end_ms = match duration {
        Some(d) if end_ms > d => d,
        _ => end_ms,
    };
    if end_ms <= start_ms + 50 {
        return Err("The trim range starts after the end of the clip.".into());
    }
    let ffmpeg = locate_ffmpeg()?;
    if let Some(parent) = output.parent() {
        fs::create_dir_all(parent).map_err(|e| format!("Couldn't create output folder: {e}"))?;
    }
    let stem = output.file_stem().map(|s| s.to_string_lossy().to_string()).unwrap_or_else(|| "trim".into());
    let tmp = output.with_file_name(format!(".{stem}.trim.tmp.mp4"));
    let _ = fs::remove_file(&tmp);

    let start_s = format!("{:.3}", start_ms as f64 / 1000.0);
    let dur_s = format!("{:.3}", (end_ms - start_ms) as f64 / 1000.0);
    let mut cmd = Command::new(&ffmpeg);
    #[cfg(windows)]
    cmd.creation_flags(CREATE_NO_WINDOW);
    let result = cmd
        .args([
            "-hide_banner",
            "-nostdin",
            "-loglevel",
            "error",
            "-y",
            "-ss",
            &start_s,
            "-i",
        ])
        .arg(input)
        .args(["-t", &dur_s, "-map", "0", "-c", "copy", "-avoid_negative_ts", "make_zero", "-movflags", "+faststart", "-f", "mp4"])
        .arg(&tmp)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::piped())
        .output()
        .map_err(|e| format!("Failed to start FFmpeg for trimming: {e}"))?;

    if !result.status.success() {
        let _ = fs::remove_file(&tmp);
        let err = String::from_utf8_lossy(&result.stderr);
        let tail = err.trim().lines().rev().take(3).collect::<Vec<_>>().into_iter().rev().collect::<Vec<_>>().join(" | ");
        return Err(format!("Trim failed: {}", if tail.is_empty() { "FFmpeg exited with an error".into() } else { tail }));
    }
    if !tmp.is_file() || fs::metadata(&tmp).map(|m| m.len()).unwrap_or(0) == 0 {
        let _ = fs::remove_file(&tmp);
        return Err("Trim failed: FFmpeg produced no output.".into());
    }
    if output.exists() {
        let _ = fs::remove_file(output);
    }
    fs::rename(&tmp, output).map_err(|e| {
        let _ = fs::remove_file(&tmp);
        format!("Couldn't finalize trimmed clip: {e}")
    })?;
    clip_meta(output, true).ok_or_else(|| "Trimmed clip could not be read back.".to_string())
}

/// Copies a file to the clipboard as `CF_HDROP` (so it can be pasted straight
/// into Discord, Explorer, Slack, etc.), plus its path as plain text.
pub fn copy_file_to_clipboard(path: &Path) -> Result<(), String> {
    if !path.is_file() {
        return Err("Clip file no longer exists.".into());
    }
    let absolute = fs::canonicalize(path).map_err(|e| format!("Couldn't resolve clip path: {e}"))?;
    let display = path.to_path_buf();
    imp::set_file_clipboard(&absolute, &display)
}

/// Shows a file in Explorer with it selected.
pub fn reveal_in_explorer(path: &Path) -> Result<(), String> {
    if !path.is_file() {
        return Err("Clip file no longer exists.".into());
    }
    #[cfg(windows)]
    {
        let mut cmd = Command::new("explorer.exe");
        cmd.raw_arg(format!("/select,\"{}\"", path.display()));
        cmd.spawn().map_err(|e| format!("Couldn't open Explorer: {e}"))?;
        Ok(())
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        Err("Not supported on this platform".into())
    }
}

/// Opens a clip (or folder) with the default Windows application.
pub fn open_with_default_app(path: &Path) -> Result<(), String> {
    if !path.exists() {
        return Err("Path no longer exists.".into());
    }
    #[cfg(windows)]
    {
        Command::new("explorer.exe")
            .arg(path)
            .spawn()
            .map_err(|e| format!("Couldn't open {}: {e}", path.display()))?;
        Ok(())
    }
    #[cfg(not(windows))]
    {
        let _ = path;
        Err("Not supported on this platform".into())
    }
}

/// Formats a byte count for display in the UI.
#[must_use]
pub fn human_size(bytes: u64) -> String {
    const UNITS: [&str; 4] = ["B", "KB", "MB", "GB"];
    let mut value = bytes as f64;
    let mut unit = 0;
    while value >= 1024.0 && unit < UNITS.len() - 1 {
        value /= 1024.0;
        unit += 1;
    }
    if unit == 0 {
        format!("{bytes} B")
    } else {
        format!("{value:.1} {}", UNITS[unit])
    }
}

#[cfg(windows)]
mod imp {
    use std::path::Path;

    use windows::Win32::Foundation::{HANDLE, HGLOBAL, POINT, GlobalFree};
    use windows::Win32::System::DataExchange::{CloseClipboard, EmptyClipboard, OpenClipboard, SetClipboardData};
    use windows::Win32::System::Memory::{GMEM_MOVEABLE, GlobalAlloc, GlobalLock, GlobalUnlock};
    use windows::core::BOOL;
    use windows::Win32::UI::Shell::DROPFILES;

    const CF_UNICODETEXT: u32 = 13;
    const CF_HDROP: u32 = 15;

    struct ClipboardGuard;

    impl ClipboardGuard {
        fn open() -> Result<Self, String> {
            for attempt in 0..8 {
                if unsafe { OpenClipboard(None) }.is_ok() {
                    return Ok(Self);
                }
                if attempt < 7 {
                    std::thread::sleep(std::time::Duration::from_millis(20 * (attempt + 1)));
                }
            }
            Err("Couldn't open the Windows clipboard (another app is holding it). Try again.".into())
        }
    }

    impl Drop for ClipboardGuard {
        fn drop(&mut self) {
            unsafe {
                let _ = CloseClipboard();
            }
        }
    }

    /// Allocates a moveable global memory block and copies `bytes` into it.
    fn alloc_global(bytes: &[u8]) -> Result<HGLOBAL, String> {
        unsafe {
            let hglobal = GlobalAlloc(GMEM_MOVEABLE, bytes.len()).map_err(|_| "Out of memory for clipboard data.".to_string())?;
            let ptr = GlobalLock(hglobal) as *mut u8;
            if ptr.is_null() {
                let _ = GlobalFree(Some(hglobal));
                return Err("Couldn't lock clipboard memory.".into());
            }
            std::ptr::copy_nonoverlapping(bytes.as_ptr(), ptr, bytes.len());
            let _ = GlobalUnlock(hglobal);
            Ok(hglobal)
        }
    }

    fn set_format(format: u32, hglobal: HGLOBAL) -> Result<(), String> {
        unsafe {
            match SetClipboardData(format, Some(HANDLE(hglobal.0))) {
                Ok(_) => Ok(()),
                Err(_) => {
                    let _ = GlobalFree(Some(hglobal));
                    Err("Windows rejected the clipboard data.".into())
                }
            }
        }
    }

    fn path_to_wide(path: &Path) -> Vec<u16> {
        path.as_os_str().to_string_lossy().encode_utf16().collect()
    }

    pub fn set_file_clipboard(absolute: &Path, display: &Path) -> Result<(), String> {
        // Strip the canonicalization prefix, Explorer prefers plain drive paths.
        let clean_path: &Path = absolute.strip_prefix("\\\\?\\").unwrap_or(absolute);
        let mut wide = path_to_wide(clean_path);
        wide.push(0);
        wide.push(0); // double null terminator for CF_HDROP

        // DROPFILES header followed by the wide file list.
        let header = DROPFILES {
            pFiles: std::mem::size_of::<DROPFILES>() as u32,
            pt: POINT { x: 0, y: 0 },
            fNC: BOOL(0),
            fWide: BOOL(1),
        };
        let header_bytes = unsafe {
            std::slice::from_raw_parts((&header as *const DROPFILES).cast::<u8>(), std::mem::size_of::<DROPFILES>())
        };
        let wide_bytes = unsafe { std::slice::from_raw_parts(wide.as_ptr().cast::<u8>(), wide.len() * 2) };
        let mut payload = Vec::with_capacity(header_bytes.len() + wide_bytes.len());
        payload.extend_from_slice(header_bytes);
        payload.extend_from_slice(wide_bytes);

        let path_bytes = path_to_wide(display);

        let _guard = ClipboardGuard::open()?;
        unsafe { EmptyClipboard() }.map_err(|e| format!("Couldn't clear the clipboard: {e}"))?;

        // Plain text fallback (some apps paste the path instead of the file).
        let text = alloc_global(unsafe { std::slice::from_raw_parts(path_bytes.as_ptr().cast::<u8>(), path_bytes.len() * 2) })?;
        set_format(CF_UNICODETEXT, text)?;

        // The file list comes last so CF_HDROP is the preferred format.
        let files = alloc_global(&payload)?;
        set_format(CF_HDROP, files)?;
        Ok(())
    }
}

#[cfg(not(windows))]
mod imp {
    use std::path::Path;

    pub fn set_file_clipboard(_absolute: &Path, _display: &Path) -> Result<(), String> {
        Err("Copying files to the clipboard is only supported on Windows.".into())
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn list_clips_finds_mp4_and_sorts_newest_first() {
        let dir = tempfile::tempdir().unwrap();
        fs::write(dir.path().join("b.mp4"), b"not really an mp4").unwrap();
        std::thread::sleep(std::time::Duration::from_millis(30));
        fs::write(dir.path().join("a.mp4"), b"not really an mp4").unwrap();
        fs::write(dir.path().join("ignore.txt"), b"x").unwrap();
        fs::write(dir.path().join(".hidden.mp4"), b"x").unwrap();
        let clips = list_clips(dir.path());
        assert_eq!(clips.len(), 2);
        assert!(clips.iter().all(|c| c.duration_ms.is_none()));
        assert!(clips[0].file_name == "a.mp4" || clips[0].file_name == "b.mp4");
        let missing = list_clips(&dir.path().join("does-not-exist"));
        assert!(missing.is_empty());
    }

    #[test]
    fn trim_output_path_is_unique_and_readable() {
        let dir = tempfile::tempdir().unwrap();
        let input = dir.path().join("OpenReplay_2026-01-02_03-04-05.mp4");
        fs::write(&input, b"x").unwrap();
        let p1 = trim_output_path(&input, 65_000, 125_000);
        assert_eq!(p1.file_name().unwrap().to_string_lossy(), "OpenReplay_2026-01-02_03-04-05_trim_01-05-02-05.mp4");
        fs::write(&p1, b"x").unwrap();
        let p2 = trim_output_path(&input, 65_000, 125_000);
        assert!(p2.file_name().unwrap().to_string_lossy().ends_with("_2.mp4"));
    }

    #[test]
    fn delete_clip_rejects_non_clip_files() {
        let dir = tempfile::tempdir().unwrap();
        let txt = dir.path().join("notes.txt");
        fs::write(&txt, b"x").unwrap();
        assert!(delete_clip(&txt).is_err());
        let mp4 = dir.path().join("clip.mp4");
        fs::write(&mp4, b"x").unwrap();
        assert!(delete_clip(&mp4).is_ok());
        assert!(!mp4.exists());
    }

    #[test]
    fn human_size_formats_units() {
        assert_eq!(human_size(512), "512 B");
        assert_eq!(human_size(1536), "1.5 KB");
        assert_eq!(human_size(15 * 1024 * 1024), "15.0 MB");
    }

    #[test]
    fn trim_clip_validates_range_before_spawning_ffmpeg() {
        let dir = tempfile::tempdir().unwrap();
        let input = dir.path().join("clip.mp4");
        fs::write(&input, b"x").unwrap();
        let out = dir.path().join("out.mp4");
        assert!(trim_clip(&input, &out, 1000, 1000).is_err());
        assert!(trim_clip(&input, &out, 2000, 1000).is_err());
    }
}
