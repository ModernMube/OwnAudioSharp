//! Multi-track mixer with a shared sample-accurate transport clock.

pub mod capture;
pub mod clock;
pub mod command;
pub mod file_source;
pub mod fx_tap;
pub mod group_source;
pub mod memory_source;
mod seq;
pub mod stretch;
pub mod track;

pub use capture::{capture_channel, CaptureController, CaptureHub, CaptureTap};
pub use clock::SampleClock;
pub use command::{command_channel, CommandReceiver, MixerCommand, MixerController, Retired};
pub use file_source::{FileSourceControl, FileTrackSource};
pub use fx_tap::{FxTap, FxTapReader};
pub use group_source::{GroupClipData, GroupSourceControl, GroupTrackSource, MAX_GROUP_CLIPS};
pub use memory_source::{MemorySourceControl, MemoryTrackSource};
pub use track::{
    RouteSnapshot, SourceWidth, Track, TrackShared, TrackSource, TrackState, WiderBuffers,
    MAX_ROUTE_CHANNELS, ROUTE_UNBOUND,
};

use crate::effects::{EffectChain, EffectEntry};
use crate::fade::{FadeShared, FadeStage};
use crate::smoothing::{SmoothedParam, DEFAULT_SMOOTH_MS};
use rtrb::Producer;
use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64, AtomicUsize, Ordering};
use std::sync::Arc;

use self::seq::Seq;
use self::track::MAX_EFFECTS_PER_TRACK;

/// Lock-free, atomically-mutable master-bus block shared between the control
/// thread (FFI / C#) and the audio thread that owns the [`MultiTrackMixer`].
///
/// Holds the two pieces of master-bus state that must cross the thread boundary
/// without a lock: the master output gain (written by the control thread, read
/// by the audio thread once per block) and the most recently measured output
/// peak levels (written by the audio thread every block, read by the control
/// thread for metering / clip indicators).
///
/// `f32` values are stored as their raw bit pattern in an [`AtomicU32`]. All
/// accesses use [`Ordering::Relaxed`]: these values do not publish audio data
/// (the mix buffer itself is not shared through here), so no happens-before
/// relationship is required — a metering read that lands one block early or late
/// is inconsequential.
pub struct MixerShared {
    /// Master output gain as `f32` bits (linear amplitude, 1.0 = unity).
    master_gain_bits: AtomicU32,
    /// Master stereo pan position as `f32` bits, in `[-1.0, +1.0]` (`0.0` = center).
    /// Applied to the final mix under the same equal-power law as a track's pan, so a
    /// centered master leaves the mix unchanged.
    master_pan_bits: AtomicU32,
    /// Most recent left-channel output peak as `f32` bits (absolute, 0.0–…).
    master_peak_l_bits: AtomicU32,
    /// Most recent right-channel output peak as `f32` bits (absolute, 0.0–…).
    master_peak_r_bits: AtomicU32,
    /// Number of active entries in [`MixerShared::master_scope`]. `0` — the default —
    /// means the master chain, gain and pan run over the whole bus, exactly as before
    /// the scope existed.
    master_scope_len: AtomicUsize,
    /// Bus channels the master stage is confined to, valid for the first
    /// `master_scope_len` entries.
    master_scope: [AtomicU32; MAX_ROUTE_CHANNELS],
    /// Guards the scope and its length, so the audio thread gets the old one or the new one.
    scope_version: Seq,
    /// The master fade ramp, on top of the master gain and confined to the master scope.
    master_fade: FadeShared,
    /// See [`MixerShared::arm_resume_gate`].
    resume_gate: AtomicBool,
    /// The last release: output frames the gate held for, and whether it gave up waiting.
    /// `gate_report` is set by the audio thread once both are written, taken by the control side.
    gate_held_frames: AtomicU64,
    gate_gave_up: AtomicBool,
    gate_report: AtomicBool,
}

impl MixerShared {
    /// Creates a master-bus block resting at unity gain with zero peaks.
    pub fn new() -> Self {
        Self {
            master_gain_bits: AtomicU32::new(1.0f32.to_bits()),
            master_pan_bits: AtomicU32::new(0.0f32.to_bits()),
            master_peak_l_bits: AtomicU32::new(0.0f32.to_bits()),
            master_peak_r_bits: AtomicU32::new(0.0f32.to_bits()),
            master_scope_len: AtomicUsize::new(0),
            master_scope: std::array::from_fn(|_| AtomicU32::new(0)),
            scope_version: Seq::new(),
            master_fade: FadeShared::new(),
            resume_gate: AtomicBool::new(false),
            gate_held_frames: AtomicU64::new(0),
            gate_gave_up: AtomicBool::new(false),
            gate_report: AtomicBool::new(false),
        }
    }

    /// After a seek or a start: every gated track (all but live inputs) is held — silent, its
    /// position not moving — until each of them has its source ready, and then all are let go
    /// on the same block. Without it a track whose prefetch is slow comes in a block later than
    /// the rest and stays that far behind until the next seek. Waits for the tracks to play when
    /// none does yet; gives up after [`RESUME_GATE_MAX_SECONDS`].
    #[inline]
    pub fn arm_resume_gate(&self) {
        self.resume_gate.store(true, Ordering::Release);
    }

    #[inline]
    pub fn resume_gate_armed(&self) -> bool {
        self.resume_gate.load(Ordering::Acquire)
    }

    fn release_resume_gate(&self, held_frames: u64, gave_up: bool) {
        self.gate_held_frames.store(held_frames, Ordering::Relaxed);
        self.gate_gave_up.store(gave_up, Ordering::Relaxed);
        self.gate_report.store(true, Ordering::Release);
        self.resume_gate.store(false, Ordering::Release);
    }

    /// The last release since the previous call, as (frames held, gave up waiting).
    pub fn take_resume_gate_report(&self) -> Option<(u64, bool)> {
        self.gate_report.swap(false, Ordering::Acquire).then(|| {
            (
                self.gate_held_frames.load(Ordering::Relaxed),
                self.gate_gave_up.load(Ordering::Relaxed),
            )
        })
    }

    /// The master fade: a fade in on start, a fade out into a stop, without moving the
    /// master gain the user set.
    #[inline]
    pub fn master_fade(&self) -> &FadeShared {
        &self.master_fade
    }

    /// Confines the master effect chain, master gain and master pan to `channels` of the
    /// bus. Everything outside the scope passes to the driver untouched — a clean direct
    /// out, so a click feed on channels 3/4 is not squashed by the limiter sitting on the
    /// main pair.
    ///
    /// An empty slice restores the default: the master stage owns the whole bus.
    pub fn set_master_channel_scope(&self, channels: &[u32]) {
        self.scope_version.write(|| {
            for (slot, &c) in self.master_scope.iter().zip(channels) {
                slot.store(c, Ordering::Relaxed);
            }
            let n = channels.len().min(MAX_ROUTE_CHANNELS);
            self.master_scope_len.store(n, Ordering::Relaxed);
        });
    }

    /// Returns the master stage to the whole bus.
    pub fn clear_master_channel_scope(&self) {
        self.set_master_channel_scope(&[]);
    }

    /// The scope as it stands, or `None` when it was being rewritten and the caller should
    /// stay with the one it has. Audio thread, once per block.
    #[inline]
    pub fn load_master_channel_scope(&self) -> Option<MasterScope> {
        self.scope_version.read(|| MasterScope {
            channels: std::array::from_fn(|i| self.master_scope[i].load(Ordering::Relaxed)),
            len: self.master_scope_len.load(Ordering::Relaxed),
        })
    }

    /// Returns the linear master gain.
    #[inline]
    pub fn master_gain(&self) -> f32 {
        f32::from_bits(self.master_gain_bits.load(Ordering::Relaxed))
    }

    /// Sets the linear master gain (clamped to be non-negative).
    #[inline]
    pub fn set_master_gain(&self, gain: f32) {
        self.master_gain_bits
            .store(gain.max(0.0).to_bits(), Ordering::Relaxed);
    }

    /// Returns the master stereo pan position, in `[-1.0, +1.0]` (`0.0` = center).
    #[inline]
    pub fn master_pan(&self) -> f32 {
        f32::from_bits(self.master_pan_bits.load(Ordering::Relaxed))
    }

    /// Sets the master stereo pan position (clamped to `[-1.0, +1.0]`).
    #[inline]
    pub fn set_master_pan(&self, pan: f32) {
        self.master_pan_bits
            .store(pan.clamp(-1.0, 1.0).to_bits(), Ordering::Relaxed);
    }

    /// Returns the most recently measured left-channel output peak.
    #[inline]
    pub fn master_peak_l(&self) -> f32 {
        f32::from_bits(self.master_peak_l_bits.load(Ordering::Relaxed))
    }

    /// Returns the most recently measured right-channel output peak.
    #[inline]
    pub fn master_peak_r(&self) -> f32 {
        f32::from_bits(self.master_peak_r_bits.load(Ordering::Relaxed))
    }

    /// Stores the block's measured left/right output peaks (audio thread).
    #[inline]
    pub fn store_master_peaks(&self, left: f32, right: f32) {
        self.master_peak_l_bits
            .store(left.to_bits(), Ordering::Relaxed);
        self.master_peak_r_bits
            .store(right.to_bits(), Ordering::Relaxed);
    }
}

impl Default for MixerShared {
    fn default() -> Self {
        Self::new()
    }
}

/// The bus channels the master stage runs on, see [`MixerShared::set_master_channel_scope`].
#[derive(Clone, Copy, Debug, Default)]
pub struct MasterScope {
    channels: [u32; MAX_ROUTE_CHANNELS],
    len: usize,
}

impl MasterScope {
    /// Empty when the whole bus is in scope.
    #[inline]
    pub fn channels(&self) -> &[u32] {
        &self.channels[..self.len]
    }
}

/// Sentinel `track_id` addressing the mixer's **master** effect chain rather than
/// any single track. Effect commands (add / remove / set-param / set-enabled)
/// carrying this id are routed to [`MultiTrackMixer::master_effects`], which runs
/// once over the summed mix. `u64::MAX` can never collide with a real track id
/// (those start at 0 and increment).
pub const MASTER_EFFECT_TARGET: u64 = u64::MAX;

/// Default per-track scratch size in samples, used when the mixer is created
/// without an explicit block size.  Covers a 4096-frame stereo callback; larger
/// blocks grow the scratch once (amortised, never in steady state).
const DEFAULT_MAX_BUFFER: usize = 4096 * 2;

/// The longest the resume gate waits for a slow source before it lets everyone go anyway.
pub const RESUME_GATE_MAX_SECONDS: f32 = 0.5;

/// Maximum number of simultaneous tracks the mixer pre-allocates room for, so
/// adding a track (even via a drained command on the audio thread) never
/// reallocates the track vector.  Exceeding it is reported as an error rather
/// than growing the vector on the audio thread.
pub const MAX_TRACKS: usize = 256;

/// Central multi-track mixer.
///
/// Holds a collection of [`Track`]s and a shared [`SampleClock`].  On every
/// audio callback [`MultiTrackMixer::mix`] renders each active track into its
/// own scratch buffer, applies the track's effect chain and gain, and sums the
/// results **additively** into the output buffer before advancing the clock.
///
/// Track parameters (gain, mute, solo, state, tempo, pitch) live in each
/// track's [`TrackShared`] block and are mutated atomically by the control
/// thread, so parameter changes never race with the audio thread.  Tracks carry
/// stable [`Track::id`]s; lookups are by id, so a handle stays valid even after
/// other tracks are removed.
pub struct MultiTrackMixer {
    /// Tracks in insertion order, each with a stable id.  Pre-allocated to
    /// [`MAX_TRACKS`] so audio-thread inserts never reallocate.
    tracks: Vec<Track>,
    /// Shared sample-accurate clock.
    clock: SampleClock,
    /// Number of audio channels (1 = mono, 2 = stereo, …).
    channels: u16,
    /// Sample rate in Hz, handed to new tracks for gain-smoothing.
    sample_rate: f32,
    /// Monotonic id generator for new tracks (direct, non-queued path).
    next_id: u64,
    /// Monotonic id generator for new effects across all tracks (direct path).
    next_effect_id: u64,
    /// Scratch size handed to new tracks.
    max_buffer_size: usize,
    /// Optional lock-free command channel drained at the start of every
    /// [`MultiTrackMixer::mix`].  When present, structural changes (add/remove
    /// track, source, effects, effect params) arrive through it instead of via
    /// direct `&mut` mutation, so they never race the audio thread.
    commands: Option<CommandReceiver>,
    /// Master effect chain applied once over the fully summed mix, after every
    /// track has been rendered. Addressed from the control thread via the
    /// [`MASTER_EFFECT_TARGET`] sentinel track id.
    master_effects: EffectChain,
    /// Lock-free master-bus block: the control thread sets the master gain here
    /// and reads back the metering peaks the audio thread writes every block.
    master_shared: Arc<MixerShared>,
    /// Per-frame smoother for the master gain, ramping toward
    /// [`MixerShared::master_gain`] so a live master-volume change fades in over
    /// a few milliseconds instead of clicking.
    master_gain_smoother: SmoothedParam,
    /// Per-frame smoother for the master pan position, ramping toward
    /// [`MixerShared::master_pan`] so a live master-pan move sweeps rather than
    /// clicks. Mapped to per-channel gains by [`crate::multitrack::track::equal_power_pan`].
    master_pan_smoother: SmoothedParam,
    /// Optional master-output capture sink. When present, the audio thread copies
    /// every fully rendered master block (post effects and gain) into it, so the
    /// control thread can persist the mix (e.g. record to disk). Installed and
    /// cleared through [`MixerCommand::SetCaptureSink`]; overflow is dropped so a
    /// slow drain never blocks rendering.
    capture_sink: Option<crate::ringbuffer::RingBufferWriter>,
    /// The master fade ramp in flight.
    master_fade: FadeStage,
    /// Optional pre/post tap around the master effect chain, feeding a control-side
    /// analyser. Installed and cleared through [`MixerCommand::SetFxTap`] addressed
    /// with [`MASTER_EFFECT_TARGET`].
    master_fx_tap: Option<FxTap>,
    /// Interleaved scratch the scoped master stage lifts its channels into. Pre-sized at
    /// construction and grown only if a bigger block than any seen before arrives, so the
    /// scoped path costs two memcpys per block and no allocation.
    scope_scratch: Vec<f32>,
    /// The master scope of the last block.
    master_scope: MasterScope,
    /// Output frames the armed resume gate has held so far.
    gate_held: u64,
}

impl MultiTrackMixer {
    /// Creates an empty mixer with a default per-track scratch size.
    pub fn new(sample_rate: f32, channels: u16) -> Self {
        Self::with_buffer_size(sample_rate, channels, DEFAULT_MAX_BUFFER)
    }

    /// Creates an empty mixer whose tracks pre-allocate `max_buffer_size`
    /// samples of scratch each.
    pub fn with_buffer_size(sample_rate: f32, channels: u16, max_buffer_size: usize) -> Self {
        Self {
            tracks: Vec::with_capacity(MAX_TRACKS),
            clock: SampleClock::new(sample_rate),
            channels,
            sample_rate,
            next_id: 0,
            next_effect_id: 0,
            max_buffer_size: max_buffer_size.max(1),
            commands: None,
            master_effects: EffectChain::with_capacity(MAX_EFFECTS_PER_TRACK),
            master_shared: Arc::new(MixerShared::new()),
            master_gain_smoother: SmoothedParam::new(1.0, sample_rate, DEFAULT_SMOOTH_MS),
            master_pan_smoother: SmoothedParam::new(0.0, sample_rate, DEFAULT_SMOOTH_MS),
            capture_sink: None,
            master_fade: FadeStage::new(),
            master_fx_tap: None,
            scope_scratch: vec![0.0f32; max_buffer_size.max(1)],
            master_scope: MasterScope::default(),
            gate_held: 0,
        }
    }

    /// Returns a clone of the shared master-bus block, so the control thread can
    /// set the master gain and read the metering peaks lock-free without holding
    /// a reference into the mixer (which the audio thread owns).
    pub fn master_shared(&self) -> Arc<MixerShared> {
        self.master_shared.clone()
    }

    /// Sample rate the mixer was created with (Hz).
    pub fn sample_rate(&self) -> f32 {
        self.sample_rate
    }

    /// Number of interleaved channels.
    pub fn channels(&self) -> u16 {
        self.channels
    }

    /// Per-track scratch size handed to new tracks.
    pub fn max_buffer_size(&self) -> usize {
        self.max_buffer_size
    }

    /// Allocates the next stable effect id (direct, non-queued FFI path).
    ///
    /// Effect ids are unique across the mixer for its lifetime, so an effect
    /// handle keeps addressing the same effect even after sibling effects are
    /// removed.
    pub fn alloc_effect_id(&mut self) -> u64 {
        let id = self.next_effect_id;
        self.next_effect_id += 1;
        id
    }

    /// Attaches a [`CommandReceiver`] whose queued structural changes are
    /// drained — allocation-free — at the start of every [`MultiTrackMixer::mix`].
    ///
    /// Pairs with the [`MixerController`] returned by [`command_channel`].
    pub fn attach_command_receiver(&mut self, receiver: CommandReceiver) {
        self.commands = Some(receiver);
    }

    /// Appends a new track and returns its stable id together with a clone of
    /// its shared parameter block.
    ///
    /// The returned `Arc<TrackShared>` lets the caller mutate the track's
    /// parameters lock-free without holding a reference into the mixer.
    /// Must be called from outside the audio thread.
    pub fn add_track(&mut self) -> (u64, Arc<TrackShared>) {
        let id = self.next_id;
        self.next_id += 1;
        let track = Track::new(id, self.sample_rate, self.channels, self.max_buffer_size);
        let shared = track.shared.clone();
        self.tracks.push(track);
        (id, shared)
    }

    /// Removes the track with the given id.  Returns `false` when not found.
    ///
    /// Remaining tracks keep their ids, so other handles stay valid.
    /// Must be called from outside the audio thread.
    pub fn remove_track(&mut self, id: u64) -> bool {
        let before = self.tracks.len();
        self.tracks.retain(|t| t.id != id);
        self.tracks.len() != before
    }

    /// Returns a mutable reference to the track with the given id, or `None`.
    pub fn track_mut(&mut self, id: u64) -> Option<&mut Track> {
        self.tracks.iter_mut().find(|t| t.id == id)
    }

    /// Returns a clone of the shared parameter block for the track with `id`.
    pub fn track_shared(&self, id: u64) -> Option<Arc<TrackShared>> {
        self.tracks
            .iter()
            .find(|t| t.id == id)
            .map(|t| t.shared.clone())
    }

    /// Sets (or clears) the audio source for the track with the given id.
    ///
    /// Returns `false` when no track has that id.
    pub fn set_track_source(&mut self, id: u64, source: Option<Box<dyn TrackSource>>) -> bool {
        match self.track_mut(id) {
            Some(t) => {
                t.set_source(source);
                true
            }
            None => false,
        }
    }

    /// Starts every track at once by setting them all to
    /// [`TrackState::Playing`] in a single control-thread operation.
    ///
    /// Because all the state flips complete before the audio thread reads them
    /// in the next [`MultiTrackMixer::mix`] call, every track begins on the same
    /// render block — a sample-accurate start — without a per-track round-trip.
    /// Must be called from outside the audio thread.
    pub fn play_all(&self) {
        for track in &self.tracks {
            track.shared.set_transport_state(TrackState::Playing);
        }
    }

    /// Returns the number of tracks.
    pub fn track_count(&self) -> usize {
        self.tracks.len()
    }

    /// Returns a reference to the shared clock.
    pub fn clock(&self) -> &SampleClock {
        &self.clock
    }

    /// Mixes all active tracks into `output` and advances the clock.
    ///
    /// `output` is a mutable slice of interleaved f32 samples.  Each active
    /// track is rendered independently and **summed additively** into `output`,
    /// so tracks never feed one another (no serial-chain bleed).  Must be called
    /// from the audio thread only; never allocates in steady state.
    pub fn mix(&mut self, output: &mut [f32]) {
        // Apply any queued structural changes before rendering, so the audio
        // thread remains the sole mutator of its tracks/effects.  Draining is
        // allocation-free: commands carry their payloads by value and removed
        // resources are handed back via the retirement queue.
        if let Some(mut rx) = self.commands.take() {
            while let Ok(cmd) = rx.commands.pop() {
                self.apply_command(cmd, &mut rx.retire);
            }
            self.commands = Some(rx);
        }

        let frames = (output.len() / self.channels.max(1) as usize) as u64;

        for sample in output.iter_mut() {
            *sample = 0.0;
        }

        let any_soloed = self
            .tracks
            .iter()
            .any(|t| t.shared.soloed() && t.shared.state() == TrackState::Playing);

        let held = self.resume_gate_holds(any_soloed, frames);

        let channels = self.channels;
        for track in &mut self.tracks {
            if !track.is_active(any_soloed) {
                track.stand_down();
            } else if !(held && track.shared.gated()) {
                track.process_additive(output, channels);
            }
        }

        // Where the master stage runs: the whole bus by default, or — when a scope is set —
        // only the named channels, leaving everything else a clean direct out.
        let ch = channels.max(1) as usize;
        if let Some(scope) = self.master_shared.load_master_channel_scope() {
            self.master_scope = scope;
        }
        let scope = self.master_scope;
        let (peak_l, peak_r) = if scope.channels().is_empty() {
            if let Some(tap) = self.master_fx_tap.as_mut() {
                tap.write_pre(output);
            }
            self.master_effects.process_all(output, channels);
            if let Some(tap) = self.master_fx_tap.as_mut() {
                tap.write_post(output);
            }
            self.master_stage(output, ch)
        } else {
            self.mix_scoped_master(output, ch, scope.channels())
        };
        self.master_shared.store_master_peaks(peak_l, peak_r);

        // Tap the fully rendered master block for any active capture sink (e.g. a
        // recorder). Non-blocking: overflow is dropped rather than stalling the
        // audio thread when the control-side drain falls behind.
        if let Some(sink) = self.capture_sink.as_mut() {
            sink.write(output);
        }

        self.clock.advance(frames);
    }

    /// Whether this block holds the gated tracks back. Nothing playing yet leaves the gate armed
    /// for when they start; all ready, or waited too long, releases it.
    fn resume_gate_holds(&mut self, any_soloed: bool, frames: u64) -> bool {
        if !self.master_shared.resume_gate_armed() {
            return false;
        }

        // every source is asked, every block: the asking is what lets a file source drop the
        // ring a seek left behind, so stopping at the first one not ready queued them one per block
        let (mut any, mut waiting) = (false, false);
        for track in self
            .tracks
            .iter_mut()
            .filter(|t| t.is_active(any_soloed) && t.shared.gated())
        {
            any = true;
            waiting |= !track.source_ready();
        }
        if !any {
            return false;
        }

        let limit = (RESUME_GATE_MAX_SECONDS * self.sample_rate) as u64;
        if waiting && self.gate_held < limit {
            self.gate_held += frames;
            return true;
        }

        self.master_shared
            .release_resume_gate(self.gate_held, waiting);
        self.gate_held = 0;
        false
    }

    /// Applies the master fade, gain and pan over `buf` (already through the master chain)
    /// and returns the block's left/right peaks.
    ///
    /// Both are ramped per frame — like a track's — so a live master change fades rather
    /// than clicks; at unity gain and center pan the smoothers rest at their neutral values
    /// and the whole multiply is skipped, so a mixer whose master is never touched stays
    /// bit-exact. `ch` is the width of `buf`, which under a scope is the scope width, not
    /// the bus width.
    fn master_stage(&mut self, buf: &mut [f32], ch: usize) -> (f32, f32) {
        const MASTER_GAIN_SETTLE_EPS: f32 = 1.0e-6;
        const MASTER_PAN_SETTLE_EPS: f32 = 1.0e-6;

        self.master_fade
            .apply(self.master_shared.master_fade(), buf, ch);

        self.master_gain_smoother
            .set_target(self.master_shared.master_gain());
        self.master_pan_smoother
            .set_target(self.master_shared.master_pan());

        let mut peak_l = 0.0f32;
        let mut peak_r = 0.0f32;
        let gain_unity = self.master_gain_smoother.is_settled(MASTER_GAIN_SETTLE_EPS)
            && (self.master_gain_smoother.target() - 1.0).abs() <= MASTER_GAIN_SETTLE_EPS;
        let pan_centered = self.master_pan_smoother.is_settled(MASTER_PAN_SETTLE_EPS)
            && self.master_pan_smoother.target().abs() <= MASTER_PAN_SETTLE_EPS;
        let pan_settled = self.master_pan_smoother.is_settled(MASTER_PAN_SETTLE_EPS);
        let (const_pan_l, const_pan_r) =
            crate::multitrack::track::equal_power_pan(self.master_pan_smoother.current());

        if gain_unity && pan_centered {
            for frame in buf.chunks(ch) {
                let l = frame[0].abs();
                if l > peak_l {
                    peak_l = l;
                }
                if ch > 1 {
                    let r = frame[1].abs();
                    if r > peak_r {
                        peak_r = r;
                    }
                }
            }
        } else {
            for frame in buf.chunks_mut(ch) {
                let gain = self.master_gain_smoother.advance();
                let p = self.master_pan_smoother.advance();
                let (pan_l, pan_r) = if pan_settled {
                    (const_pan_l, const_pan_r)
                } else {
                    crate::multitrack::track::equal_power_pan(p)
                };
                for (i, sample) in frame.iter_mut().enumerate() {
                    // Master pan positions output channel 0 (left) and 1 (right); any further
                    // channel carries gain only.
                    let ch_pan = if i == 0 {
                        pan_l
                    } else if i == 1 {
                        pan_r
                    } else {
                        1.0
                    };
                    *sample *= gain * ch_pan;
                    let abs = sample.abs();
                    if i == 0 {
                        if abs > peak_l {
                            peak_l = abs;
                        }
                    } else if i == 1 && abs > peak_r {
                        peak_r = abs;
                    }
                }
            }
        }
        if ch == 1 {
            peak_r = peak_l;
        }
        (peak_l, peak_r)
    }

    /// Runs the master chain, gain and pan over just the scoped bus channels.
    ///
    /// The scope is lifted into a pre-allocated interleaved scratch, processed there at the
    /// scope's own width (so a stereo-minded limiter stays stereo on a wide bus), and written
    /// back. Two memcpys per block, no allocation; channels outside the scope are never read
    /// and never written, which is what makes a direct out actually direct.
    fn mix_scoped_master(&mut self, output: &mut [f32], ch: usize, scope: &[u32]) -> (f32, f32) {
        let width = scope.len();
        let frames = output.len() / ch;
        let needed = frames * width;
        if self.scope_scratch.len() < needed {
            self.scope_scratch.resize(needed, 0.0);
        }

        // Taken out of `self` so the smoothers and the tap can be borrowed alongside it;
        // `mem::take` leaves an empty Vec behind and allocates nothing.
        let mut scratch = std::mem::take(&mut self.scope_scratch);
        {
            let work = &mut scratch[..needed];
            for (f, frame) in work.chunks_mut(width).enumerate() {
                for (i, slot) in frame.iter_mut().enumerate() {
                    let src = scope[i] as usize;
                    *slot = if src < ch { output[f * ch + src] } else { 0.0 };
                }
            }

            if let Some(tap) = self.master_fx_tap.as_mut() {
                tap.write_pre(work);
            }
            self.master_effects.process_all(work, width as u16);
            if let Some(tap) = self.master_fx_tap.as_mut() {
                tap.write_post(work);
            }
        }

        let peaks = self.master_stage(&mut scratch[..needed], width);

        for (f, frame) in scratch[..needed].chunks(width).enumerate() {
            for (i, &s) in frame.iter().enumerate() {
                let dst = scope[i] as usize;
                if dst < ch {
                    output[f * ch + dst] = s;
                }
            }
        }
        self.scope_scratch = scratch;
        peaks
    }

    /// Returns the effect chain addressed by `track_id`: the master chain when
    /// `track_id` is [`MASTER_EFFECT_TARGET`], otherwise the owning track's chain
    /// (or `None` when no such track exists).
    fn effect_chain_mut(&mut self, track_id: u64) -> Option<&mut EffectChain> {
        if track_id == MASTER_EFFECT_TARGET {
            Some(&mut self.master_effects)
        } else {
            self.track_mut(track_id).map(|t| &mut t.effects)
        }
    }

    /// The tap slot addressed by `track_id`, under the same
    /// [`MASTER_EFFECT_TARGET`] convention as [`Self::effect_chain_mut`].
    fn fx_tap_mut(&mut self, track_id: u64) -> Option<&mut Option<FxTap>> {
        if track_id == MASTER_EFFECT_TARGET {
            Some(&mut self.master_fx_tap)
        } else {
            self.track_mut(track_id).map(|t| t.fx_tap_slot())
        }
    }

    /// Number of effects currently in the master chain (test/control helper).
    pub fn master_effect_count(&self) -> usize {
        self.master_effects.len()
    }

    /// Moves a track to another width and sends back whatever buffers are left over.
    fn apply_width(&mut self, track_id: u64, width: SourceWidth, retire: &mut Producer<Retired>) {
        let unused = match self.track_mut(track_id) {
            Some(track) => track.set_width(width),
            None => width.wider,
        };
        if let Some(unused) = unused {
            let _ = retire.push(Retired::Buffers(unused));
        }
    }

    /// Applies one drained [`MixerCommand`] to the mixer's owned data.
    ///
    /// Runs on the audio thread.  Never reallocates: inserts only use the
    /// capacity reserved at construction, and any removed or capacity-refused
    /// resource is pushed onto the retirement queue to be freed by the control
    /// thread instead of being dropped here.
    fn apply_command(&mut self, cmd: MixerCommand, retire: &mut Producer<Retired>) {
        match cmd {
            MixerCommand::AddTrack(track) => {
                if self.tracks.len() < self.tracks.capacity() {
                    self.tracks.push(track);
                } else {
                    // Would reallocate on the audio thread — refuse and retire.
                    let _ = retire.push(Retired::Track(track));
                }
            }
            MixerCommand::RemoveTrack(id) => {
                if let Some(pos) = self.tracks.iter().position(|t| t.id == id) {
                    let removed = self.tracks.remove(pos);
                    let _ = retire.push(Retired::Track(removed));
                }
            }
            MixerCommand::SetTrackSource {
                track_id,
                source,
                width,
            } => {
                if let Some(width) = width {
                    self.apply_width(track_id, width, retire);
                }
                let unused = match self.track_mut(track_id) {
                    Some(t) => t.replace_source(source),
                    None => source,
                };
                if let Some(unused) = unused {
                    let _ = retire.push(Retired::Source(unused));
                }
            }
            MixerCommand::SetSourceWidth { track_id, width } => {
                self.apply_width(track_id, width, retire);
            }
            MixerCommand::AddEffect {
                track_id,
                effect_id,
                effect,
            } => {
                let chain = self.effect_chain_mut(track_id);
                match chain {
                    Some(chain) if chain.len() < chain.capacity() => {
                        chain.add_with_id(effect_id, effect);
                    }
                    _ => {
                        // Unknown track or chain at capacity — retire the effect.
                        let _ = retire.push(Retired::Effect(EffectEntry {
                            id: effect_id,
                            effect,
                        }));
                    }
                }
            }
            MixerCommand::RemoveEffect {
                track_id,
                effect_id,
            } => {
                if let Some(chain) = self.effect_chain_mut(track_id) {
                    if let Some(entry) = chain.remove_by_id(effect_id) {
                        let _ = retire.push(Retired::Effect(entry));
                    }
                }
            }
            MixerCommand::SetEffectParam {
                track_id,
                effect_id,
                param_id,
                value,
            } => {
                if let Some(chain) = self.effect_chain_mut(track_id) {
                    if let Some(effect) = chain.effect_mut_by_id(effect_id) {
                        effect.set_param(param_id, value);
                    }
                }
            }
            MixerCommand::ResetEffect {
                track_id,
                effect_id,
            } => {
                if let Some(chain) = self.effect_chain_mut(track_id) {
                    if let Some(effect) = chain.effect_mut_by_id(effect_id) {
                        effect.reset();
                    }
                }
            }
            MixerCommand::SetEffectEnabled {
                track_id,
                effect_id,
                enabled,
            } => {
                if let Some(chain) = self.effect_chain_mut(track_id) {
                    if let Some(effect) = chain.effect_mut_by_id(effect_id) {
                        effect.set_enabled(enabled);
                    }
                }
            }
            MixerCommand::SetTrackDelay {
                track_id,
                delay_frames,
                ring,
            } => {
                let unused = match self.track_mut(track_id) {
                    Some(track) => track.set_pdc_delay(delay_frames, ring),
                    None => ring,
                };
                if unused.capacity() > 0 {
                    let _ = retire.push(Retired::DelayLine(unused));
                }
            }
            MixerCommand::SetCaptureSink { sink } => {
                // Retire the previous writer for control-thread drop rather than
                // freeing its ring on the audio thread.
                if let Some(old) = self.capture_sink.take() {
                    let _ = retire.push(Retired::CaptureSink(old));
                }
                self.capture_sink = sink;
            }
            MixerCommand::SetFxTap { track_id, tap } => match self.fx_tap_mut(track_id) {
                Some(slot) => {
                    if let Some(old) = slot.take() {
                        let _ = retire.push(Retired::FxTap(old));
                    }
                    *slot = tap;
                }
                // The track went away between the enqueue and the drain.
                None => {
                    if let Some(orphan) = tap {
                        let _ = retire.push(Retired::FxTap(orphan));
                    }
                }
            },
        }
    }
}

#[cfg(test)]
mod tests {
    use super::track::TrackSource;
    use super::*;
    use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};

    /// In-memory test source that yields a fixed buffer once, then silence.
    struct VecSource {
        data: Vec<f32>,
        pos: usize,
    }

    impl VecSource {
        fn new(data: Vec<f32>) -> Self {
            Self { data, pos: 0 }
        }
    }

    impl TrackSource for VecSource {
        fn read(&mut self, out: &mut [f32]) -> usize {
            let n = out.len().min(self.data.len() - self.pos);
            out[..n].copy_from_slice(&self.data[self.pos..self.pos + n]);
            self.pos += n;
            n
        }
    }

    fn play(mixer: &mut MultiTrackMixer, id: u64) {
        mixer
            .track_shared(id)
            .unwrap()
            .set_state(TrackState::Playing);
    }

    #[test]
    fn empty_mixer_outputs_silence() {
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let mut out = [9.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(out, [0.0, 0.0, 0.0, 0.0]);
    }

    #[test]
    fn two_tracks_sum_additively() {
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (a, _) = mixer.add_track();
        let (b, _) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0, 2.0, 3.0, 4.0]))));
        mixer.set_track_source(b, Some(Box::new(VecSource::new(vec![0.5, 0.5, 0.5, 0.5]))));
        play(&mut mixer, a);
        play(&mut mixer, b);

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(out, [1.5, 2.5, 3.5, 4.5]);
    }

    #[test]
    fn equal_power_pan_is_unity_at_center_and_constant_power() {
        use crate::multitrack::track::equal_power_pan;
        // Center passes through unchanged (both channels at unity), so adding a pan
        // control never attenuates an un-panned track.
        let (l, r) = equal_power_pan(0.0);
        assert!(
            (l - 1.0).abs() < 1e-6 && (r - 1.0).abs() < 1e-6,
            "center=({l},{r})"
        );
        // Hard left/right place all energy on one channel at √2 (the +3 dB the
        // equal-power law boosts the extreme to, relative to a unity-center reference).
        let (l, r) = equal_power_pan(-1.0);
        assert!(
            (l - std::f32::consts::SQRT_2).abs() < 1e-6 && r.abs() < 1e-6,
            "left=({l},{r})"
        );
        let (l, r) = equal_power_pan(1.0);
        assert!(
            l.abs() < 1e-6 && (r - std::f32::consts::SQRT_2).abs() < 1e-6,
            "right=({l},{r})"
        );
        // Power (L² + R²) is constant across the whole sweep.
        for p in [-1.0, -0.5, 0.0, 0.3, 1.0f32] {
            let (l, r) = equal_power_pan(p);
            assert!(
                (l * l + r * r - 2.0).abs() < 1e-5,
                "power not constant at {p}"
            );
        }
        // Out-of-range positions clamp instead of extrapolating.
        let (l, r) = equal_power_pan(-5.0);
        assert!((l - std::f32::consts::SQRT_2).abs() < 1e-6 && r.abs() < 1e-6);
    }

    #[test]
    fn track_pan_hard_left_silences_right_channel() {
        // A stereo track panned hard left must, once the pan smoother settles, place its
        // energy on the left channel (boosted to √2) and silence the right.
        let mut mixer = MultiTrackMixer::new(48_000.0, 2);
        let (a, shared) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0f32; 4096]))));
        shared.set_pan(-1.0);
        play(&mut mixer, a);

        let mut out = vec![0.0f32; 4096];
        mixer.mix(&mut out);

        let (l, r) = (out[out.len() - 2], out[out.len() - 1]);
        assert!(r.abs() < 1e-3, "right should be silent, got {r}");
        assert!(
            (l - std::f32::consts::SQRT_2).abs() < 1e-2,
            "left should be ~√2, got {l}"
        );
    }

    #[test]
    fn master_pan_hard_right_silences_left_channel() {
        // Master pan applies the same law once over the summed mix.
        let mut mixer = MultiTrackMixer::new(48_000.0, 2);
        let (a, _) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0f32; 4096]))));
        mixer.master_shared().set_master_pan(1.0);
        play(&mut mixer, a);

        let mut out = vec![0.0f32; 4096];
        mixer.mix(&mut out);

        let (l, r) = (out[out.len() - 2], out[out.len() - 1]);
        assert!(l.abs() < 1e-3, "left should be silent, got {l}");
        assert!(
            (r - std::f32::consts::SQRT_2).abs() < 1e-2,
            "right should be ~√2, got {r}"
        );
    }

    #[test]
    fn additive_equals_sum_of_individual_renders() {
        // The N-track mix must equal the sample-wise sum of each track rendered
        // alone — the regression guard against the serial-mixing bug.
        let sources = [
            vec![0.1f32, -0.2, 0.3, -0.4, 0.5, -0.6],
            vec![0.05f32, 0.05, -0.1, 0.2, -0.3, 0.4],
            vec![1.0f32, 1.0, 1.0, 1.0, 1.0, 1.0],
        ];

        let mut reference = vec![0.0f32; 6];
        for src in &sources {
            for (r, &s) in reference.iter_mut().zip(src) {
                *r += s;
            }
        }

        let mut mixer = MultiTrackMixer::new(48_000.0, 2);
        for src in &sources {
            let (id, _) = mixer.add_track();
            mixer.set_track_source(id, Some(Box::new(VecSource::new(src.clone()))));
            play(&mut mixer, id);
        }

        let mut out = vec![0.0f32; 6];
        mixer.mix(&mut out);
        for (o, r) in out.iter().zip(&reference) {
            assert!((o - r).abs() < 1e-6, "out={out:?} reference={reference:?}");
        }
    }

    #[test]
    fn gain_converges_to_target_over_time() {
        // The gain is ramped (anti-zipper), so it approaches the target rather
        // than snapping; over enough samples it must settle at 0.25.
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (a, shared) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0; 2048]))));
        shared.set_gain(0.25);
        play(&mut mixer, a);

        let mut out = vec![0.0f32; 2048];
        mixer.mix(&mut out);
        // The tail (well past ~8 time constants of the 5 ms ramp) sits at the
        // target gain.
        for &s in &out[1800..] {
            assert!(
                (s - 0.25).abs() < 1e-3,
                "tail sample {s} not at target 0.25"
            );
        }
    }

    #[test]
    fn gain_change_ramps_rather_than_clicks() {
        // Regression guard for zipper noise: a gain step must not appear as an
        // instantaneous jump on the very first sample of the next block.
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (a, shared) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0; 4096]))));
        play(&mut mixer, a);

        // First block settles the gain at the default 1.0.
        let mut out = vec![0.0f32; 2048];
        mixer.mix(&mut out);
        assert!((out[out.len() - 1] - 1.0).abs() < 1e-3);

        // Drop the gain and render another block; the first samples must still
        // be near 1.0 and only gradually descend, never jumping straight to 0.0.
        shared.set_gain(0.0);
        let mut out2 = vec![0.0f32; 2048];
        mixer.mix(&mut out2);
        assert!(
            out2[0] > 0.9,
            "first sample {} jumped instead of ramping",
            out2[0]
        );
        assert!(out2[0] < 1.0, "gain did not begin ramping down");
        // Monotonically non-increasing as it fades toward 0.0.
        for w in out2.windows(2) {
            assert!(
                w[1] <= w[0] + 1e-6,
                "ramp not monotonic: {} -> {}",
                w[0],
                w[1]
            );
        }
        assert!(out2[out2.len() - 1] < 1e-3, "did not reach target 0.0");
    }

    #[test]
    fn stopped_and_muted_tracks_are_silent() {
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (a, sa) = mixer.add_track();
        let (b, sb) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0; 4]))));
        mixer.set_track_source(b, Some(Box::new(VecSource::new(vec![1.0; 4]))));
        // a stays Stopped; b plays but is muted.
        sb.set_state(TrackState::Playing);
        sb.set_muted(true);
        let _ = sa;

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(out, [0.0, 0.0, 0.0, 0.0]);
    }

    #[test]
    fn solo_mutes_non_soloed_tracks() {
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (a, sa) = mixer.add_track();
        let (b, sb) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0; 4]))));
        mixer.set_track_source(b, Some(Box::new(VecSource::new(vec![2.0; 4]))));
        sa.set_state(TrackState::Playing);
        sb.set_state(TrackState::Playing);
        sb.set_soloed(true);

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        // Only b (soloed) is audible.
        for &s in &out {
            assert!((s - 2.0).abs() < 1e-6);
        }
    }

    #[test]
    fn underrun_is_silence_padded() {
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (a, _) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0, 1.0]))));
        play(&mut mixer, a);

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(out, [1.0, 1.0, 0.0, 0.0]);
    }

    #[test]
    fn remove_keeps_other_track_ids_valid() {
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (a, _) = mixer.add_track();
        let (b, sb) = mixer.add_track();
        mixer.set_track_source(b, Some(Box::new(VecSource::new(vec![3.0; 4]))));
        play(&mut mixer, b);

        assert!(mixer.remove_track(a));
        assert!(!mixer.remove_track(a));
        // b's id and shared handle still resolve after a was removed.
        assert!(mixer.track_shared(b).is_some());
        sb.set_gain(1.0);

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        for &s in &out {
            assert!((s - 3.0).abs() < 1e-6);
        }
    }

    #[test]
    fn play_all_starts_every_track_in_one_call() {
        // A single play_all() must flip all tracks to Playing, so the very next
        // mix renders every track together — sample-accurate start.
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (a, _) = mixer.add_track();
        let (b, _) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0; 4]))));
        mixer.set_track_source(b, Some(Box::new(VecSource::new(vec![2.0; 4]))));

        // Nothing is audible before play_all.
        let mut pre = [0.0f32; 4];
        mixer.mix(&mut pre);
        assert_eq!(pre, [0.0, 0.0, 0.0, 0.0]);

        mixer.play_all();
        assert_eq!(mixer.track_shared(a).unwrap().state(), TrackState::Playing);
        assert_eq!(mixer.track_shared(b).unwrap().state(), TrackState::Playing);

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        // Both tracks contribute on the same block: 1.0 + 2.0.
        for &s in &out {
            assert!((s - 3.0).abs() < 1e-6, "out={out:?}");
        }
    }

    #[test]
    fn master_gain_scales_the_summed_mix() {
        // A master gain of 0.5 must halve the whole mix. The gain is ramped, so
        // the tail (well past the 5 ms ramp) settles at the target.
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (a, _) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0; 4096]))));
        play(&mut mixer, a);
        mixer.master_shared().set_master_gain(0.5);

        let mut out = vec![0.0f32; 4096];
        mixer.mix(&mut out);
        for &s in &out[3800..] {
            assert!(
                (s - 0.5).abs() < 1e-3,
                "tail sample {s} not at master target 0.5"
            );
        }
    }

    #[test]
    fn unity_master_gain_is_bit_exact_passthrough() {
        // The default (untouched) master gain must not perturb the mix at all.
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (a, _) = mixer.add_track();
        let (b, _) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0, 2.0, 3.0, 4.0]))));
        mixer.set_track_source(b, Some(Box::new(VecSource::new(vec![0.5, 0.5, 0.5, 0.5]))));
        play(&mut mixer, a);
        play(&mut mixer, b);

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(out, [1.5, 2.5, 3.5, 4.5]);
    }

    #[test]
    fn uncabled_stereo_session_is_bit_exact() {
        // The acceptance criterion for the whole routing feature: with nothing routed, no source
        // width set and no master scope, the mix has to come out bit-for-bit as it did before any
        // of it existed. Every fast path stays intact or this fails on the first sample.
        let mut mixer = MultiTrackMixer::new(48_000.0, 2);
        let (a, sa) = mixer.add_track();
        let (b, sb) = mixer.add_track();
        mixer.set_track_source(
            a,
            Some(Box::new(VecSource::new(vec![0.1, -0.2, 0.3, -0.4]))),
        );
        mixer.set_track_source(
            b,
            Some(Box::new(VecSource::new(vec![0.5, 0.5, -0.5, -0.5]))),
        );
        sa.set_state(TrackState::Playing);
        sb.set_state(TrackState::Playing);

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);

        // Exact f32 sums, not rounded literals — the point is that nothing touched the samples
        // beyond the plain addition.
        assert_eq!(out, [0.1 + 0.5, -0.2 + 0.5, 0.3 - 0.5, -0.4 - 0.5]);
    }

    #[test]
    fn master_scope_leaves_the_direct_out_untouched() {
        // A click feed on channels 2/3 must reach the driver exactly as mixed, while the main
        // pair still gets the master gain — that is what makes a direct out direct.
        let mut mixer = MultiTrackMixer::new(48_000.0, 4);
        let (a, shared) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0f32; 8192]))));
        shared.set_state(TrackState::Playing);
        mixer.master_shared().set_master_gain(0.5);
        mixer.master_shared().set_master_channel_scope(&[0, 1]);

        let mut out = vec![0.0f32; 8192];
        mixer.mix(&mut out);

        // Past the 5 ms master ramp the scoped pair sits at the target, the rest is bit-exact.
        let tail = &out[out.len() - 4..];
        assert!((tail[0] - 0.5).abs() < 1e-3, "L not scoped: {}", tail[0]);
        assert!((tail[1] - 0.5).abs() < 1e-3, "R not scoped: {}", tail[1]);
        assert_eq!(tail[2], 1.0, "channel 2 must bypass the master stage");
        assert_eq!(tail[3], 1.0, "channel 3 must bypass the master stage");
    }

    #[test]
    fn a_master_fade_out_silences_the_scope_and_leaves_the_direct_out() {
        let mut mixer = MultiTrackMixer::new(48_000.0, 4);
        let (a, shared) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0f32; 8192]))));
        shared.set_state(TrackState::Playing);
        mixer.master_shared().set_master_channel_scope(&[0, 1]);
        mixer.master_shared().master_fade().request(0.0, 1024);

        let mut out = vec![0.0f32; 8192];
        mixer.mix(&mut out);

        let tail = &out[out.len() - 4..];
        assert_eq!(tail[0], 0.0);
        assert_eq!(tail[1], 0.0);
        assert_eq!(tail[2], 1.0, "a direct out does not fade with the master");
        assert!(mixer.master_shared().master_fade().is_done());
        assert_eq!(
            mixer.master_shared().master_gain(),
            1.0,
            "the user's gain stays put"
        );
    }

    #[test]
    fn a_track_fade_leaves_the_other_tracks_alone() {
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (a, sa) = mixer.add_track();
        let (b, _) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0; 4096]))));
        mixer.set_track_source(b, Some(Box::new(VecSource::new(vec![0.25; 4096]))));
        play(&mut mixer, a);
        play(&mut mixer, b);
        sa.fade().request(0.0, 256);

        let mut out = vec![0.0f32; 4096];
        mixer.mix(&mut out);

        assert!(
            (out[4000] - 0.25).abs() < 1e-6,
            "only b is left: {}",
            out[4000]
        );
        assert!(sa.fade().is_done());
    }

    #[test]
    fn empty_master_scope_is_the_whole_bus() {
        // The default has to stay what it always was: the master stage owns every channel.
        let mut mixer = MultiTrackMixer::new(48_000.0, 4);
        let (a, shared) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0f32; 8192]))));
        shared.set_state(TrackState::Playing);
        mixer.master_shared().set_master_gain(0.5);

        let mut out = vec![0.0f32; 8192];
        mixer.mix(&mut out);

        for &s in &out[out.len() - 4..] {
            assert!((s - 0.5).abs() < 1e-3, "every channel takes the gain: {s}");
        }
    }

    #[test]
    fn a_master_scope_is_never_seen_half_changed() {
        // Not even the whole bus in between: that would run the limiter over the direct outs.
        const SCOPES: [&[u32]; 3] = [&[0, 1], &[2, 3], &[4, 5, 6]];
        let shared = Arc::new(MixerShared::new());
        shared.set_master_channel_scope(SCOPES[0]);

        let stop = Arc::new(AtomicBool::new(false));
        let writer = {
            let (shared, stop) = (Arc::clone(&shared), Arc::clone(&stop));
            std::thread::spawn(move || {
                while !stop.load(Ordering::Relaxed) {
                    SCOPES
                        .iter()
                        .for_each(|s| shared.set_master_channel_scope(s));
                }
            })
        };

        let odd = (0..500_000)
            .filter_map(|_| shared.load_master_channel_scope())
            .find(|scope| !SCOPES.contains(&scope.channels()));
        stop.store(true, Ordering::Relaxed);
        writer.join().unwrap();
        assert!(odd.is_none(), "nobody asked for {odd:?}");
    }

    #[test]
    fn cleared_master_scope_goes_back_to_the_whole_bus() {
        let mut mixer = MultiTrackMixer::new(48_000.0, 4);
        let (a, shared) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0f32; 16_384]))));
        shared.set_state(TrackState::Playing);
        let master = mixer.master_shared();
        master.set_master_gain(0.5);
        master.set_master_channel_scope(&[0, 1]);

        let mut out = vec![0.0f32; 8192];
        mixer.mix(&mut out);
        master.clear_master_channel_scope();
        mixer.mix(&mut out);

        for &s in &out[out.len() - 4..] {
            assert!(
                (s - 0.5).abs() < 1e-3,
                "scope cleared, gain everywhere: {s}"
            );
        }
    }

    #[test]
    fn master_peaks_reflect_the_output_level() {
        // A full-scale stereo mix must report a peak near 1.0 on both channels.
        let mut mixer = MultiTrackMixer::new(48_000.0, 2);
        let (a, _) = mixer.add_track();
        mixer.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0f32; 1024]))));
        play(&mut mixer, a);

        let shared = mixer.master_shared();
        let mut out = vec![0.0f32; 1024];
        mixer.mix(&mut out);
        assert!(
            (shared.master_peak_l() - 1.0).abs() < 1e-6,
            "left peak {}",
            shared.master_peak_l()
        );
        assert!(
            (shared.master_peak_r() - 1.0).abs() < 1e-6,
            "right peak {}",
            shared.master_peak_r()
        );
    }

    #[test]
    fn clock_advances_by_frame_count() {
        let mut mixer = MultiTrackMixer::new(48_000.0, 2);
        let mut out = [0.0f32; 8]; // 4 stereo frames
        mixer.mix(&mut out);
        assert_eq!(mixer.clock().position(), 4);
    }

    #[test]
    fn track_vector_is_preallocated_and_never_reallocates_on_mix() {
        // The track vector is reserved to MAX_TRACKS up front; draining queued
        // AddTrack commands on the audio thread must not grow (reallocate) it.
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        assert_eq!(mixer.tracks.capacity(), MAX_TRACKS);

        let (mut ctl, rx) = command_channel(
            64,
            mixer.sample_rate(),
            mixer.channels(),
            mixer.max_buffer_size(),
        );
        mixer.attach_command_receiver(rx);
        for _ in 0..8 {
            ctl.add_track().unwrap();
        }
        let mut out = [0.0f32; 16];
        mixer.mix(&mut out);

        assert_eq!(mixer.track_count(), 8);
        // Capacity unchanged → no reallocation occurred on the audio thread.
        assert_eq!(mixer.tracks.capacity(), MAX_TRACKS);
    }

    /// A [`TrackSource`] that emits a monotonically increasing sample ramp (each
    /// sample equals its global index) and records how many samples it has been
    /// asked for.  The ramp lets the mix output be checked for gap-free continuity
    /// across blocks, while the counter lets each track's consumption be compared
    /// to the transport clock — together detecting any inter-track or clock drift.
    struct RampSource {
        next: u64,
        read_total: Arc<AtomicU64>,
    }

    impl RampSource {
        fn new(read_total: Arc<AtomicU64>) -> Self {
            Self {
                next: 0,
                read_total,
            }
        }
    }

    impl TrackSource for RampSource {
        fn read(&mut self, out: &mut [f32]) -> usize {
            for s in out.iter_mut() {
                *s = self.next as f32;
                self.next += 1;
            }
            self.read_total
                .fetch_add(out.len() as u64, Ordering::Relaxed);
            out.len()
        }
    }

    #[test]
    fn tracks_stay_sample_locked_over_many_blocks_no_drift() {
        // 2.4 sync-drift regression: many tracks driven by the shared clock must
        // advance in exact lockstep over thousands of blocks.  The mixed output
        // stays a gap-free sum of ramps (any skipped or repeated sample would break
        // the continuity), the clock advances by exactly one frame per output frame,
        // and every track consumes exactly the clock's worth of samples — zero
        // accumulated drift.  The default track gain is unity and its smoother rests
        // there, so the ramp arithmetic stays exact.
        const CHANNELS: u16 = 1;
        const BLOCK: usize = 512;
        const BLOCKS: usize = 4000;
        const TRACKS: usize = 3;

        let mut mixer = MultiTrackMixer::new(48_000.0, CHANNELS);
        let counters: Vec<Arc<AtomicU64>> =
            (0..TRACKS).map(|_| Arc::new(AtomicU64::new(0))).collect();
        for c in &counters {
            let (id, _) = mixer.add_track();
            mixer.set_track_source(id, Some(Box::new(RampSource::new(c.clone()))));
            play(&mut mixer, id);
        }

        let mut out = [0.0f32; BLOCK];
        for block in 0..BLOCKS {
            mixer.mix(&mut out);
            for (i, &sample) in out.iter().enumerate() {
                let global = block as u64 * BLOCK as u64 + i as u64;
                let expected = (TRACKS as u64 * global) as f32;
                assert_eq!(
                    sample, expected,
                    "sync drift at block {block}, offset {i}: got {sample}, expected {expected}"
                );
            }
        }

        let total_frames = (BLOCKS * BLOCK) as u64;
        assert_eq!(
            mixer.clock().position(),
            total_frames,
            "clock must advance by exactly one frame per output frame"
        );
        for (t, c) in counters.iter().enumerate() {
            assert_eq!(
                c.load(Ordering::Relaxed),
                total_frames * CHANNELS as u64,
                "track {t} consumed a different sample count than the clock → drift"
            );
        }
    }

    /// A ramp that is not ready until the test says so, like a file source whose prefetch is
    /// still decoding at the new place.
    struct LateSource {
        ramp: RampSource,
        ready: Arc<AtomicBool>,
    }

    impl TrackSource for LateSource {
        fn read(&mut self, out: &mut [f32]) -> usize {
            self.ramp.read(out)
        }

        fn ready(&mut self) -> bool {
            self.ready.load(Ordering::Relaxed)
        }
    }

    const GATE_BLOCK: usize = 64;

    /// One ready ramp and one late one, both playing. Back: the mixer, the late one's switch,
    /// and the samples each has been asked for.
    fn gate_rig(
        gated_first: bool,
    ) -> (
        MultiTrackMixer,
        Arc<AtomicBool>,
        Arc<AtomicU64>,
        Arc<AtomicU64>,
    ) {
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (early_read, late_read) = (Arc::new(AtomicU64::new(0)), Arc::new(AtomicU64::new(0)));
        let ready = Arc::new(AtomicBool::new(false));

        let (early, shared) = mixer.add_track();
        shared.set_gated(gated_first);
        mixer.set_track_source(early, Some(Box::new(RampSource::new(early_read.clone()))));
        let (late, _) = mixer.add_track();
        let source = LateSource {
            ramp: RampSource::new(late_read.clone()),
            ready: ready.clone(),
        };
        mixer.set_track_source(late, Some(Box::new(source)));

        play(&mut mixer, early);
        play(&mut mixer, late);
        (mixer, ready, early_read, late_read)
    }

    #[test]
    fn resume_gate_brings_every_track_back_on_the_same_block() {
        let (mut mixer, ready, early_read, late_read) = gate_rig(true);
        let shared = mixer.master_shared();
        let mut out = [0.0f32; GATE_BLOCK];

        shared.arm_resume_gate();
        for _ in 0..3 {
            mixer.mix(&mut out);
            assert!(out.iter().all(|&s| s == 0.0), "held blocks are silent");
        }
        assert_eq!(
            early_read.load(Ordering::Relaxed),
            0,
            "the ready track waited, its source untouched"
        );
        assert!(shared.take_resume_gate_report().is_none());

        ready.store(true, Ordering::Relaxed);
        mixer.mix(&mut out);

        for (i, &sample) in out.iter().enumerate() {
            assert_eq!(sample, 2.0 * i as f32, "both ramps start on the same frame");
        }
        assert_eq!(
            late_read.load(Ordering::Relaxed),
            early_read.load(Ordering::Relaxed)
        );
        assert_eq!(
            shared.take_resume_gate_report(),
            Some((3 * GATE_BLOCK as u64, false))
        );
        assert!(!shared.resume_gate_armed());
    }

    /// Ready only after it has been asked `asks` times — a file source drops what the seek left
    /// in its ring when asked, and its prefetch can refill only after that.
    struct AskedSource {
        asks: u32,
    }

    impl TrackSource for AskedSource {
        fn read(&mut self, out: &mut [f32]) -> usize {
            out.fill(1.0);
            out.len()
        }

        fn ready(&mut self) -> bool {
            self.asks = self.asks.saturating_sub(1);
            self.asks == 0
        }
    }

    /// Thirty sources that each need two asks are ready after two blocks, not sixty: the gate
    /// asks all of them every block instead of stopping at the first one still waiting.
    #[test]
    fn resume_gate_asks_every_source_every_block() {
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        for _ in 0..30 {
            let (id, _) = mixer.add_track();
            mixer.set_track_source(id, Some(Box::new(AskedSource { asks: 2 })));
            play(&mut mixer, id);
        }
        let shared = mixer.master_shared();
        let mut out = [0.0f32; GATE_BLOCK];

        shared.arm_resume_gate();
        mixer.mix(&mut out);
        mixer.mix(&mut out);

        assert!(!shared.resume_gate_armed());
        assert_eq!(
            shared.take_resume_gate_report(),
            Some((GATE_BLOCK as u64, false))
        );
        assert_eq!(out[0], 30.0, "all thirty come in on the releasing block");
    }

    #[test]
    fn resume_gate_gives_up_on_a_source_that_never_comes() {
        let (mut mixer, _never, early_read, _) = gate_rig(true);
        let shared = mixer.master_shared();
        let mut out = [0.0f32; GATE_BLOCK];
        let limit = (RESUME_GATE_MAX_SECONDS * 48_000.0) as u64;

        shared.arm_resume_gate();
        let mut blocks = 0u64;
        while shared.resume_gate_armed() && blocks < 10_000 {
            mixer.mix(&mut out);
            blocks += 1;
        }

        let (held, gave_up) = shared
            .take_resume_gate_report()
            .expect("a release was reported");
        assert!(gave_up);
        assert!(held >= limit && held < limit + GATE_BLOCK as u64);
        assert!(
            early_read.load(Ordering::Relaxed) > 0,
            "the block it gave up on already plays"
        );
    }

    #[test]
    fn resume_gate_leaves_a_live_input_alone() {
        let (mut mixer, ready, early_read, late_read) = gate_rig(false);
        let shared = mixer.master_shared();
        let mut out = [0.0f32; GATE_BLOCK];

        shared.arm_resume_gate();
        mixer.mix(&mut out);
        mixer.mix(&mut out);

        assert_eq!(
            early_read.load(Ordering::Relaxed),
            2 * GATE_BLOCK as u64,
            "the input kept playing"
        );
        assert_eq!(out[1], (GATE_BLOCK + 1) as f32);
        assert_eq!(late_read.load(Ordering::Relaxed), 0);

        ready.store(true, Ordering::Relaxed);
        mixer.mix(&mut out);
        assert!(!shared.resume_gate_armed());
    }

    #[test]
    fn an_armed_gate_with_nothing_playing_waits_for_the_start() {
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let read = Arc::new(AtomicU64::new(0));
        let (id, _) = mixer.add_track();
        mixer.set_track_source(id, Some(Box::new(RampSource::new(read.clone()))));
        let shared = mixer.master_shared();
        let mut out = [0.0f32; GATE_BLOCK];

        shared.arm_resume_gate();
        mixer.mix(&mut out);
        assert!(shared.resume_gate_armed(), "stopped tracks leave it armed");

        play(&mut mixer, id);
        mixer.mix(&mut out);
        assert!(!shared.resume_gate_armed());
        assert_eq!(shared.take_resume_gate_report(), Some((0, false)));
        assert_eq!(out[5], 5.0);
    }
}
