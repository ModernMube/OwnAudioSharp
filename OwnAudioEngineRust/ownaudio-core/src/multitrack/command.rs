//! Lock-free command channel between the control thread (FFI / C#) and the
//! audio thread that owns the [`MultiTrackMixer`].
//!
//! # Why
//!
//! The mixer's structure — its set of tracks, each track's audio source, and
//! each track's effect chain — must only ever be mutated by the thread that
//! runs [`MultiTrackMixer::mix`].  If the control thread mutated the track
//! vector or an effect chain while the audio thread iterated it, a reallocation
//! would be an immediate data race / use-after-free.
//!
//! # How
//!
//! All structural changes are expressed as [`MixerCommand`]s and pushed onto a
//! single-producer/single-consumer (`rtrb`) ring buffer by the
//! [`MixerController`].  The audio thread drains the queue **allocation-free**
//! at the very start of every render block (see
//! [`MultiTrackMixer::mix`]) and applies the changes itself, so it remains the
//! sole owner of its data.
//!
//! Removing a track, source or effect must not free heap memory on the audio
//! thread (a deallocation can block).  Instead the removed resource is moved —
//! by value, into a pre-allocated ring slot, never boxed on the audio thread —
//! onto the [`Retired`] return queue, and the control thread drops it later via
//! [`MixerController::collect_retired`].
//!
//! Track and effect vectors are pre-allocated (see [`super::MAX_TRACKS`] and
//! [`super::track::MAX_EFFECTS_PER_TRACK`]); a command that would exceed the
//! reserved capacity is refused on the audio thread by retiring the payload
//! rather than reallocating.

use rtrb::{Consumer, Producer, RingBuffer};
use std::sync::Arc;

use crate::effects::{
    spare_for, Effect, EffectEntry, EffectType, LatencyParam, LatencyStage, METER_CURRENT_GAIN,
};
use crate::ringbuffer::{ring_buffer, RingBufferReader, RingBufferWriter};

use super::fx_tap::{fx_tap, FxTap, FxTapReader};
use super::track::{
    PdcDelay, SourceWidth, Track, TrackShared, TrackSource, TrackState, WiderBuffers,
};

/// Upper bound (exclusive) of effect parameter ids probed for their default
/// values when an effect is added, so the control-side shadow can answer
/// [`MixerController::get_effect_param`] while the effect itself lives on the
/// audio thread.  An id the shadow doesn't know is refused, so this has to cover
/// every setting there is: they all live below the meters.
const PARAM_PROBE_MAX: u32 = METER_CURRENT_GAIN;

/// A structural change to be applied by the audio thread at the top of the next
/// render block.  Payloads that own heap memory are carried by value so moving
/// them through the ring buffer never allocates on the audio thread. A track is
/// big and every slot is as wide as the widest command, so that one goes boxed,
/// and stays in its box until the control thread gets it back.
pub enum MixerCommand {
    /// Insert a fully-constructed track (built on the control thread).
    AddTrack(Box<Track>),
    /// Remove the track with this id; the removed track is retired.
    RemoveTrack(u64),
    /// Replace a track's audio source; any previous source is retired.
    SetTrackSource {
        /// Target track id.
        track_id: u64,
        /// New source, or `None` to silence the track.
        source: Option<Box<dyn TrackSource>>,
        /// Width that goes with the source, `None` leaves it.
        width: Option<SourceWidth>,
    },
    /// Move a track to another processing width.
    SetSourceWidth {
        /// Target track id.
        track_id: u64,
        /// The width and the buffers for it.
        width: SourceWidth,
    },
    /// Append an effect (with its stable id) to a track's chain.
    AddEffect {
        /// Target track id.
        track_id: u64,
        /// Stable effect id assigned by the controller.
        effect_id: u64,
        /// The effect itself, constructed on the control thread.
        effect: Box<dyn Effect>,
    },
    /// Remove an effect by id; the removed effect is retired.
    RemoveEffect {
        /// Target track id.
        track_id: u64,
        /// Effect id to remove.
        effect_id: u64,
    },
    /// Set a numeric parameter on an effect.
    SetEffectParam {
        /// Target track id.
        track_id: u64,
        /// Target effect id.
        effect_id: u64,
        /// Effect-specific parameter id.
        param_id: u32,
        /// New value (the effect clamps it).
        value: f32,
    },
    /// Clear an effect's internal state; its parameters stay put.
    ResetEffect {
        /// Target track id.
        track_id: u64,
        /// Target effect id.
        effect_id: u64,
    },
    /// Enable or bypass an effect.
    SetEffectEnabled {
        /// Target track id.
        track_id: u64,
        /// Target effect id.
        effect_id: u64,
        /// `true` to enable, `false` to bypass.
        enabled: bool,
    },
    /// Set a track's plugin delay compensation, in frames.
    SetTrackDelay {
        /// Target track id.
        track_id: u64,
        /// Compensation delay in frames (`max_chain_latency − this_chain_latency`).
        delay_frames: u32,
        /// Delay line for it, sized by [`PdcDelay::ring_for`].
        ring: Vec<f32>,
    },
    /// Install (or clear) the master-output capture sink. When present, the audio
    /// thread copies every rendered master block into it after master effects and
    /// gain, so the control thread can persist the mix (e.g. record to a file).
    /// The previously installed sink, if any, is retired for control-thread drop.
    SetCaptureSink {
        /// New capture writer, or `None` to stop capturing.
        sink: Option<RingBufferWriter>,
    },
    /// Install (or clear) the pre/post tap around an effect chain, so a
    /// control-side analyser can compare the audio going in with the audio
    /// coming out. The previously installed tap, if any, is retired.
    SetFxTap {
        /// Target track id, or [`super::MASTER_EFFECT_TARGET`] for the master chain.
        track_id: u64,
        /// New tap, or `None` to stop tapping.
        tap: Option<FxTap>,
    },
}

/// A resource removed by the audio thread and handed back to the control thread
/// for deallocation, so the heap free never happens on the real-time path.
pub enum Retired {
    /// A removed (or capacity-refused) track.
    Track(Box<Track>),
    /// A removed (or capacity-refused) effect.
    Effect(EffectEntry),
    /// A replaced or orphaned audio source.
    Source(Box<dyn TrackSource>),
    /// A replaced or cleared master-output capture sink.
    CaptureSink(RingBufferWriter),
    /// A replaced, cleared or orphaned effect-chain tap.
    FxTap(FxTap),
    /// A delay line the compensation has outgrown, or one for a track that is gone.
    DelayLine(Vec<f32>),
    /// What a track had before it got wider.
    Buffers(Box<WiderBuffers>),
}

/// Error returned when a command cannot be enqueued because the queue is full.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum CommandError {
    /// The command ring buffer is full; the caller should retry later.
    QueueFull,
}

/// Control-side mirror of one effect's parameter values.
///
/// The effect itself is owned by the audio thread once it has been drained from
/// the command queue, so its parameters can no longer be read directly from the
/// control thread.  This shadow caches every parameter value — seeded with the
/// effect's defaults when it is added and updated on every
/// [`MixerController::set_effect_param`] — so `get_param` can be answered
/// synchronously without ever touching the audio thread.
struct EffectShadow {
    /// Stable effect id this shadow mirrors.
    effect_id: u64,
    /// Id of the track that owns the effect, so the shadow can be dropped when
    /// the whole track is removed.
    track_id: u64,
    kind: EffectType,
    /// Cached `(param_id, value)` pairs.  A small linear vector: the parameter
    /// count per effect is tiny (≤ 32) and lookups happen off the audio thread.
    params: Vec<(u32, f32)>,
    /// Processing latency this effect introduces, in frames, cached so the
    /// controller can recompute plugin delay compensation when effects change
    /// without reaching into the audio thread.
    latency: u32,
    /// How a parameter moves `latency`, grabbed from the effect at add time.
    latency_param: Option<LatencyParam>,
    /// Same for a stage that brings its own latency along.
    latency_stage: Option<LatencyStage>,
}

impl EffectShadow {
    /// Returns the cached value for `param_id`, or `None` when unknown.
    fn get(&self, param_id: u32) -> Option<f32> {
        self.params
            .iter()
            .find(|(id, _)| *id == param_id)
            .map(|(_, v)| *v)
    }

    /// Updates the cached value for `param_id`.  Returns `true` when the
    /// parameter is one this effect exposes (i.e. it was seeded at add time).
    fn set(&mut self, param_id: u32, value: f32) -> bool {
        match self.params.iter_mut().find(|(id, _)| *id == param_id) {
            Some(slot) => {
                slot.1 = value;
                true
            }
            None => false,
        }
    }

    /// Latency of the effect now that `param_id` is at `value`. Call it after [`Self::set`].
    fn latency_after(&self, param_id: u32, value: f32) -> u32 {
        match (self.latency_param, self.latency_stage) {
            (Some(lp), _) if lp.param_id == param_id && value.is_finite() => lp.frames_for(value),
            (_, Some(stage)) => stage.frames_for(&|id| self.get(id)),
            _ => self.latency,
        }
    }
}

/// The audio-thread end of the command channel: the command queue to drain and
/// the retirement queue to push removed resources onto.
///
/// Held by the [`MultiTrackMixer`] (see
/// [`MultiTrackMixer::attach_command_receiver`]).  Both ends are touched only
/// from the audio thread, so neither blocks nor allocates.
pub struct CommandReceiver {
    pub(crate) commands: Consumer<MixerCommand>,
    pub(crate) retire: Producer<Retired>,
}

/// The control-thread end of the command channel.
///
/// Builds tracks and effects (allocating on the control thread), assigns their
/// stable ids, enqueues the corresponding [`MixerCommand`]s, and keeps a
/// registry of each live track's [`TrackShared`] so parameter handles can be
/// returned synchronously without ever touching the audio thread's data.
pub struct MixerController {
    commands: Producer<MixerCommand>,
    retired: Consumer<Retired>,
    next_track_id: u64,
    next_effect_id: u64,
    sample_rate: f32,
    /// Mixer output channel count, used to pre-build each new track's stretch
    /// stage on this (control) thread.
    channels: u16,
    max_buffer_size: usize,
    /// Live tracks' shared parameter blocks, kept so the control thread can
    /// answer parameter queries without reaching into the mixer.
    track_registry: Vec<(u64, Arc<TrackShared>)>,
    /// Control-side shadow of each live effect's parameters (see
    /// [`EffectShadow`]), so `get_param` is answerable while the effect lives on
    /// the audio thread.
    effect_shadows: Vec<EffectShadow>,
    /// Last plugin-delay-compensation value (in frames) sent to each track, so a
    /// recompute only enqueues a [`MixerCommand::SetTrackDelay`] when a track's
    /// compensation actually changes — otherwise the command queue would take a
    /// write for every track on every effect edit.
    pdc_sent: Vec<(u64, u32)>,
    /// Tracks that had to get wider than they were built, and the width they are good for now.
    widened: Vec<(u64, u16)>,
}

/// Creates a paired [`MixerController`] / [`CommandReceiver`].
///
/// `capacity` is the maximum number of in-flight commands (and the size of the
/// retirement queue, so retirement can never overflow while the control thread
/// keeps up).  `sample_rate`, `channels` and `max_buffer_size` are used to build
/// new tracks on the control thread.
pub fn command_channel(
    capacity: usize,
    sample_rate: f32,
    channels: u16,
    max_buffer_size: usize,
) -> (MixerController, CommandReceiver) {
    let capacity = capacity.max(1);
    let (cmd_tx, cmd_rx) = RingBuffer::<MixerCommand>::new(capacity);
    let (retire_tx, retire_rx) = RingBuffer::<Retired>::new(capacity);

    let controller = MixerController {
        commands: cmd_tx,
        retired: retire_rx,
        next_track_id: 0,
        next_effect_id: 0,
        sample_rate,
        channels,
        max_buffer_size: max_buffer_size.max(1),
        track_registry: Vec::with_capacity(super::MAX_TRACKS),
        effect_shadows: Vec::new(),
        pdc_sent: Vec::with_capacity(super::MAX_TRACKS),
        widened: Vec::new(),
    };
    let receiver = CommandReceiver {
        commands: cmd_rx,
        retire: retire_tx,
    };
    (controller, receiver)
}

impl MixerController {
    /// Pushes a command, first draining the retirement queue so removed
    /// resources are freed promptly on this (control) thread.
    ///
    /// Keeping the retirement queue drained on every enqueue means the audio
    /// thread never finds it full and is never forced to drop a removed
    /// resource itself (a heap free on the real-time path).  Callers therefore
    /// do not need to remember to call [`MixerController::collect_retired`].
    fn enqueue(&mut self, command: MixerCommand) -> Result<(), CommandError> {
        self.collect_retired();
        self.commands
            .push(command)
            .map_err(|_| CommandError::QueueFull)
    }

    /// Builds a new track on the control thread, enqueues its insertion, and
    /// returns its stable id and a clone of its shared parameter block.
    ///
    /// The shared block is valid immediately (parameters can be set before the
    /// audio thread has even drained the insert command).
    pub fn add_track(&mut self) -> Result<(u64, Arc<TrackShared>), CommandError> {
        let id = self.next_track_id;
        let track = Track::new(id, self.sample_rate, self.channels, self.max_buffer_size);
        let shared = track.shared.clone();

        self.enqueue(MixerCommand::AddTrack(Box::new(track)))?;

        self.next_track_id += 1;
        self.track_registry.push((id, shared.clone()));
        // A fresh track has zero effect latency; recompute so it is delayed to
        // match any existing higher-latency track (and seeds its pdc_sent entry).
        self.recompute_pdc();
        Ok((id, shared))
    }

    /// Enqueues removal of the track with the given id and forgets its shared
    /// block.  Returns `false` if no such track is registered.
    pub fn remove_track(&mut self, id: u64) -> Result<bool, CommandError> {
        if !self.track_registry.iter().any(|(tid, _)| *tid == id) {
            return Ok(false);
        }
        self.enqueue(MixerCommand::RemoveTrack(id))?;
        self.track_registry.retain(|(tid, _)| *tid != id);
        // Drop the shadows of every effect that lived on the removed track.
        self.effect_shadows.retain(|s| s.track_id != id);
        self.pdc_sent.retain(|(tid, _)| *tid != id);
        self.widened.retain(|(tid, _)| *tid != id);
        // Removing the highest-latency track can lower the max, so re-slacken the
        // others' compensation.
        self.recompute_pdc();
        Ok(true)
    }

    /// Starts every registered track at once by flipping its shared state to
    /// [`TrackState::Playing`] from the control thread.
    ///
    /// Because all the state writes complete before the audio thread reads them
    /// in the next [`MultiTrackMixer::mix`], every track begins on the same
    /// render block — a sample-accurate start — without a per-track round-trip.
    /// Works whether or not the mixer has been moved onto the audio thread,
    /// since it touches only the shared (atomic) blocks the controller holds.
    /// The three `*_all` calls pass by a track that doesn't follow the transport
    /// ([`TrackShared::set_follows_transport`]).
    pub fn play_all(&self) {
        for (_, shared) in &self.track_registry {
            shared.set_transport_state(TrackState::Playing);
        }
    }

    /// Pauses every registered track at once by flipping its shared state to
    /// [`TrackState::Paused`] from the control thread.
    ///
    /// Like [`play_all`](Self::play_all), every state write completes before the
    /// audio thread reads them in the next [`MultiTrackMixer::mix`], so all
    /// tracks pause on the same render block without a per-track round-trip.
    pub fn pause_all(&self) {
        for (_, shared) in &self.track_registry {
            shared.set_transport_state(TrackState::Paused);
        }
    }

    /// Stops every registered track at once by flipping its shared state to
    /// [`TrackState::Stopped`] from the control thread (sample-accurate, no
    /// per-track round-trip).
    pub fn stop_all(&self) {
        for (_, shared) in &self.track_registry {
            shared.set_transport_state(TrackState::Stopped);
        }
    }

    /// Starts master-output capture: allocates a lock-free ring of
    /// `capacity_samples`, enqueues its writer as the mixer's capture sink, and
    /// returns the reader for the control thread to drain.
    ///
    /// The ring is sized on the control thread; the audio thread only ever writes
    /// into it (dropping any overflow), so a slow drain never blocks rendering.
    pub fn start_capture(
        &mut self,
        capacity_samples: usize,
    ) -> Result<RingBufferReader, CommandError> {
        let (writer, reader) = ring_buffer(capacity_samples.max(1));
        self.enqueue(MixerCommand::SetCaptureSink { sink: Some(writer) })?;
        Ok(reader)
    }

    /// Stops master-output capture by clearing the mixer's capture sink. The
    /// previously installed writer is retired for control-thread drop.
    pub fn stop_capture(&mut self) -> Result<(), CommandError> {
        self.enqueue(MixerCommand::SetCaptureSink { sink: None })
    }

    /// Starts tapping an effect chain, returning the reader the control thread
    /// drains for its pre/post pairs.
    ///
    /// `track_id` is a live track, or [`super::MASTER_EFFECT_TARGET`] for the
    /// master chain; anything else yields `None`. `capacity_samples` sizes each
    /// side of the ring — an analyser wants a couple of blocks, not seconds, since
    /// stale audio is of no use to it and overflow is dropped anyway.
    pub fn start_fx_tap(
        &mut self,
        track_id: u64,
        capacity_samples: usize,
    ) -> Result<Option<FxTapReader>, CommandError> {
        if track_id != super::MASTER_EFFECT_TARGET
            && !self.track_registry.iter().any(|(tid, _)| *tid == track_id)
        {
            return Ok(None);
        }

        let (tap, reader) = fx_tap(capacity_samples, self.channels);
        self.enqueue(MixerCommand::SetFxTap {
            track_id,
            tap: Some(tap),
        })?;
        Ok(Some(reader))
    }

    /// Stops tapping the chain, retiring the installed tap. Harmless when nothing
    /// is tapping.
    pub fn stop_fx_tap(&mut self, track_id: u64) -> Result<(), CommandError> {
        self.enqueue(MixerCommand::SetFxTap {
            track_id,
            tap: None,
        })
    }

    /// Enqueues a replacement of the track's audio source. Its width stays.
    pub fn set_track_source(
        &mut self,
        track_id: u64,
        source: Option<Box<dyn TrackSource>>,
    ) -> Result<(), CommandError> {
        self.enqueue(MixerCommand::SetTrackSource {
            track_id,
            source,
            width: None,
        })
    }

    /// Same, for a source that brings `channels` along. Both arrive on the same block, so the
    /// old source is never read at the new width.
    pub fn set_track_source_with_channels(
        &mut self,
        track_id: u64,
        source: Box<dyn TrackSource>,
        channels: u16,
    ) -> Result<(), CommandError> {
        let width = Some(self.width_for(track_id, channels));
        self.enqueue(MixerCommand::SetTrackSource {
            track_id,
            source: Some(source),
            width,
        })?;
        self.width_sent(track_id, channels);
        Ok(())
    }

    /// Sets how many channels the track decodes and processes at, `0` follows the bus.
    ///
    /// Wider than what the track was built for, it gets new buffers, made right here. What the
    /// stretch stage and the effects hold is dropped, so it's for binding a source rather than
    /// for mid-playback.
    pub fn set_source_channels(
        &mut self,
        track_id: u64,
        channels: u16,
    ) -> Result<(), CommandError> {
        let Some(shared) = self.track_shared(track_id) else {
            return Ok(());
        };
        // Spelling out the bus width is no change to a track that follows it.
        let on_bus = |n: u16| if n == 0 { self.channels } else { n };
        if on_bus(channels) == on_bus(shared.source_channels()) {
            shared.store_source_channels(channels);
            return Ok(());
        }

        let width = self.width_for(track_id, channels);
        self.enqueue(MixerCommand::SetSourceWidth { track_id, width })?;
        self.width_sent(track_id, channels);
        Ok(())
    }

    /// Builds what `track_id` is missing to work at `channels`.
    fn width_for(&self, track_id: u64, channels: u16) -> SourceWidth {
        if channels <= self.prepared_width(track_id) {
            return SourceWidth {
                channels,
                wider: None,
            };
        }

        let spares = self
            .effect_shadows
            .iter()
            .filter(|s| s.track_id == track_id)
            .filter_map(|s| Some((s.effect_id, spare_for(s.kind, self.sample_rate)?)))
            .collect();
        let wider = WiderBuffers::new(
            track_id,
            self.sample_rate,
            channels,
            self.max_frames() * channels as usize,
            PdcDelay::ring_for(self.sent_delay(track_id), channels),
            spares,
        );
        SourceWidth {
            channels,
            wider: Some(Box::new(wider)),
        }
    }

    /// Notes a width once its command is in the queue.
    fn width_sent(&mut self, track_id: u64, channels: u16) {
        if let Some(shared) = self.track_shared(track_id) {
            shared.store_source_channels(channels);
        }
        if channels > self.prepared_width(track_id) {
            self.widened.retain(|(tid, _)| *tid != track_id);
            self.widened.push((track_id, channels));
        }
    }

    /// Builds an effect insertion command, returning the new effect's stable id.
    ///
    /// Before the effect is handed to the audio thread its default parameter
    /// values are probed (param ids `0..PARAM_PROBE_MAX`) and cached in a
    /// control-side shadow, so [`MixerController::get_effect_param`] can read
    /// them back synchronously afterwards.
    pub fn add_effect(
        &mut self,
        track_id: u64,
        mut effect: Box<dyn Effect>,
    ) -> Result<u64, CommandError> {
        let effect_id = self.next_effect_id;

        let width = self.prepared_width(track_id);
        effect.prepare(width, self.max_frames() * width as usize);

        // Snapshot the effect's defaults before it moves to the audio thread.
        let mut params = Vec::new();
        for param_id in 0..PARAM_PROBE_MAX {
            if let Some(value) = effect.get_param(param_id) {
                params.push((param_id, value));
            }
        }
        let kind = effect.effect_type();
        let latency = effect.latency_samples();
        let latency_param = effect.latency_param();
        let latency_stage = effect.latency_stage();

        self.enqueue(MixerCommand::AddEffect {
            track_id,
            effect_id,
            effect,
        })?;
        self.next_effect_id += 1;
        self.effect_shadows.push(EffectShadow {
            effect_id,
            track_id,
            kind,
            params,
            latency,
            latency_param,
            latency_stage,
        });
        self.recompute_pdc();
        Ok(effect_id)
    }

    /// Enqueues removal of an effect by id and drops its parameter shadow.
    pub fn remove_effect(&mut self, track_id: u64, effect_id: u64) -> Result<(), CommandError> {
        self.enqueue(MixerCommand::RemoveEffect {
            track_id,
            effect_id,
        })?;
        self.effect_shadows.retain(|s| s.effect_id != effect_id);
        self.recompute_pdc();
        Ok(())
    }

    /// Channels everything on a track is sized for: what [`Track::new`] goes by, unless a wider
    /// source came since.
    fn prepared_width(&self, track_id: u64) -> u16 {
        self.widened
            .iter()
            .find(|(tid, _)| *tid == track_id)
            .map_or(self.channels.max(2), |(_, width)| *width)
    }

    /// Largest block in frames.
    fn max_frames(&self) -> usize {
        self.max_buffer_size.div_ceil(self.channels.max(1) as usize)
    }

    /// Compensation the track was last told to hold, in frames.
    fn sent_delay(&self, track_id: u64) -> u32 {
        self.pdc_sent
            .iter()
            .find(|(tid, _)| *tid == track_id)
            .map_or(0, |(_, comp)| *comp)
    }

    /// Total effect-chain latency for a track, in frames (sum of its effects'
    /// reported latencies). The master chain is not a track, so its latency never
    /// participates — it delays the summed mix uniformly and needs no per-track
    /// compensation.
    fn track_latency(&self, track_id: u64) -> u32 {
        self.effect_shadows
            .iter()
            .filter(|s| s.track_id == track_id)
            .map(|s| s.latency)
            .sum()
    }

    /// Recomputes plugin delay compensation across all registered tracks and
    /// enqueues a [`MixerCommand::SetTrackDelay`] for each track whose
    /// compensation changed. Each track is delayed by `max_latency − its_latency`
    /// so every track lines up sample-accurately with the highest-latency one.
    ///
    /// Best-effort: if the command queue is momentarily full a track's `pdc_sent`
    /// entry is left unchanged, so the next effect edit retries it.
    fn recompute_pdc(&mut self) {
        let max_latency = self
            .track_registry
            .iter()
            .map(|(tid, _)| self.track_latency(*tid))
            .max()
            .unwrap_or(0);

        // Collect first so the immutable registry borrow ends before enqueuing.
        let updates: Vec<(u64, u32)> = self
            .track_registry
            .iter()
            .filter_map(|(tid, _)| {
                let comp = max_latency - self.track_latency(*tid);
                // A track with no recorded entry is already at zero delay, so a
                // zero compensation needs no command (avoids a redundant write for
                // every freshly added track).
                (self.sent_delay(*tid) != comp).then_some((*tid, comp))
            })
            .collect();

        for (tid, comp) in updates {
            if self
                .enqueue(MixerCommand::SetTrackDelay {
                    track_id: tid,
                    delay_frames: comp,
                    ring: PdcDelay::ring_for(comp, self.prepared_width(tid)),
                })
                .is_ok()
            {
                match self.pdc_sent.iter_mut().find(|(t, _)| *t == tid) {
                    Some(slot) => slot.1 = comp,
                    None => self.pdc_sent.push((tid, comp)),
                }
            }
        }
    }

    /// Enqueues a parameter change on an effect, updating the control-side
    /// shadow so a subsequent [`MixerController::get_effect_param`] reflects it.
    ///
    /// Returns `Ok(true)` when the effect exposes `param_id` (the change is
    /// queued), `Ok(false)` when the parameter is unknown for this effect (no
    /// command is enqueued), mirroring the effect's own `set_param` contract.
    pub fn set_effect_param(
        &mut self,
        track_id: u64,
        effect_id: u64,
        param_id: u32,
        value: f32,
    ) -> Result<bool, CommandError> {
        let mut latency_moved = false;
        let known = match self
            .effect_shadows
            .iter_mut()
            .find(|s| s.effect_id == effect_id)
        {
            Some(shadow) => {
                // Look-ahead knob moved, or a stage came in? Then the effect's latency moved
                // too and every other track has to be re-lined up, or the drums start flamming.
                let known = shadow.set(param_id, value);
                if known {
                    let frames = shadow.latency_after(param_id, value);
                    latency_moved = frames != shadow.latency;
                    shadow.latency = frames;
                }
                known
            }
            None => false,
        };

        if !known {
            return Ok(false);
        }

        self.enqueue(MixerCommand::SetEffectParam {
            track_id,
            effect_id,
            param_id,
            value,
        })?;
        if latency_moved {
            self.recompute_pdc();
        }
        Ok(true)
    }

    /// Reads back an effect parameter from the control-side shadow.
    ///
    /// Returns `None` when the effect or parameter is unknown.
    pub fn get_effect_param(&self, effect_id: u64, param_id: u32) -> Option<f32> {
        self.effect_shadows
            .iter()
            .find(|s| s.effect_id == effect_id)
            .and_then(|s| s.get(param_id))
    }

    /// Queues a state reset; the audio thread drops the effect's tail on the next
    /// block. No parameter moves, so the shadow stays valid.
    pub fn reset_effect(&mut self, track_id: u64, effect_id: u64) -> Result<(), CommandError> {
        self.enqueue(MixerCommand::ResetEffect {
            track_id,
            effect_id,
        })
    }

    /// Enqueues an enable/bypass change on an effect, keeping the control-side
    /// shadow's [`PARAM_ENABLED`](crate::effects::PARAM_ENABLED) entry in step.
    pub fn set_effect_enabled(
        &mut self,
        track_id: u64,
        effect_id: u64,
        enabled: bool,
    ) -> Result<(), CommandError> {
        if let Some(shadow) = self
            .effect_shadows
            .iter_mut()
            .find(|s| s.effect_id == effect_id)
        {
            shadow.set(
                crate::effects::PARAM_ENABLED,
                if enabled { 1.0 } else { 0.0 },
            );
        }
        self.enqueue(MixerCommand::SetEffectEnabled {
            track_id,
            effect_id,
            enabled,
        })
    }

    /// Returns a clone of the shared parameter block for a registered track.
    pub fn track_shared(&self, id: u64) -> Option<Arc<TrackShared>> {
        self.track_registry
            .iter()
            .find(|(tid, _)| *tid == id)
            .map(|(_, shared)| shared.clone())
    }

    /// Number of tracks currently registered on the control side.
    pub fn track_count(&self) -> usize {
        self.track_registry.len()
    }

    /// Drains and drops every resource the audio thread has retired, freeing
    /// their heap memory on the control thread.  Returns how many were freed.
    ///
    /// Call periodically (e.g. after sending a batch of commands) so the
    /// retirement queue never fills.
    pub fn collect_retired(&mut self) -> usize {
        let mut count = 0;
        while self.retired.pop().is_ok() {
            count += 1;
        }
        count
    }
}

impl Drop for MixerController {
    fn drop(&mut self) {
        // Free anything still sitting in the retirement queue on this (control)
        // thread rather than leaking it.
        self.collect_retired();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::effects::{EffectType, PARAM_ENABLED, PARAM_MIX};
    use crate::multitrack::{MultiTrackMixer, TrackState, MASTER_EFFECT_TARGET};

    /// In-memory source yielding a fixed buffer once, then silence.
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

    /// Test effect that scales the buffer by a settable gain (param id 2).
    struct ScalarGain {
        enabled: bool,
        gain: f32,
    }
    const PARAM_GAIN: u32 = 2;
    impl Effect for ScalarGain {
        fn effect_type(&self) -> EffectType {
            EffectType::Distortion
        }
        fn process(&mut self, buffer: &mut [f32], _channels: u16) {
            for s in buffer.iter_mut() {
                *s *= self.gain;
            }
        }
        fn set_param(&mut self, param_id: u32, value: f32) -> bool {
            match param_id {
                PARAM_ENABLED => {
                    self.enabled = value >= 0.5;
                    true
                }
                PARAM_GAIN => {
                    self.gain = value;
                    true
                }
                _ => false,
            }
        }
        fn get_param(&self, param_id: u32) -> Option<f32> {
            match param_id {
                PARAM_ENABLED => Some(if self.enabled { 1.0 } else { 0.0 }),
                PARAM_GAIN => Some(self.gain),
                _ => None,
            }
        }
        fn reset(&mut self) {}
        fn is_enabled(&self) -> bool {
            self.enabled
        }
        fn set_enabled(&mut self, enabled: bool) {
            self.enabled = enabled;
        }
    }

    /// Test effect that delays its output by `latency` frames (mono) and reports
    /// exactly that latency — a stand-in for a look-ahead effect or a hosted plugin.
    struct LatencyDelayEffect {
        buf: Vec<f32>,
        idx: usize,
        latency: u32,
    }
    impl LatencyDelayEffect {
        fn new(latency: usize) -> Self {
            Self {
                buf: vec![0.0; latency.max(1)],
                idx: 0,
                latency: latency as u32,
            }
        }
    }
    impl Effect for LatencyDelayEffect {
        fn effect_type(&self) -> EffectType {
            EffectType::Distortion
        }
        fn process(&mut self, buffer: &mut [f32], _channels: u16) {
            let len = self.buf.len();
            for s in buffer.iter_mut() {
                let out = self.buf[self.idx];
                self.buf[self.idx] = *s;
                self.idx = (self.idx + 1) % len;
                *s = out;
            }
        }
        fn set_param(&mut self, _param_id: u32, _value: f32) -> bool {
            false
        }
        fn get_param(&self, _param_id: u32) -> Option<f32> {
            None
        }
        fn reset(&mut self) {
            self.buf.iter_mut().for_each(|s| *s = 0.0);
            self.idx = 0;
        }
        fn is_enabled(&self) -> bool {
            true
        }
        fn set_enabled(&mut self, _enabled: bool) {}
        fn latency_samples(&self) -> u32 {
            self.latency
        }
    }

    #[test]
    fn pdc_aligns_a_latency_track_with_a_compensated_one() {
        // Mono mixer so one sample equals one frame.
        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (mut ctl, rx) = command_channel(
            64,
            mixer.sample_rate(),
            mixer.channels(),
            mixer.max_buffer_size(),
        );
        mixer.attach_command_receiver(rx);

        const L: usize = 3;
        let mut impulse = vec![0.0f32; 16];
        impulse[0] = 1.0;

        // Track A: an impulse routed through a latency-L delay effect.
        let (a, sa) = ctl.add_track().unwrap();
        ctl.set_track_source(a, Some(Box::new(VecSource::new(impulse.clone()))))
            .unwrap();
        ctl.add_effect(a, Box::new(LatencyDelayEffect::new(L)))
            .unwrap();

        // Track B: the same impulse with no effect — the mixer must delay it by L
        // (plugin delay compensation) so it lines up with A's delayed output.
        let (b, sb) = ctl.add_track().unwrap();
        ctl.set_track_source(b, Some(Box::new(VecSource::new(impulse))))
            .unwrap();

        sa.set_state(TrackState::Playing);
        sb.set_state(TrackState::Playing);

        // One render drains every command (add track/source/effect + the recomputed
        // SetTrackDelay for B) and then renders with them applied.
        let mut out = vec![0.0f32; 16];
        mixer.mix(&mut out);

        // Both impulses land aligned at frame L (summed), and nothing leaks out at
        // frame 0 — B was not left un-delayed.
        assert_eq!(out[0], 0.0, "no un-compensated impulse at frame 0");
        assert_eq!(out[L], 2.0, "both tracks' impulses align at frame L");
    }

    #[test]
    fn pdc_follows_a_lookahead_change_after_the_effect_was_added() {
        use crate::effects::owncompressor::{OwnCompressor, PARAM_LOOKAHEAD, PARAM_THRESHOLD};

        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (mut ctl, rx) = command_channel(
            64,
            mixer.sample_rate(),
            mixer.channels(),
            mixer.max_buffer_size(),
        );
        mixer.attach_command_receiver(rx);

        let mut impulse = vec![0.0f32; 512];
        impulse[0] = 0.25;

        let (a, sa) = ctl.add_track().unwrap();
        ctl.set_track_source(a, Some(Box::new(VecSource::new(impulse.clone()))))
            .unwrap();
        let fx = ctl
            .add_effect(a, Box::new(OwnCompressor::new(48_000.0)))
            .unwrap();
        ctl.set_effect_param(a, fx, PARAM_THRESHOLD, 0.0).unwrap();
        ctl.set_effect_param(a, fx, PARAM_LOOKAHEAD, 2.0).unwrap();

        let (b, sb) = ctl.add_track().unwrap();
        ctl.set_track_source(b, Some(Box::new(VecSource::new(impulse))))
            .unwrap();

        sa.set_state(TrackState::Playing);
        sb.set_state(TrackState::Playing);

        let mut out = vec![0.0f32; 512];
        mixer.mix(&mut out);

        assert_eq!(out[0], 0.0, "track B must be delayed by the new look-ahead");
        assert_eq!(
            out[96], 0.5,
            "both impulses align at the 2 ms look-ahead (96 frames)"
        );
    }

    #[test]
    fn the_other_tracks_follow_a_plugin_that_changes_its_latency() {
        use crate::effects::vst::{VstAudioBuffer, VstEffect, PARAM_LATENCY};
        use crate::effects::PARAM_ENABLED;

        unsafe extern "C" fn silent(_: *mut std::ffi::c_void, _: *mut VstAudioBuffer) -> bool {
            true
        }

        let (mut ctl, mut mixer) = wired();
        let mut impulse = vec![0.0f32; 512];
        impulse[0] = 0.25;

        let (a, sa) = ctl.add_track().unwrap();
        ctl.set_track_source(a, Some(Box::new(VecSource::new(impulse.clone()))))
            .unwrap();
        let plugin = VstEffect::new(std::ptr::null_mut(), silent, 2, 512, 16);
        let fx = ctl.add_effect(a, Box::new(plugin)).unwrap();
        ctl.set_effect_param(a, fx, PARAM_ENABLED, 0.0).unwrap();

        let (b, sb) = ctl.add_track().unwrap();
        ctl.set_track_source(b, Some(Box::new(VecSource::new(impulse))))
            .unwrap();

        assert!(ctl.set_effect_param(a, fx, PARAM_LATENCY, 128.0).unwrap());

        sa.set_state(TrackState::Playing);
        sb.set_state(TrackState::Playing);

        let mut out = vec![0.0f32; 512];
        mixer.mix(&mut out);

        assert_eq!(out[16], 0.0, "somebody still goes by the old latency");
        assert_eq!(out[128], 0.5, "both impulses belong at the new one");
    }

    #[test]
    fn a_bypassed_lookahead_effect_keeps_its_track_aligned() {
        use crate::effects::owncompressor::{OwnCompressor, PARAM_LOOKAHEAD};
        use crate::effects::PARAM_ENABLED;

        let mut mixer = MultiTrackMixer::new(48_000.0, 1);
        let (mut ctl, rx) = command_channel(
            64,
            mixer.sample_rate(),
            mixer.channels(),
            mixer.max_buffer_size(),
        );
        mixer.attach_command_receiver(rx);

        let mut impulse = vec![0.0f32; 512];
        impulse[0] = 0.25;

        let (a, sa) = ctl.add_track().unwrap();
        ctl.set_track_source(a, Some(Box::new(VecSource::new(impulse.clone()))))
            .unwrap();
        let fx = ctl
            .add_effect(a, Box::new(OwnCompressor::new(48_000.0)))
            .unwrap();
        ctl.set_effect_param(a, fx, PARAM_LOOKAHEAD, 2.0).unwrap();
        ctl.set_effect_param(a, fx, PARAM_ENABLED, 0.0).unwrap();

        let (b, sb) = ctl.add_track().unwrap();
        ctl.set_track_source(b, Some(Box::new(VecSource::new(impulse))))
            .unwrap();

        sa.set_state(TrackState::Playing);
        sb.set_state(TrackState::Playing);

        let mut out = vec![0.0f32; 512];
        mixer.mix(&mut out);

        assert_eq!(out[0], 0.0, "the bypassed look-ahead still delays track A");
        assert_eq!(out[96], 0.5, "both impulses still align at 96 frames");
    }

    #[test]
    fn switching_a_limiter_off_keeps_its_track_aligned() {
        use crate::effects::Limiter;

        let (mut ctl, mut mixer) = wired();
        let mut impulse = vec![0.0f32; 512];
        impulse[0] = 0.25;

        let (a, sa) = ctl.add_track().unwrap();
        ctl.set_track_source(a, Some(Box::new(VecSource::new(impulse.clone()))))
            .unwrap();
        let fx = ctl.add_effect(a, Box::new(Limiter::new(48_000.0))).unwrap();
        ctl.set_effect_enabled(a, fx, false).unwrap();

        let (b, sb) = ctl.add_track().unwrap();
        ctl.set_track_source(b, Some(Box::new(VecSource::new(impulse))))
            .unwrap();

        sa.set_state(TrackState::Playing);
        sb.set_state(TrackState::Playing);

        let mut out = vec![0.0f32; 512];
        mixer.mix(&mut out);

        assert_eq!(out[0], 0.0, "track A slipped ahead of the compensation");
        assert_eq!(out[240], 0.5, "both impulses belong at 5 ms (240 frames)");
    }

    #[test]
    fn switching_off_any_lookahead_effect_keeps_the_tracks_aligned() {
        use crate::effects::{AutoGain, PitchShift, SmartMaster};

        let effects: [Box<dyn Effect>; 3] = [
            Box::new(AutoGain::new(48_000.0)),
            Box::new(PitchShift::new(48_000.0)),
            Box::new(SmartMaster::new(48_000.0)),
        ];
        for fx in effects {
            let kind = fx.effect_type();
            let latency = fx.latency_samples() as usize;
            assert!(latency > 0);

            let (mut ctl, mut mixer) = wired();
            let mut impulse = vec![0.0f32; latency + 512];
            impulse[0] = 0.25;

            let (a, sa) = ctl.add_track().unwrap();
            ctl.set_track_source(a, Some(Box::new(VecSource::new(impulse.clone()))))
                .unwrap();
            let id = ctl.add_effect(a, fx).unwrap();
            ctl.set_effect_enabled(a, id, false).unwrap();

            let (b, sb) = ctl.add_track().unwrap();
            ctl.set_track_source(b, Some(Box::new(VecSource::new(impulse.clone()))))
                .unwrap();
            sa.set_state(TrackState::Playing);
            sb.set_state(TrackState::Playing);

            let mut out = vec![0.0f32; impulse.len()];
            for block in out.chunks_mut(256) {
                mixer.mix(block);
            }
            assert_eq!(out[latency], 0.5, "{kind:?} let its track slip");
            assert_eq!(out.iter().filter(|s| **s != 0.0).count(), 1, "{kind:?}");
        }
    }

    /// SmartMaster has the most parameters of all, its EQ bands run up to id 91.
    #[test]
    fn every_smartmaster_setting_gets_through() {
        use crate::effects::SmartMaster;

        let probe = SmartMaster::new(48_000.0);
        let (mut ctl, mut mixer) = wired();
        let (track, _) = ctl.add_track().unwrap();
        for target in [track, MASTER_EFFECT_TARGET] {
            let fx = ctl
                .add_effect(target, Box::new(SmartMaster::new(48_000.0)))
                .unwrap();
            for id in 0..METER_CURRENT_GAIN {
                let Some(value) = probe.get_param(id) else {
                    continue;
                };
                assert!(
                    ctl.set_effect_param(target, fx, id, value).unwrap(),
                    "param {id} was refused"
                );
                // The test queue is short, have it emptied before the next one.
                mixer.mix(&mut [0.0; 8]);
            }
        }
    }

    #[test]
    fn the_last_eq_band_cuts_on_a_track() {
        use crate::effects::SmartMaster;
        const BAND_8: u32 = 60 + 7 * 4;

        let level = |gain_db: f32| {
            let (mut ctl, mut mixer) = wired();
            let (id, shared) = ctl.add_track().unwrap();
            let tone = (0..24_000)
                .map(|i| 0.2 * (2.0 * std::f32::consts::PI * i as f32 / 48.0).sin())
                .collect();
            ctl.set_track_source(id, Some(Box::new(VecSource::new(tone))))
                .unwrap();
            let fx = ctl
                .add_effect(id, Box::new(SmartMaster::new(48_000.0)))
                .unwrap();
            ctl.set_effect_param(id, fx, BAND_8 + 1, 1_000.0).unwrap();
            ctl.set_effect_param(id, fx, BAND_8 + 3, gain_db).unwrap();
            shared.set_state(TrackState::Playing);

            let mut out = vec![0.0f32; 20_000];
            for block in out.chunks_mut(500) {
                mixer.mix(block);
            }
            out[10_000..].iter().fold(0.0f32, |m, s| m.max(s.abs()))
        };

        let cut_db = 20.0 * (level(-12.0) / level(0.0)).log10();
        assert!((cut_db + 12.0).abs() < 0.2, "cut {cut_db:.1} dB, want -12");
    }

    /// The managed side adds the effect first and sends its settings after, so this is how
    /// every SmartMaster with a crossover gets onto a track.
    #[test]
    fn a_crossover_switched_in_later_realigns_the_tracks() {
        use crate::effects::{SmartMaster, PARAM_ENABLED};
        const CROSSOVER: u32 = 54;

        for (settings, frame) in [(&[1.0][..], 480), (&[1.0, 0.0][..], 240)] {
            let (mut ctl, mut mixer) = wired();
            let mut impulse = vec![0.0f32; 1_024];
            impulse[0] = 0.25;

            let (a, sa) = ctl.add_track().unwrap();
            ctl.set_track_source(a, Some(Box::new(VecSource::new(impulse.clone()))))
                .unwrap();
            let fx = ctl
                .add_effect(a, Box::new(SmartMaster::new(48_000.0)))
                .unwrap();
            // Bypassed, so the impulse comes through in one piece.
            ctl.set_effect_param(a, fx, PARAM_ENABLED, 0.0).unwrap();

            let (b, sb) = ctl.add_track().unwrap();
            ctl.set_track_source(b, Some(Box::new(VecSource::new(impulse))))
                .unwrap();
            for &on in settings {
                ctl.set_effect_param(a, fx, CROSSOVER, on).unwrap();
            }
            sa.set_state(TrackState::Playing);
            sb.set_state(TrackState::Playing);

            let mut out = vec![0.0f32; 1_024];
            mixer.mix(&mut out);

            assert_eq!(out[frame], 0.5, "crossover {settings:?}");
            assert_eq!(out.iter().filter(|s| **s != 0.0).count(), 1);
        }
    }

    /// Turned up and turned down, both while the limiter already sits on the track.
    #[test]
    fn a_limiter_lookahead_change_realigns_the_tracks() {
        use crate::effects::limiter::{Limiter, PARAM_LOOKAHEAD};

        for (ms, frame) in [(10.0, 480), (2.0, 96)] {
            let (mut ctl, mut mixer) = wired();
            let mut impulse = vec![0.0f32; 1_024];
            impulse[0] = 0.25;

            let (a, sa) = ctl.add_track().unwrap();
            ctl.set_track_source(a, Some(Box::new(VecSource::new(impulse.clone()))))
                .unwrap();
            let fx = ctl.add_effect(a, Box::new(Limiter::new(48_000.0))).unwrap();

            let (b, sb) = ctl.add_track().unwrap();
            ctl.set_track_source(b, Some(Box::new(VecSource::new(impulse))))
                .unwrap();
            mixer.mix(&mut [0.0f32; 64]);

            ctl.set_effect_param(a, fx, PARAM_LOOKAHEAD, ms).unwrap();
            sa.set_state(TrackState::Playing);
            sb.set_state(TrackState::Playing);

            let mut out = vec![0.0f32; 1_024];
            mixer.mix(&mut out);

            assert_eq!(out[frame], 0.5, "both impulses belong at {ms} ms");
            assert_eq!(out.iter().filter(|s| **s != 0.0).count(), 1);
        }
    }

    /// Builds a mono mixer wired to a fresh command channel.
    fn wired() -> (MixerController, MultiTrackMixer) {
        let mixer = MultiTrackMixer::new(48_000.0, 1);
        let (ctl, rx) = command_channel(
            64,
            mixer.sample_rate(),
            mixer.channels(),
            mixer.max_buffer_size(),
        );
        let mut mixer = mixer;
        mixer.attach_command_receiver(rx);
        (ctl, mixer)
    }

    #[test]
    fn commands_are_deferred_until_the_next_mix() {
        let (mut ctl, mut mixer) = wired();
        ctl.add_track().unwrap();
        // Not applied yet: the audio thread has not rendered a block.
        assert_eq!(mixer.track_count(), 0);

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(mixer.track_count(), 1);
    }

    #[test]
    fn added_track_with_source_is_audible_after_mix() {
        let (mut ctl, mut mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(VecSource::new(vec![1.0; 4]))))
            .unwrap();
        shared.set_state(TrackState::Playing);

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(out, [1.0, 1.0, 1.0, 1.0]);
    }

    #[test]
    fn add_effect_processes_in_the_chain() {
        let (mut ctl, mut mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(VecSource::new(vec![1.0; 4]))))
            .unwrap();
        ctl.add_effect(
            id,
            Box::new(ScalarGain {
                enabled: true,
                gain: 3.0,
            }),
        )
        .unwrap();
        shared.set_state(TrackState::Playing);

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(out, [3.0, 3.0, 3.0, 3.0]);
    }

    /// Source that endlessly yields a constant sample (survives repeated mixes).
    struct ConstSource(f32);
    impl TrackSource for ConstSource {
        fn read(&mut self, out: &mut [f32]) -> usize {
            out.fill(self.0);
            out.len()
        }
    }

    #[test]
    fn master_effect_processes_the_summed_mix() {
        let (mut ctl, mut mixer) = wired();

        // Two tracks each contributing 1.0 → summed mix is 2.0 before the master.
        for _ in 0..2 {
            let (id, shared) = ctl.add_track().unwrap();
            ctl.set_track_source(id, Some(Box::new(ConstSource(1.0))))
                .unwrap();
            shared.set_state(TrackState::Playing);
        }

        // A master effect scaling by 3 applies once over the whole mix: 2.0 → 6.0.
        let effect_id = ctl
            .add_effect(
                MASTER_EFFECT_TARGET,
                Box::new(ScalarGain {
                    enabled: true,
                    gain: 3.0,
                }),
            )
            .unwrap();

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(out, [6.0, 6.0, 6.0, 6.0]);
        assert_eq!(mixer.master_effect_count(), 1);

        // Removing the master effect restores the un-processed summed mix (2.0).
        ctl.remove_effect(MASTER_EFFECT_TARGET, effect_id).unwrap();
        let mut out2 = [0.0f32; 4];
        mixer.mix(&mut out2);
        assert_eq!(out2, [2.0, 2.0, 2.0, 2.0]);
        assert_eq!(mixer.master_effect_count(), 0);
    }

    #[test]
    fn master_effect_param_change_takes_effect() {
        let (mut ctl, mut mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(VecSource::new(vec![1.0; 4]))))
            .unwrap();
        shared.set_state(TrackState::Playing);

        let effect_id = ctl
            .add_effect(
                MASTER_EFFECT_TARGET,
                Box::new(ScalarGain {
                    enabled: true,
                    gain: 1.0,
                }),
            )
            .unwrap();

        // Re-target the master gain to 5 through the command queue.
        ctl.set_effect_param(MASTER_EFFECT_TARGET, effect_id, PARAM_GAIN, 5.0)
            .unwrap();

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(out, [5.0, 5.0, 5.0, 5.0]);
    }

    #[test]
    fn set_effect_param_takes_effect_on_next_block() {
        let (mut ctl, mut mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(VecSource::new(vec![1.0; 8]))))
            .unwrap();
        let eid = ctl
            .add_effect(
                id,
                Box::new(ScalarGain {
                    enabled: true,
                    gain: 1.0,
                }),
            )
            .unwrap();
        shared.set_state(TrackState::Playing);

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(out, [1.0, 1.0, 1.0, 1.0]);

        ctl.set_effect_param(id, eid, PARAM_GAIN, 5.0).unwrap();
        let mut out2 = [0.0f32; 4];
        mixer.mix(&mut out2);
        assert_eq!(out2, [5.0, 5.0, 5.0, 5.0]);
    }

    #[test]
    fn reset_effect_drops_the_tail() {
        let (mut ctl, mut mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(VecSource::new(vec![1.0; 8]))))
            .unwrap();
        let eid = ctl
            .add_effect(id, Box::new(LatencyDelayEffect::new(4)))
            .unwrap();
        shared.set_state(TrackState::Playing);

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(out, [0.0; 4]);

        // The first four ones come back out — that is the tail we are about to kill.
        mixer.mix(&mut out);
        assert_eq!(out, [1.0; 4]);

        ctl.reset_effect(id, eid).unwrap();
        mixer.mix(&mut out);
        assert_eq!(out, [0.0; 4]);
    }

    #[test]
    fn set_effect_enabled_bypasses_the_effect() {
        let (mut ctl, mut mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(VecSource::new(vec![1.0; 8]))))
            .unwrap();
        let eid = ctl
            .add_effect(
                id,
                Box::new(ScalarGain {
                    enabled: true,
                    gain: 4.0,
                }),
            )
            .unwrap();
        shared.set_state(TrackState::Playing);
        ctl.set_effect_enabled(id, eid, false).unwrap();

        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(out, [1.0, 1.0, 1.0, 1.0]);
    }

    #[test]
    fn removed_track_is_gone_and_retired_for_control_thread_drop() {
        let (mut ctl, mut mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(VecSource::new(vec![1.0; 4]))))
            .unwrap();
        shared.set_state(TrackState::Playing);
        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(mixer.track_count(), 1);

        assert!(ctl.remove_track(id).unwrap());
        mixer.mix(&mut out);
        assert_eq!(mixer.track_count(), 0);

        // The removed track (and its source) were handed back, not freed on the
        // audio thread.
        assert!(ctl.collect_retired() >= 1);
    }

    #[test]
    fn removed_effect_is_retired() {
        let (mut ctl, mut mixer) = wired();
        let (id, _shared) = ctl.add_track().unwrap();
        let eid = ctl
            .add_effect(
                id,
                Box::new(ScalarGain {
                    enabled: true,
                    gain: 2.0,
                }),
            )
            .unwrap();
        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);

        ctl.remove_effect(id, eid).unwrap();
        mixer.mix(&mut out);
        assert_eq!(ctl.collect_retired(), 1);
    }

    #[test]
    fn replacing_source_retires_the_previous_one() {
        let (mut ctl, mut mixer) = wired();
        let (id, _shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(VecSource::new(vec![1.0; 4]))))
            .unwrap();
        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        ctl.collect_retired();

        ctl.set_track_source(id, Some(Box::new(VecSource::new(vec![2.0; 4]))))
            .unwrap();
        mixer.mix(&mut out);
        // The first source was replaced and handed back.
        assert_eq!(ctl.collect_retired(), 1);
    }

    #[test]
    fn effect_for_unknown_track_is_retired_not_dropped_on_audio_thread() {
        let (mut ctl, mut mixer) = wired();
        // No track with id 999 exists.
        ctl.add_effect(
            999,
            Box::new(ScalarGain {
                enabled: true,
                gain: 2.0,
            }),
        )
        .unwrap();
        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(ctl.collect_retired(), 1);
    }

    #[test]
    fn enqueue_auto_drains_the_retirement_queue() {
        let (mut ctl, mut mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(VecSource::new(vec![1.0; 4]))))
            .unwrap();
        shared.set_state(TrackState::Playing);
        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);

        // Remove the track; the next mix retires it on the audio thread.
        ctl.remove_track(id).unwrap();
        mixer.mix(&mut out);

        // The very next enqueue drains the retirement queue automatically, so an
        // explicit collect afterwards finds nothing left — the caller never has
        // to remember to drain, and the audio thread never sees a full queue.
        ctl.add_track().unwrap();
        assert_eq!(ctl.collect_retired(), 0);
    }

    #[test]
    fn capture_sink_receives_the_rendered_master_mix() {
        let (mut ctl, mut mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(ConstSource(0.5))))
            .unwrap();
        shared.set_state(TrackState::Playing);

        // Start capturing, then render a block: the sink must observe the same
        // samples the device output buffer received.
        let mut reader = ctl.start_capture(64).unwrap();
        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(out, [0.5, 0.5, 0.5, 0.5]);

        let mut captured = [0.0f32; 4];
        assert_eq!(reader.read(&mut captured), 4);
        assert_eq!(captured, [0.5, 0.5, 0.5, 0.5]);

        // Stopping capture retires the writer and leaves the ring empty afterward.
        ctl.stop_capture().unwrap();
        mixer.mix(&mut out);
        assert!(ctl.collect_retired() >= 1);
        let mut after = [0.0f32; 4];
        assert_eq!(reader.read(&mut after), 0);
    }

    #[test]
    fn fx_tap_shows_the_track_signal_on_both_sides_of_the_chain() {
        let (mut ctl, mut mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(ConstSource(0.5))))
            .unwrap();
        ctl.add_effect(
            id,
            Box::new(ScalarGain {
                enabled: true,
                gain: 2.0,
            }),
        )
        .unwrap();
        shared.set_state(TrackState::Playing);

        let mut reader = ctl.start_fx_tap(id, 64).unwrap().unwrap();
        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);

        let mut pre = [0.0f32; 4];
        let mut post = [0.0f32; 4];
        assert_eq!(reader.read(&mut pre, &mut post), 4);
        assert_eq!(pre, [0.5; 4]);
        assert_eq!(post, [1.0; 4]);
    }

    #[test]
    fn fx_tap_on_the_master_chain_sees_the_summed_mix() {
        let (mut ctl, mut mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(ConstSource(0.25))))
            .unwrap();
        ctl.add_effect(
            super::super::MASTER_EFFECT_TARGET,
            Box::new(ScalarGain {
                enabled: true,
                gain: 4.0,
            }),
        )
        .unwrap();
        shared.set_state(TrackState::Playing);

        let mut reader = ctl
            .start_fx_tap(super::super::MASTER_EFFECT_TARGET, 64)
            .unwrap()
            .unwrap();
        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);

        let mut pre = [0.0f32; 4];
        let mut post = [0.0f32; 4];
        assert_eq!(reader.read(&mut pre, &mut post), 4);
        assert_eq!(pre, [0.25; 4]);
        assert_eq!(post, [1.0; 4]);
    }

    #[test]
    fn an_empty_chain_taps_the_same_audio_twice() {
        let (mut ctl, mut mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(ConstSource(0.3))))
            .unwrap();
        shared.set_state(TrackState::Playing);

        let mut reader = ctl.start_fx_tap(id, 64).unwrap().unwrap();
        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);

        let mut pre = [0.0f32; 4];
        let mut post = [0.0f32; 4];
        assert_eq!(reader.read(&mut pre, &mut post), 4);
        assert_eq!(pre, post);
    }

    #[test]
    fn stopping_the_tap_retires_it_and_the_reader_runs_dry() {
        let (mut ctl, mut mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(ConstSource(0.5))))
            .unwrap();
        shared.set_state(TrackState::Playing);

        let mut reader = ctl.start_fx_tap(id, 64).unwrap().unwrap();
        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);

        ctl.stop_fx_tap(id).unwrap();
        mixer.mix(&mut out);
        assert!(ctl.collect_retired() >= 1);

        let mut pre = [0.0f32; 8];
        let mut post = [0.0f32; 8];
        assert_eq!(reader.read(&mut pre, &mut post), 4);
        assert_eq!(reader.read(&mut pre, &mut post), 0);
    }

    #[test]
    fn the_wet_side_of_the_tap_lags_by_the_chain_latency() {
        let (mut ctl, mut mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();

        const L: usize = 3;
        let mut impulse = vec![0.0f32; 16];
        impulse[0] = 1.0;
        ctl.set_track_source(id, Some(Box::new(VecSource::new(impulse))))
            .unwrap();
        ctl.add_effect(id, Box::new(LatencyDelayEffect::new(L)))
            .unwrap();
        shared.set_state(TrackState::Playing);

        let mut reader = ctl.start_fx_tap(id, 64).unwrap().unwrap();
        let mut out = [0.0f32; 16];
        mixer.mix(&mut out);

        let mut pre = [0.0f32; 16];
        let mut post = [0.0f32; 16];
        assert_eq!(reader.read(&mut pre, &mut post), 16);

        // The impulse enters at 0 and leaves L frames later: the dry side is what a
        // control-side analyser has to hold back to line the two up again.
        assert_eq!(pre[0], 1.0);
        assert_eq!(post[L], 1.0);
        assert_eq!(post[0], 0.0);
    }

    #[test]
    fn tapping_an_unknown_track_hands_back_nothing() {
        let (mut ctl, _mixer) = wired();
        assert!(ctl.start_fx_tap(999, 64).unwrap().is_none());
    }

    #[test]
    fn play_all_via_controller_starts_registered_tracks() {
        // The controller can start every track through the shared blocks alone,
        // so play_all works even though the mixer owns the tracks.
        let (mut ctl, mut mixer) = wired();
        let (a, _) = ctl.add_track().unwrap();
        let (b, _) = ctl.add_track().unwrap();
        ctl.set_track_source(a, Some(Box::new(VecSource::new(vec![1.0; 4]))))
            .unwrap();
        ctl.set_track_source(b, Some(Box::new(VecSource::new(vec![2.0; 4]))))
            .unwrap();

        // Nothing audible before play_all.
        let mut pre = [0.0f32; 4];
        mixer.mix(&mut pre);
        assert_eq!(pre, [0.0, 0.0, 0.0, 0.0]);

        ctl.play_all();
        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        for &s in &out {
            assert!((s - 3.0).abs() < 1e-6, "out={out:?}");
        }
    }

    #[test]
    fn the_transport_passes_by_a_track_it_does_not_own() {
        let (mut ctl, mut mixer) = wired();
        let (song, _) = ctl.add_track().unwrap();
        let (pad, pad_shared) = ctl.add_track().unwrap();
        ctl.set_track_source(song, Some(Box::new(VecSource::new(vec![1.0; 16]))))
            .unwrap();
        ctl.set_track_source(pad, Some(Box::new(VecSource::new(vec![2.0; 16]))))
            .unwrap();
        pad_shared.set_follows_transport(false);

        ctl.play_all();
        let mut out = [0.0f32; 4];
        mixer.mix(&mut out);
        assert_eq!(out, [1.0; 4], "play_all left the pad alone");

        pad_shared.set_state(TrackState::Playing);
        ctl.pause_all();
        mixer.mix(&mut out);
        assert_eq!(out, [2.0; 4], "the pad plays on through a pause");

        ctl.stop_all();
        assert_eq!(pad_shared.state(), TrackState::Playing);

        pad_shared.set_state(TrackState::Stopped);
        mixer.mix(&mut out);
        assert_eq!(out, [0.0; 4]);
    }

    #[test]
    fn effect_shadow_seeds_defaults_and_reflects_writes() {
        let (mut ctl, _mixer) = wired();
        let (id, _shared) = ctl.add_track().unwrap();
        let eid = ctl
            .add_effect(
                id,
                Box::new(ScalarGain {
                    enabled: true,
                    gain: 2.0,
                }),
            )
            .unwrap();

        // Defaults were probed at add time and are readable synchronously.
        assert_eq!(ctl.get_effect_param(eid, PARAM_GAIN), Some(2.0));
        assert_eq!(ctl.get_effect_param(eid, PARAM_ENABLED), Some(1.0));
        // Unknown parameter / unknown effect → None.
        assert_eq!(ctl.get_effect_param(eid, 999), None);
        assert_eq!(ctl.get_effect_param(12345, PARAM_GAIN), None);

        // A known write returns true and updates the shadow.
        assert_eq!(ctl.set_effect_param(id, eid, PARAM_GAIN, 5.0), Ok(true));
        assert_eq!(ctl.get_effect_param(eid, PARAM_GAIN), Some(5.0));

        // An unknown write returns false and leaves the shadow untouched.
        assert_eq!(ctl.set_effect_param(id, eid, 999, 1.0), Ok(false));
        assert_eq!(ctl.get_effect_param(eid, 999), None);

        // set_effect_enabled keeps the PARAM_ENABLED shadow in step.
        ctl.set_effect_enabled(id, eid, false).unwrap();
        assert_eq!(ctl.get_effect_param(eid, PARAM_ENABLED), Some(0.0));
    }

    #[test]
    fn effect_shadow_seeds_real_effect_defaults() {
        // A real effect's defaults must be captured by the probe, not just the
        // test stub's.  Distortion exposes drive (id 2) defaulting to 2.0.
        use crate::effects::Distortion;
        let (mut ctl, _mixer) = wired();
        let (id, _shared) = ctl.add_track().unwrap();
        let eid = ctl
            .add_effect(id, Box::new(Distortion::new(48_000.0)))
            .unwrap();
        const PARAM_DRIVE: u32 = 2;
        assert_eq!(ctl.get_effect_param(eid, PARAM_DRIVE), Some(2.0));
        assert!(ctl.get_effect_param(eid, PARAM_MIX).is_some());
    }

    #[test]
    fn removing_effect_and_track_drops_their_shadows() {
        let (mut ctl, _mixer) = wired();
        let (id, _shared) = ctl.add_track().unwrap();
        let eid = ctl
            .add_effect(
                id,
                Box::new(ScalarGain {
                    enabled: true,
                    gain: 1.0,
                }),
            )
            .unwrap();
        assert!(ctl.get_effect_param(eid, PARAM_GAIN).is_some());

        ctl.remove_effect(id, eid).unwrap();
        assert_eq!(ctl.get_effect_param(eid, PARAM_GAIN), None);

        // Effect shadows are also dropped when the whole track is removed.
        let eid2 = ctl
            .add_effect(
                id,
                Box::new(ScalarGain {
                    enabled: true,
                    gain: 1.0,
                }),
            )
            .unwrap();
        assert!(ctl.get_effect_param(eid2, PARAM_GAIN).is_some());
        ctl.remove_track(id).unwrap();
        assert_eq!(ctl.get_effect_param(eid2, PARAM_GAIN), None);
    }

    #[test]
    fn controller_tracks_shared_registry() {
        let (mut ctl, _mixer) = wired();
        let (id, shared) = ctl.add_track().unwrap();
        assert_eq!(ctl.track_count(), 1);
        // The registry hands back the same shared block.
        let again = ctl.track_shared(id).unwrap();
        again.set_gain(0.25);
        assert_eq!(shared.gain(), 0.25);

        ctl.remove_track(id).unwrap();
        assert_eq!(ctl.track_count(), 0);
        assert!(ctl.track_shared(id).is_none());
    }

    /// 5.1 noise, every channel different.
    struct Surround(u32);
    impl TrackSource for Surround {
        fn read(&mut self, out: &mut [f32]) -> usize {
            for s in out.iter_mut() {
                self.0 = self.0.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
                *s = self.0 as f32 / u32::MAX as f32 * 0.4 - 0.2;
            }
            out.len()
        }
    }

    /// A stereo bus with a 5.1 source on it, each side fed from the surround pair. The limiter
    /// goes on a second track, so the first one has a delay to hold as well.
    fn surround_on_stereo(effects_first: bool) -> Vec<f32> {
        use crate::effects::{Equalizer, Equalizer30, Limiter, PitchShift, SmartMaster};
        const RATE: f32 = 48_000.0;

        let mut mixer = MultiTrackMixer::with_buffer_size(RATE, 2, 1024);
        let (mut ctl, rx) = command_channel(512, RATE, 2, 1024);
        mixer.attach_command_receiver(rx);
        let mut out = vec![0.0; 512];

        let add_effects = |ctl: &mut MixerController, id: u64| {
            let eq = ctl.add_effect(id, Box::new(Equalizer::new(RATE))).unwrap();
            ctl.set_effect_param(id, eq, 13, 9.0).unwrap();
            let eq = ctl.add_effect(id, Box::new(Equalizer30::new(RATE)));
            ctl.set_effect_param(id, eq.unwrap(), 12, -9.0).unwrap();
            let shift = ctl.add_effect(id, Box::new(PitchShift::new(RATE)));
            ctl.set_effect_param(id, shift.unwrap(), 2, 5.0).unwrap();
            let limiter = ctl.add_effect(id, Box::new(Limiter::new(RATE)));
            ctl.set_effect_param(id, limiter.unwrap(), 2, -20.0)
                .unwrap();
            ctl.add_effect(id, Box::new(SmartMaster::new(RATE)))
                .unwrap();
        };

        let tracks = [ctl.add_track().unwrap(), ctl.add_track().unwrap()];
        let fx_track = tracks[1].0;
        if effects_first {
            add_effects(&mut ctl, fx_track);
            mixer.mix(&mut out);
        }
        for (id, shared) in &tracks {
            ctl.set_track_source_with_channels(*id, Box::new(Surround(*id as u32)), 6)
                .unwrap();
            shared.set_output_route(&[4, 5], None);
            shared.set_pitch_semitones(-3.0);
        }
        if !effects_first {
            add_effects(&mut ctl, fx_track);
        }
        for (_, shared) in &tracks {
            shared.set_state(TrackState::Playing);
        }

        let mut rendered = Vec::new();
        for _ in 0..200 {
            mixer.mix(&mut out);
            rendered.extend_from_slice(&out);
        }
        rendered
    }

    /// Effects that were on the track before it got wider have to sound like ones that came
    /// after, settings and all.
    #[test]
    fn widening_a_track_keeps_its_effects() {
        let before = surround_on_stereo(true);
        let after = surround_on_stereo(false);

        assert!(before.iter().any(|s| s.abs() > 0.01), "nothing came out");
        assert!(before == after, "the effects changed on the way");
    }

    #[test]
    fn a_wider_source_is_ready_before_the_audio_thread_sees_it() {
        let (mut ctl, mut rx) = command_channel(16, 48_000.0, 2, 1024);
        let (id, shared) = ctl.add_track().unwrap();

        ctl.set_source_channels(id, 2).unwrap();
        ctl.set_source_channels(id, 6).unwrap();
        ctl.set_source_channels(id, 4).unwrap();
        ctl.set_source_channels(id, 6).unwrap();
        assert_eq!(shared.source_channels(), 6);

        let widths: Vec<_> = std::iter::from_fn(|| rx.commands.pop().ok())
            .filter_map(|cmd| match cmd {
                MixerCommand::SetSourceWidth { width, .. } => {
                    Some((width.channels, width.wider.is_some()))
                }
                _ => None,
            })
            .collect();
        // The bus width is what it had anyway, and once grown it stays that big.
        assert_eq!(widths, [(6, true), (4, false), (6, false)]);
    }

    #[test]
    fn a_full_queue_leaves_the_width_alone() {
        let (mut ctl, _rx) = command_channel(1, 48_000.0, 2, 1024);
        let (id, shared) = ctl.add_track().unwrap();

        assert_eq!(ctl.set_source_channels(id, 6), Err(CommandError::QueueFull));
        assert_eq!(shared.source_channels(), 0);
    }
}
