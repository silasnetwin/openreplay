//! WASAPI audio capture (system loopback and microphone) in shared mode.
//!
//! Each audio source uses the Windows audio engine's mix format, converts to
//! interleaved stereo `f32` and pushes 48 kHz-ish PCM chunks to the audio
//! encoder worker. When nothing is playing, loopback delivers no packets at
//! all — the capture loop therefore pads silence up to the wall clock so the
//! audio track always stays in sync with the video track.

use std::sync::Arc;
use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::time::{Duration, Instant};

use crossbeam_channel::Sender;
use serde::Serialize;
use windows::Win32::Devices::FunctionDiscovery::PKEY_Device_FriendlyName;
use windows::Win32::Foundation::PROPERTYKEY;
use windows::Win32::Media::Audio::{
    AUDCLNT_BUFFERFLAGS_SILENT, AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK, DEVICE_STATE_ACTIVE, eCapture,
    eConsole, eRender, IAudioCaptureClient, IAudioClient, IMMDevice, IMMDeviceEnumerator, MMDeviceEnumerator,
    WAVEFORMATEX, WAVEFORMATEXTENSIBLE,
};
use windows::Win32::System::Com::StructuredStorage::{PROPVARIANT, PropVariantClear, PropVariantToStringAlloc};
use windows::Win32::System::Com::{
    CLSCTX_ALL, COINIT_MULTITHREADED, CoCreateInstance, CoInitializeEx, CoTaskMemFree, CoUninitialize, STGM_READ,
};
use windows::core::{GUID, PWSTR};

const WAVE_FORMAT_PCM: u16 = 1;
const WAVE_FORMAT_IEEE_FLOAT: u16 = 3;
const WAVE_FORMAT_EXTENSIBLE: u16 = 0xFFFE;
const SUBTYPE_IEEE_FLOAT: GUID = GUID::from_u128(0x0000_0003_0000_0010_8000_00aa_00389b71);
const SUBTYPE_PCM: GUID = GUID::from_u128(0x0000_0001_0000_0010_8000_00aa_00389b71);

/// Microphone descriptor for the settings UI.
#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AudioDeviceInfo {
    pub id: String,
    pub name: String,
    pub is_default: bool,
}

/// Info sent to the engine once an audio capture stream is running.
#[derive(Debug, Clone)]
pub struct AudioReadyInfo {
    pub sample_rate: u32,
    pub label: String,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum SampleKind {
    F32,
    I16,
    I24,
    I32,
}

#[derive(Debug, Clone)]
struct MixInfo {
    rate: u32,
    channels: u16,
    block_align: u16,
    bytes_per_sample: u16,
    kind: SampleKind,
}

struct ComGuard;

impl ComGuard {
    fn init() -> Result<Self, String> {
        unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) }
            .ok()
            .map_err(|e| format!("Failed to initialize COM for audio capture: {e}"))?;
        Ok(Self)
    }
}

impl Drop for ComGuard {
    fn drop(&mut self) {
        unsafe { CoUninitialize() };
    }
}

fn wide_ptr_to_string(ptr: PWSTR) -> String {
    if ptr.is_null() {
        return String::new();
    }
    let s = unsafe { ptr.to_string() }.unwrap_or_default();
    unsafe { CoTaskMemFree(Some(ptr.0 as *const core::ffi::c_void)) };
    s
}

fn enumerator() -> Result<IMMDeviceEnumerator, String> {
    unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL) }
        .map_err(|e| format!("Windows audio service is not available: {e}"))
}

fn device_id(device: &IMMDevice) -> String {
    match unsafe { device.GetId() } {
        Ok(p) => wide_ptr_to_string(p),
        Err(_) => String::new(),
    }
}

fn friendly_name(device: &IMMDevice) -> Option<String> {
    unsafe {
        let store = device.OpenPropertyStore(STGM_READ).ok()?;
        let key: PROPERTYKEY = PKEY_Device_FriendlyName;
        let mut value: PROPVARIANT = store.GetValue(&key).ok()?;
        let name = PropVariantToStringAlloc(&value).ok().map(wide_ptr_to_string);
        let _ = PropVariantClear(&mut value);
        name.filter(|n| !n.trim().is_empty())
    }
}

/// Lists active microphone (capture) devices.
#[must_use]
pub fn list_microphones() -> Vec<AudioDeviceInfo> {
    let Ok(_com) = ComGuard::init() else {
        return Vec::new();
    };
    let Ok(en) = enumerator() else {
        return Vec::new();
    };
    let default_id = unsafe { en.GetDefaultAudioEndpoint(eCapture, eConsole) }.ok().map(|d| device_id(&d)).unwrap_or_default();
    let Ok(collection) = (unsafe { en.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE) }) else {
        return Vec::new();
    };
    let count = unsafe { collection.GetCount() }.unwrap_or(0);
    let mut out = Vec::with_capacity(count as usize);
    for i in 0..count {
        let Ok(device) = (unsafe { collection.Item(i) }) else { continue };
        let id = device_id(&device);
        let name = friendly_name(&device).unwrap_or_else(|| format!("Microphone {}", i + 1));
        let is_default = !default_id.is_empty() && id == default_id;
        out.push(AudioDeviceInfo { id, name, is_default });
    }
    out
}

fn pick_device(en: &IMMDeviceEnumerator, loopback: bool, device_id_filter: Option<&str>) -> Result<IMMDevice, String> {
    if loopback {
        return unsafe { en.GetDefaultAudioEndpoint(eRender, eConsole) }
            .map_err(|e| format!("No audio output device for system audio capture: {e}"));
    }
    if let Some(wanted) = device_id_filter.filter(|s| !s.is_empty()) {
        if let Ok(collection) = unsafe { en.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE) } {
            let count = unsafe { collection.GetCount() }.unwrap_or(0);
            for i in 0..count {
                if let Ok(device) = unsafe { collection.Item(i) } {
                    if device_id(&device) == wanted {
                        return Ok(device);
                    }
                }
            }
        }
    }
    unsafe { en.GetDefaultAudioEndpoint(eCapture, eConsole) }
        .map_err(|_| "No microphone was found. Connect a microphone or disable microphone capture.".to_string())
}

fn parse_mix_format(fmt: &WAVEFORMATEX, ext: Option<&WAVEFORMATEXTENSIBLE>) -> Result<MixInfo, String> {
    // WAVEFORMATEX is a packed struct; copy fields into locals before use.
    let format_tag = fmt.wFormatTag;
    let bits = fmt.wBitsPerSample;
    let n_channels = fmt.nChannels;
    let sample_rate = fmt.nSamplesPerSec;
    let block_align = fmt.nBlockAlign;
    let bytes_per_sample = bits / 8;
    let kind = if format_tag == WAVE_FORMAT_EXTENSIBLE {
        let sub = ext.ok_or_else(|| "Invalid extensible audio format".to_string())?.SubFormat;
        if sub == SUBTYPE_IEEE_FLOAT {
            SampleKind::F32
        } else if sub == SUBTYPE_PCM {
            pcm_kind(bits)?
        } else {
            return Err("Unsupported audio sub-format reported by the audio device.".into());
        }
    } else if format_tag == WAVE_FORMAT_IEEE_FLOAT {
        SampleKind::F32
    } else if format_tag == WAVE_FORMAT_PCM {
        pcm_kind(bits)?
    } else {
        return Err(format!("Unsupported audio sample format (tag 0x{format_tag:04x})."));
    };
    if n_channels == 0 || sample_rate == 0 || block_align == 0 {
        return Err("Audio device reported an invalid mix format.".into());
    }
    Ok(MixInfo {
        rate: sample_rate,
        channels: n_channels,
        block_align,
        bytes_per_sample,
        kind,
    })
}

fn pcm_kind(bits: u16) -> Result<SampleKind, String> {
    match bits {
        16 => Ok(SampleKind::I16),
        24 => Ok(SampleKind::I24),
        32 => Ok(SampleKind::I32),
        other => Err(format!("Unsupported PCM bit depth: {other} bits.")),
    }
}

struct OpenStream {
    client: IAudioClient,
    capture: IAudioCaptureClient,
    info: MixInfo,
    label: String,
}

fn open_stream(loopback: bool, device_id_filter: Option<&str>) -> Result<OpenStream, String> {
    let en = enumerator()?;
    let device = pick_device(&en, loopback, device_id_filter)?;
    let label = friendly_name(&device).unwrap_or_else(|| if loopback { "System audio".into() } else { "Microphone".into() });
    let client: IAudioClient = unsafe { device.Activate(CLSCTX_ALL, None) }
        .map_err(|e| format!("Failed to activate the audio device: {e}"))?;

    let mix_ptr = unsafe { client.GetMixFormat() }.map_err(|e| format!("Failed to read the audio mix format: {e}"))?;
    if mix_ptr.is_null() {
        return Err("Audio device returned an empty mix format.".into());
    }
    // SAFETY: GetMixFormat returns a CoTaskMem-allocated WAVEFORMATEX; when the
    // tag is WAVE_FORMAT_EXTENSIBLE the allocation is a WAVEFORMATEXTENSIBLE.
    // Initialize() must be called before the format memory is released.
    let info = unsafe {
        let base = *mix_ptr;
        let ext = if base.wFormatTag == WAVE_FORMAT_EXTENSIBLE {
            Some(&*(mix_ptr as *const WAVEFORMATEXTENSIBLE))
        } else {
            None
        };
        parse_mix_format(&base, ext)?
    };
    let _ = &info;

    let flags = if loopback { AUDCLNT_STREAMFLAGS_LOOPBACK } else { 0 };
    // 200 ms buffer for loopback, 100 ms for microphones (100 ns units).
    let buffer_duration: i64 = if loopback { 2_000_000 } else { 1_000_000 };
    let init_result = unsafe { client.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, buffer_duration, 0, mix_ptr, None) };
    unsafe { CoTaskMemFree(Some(mix_ptr as *const core::ffi::c_void)) };
    init_result.map_err(|e| {
        format!(
            "Failed to initialize {} audio capture: {e}",
            if loopback { "system" } else { "microphone" }
        )
    })?;
    let capture: IAudioCaptureClient = unsafe { client.GetService() }.map_err(|e| format!("Failed to get audio capture client: {e}"))?;
    unsafe { client.Start() }.map_err(|e| format!("Failed to start audio capture: {e}"))?;
    Ok(OpenStream { client, capture, info, label })
}

/// Converts one WASAPI packet to interleaved stereo f32 (applying gain).
fn convert_samples(data: &[u8], frames: u32, info: &MixInfo, silent: bool, gain: f32, out: &mut Vec<f32>) {
    out.clear();
    let frames = frames as usize;
    out.reserve(frames * 2);
    if silent || data.is_empty() {
        out.resize(frames * 2, 0.0);
        return;
    }
    let bps = info.bytes_per_sample as usize;
    let stride = info.block_align as usize;
    let channels = info.channels as usize;
    let read = |frame: usize, ch: usize| -> f32 {
        let ch = ch.min(channels.saturating_sub(1));
        let off = frame * stride + ch * bps;
        let Some(s) = data.get(off..off + bps) else { return 0.0 };
        match info.kind {
            SampleKind::F32 if bps == 4 => f32::from_le_bytes([s[0], s[1], s[2], s[3]]),
            SampleKind::I16 if bps == 2 => f32::from(i16::from_le_bytes([s[0], s[1]])) / 32_768.0,
            SampleKind::I24 if bps == 3 => {
                let v = i32::from(s[0]) | (i32::from(s[1]) << 8) | (i32::from(s[2] as i8) << 16);
                v as f32 / 8_388_608.0
            }
            SampleKind::I32 if bps == 4 => i32::from_le_bytes([s[0], s[1], s[2], s[3]]) as f32 / 2_147_483_648.0,
            _ => 0.0,
        }
    };
    for f in 0..frames {
        let (l, r) = if channels <= 1 {
            let v = read(f, 0);
            (v, v)
        } else {
            (read(f, 0), read(f, 1))
        };
        out.push((l * gain).clamp(-1.0, 1.0));
        out.push((r * gain).clamp(-1.0, 1.0));
    }
}

fn send_silence(tx: &Sender<Vec<f32>>, frames: usize, rate: u32, written: &mut u64) {
    let chunk = (rate as usize / 5).max(480); // at most 200 ms per message
    let mut left = frames;
    while left > 0 {
        let n = left.min(chunk);
        let silence = vec![0.0f32; n * 2];
        if tx.send(silence).is_err() {
            return;
        }
        *written += n as u64;
        left -= n;
    }
}

/// Request for an audio capture thread.
pub struct AudioCaptureRequest {
    /// `true` = system audio loopback (render endpoint), `false` = microphone.
    pub loopback: bool,
    pub device_id: Option<String>,
    /// Microphone gain as `f32` bits; read continuously so the settings
    /// slider applies live without restarting the stream.
    pub gain_bits: Arc<AtomicU32>,
    pub stop: Arc<AtomicBool>,
    pub chunks_tx: Sender<Vec<f32>>,
    pub ready_tx: std::sync::mpsc::SyncSender<Result<AudioReadyInfo, String>>,
}

fn audio_capture_main(req: AudioCaptureRequest) {
    let AudioCaptureRequest { loopback, device_id, gain_bits, stop, chunks_tx, ready_tx } = req;
    let com = match ComGuard::init() {
        Ok(c) => c,
        Err(e) => {
            let _ = ready_tx.try_send(Err(e));
            return;
        }
    };
    let stream = match open_stream(loopback, device_id.as_deref()) {
        Ok(s) => s,
        Err(e) => {
            let _ = ready_tx.try_send(Err(e));
            return;
        }
    };
    let OpenStream { client, capture, info, label } = stream;
    let rate = info.rate;
    let _ = ready_tx.try_send(Ok(AudioReadyInfo { sample_rate: rate, label }));

    let start = Instant::now();
    let mut written_frames: u64 = 0;
    let mut scratch: Vec<f32> = Vec::with_capacity(4096 * 2);
    let silence_slack = u64::from(rate) / 20; // 50 ms tolerance
    let mut error: Option<String> = None;

    'outer: while !stop.load(Ordering::Relaxed) {
        let mut got_packet = false;
        loop {
            if stop.load(Ordering::Relaxed) {
                break 'outer;
            }
            let packet_frames = match unsafe { capture.GetNextPacketSize() } {
                Ok(n) => n,
                Err(e) => {
                    error = Some(format!("WASAPI ({}): {e}", if loopback { "system audio" } else { "microphone" }));
                    break 'outer;
                }
            };
            if packet_frames == 0 {
                break;
            }
            let mut data: *mut u8 = std::ptr::null_mut();
            let mut frames: u32 = 0;
            let mut flags: u32 = 0;
            if let Err(e) = unsafe { capture.GetBuffer(&mut data, &mut frames, &mut flags, None, None) } {
                error = Some(format!("WASAPI capture failed: {e}"));
                break 'outer;
            }
            if frames > 0 {
                let silent = flags & (AUDCLNT_BUFFERFLAGS_SILENT.0 as u32) != 0;
                let byte_len = frames as usize * info.block_align as usize;
                let bytes: &[u8] =
                    if silent || data.is_null() { &[] } else { unsafe { std::slice::from_raw_parts(data, byte_len) } };
                let gain = if loopback { 1.0 } else { f32::from_bits(gain_bits.load(Ordering::Relaxed)) };
                convert_samples(bytes, frames, &info, silent, gain, &mut scratch);
                if let Err(e) = unsafe { capture.ReleaseBuffer(frames) } {
                    error = Some(format!("WASAPI release failed: {e}"));
                    break 'outer;
                }
                // If playback/capture stalled for a while, pad silence up to
                // (wall clock - slack) so the track stays synced with video.
                let elapsed = (start.elapsed().as_secs_f64() * f64::from(rate)) as u64;
                let after = written_frames + u64::from(frames);
                if after + silence_slack < elapsed {
                    let gap = (elapsed - silence_slack - after) as usize;
                    let mut silence_written = 0u64;
                    send_silence(&chunks_tx, gap, rate, &mut silence_written);
                    written_frames += silence_written;
                }
                written_frames += u64::from(frames);
                if chunks_tx.send(scratch.clone()).is_err() {
                    break 'outer;
                }
                got_packet = true;
            } else {
                let _ = unsafe { capture.ReleaseBuffer(0) };
            }
        }

        if !got_packet {
            let elapsed = (start.elapsed().as_secs_f64() * f64::from(rate)) as u64;
            if elapsed > written_frames + silence_slack {
                let gap = (elapsed - written_frames) as usize;
                send_silence(&chunks_tx, gap, rate, &mut written_frames);
            }
        }
        std::thread::sleep(Duration::from_millis(10));
    }

    let _ = unsafe { client.Stop() };
    drop(capture);
    drop(client);
    drop(com);
    if let Some(err) = error {
        log::warn!("{err}");
    }
}

/// Starts an audio capture thread.
pub fn spawn_audio_capture(req: AudioCaptureRequest) -> std::thread::JoinHandle<()> {
    std::thread::Builder::new()
        .name("or-wasapi".into())
        .spawn(move || audio_capture_main(req))
        .expect("failed to spawn audio capture thread")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn converts_mono_float_to_stereo_with_gain() {
        let info = MixInfo { rate: 48_000, channels: 1, block_align: 4, bytes_per_sample: 4, kind: SampleKind::F32 };
        let mut raw = Vec::new();
        for v in [0.5f32, -0.25] {
            raw.extend_from_slice(&v.to_le_bytes());
        }
        let mut out = Vec::new();
        convert_samples(&raw, 2, &info, false, 0.5, &mut out);
        assert_eq!(out, vec![0.25, 0.25, -0.125, -0.125]);
    }

    #[test]
    fn converts_stereo_i16_and_clamps() {
        let info = MixInfo { rate: 48_000, channels: 2, block_align: 4, bytes_per_sample: 2, kind: SampleKind::I16 };
        let mut raw = Vec::new();
        for v in [i16::MAX, i16::MIN, 16384, -16384] {
            raw.extend_from_slice(&v.to_le_bytes());
        }
        let mut out = Vec::new();
        convert_samples(&raw, 2, &info, false, 2.0, &mut out);
        assert_eq!(out.len(), 4);
        assert_eq!(out[0], 1.0);
        assert_eq!(out[1], -1.0);
        assert!((out[2] - 1.0).abs() < 1e-3);
        assert!((out[3] + 1.0).abs() < 1e-3);
    }

    #[test]
    fn converts_24bit_and_silent_flags() {
        let info = MixInfo { rate: 44_100, channels: 2, block_align: 6, bytes_per_sample: 3, kind: SampleKind::I24 };
        // +0.5 = 0x400000, -0.5 = 0xC00000 (two's complement 24-bit)
        let raw = [0x00, 0x00, 0x40, 0x00, 0x00, 0xC0];
        let mut out = Vec::new();
        convert_samples(&raw, 1, &info, false, 1.0, &mut out);
        assert!((out[0] - 0.5).abs() < 1e-6);
        assert!((out[1] + 0.5).abs() < 1e-6);

        let mut silent = Vec::new();
        convert_samples(&raw, 3, &info, true, 1.0, &mut silent);
        assert_eq!(silent, vec![0.0; 6]);
    }

    #[test]
    fn silence_sender_chunks_long_gaps() {
        let (tx, rx) = crossbeam_channel::unbounded();
        let mut written = 0u64;
        send_silence(&tx, 48_000, 48_000, &mut written);
        drop(tx);
        let chunks: Vec<Vec<f32>> = rx.iter().collect();
        assert_eq!(written, 48_000);
        assert_eq!(chunks.len(), 5); // 200 ms per chunk
        assert!(chunks.iter().all(|c| c.iter().all(|v| *v == 0.0)));
        assert_eq!(chunks.iter().map(|c| c.len() / 2).sum::<usize>(), 48_000);
    }
}
