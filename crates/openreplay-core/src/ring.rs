//! GOP-aligned circular buffer for encoded media fragments.
//!
//! The replay buffer never writes encoded data to disk while buffering. Encoded
//! fragments (one fragment == one GOP for video, one or more frames for audio)
//! are kept in memory as reference-counted byte slices, so taking a snapshot for
//! a clip save is O(number of fragments) and does not copy the payload.
//!
//! Eviction happens from the oldest fragment and is bounded by both a time
//! window and a hard byte budget. At least the newest fragment is always kept,
//! even if a single GOP exceeds the configured budget.

use std::collections::VecDeque;
use std::sync::Arc;

/// One muxed-ready media fragment produced by an encoder.
#[derive(Debug, Clone)]
pub struct EncodedFragment {
    /// Fragment bytes (a complete `moof` + `mdat` pair).
    pub data: Arc<[u8]>,
    /// Presentation start of the fragment on its stream timeline, in ms.
    pub start_ms: u64,
    /// Presentation end of the fragment on its stream timeline, in ms.
    pub end_ms: u64,
    /// Whether the fragment starts with a sync sample (keyframe).
    pub keyframe: bool,
    /// Global track ID this fragment belongs to (1 = video, 2 = system audio, 3 = microphone).
    pub track_id: u32,
    /// Monotonic fragment number within the stream.
    pub sequence: u64,
}

impl EncodedFragment {
    #[must_use]
    pub fn duration_ms(&self) -> u64 {
        self.end_ms.saturating_sub(self.start_ms)
    }
}

/// Fixed-budget ring of encoded fragments.
#[derive(Debug)]
pub struct FragmentRing {
    fragments: VecDeque<EncodedFragment>,
    capacity_ms: u64,
    max_bytes: usize,
    total_bytes: usize,
    latest_end_ms: u64,
    require_keyframes: bool,
}

impl FragmentRing {
    #[must_use]
    pub fn new(capacity_ms: u64, max_bytes: usize) -> Self {
        Self {
            fragments: VecDeque::new(),
            capacity_ms: capacity_ms.max(1_000),
            max_bytes: max_bytes.max(1),
            total_bytes: 0,
            latest_end_ms: 0,
            require_keyframes: false,
        }
    }

    /// When enabled, fragments that do not start with a keyframe are discarded
    /// until the first keyframe arrives. Video streams use this so the buffer
    /// always begins on a decodable GOP boundary.
    #[must_use]
    pub fn requiring_keyframes(mut self, require: bool) -> Self {
        self.require_keyframes = require;
        self
    }

    pub fn set_limits(&mut self, capacity_ms: u64, max_bytes: usize) {
        self.capacity_ms = capacity_ms.max(1_000);
        self.max_bytes = max_bytes.max(1);
        self.evict();
    }

    /// Adds a fragment, evicting expired data. Returns true when it was kept.
    pub fn push(&mut self, fragment: EncodedFragment) -> bool {
        if self.require_keyframes && self.fragments.is_empty() && !fragment.keyframe {
            return false;
        }

        self.latest_end_ms = self.latest_end_ms.max(fragment.end_ms).max(fragment.start_ms);
        self.total_bytes = self.total_bytes.saturating_add(fragment.data.len());
        self.fragments.push_back(fragment);
        self.evict();
        true
    }

    fn evict(&mut self) {
        while self.fragments.len() > 1 {
            let front = self.fragments.front().expect("checked len");
            let span_ms = self.latest_end_ms.saturating_sub(front.start_ms);
            let over_time = span_ms > self.capacity_ms;
            let over_bytes = self.total_bytes > self.max_bytes;
            if !over_time && !over_bytes {
                break;
            }
            if let Some(removed) = self.fragments.pop_front() {
                self.total_bytes = self.total_bytes.saturating_sub(removed.data.len());
            }
        }
    }

    /// Cheap snapshot: fragments are `Arc`ed, payloads are not copied.
    #[must_use]
    pub fn snapshot(&self) -> Vec<EncodedFragment> {
        self.fragments.iter().cloned().collect()
    }

    /// Removes and returns all buffered fragments.
    pub fn drain(&mut self) -> Vec<EncodedFragment> {
        self.total_bytes = 0;
        self.fragments.drain(..).collect()
    }

    #[must_use]
    pub fn span_ms(&self) -> u64 {
        match (self.fragments.front(), self.fragments.back()) {
            (Some(first), Some(last)) => last.end_ms.saturating_sub(first.start_ms),
            _ => 0,
        }
    }

    #[must_use]
    pub fn bytes(&self) -> usize {
        self.total_bytes
    }

    #[must_use]
    pub fn len(&self) -> usize {
        self.fragments.len()
    }

    #[must_use]
    pub fn is_empty(&self) -> bool {
        self.fragments.is_empty()
    }

    #[must_use]
    pub fn latest_end_ms(&self) -> u64 {
        self.latest_end_ms
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn frag(start_ms: u64, end_ms: u64, size: usize, keyframe: bool) -> EncodedFragment {
        EncodedFragment {
            data: Arc::from(vec![0u8; size]),
            start_ms,
            end_ms,
            keyframe,
            track_id: 1,
            sequence: start_ms,
        }
    }

    #[test]
    fn evicts_by_time_window() {
        let mut ring = FragmentRing::new(10_000, usize::MAX);
        for i in 0..10 {
            ring.push(frag(i * 1_000, (i + 1) * 1_000, 10, true));
        }
        assert!(ring.span_ms() <= 10_000);
        assert_eq!(ring.len(), 10);
        ring.push(frag(10_000, 11_000, 10, true));
        assert!(ring.span_ms() <= 10_000);
        assert_eq!(ring.len(), 10);
        assert_eq!(ring.snapshot().last().unwrap().end_ms, 11_000);
    }

    #[test]
    fn evicts_by_byte_budget() {
        let mut ring = FragmentRing::new(u64::MAX / 2, 250);
        for i in 0..10 {
            ring.push(frag(i * 100, (i + 1) * 100, 100, true));
        }
        assert!(ring.bytes() <= 250);
        assert_eq!(ring.len(), 2);
    }

    #[test]
    fn always_keeps_newest_fragment() {
        let mut ring = FragmentRing::new(1_000, 10);
        ring.push(frag(0, 5_000, 1_000, true));
        assert_eq!(ring.len(), 1);
        assert_eq!(ring.bytes(), 1_000);
    }

    #[test]
    fn waits_for_first_keyframe() {
        let mut ring = FragmentRing::new(10_000, usize::MAX).requiring_keyframes(true);
        assert!(!ring.push(frag(0, 100, 10, false)));
        assert!(ring.is_empty());
        assert!(ring.push(frag(100, 200, 10, true)));
        assert!(ring.push(frag(200, 300, 10, false)));
        assert_eq!(ring.len(), 2);
    }

    #[test]
    fn snapshot_is_ordered_and_non_destructive() {
        let mut ring = FragmentRing::new(10_000, usize::MAX);
        for i in 0..5 {
            ring.push(frag(i * 100, (i + 1) * 100, 5, true));
        }
        let snap = ring.snapshot();
        assert_eq!(snap.len(), 5);
        assert!(snap.windows(2).all(|w| w[0].start_ms <= w[1].start_ms));
        assert_eq!(ring.len(), 5);
    }

    #[test]
    fn shrinking_limits_evicts_immediately() {
        let mut ring = FragmentRing::new(60_000, usize::MAX);
        for i in 0..60 {
            ring.push(frag(i * 1_000, (i + 1) * 1_000, 10, true));
        }
        ring.set_limits(15_000, usize::MAX);
        assert!(ring.span_ms() <= 15_000);
    }
}
