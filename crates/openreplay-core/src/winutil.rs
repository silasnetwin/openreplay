//! Small Windows-only helpers shared by the core engine and the Tauri shell:
//! hiding helper windows from screen capture and playing the clip-saved chime.

use std::path::Path;

/// Excludes a window from Windows Graphics Capture (and most other capture
/// APIs) so the HUD overlay and toast never appear in recorded clips.
///
/// `hwnd` is the raw window handle as an `isize`. Returns `Ok(())` on Windows
/// 10 2004+ and an error on older builds or invalid handles.
#[cfg(windows)]
pub fn exclude_window_from_capture(hwnd: isize) -> Result<(), String> {
    use windows::Win32::Foundation::HWND;
    use windows::Win32::UI::WindowsAndMessaging::{SetWindowDisplayAffinity, WDA_EXCLUDEFROMCAPTURE};

    if hwnd == 0 {
        return Err("Window handle is not available yet.".into());
    }
    unsafe { SetWindowDisplayAffinity(HWND(hwnd as *mut core::ffi::c_void), WDA_EXCLUDEFROMCAPTURE) }
        .map_err(|e| format!("Couldn't exclude window from capture: {e}"))
}

/// Prevents a window from becoming the foreground/active window when clicked.
/// This keeps fullscreen/borderless games from losing focus when the HUD is used.
#[cfg(windows)]
pub fn make_window_no_activate(hwnd: isize) -> Result<(), String> {
    use windows::Win32::Foundation::HWND;
    use windows::Win32::UI::WindowsAndMessaging::{
        GetWindowLongPtrW, SetWindowLongPtrW, GWL_EXSTYLE, WS_EX_NOACTIVATE, WS_EX_TOOLWINDOW,
    };
    if hwnd == 0 {
        return Err("Window handle is not available yet.".into());
    }
    unsafe {
        let hwnd = HWND(hwnd as *mut core::ffi::c_void);
        let ex = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
        let new_ex = ex | (WS_EX_NOACTIVATE.0 as isize) | (WS_EX_TOOLWINDOW.0 as isize);
        let _ = SetWindowLongPtrW(hwnd, GWL_EXSTYLE, new_ex);
    }
    Ok(())
}

#[cfg(not(windows))]
pub fn exclude_window_from_capture(_hwnd: isize) -> Result<(), String> {
    Err("Only supported on Windows.".into())
}

#[cfg(not(windows))]
pub fn make_window_no_activate(_hwnd: isize) -> Result<(), String> {
    Err("Only supported on Windows.".into())
}

/// Synthesizes a short, pleasant two-note "clip saved" chime as a 16-bit PCM
/// WAV file (48 kHz mono). Pure math, no external assets.
#[must_use]
pub fn synth_chime_wav() -> Vec<u8> {
    let sample_rate = 48_000u32;
    // Two overlapping plucked sine notes (E6 then A6) with exponential decay.
    let notes: [(f32, f32, f32); 2] = [(1318.5, 0.0, 0.42), (1760.0, 0.085, 0.55)];
    let total_s = 0.50f32;
    let frames = (total_s * sample_rate as f32) as usize;
    let mut pcm = Vec::with_capacity(frames);
    for i in 0..frames {
        let t = i as f32 / sample_rate as f32;
        let mut sample = 0.0f32;
        for (freq, start, decay) in notes {
            if t >= start {
                let lt = t - start;
                let attack = (lt / 0.004).min(1.0);
                let env = attack * (-lt / decay * 3.5).exp();
                sample += env * ((2.0 * std::f32::consts::PI * freq * lt).sin() * 0.7
                    + (2.0 * std::f32::consts::PI * freq * 2.0 * lt).sin() * 0.18);
            }
        }
        pcm.push((sample * 0.42).clamp(-1.0, 1.0));
    }
    // Fade the last 30 ms to zero to avoid a click.
    let fade = ((sample_rate as f32 * 0.03) as usize).min(pcm.len());
    let fade_start = pcm.len() - fade;
    for (i, v) in pcm[fade_start..].iter_mut().enumerate() {
        let gain = 1.0 - (i as f32 / fade as f32);
        *v *= gain.clamp(0.0, 1.0);
    }

    let data_len = (pcm.len() * 2) as u32;
    let mut wav = Vec::with_capacity(44 + data_len as usize);
    wav.extend_from_slice(b"RIFF");
    wav.extend_from_slice(&(36 + data_len).to_le_bytes());
    wav.extend_from_slice(b"WAVE");
    wav.extend_from_slice(b"fmt ");
    wav.extend_from_slice(&16u32.to_le_bytes());
    wav.extend_from_slice(&1u16.to_le_bytes()); // PCM
    wav.extend_from_slice(&1u16.to_le_bytes()); // mono
    wav.extend_from_slice(&sample_rate.to_le_bytes());
    wav.extend_from_slice(&(sample_rate * 2).to_le_bytes());
    wav.extend_from_slice(&2u16.to_le_bytes());
    wav.extend_from_slice(&16u16.to_le_bytes());
    wav.extend_from_slice(b"data");
    wav.extend_from_slice(&data_len.to_le_bytes());
    for s in pcm {
        wav.extend_from_slice(&((s * i16::MAX as f32) as i16).to_le_bytes());
    }
    wav
}

/// Writes the chime next to the app's data files (once) and returns its path.
pub fn ensure_chime_file(dir: &Path) -> Result<std::path::PathBuf, String> {
    std::fs::create_dir_all(dir).map_err(|e| format!("Couldn't create app data folder: {e}"))?;
    let path = dir.join("clip-saved.wav");
    if !path.is_file() {
        std::fs::write(&path, synth_chime_wav()).map_err(|e| format!("Couldn't write chime file: {e}"))?;
    }
    Ok(path)
}

/// Plays a WAV file asynchronously (non-blocking, does not steal focus).
#[cfg(windows)]
pub fn play_wav_file(path: &Path) -> Result<(), String> {
    use windows::Win32::Media::Audio::{PlaySoundW, SND_ASYNC, SND_FILENAME, SND_NODEFAULT};
    use windows::core::PCWSTR;

    let mut wide: Vec<u16> = path.as_os_str().to_string_lossy().encode_utf16().collect();
    wide.push(0);
    let ok = unsafe { PlaySoundW(PCWSTR(wide.as_ptr()), None, SND_FILENAME | SND_ASYNC | SND_NODEFAULT) };
    if ok.as_bool() {
        Ok(())
    } else {
        Err("Couldn't play the notification sound.".into())
    }
}

#[cfg(not(windows))]
pub fn play_wav_file(_path: &Path) -> Result<(), String> {
    Err("Only supported on Windows.".into())
}

/// Plays the built-in clip chime stored in `dir`.
pub fn play_clip_chime(dir: &Path) -> Result<(), String> {
    let path = ensure_chime_file(dir)?;
    play_wav_file(&path)
}

/// Stops any chime currently playing.
#[cfg(windows)]
pub fn stop_sound() {
    use windows::Win32::Media::Audio::PlaySoundW;
    unsafe {
        let _ = PlaySoundW(windows::core::PCWSTR::null(), None, Default::default());
    }
}

/// Returns the current process working-set size in bytes (best effort).
#[cfg(windows)]
pub fn process_memory_bytes() -> u64 {
    use windows::Win32::System::ProcessStatus::{GetProcessMemoryInfo, PROCESS_MEMORY_COUNTERS};
    use windows::Win32::System::Threading::GetCurrentProcess;
    unsafe {
        let mut pmc = PROCESS_MEMORY_COUNTERS::default();
        let cb = std::mem::size_of::<PROCESS_MEMORY_COUNTERS>() as u32;
        if GetProcessMemoryInfo(GetCurrentProcess(), &mut pmc, cb).is_ok() {
            return pmc.WorkingSetSize as u64;
        }
    }
    0
}

#[cfg(not(windows))]
pub fn process_memory_bytes() -> u64 {
    0
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn chime_wav_has_valid_header() {
        let wav = synth_chime_wav();
        assert_eq!(&wav[0..4], b"RIFF");
        assert_eq!(&wav[8..12], b"WAVE");
        assert_eq!(u32::from_le_bytes(wav[4..8].try_into().unwrap()) as usize, wav.len() - 8);
        assert_eq!(&wav[36..40], b"data");
        assert!(wav.len() > 40_000);
        // Not silent.
        let peak = wav[44..].chunks_exact(2).map(|c| i16::from_le_bytes([c[0], c[1]]).unsigned_abs()).max().unwrap_or(0);
        assert!(peak > 8_000, "peak {peak}");
        // Ends on a zero sample (fade-out).
        let last = i16::from_le_bytes([wav[wav.len() - 2], wav[wav.len() - 1]]);
        assert!(last.abs() < 64, "last sample {last}");
    }

    #[test]
    fn ensure_chime_file_writes_once() {
        let dir = tempfile::tempdir().unwrap();
        let p = ensure_chime_file(dir.path()).unwrap();
        assert_eq!(p.file_name().unwrap(), "clip-saved.wav");
        let len = std::fs::metadata(&p).unwrap().len();
        let p2 = ensure_chime_file(dir.path()).unwrap();
        assert_eq!(std::fs::metadata(&p2).unwrap().len(), len);
    }
}
