//! Real-time audio effects — Effect trait, EffectType, EffectChain.

pub mod autogain;
pub mod chorus;
pub mod compressor;
pub mod delay;
pub mod distortion;
pub mod dynamic_amp;
pub mod enhancer;
pub mod equalizer;
pub mod equalizer30;
pub mod flanger;
pub mod gate;
pub mod limiter;
pub mod overdrive;
pub mod owncompressor;
pub mod owndelay;
pub mod owndsp;
pub mod owndynamicamp;
pub mod ownreverb;
pub mod phaser;
pub mod pitch_shift;
pub mod reverb;
pub mod rotary;
pub mod smartmaster;
pub mod vst;

pub use autogain::AutoGain;
pub use chorus::Chorus;
pub use compressor::Compressor;
pub use delay::Delay;
pub use distortion::Distortion;
pub use dynamic_amp::DynamicAmp;
pub use enhancer::Enhancer;
pub use equalizer::Equalizer;
pub use equalizer30::Equalizer30;
pub use flanger::Flanger;
pub use gate::Gate;
pub use limiter::Limiter;
pub use overdrive::Overdrive;
pub use owncompressor::OwnCompressor;
pub use owndelay::OwnDelay;
pub use owndynamicamp::OwnDynamicAmp;
pub use ownreverb::OwnReverb;
pub use phaser::Phaser;
pub use pitch_shift::PitchShift;
pub use reverb::Reverb;
pub use rotary::Rotary;
pub use smartmaster::SmartMaster;
pub use vst::{VstAudioBuffer, VstEffect, VstProcessFn};

use std::any::Any;

// Effect type identifier

/// Identifies the variant of a native audio effect.
///
/// The numeric values are part of the C ABI — they must stay stable and must
/// mirror the `EffectType` enum on the C# side.
#[repr(u32)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum EffectType {
    /// Algorithmic room reverb (Freeverb).
    Reverb = 0,
    /// 10-band parametric equalizer.
    Equalizer = 1,
    /// Dynamic range compressor with soft knee.
    Compressor = 2,
    /// Look-ahead brick-wall limiter.
    Limiter = 3,
    /// Stereo delay with ping-pong and damping.
    Delay = 4,
    /// Multi-voice chorus with LFO modulation.
    Chorus = 5,
    /// Soft-clipping distortion.
    Distortion = 6,
    /// Asymmetric tube overdrive.
    Overdrive = 7,
    /// Flanger with short modulated delay.
    Flanger = 8,
    /// Phaser with all-pass filter stages.
    Phaser = 9,
    /// Rotary/Leslie speaker simulator.
    Rotary = 10,
    /// Automatic gain control.
    AutoGain = 11,
    /// Harmonic enhancer.
    Enhancer = 12,
    /// Noise gate / dynamic amplifier.
    Gate = 13,
    /// Pitch shift (semitone-accurate, real-time).
    PitchShift = 14,
    /// Adaptive dynamic amplifier — dual-window RMS AGC with noise gate.
    DynamicAmp = 15,
    /// 30-band 1/3-octave parametric equalizer.
    Equalizer30 = 16,
    /// External VST3 plugin hosted through a C ABI process callback.
    ///
    /// Unlike the built-in effects, a `Vst` entry does not own any DSP state of
    /// its own — it forwards each audio block to a plugin handle that lives on
    /// the C# control plane (see [`vst::VstEffect`]).
    Vst = 17,
    /// SmartMaster composite mastering chain (graphic EQ → subharmonic →
    /// compressor → crossover/phase alignment → limiter), hosted as one native
    /// effect (see [`smartmaster::SmartMaster`]).
    SmartMaster = 18,
    /// Feedback-delay-network reverb with diffusion, damping, modulation and a
    /// sidechain ducker (see [`ownreverb::OwnReverb`]).
    OwnReverb = 19,
    /// Log-domain compressor with look-ahead, soft knee, auto release, stereo
    /// link and mid/side (see [`owncompressor::OwnCompressor`]).
    OwnCompressor = 20,
    /// Tape-style stereo delay with in-loop diffusion, filtering and ADAA
    /// saturation (see [`owndelay::OwnDelay`]).
    OwnDelay = 21,
    /// Loudness-based (BS.1770) level rider with gated programme estimate, tolerance
    /// window and a true-peak look-ahead limiter (see [`owndynamicamp::OwnDynamicAmp`]).
    OwnDynamicAmp = 22,
}

impl TryFrom<u32> for EffectType {
    type Error = ();

    fn try_from(v: u32) -> Result<Self, Self::Error> {
        match v {
            0 => Ok(Self::Reverb),
            1 => Ok(Self::Equalizer),
            2 => Ok(Self::Compressor),
            3 => Ok(Self::Limiter),
            4 => Ok(Self::Delay),
            5 => Ok(Self::Chorus),
            6 => Ok(Self::Distortion),
            7 => Ok(Self::Overdrive),
            8 => Ok(Self::Flanger),
            9 => Ok(Self::Phaser),
            10 => Ok(Self::Rotary),
            11 => Ok(Self::AutoGain),
            12 => Ok(Self::Enhancer),
            13 => Ok(Self::Gate),
            14 => Ok(Self::PitchShift),
            15 => Ok(Self::DynamicAmp),
            16 => Ok(Self::Equalizer30),
            17 => Ok(Self::Vst),
            18 => Ok(Self::SmartMaster),
            19 => Ok(Self::OwnReverb),
            20 => Ok(Self::OwnCompressor),
            21 => Ok(Self::OwnDelay),
            22 => Ok(Self::OwnDynamicAmp),
            _ => Err(()),
        }
    }
}

// Latency descriptor

/// How one parameter (like a look-ahead time) sets an effect's latency.
/// The controller keeps it so delay compensation follows that parameter later on.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct LatencyParam {
    /// Parameter whose value sets the latency.
    pub param_id: u32,
    /// Latency frames per unit of the parameter value (frames per ms for a time).
    pub frames_per_unit: f32,
    /// Smallest value `set_param` accepts for the parameter.
    pub min_value: f32,
    /// Largest value `set_param` accepts for the parameter.
    pub max_value: f32,
    /// Latency ceiling in frames (the capacity of the effect's delay line).
    pub max_frames: u32,
}

impl LatencyParam {
    /// Latency in frames for a value, clamped like the effect does. Both sides use it.
    pub fn frames_for(&self, value: f32) -> u32 {
        let v = value.clamp(self.min_value, self.max_value);
        ((v * self.frames_per_unit).round() as u32).min(self.max_frames)
    }
}

/// For an effect with a stage that adds latency only while it is switched in, like the
/// SmartMaster crossover. More than one parameter can pull it in, hence the function.
#[derive(Debug, Clone, Copy)]
pub struct LatencyStage {
    /// Frames the effect always takes.
    pub base_frames: u32,
    /// What the stage adds on top.
    pub stage_frames: u32,
    /// Tells from the parameter values if the stage runs. Has to agree with the effect.
    pub engaged: fn(&dyn Fn(u32) -> Option<f32>) -> bool,
}

impl LatencyStage {
    /// Latency in frames with the parameter values `param` looks up.
    pub fn frames_for(&self, param: &dyn Fn(u32) -> Option<f32>) -> u32 {
        if (self.engaged)(param) {
            self.base_frames + self.stage_frames
        } else {
            self.base_frames
        }
    }
}

// Effect trait

/// Contract for a real-time audio effect.
///
/// All implementations must be allocation-free inside `process` and must not
/// panic.  Internal state (delay lines, filter histories, LFO phases) must be
/// pre-allocated during construction.
pub trait Effect: Any + Send {
    /// Returns the static type tag of this effect.
    fn effect_type(&self) -> EffectType;

    /// Processes `buffer` in-place.
    ///
    /// - `buffer` is interleaved f32 samples.
    /// - `channels` is the number of interleaved channels (1 = mono, 2 = stereo, …).
    ///
    /// Must not allocate heap memory.  Must not panic.
    fn process(&mut self, buffer: &mut [f32], channels: u16);

    /// Sets a parameter by numeric identifier.
    ///
    /// Returns `true` when the `param_id` is recognised; `false` otherwise.
    /// Values outside the documented range are clamped silently.
    fn set_param(&mut self, param_id: u32, value: f32) -> bool;

    /// Reads back the current value of a parameter.
    ///
    /// Returns `None` when `param_id` is unknown.
    fn get_param(&self, param_id: u32) -> Option<f32>;

    /// Resets all internal state (delay lines, envelopes, LFO phases) to
    /// zero without changing parameter values or reallocating.
    fn reset(&mut self);

    /// Returns `true` when the effect is active (not bypassed).
    fn is_enabled(&self) -> bool;

    /// Enables or disables the effect bypass.
    fn set_enabled(&mut self, enabled: bool);

    /// Reports the processing latency this effect introduces, in **frames**
    /// (samples per channel).
    ///
    /// Look-ahead effects (limiter, auto-gain) and hosted plugins delay their
    /// output by a fixed number of frames; the mixer uses this to delay the other
    /// tracks by the same amount so every track stays sample-accurately aligned at
    /// the output (plugin delay compensation). The value must stay constant while
    /// the effect is in a chain — including while bypassed, so a bypass toggle
    /// never changes the alignment. Zero-latency effects use the default.
    fn latency_samples(&self) -> u32 {
        0
    }

    /// The parameter that moves [`latency_samples`](Self::latency_samples), if any.
    fn latency_param(&self) -> Option<LatencyParam> {
        None
    }

    /// Called once on the control thread, before the effect goes live. This is the place to grow
    /// anything that depends on the channel count or the block size, `process` shouldn't.
    ///
    /// `max_samples` is the largest interleaved block. Narrower and shorter blocks can follow.
    fn prepare(&mut self, _channels: u16, _max_samples: usize) {}

    /// Swaps in the buffers of `spare`, an effect of the same type that was prepared for more
    /// channels. That's how one already playing gets wider: this runs on the audio thread, and
    /// the outgrown buffers leave with the spare. Settings stay, the history is dropped.
    fn take_buffers(&mut self, _spare: &mut dyn Any) {}

    /// Same idea when the latency comes with a stage and not with a knob.
    fn latency_stage(&self) -> Option<LatencyStage> {
        None
    }
}

/// An effect that is only there to lend its buffers, see [`Effect::take_buffers`]. `None` for
/// the types that don't care how many channels they get.
pub(crate) fn spare_for(kind: EffectType, sample_rate: f32) -> Option<Box<dyn Effect>> {
    Some(match kind {
        EffectType::AutoGain => Box::new(AutoGain::new(sample_rate)),
        EffectType::Equalizer => Box::new(Equalizer::new(sample_rate)),
        EffectType::Equalizer30 => Box::new(Equalizer30::new(sample_rate)),
        EffectType::Limiter => Box::new(Limiter::new(sample_rate)),
        EffectType::PitchShift => Box::new(PitchShift::new(sample_rate)),
        EffectType::SmartMaster => Box::new(SmartMaster::new(sample_rate)),
        _ => return None,
    })
}

// Common parameter IDs (shared across all effects)

/// Parameter ID 0 — enabled flag (0.0 = disabled, 1.0 = enabled).
pub const PARAM_ENABLED: u32 = 0;
/// Parameter ID 1 — dry/wet mix (0.0 = fully dry, 1.0 = fully wet).
pub const PARAM_MIX: u32 = 1;

// Meter IDs. Read-only: `get_param` answers, `set_param` rejects them like any
// unknown id. They sit far above the settings so a new setting never collides.

/// Meter 1000 — gain the effect is applying right now, linear.
pub const METER_CURRENT_GAIN: u32 = 1000;
/// Meter 1001 — detected input level, linear.
pub const METER_INPUT_LEVEL: u32 = 1001;

// EffectChain

/// A single effect together with its stable identifier within a chain.
///
/// The id is assigned by the control thread when the effect is created and
/// stays valid for the effect's lifetime, even when earlier effects are
/// removed — so a handle never silently addresses the wrong effect (the same
/// guarantee tracks gained with their stable ids).
pub struct EffectEntry {
    /// Stable id, unique within the owning chain.
    pub id: u64,
    /// The boxed effect itself.
    pub effect: Box<dyn Effect>,
}

/// An ordered list of effects applied sequentially to an audio buffer.
///
/// Effects are addressed by stable id, not position.  The chain is resized only
/// outside the audio thread (add/remove, ideally via the command queue); on the
/// hot path only [`EffectChain::process_all`] is called, which iterates the
/// existing `Vec` without allocating.  Pre-reserve capacity with
/// [`EffectChain::with_capacity`] so audio-thread inserts never reallocate.
pub struct EffectChain {
    effects: Vec<EffectEntry>,
}

impl EffectChain {
    /// Creates an empty chain.
    pub fn new() -> Self {
        Self {
            effects: Vec::new(),
        }
    }

    /// Creates an empty chain with room for `capacity` effects pre-allocated,
    /// so inserts up to that count never reallocate on the audio thread.
    pub fn with_capacity(capacity: usize) -> Self {
        Self {
            effects: Vec::with_capacity(capacity),
        }
    }

    /// Returns the number of effects the chain can hold before reallocating.
    pub fn capacity(&self) -> usize {
        self.effects.capacity()
    }

    /// Appends an effect with the given stable id to the end of the chain.
    ///
    /// Must only be called from outside the audio thread (or via a drained
    /// command on the audio thread when spare capacity is guaranteed).
    pub fn add_with_id(&mut self, id: u64, effect: Box<dyn Effect>) {
        self.effects.push(EffectEntry { id, effect });
    }

    /// Removes and returns the effect with the given id, or `None` if absent.
    ///
    /// Preserves the order of the remaining effects.
    pub fn remove_by_id(&mut self, id: u64) -> Option<EffectEntry> {
        let pos = self.effects.iter().position(|e| e.id == id)?;
        Some(self.effects.remove(pos))
    }

    /// Returns the number of effects in the chain.
    pub fn len(&self) -> usize {
        self.effects.len()
    }

    /// Returns `true` when the chain contains no effects.
    pub fn is_empty(&self) -> bool {
        self.effects.is_empty()
    }

    /// Returns `true` when an effect with the given id is present.
    pub fn contains_id(&self, id: u64) -> bool {
        self.effects.iter().any(|e| e.id == id)
    }

    /// Applies every enabled effect in order to `buffer`.
    ///
    /// Safe to call from the audio thread; never allocates.
    #[inline]
    pub fn process_all(&mut self, buffer: &mut [f32], channels: u16) {
        for entry in &mut self.effects {
            if entry.effect.is_enabled() {
                entry.effect.process(buffer, channels);
            }
        }
    }

    /// Sums the processing latency of every effect in the chain, in frames.
    ///
    /// Includes bypassed effects — a look-ahead limiter or a hosted plugin keeps
    /// its latency whether or not it is currently active, so the alignment the
    /// mixer computes from this value stays stable across bypass toggles.
    pub fn total_latency(&self) -> u32 {
        self.effects
            .iter()
            .map(|e| e.effect.latency_samples())
            .sum()
    }

    /// Returns a mutable reference to the effect with the given id, or `None`.
    pub fn effect_mut_by_id(&mut self, id: u64) -> Option<&mut (dyn Effect + 'static)> {
        for entry in &mut self.effects {
            if entry.id == id {
                return Some(entry.effect.as_mut());
            }
        }
        None
    }
}

impl Default for EffectChain {
    fn default() -> Self {
        Self::new()
    }
}
