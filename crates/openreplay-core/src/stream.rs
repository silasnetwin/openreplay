//! Thread-safe per-stream ring buffer with init-segment tracking and stats.

use std::sync::atomic::{AtomicU64, Ordering};

use parking_lot::Mutex;
use serde::{Deserialize, Serialize};

use crate::mp4::{DemuxedFragment, InitSegment};
use crate::ring::{EncodedFragment, FragmentRing};

/// Logical media track inside a clip.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum TrackKind {
    Video,
    SystemAudio,
    Microphone,
}

impl TrackKind {
    #[must_use]
    pub const fn label(self) -> &'static str {
        match self {
            Self::Video => "Video",
            Self::SystemAudio => "System audio",
            Self::Microphone => "Microphone",
        }
    }

    #[must_use]
    pub const fn track_id(self) -> u32 {
        match self {
            Self::Video => crate::mp4::TRACK_VIDEO,
            Self::SystemAudio => crate::mp4::TRACK_SYSTEM_AUDIO,
            Self::Microphone => crate::mp4::TRACK_MICROPHONE,
        }
    }
}

struct StreamInner {
    init: Option<InitSegment>,
    ring: FragmentRing,
    fragments_total: u64,
}

/// Holds the init segment and the circular fragment buffer of one stream.
/// Lock hold times are microseconds: encoders only push fragments and clip
/// saves only clone `Arc` handles.
pub struct StreamBuffer {
    pub kind: TrackKind,
    pub track_id: u32,
    inner: Mutex<StreamInner>,
    fps_milli: AtomicU64,
}

impl StreamBuffer {
    #[must_use]
    pub fn new(kind: TrackKind, capacity_ms: u64, max_bytes: usize, require_keyframes: bool) -> Self {
        Self {
            kind,
            track_id: kind.track_id(),
            inner: Mutex::new(StreamInner {
                init: None,
                ring: FragmentRing::new(capacity_ms, max_bytes).requiring_keyframes(require_keyframes),
                fragments_total: 0,
            }),
            fps_milli: AtomicU64::new(0),
        }
    }

    /// Replaces the init segment (idempotent for identical segments).
    pub fn set_init(&self, init: InitSegment) {
        let mut inner = self.inner.lock();
        inner.init = Some(init);
    }

    /// Appends a fragment produced by the demuxer.
    pub fn push(&self, frag: DemuxedFragment) {
        let mut inner = self.inner.lock();
        let kept = inner.ring.push(EncodedFragment {
            data: frag.data,
            start_ms: frag.start_ms,
            end_ms: frag.end_ms,
            keyframe: frag.keyframe,
            track_id: frag.track_id,
            sequence: frag.sequence,
        });
        if kept {
            inner.fragments_total += 1;
        }
    }

    /// Updates the paced frame rate (video only), stored in milli-fps.
    pub fn set_fps_milli(&self, fps_milli: u64) {
        self.fps_milli.store(fps_milli, Ordering::Relaxed);
    }

    #[must_use]
    pub fn fps(&self) -> f32 {
        self.fps_milli.load(Ordering::Relaxed) as f32 / 1000.0
    }

    /// Cheap snapshot for clip saves: clones init + `Arc` fragment handles only.
    #[must_use]
    pub fn snapshot(&self) -> (Option<InitSegment>, Vec<EncodedFragment>) {
        let inner = self.inner.lock();
        (inner.init.clone(), inner.ring.snapshot())
    }

    #[must_use]
    pub fn span_ms(&self) -> u64 {
        self.inner.lock().ring.span_ms()
    }

    #[must_use]
    pub fn bytes(&self) -> usize {
        self.inner.lock().ring.bytes()
    }

    #[must_use]
    pub fn fragment_count(&self) -> usize {
        self.inner.lock().ring.len()
    }

    #[must_use]
    pub fn fragments_pushed_total(&self) -> u64 {
        self.inner.lock().fragments_total
    }

    #[must_use]
    pub fn latest_end_ms(&self) -> u64 {
        self.inner.lock().ring.latest_end_ms()
    }

    #[must_use]
    pub fn has_init(&self) -> bool {
        self.inner.lock().init.is_some()
    }

    /// Adjusts ring limits at runtime.
    pub fn set_limits(&self, capacity_ms: u64, max_bytes: usize) {
        self.inner.lock().ring.set_limits(capacity_ms, max_bytes);
    }
}
