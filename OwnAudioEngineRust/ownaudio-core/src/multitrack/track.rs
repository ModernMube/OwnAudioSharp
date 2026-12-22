//! Single audio track: an audio source, a shared atomic parameter block, and
//! an effect chain.

use std::sync::atomic::{
    AtomicBool, AtomicI32, AtomicI64, AtomicU16, AtomicU32, AtomicU64, AtomicU8, AtomicUsize,
    Ordering,
};
use std::sync::Arc;

use crate::effects::{Effect, EffectChain};
use crate::fade::{FadeShared, FadeStage};
use crate::multitrack::fx_tap::FxTap;
use crate::multitrack::level::{FrameLevel, LevelRamp, Peaks};
use crate::multitrack::seq::Seq;
use crate::ringbuffer::RingBufferReader;

/// Gain and pan ramp of a track, in ms. Long enough not to click.
const GAIN_SMOOTH_MS: f32 = 5.0;

/// Room made for effects up front, so adding one on the audio thread never grows the chain.
pub const MAX_EFFECTS_PER_TRACK: usize = 32;

/// The most channels a routing table covers, source or bus side. Far above any real track, and
/// it keeps [`TrackShared`] a fixed size.
pub const MAX_ROUTE_CHANNELS: usize = 16;

/// Sentinel in a destination-indexed route meaning "this bus channel gets nothing from
/// this track". Any negative value reads the same way; this is the one to write.
pub const ROUTE_UNBOUND: i32 = -1;

/// No start silence is waiting to be taken.
const NO_START_SILENCE: u64 = u64::MAX;

/// A block's worth of per-track routing, read off [`TrackShared`] in one seqlock pass.
///
/// Both tables live here because only one of them is ever active, and reading them together
/// is what lets a single version counter cover the pair.
#[derive(Clone, Copy)]
pub struct RouteSnapshot {
    /// Source-indexed map: source channel `i` → bus channel `map[i]`.
    pub map: [u32; MAX_ROUTE_CHANNELS],
    /// Live entries in [`RouteSnapshot::map`]; `0` means no source-indexed routing.
    pub map_len: usize,
    /// Destination-indexed route: bus channel `dst` ← source channel `route[dst]`, or
    /// [`ROUTE_UNBOUND`].
    pub route: [i32; MAX_ROUTE_CHANNELS],
    /// Per-destination linear gain that goes with [`RouteSnapshot::route`].
    pub gain: [f32; MAX_ROUTE_CHANNELS],
    /// Live entries in [`RouteSnapshot::route`]; `0` means no destination-indexed route.
    pub route_len: usize,
}

impl RouteSnapshot {
    /// An empty snapshot — no routing either way, i.e. the identity mix.
    pub fn new() -> Self {
        Self {
            map: [0; MAX_ROUTE_CHANNELS],
            map_len: 0,
            route: [ROUTE_UNBOUND; MAX_ROUTE_CHANNELS],
            gain: [1.0; MAX_ROUTE_CHANNELS],
            route_len: 0,
        }
    }
}

impl Default for RouteSnapshot {
    fn default() -> Self {
        Self::new()
    }
}

/// Playback state of a single track. The numbers are stable, the C side sees them too.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u8)]
pub enum TrackState {
    /// Not playing, will start over.
    Stopped = 0,
    /// In the mix.
    Playing = 1,
    /// Holding its place.
    Paused = 2,
}

impl TrackState {
    /// Back from the raw number, anything unknown is [`TrackState::Stopped`].
    #[inline]
    pub fn from_u8(raw: u8) -> Self {
        match raw {
            1 => TrackState::Playing,
            2 => TrackState::Paused,
            _ => TrackState::Stopped,
        }
    }
}

/// Where a [`Track`] gets its samples from.
///
/// Read on the audio thread once per block, so no allocation, no lock, no waiting in there.
pub trait TrackSource: Send {
    /// Fills `out` with interleaved samples and says how many there were. The caller silences the
    /// rest, no need to zero the tail.
    fn read(&mut self, out: &mut [f32]) -> usize;

    /// `true` only when the stream is over for good. An underrun or a seek in flight also reads
    /// zero samples, but the stretch stage must flush its tail only at a real end.
    #[inline]
    fn is_eof(&self) -> bool {
        false
    }

    /// Can the source serve from where it stands now? A file source after a seek only once its
    /// prefetch caught up at the new place. The mixer's resume gate holds every gated track until
    /// all of them say yes, so they come back on the same block.
    #[inline]
    fn ready(&mut self) -> bool {
        true
    }

    /// Content frames the source jumped by since the last call, on an armed jump it carried
    /// out inside a block (negative for a loop going back). The track moves its position by it.
    #[inline]
    fn take_jump(&mut self) -> i64 {
        0
    }
}

impl TrackSource for RingBufferReader {
    #[inline]
    fn read(&mut self, out: &mut [f32]) -> usize {
        RingBufferReader::read(self, out)
    }
}

/// The settings of a track, shared between the control thread and the audio thread.
///
/// Everything is atomic, `f32` values go as their bits. Mostly [`Ordering::Relaxed`], since these
/// carry no audio; [`TrackShared::set_state`] is the exception.
pub struct TrackShared {
    /// A [`TrackState`].
    state: AtomicU8,
    /// Linear, 1.0 is unity.
    gain_bits: AtomicU32,
    /// -1.0 hard left, 0.0 center, +1.0 hard right.
    pan_bits: AtomicU32,
    muted: AtomicBool,
    /// Any soloed track silences the ones that aren't.
    soloed: AtomicBool,
    /// 1.0 is normal speed.
    tempo_ratio_bits: AtomicU32,
    pitch_semitones_bits: AtomicU32,
    /// Set on a seek: what the stretch stage still holds is from before the jump, drop it.
    stretch_flush_pending: AtomicBool,
    /// Keeps the stretch stage running at unity too, so the next tempo or pitch change finds it
    /// warm and doesn't click. Latches on the first change; a track that is never stretched (a
    /// metronome, say) stays a clean bypass. Let go again after a long quiet stretch at unity.
    stretch_always_on: AtomicBool,
    /// Same, but from the first block and for good. File sources ask for it: their latency has to
    /// be constant, or the very first tempo change would click and pull the track off the others.
    stretch_pinned: AtomicBool,
    /// Output frames put into the mix since the last seek or source swap. Wall time, whatever the
    /// tempo is, and the master clock runs on it.
    rendered_frames: AtomicU64,
    /// Where the track is in its source, in frames (`f64` bits): every block adds its frames times
    /// the tempo. Only the audio thread writes it, so no CAS.
    content_frames_bits: AtomicU64,
    /// Project frames the source jumped by since the last position reset. Rendered frames plus this
    /// is where the song is.
    jump_shift_frames: AtomicI64,
    /// Peaks of the last block as heard, after effects, gain and pan.
    peak_l_bits: AtomicU32,
    /// Same as the left one on a mono track.
    peak_r_bits: AtomicU32,
    /// Frames of silence before the track comes in, for a start offset. Taken once by the audio
    /// thread, [`NO_START_SILENCE`] when there is none. One value on purpose: a flag next to the
    /// count could be seen before the count itself.
    pending_start_silence: AtomicU64,
    /// Held by the mixer's resume gate after a seek or a start. Off for a live input, whose
    /// monitoring must not drop out because a file track is still decoding.
    gated: AtomicBool,
    /// Cleared for a track the transport doesn't own — a one-shot pad, say. The session's
    /// play/pause/stop-all calls pass it by; only its own play/pause/stop moves it.
    follows_transport: AtomicBool,
    /// Guards both routing tables, so a block never runs on half of one and half of another.
    route_version: Seq,
    /// How many source channels [`TrackShared::route_map`] covers, `0` is no routing.
    route_len: AtomicUsize,
    /// Source channel `i` goes to bus channel `route_map[i]`. Several may land on the same one.
    route_map: [AtomicU32; MAX_ROUTE_CHANNELS],
    /// How many bus channels [`TrackShared::out_route_map`] covers, `0` is off.
    ///
    /// The two tables stay apart because neither can say what the other does: the one above sums
    /// several sources into a channel, this one spreads a source over several.
    out_route_len: AtomicUsize,
    /// Bus channel `dst` takes source channel `out_route_map[dst]`, or nothing at
    /// [`ROUTE_UNBOUND`].
    out_route_map: [AtomicI32; MAX_ROUTE_CHANNELS],
    /// Linear gain per bus channel, on top of the track's own.
    out_route_gain: [AtomicU32; MAX_ROUTE_CHANNELS],
    /// Channels the track decodes, stretches and runs its effects at, `0` follows the bus. A stereo
    /// file on an eight channel bus stays a stereo job this way until the final sum.
    src_channels: AtomicU16,
    /// The fade ramp asked for on this track, a multiplier of its own on top of the gain.
    fade: FadeShared,
}

impl TrackShared {
    /// Creates a parameter block at unity gain, stopped, unmuted, unsoloed.
    pub fn new() -> Self {
        Self {
            state: AtomicU8::new(TrackState::Stopped as u8),
            gain_bits: AtomicU32::new(1.0f32.to_bits()),
            pan_bits: AtomicU32::new(0.0f32.to_bits()),
            muted: AtomicBool::new(false),
            soloed: AtomicBool::new(false),
            tempo_ratio_bits: AtomicU32::new(1.0f32.to_bits()),
            pitch_semitones_bits: AtomicU32::new(0.0f32.to_bits()),
            stretch_flush_pending: AtomicBool::new(false),
            stretch_always_on: AtomicBool::new(false),
            stretch_pinned: AtomicBool::new(false),
            rendered_frames: AtomicU64::new(0),
            content_frames_bits: AtomicU64::new(0.0f64.to_bits()),
            jump_shift_frames: AtomicI64::new(0),
            peak_l_bits: AtomicU32::new(0.0f32.to_bits()),
            peak_r_bits: AtomicU32::new(0.0f32.to_bits()),
            pending_start_silence: AtomicU64::new(NO_START_SILENCE),
            gated: AtomicBool::new(true),
            follows_transport: AtomicBool::new(true),
            route_version: Seq::new(),
            route_len: AtomicUsize::new(0),
            route_map: std::array::from_fn(|_| AtomicU32::new(0)),
            out_route_len: AtomicUsize::new(0),
            out_route_map: std::array::from_fn(|_| AtomicI32::new(ROUTE_UNBOUND)),
            out_route_gain: std::array::from_fn(|_| AtomicU32::new(1.0f32.to_bits())),
            src_channels: AtomicU16::new(0),
            fade: FadeShared::new(),
        }
    }

    /// The track's fade ramp: ask it to move, see when it got there.
    #[inline]
    pub fn fade(&self) -> &FadeShared {
        &self.fade
    }

    /// Sends source channel `i` to bus channel `map[i]`; the rest of the bus gets nothing from this
    /// track. An empty map is [`TrackShared::clear_output_channel_map`], anything past
    /// [`MAX_ROUTE_CHANNELS`] is ignored. Clears a route set by [`TrackShared::set_output_route`].
    pub fn set_output_channel_map(&self, map: &[u32]) {
        self.write_routing(|| {
            let n = map.len().min(MAX_ROUTE_CHANNELS);
            for (i, &v) in map.iter().take(n).enumerate() {
                self.route_map[i].store(v, Ordering::Relaxed);
            }
            self.route_len.store(n, Ordering::Relaxed);
            self.out_route_len.store(0, Ordering::Relaxed);
        });
    }

    /// Back to straight through, source channel `i` on bus channel `i`.
    pub fn clear_output_channel_map(&self) {
        self.write_routing(|| self.route_len.store(0, Ordering::Relaxed));
    }

    /// Copies the map into `out` and returns its length, `0` when there is none.
    #[inline]
    pub fn load_output_channel_map(&self, out: &mut [u32; MAX_ROUTE_CHANNELS]) -> usize {
        let mut snapshot = RouteSnapshot::new();
        self.load_routing(&mut snapshot);
        *out = snapshot.map;
        snapshot.map_len
    }

    /// Bus channel `dst` takes source channel `map[dst]` at `gain[dst]`, [`ROUTE_UNBOUND`] leaves it
    /// alone. Two of them may name the same source, which is what the other form can't do.
    ///
    /// Missing gains are unity, an empty `map` clears the route, and anything past
    /// [`MAX_ROUTE_CHANNELS`] is ignored. Clears the map of [`TrackShared::set_output_channel_map`].
    pub fn set_output_route(&self, map: &[i32], gain: Option<&[f32]>) {
        self.write_routing(|| {
            let n = map.len().min(MAX_ROUTE_CHANNELS);
            for (dst, &src) in map.iter().take(n).enumerate() {
                self.out_route_map[dst].store(src, Ordering::Relaxed);
                let g = gain.and_then(|g| g.get(dst)).copied().unwrap_or(1.0);
                self.out_route_gain[dst].store(g.to_bits(), Ordering::Relaxed);
            }
            self.out_route_len.store(n, Ordering::Relaxed);
            self.route_len.store(0, Ordering::Relaxed);
        });
    }

    /// Back to straight through.
    pub fn clear_output_route(&self) {
        self.write_routing(|| self.out_route_len.store(0, Ordering::Relaxed));
    }

    /// Reads both tables into `out`. `false` when they were being rewritten: `out` keeps what it had,
    /// and a block of stale routing beats a block of wrong routing. Audio thread, once per block.
    #[inline]
    pub fn load_routing(&self, out: &mut RouteSnapshot) -> bool {
        let fresh = self.route_version.read(|| {
            let mut fresh = RouteSnapshot::new();
            fresh.map_len = self
                .route_len
                .load(Ordering::Relaxed)
                .min(MAX_ROUTE_CHANNELS);
            for i in 0..fresh.map_len {
                fresh.map[i] = self.route_map[i].load(Ordering::Relaxed);
            }

            fresh.route_len = self
                .out_route_len
                .load(Ordering::Relaxed)
                .min(MAX_ROUTE_CHANNELS);
            for dst in 0..fresh.route_len {
                fresh.route[dst] = self.out_route_map[dst].load(Ordering::Relaxed);
                fresh.gain[dst] = f32::from_bits(self.out_route_gain[dst].load(Ordering::Relaxed));
            }
            fresh
        });
        if let Some(fresh) = fresh {
            *out = fresh;
        }
        fresh.is_some()
    }

    /// One writer at a time, like every other setting here.
    fn write_routing(&self, edit: impl FnOnce()) {
        self.route_version.write(edit);
    }

    /// `0` when the track follows the bus.
    #[inline]
    pub fn source_channels(&self) -> u16 {
        self.src_channels.load(Ordering::Relaxed)
    }

    /// Keeps [`source_channels`](Self::source_channels) in step. Doesn't move the track, that
    /// takes [`MixerController::set_source_channels`](super::MixerController::set_source_channels).
    #[inline]
    pub(crate) fn store_source_channels(&self, channels: u16) {
        self.src_channels.store(channels, Ordering::Relaxed);
    }

    #[inline]
    pub fn state(&self) -> TrackState {
        TrackState::from_u8(self.state.load(Ordering::Acquire))
    }

    /// Sets the playback state. Whatever was set on the track before a start is there when the
    /// audio thread sees it playing, start silence above all.
    #[inline]
    pub fn set_state(&self, state: TrackState) {
        self.state.store(state as u8, Ordering::Release);
    }

    #[inline]
    pub fn gain(&self) -> f32 {
        f32::from_bits(self.gain_bits.load(Ordering::Relaxed))
    }

    /// Linear, negative ends up at zero.
    #[inline]
    pub fn set_gain(&self, gain: f32) {
        self.gain_bits
            .store(gain.max(0.0).to_bits(), Ordering::Relaxed);
    }

    /// -1.0 left, +1.0 right.
    #[inline]
    pub fn pan(&self) -> f32 {
        f32::from_bits(self.pan_bits.load(Ordering::Relaxed))
    }

    /// Clamped to `[-1.0, +1.0]`.
    #[inline]
    pub fn set_pan(&self, pan: f32) {
        self.pan_bits
            .store(pan.clamp(-1.0, 1.0).to_bits(), Ordering::Relaxed);
    }

    #[inline]
    pub fn muted(&self) -> bool {
        self.muted.load(Ordering::Relaxed)
    }

    #[inline]
    pub fn set_muted(&self, muted: bool) {
        self.muted.store(muted, Ordering::Relaxed);
    }

    #[inline]
    pub fn soloed(&self) -> bool {
        self.soloed.load(Ordering::Relaxed)
    }

    #[inline]
    pub fn set_soloed(&self, soloed: bool) {
        self.soloed.store(soloed, Ordering::Relaxed);
    }

    #[inline]
    pub fn tempo_ratio(&self) -> f32 {
        f32::from_bits(self.tempo_ratio_bits.load(Ordering::Relaxed))
    }

    /// Clamped to `0.25..=4.0`. The first change away from unity also latches the stretch stage on.
    #[inline]
    pub fn set_tempo_ratio(&self, ratio: f32) {
        let clamped = ratio.clamp(0.25, 4.0);
        self.tempo_ratio_bits
            .store(clamped.to_bits(), Ordering::Relaxed);
        if (clamped - 1.0).abs() > 1e-4 {
            self.stretch_always_on.store(true, Ordering::Relaxed);
        }
    }

    #[inline]
    pub fn pitch_semitones(&self) -> f32 {
        f32::from_bits(self.pitch_semitones_bits.load(Ordering::Relaxed))
    }

    /// Clamped to `-24.0..=24.0`, latches the stretch stage the same way.
    #[inline]
    pub fn set_pitch_semitones(&self, semitones: f32) {
        let clamped = semitones.clamp(-24.0, 24.0);
        self.pitch_semitones_bits
            .store(clamped.to_bits(), Ordering::Relaxed);
        if clamped.abs() > 1e-4 {
            self.stretch_always_on.store(true, Ordering::Relaxed);
        }
    }

    /// Asks for the stretch stage to be emptied before the next block, for a seek.
    #[inline]
    pub fn request_stretch_flush(&self) {
        self.stretch_flush_pending.store(true, Ordering::Relaxed);
    }

    /// The request above, taken once by the audio thread.
    #[inline]
    pub fn take_stretch_flush(&self) -> bool {
        self.stretch_flush_pending.swap(false, Ordering::Relaxed)
    }

    /// Is the stretch stage kept running at unity too?
    #[inline]
    pub fn stretch_always_on(&self) -> bool {
        self.stretch_always_on.load(Ordering::Relaxed)
    }

    /// Normally the first tempo or pitch change does this by itself.
    #[inline]
    pub fn set_stretch_always_on(&self, on: bool) {
        self.stretch_always_on.store(on, Ordering::Relaxed);
    }

    /// Is it kept running for the track's whole life?
    #[inline]
    pub fn stretch_pinned(&self) -> bool {
        self.stretch_pinned.load(Ordering::Relaxed)
    }

    /// For a source that can be stretched, called when it binds the track. Turns the stage on right
    /// away as well.
    #[inline]
    pub fn set_stretch_pinned(&self, on: bool) {
        self.stretch_pinned.store(on, Ordering::Relaxed);
        if on {
            self.stretch_always_on.store(true, Ordering::Relaxed);
        }
    }

    /// Output frames since the last seek or source swap.
    #[inline]
    pub fn rendered_frames(&self) -> u64 {
        self.rendered_frames.load(Ordering::Relaxed)
    }

    #[inline]
    pub fn add_rendered_frames(&self, frames: u64) {
        self.rendered_frames.fetch_add(frames, Ordering::Relaxed);
    }

    /// Back to zero, the jumps with it.
    #[inline]
    pub fn reset_rendered_frames(&self) {
        self.rendered_frames.store(0, Ordering::Relaxed);
        self.jump_shift_frames.store(0, Ordering::Relaxed);
    }

    /// See [`TrackShared::jump_shift_frames`].
    #[inline]
    pub fn jump_shift_frames(&self) -> i64 {
        self.jump_shift_frames.load(Ordering::Relaxed)
    }

    /// A jump of `content` frames the source carried out at `tempo`: the content position
    /// takes it as it is, the project position at the tempo's rate.
    #[inline]
    pub(crate) fn add_jump(&self, content: i64, tempo: f32) {
        self.add_content_frames(content as f64);
        let project = (content as f64 / tempo.max(f32::EPSILON) as f64).round() as i64;
        self.jump_shift_frames.fetch_add(project, Ordering::Relaxed);
    }

    /// Position in the source, tempo included.
    #[inline]
    pub fn content_frames(&self) -> f64 {
        f64::from_bits(self.content_frames_bits.load(Ordering::Relaxed))
    }

    /// Audio thread only, `frames` is output frames times the tempo.
    #[inline]
    pub fn add_content_frames(&self, frames: f64) {
        let next = f64::from_bits(self.content_frames_bits.load(Ordering::Relaxed)) + frames;
        self.content_frames_bits
            .store(next.to_bits(), Ordering::Relaxed);
    }

    /// Goes together with [`TrackShared::reset_rendered_frames`].
    #[inline]
    pub fn reset_content_frames(&self) {
        self.content_frames_bits
            .store(0.0f64.to_bits(), Ordering::Relaxed);
    }

    #[inline]
    pub fn peak_l(&self) -> f32 {
        f32::from_bits(self.peak_l_bits.load(Ordering::Relaxed))
    }

    #[inline]
    pub fn peak_r(&self) -> f32 {
        f32::from_bits(self.peak_r_bits.load(Ordering::Relaxed))
    }

    #[inline]
    pub fn store_peaks(&self, left: f32, right: f32) {
        self.peak_l_bits.store(left.to_bits(), Ordering::Relaxed);
        self.peak_r_bits.store(right.to_bits(), Ordering::Relaxed);
    }

    /// Holds the track silent for `frames` once it plays, without touching its source. That is how a
    /// track starts later than the rest.
    #[inline]
    pub fn request_start_silence(&self, frames: u64) {
        self.pending_start_silence
            .store(frames.min(NO_START_SILENCE - 1), Ordering::Relaxed);
    }

    /// The request above, taken once by the audio thread.
    #[inline]
    pub fn take_start_silence(&self) -> Option<u64> {
        let frames = self
            .pending_start_silence
            .swap(NO_START_SILENCE, Ordering::Relaxed);
        (frames != NO_START_SILENCE).then_some(frames)
    }

    /// See [`MixerShared::arm_resume_gate`](super::MixerShared::arm_resume_gate).
    #[inline]
    pub fn set_gated(&self, gated: bool) {
        self.gated.store(gated, Ordering::Relaxed);
    }

    #[inline]
    pub fn gated(&self) -> bool {
        self.gated.load(Ordering::Relaxed)
    }

    /// See [`TrackShared::follows_transport`]. Flip it before the track ever plays.
    #[inline]
    pub fn set_follows_transport(&self, follows: bool) {
        self.follows_transport.store(follows, Ordering::Relaxed);
    }

    #[inline]
    pub fn follows_transport(&self) -> bool {
        self.follows_transport.load(Ordering::Relaxed)
    }

    /// The transport's own state change: a track it doesn't own keeps what it has.
    #[inline]
    pub(crate) fn set_transport_state(&self, state: TrackState) {
        if self.follows_transport() {
            self.set_state(state);
        }
    }
}

impl Default for TrackShared {
    fn default() -> Self {
        Self::new()
    }
}

/// Plugin delay compensation: holds the track back so it lines up with the one whose effects have
/// the most latency. The mixer works out how much, zero is a plain passthrough.
///
/// The ring for a new delay comes with the command, built on the control thread; the old one goes
/// back the same way.
pub(crate) struct PdcDelay {
    /// Interleaved, one frame longer than the delay. Empty at zero delay.
    ring: Vec<f32>,
    /// What the ring is laid out for right now.
    channels: usize,
    write_frame: usize,
    delay_frames: usize,
}

impl PdcDelay {
    fn new() -> Self {
        Self {
            ring: Vec::new(),
            channels: 0,
            write_frame: 0,
            delay_frames: 0,
        }
    }

    /// The ring `frames` of delay need on a track up to `channels` wide.
    pub(crate) fn ring_for(frames: u32, channels: u16) -> Vec<f32> {
        match frames {
            0 => Vec::new(),
            n => vec![0.0; (n as usize + 1) * channels as usize],
        }
    }

    /// Changes the delay, on a fresh `ring` (see [`Self::ring_for`]). Hands back the one out of use so
    /// it can be freed elsewhere; its history belongs to the old length.
    fn set_delay(&mut self, frames: usize, ring: Vec<f32>) -> Vec<f32> {
        if frames == self.delay_frames {
            return ring;
        }
        self.delay_frames = frames;
        self.write_frame = 0;
        std::mem::replace(&mut self.ring, ring)
    }

    /// Same delay on a wider ring, the old one is left in `ring`.
    fn swap_ring(&mut self, ring: &mut Vec<f32>) {
        std::mem::swap(&mut self.ring, ring);
        self.write_frame = 0;
    }

    /// Forgets the history, keeps the length.
    fn reset(&mut self) {
        self.write_frame = 0;
        self.ring.iter_mut().for_each(|s| *s = 0.0);
    }

    fn process(&mut self, buf: &mut [f32], channels: u16) {
        let d = self.delay_frames;
        if d == 0 {
            return;
        }
        let ch = (channels as usize).max(1);
        let cap = d + 1;
        if self.channels != ch {
            self.channels = ch;
            self.reset();
        }
        // Only a track driven without a controller gets here.
        if self.ring.len() < cap * ch {
            self.ring.resize(cap * ch, 0.0);
        }

        let frames = buf.len() / ch;
        for f in 0..frames {
            let read_frame = (self.write_frame + cap - d) % cap;
            for c in 0..ch {
                let delayed = self.ring[read_frame * ch + c];
                self.ring[self.write_frame * ch + c] = buf[f * ch + c];
                buf[f * ch + c] = delayed;
            }
            self.write_frame = (self.write_frame + 1) % cap;
        }
    }
}

/// How many channels a track works at, along with what it needs for that.
pub struct SourceWidth {
    /// `0` follows the bus.
    pub(crate) channels: u16,
    /// Only there when the track wasn't built for this many.
    pub(crate) wider: Option<Box<WiderBuffers>>,
}

/// Everything on a track that grows with its channel count, built on the control thread. The
/// audio thread swaps it with what the track has, so the same box carries the old ones back.
pub struct WiderBuffers {
    scratch: Vec<f32>,
    stretch: super::stretch::TrackStretch,
    /// For the delay the track has at that point.
    pdc_ring: Vec<f32>,
    /// By effect id, for those already on the track.
    effects: Vec<(u64, Box<dyn Effect>)>,
}

impl WiderBuffers {
    pub(crate) fn new(
        track_id: u64,
        sample_rate: f32,
        channels: u16,
        max_samples: usize,
        pdc_ring: Vec<f32>,
        mut effects: Vec<(u64, Box<dyn Effect>)>,
    ) -> Self {
        for (_, effect) in &mut effects {
            effect.prepare(channels, max_samples);
        }
        Self {
            scratch: vec![0.0; max_samples],
            stretch: super::stretch::TrackStretch::new(
                sample_rate,
                channels,
                max_samples,
                track_id,
            ),
            pdc_ring,
            effects,
        }
    }
}

/// One track of a [`super::MultiTrackMixer`], owned by the audio thread.
///
/// Every block it reads its source, runs the effects and adds the result to the output. The
/// control thread reaches it through [`Track::shared`].
pub struct Track {
    /// Never reused within a mixer.
    pub id: u64,
    pub shared: Arc<TrackShared>,
    pub effects: EffectChain,
    /// Channels the track works at, `0` follows the bus.
    width: u16,
    /// `None` is silence.
    source: Option<Box<dyn TrackSource>>,
    /// The track is worked on in here before it goes into the mix.
    scratch: Vec<f32>,
    level: LevelRamp,
    /// Per-track time-stretch / pitch-shift stage; applies the track's tempo and pitch to the
    /// source audio via SoundTouch, or bypasses transparently at unity.
    stretch: super::stretch::TrackStretch,
    /// Lines the track up with the slowest one.
    pdc: PdcDelay,
    /// Frames of start silence still to go.
    start_silence_remaining: u64,
    /// How long the track has been at unity with the stretch stage latched on.
    unity_run_frames: u64,
    /// When that is long enough to let the latch go, about a second.
    unlatch_after_frames: u64,
    /// Listens in before and after the effects, for an analyser.
    fx_tap: Option<FxTap>,
    /// The last routing that came through clean, for when the next read doesn't.
    routing: RouteSnapshot,
    /// Has it rendered since it last went quiet? If not, gain and pan snap instead of sliding.
    entered: bool,
    /// The fade in flight, ahead of gain and pan.
    fade: FadeStage,
}

/// About -80 dBFS. Below it nobody hears the stretch stage's tail being dropped.
const UNLATCH_SILENCE_EPS: f32 = 1.0e-4;

/// Tempo and pitch closer to unity than this need no stretching.
const UNITY_EPS: f32 = 1.0e-4;

/// Sums a track's block into the bus and returns its peaks.
///
/// A destination-indexed route wins over the source-indexed map; with neither, channels go
/// straight through as far as the two widths have them in common.
fn sum_into_bus(
    bus: &mut [f32],
    bus_ch: usize,
    buf: &[f32],
    src_ch: usize,
    routing: &RouteSnapshot,
    level: &mut LevelRamp,
) -> Peaks {
    let mut peaks = Peaks::default();

    // Nothing to scale and nowhere else to go: one flat add, the compiler vectorises it.
    if routing.route_len == 0 && routing.map_len == 0 && src_ch == bus_ch && level.is_neutral() {
        for (o, s) in bus.iter_mut().zip(buf) {
            *o += s;
        }
        for frame in buf.chunks(src_ch) {
            peaks.add(frame, FrameLevel::UNITY);
        }
        return peaks;
    }

    let mut next_level = level.frames();
    let frames = bus.chunks_mut(bus_ch).zip(buf.chunks(src_ch));
    if routing.route_len > 0 {
        let route = &routing.route[..routing.route_len];
        for (out, frame) in frames {
            let level = next_level();
            let pulls = out.iter_mut().zip(route).zip(&routing.gain);
            for (dst, ((o, &src), trim)) in pulls.enumerate() {
                let Some((src, s)) = usize::try_from(src)
                    .ok()
                    .and_then(|src| Some((src, frame.get(src)?)))
                else {
                    continue;
                };
                // Pan goes by the source channel, wherever on the bus it lands. A mono track
                // has no right of its own, there the sides of the destination pairs count.
                let side = if src_ch == 1 { dst % 2 } else { src };
                *o += s * level.gain * level.pan(side) * trim;
            }
            peaks.add(frame, level);
        }
    } else if routing.map_len > 0 {
        let map = &routing.map[..routing.map_len];
        for (out, frame) in frames {
            let level = next_level();
            for (c, (s, &dst)) in frame.iter().zip(map).enumerate() {
                if let Some(o) = out.get_mut(dst as usize) {
                    *o += s * level.gain * level.pan(c);
                }
            }
            peaks.add(frame, level);
        }
    } else {
        for (out, frame) in frames {
            let level = next_level();
            for (c, (o, s)) in out.iter_mut().zip(frame).enumerate() {
                *o += s * level.gain * level.pan(c);
            }
            peaks.add(frame, level);
        }
    }
    peaks
}

impl Track {
    /// An idle track. `channels` is the bus width, so the stretch stage is built and sized here rather
    /// than on the audio thread at the first tempo change.
    pub fn new(id: u64, sample_rate: f32, channels: u16, max_buffer_size: usize) -> Self {
        let shared = Arc::new(TrackShared::new());
        let level = LevelRamp::new(shared.gain(), shared.pan(), sample_rate, GAIN_SMOOTH_MS);
        // The source brings its own width later. Stereo is the least to be ready for, mono bus
        // or not.
        let width = channels.max(2);
        let samples = max_buffer_size.div_ceil(channels.max(1) as usize) * width as usize;
        Self {
            id,
            shared,
            effects: EffectChain::with_capacity(MAX_EFFECTS_PER_TRACK),
            width: 0,
            source: None,
            scratch: vec![0.0f32; samples],
            level,
            stretch: super::stretch::TrackStretch::new(sample_rate, width, samples, id),
            pdc: PdcDelay::new(),
            start_silence_remaining: 0,
            unity_run_frames: 0,
            unlatch_after_frames: (sample_rate as u64).max(1),
            fx_tap: None,
            routing: RouteSnapshot::new(),
            entered: false,
            fade: FadeStage::new(),
        }
    }

    /// The track sits this block out. When it comes back it starts on the gain and pan it was given
    /// meanwhile.
    #[inline]
    pub(crate) fn stand_down(&mut self) {
        self.entered = false;
    }

    /// No source counts as ready: there is nothing to wait for.
    #[inline]
    pub(crate) fn source_ready(&mut self) -> bool {
        self.source.as_mut().is_none_or(|s| s.ready())
    }

    /// Returns the delay line that went out of use, for the caller to retire.
    pub(crate) fn set_pdc_delay(&mut self, frames: u32, ring: Vec<f32>) -> Vec<f32> {
        self.pdc.set_delay(frames as usize, ring)
    }

    /// Moves the track to another width, for the caller to retire what it has outgrown.
    pub(crate) fn set_width(&mut self, width: SourceWidth) -> Option<Box<WiderBuffers>> {
        self.width = width.channels;
        let mut wider = width.wider?;

        std::mem::swap(&mut self.scratch, &mut wider.scratch);
        std::mem::swap(&mut self.stretch, &mut wider.stretch);
        self.pdc.swap_ring(&mut wider.pdc_ring);
        for (id, spare) in &mut wider.effects {
            if let Some(effect) = self.effects.effect_mut_by_id(*id) {
                effect.take_buffers(spare.as_mut());
            }
        }
        Some(wider)
    }

    /// Sets the width of a track you own yourself. Wider than it was built for, the next block
    /// grows the buffers.
    pub fn set_source_channels(&mut self, channels: u16) {
        self.width = channels;
        self.shared.store_source_channels(channels);
    }

    pub(crate) fn fx_tap_slot(&mut self) -> &mut Option<FxTap> {
        &mut self.fx_tap
    }

    /// Swaps the source and drops the old one on the spot. The position starts over.
    pub fn set_source(&mut self, source: Option<Box<dyn TrackSource>>) {
        drop(self.replace_source(source));
    }

    /// Same, but hands the old source back: on the audio thread it must not be freed here.
    pub fn replace_source(
        &mut self,
        source: Option<Box<dyn TrackSource>>,
    ) -> Option<Box<dyn TrackSource>> {
        self.shared.reset_rendered_frames();
        self.shared.reset_content_frames();
        self.stretch.clear();
        std::mem::replace(&mut self.source, source)
    }

    /// Does it play in this block? With any track soloed, only the soloed ones do.
    #[inline]
    pub fn is_active(&self, any_soloed: bool) -> bool {
        self.shared.state() == TrackState::Playing
            && !self.shared.muted()
            && (!any_soloed || self.shared.soloed())
    }

    /// Renders a block and adds it to `output`, on top of what the other tracks put there.
    ///
    /// The track works at its own width all the way, only the last step goes up to the bus.
    /// A block bigger than the mixer was built for grows the scratch, once.
    #[inline]
    pub(crate) fn process_additive(&mut self, output: &mut [f32], channels: u16) {
        let ch = channels.max(1) as usize;
        let src_ch = match self.width {
            0 => ch,
            n => n as usize,
        };

        let silent = self.start_silence(output.len() / ch);
        let frames = output.len() / ch - silent;
        if frames == 0 {
            // The position stands still too, until the track comes in.
            self.shared.store_peaks(0.0, 0.0);
            return;
        }

        if self.scratch.len() < frames * src_ch {
            self.scratch.resize(frames * src_ch, 0.0);
        }
        let (tempo, idling) = self.read_source(frames * src_ch, src_ch as u16);

        let buf = &mut self.scratch[..frames * src_ch];
        if let Some(tap) = self.fx_tap.as_mut() {
            tap.write_pre(buf);
        }
        self.effects.process_all(buf, src_ch as u16);
        if let Some(tap) = self.fx_tap.as_mut() {
            tap.write_post(buf);
        }
        self.pdc.process(buf, src_ch as u16);
        // After the effects, so their tails fade along and the meters read what is heard.
        self.fade.apply(&self.shared.fade, buf, src_ch);

        // Coming in there is nothing to slide from. That slide would be a 5 ms fade down from
        // unity, and a metronome muted before playback spends it playing its downbeat.
        let (gain, pan) = (self.shared.gain(), self.shared.pan());
        if self.entered {
            self.level.set_target(gain, pan);
        } else {
            self.level.snap(gain, pan);
            self.entered = true;
        }

        self.shared.load_routing(&mut self.routing);
        let bus = &mut output[silent * ch..][..frames * ch];
        let mut peaks = sum_into_bus(bus, ch, buf, src_ch, &self.routing, &mut self.level);
        if src_ch == 1 {
            peaks = peaks.mono();
        }
        self.shared.store_peaks(peaks.left, peaks.right);

        self.release_idle_stretch(idling, frames, peaks);
        self.shared.add_rendered_frames(frames as u64);
        self.shared.add_content_frames(frames as f64 * tempo as f64);
    }

    /// How many frames at the head of this block belong to the start silence.
    fn start_silence(&mut self, block: usize) -> usize {
        if let Some(n) = self.shared.take_start_silence() {
            self.start_silence_remaining = n;
        }
        let silent = self.start_silence_remaining.min(block as u64);
        self.start_silence_remaining -= silent;
        silent as usize
    }

    /// Fills the scratch from the source, through the stretch stage when it's needed, and pads
    /// what is missing with silence. Returns the tempo it went by, and whether the stretch stage
    /// ran only because it is latched on.
    fn read_source(&mut self, samples: usize, src_channels: u16) -> (f32, bool) {
        // A seek: what the stretch and the delay line still hold is from before the jump.
        if self.shared.take_stretch_flush() {
            self.stretch.clear();
            self.pdc.reset();
        }

        let tempo = self.shared.tempo_ratio();
        let pitch = self.shared.pitch_semitones();
        let latched = self.shared.stretch_always_on();
        let pinned = self.shared.stretch_pinned();
        let at_unity = (tempo - 1.0).abs() <= UNITY_EPS && pitch.abs() <= UNITY_EPS;

        let buf = &mut self.scratch[..samples];
        let read = match self.source.as_mut() {
            None => 0,
            Some(_) if pinned || latched || !at_unity => {
                self.stretch
                    .fill(&mut self.source, buf, src_channels, tempo, pitch)
            }
            Some(src) => src.read(buf),
        };
        buf[read..].fill(0.0);

        let jumped = self.source.as_mut().map_or(0, |s| s.take_jump());
        if jumped != 0 {
            self.shared.add_jump(jumped, tempo);
        }
        (tempo, latched && at_unity && !pinned)
    }

    /// Lets the stretch latch go once the track has idled at unity long enough and is quiet, so
    /// one tempo nudge doesn't cost WSOLA and its latency for good. The next change latches it
    /// again.
    fn release_idle_stretch(&mut self, idling: bool, frames: usize, peaks: Peaks) {
        if !idling {
            self.unity_run_frames = 0;
            return;
        }
        self.unity_run_frames = self.unity_run_frames.saturating_add(frames as u64);
        if self.unity_run_frames >= self.unlatch_after_frames
            && peaks.left < UNLATCH_SILENCE_EPS
            && peaks.right < UNLATCH_SILENCE_EPS
        {
            self.shared.set_stretch_always_on(false);
            self.stretch.clear();
            self.unity_run_frames = 0;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Minimal source that always fills its output with a constant sample value.
    struct ConstSource(f32);

    impl TrackSource for ConstSource {
        fn read(&mut self, out: &mut [f32]) -> usize {
            for s in out.iter_mut() {
                *s = self.0;
            }
            out.len()
        }
    }

    #[test]
    fn rendered_frames_advances_by_output_frame_count() {
        let mut track = Track::new(1, 48_000.0, 2, 64);
        track.set_source(Some(Box::new(ConstSource(0.5))));
        track.shared.set_state(TrackState::Playing);

        let mut out = vec![0.0f32; 8]; // 4 stereo frames
        track.process_additive(&mut out, 2);
        assert_eq!(track.shared.rendered_frames(), 4);

        track.process_additive(&mut out, 2);
        assert_eq!(track.shared.rendered_frames(), 8);
    }

    #[test]
    fn rendered_frames_advances_even_on_underrun_silence() {
        // A playing track with no source still advances its rendered position
        // (it renders silence), matching the legacy silence-fill behavior.
        let mut track = Track::new(2, 48_000.0, 2, 64);
        track.shared.set_state(TrackState::Playing);

        let mut out = vec![0.0f32; 8];
        track.process_additive(&mut out, 2);
        assert_eq!(track.shared.rendered_frames(), 4);
    }

    #[test]
    fn source_swap_resets_rendered_frames() {
        let mut track = Track::new(3, 48_000.0, 2, 64);
        track.set_source(Some(Box::new(ConstSource(0.5))));
        track.shared.set_state(TrackState::Playing);

        let mut out = vec![0.0f32; 8];
        track.process_additive(&mut out, 2);
        assert_eq!(track.shared.rendered_frames(), 4);

        // Swapping the source restarts the rendered position at zero.
        let _prev = track.replace_source(Some(Box::new(ConstSource(0.25))));
        assert_eq!(track.shared.rendered_frames(), 0);

        track.set_source(None);
        assert_eq!(track.shared.rendered_frames(), 0);
    }

    #[test]
    fn content_frames_track_rendered_at_unity_tempo() {
        // At unity tempo the content position advances identically to the rendered
        // (output) position: one content frame per output frame.
        let mut track = Track::new(10, 48_000.0, 2, 64);
        track.set_source(Some(Box::new(ConstSource(0.5))));
        track.shared.set_state(TrackState::Playing);

        let mut out = vec![0.0f32; 8]; // 4 stereo frames
        track.process_additive(&mut out, 2);
        assert_eq!(track.shared.rendered_frames(), 4);
        assert_eq!(track.shared.content_frames(), 4.0);

        track.process_additive(&mut out, 2);
        assert_eq!(track.shared.rendered_frames(), 8);
        assert_eq!(track.shared.content_frames(), 8.0);
    }

    #[test]
    fn content_frames_scale_with_tempo_while_rendered_stays_realtime() {
        // At tempo 1.5 the rendered (output/wall-clock) position still advances by the
        // output frame count, but the content position advances 1.5× as fast, integrating
        // the source content consumed by the time-stretch — the tempo-aware `Position`.
        let mut track = Track::new(11, 48_000.0, 2, 64);
        track.set_source(Some(Box::new(ConstSource(0.5))));
        track.shared.set_state(TrackState::Playing);
        track.shared.set_tempo_ratio(1.5);

        let mut out = vec![0.0f32; 8]; // 4 stereo frames
        track.process_additive(&mut out, 2);
        assert_eq!(track.shared.rendered_frames(), 4);
        assert!((track.shared.content_frames() - 6.0).abs() < 1e-9);

        // A live tempo change integrates piecewise: the next block adds 4 × 0.5 = 2.
        track.shared.set_tempo_ratio(0.5);
        track.process_additive(&mut out, 2);
        assert_eq!(track.shared.rendered_frames(), 8);
        assert!((track.shared.content_frames() - 8.0).abs() < 1e-9);
    }

    #[test]
    fn source_swap_and_reset_zero_content_frames() {
        let mut track = Track::new(12, 48_000.0, 2, 64);
        track.set_source(Some(Box::new(ConstSource(0.5))));
        track.shared.set_state(TrackState::Playing);
        track.shared.set_tempo_ratio(1.25);

        let mut out = vec![0.0f32; 8];
        track.process_additive(&mut out, 2);
        assert!(track.shared.content_frames() > 0.0);

        let _prev = track.replace_source(Some(Box::new(ConstSource(0.25))));
        assert_eq!(track.shared.content_frames(), 0.0);

        track.process_additive(&mut out, 2);
        assert!(track.shared.content_frames() > 0.0);
        track.shared.reset_content_frames();
        assert_eq!(track.shared.content_frames(), 0.0);
    }

    #[test]
    fn output_channel_map_routes_and_silences_unmapped() {
        // 4-channel output bus; route the source onto physical output channels 2 and 3.
        let mut track = Track::new(20, 48_000.0, 4, 64);
        track.set_source(Some(Box::new(ConstSource(0.5))));
        track.shared.set_state(TrackState::Playing);
        track.shared.set_output_channel_map(&[2, 3]);

        let mut out = vec![0.0f32; 8]; // 2 quad frames
        track.process_additive(&mut out, 4);

        // Unmapped channels (0, 1) receive nothing; mapped channels (2, 3) get the source.
        for frame in out.chunks(4) {
            assert_eq!(frame[0], 0.0);
            assert_eq!(frame[1], 0.0);
            assert_eq!(frame[2], 0.5);
            assert_eq!(frame[3], 0.5);
        }
    }

    #[test]
    fn output_channel_map_is_additive_across_tracks() {
        // Two tracks routed to disjoint output channels must not overwrite each other's
        // contribution — the additive-mix contract must hold through the routing path.
        let mut a = Track::new(22, 48_000.0, 4, 64);
        a.set_source(Some(Box::new(ConstSource(0.25))));
        a.shared.set_state(TrackState::Playing);
        a.shared.set_output_channel_map(&[0, 1]);

        let mut b = Track::new(23, 48_000.0, 4, 64);
        b.set_source(Some(Box::new(ConstSource(0.75))));
        b.shared.set_state(TrackState::Playing);
        b.shared.set_output_channel_map(&[2, 3]);

        let mut out = vec![0.0f32; 4]; // 1 quad frame
        a.process_additive(&mut out, 4);
        b.process_additive(&mut out, 4);

        assert_eq!(out, vec![0.25, 0.25, 0.75, 0.75]);
    }

    #[test]
    fn output_route_fans_one_source_channel_out_to_several_buses() {
        // The whole point of the destination-indexed form: bus channels 0 and 2 both take
        // source channel 0, which the source-indexed map could never express.
        let mut track = Track::new(24, 48_000.0, 4, 64);
        track.set_source(Some(Box::new(ConstSource(0.5))));
        track.shared.set_state(TrackState::Playing);
        track
            .shared
            .set_output_route(&[0, ROUTE_UNBOUND, 0, 1], None);

        let mut out = vec![0.0f32; 8];
        track.process_additive(&mut out, 4);

        for frame in out.chunks(4) {
            assert_eq!(frame[0], 0.5);
            assert_eq!(frame[1], 0.0, "an unbound destination must stay silent");
            assert_eq!(frame[2], 0.5, "fan-out: same source, second destination");
            assert_eq!(frame[3], 0.5);
        }
    }

    #[test]
    fn unbound_destination_keeps_another_track_contribution() {
        // A destination this track does not name must be left alone, not zeroed — the
        // additive-mix contract has to survive the routing path.
        let mut a = Track::new(25, 48_000.0, 4, 64);
        a.set_source(Some(Box::new(ConstSource(0.25))));
        a.shared.set_state(TrackState::Playing);
        a.shared.set_output_route(&[0, ROUTE_UNBOUND], None);

        let mut b = Track::new(26, 48_000.0, 4, 64);
        b.set_source(Some(Box::new(ConstSource(0.75))));
        b.shared.set_state(TrackState::Playing);
        b.shared.set_output_route(&[ROUTE_UNBOUND, 1], None);

        let mut out = vec![0.0f32; 4];
        a.process_additive(&mut out, 4);
        b.process_additive(&mut out, 4);

        assert_eq!(out, vec![0.25, 0.75, 0.0, 0.0]);
    }

    #[test]
    fn output_route_gain_scales_per_destination() {
        let mut track = Track::new(27, 48_000.0, 4, 64);
        track.set_source(Some(Box::new(ConstSource(1.0))));
        track.shared.set_state(TrackState::Playing);
        track
            .shared
            .set_output_route(&[0, 0, 0], Some(&[1.0, 0.5, 0.25]));

        let mut out = vec![0.0f32; 4];
        track.process_additive(&mut out, 4);
        assert_eq!(&out[..3], &[1.0, 0.5, 0.25]);
    }

    #[test]
    fn narrow_track_on_a_wide_bus_matches_the_wide_render() {
        // E1: a stereo track set to its own width must land on a 4-channel bus exactly as a
        // bus-width track would — same samples, a quarter of the decode/effect work.
        let mut wide = Track::new(28, 48_000.0, 4, 64);
        wide.set_source(Some(Box::new(ConstSource(0.3))));
        wide.shared.set_state(TrackState::Playing);
        wide.shared.set_output_route(&[0, 1], None);

        let mut narrow = Track::new(29, 48_000.0, 4, 64);
        narrow.set_source(Some(Box::new(ConstSource(0.3))));
        narrow.shared.set_state(TrackState::Playing);
        narrow.set_source_channels(2);
        narrow.shared.set_output_route(&[0, 1], None);

        let mut a = vec![0.0f32; 16];
        let mut b = vec![0.0f32; 16];
        wide.process_additive(&mut a, 4);
        narrow.process_additive(&mut b, 4);

        assert_eq!(a, b);
    }

    #[test]
    fn narrow_track_without_a_route_is_the_identity_over_shared_channels() {
        let mut track = Track::new(32, 48_000.0, 4, 64);
        track.set_source(Some(Box::new(ConstSource(0.5))));
        track.shared.set_state(TrackState::Playing);
        track.set_source_channels(2);

        let mut out = vec![0.0f32; 8];
        track.process_additive(&mut out, 4);

        for frame in out.chunks(4) {
            assert_eq!(&frame[..2], &[0.5, 0.5]);
            assert_eq!(
                &frame[2..],
                &[0.0, 0.0],
                "no route, no reach past the source"
            );
        }
    }

    #[test]
    fn mono_track_fanned_out_to_a_pair_pans_across_it() {
        let mut track = Track::new(35, 48_000.0, 2, 64);
        track.set_source(Some(Box::new(ConstSource(0.5))));
        track.shared.set_state(TrackState::Playing);
        track.set_source_channels(1);
        track.shared.set_output_route(&[0, 0], None);

        let mut out = vec![0.0f32; 8];
        track.process_additive(&mut out, 2);
        assert!(out.iter().all(|&s| s == 0.5), "centred mono, got {out:?}");

        track.shared.set_pan(1.0);
        for _ in 0..2000 {
            out.fill(0.0);
            track.process_additive(&mut out, 2);
        }
        let (l, r) = (out[6], out[7]);
        assert!(l.abs() < 1e-3 && r > 0.5, "hard right, got {l} / {r}");
    }

    #[test]
    fn source_channels_pulls_only_its_own_width_from_the_source() {
        // The cost argument behind E1: a 2-channel track on a 4-channel bus must ask its
        // source for half as many samples as a bus-width track does.
        let block = 512usize;
        let wide_reads = Arc::new(AtomicU64::new(0));
        let mut wide = Track::new(33, 48_000.0, 4, block);
        wide.set_source(Some(Box::new(CountingSource {
            read_samples: wide_reads.clone(),
        })));
        wide.shared.set_state(TrackState::Playing);

        let narrow_reads = Arc::new(AtomicU64::new(0));
        let mut narrow = Track::new(34, 48_000.0, 4, block);
        narrow.set_source(Some(Box::new(CountingSource {
            read_samples: narrow_reads.clone(),
        })));
        narrow.shared.set_state(TrackState::Playing);
        narrow.set_source_channels(2);

        let mut out = vec![0.0f32; block];
        wide.process_additive(&mut out, 4);
        out.iter_mut().for_each(|s| *s = 0.0);
        narrow.process_additive(&mut out, 4);

        assert_eq!(wide_reads.load(Ordering::Relaxed), block as u64);
        assert_eq!(narrow_reads.load(Ordering::Relaxed), block as u64 / 2);
    }

    #[test]
    fn output_route_write_is_never_observed_half_finished() {
        // The audio thread snapshots the route while the control thread rewrites it, over and
        // over. It may see the old table or the new one, never a mix of the two.
        use std::sync::atomic::AtomicBool;

        let shared = Arc::new(TrackShared::new());
        shared.set_output_route(&[0, 1, 2, 3], None);

        let stop = Arc::new(AtomicBool::new(false));
        let writer = {
            let shared = Arc::clone(&shared);
            let stop = Arc::clone(&stop);
            std::thread::spawn(move || {
                while !stop.load(Ordering::Relaxed) {
                    shared.set_output_route(&[0, 1, 2, 3], None);
                    shared.set_output_route(&[3, 2, 1, 0], None);
                }
            })
        };

        let mut snapshot = RouteSnapshot::new();
        for _ in 0..200_000 {
            if !shared.load_routing(&mut snapshot) {
                continue;
            }
            assert_eq!(snapshot.route_len, 4);
            let route = &snapshot.route[..4];
            assert!(
                route == [0, 1, 2, 3] || route == [3, 2, 1, 0],
                "torn route observed: {route:?}"
            );
        }
        stop.store(true, Ordering::Relaxed);
        writer.join().unwrap();
    }

    #[test]
    fn cleared_output_channel_map_restores_identity() {
        let mut track = Track::new(21, 48_000.0, 2, 64);
        track.set_source(Some(Box::new(ConstSource(0.5))));
        track.shared.set_state(TrackState::Playing);
        track.shared.set_output_channel_map(&[1, 0]);
        track.shared.clear_output_channel_map();

        let mut out = vec![0.0f32; 4];
        track.process_additive(&mut out, 2);
        // With routing cleared the track sums straight through: every channel gets the source.
        assert!(out.iter().all(|&s| (s - 0.5).abs() < 1e-6));
    }

    /// Source that reports how many interleaved samples it has been asked for, so a test can
    /// prove tempo drives the source-consumption rate through the full render path.
    struct CountingSource {
        read_samples: Arc<AtomicU64>,
    }

    impl TrackSource for CountingSource {
        fn read(&mut self, out: &mut [f32]) -> usize {
            self.read_samples
                .fetch_add(out.len() as u64, Ordering::Relaxed);
            for (i, s) in out.iter_mut().enumerate() {
                *s = ((i % 32) as f32 / 32.0) - 0.5;
            }
            out.len()
        }
    }

    #[test]
    fn tempo_change_alters_source_consumption_through_full_path() {
        // Full-path proof that tempo is applied: at 2.0x tempo the render loop must pull
        // roughly twice as much source audio per output block as at unity. Before the stretch
        // stage was wired in, tempo was dead data and both counts were identical.
        let block = 1024usize; // 512 stereo frames
        let sr = 48_000.0;

        let unity = Arc::new(AtomicU64::new(0));
        let mut t_unity = Track::new(10, sr, 2, block);
        t_unity.set_source(Some(Box::new(CountingSource {
            read_samples: unity.clone(),
        })));
        t_unity.shared.set_state(TrackState::Playing);
        t_unity.shared.set_tempo_ratio(1.0);

        let fast = Arc::new(AtomicU64::new(0));
        let mut t_fast = Track::new(11, sr, 2, block);
        t_fast.set_source(Some(Box::new(CountingSource {
            read_samples: fast.clone(),
        })));
        t_fast.shared.set_state(TrackState::Playing);
        t_fast.shared.set_tempo_ratio(2.0);

        let mut out = vec![0.0f32; block];
        for _ in 0..16 {
            out.iter_mut().for_each(|s| *s = 0.0);
            t_unity.process_additive(&mut out, 2);
            out.iter_mut().for_each(|s| *s = 0.0);
            t_fast.process_additive(&mut out, 2);
        }

        // 2.0x tempo consumes markedly more input than unity for the same rendered output.
        let fast_read = fast.load(Ordering::Relaxed);
        let unity_read = unity.load(Ordering::Relaxed);
        assert!(
            fast_read as f64 > unity_read as f64 * 1.5,
            "tempo 2.0 should pull far more source than unity (fast={fast_read}, unity={unity_read})"
        );
    }

    #[test]
    fn always_on_routes_unity_through_stretch_but_default_bypasses() {
        let block = 1024usize;

        // Default (always-on off) at unity: bit-exact passthrough of the source.
        let mut bypass = Track::new(30, 48_000.0, 2, block);
        bypass.set_source(Some(Box::new(ConstSource(0.5))));
        bypass.shared.set_state(TrackState::Playing);
        let mut out = vec![0.0f32; block];
        bypass.process_additive(&mut out, 2);
        assert!(
            out.iter().all(|&v| (v - 0.5).abs() < 1e-6),
            "generic unity track must stay bit-exact passthrough"
        );

        // always-on at unity: the stage is transparent, so the samples look the same either way.
        // What gives it away is the source: filling a cold FIFO pulls several blocks where a
        // bypass pulls exactly one.
        let counted = Arc::new(AtomicU64::new(0));
        let mut always = Track::new(31, 48_000.0, 2, block);
        always.set_source(Some(Box::new(CountingSource {
            read_samples: Arc::clone(&counted),
        })));
        always.shared.set_state(TrackState::Playing);
        always.shared.set_stretch_always_on(true);
        let mut out2 = vec![0.0f32; block];
        always.process_additive(&mut out2, 2);
        assert!(
            counted.load(Ordering::Relaxed) > block as u64,
            "always-on unity track must route through the stretch, not passthrough"
        );
    }

    #[test]
    fn always_on_unlatches_after_sustained_quiet_unity() {
        // A track that latched always-on (e.g. a one-off tempo change or a transient network-sync
        // nudge) but then sits at unity over a quiet passage must drop the latch, returning to the
        // cheaper bypass path. Releasing during silence keeps it click-free.
        let block = 1024usize; // 512 stereo frames per block
        let mut track = Track::new(60, 48_000.0, 2, block);
        track.set_source(Some(Box::new(ConstSource(0.0)))); // silent source
        track.shared.set_state(TrackState::Playing);
        track.shared.set_stretch_always_on(true);
        assert!(track.shared.stretch_always_on());

        let mut out = vec![0.0f32; block];
        // ~1.05 s of audio (48k / 512 ≈ 94 blocks); run more to clear the threshold with margin.
        for _ in 0..120 {
            out.iter_mut().for_each(|s| *s = 0.0);
            track.process_additive(&mut out, 2);
        }
        assert!(
            !track.shared.stretch_always_on(),
            "sustained quiet unity must release the always-on latch"
        );
    }

    #[test]
    fn always_on_stays_latched_while_output_is_audible() {
        // The latch must NOT release while the track is producing audible output, since dropping
        // the stretch FIFO tail there would click.
        let block = 1024usize;
        let mut track = Track::new(61, 48_000.0, 2, block);
        track.set_source(Some(Box::new(ConstSource(0.5)))); // audible source
        track.shared.set_state(TrackState::Playing);
        track.shared.set_stretch_always_on(true);

        let mut out = vec![0.0f32; block];
        for _ in 0..120 {
            out.iter_mut().for_each(|s| *s = 0.0);
            track.process_additive(&mut out, 2);
        }
        assert!(
            track.shared.stretch_always_on(),
            "an audible unity track must keep the latch (releasing would click)"
        );
    }

    #[test]
    fn pinned_stretch_survives_sustained_quiet_unity() {
        // A pinned track (a file source that binds the stretch stage for its lifetime) must keep
        // routing through SoundTouch even after a long quiet passage at unity — unlike the
        // auto-latch, the pin is never released. This is what stops the first tempo change from
        // switching in from the zero-latency bypass path and clicking/desyncing.
        let block = 1024usize;
        let mut track = Track::new(62, 48_000.0, 2, block);
        track.set_source(Some(Box::new(ConstSource(0.0)))); // silent source
        track.shared.set_state(TrackState::Playing);

        // Pinning latches always-on immediately so the stage is engaged from the first block.
        track.shared.set_stretch_pinned(true);
        assert!(track.shared.stretch_pinned());
        assert!(
            track.shared.stretch_always_on(),
            "pinning must latch always-on so the stage engages from block zero"
        );

        let mut out = vec![0.0f32; block];
        for _ in 0..120 {
            out.iter_mut().for_each(|s| *s = 0.0);
            track.process_additive(&mut out, 2);
        }
        assert!(
            track.shared.stretch_pinned(),
            "the pin must never be released"
        );
        assert!(
            track.shared.stretch_always_on(),
            "a pinned track must stay stretch-routed through sustained quiet unity"
        );
    }

    #[test]
    fn rendered_position_is_wall_clock_regardless_of_tempo() {
        // The rendered position must advance by the OUTPUT frame count (wall-clock), not the
        // content rate, so a stretched track cannot drag the shared master clock off the real
        // playback rate and desync every other track (e.g. a unity metronome) against it.
        let block = 1024usize; // 512 stereo frames per block
        let mut track = Track::new(20, 48_000.0, 2, block);
        track.set_source(Some(Box::new(ConstSource(0.3))));
        track.shared.set_state(TrackState::Playing);
        track.shared.set_tempo_ratio(2.0);

        let mut out = vec![0.0f32; block];
        let blocks = 10u64;
        for _ in 0..blocks {
            out.iter_mut().for_each(|s| *s = 0.0);
            track.process_additive(&mut out, 2);
        }

        let expected = (block as u64 / 2) * blocks; // output frames, independent of tempo
        assert_eq!(
            track.shared.rendered_frames(),
            expected,
            "rendered position must be wall-clock (output frames), not tempo-scaled"
        );
    }

    #[test]
    fn tempo_pitch_latch_always_on_but_unity_stays_bypass() {
        let s = TrackShared::new();
        assert!(!s.stretch_always_on());

        // Unity tempo/pitch (e.g. a metronome whose tempo is baked into its audio) must never
        // latch always-on, so the track stays a clean bypass.
        s.set_tempo_ratio(1.0);
        s.set_pitch_semitones(0.0);
        assert!(
            !s.stretch_always_on(),
            "unity tempo/pitch must not latch always-on (metronome stays bypass)"
        );

        // The first non-unity value latches always-on...
        s.set_pitch_semitones(3.0);
        assert!(s.stretch_always_on());

        // ...and it stays latched even after returning to unity, so a later change lands on a
        // warm FIFO instead of cold-starting.
        s.set_pitch_semitones(0.0);
        assert!(
            s.stretch_always_on(),
            "always-on must persist once latched so later changes stay warm"
        );
    }

    #[test]
    fn per_track_peak_reflects_post_gain_contribution() {
        // A full-scale constant source at unity gain reports a peak near 1.0;
        // halving the gain halves the reported peak (post-gain metering).
        let block = 1024usize;
        let mut track = Track::new(40, 48_000.0, 2, block);
        track.set_source(Some(Box::new(ConstSource(1.0))));
        track.shared.set_state(TrackState::Playing);

        let mut out = vec![0.0f32; block];
        track.process_additive(&mut out, 2);
        assert!(
            (track.shared.peak_l() - 1.0).abs() < 1e-3,
            "peak_l {}",
            track.shared.peak_l()
        );
        assert!(
            (track.shared.peak_r() - 1.0).abs() < 1e-3,
            "peak_r {}",
            track.shared.peak_r()
        );

        // Settle the gain smoother at 0.5 over several blocks, then the peak
        // tracks the post-gain level.
        track.shared.set_gain(0.5);
        for _ in 0..8 {
            out.iter_mut().for_each(|s| *s = 0.0);
            track.process_additive(&mut out, 2);
        }
        assert!(
            (track.shared.peak_l() - 0.5).abs() < 1e-2,
            "peak_l {}",
            track.shared.peak_l()
        );
    }

    #[test]
    fn a_silenced_track_enters_silent() {
        // What this guards: a track the mixer is handed at zero gain used to slide into it from
        // unity over the first few milliseconds, and a muted metronome spent them clicking.
        let mut track = Track::new(60, 48_000.0, 1, 64);
        track.set_source(Some(Box::new(ConstSource(1.0))));
        track.shared.set_gain(0.0);
        track.shared.set_state(TrackState::Playing);

        let mut out = vec![0.0f32; 32];
        track.process_additive(&mut out, 1);

        assert!(
            out.iter().all(|s| s.abs() < 1e-9),
            "the first block leaked: {:?}",
            &out[..4]
        );
    }

    #[test]
    fn a_gain_move_mid_playback_still_glides() {
        let mut track = Track::new(61, 48_000.0, 1, 64);
        track.set_source(Some(Box::new(ConstSource(1.0))));
        track.shared.set_state(TrackState::Playing);

        let mut out = vec![0.0f32; 32];
        track.process_additive(&mut out, 1);

        track.shared.set_gain(0.0);
        out.iter_mut().for_each(|s| *s = 0.0);
        track.process_additive(&mut out, 1);

        assert!(out[0] > 0.5, "a live move must not jump: {}", out[0]);
    }

    #[test]
    fn standing_down_re_arms_the_snap() {
        // The mixer stands a track down on every block it does not render, so whatever gain it
        // was given while it sat out is where it comes back — not somewhere along a ramp.
        let mut track = Track::new(62, 48_000.0, 1, 64);
        track.set_source(Some(Box::new(ConstSource(1.0))));
        track.shared.set_state(TrackState::Playing);

        let mut out = vec![0.0f32; 32];
        track.process_additive(&mut out, 1);

        track.stand_down();
        track.shared.set_gain(0.25);
        out.iter_mut().for_each(|s| *s = 0.0);
        track.process_additive(&mut out, 1);

        assert!((out[0] - 0.25).abs() < 1e-6, "came back at {}", out[0]);
    }

    #[test]
    fn start_silence_delays_entry_then_plays_from_source_start() {
        // Request 4 frames of start-offset silence on a mono track rendering an
        // 8-frame block: the first 4 frames are silent, then the source plays from
        // its start, and only the non-silent frames advance the rendered position.
        let mut track = Track::new(50, 48_000.0, 1, 64);
        track.set_source(Some(Box::new(ConstSource(0.5))));
        track.shared.set_state(TrackState::Playing);
        track.shared.request_start_silence(4);

        let mut out = vec![0.0f32; 8];
        track.process_additive(&mut out, 1);
        assert_eq!(
            &out[..4],
            &[0.0, 0.0, 0.0, 0.0],
            "first 4 frames must be silent"
        );
        for &s in &out[4..] {
            assert!(
                (s - 0.5).abs() < 1e-6,
                "content must play after the silence, got {s}"
            );
        }
        assert_eq!(track.shared.rendered_frames(), 4);
    }

    #[test]
    fn start_silence_spanning_blocks_freezes_position_until_entry() {
        // 8 frames of start silence across two 4-frame blocks: both blocks are fully
        // silent and the rendered position stays frozen, then the third block enters.
        let mut track = Track::new(51, 48_000.0, 1, 64);
        track.set_source(Some(Box::new(ConstSource(1.0))));
        track.shared.set_state(TrackState::Playing);
        track.shared.request_start_silence(8);

        let mut out = vec![0.0f32; 4];
        track.process_additive(&mut out, 1);
        assert_eq!(out, [0.0, 0.0, 0.0, 0.0]);
        assert_eq!(track.shared.rendered_frames(), 0);

        out.iter_mut().for_each(|s| *s = 0.0);
        track.process_additive(&mut out, 1);
        assert_eq!(out, [0.0, 0.0, 0.0, 0.0]);
        assert_eq!(track.shared.rendered_frames(), 0);

        out.iter_mut().for_each(|s| *s = 0.0);
        track.process_additive(&mut out, 1);
        for &s in &out {
            assert!(
                (s - 1.0).abs() < 1e-6,
                "content must play once the silence is consumed"
            );
        }
        assert_eq!(track.shared.rendered_frames(), 4);
    }

    #[test]
    fn a_start_silence_request_is_taken_once_and_whole() {
        // A count that goes up all the time: taking an old one, or the same one twice, shows.
        let shared = Arc::new(TrackShared::new());
        const LAST: u64 = 2_000_000;
        let writer = {
            let shared = Arc::clone(&shared);
            std::thread::spawn(move || (1..=LAST).for_each(|n| shared.request_start_silence(n)))
        };

        let mut seen = 0;
        while seen < LAST {
            if let Some(n) = shared.take_start_silence() {
                assert!(n > seen, "got {n} after {seen}");
                seen = n;
            }
        }
        writer.join().unwrap();
        assert_eq!(shared.take_start_silence(), None);
    }

    #[test]
    fn a_playing_track_already_has_its_start_silence() {
        let shared = Arc::new(TrackShared::new());
        const STARTS: u64 = 300_000;
        let control = {
            let shared = Arc::clone(&shared);
            std::thread::spawn(move || {
                for n in 0..STARTS {
                    shared.request_start_silence(n);
                    shared.set_state(TrackState::Playing);
                    while shared.state() == TrackState::Playing {
                        std::hint::spin_loop();
                    }
                }
            })
        };

        let mut missed = 0;
        for n in 0..STARTS {
            while shared.state() != TrackState::Playing {
                std::hint::spin_loop();
            }
            if shared.take_start_silence() != Some(n) {
                missed += 1;
            }
            shared.set_state(TrackState::Stopped);
        }
        control.join().unwrap();
        assert_eq!(missed, 0, "starts without their silence");
    }

    #[test]
    fn reset_rendered_frames_zeroes_the_counter() {
        let shared = TrackShared::new();
        shared.add_rendered_frames(100);
        assert_eq!(shared.rendered_frames(), 100);
        shared.reset_rendered_frames();
        assert_eq!(shared.rendered_frames(), 0);
    }
}
