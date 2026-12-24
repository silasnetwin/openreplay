//! Fragmented MP4 (ISO BMFF) utilities.
//!
//! Each encoder pipeline (video, system audio, microphone) is a small FFmpeg
//! process that writes fragmented MP4 to stdout:
//!
//! ```text
//! ftyp moov (moof mdat)* [mfra]
//! ```
//!
//! [`Fmp4Demuxer`] turns that byte stream into GOP-sized fragments that can be
//! stored in the ring buffer. When saving a clip, the init segments of all
//! active streams are merged into one `moov` (track IDs are reassigned so the
//! video is always track 1, system audio track 2 and microphone track 3) and
//! the fragments are interleaved by presentation time. No transcoding or
//! re-muxing with external tools is required to save a clip.

use std::fs::File;
use std::io::{BufWriter, Read, Seek, SeekFrom, Write};
use std::path::Path;
use std::sync::Arc;

use thiserror::Error;

use crate::ring::EncodedFragment;

/// Global track IDs used inside saved clips.
pub const TRACK_VIDEO: u32 = 1;
pub const TRACK_SYSTEM_AUDIO: u32 = 2;
pub const TRACK_MICROPHONE: u32 = 3;

/// Guard against corrupt box sizes when streaming from a pipe.
const MAX_BOX_SIZE: usize = 512 * 1024 * 1024;

#[derive(Debug, Error)]
pub enum Mp4Error {
    #[error("malformed MP4 structure: {0}")]
    Malformed(String),
    #[error("MP4 I/O error: {0}")]
    Io(#[from] std::io::Error),
}

fn be_u32(b: &[u8], off: usize) -> Option<u32> {
    Some(u32::from_be_bytes(b.get(off..off + 4)?.try_into().ok()?))
}

fn be_u64(b: &[u8], off: usize) -> Option<u64> {
    Some(u64::from_be_bytes(b.get(off..off + 8)?.try_into().ok()?))
}

fn put_u32(b: &mut [u8], off: usize, v: u32) -> Result<(), Mp4Error> {
    let slot = b
        .get_mut(off..off + 4)
        .ok_or_else(|| Mp4Error::Malformed("write past box end".into()))?;
    slot.copy_from_slice(&v.to_be_bytes());
    Ok(())
}

/// A borrowed top-level (or child) box.
#[derive(Debug, Clone, Copy)]
pub struct BoxRef<'a> {
    pub typ: [u8; 4],
    pub header_len: usize,
    /// Complete box bytes (header + payload).
    pub raw: &'a [u8],
}

impl<'a> BoxRef<'a> {
    #[must_use]
    pub fn payload(&self) -> &'a [u8] {
        &self.raw[self.header_len..]
    }

    #[must_use]
    pub fn is(&self, typ: &[u8; 4]) -> bool {
        &self.typ == typ
    }
}

/// Parses a box header at the start of `data`. Returns `(header_len, total_size, type)`.
fn parse_box_header(data: &[u8]) -> Option<(usize, usize, [u8; 4])> {
    if data.len() < 8 {
        return None;
    }
    let size32 = be_u32(data, 0)?;
    let typ: [u8; 4] = data[4..8].try_into().ok()?;
    if size32 == 1 {
        let size64 = be_u64(data, 8)?;
        let size = usize::try_from(size64).ok()?;
        if size < 16 {
            return None;
        }
        Some((16, size, typ))
    } else if size32 == 0 {
        // "extends to end of data": only meaningful for a complete buffer.
        Some((8, data.len(), typ))
    } else {
        let size = size32 as usize;
        if size < 8 {
            return None;
        }
        Some((8, size, typ))
    }
}

/// Iterates over the boxes contained in `data`.
pub struct BoxIter<'a> {
    data: &'a [u8],
    pos: usize,
}

impl<'a> Iterator for BoxIter<'a> {
    type Item = BoxRef<'a>;

    fn next(&mut self) -> Option<Self::Item> {
        if self.pos + 8 > self.data.len() {
            return None;
        }
        let (header_len, size, typ) = parse_box_header(&self.data[self.pos..])?;
        if size < header_len || self.pos + size > self.data.len() {
            return None;
        }
        let raw = &self.data[self.pos..self.pos + size];
        self.pos += size;
        Some(BoxRef { typ, header_len, raw })
    }
}

/// Iterates the child boxes inside a container payload.
#[must_use]
pub fn children(data: &[u8]) -> BoxIter<'_> {
    BoxIter { data, pos: 0 }
}

/// Finds the first direct child with the given type.
fn find_child<'a>(data: &'a [u8], typ: &[u8; 4]) -> Option<BoxRef<'a>> {
    children(data).find(|b| b.is(typ))
}

/// One track described by an init segment (`moov`).
#[derive(Debug, Clone)]
pub struct InitTrack {
    pub track_id: u32,
    pub timescale: u32,
    pub handler: [u8; 4],
}

/// Parsed initialization segment (`ftyp` + `moov`) of a single-stream fMP4.
#[derive(Debug, Clone)]
pub struct InitSegment {
    pub ftyp: Vec<u8>,
    pub moov: Vec<u8>,
    pub tracks: Vec<InitTrack>,
}

impl InitSegment {
    /// Timescale of the (single) track in this init segment.
    #[must_use]
    pub fn timescale(&self) -> Option<u32> {
        self.tracks.first().map(|t| t.timescale)
    }
}

/// Parses `tkhd` and returns the track ID.
fn parse_tkhd(payload: &[u8]) -> Option<u32> {
    let version = *payload.first()?;
    let off = if version == 1 { 20 } else { 12 };
    be_u32(payload, off)
}

/// Parses `mdhd` and returns the media timescale.
fn parse_mdhd(payload: &[u8]) -> Option<u32> {
    let version = *payload.first()?;
    let off = if version == 1 { 20 } else { 12 };
    be_u32(payload, off)
}

/// Parses a `moov` payload into track descriptors.
fn parse_moov_tracks(moov_payload: &[u8]) -> Result<Vec<InitTrack>, Mp4Error> {
    let mut tracks = Vec::new();
    for trak in children(moov_payload).filter(|b| b.is(b"trak")) {
        let mut track_id = None;
        let mut timescale = None;
        let mut handler = *b"    ";
        for child in children(trak.payload()) {
            if child.is(b"tkhd") {
                track_id = parse_tkhd(child.payload());
            } else if child.is(b"mdia") {
                for mc in children(child.payload()) {
                    if mc.is(b"mdhd") {
                        timescale = parse_mdhd(mc.payload());
                    } else if mc.is(b"hdlr") {
                        if let Some(h) = mc.payload().get(8..12) {
                            handler.copy_from_slice(h);
                        }
                    }
                }
            }
        }
        tracks.push(InitTrack {
            track_id: track_id.ok_or_else(|| Mp4Error::Malformed("trak without tkhd".into()))?,
            timescale: timescale.ok_or_else(|| Mp4Error::Malformed("trak without mdhd".into()))?,
            handler,
        });
    }
    if tracks.is_empty() {
        return Err(Mp4Error::Malformed("moov without trak".into()));
    }
    Ok(tracks)
}

/// Builds an [`InitSegment`] from raw `ftyp` and `moov` boxes.
pub fn parse_init(ftyp: &[u8], moov: &[u8]) -> Result<InitSegment, Mp4Error> {
    let moov_box = children(moov)
        .find(|b| b.is(b"moov"))
        .ok_or_else(|| Mp4Error::Malformed("missing moov box".into()))?;
    let tracks = parse_moov_tracks(moov_box.payload())?;
    Ok(InitSegment {
        ftyp: if ftyp.is_empty() { make_ftyp() } else { ftyp.to_vec() },
        moov: moov_box.raw.to_vec(),
        tracks,
    })
}

/// Minimal `ftyp` used when the encoder did not provide one.
fn make_ftyp() -> Vec<u8> {
    let mut v = Vec::with_capacity(28);
    v.extend_from_slice(&28u32.to_be_bytes());
    v.extend_from_slice(b"ftyp");
    v.extend_from_slice(b"isom");
    v.extend_from_slice(&0x200u32.to_be_bytes());
    v.extend_from_slice(b"isomiso2mp41");
    debug_assert_eq!(v.len(), 28);
    v
}

/// Info parsed from the `traf` boxes of one `moof`.
#[derive(Debug, Clone)]
struct TrafInfo {
    base_decode_time: u64,
    total_duration: u64,
    sample_count: u32,
    keyframe: bool,
    has_default_base_is_moof: bool,
}

/// Parses `tfhd` payload and returns `(track_id, default_sample_duration, default_sample_flags, default_base_is_moof)`.
fn parse_tfhd(payload: &[u8]) -> Result<(u32, Option<u32>, Option<u32>, bool), Mp4Error> {
    let flags = be_u32(payload, 0).ok_or_else(|| Mp4Error::Malformed("tfhd too short".into()))? & 0x00ff_ffff;
    let track_id = be_u32(payload, 4).ok_or_else(|| Mp4Error::Malformed("tfhd without track id".into()))?;
    let mut off = 8usize;
    if flags & 0x01 != 0 {
        off += 8; // base_data_offset
    }
    if flags & 0x02 != 0 {
        off += 4; // sample_description_index
    }
    let mut default_duration = None;
    if flags & 0x08 != 0 {
        default_duration = be_u32(payload, off);
        off += 4;
    }
    if flags & 0x10 != 0 {
        off += 4; // default_sample_size
    }
    let mut default_flags = None;
    if flags & 0x20 != 0 {
        default_flags = be_u32(payload, off);
    }
    Ok((track_id, default_duration, default_flags, flags & 0x02_0000 != 0))
}

/// Sample flags `sample_is_non_sync_sample` bit.
const SAMPLE_FLAG_NON_SYNC: u32 = 0x0001_0000;

fn parse_traf(traf_payload: &[u8]) -> Result<TrafInfo, Mp4Error> {
    let tfhd = find_child(traf_payload, b"tfhd").ok_or_else(|| Mp4Error::Malformed("traf without tfhd".into()))?;
    let (_track_id, default_duration, default_flags, has_default_base_is_moof) = parse_tfhd(tfhd.payload())?;

    let mut base_decode_time = 0u64;
    if let Some(tfdt) = find_child(traf_payload, b"tfdt") {
        let p = tfdt.payload();
        let version = p.first().copied().unwrap_or(0);
        base_decode_time = if version == 1 {
            be_u64(p, 4).ok_or_else(|| Mp4Error::Malformed("tfdt too short".into()))?
        } else {
            u64::from(be_u32(p, 4).ok_or_else(|| Mp4Error::Malformed("tfdt too short".into()))?)
        };
    }

    let mut total_duration = 0u64;
    let mut sample_count = 0u32;
    let mut first_sample_flags: Option<u32> = None;

    for trun in children(traf_payload).filter(|b| b.is(b"trun")) {
        let p = trun.payload();
        let flags = be_u32(p, 0).ok_or_else(|| Mp4Error::Malformed("trun too short".into()))? & 0x00ff_ffff;
        let count = be_u32(p, 4).ok_or_else(|| Mp4Error::Malformed("trun without sample count".into()))?;
        let mut off = 8usize;
        if flags & 0x01 != 0 {
            off += 4; // data_offset
        }
        if flags & 0x04 != 0 {
            if first_sample_flags.is_none() {
                first_sample_flags = be_u32(p, off);
            }
            off += 4;
        }
        let has_duration = flags & 0x100 != 0;
        let has_size = flags & 0x200 != 0;
        let has_flags = flags & 0x400 != 0;
        let has_cto = flags & 0x800 != 0;
        let stride = 4 * (usize::from(has_duration) + usize::from(has_size) + usize::from(has_flags) + usize::from(has_cto));
        let needed = off + stride.saturating_mul(count as usize);
        if needed > p.len() {
            return Err(Mp4Error::Malformed("trun entries past box end".into()));
        }
        if has_duration {
            for i in 0..count as usize {
                total_duration += u64::from(be_u32(p, off + i * stride).unwrap_or(0));
            }
        } else {
            let fallback = u64::from(default_duration.unwrap_or(0));
            total_duration += fallback * u64::from(count);
        }
        if first_sample_flags.is_none() && has_flags {
            first_sample_flags = be_u32(p, off);
        }
        sample_count = sample_count.saturating_add(count);
    }

    // A fragment starts with a sync sample unless the first sample is explicitly non-sync.
    let keyframe_flags = first_sample_flags.or(default_flags);
    let keyframe = match keyframe_flags {
        Some(f) => f & SAMPLE_FLAG_NON_SYNC == 0,
        None => true,
    };

    Ok(TrafInfo { base_decode_time, total_duration, sample_count, keyframe, has_default_base_is_moof })
}

/// Rewrites every `tfhd.track_ID` inside a `moof` to `new_track_id`.
fn relabel_moof_track(moof: &mut [u8], new_track_id: u32) -> Result<u32, Mp4Error> {
    let moof_payload_start = children(moof)
        .next()
        .map(|b| b.header_len)
        .ok_or_else(|| Mp4Error::Malformed("empty moof".into()))?;
    let mut first_source = None;
    // Children of moof.
    let mut pos = moof_payload_start;
    while pos + 8 <= moof.len() {
        let (hl, size, typ) = parse_box_header(&moof[pos..]).ok_or_else(|| Mp4Error::Malformed("bad moof child".into()))?;
        if pos + size > moof.len() {
            break;
        }
        if &typ == b"traf" {
            let traf_start = pos + hl;
            let traf_end = pos + size;
            let mut q = traf_start;
            while q + 8 <= traf_end {
                let (hl2, size2, typ2) =
                    parse_box_header(&moof[q..traf_end]).ok_or_else(|| Mp4Error::Malformed("bad traf child".into()))?;
                if q + size2 > traf_end {
                    break;
                }
                if &typ2 == b"tfhd" {
                    let payload = q + hl2;
                    let src = be_u32(&moof[payload..], 4)
                        .ok_or_else(|| Mp4Error::Malformed("tfhd too short".into()))?;
                    if first_source.is_none() {
                        first_source = Some(src);
                    }
                    put_u32(&mut moof[payload..], 4, new_track_id)?;
                }
                q += size2;
            }
        }
        pos += size;
    }
    first_source.ok_or_else(|| Mp4Error::Malformed("moof without traf".into()))
}

/// A media fragment split out of the encoder stream.
#[derive(Debug, Clone)]
pub struct DemuxedFragment {
    /// `moof` + `mdat` bytes, already relabeled to the global track ID.
    pub data: Arc<[u8]>,
    /// Global track ID this fragment belongs to.
    pub track_id: u32,
    pub start_ms: u64,
    pub end_ms: u64,
    pub keyframe: bool,
    pub sequence: u64,
    pub sample_count: u32,
}

#[derive(Debug, Clone)]
pub enum DemuxEvent {
    Init(InitSegment),
    Fragment(DemuxedFragment),
}

struct PendingMoof {
    bytes: Vec<u8>,
    info: TrafInfo,
}

/// Incremental fMP4 parser fed with raw encoder stdout bytes.
pub struct Fmp4Demuxer {
    buf: Vec<u8>,
    pos: usize,
    ftyp: Option<Vec<u8>>,
    init: Option<InitSegment>,
    init_emitted: bool,
    timescale: u32,
    track_id: u32,
    pending_moof: Option<PendingMoof>,
    sequence: u64,
    warned_base: bool,
}

impl Fmp4Demuxer {
    /// `track_id` is the global track ID written into fragments and the init segment.
    #[must_use]
    pub fn new(track_id: u32) -> Self {
        Self {
            buf: Vec::with_capacity(256 * 1024),
            pos: 0,
            ftyp: None,
            init: None,
            init_emitted: false,
            timescale: 90_000,
            track_id,
            pending_moof: None,
            sequence: 0,
            warned_base: false,
        }
    }

    /// Feeds bytes from the encoder and returns all completed init/fragment events.
    pub fn push(&mut self, chunk: &[u8]) -> Result<Vec<DemuxEvent>, Mp4Error> {
        self.buf.extend_from_slice(chunk);
        let mut events = Vec::new();

        loop {
            let remaining = &self.buf[self.pos..];
            if remaining.len() < 8 {
                break;
            }
            let (header_len, size, typ) =
                parse_box_header(remaining).ok_or_else(|| Mp4Error::Malformed("invalid box header in stream".into()))?;
            if size > MAX_BOX_SIZE {
                return Err(Mp4Error::Malformed(format!("box size {size} exceeds limit")));
            }
            if remaining.len() < size {
                break;
            }
            let raw = &remaining[..size];
            self.pos += size;

            match &typ {
                b"ftyp" => self.ftyp = Some(raw.to_vec()),
                b"moov" => {
                    let init = parse_init(self.ftyp.as_deref().unwrap_or(&[]), raw)?;
                    let timescale = init.tracks.first().map(|t| t.timescale).unwrap_or(90_000);
                    let source_track = init.tracks.first().map(|t| t.track_id).unwrap_or(1);
                    let relabeled = relabel_init_segment(&init, source_track, self.track_id);
                    self.timescale = timescale.max(1);
                    self.init = Some(relabeled.clone());
                    if !self.init_emitted {
                        self.init_emitted = true;
                        events.push(DemuxEvent::Init(relabeled));
                    }
                }
                b"moof" => {
                    if self.init.is_none() {
                        return Err(Mp4Error::Malformed("moof before moov".into()));
                    }
                    let moof_payload = &raw[header_len..];
                    let traf = find_child(moof_payload, b"traf")
                        .ok_or_else(|| Mp4Error::Malformed("moof without traf".into()))?;
                    let info = parse_traf(traf.payload())?;
                    if !info.has_default_base_is_moof && !self.warned_base {
                        self.warned_base = true;
                        log::warn!("fragment uses absolute data offsets; merging multiple streams may be misaligned");
                    }
                    let mut owned = raw.to_vec();
                    relabel_moof_track(&mut owned, self.track_id)?;
                    self.pending_moof = Some(PendingMoof { bytes: owned, info });
                }
                b"mdat" => {
                    if let Some(pending) = self.pending_moof.take() {
                        let info = pending.info;
                        let mut data = Vec::with_capacity(pending.bytes.len() + raw.len());
                        data.extend_from_slice(&pending.bytes);
                        data.extend_from_slice(raw);
                        let start_ms = ticks_to_ms(info.base_decode_time, self.timescale);
                        let end_ms = ticks_to_ms(info.base_decode_time.saturating_add(info.total_duration), self.timescale);
                        self.sequence += 1;
                        events.push(DemuxEvent::Fragment(DemuxedFragment {
                            data: Arc::from(data),
                            track_id: self.track_id,
                            start_ms,
                            end_ms,
                            keyframe: info.keyframe,
                            sequence: self.sequence,
                            sample_count: info.sample_count,
                        }));
                    }
                    // stray mdat without moof is ignored
                }
                _ => {
                    // mfra, free, skip, styp, sidx ... are not needed inside the buffer
                }
            }
        }

        self.compact();
        Ok(events)
    }

    /// Whether the init segment has been received.
    #[must_use]
    pub fn init(&self) -> Option<&InitSegment> {
        self.init.as_ref()
    }

    fn compact(&mut self) {
        if self.pos == self.buf.len() {
            self.buf.clear();
            self.pos = 0;
        } else if self.pos > 4 * 1024 * 1024 {
            self.buf.drain(..self.pos);
            self.pos = 0;
        }
    }
}

/// Rewrites `tkhd.track_ID` of a `trak` box in place.
fn relabel_tkhd(trak: &mut [u8], new_track_id: u32) -> Result<(), Mp4Error> {
    let (hl, size, typ) = parse_box_header(trak).ok_or_else(|| Mp4Error::Malformed("bad trak".into()))?;
    if &typ != b"trak" || size > trak.len() {
        return Err(Mp4Error::Malformed("expected trak box".into()));
    }
    let mut pos = hl;
    while pos + 8 <= trak.len() {
        let (hl2, size2, typ2) = parse_box_header(&trak[pos..]).ok_or_else(|| Mp4Error::Malformed("bad trak child".into()))?;
        if pos + size2 > trak.len() {
            break;
        }
        if &typ2 == b"tkhd" {
            let payload = pos + hl2;
            let version = trak[payload];
            let off = payload + if version == 1 { 20 } else { 12 };
            return put_u32(trak, off, new_track_id);
        }
        pos += size2;
    }
    Err(Mp4Error::Malformed("trak without tkhd".into()))
}

/// Rewrites `trex.track_ID` in place.
fn relabel_trex(trex: &mut [u8], new_track_id: u32) -> Result<(), Mp4Error> {
    let (hl, size, typ) = parse_box_header(trex).ok_or_else(|| Mp4Error::Malformed("bad trex".into()))?;
    if &typ != b"trex" || size > trex.len() {
        return Err(Mp4Error::Malformed("expected trex box".into()));
    }
    put_u32(trex, hl + 4, new_track_id)
}

/// Returns a copy of `init` whose single track is relabeled to `new_track_id`.
fn relabel_init_segment(init: &InitSegment, _source_track_id: u32, new_track_id: u32) -> InitSegment {
    let mut out = init.clone();
    let moov_payload_start = match children(&out.moov).next() {
        Some(b) => b.header_len,
        None => return out,
    };
    let mut pos = moov_payload_start;
    while pos + 8 <= out.moov.len() {
        let Some((hl, size, typ)) = parse_box_header(&out.moov[pos..]) else { break };
        if pos + size > out.moov.len() {
            break;
        }
        if &typ == b"trak" {
            let _ = relabel_tkhd(&mut out.moov[pos..pos + size], new_track_id);
        } else if &typ == b"mvex" {
            // Patch trex children inside mvex.
            let mvex_end = pos + size;
            let mut q = pos + hl;
            while q + 8 <= mvex_end {
                let Some((_hl2, size2, typ2)) = parse_box_header(&out.moov[q..mvex_end]) else { break };
                if q + size2 > mvex_end {
                    break;
                }
                if &typ2 == b"trex" {
                    let _ = relabel_trex(&mut out.moov[q..q + size2], new_track_id);
                }
                q += size2;
            }
        }
        pos += size;
    }
    // Keep the parsed metadata consistent with the rewritten bytes.
    for t in &mut out.tracks {
        t.track_id = new_track_id;
    }
    out
}

/// Merges init segments of one or more single-track streams into a single
/// initialization segment (`ftyp` + `moov`) with the given global track IDs.
pub fn merge_init(streams: &[(&InitSegment, u32)]) -> Result<Vec<u8>, Mp4Error> {
    if streams.is_empty() {
        return Err(Mp4Error::Malformed("no tracks to merge".into()));
    }
    let ftyp = if streams[0].0.ftyp.is_empty() {
        make_ftyp()
    } else {
        streams[0].0.ftyp.clone()
    };

    // Collect mvhd and ensure every stream has exactly one track.
    let Some(mvhd) = children(
        &streams[0]
            .0
            .moov
            .get(parse_box_header(&streams[0].0.moov).map_or(0, |(h, _, _)| h)..)
            .unwrap_or(&[]),
    )
    .find(|b| b.is(b"mvhd"))
    else {
        return Err(Mp4Error::Malformed("moov without mvhd".into()));
    };

    let mut mvhd_bytes = mvhd.raw.to_vec();
    let mvhd_hl = mvhd.header_len;
    let version = mvhd_bytes[mvhd_hl];
    let next_track_off = mvhd_hl + if version == 1 { 108 } else { 96 };
    let max_track = streams.iter().map(|(_, id)| *id).max().unwrap_or(0);
    if next_track_off + 4 <= mvhd_bytes.len() {
        put_u32(&mut mvhd_bytes, next_track_off, max_track + 1)?;
    }

    let mut traks: Vec<Vec<u8>> = Vec::new();
    let mut trex: Vec<Vec<u8>> = Vec::new();

    for (init, new_id) in streams {
        let relabeled = relabel_init_segment(init, 0, *new_id);
        let moov_payload_start = parse_box_header(&relabeled.moov)
            .ok_or_else(|| Mp4Error::Malformed("bad moov".into()))?
            .0;
        let mut trak_count = 0;
        for b in children(&relabeled.moov[moov_payload_start..]) {
            if b.is(b"trak") {
                traks.push(b.raw.to_vec());
                trak_count += 1;
            } else if b.is(b"mvex") {
                let mvex_hl = b.header_len;
                let payload = b.payload();
                let mut q = 0;
                while q + 8 <= payload.len() {
                    let Some((hl2, size2, typ2)) = parse_box_header(&payload[q..]) else { break };
                    if q + size2 > payload.len() {
                        break;
                    }
                    if &typ2 == b"trex" {
                        let mut t = payload[q..q + size2].to_vec();
                        let _ = relabel_trex(&mut t, *new_id);
                        trex.push(t);
                    }
                    let _ = mvex_hl;
                    q += size2;
                    let _ = hl2;
                }
            }
        }
        if trak_count != 1 {
            return Err(Mp4Error::Malformed(format!("expected exactly one trak, found {trak_count}")));
        }
    }

    // mvex payload: trex boxes
    let mvex_payload_len: usize = trex.iter().map(Vec::len).sum();
    let mut mvex = Vec::with_capacity(8 + mvex_payload_len);
    mvex.extend_from_slice(&((8 + mvex_payload_len) as u32).to_be_bytes());
    mvex.extend_from_slice(b"mvex");
    for t in &trex {
        mvex.extend_from_slice(t);
    }

    let moov_payload_len = mvhd_bytes.len() + traks.iter().map(Vec::len).sum::<usize>() + mvex.len();
    let mut moov = Vec::with_capacity(8 + moov_payload_len);
    moov.extend_from_slice(&((8 + moov_payload_len) as u32).to_be_bytes());
    moov.extend_from_slice(b"moov");
    moov.extend_from_slice(&mvhd_bytes);
    for t in &traks {
        moov.extend_from_slice(t);
    }
    moov.extend_from_slice(&mvex);

    let mut out = Vec::with_capacity(ftyp.len() + moov.len());
    out.extend_from_slice(&ftyp);
    out.extend_from_slice(&moov);
    Ok(out)
}

/// Writes a playable fragmented MP4 clip.
///
/// * `streams` — init segment + global track ID for each stream (video first).
/// * `fragments` — fragments whose `data` already contain relabeled `moof` + `mdat`.
///
/// Fragments are interleaved by presentation start time; ties keep the caller's
/// order (video before audio). Returns the number of bytes written.
pub fn write_clip(path: &Path, streams: &[(&InitSegment, u32)], fragments: &[EncodedFragment]) -> Result<u64, Mp4Error> {
    if fragments.is_empty() {
        return Err(Mp4Error::Malformed("no fragments to write".into()));
    }
    let init = merge_init(streams)?;
    if let Some(parent) = path.parent() {
        std::fs::create_dir_all(parent)?;
    }
    let tmp = path.with_extension("mp4.part");
    let mut written = 0u64;
    {
        let file = File::create(&tmp)?;
        let mut w = BufWriter::with_capacity(1024 * 1024, file);
        w.write_all(&init)?;
        written += init.len() as u64;

        let mut order: Vec<&EncodedFragment> = fragments.iter().collect();
        order.sort_by_key(|f| (f.start_ms, f.track_id, f.sequence));

        for frag in order {
            w.write_all(&frag.data)?;
            written += frag.data.len() as u64;
        }
        w.flush()?;
        let file = w.into_inner().map_err(|e| Mp4Error::Io(e.into_error()))?;
        file.sync_all()?;
    }
    // Atomic rename so partially written clips never appear in the gallery.
    if path.exists() {
        let _ = std::fs::remove_file(path);
    }
    std::fs::rename(&tmp, path)?;
    Ok(written)
}

/// Probes the duration of an MP4/fMP4 file in milliseconds without external tools.
///
/// For regular (faststart) MP4 files the `mvhd`/`mdhd` durations are used. For
/// fragmented files without an `mvhd` duration, the fragment timeline is scanned.
pub fn probe_mp4_duration_ms(path: &Path) -> Option<u64> {
    let mut file = File::open(path).ok()?;
    let file_len = file.metadata().ok()?.len();
    let mut offset = 0u64;

    let mut mvhd_timescale: Option<u32> = None;
    let mut mvhd_duration: Option<u64> = None;
    let mut media_timescales: Vec<u32> = Vec::new();
    let mut max_end_ms: u64 = 0;

    while offset + 8 <= file_len {
        file.seek(SeekFrom::Start(offset)).ok()?;
        let mut hdr = [0u8; 16];
        file.read_exact(&mut hdr[..8]).ok()?;
        let size32 = be_u32(&hdr, 0)?;
        let typ: [u8; 4] = hdr[4..8].try_into().ok()?;
        let (header_len, size) = if size32 == 1 {
            file.read_exact(&mut hdr[8..16]).ok()?;
            (16u64, be_u64(&hdr, 8)?)
        } else if size32 == 0 {
            (8u64, file_len - offset)
        } else {
            (8u64, u64::from(size32))
        };
        if size < header_len || offset + size > file_len {
            break;
        }
        let payload_len = size - header_len;

        match &typ {
            b"moov" => {
                if payload_len > 16 * 1024 * 1024 {
                    break;
                }
                let mut payload = vec![0u8; payload_len as usize];
                file.read_exact(&mut payload).ok()?;
                if let Some(mvhd) = find_child(&payload, b"mvhd") {
                    let p = mvhd.payload();
                    let v = p.first().copied().unwrap_or(0);
                    let (ts, dur) = if v == 1 {
                        (be_u32(p, 20), be_u64(p, 24))
                    } else {
                        (be_u32(p, 12), be_u32(p, 16).map(u64::from))
                    };
                    if let (Some(ts), Some(dur)) = (ts, dur) {
                        mvhd_timescale = Some(ts);
                        mvhd_duration = Some(dur);
                    }
                }
                if let Ok(tracks) = parse_moov_tracks(&payload) {
                    // Prefer the video track's timescale for fragment math.
                    let video_ts = tracks.iter().find(|t| &t.handler == b"vide").map(|t| t.timescale);
                    media_timescales = tracks.iter().map(|t| t.timescale).collect();
                    if let Some(v) = video_ts {
                        media_timescales.insert(0, v);
                    }
                }
            }
            b"moof" => {
                if payload_len > 64 * 1024 * 1024 {
                    break;
                }
                let mut payload = vec![0u8; payload_len as usize];
                file.read_exact(&mut payload).ok()?;
                if let Some(traf) = find_child(&payload, b"traf") {
                    if let Ok(info) = parse_traf(traf.payload()) {
                        let ts = media_timescales.first().copied().unwrap_or(1000).max(1);
                        let end = ticks_to_ms(info.base_decode_time.saturating_add(info.total_duration), ts);
                        max_end_ms = max_end_ms.max(end);
                    }
                }
            }
            _ => {}
        }
        offset += size;
    }

    if let (Some(ts), Some(dur)) = (mvhd_timescale, mvhd_duration) {
        if ts > 0 && dur > 0 {
            let ms = (u128::from(dur) * 1_000 / u128::from(ts)) as u64;
            if ms > 0 {
                return Some(ms.max(max_end_ms));
            }
        }
    }
    (max_end_ms > 0).then_some(max_end_ms)
}

/// Converts track-timescale ticks to milliseconds (rounded).
#[must_use]
pub fn ticks_to_ms(ticks: u64, timescale: u32) -> u64 {
    let ts = u128::from(timescale.max(1));
    ((u128::from(ticks) * 1_000 + ts / 2) / ts) as u64
}

/// Finds the payload offset and version of the first `tfdt` box inside a `moof`.
fn find_tfdt(moof: &[u8]) -> Option<(usize, u8)> {
    let top = children(moof).next()?;
    if !top.is(b"moof") {
        return None;
    }
    let payload_start = top.header_len;
    let mut pos = payload_start;
    while pos + 8 <= top.raw.len() {
        let (hl, size, typ) = parse_box_header(&top.raw[pos..])?;
        if pos + size > top.raw.len() {
            return None;
        }
        if &typ == b"traf" {
            let mut q = pos + hl;
            let end = pos + size;
            while q + 8 <= end {
                let (hl2, size2, typ2) = parse_box_header(&top.raw[q..end])?;
                if q + size2 > end {
                    return None;
                }
                if &typ2 == b"tfdt" {
                    let off = q + hl2;
                    let version = *top.raw.get(off)?;
                    return Some((off, version));
                }
                q += size2;
            }
        }
        pos += size;
    }
    None
}

/// Returns the base decode time (in track timescale units) of a fragment's `tfdt`.
#[must_use]
pub fn fragment_base_decode_time(fragment: &[u8]) -> Option<u64> {
    let moof_size = parse_box_header(fragment)?.1;
    let moof = fragment.get(..moof_size)?;
    let (off, version) = find_tfdt(moof)?;
    if version == 1 {
        be_u64(moof, off + 4)
    } else {
        be_u32(moof, off + 4).map(u64::from)
    }
}

/// Returns a copy of `fragment` whose `tfdt` base decode time is reduced by
/// `offset_ticks` (saturating at zero). `start_ms`/`end_ms` are shifted by
/// `offset_ms`. When `offset_ticks` is zero the payload is shared, not copied.
#[must_use]
pub fn rebase_fragment(fragment: &EncodedFragment, offset_ticks: u64, offset_ms: u64) -> Result<EncodedFragment, Mp4Error> {
    if offset_ticks == 0 {
        return Ok(fragment.clone());
    }
    let mut data = fragment.data.to_vec();
    let moof_size = parse_box_header(&data).ok_or_else(|| Mp4Error::Malformed("empty fragment".into()))?.1;
    let moof = data
        .get_mut(..moof_size)
        .ok_or_else(|| Mp4Error::Malformed("truncated moof".into()))?;
    let (off, version) = find_tfdt(moof).ok_or_else(|| Mp4Error::Malformed("fragment without tfdt".into()))?;
    if version == 1 {
        let old = be_u64(moof, off + 4).ok_or_else(|| Mp4Error::Malformed("tfdt too short".into()))?;
        moof[off + 4..off + 12].copy_from_slice(&old.saturating_sub(offset_ticks).to_be_bytes());
    } else {
        let old = u64::from(be_u32(moof, off + 4).ok_or_else(|| Mp4Error::Malformed("tfdt too short".into()))?);
        let new = old.saturating_sub(offset_ticks).min(u64::from(u32::MAX)) as u32;
        put_u32(moof, off + 4, new)?;
    }
    Ok(EncodedFragment {
        data: Arc::from(data),
        start_ms: fragment.start_ms.saturating_sub(offset_ms),
        end_ms: fragment.end_ms.saturating_sub(offset_ms),
        keyframe: fragment.keyframe,
        track_id: fragment.track_id,
        sequence: fragment.sequence,
    })
}

/// Reads a box header from a slice (exposed for tests).
#[must_use]
pub fn first_box_type(data: &[u8]) -> Option<[u8; 4]> {
    let (_, _, typ) = parse_box_header(data)?;
    Some(typ)
}

/// Finds `tfhd.track_ID` values inside a `moof` (exposed for tests).
#[must_use]
pub fn moof_track_ids(moof: &[u8]) -> Vec<u32> {
    let mut ids = Vec::new();
    let Some(moov_box) = children(moof).next() else { return ids };
    let payload = &moov_box.raw[moov_box.header_len..];
    for traf in children(payload).filter(|b| b.is(b"traf")) {
        if let Some(tfhd) = find_child(traf.payload(), b"tfhd") {
            if let Some(id) = be_u32(tfhd.payload(), 4) {
                ids.push(id);
            }
        }
    }
    ids
}

/// Reads `tkhd.track_ID` values from a `moov` box (exposed for tests).
#[must_use]
pub fn moov_track_ids(moov: &[u8]) -> Vec<u32> {
    let Some(m) = children(moov).find(|b| b.is(b"moov")) else { return Vec::new() };
    let mut ids = Vec::new();
    for trak in children(m.payload()).filter(|b| b.is(b"trak")) {
        if let Some(tkhd) = find_child(trak.payload(), b"tkhd") {
            if let Some(id) = parse_tkhd(tkhd.payload()) {
                ids.push(id);
            }
        }
    }
    ids
}

/// Reads `trex.track_ID` values from a `moov` box (exposed for tests).
#[must_use]
pub fn moov_trex_ids(moov: &[u8]) -> Vec<u32> {
    let Some(m) = children(moov).find(|b| b.is(b"moov")) else { return Vec::new() };
    let mut ids = Vec::new();
    for mvex in children(m.payload()).filter(|b| b.is(b"mvex")) {
        for trex in children(mvex.payload()).filter(|b| b.is(b"trex")) {
            if let Some(id) = be_u32(trex.payload(), 4) {
                ids.push(id);
            }
        }
    }
    ids
}

#[cfg(test)]
mod tests {
    use super::*;

    fn make_box(typ: &[u8; 4], payload: &[u8]) -> Vec<u8> {
        let mut v = Vec::with_capacity(8 + payload.len());
        v.extend_from_slice(&((8 + payload.len()) as u32).to_be_bytes());
        v.extend_from_slice(typ);
        v.extend_from_slice(payload);
        v
    }

    /// Minimal but structurally valid `ftyp` + `moov` with one track.
    fn synthetic_init(track_id: u32, timescale: u32, handler: &[u8; 4], trex: bool) -> Vec<u8> {
        let mut tkhd_payload = vec![0u8; 84];
        tkhd_payload[0] = 0; // version 0
        tkhd_payload[12..16].copy_from_slice(&track_id.to_be_bytes());
        let tkhd = make_box(b"tkhd", &tkhd_payload);

        let mut mdhd_payload = vec![0u8; 24];
        mdhd_payload[0] = 0;
        mdhd_payload[12..16].copy_from_slice(&timescale.to_be_bytes());
        let mdhd = make_box(b"mdhd", &mdhd_payload);

        let mut hdlr_payload = vec![0u8; 24];
        hdlr_payload[8..12].copy_from_slice(handler);
        let hdlr = make_box(b"hdlr", &hdlr_payload);

        let mut minf_payload = Vec::new();
        minf_payload.extend_from_slice(&make_box(b"stbl", &make_box(b"stsd", &[0, 0, 0, 0, 0, 0, 0, 0])));
        let minf = make_box(b"minf", &minf_payload);

        let mut mdia_payload = Vec::new();
        mdia_payload.extend_from_slice(&mdhd);
        mdia_payload.extend_from_slice(&hdlr);
        mdia_payload.extend_from_slice(&minf);
        let mdia = make_box(b"mdia", &mdia_payload);

        let mut trak_payload = Vec::new();
        trak_payload.extend_from_slice(&tkhd);
        trak_payload.extend_from_slice(&mdia);
        let trak = make_box(b"trak", &trak_payload);

        let mut mvhd_payload = vec![0u8; 100];
        mvhd_payload[12..16].copy_from_slice(&1000u32.to_be_bytes());
        mvhd_payload[16..20].copy_from_slice(&0u32.to_be_bytes());
        mvhd_payload[96..100].copy_from_slice(&2u32.to_be_bytes());
        let mvhd = make_box(b"mvhd", &mvhd_payload);

        let mut moov_payload = Vec::new();
        moov_payload.extend_from_slice(&mvhd);
        moov_payload.extend_from_slice(&trak);
        if trex {
            let mut trex_payload = vec![0u8; 24];
            trex_payload[4..8].copy_from_slice(&track_id.to_be_bytes());
            let mut mvex_payload = Vec::new();
            mvex_payload.extend_from_slice(&make_box(b"trex", &trex_payload));
            moov_payload.extend_from_slice(&make_box(b"mvex", &mvex_payload));
        }
        let moov = make_box(b"moov", &moov_payload);

        let ftyp = make_ftyp();
        let mut out = ftyp;
        out.extend_from_slice(&moov);
        out
    }

    fn synthetic_moof(track_id: u32, base_decode_time: u64, sample_duration: u32, sample_count: u32, keyframe: bool) -> Vec<u8> {
        // mfhd
        let mut mfhd_payload = vec![0u8; 8];
        mfhd_payload[4..8].copy_from_slice(&1u32.to_be_bytes());
        let mfhd = make_box(b"mfhd", &mfhd_payload);

        // tfhd flags: default-base-is-moof(0x20000) | default_sample_duration(0x08) | default_sample_flags(0x20)
        let mut tfhd_payload = Vec::new();
        tfhd_payload.extend_from_slice(&0x0002_0028u32.to_be_bytes());
        tfhd_payload.extend_from_slice(&track_id.to_be_bytes());
        tfhd_payload.extend_from_slice(&sample_duration.to_be_bytes());
        let default_flags: u32 = if keyframe { 0x0200_0000 } else { 0x0101_0000 };
        tfhd_payload.extend_from_slice(&default_flags.to_be_bytes());
        let tfhd = make_box(b"tfhd", &tfhd_payload);

        // tfdt version 1
        let mut tfdt_payload = Vec::new();
        tfdt_payload.extend_from_slice(&0x0100_0000u32.to_be_bytes());
        tfdt_payload.extend_from_slice(&base_decode_time.to_be_bytes());
        let tfdt = make_box(b"tfdt", &tfdt_payload);

        // trun flags: data_offset(0x1) | sample_size(0x200)
        let mut trun_payload = Vec::new();
        trun_payload.extend_from_slice(&0x0000_0201u32.to_be_bytes());
        trun_payload.extend_from_slice(&sample_count.to_be_bytes());
        trun_payload.extend_from_slice(&128i32.to_be_bytes());
        for _ in 0..sample_count {
            trun_payload.extend_from_slice(&16u32.to_be_bytes());
        }
        let trun = make_box(b"trun", &trun_payload);

        let mut traf_payload = Vec::new();
        traf_payload.extend_from_slice(&tfhd);
        traf_payload.extend_from_slice(&tfdt);
        traf_payload.extend_from_slice(&trun);
        let traf = make_box(b"traf", &traf_payload);

        let mut moof_payload = Vec::new();
        moof_payload.extend_from_slice(&mfhd);
        moof_payload.extend_from_slice(&traf);
        make_box(b"moof", &moof_payload)
    }

    fn synthetic_fragment(track_id: u32, base_decode_time: u64, sample_duration: u32, sample_count: u32, keyframe: bool) -> Vec<u8> {
        let moof = synthetic_moof(track_id, base_decode_time, sample_duration, sample_count, keyframe);
        let mdat = make_box(b"mdat", &vec![0xAB; 16 * sample_count as usize]);
        let mut out = moof;
        out.extend_from_slice(&mdat);
        out
    }

    #[test]
    fn demuxer_splits_init_and_fragments() {
        let mut stream = synthetic_init(1, 90_000, b"vide", true);
        stream.extend_from_slice(&synthetic_fragment(1, 0, 1500, 60, true));
        stream.extend_from_slice(&synthetic_fragment(1, 90_000, 1500, 60, true));
        stream.extend_from_slice(&synthetic_fragment(1, 180_000, 1500, 60, false));

        // Feed in tiny chunks to exercise incremental parsing.
        let mut demuxer = Fmp4Demuxer::new(TRACK_VIDEO);
        let mut events = Vec::new();
        for chunk in stream.chunks(7) {
            events.extend(demuxer.push(chunk).unwrap());
        }
        let inits: Vec<_> = events.iter().filter(|e| matches!(e, DemuxEvent::Init(_))).collect();
        let frags: Vec<_> = events
            .iter()
            .filter_map(|e| match e {
                DemuxEvent::Fragment(f) => Some(f),
                _ => None,
            })
            .collect();
        assert_eq!(inits.len(), 1);
        assert_eq!(frags.len(), 3);
        assert_eq!((frags[0].start_ms, frags[0].end_ms), (0, 1000));
        assert_eq!((frags[1].start_ms, frags[1].end_ms), (1000, 2000));
        assert_eq!((frags[2].start_ms, frags[2].end_ms), (2000, 3000));
        assert!(frags[0].keyframe && frags[1].keyframe && !frags[2].keyframe);
        assert_eq!(frags[0].sample_count, 60);
        assert!(frags.iter().all(|f| f.track_id == TRACK_VIDEO));
        assert_eq!(moof_track_ids(&frags[0].data[..synthetic_moof(1, 0, 1500, 60, true).len()]), vec![TRACK_VIDEO]);
    }

    #[test]
    fn relabels_fragments_for_audio_track() {
        let mut stream = synthetic_init(1, 48_000, b"soun", true);
        stream.extend_from_slice(&synthetic_fragment(1, 48_000, 1024, 47, true));
        let mut demuxer = Fmp4Demuxer::new(TRACK_SYSTEM_AUDIO);
        let events = demuxer.push(&stream).unwrap();
        let frag = events
            .iter()
            .find_map(|e| match e {
                DemuxEvent::Fragment(f) => Some(f),
                _ => None,
            })
            .unwrap();
        assert_eq!(frag.track_id, TRACK_SYSTEM_AUDIO);
        let moof_len = synthetic_moof(1, 48_000, 1024, 47, true).len();
        assert_eq!(moof_track_ids(&frag.data[..moof_len]), vec![TRACK_SYSTEM_AUDIO]);
        assert_eq!(frag.start_ms, 1000);
        // 47 * 1024 / 48000 = 1.0026 s
        assert!(frag.end_ms >= 2002 && frag.end_ms <= 2004, "end_ms = {}", frag.end_ms);
    }

    #[test]
    fn merged_init_contains_all_tracks_with_global_ids() {
        let video = parse_init(&[], &synthetic_init(1, 90_000, b"vide", true)[28..]).unwrap();
        let sys = parse_init(&[], &synthetic_init(1, 48_000, b"soun", true)[28..]).unwrap();
        let mic = parse_init(&[], &synthetic_init(1, 48_000, b"soun", true)[28..]).unwrap();
        let merged = merge_init(&[
            (&video, TRACK_VIDEO),
            (&sys, TRACK_SYSTEM_AUDIO),
            (&mic, TRACK_MICROPHONE),
        ])
        .unwrap();
        assert_eq!(first_box_type(&merged), Some(*b"ftyp"));
        let moov = children(&merged).find(|b| b.is(b"moov")).unwrap();
        assert_eq!(moov_track_ids(moov.raw), vec![TRACK_VIDEO, TRACK_SYSTEM_AUDIO, TRACK_MICROPHONE]);
        assert_eq!(moov_trex_ids(moov.raw), vec![TRACK_VIDEO, TRACK_SYSTEM_AUDIO, TRACK_MICROPHONE]);
        let mvhd = find_child(moov.payload(), b"mvhd").unwrap();
        assert_eq!(be_u32(mvhd.payload(), 96), Some(4));
        assert_eq!(parse_moov_tracks(moov.payload()).unwrap().len(), 3);
    }

    #[test]
    fn write_clip_interleaves_and_probes() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("clip.mp4");

        let video_init = parse_init(&[], &synthetic_init(1, 90_000, b"vide", true)[28..]).unwrap();
        let audio_init = parse_init(&[], &synthetic_init(1, 48_000, b"soun", true)[28..]).unwrap();

        let mut vstream = synthetic_init(1, 90_000, b"vide", true);
        vstream.extend_from_slice(&synthetic_fragment(1, 0, 1500, 60, true));
        vstream.extend_from_slice(&synthetic_fragment(1, 90_000, 1500, 60, true));
        let mut vd = Fmp4Demuxer::new(TRACK_VIDEO);
        let vev = vd.push(&vstream).unwrap();

        let mut astream = synthetic_init(1, 48_000, b"soun", true);
        astream.extend_from_slice(&synthetic_fragment(1, 0, 1024, 47, true));
        astream.extend_from_slice(&synthetic_fragment(1, 48_128, 1024, 47, true));
        let mut ad = Fmp4Demuxer::new(TRACK_SYSTEM_AUDIO);
        let aev = ad.push(&astream).unwrap();

        let to_frag = |e: &DemuxEvent| match e {
            DemuxEvent::Fragment(f) => Some(EncodedFragment {
                data: f.data.clone(),
                start_ms: f.start_ms,
                end_ms: f.end_ms,
                keyframe: f.keyframe,
                track_id: f.track_id,
                sequence: f.sequence,
            }),
            _ => None,
        };
        let mut frags: Vec<_> = vev.iter().filter_map(to_frag).collect();
        frags.extend(aev.iter().filter_map(to_frag));
        // Deliberately mixed order: writer must sort by start time.
        frags.reverse();

        let bytes = write_clip(&path, &[(&video_init, TRACK_VIDEO), (&audio_init, TRACK_SYSTEM_AUDIO)], &frags).unwrap();
        assert_eq!(bytes, std::fs::metadata(&path).unwrap().len());
        assert!(!dir.path().join("clip.mp4.part").exists());

        let data = std::fs::read(&path).unwrap();
        let types: Vec<[u8; 4]> = children(&data).map(|b| b.typ).collect();
        assert_eq!(&types[0..2], &[*b"ftyp", *b"moov"]);
        // 4 fragments: moof/mdat x4 interleaved by start time (video first on ties).
        assert_eq!(types[2..].iter().filter(|t| **t == *b"moof").count(), 4);
        let first_frag_moof = children(&data).nth(2).unwrap();
        assert_eq!(first_frag_moof.typ, *b"moof");
        assert_eq!(moof_track_ids(first_frag_moof.raw), vec![TRACK_VIDEO]);

        let duration = probe_mp4_duration_ms(&path);
        assert!(duration.is_some());
        let ms = duration.unwrap();
        assert!(ms >= 2000 && ms <= 2004, "duration {ms}");
    }

    #[test]
    fn demuxer_rejects_garbage() {
        let mut d = Fmp4Demuxer::new(1);
        // size field smaller than header
        assert!(d.push(&[0, 0, 0, 3, b'f', b't', b'y', b'p']).is_err());
    }
}
