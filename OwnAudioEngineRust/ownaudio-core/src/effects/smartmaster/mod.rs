//! SmartMaster — composite intelligent mastering / PA chain, hosted as one
//! native effect.
//!
//! The layout follows a dbx DriveRack style processor: everything that shapes
//! the program runs before the crossover, everything that protects the drivers
//! runs after it, per band.
//!
//! ```text
//! in ─► subsonic HPF ─► 30-band GEQ ─► 8-band PEQ ─► [subharmonic] ─► [comp]
//!                                                                       │
//!     ┌──────────────────────────────────────────────────────────────────┘
//!     ▼  (only when the crossover is engaged)
//!   split ─┬─ main L/R (highs) ─► gain ─► delay/polarity ─► main limiter ─┐
//!          └─ mono sub (lows)  ─► gain ─► delay/polarity ─► sub limiter  ─┴─► sum
//!                                                                            │
//!                                                       output limiter ◄─────┘
//! ```
//!
//! Without the crossover the L/R gains still apply, to the full range.
//!
//! The EQ, the compressor and the limiters are the standalone effects ([`Equalizer30`],
//! [`Compressor`], [`Limiter`]), set up for this chain: the EQ doesn't clip, the limiters take
//! care of that, and the compressor listens to the RMS level. The C# `SmartMasterEffect` owns
//! the presets and mirrors its config onto the parameters below.
//!
//! Every setting can be moved while the music plays. What can't glide (the crossover switch
//! moves the latency) dips to silence for a few milliseconds instead of clicking.
//!
//! # Parameter map
//!
//! | id       | meaning                                    | units        |
//! |----------|--------------------------------------------|--------------|
//! | 0        | enabled                                    | 0/1          |
//! | 1        | mix (accepted, inert)                      | 0..1         |
//! | 2..=31   | graphic-EQ band filter gains (30 bands)    | dB           |
//! | 32       | subharmonic enabled                        | 0/1          |
//! | 33       | subharmonic mix                            | 0..1         |
//! | 34       | compressor enabled                         | 0/1          |
//! | 35       | compressor threshold                       | linear 0..1  |
//! | 36       | compressor ratio                           | N:1          |
//! | 37       | compressor attack                          | ms           |
//! | 38       | compressor release                         | ms           |
//! | 39       | crossover frequency                        | Hz           |
//! | 40..=42  | alignment delay main-L / main-R / sub      | ms           |
//! | 43..=45  | polarity main-L / main-R / sub             | 0/1          |
//! | 46       | output limiter threshold                   | dBFS         |
//! | 47       | output limiter ceiling                     | dBFS         |
//! | 48       | output limiter release                     | ms           |
//! | 49       | subsonic filter enabled                    | 0/1          |
//! | 50       | subsonic frequency                         | Hz           |
//! | 51       | compressor knee (OverEasy)                 | dB           |
//! | 52       | subharmonic low-band level (24–36 Hz)      | 0..1         |
//! | 53       | subharmonic high-band level (36–56 Hz)     | 0..1         |
//! | 54       | crossover engaged                          | 0/1          |
//! | 55..=57  | output gain main-L / main-R / sub          | dB           |
//! | 58       | main-band limiter threshold                | dBFS         |
//! | 59       | sub-band limiter threshold                 | dBFS         |
//! | 60..=91  | PEQ band b: 60+4b shape, +1 freq, +2 Q, +3 gain |         |

mod biquad;
mod crossover;
mod peq;
mod phase_alignment;
mod subharmonic;
mod subsonic;

use std::any::Any;

use crossover::Crossover;
use peq::{BandShape, ParametricEq};
use phase_alignment::PhaseAlignment;
use subharmonic::SubharmonicSynth;
use subsonic::Subsonic;

use super::compressor::{self, Compressor};
use super::equalizer30::{Equalizer30, PARAM_BAND_0, PARAM_BAND_29, PARAM_BAND_Q_0};
use super::limiter::{self, Limiter};
use super::{Effect, EffectType, LatencyStage, PARAM_ENABLED, PARAM_MIX};
use crate::smoothing::{RampedParam, DEFAULT_SMOOTH_MS};

/// Q of every graphic EQ bell, wider than 1/3 octave so the bands overlap into a smooth
/// curve. The C# side solves the band gains against it (`SmartMasterConfig.GraphicBandQ`),
/// so the two have to move together.
const GRAPHIC_Q: f32 = 2.5;

const PARAM_SUB_ENABLED: u32 = 32;
const PARAM_SUB_MIX: u32 = 33;
const PARAM_COMP_ENABLED: u32 = 34;
const PARAM_COMP_THRESHOLD: u32 = 35;
const PARAM_COMP_RATIO: u32 = 36;
const PARAM_COMP_ATTACK: u32 = 37;
const PARAM_COMP_RELEASE: u32 = 38;
const PARAM_CROSSOVER_FREQ: u32 = 39;
const PARAM_DELAY_L: u32 = 40;
const PARAM_DELAY_SUB: u32 = 42;
const PARAM_INVERT_L: u32 = 43;
const PARAM_INVERT_SUB: u32 = 45;
const PARAM_LIMIT_THRESHOLD: u32 = 46;
const PARAM_LIMIT_CEILING: u32 = 47;
const PARAM_LIMIT_RELEASE: u32 = 48;
const PARAM_SUBSONIC_ENABLED: u32 = 49;
const PARAM_SUBSONIC_FREQ: u32 = 50;
const PARAM_COMP_KNEE: u32 = 51;
const PARAM_SUB_LOW_LEVEL: u32 = 52;
const PARAM_SUB_HIGH_LEVEL: u32 = 53;
const PARAM_CROSSOVER_ENABLED: u32 = 54;
const PARAM_OUT_GAIN_L: u32 = 55;
const PARAM_OUT_GAIN_SUB: u32 = 57;
const PARAM_MAIN_LIMIT_THRESHOLD: u32 = 58;
const PARAM_SUB_LIMIT_THRESHOLD: u32 = 59;
const PARAM_PEQ_BASE: u32 = 60;
const PARAM_PEQ_END: u32 = PARAM_PEQ_BASE + (peq::BANDS as u32) * 4 - 1;

/// Alignment channels: main L, main R, sub.
const ALIGN: usize = 3;

/// Initial crossover-scratch capacity in frames, grown off the hot path.
const INITIAL_SCRATCH_FRAMES: usize = 4_096;

/// Fade on either side of the dip when the crossover is switched.
const SWITCH_FADE_MS: f32 = 5.0;

/// [`SmartMaster::crossover_active`] as the mixer sees it, from the parameters alone.
fn crossover_wanted(param: &dyn Fn(u32) -> Option<f32>) -> bool {
    let on = |id| param(id).is_some_and(|v| v >= 0.5);
    on(PARAM_CROSSOVER_ENABLED)
        || (PARAM_INVERT_L..=PARAM_INVERT_SUB).any(on)
        || (PARAM_DELAY_L..=PARAM_DELAY_SUB).any(|id| param(id).is_some_and(|d| d.abs() > 0.001))
}

/// Linear amplitude (0..1) to dB, matching the compressor's threshold conversion.
#[inline]
fn lin_to_db(lin: f32) -> f32 {
    20.0 * lin.max(1.0e-6).log10()
}

#[inline]
fn db_to_lin(db: f32) -> f32 {
    10.0f32.powf(db / 20.0)
}

/// Composite SmartMaster mastering effect.
pub struct SmartMaster {
    enabled: bool,
    /// Accepted for API symmetry but inert — the chain always runs fully wet.
    mix: f32,

    subsonic: Subsonic,
    eq: Equalizer30,
    peq: ParametricEq,
    subharmonic: SubharmonicSynth,
    compressor: Compressor,

    crossover: Crossover,
    crossover_engaged: bool,
    /// Whether the last block went through the band split, `None` before the first one.
    crossover_ran: Option<bool>,
    /// Frames of silence and then of fade-in still to come after a switch.
    switch_hold: usize,
    switch_fade_in: usize,
    switch_fade: usize,
    phase: PhaseAlignment,
    /// Per-band trim, linear: main L, main R, sub.
    out_gain: [RampedParam; ALIGN],
    out_gain_db: [f32; ALIGN],
    main_limiter: Limiter,
    sub_limiter: Limiter,
    limiter: Limiter,

    // Shadow values so get_param reports back exactly what was set.
    comp_threshold_lin: f32,
    comp_ratio: f32,
    crossover_freq: f32,
    delays_ms: [f32; ALIGN],
    invert: [bool; ALIGN],

    temp_l: Vec<f32>,
    temp_r: Vec<f32>,
    /// Lows of the left channel, then the mono sub made of both.
    mono_sub: Vec<f32>,
    sub_r: Vec<f32>,
    /// Interleaved scratch the main-band limiter runs over.
    band_scratch: Vec<f32>,
}

impl SmartMaster {
    /// Builds the chain at `sample_rate`, matching the C# `SmartMasterConfig`
    /// defaults. The control plane overwrites every parameter on its first sync.
    pub fn new(sample_rate: f32) -> Self {
        let mut compressor = Compressor::new(sample_rate);
        compressor.set_enabled(false);
        compressor.set_param(compressor::PARAM_THRESHOLD, lin_to_db(0.5));
        compressor.set_param(compressor::PARAM_RATIO, 4.0);
        compressor.set_param(compressor::PARAM_ATTACK, 10.0);
        compressor.set_param(compressor::PARAM_RELEASE, 100.0);
        compressor.use_rms_detector();
        compressor.fade_switching();

        let mut limiter = Limiter::new(sample_rate);
        limiter.set_param(limiter::PARAM_THRESHOLD, -0.1);
        limiter.set_param(limiter::PARAM_CEILING, -0.1);
        limiter.set_param(limiter::PARAM_RELEASE, 50.0);

        // The band limiters protect drivers, not the bus: they sit wide open
        // until a preset pulls them down, and never clamp on their own.
        let band_limiter = || {
            let mut l = Limiter::new(sample_rate);
            l.set_param(limiter::PARAM_THRESHOLD, 0.0);
            l.set_param(limiter::PARAM_CEILING, 0.0);
            l.set_param(limiter::PARAM_RELEASE, 80.0);
            l
        };

        let mut sm = Self {
            enabled: true,
            mix: 1.0,
            subsonic: Subsonic::new(sample_rate, 35.0),
            eq: Equalizer30::new(sample_rate),
            peq: ParametricEq::new(sample_rate),
            subharmonic: SubharmonicSynth::new(sample_rate),
            compressor,
            crossover: Crossover::new(sample_rate, 80.0),
            crossover_engaged: false,
            crossover_ran: None,
            switch_hold: 0,
            switch_fade_in: 0,
            switch_fade: ((SWITCH_FADE_MS * 0.001 * sample_rate) as usize).max(1),
            phase: PhaseAlignment::new(sample_rate),
            out_gain: [RampedParam::new(1.0, sample_rate, DEFAULT_SMOOTH_MS); ALIGN],
            out_gain_db: [0.0; ALIGN],
            main_limiter: band_limiter(),
            sub_limiter: band_limiter(),
            limiter,
            comp_threshold_lin: 0.5,
            comp_ratio: 4.0,
            crossover_freq: 80.0,
            delays_ms: [0.0; ALIGN],
            invert: [false; ALIGN],
            temp_l: vec![0.0; INITIAL_SCRATCH_FRAMES],
            temp_r: vec![0.0; INITIAL_SCRATCH_FRAMES],
            sub_r: vec![0.0; INITIAL_SCRATCH_FRAMES],
            mono_sub: vec![0.0; INITIAL_SCRATCH_FRAMES],
            band_scratch: vec![0.0; INITIAL_SCRATCH_FRAMES * 2],
        };

        for band in 0..=PARAM_BAND_29 - PARAM_BAND_0 {
            sm.eq.set_param(PARAM_BAND_Q_0 + band, GRAPHIC_Q);
        }
        sm.eq.disable_hard_clip();
        sm.sync_comp_makeup();
        sm
    }

    /// The crossover section runs when it is switched on, or when an alignment
    /// delay / polarity flip needs it (that was the old implicit trigger).
    fn crossover_active(&self) -> bool {
        self.crossover_engaged
            || self.delays_ms.iter().any(|d| d.abs() > 0.001)
            || self.invert.iter().any(|&b| b)
    }

    fn ensure_scratch(&mut self, frames: usize) {
        if self.temp_l.len() < frames {
            self.temp_l.resize(frames, 0.0);
            self.temp_r.resize(frames, 0.0);
            self.sub_r.resize(frames, 0.0);
            self.mono_sub.resize(frames, 0.0);
            self.band_scratch.resize(frames * 2, 0.0);
        }
    }

    /// Splits into a main (high) and a mono sub (low) band, runs each through its
    /// own trim, alignment and limiter, then sums them back. Bypassed there is no split:
    /// everything rides the main line and the sub just drains.
    fn process_crossover_chain(&mut self, buffer: &mut [f32], ch: usize, frames: usize) {
        self.ensure_scratch(frames);

        for f in 0..frames {
            self.temp_l[f] = buffer[f * ch];
            self.temp_r[f] = if ch > 1 {
                buffer[f * ch + 1]
            } else {
                self.temp_l[f]
            };
        }

        if self.enabled {
            self.split_bands(frames);
        } else {
            self.mono_sub[..frames].fill(0.0);
        }

        // The main band goes through as a stereo pair so its limiter stays linked.
        for f in 0..frames {
            self.band_scratch[f * 2] = self.temp_l[f];
            self.band_scratch[f * 2 + 1] = self.temp_r[f];
        }
        self.main_limiter
            .process(&mut self.band_scratch[..frames * 2], 2);
        self.sub_limiter.process(&mut self.mono_sub[..frames], 1);

        for f in 0..frames {
            let sub = self.mono_sub[f];
            buffer[f * ch] = self.band_scratch[f * 2] + sub;
            if ch > 1 {
                buffer[f * ch + 1] = self.band_scratch[f * 2 + 1] + sub;
            }
        }
    }

    /// Drops what the band path still holds, so switching it in doesn't play audio from the
    /// last time it ran.
    fn reset_bands(&mut self) {
        self.crossover.reset();
        self.phase.reset();
        self.main_limiter.reset();
        self.sub_limiter.reset();
    }

    /// Crossover, trim, then align: the order a driver sees it, up to the limiters.
    fn split_bands(&mut self, frames: usize) {
        self.crossover.process(
            &mut self.temp_l[..frames],
            &mut self.temp_r[..frames],
            &mut self.mono_sub[..frames],
            &mut self.sub_r[..frames],
        );

        for f in 0..frames {
            self.mono_sub[f] =
                (self.mono_sub[f] + self.sub_r[f]) * 0.5 * self.out_gain[2].advance();
            self.temp_l[f] *= self.out_gain[0].advance();
            self.temp_r[f] *= self.out_gain[1].advance();
        }

        self.phase.process_channel(&mut self.temp_l[..frames], 0);
        self.phase.process_channel(&mut self.temp_r[..frames], 1);
        self.phase.process_channel(&mut self.mono_sub[..frames], 2);
    }

    /// The L/R gains with no crossover to apply them: a level match works on any system.
    fn trim_mains(&mut self, buffer: &mut [f32], ch: usize) {
        let [left, right, _] = &mut self.out_gain;
        for frame in buffer.chunks_mut(ch) {
            let (l, r) = (left.advance(), right.advance());
            frame[0] *= l;
            if let Some(s) = frame.get_mut(1) {
                *s *= r;
            }
        }
    }

    /// Runs the band split or not, and hides the switch between the two. The old path plays
    /// this block out into silence, the new one starts with the next.
    fn process_outputs(&mut self, buffer: &mut [f32], ch: usize, frames: usize) {
        self.out_gain.iter_mut().for_each(RampedParam::begin_block);

        let wanted = self.crossover_active();
        let ran = self.crossover_ran.unwrap_or(wanted);
        if ran {
            self.process_crossover_chain(buffer, ch, frames);
        } else if self.enabled {
            self.trim_mains(buffer, ch);
        }

        if self.switch_hold + self.switch_fade_in > 0 {
            for frame in buffer.chunks_mut(ch) {
                let gain = if self.switch_hold > 0 {
                    self.switch_hold -= 1;
                    0.0
                } else {
                    self.switch_fade_in = self.switch_fade_in.saturating_sub(1);
                    1.0 - self.switch_fade_in as f32 / self.switch_fade as f32
                };
                frame.iter_mut().for_each(|s| *s *= gain);
            }
        }

        if ran != wanted {
            let fade = self.switch_fade.min(frames) as f32;
            for (f, frame) in buffer.chunks_mut(ch).enumerate() {
                let gain = (1.0 - (f + 1) as f32 / fade).max(0.0);
                frame.iter_mut().for_each(|s| *s *= gain);
            }
            self.reset_bands();
            self.switch_hold = if wanted {
                self.main_limiter.latency_samples() as usize
            } else {
                0
            };
            self.switch_fade_in = self.switch_fade;
        }
        self.crossover_ran = Some(wanted);
    }

    /// Mirrors the C# `CompressorEffect._autoMakeupGain`: guess a makeup from
    /// threshold and ratio assuming a -12 dBFS average, and only give back 80 %
    /// of the reduction so the dynamics stay alive. The composite has no makeup
    /// parameter of its own, and leaving the compressor's own default in place
    /// applied a flat +1.6 dB to every preset that nobody asked for — which both
    /// lifted the whole chain and erased a real difference between presets.
    fn sync_comp_makeup(&mut self) {
        const TYPICAL_INPUT_DB: f32 = -12.0;

        let threshold_db = lin_to_db(self.comp_threshold_lin);
        let makeup_db = if TYPICAL_INPUT_DB < threshold_db {
            0.0
        } else {
            let slope = 1.0 / self.comp_ratio - 1.0;
            let gr_db = slope * (TYPICAL_INPUT_DB - threshold_db) * 0.5;
            -gr_db * 0.8
        };

        self.compressor
            .set_param(compressor::PARAM_MAKEUP, makeup_db);
    }

    fn peq_param(&mut self, param_id: u32, value: f32) -> bool {
        let offset = (param_id - PARAM_PEQ_BASE) as usize;
        let (band, field) = (offset / 4, offset % 4);

        match field {
            0 => self.peq.set_shape(band, BandShape::from_param(value)),
            1 => self.peq.set_frequency(band, value),
            2 => self.peq.set_q(band, value),
            _ => self.peq.set_gain_db(band, value),
        }
        true
    }

    fn peq_value(&self, param_id: u32) -> Option<f32> {
        let offset = (param_id - PARAM_PEQ_BASE) as usize;
        let (band, field) = (offset / 4, offset % 4);

        match field {
            0 => self.peq.shape(band).map(BandShape::to_param),
            1 => self.peq.frequency(band),
            2 => self.peq.q(band),
            _ => self.peq.gain_db(band),
        }
    }
}

impl Effect for SmartMaster {
    fn effect_type(&self) -> EffectType {
        EffectType::SmartMaster
    }

    fn prepare(&mut self, channels: u16, max_samples: usize) {
        let ch = channels.max(1) as usize;
        self.subsonic.ensure_channels(ch);
        self.peq.ensure_channels(ch);
        self.eq.prepare(channels, max_samples);
        self.limiter.prepare(channels, max_samples);
        self.ensure_scratch(max_samples / ch);
    }

    fn take_buffers(&mut self, spare: &mut dyn Any) {
        if let Some(spare) = spare.downcast_mut::<Self>() {
            self.subsonic.swap_state(&mut spare.subsonic);
            self.peq.swap_state(&mut spare.peq);
            self.eq.take_buffers(&mut spare.eq);
            self.limiter.take_buffers(&mut spare.limiter);
        }
    }

    fn process(&mut self, buffer: &mut [f32], channels: u16) {
        if channels == 0 {
            return;
        }
        let ch = channels as usize;
        let frames = buffer.len() / ch;
        if frames == 0 {
            return;
        }

        if self.enabled {
            self.subsonic.process(buffer, channels);
            self.eq.process(buffer, channels);
            self.peq.process(buffer, channels);

            if self.subharmonic.enabled() && self.subharmonic.mix() > 0.0 {
                self.subharmonic.process(buffer, channels);
            }

            self.compressor.process(buffer, channels);
        }

        // The limiters run either way. Switched off they are plain delay lines, and that
        // delay is the latency we reported.
        self.process_outputs(buffer, ch, frames);
        self.limiter.process(buffer, channels);
    }

    fn set_param(&mut self, param_id: u32, value: f32) -> bool {
        match param_id {
            PARAM_ENABLED => {
                self.set_enabled(value >= 0.5);
                true
            }
            PARAM_MIX => {
                self.mix = value.clamp(0.0, 1.0);
                true
            }
            PARAM_BAND_0..=PARAM_BAND_29 => self.eq.set_param(param_id, value),
            PARAM_SUB_ENABLED => {
                self.subharmonic.set_enabled(value >= 0.5);
                true
            }
            PARAM_SUB_MIX => {
                self.subharmonic.set_mix(value);
                true
            }
            PARAM_COMP_ENABLED => {
                self.compressor.set_enabled(value >= 0.5);
                true
            }
            PARAM_COMP_THRESHOLD => {
                self.comp_threshold_lin = value.clamp(0.0, 1.0);
                self.compressor.set_param(
                    compressor::PARAM_THRESHOLD,
                    lin_to_db(self.comp_threshold_lin),
                );
                self.sync_comp_makeup();
                true
            }
            PARAM_COMP_RATIO => {
                self.comp_ratio = value.max(1.0);
                let ok = self.compressor.set_param(compressor::PARAM_RATIO, value);
                self.sync_comp_makeup();
                ok
            }
            PARAM_COMP_ATTACK => self.compressor.set_param(compressor::PARAM_ATTACK, value),
            PARAM_COMP_RELEASE => self.compressor.set_param(compressor::PARAM_RELEASE, value),
            PARAM_COMP_KNEE => self.compressor.set_param(compressor::PARAM_KNEE, value),
            PARAM_CROSSOVER_FREQ => {
                self.crossover_freq = value.max(1.0);
                self.crossover.set_frequency(self.crossover_freq);
                true
            }
            PARAM_CROSSOVER_ENABLED => {
                self.crossover_engaged = value >= 0.5;
                true
            }
            PARAM_DELAY_L..=PARAM_DELAY_SUB => {
                let ch = (param_id - PARAM_DELAY_L) as usize;
                self.delays_ms[ch] = value;
                self.phase.set_delay_ms(ch, value);
                true
            }
            PARAM_INVERT_L..=PARAM_INVERT_SUB => {
                let ch = (param_id - PARAM_INVERT_L) as usize;
                self.invert[ch] = value >= 0.5;
                self.phase.set_invert(ch, self.invert[ch]);
                true
            }
            PARAM_OUT_GAIN_L..=PARAM_OUT_GAIN_SUB => {
                let ch = (param_id - PARAM_OUT_GAIN_L) as usize;
                self.out_gain_db[ch] = value.clamp(-24.0, 12.0);
                self.out_gain[ch].set(db_to_lin(self.out_gain_db[ch]));
                true
            }
            PARAM_MAIN_LIMIT_THRESHOLD => {
                self.main_limiter.set_param(limiter::PARAM_THRESHOLD, value)
            }
            PARAM_SUB_LIMIT_THRESHOLD => {
                self.sub_limiter.set_param(limiter::PARAM_THRESHOLD, value)
            }
            PARAM_LIMIT_THRESHOLD => self.limiter.set_param(limiter::PARAM_THRESHOLD, value),
            PARAM_LIMIT_CEILING => self.limiter.set_param(limiter::PARAM_CEILING, value),
            PARAM_LIMIT_RELEASE => self.limiter.set_param(limiter::PARAM_RELEASE, value),
            PARAM_SUBSONIC_ENABLED => {
                self.subsonic.set_enabled(value >= 0.5);
                true
            }
            PARAM_SUBSONIC_FREQ => {
                self.subsonic.set_frequency(value);
                true
            }
            PARAM_SUB_LOW_LEVEL => {
                self.subharmonic.set_low_level(value);
                true
            }
            PARAM_SUB_HIGH_LEVEL => {
                self.subharmonic.set_high_level(value);
                true
            }
            PARAM_PEQ_BASE..=PARAM_PEQ_END => self.peq_param(param_id, value),
            _ => false,
        }
    }

    fn get_param(&self, param_id: u32) -> Option<f32> {
        match param_id {
            PARAM_ENABLED => Some(if self.enabled { 1.0 } else { 0.0 }),
            PARAM_MIX => Some(self.mix),
            PARAM_BAND_0..=PARAM_BAND_29 => self.eq.get_param(param_id),
            PARAM_SUB_ENABLED => Some(if self.subharmonic.enabled() { 1.0 } else { 0.0 }),
            PARAM_SUB_MIX => Some(self.subharmonic.mix()),
            PARAM_COMP_ENABLED => self.compressor.get_param(PARAM_ENABLED),
            PARAM_COMP_THRESHOLD => Some(self.comp_threshold_lin),
            PARAM_COMP_RATIO => self.compressor.get_param(compressor::PARAM_RATIO),
            PARAM_COMP_ATTACK => self.compressor.get_param(compressor::PARAM_ATTACK),
            PARAM_COMP_RELEASE => self.compressor.get_param(compressor::PARAM_RELEASE),
            PARAM_COMP_KNEE => self.compressor.get_param(compressor::PARAM_KNEE),
            PARAM_CROSSOVER_FREQ => Some(self.crossover_freq),
            PARAM_CROSSOVER_ENABLED => Some(if self.crossover_engaged { 1.0 } else { 0.0 }),
            PARAM_DELAY_L..=PARAM_DELAY_SUB => {
                Some(self.delays_ms[(param_id - PARAM_DELAY_L) as usize])
            }
            PARAM_INVERT_L..=PARAM_INVERT_SUB => {
                Some(if self.invert[(param_id - PARAM_INVERT_L) as usize] {
                    1.0
                } else {
                    0.0
                })
            }
            PARAM_OUT_GAIN_L..=PARAM_OUT_GAIN_SUB => {
                Some(self.out_gain_db[(param_id - PARAM_OUT_GAIN_L) as usize])
            }
            PARAM_MAIN_LIMIT_THRESHOLD => self.main_limiter.get_param(limiter::PARAM_THRESHOLD),
            PARAM_SUB_LIMIT_THRESHOLD => self.sub_limiter.get_param(limiter::PARAM_THRESHOLD),
            PARAM_LIMIT_THRESHOLD => self.limiter.get_param(limiter::PARAM_THRESHOLD),
            PARAM_LIMIT_CEILING => self.limiter.get_param(limiter::PARAM_CEILING),
            PARAM_LIMIT_RELEASE => self.limiter.get_param(limiter::PARAM_RELEASE),
            PARAM_SUBSONIC_ENABLED => Some(if self.subsonic.enabled() { 1.0 } else { 0.0 }),
            PARAM_SUBSONIC_FREQ => Some(self.subsonic.frequency()),
            PARAM_SUB_LOW_LEVEL => Some(self.subharmonic.low_level()),
            PARAM_SUB_HIGH_LEVEL => Some(self.subharmonic.high_level()),
            PARAM_PEQ_BASE..=PARAM_PEQ_END => self.peq_value(param_id),
            _ => None,
        }
    }

    fn reset(&mut self) {
        self.subsonic.reset();
        self.eq.reset();
        self.peq.reset();
        self.subharmonic.reset();
        self.compressor.reset();
        self.reset_bands();
        self.limiter.reset();
        self.crossover_ran = None;
        self.switch_hold = 0;
        self.switch_fade_in = 0;
        for gain in &mut self.out_gain {
            gain.reset(gain.target());
        }

        for buf in [
            &mut self.temp_l,
            &mut self.temp_r,
            &mut self.sub_r,
            &mut self.mono_sub,
            &mut self.band_scratch,
        ] {
            buf.iter_mut().for_each(|s| *s = 0.0);
        }
    }

    /// Yes even when bypassed, the limiters' look-ahead has to stay in the signal path.
    fn is_enabled(&self) -> bool {
        true
    }

    fn set_enabled(&mut self, enabled: bool) {
        self.enabled = enabled;
        self.main_limiter.set_enabled(enabled);
        self.sub_limiter.set_enabled(enabled);
        self.limiter.set_enabled(enabled);
    }

    fn latency_samples(&self) -> u32 {
        // Look-ahead limiters are the only latency source; with the crossover
        // running, the band limiter sits in series with the output one.
        let band = if self.crossover_active() {
            self.main_limiter.latency_samples()
        } else {
            0
        };
        band + self.limiter.latency_samples()
    }

    fn latency_stage(&self) -> Option<LatencyStage> {
        Some(LatencyStage {
            base_frames: self.limiter.latency_samples(),
            stage_frames: self.main_limiter.latency_samples(),
            engaged: crossover_wanted,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const SR: f32 = 48_000.0;

    fn stereo_tone(freq: f32, amp: f32, frames: usize) -> Vec<f32> {
        let mut out = Vec::with_capacity(frames * 2);
        for i in 0..frames {
            let v = amp * (2.0 * std::f32::consts::PI * freq * i as f32 / SR).sin();
            out.push(v);
            out.push(v);
        }
        out
    }

    /// RMS of the second half, past any look-ahead ramp-in.
    fn tail_rms(buf: &[f32]) -> f32 {
        let tail = &buf[buf.len() / 2..];
        (tail.iter().map(|x| x * x).sum::<f32>() / tail.len() as f32).sqrt()
    }

    #[test]
    fn effect_type_is_smartmaster() {
        let sm = SmartMaster::new(SR);
        assert_eq!(sm.effect_type(), EffectType::SmartMaster);
    }

    #[test]
    fn graphic_eq_runs_the_wide_bells() {
        let sm = SmartMaster::new(SR);
        for band in 0..=PARAM_BAND_29 - PARAM_BAND_0 {
            assert_eq!(sm.eq.get_param(PARAM_BAND_Q_0 + band), Some(GRAPHIC_Q));
        }
    }

    #[test]
    fn bypass_is_a_plain_delay_with_or_without_the_crossover() {
        for (crossover, frames) in [(0.0, 240), (1.0, 480)] {
            let mut sm = SmartMaster::new(SR);
            sm.set_param(PARAM_CROSSOVER_ENABLED, crossover);
            sm.set_param(PARAM_BAND_0 + 10, 9.0);
            sm.set_param(PARAM_LIMIT_THRESHOLD, -12.0);
            sm.set_param(PARAM_ENABLED, 0.0);
            assert!(sm.is_enabled(), "the chain has to keep driving the lines");
            assert_eq!(sm.get_param(PARAM_ENABLED), Some(0.0));
            assert_eq!(sm.latency_samples(), frames);

            let input = stereo_tone(200.0, 0.9, 2_048);
            let mut buf = input.clone();
            for block in buf.chunks_mut(2 * 300) {
                sm.process(block, 2);
            }

            let held = frames as usize * 2;
            assert!(buf[..held].iter().all(|&s| s == 0.0));
            assert_eq!(&buf[held..], &input[..input.len() - held]);
        }
    }

    /// The mixer works the latency out from the parameters, it has to come to the same answer
    /// whichever one of them pulls the crossover in.
    #[test]
    fn the_mixer_knows_when_the_crossover_runs() {
        let switches = [PARAM_CROSSOVER_ENABLED]
            .into_iter()
            .chain(PARAM_DELAY_L..=PARAM_DELAY_SUB)
            .chain(PARAM_INVERT_L..=PARAM_INVERT_SUB);
        for id in switches {
            let mut sm = SmartMaster::new(SR);
            let stage = sm.latency_stage().unwrap();
            for (value, frames) in [(0.0, 240), (1.0, 480), (0.0, 240)] {
                sm.set_param(id, value);
                assert_eq!(sm.latency_samples(), frames, "param {id} at {value}");
                assert_eq!(stage.frames_for(&|p| sm.get_param(p)), frames, "param {id}");
            }
        }
    }

    #[test]
    fn crossover_comes_back_without_the_old_audio() {
        let mut sm = SmartMaster::new(SR);
        sm.set_param(PARAM_CROSSOVER_ENABLED, 1.0);
        sm.process(&mut stereo_tone(200.0, 0.5, 4_096), 2);

        sm.set_param(PARAM_CROSSOVER_ENABLED, 0.0);
        sm.process(&mut vec![0.0; 48_000 * 2], 2);

        sm.set_param(PARAM_CROSSOVER_ENABLED, 1.0);
        let mut buf = vec![0.0f32; 2_048 * 2];
        sm.process(&mut buf, 2);
        let peak = buf.iter().fold(0.0f32, |m, s| m.max(s.abs()));
        assert!(peak < 1e-4, "old audio at {peak}");
    }

    #[test]
    fn mastering_picks_up_again_after_a_bypass() {
        let mut sm = SmartMaster::new(SR);
        sm.set_param(PARAM_LIMIT_THRESHOLD, -6.0);
        sm.set_enabled(false);
        sm.process(&mut stereo_tone(400.0, 1.0, 4_096), 2);
        sm.set_enabled(true);

        let mut buf = stereo_tone(400.0, 1.0, 24_000);
        sm.process(&mut buf, 2);
        let peak = buf[buf.len() / 2..]
            .iter()
            .fold(0.0f32, |m, s| m.max(s.abs()));
        assert!(peak < db_to_lin(-5.0), "limiter stayed off, peak {peak}");
    }

    #[test]
    fn default_chain_limits_but_keeps_output_finite() {
        let mut sm = SmartMaster::new(SR);
        let mut buf = stereo_tone(220.0, 0.9, 8_192);
        sm.process(&mut buf, 2);
        assert!(buf.iter().all(|s| s.is_finite()));
        let ceiling = 10.0f32.powf(-0.1 / 20.0) + 1.0e-4;
        assert!(buf.iter().all(|&s| s.abs() <= ceiling));
    }

    /// The composite exposes no makeup parameter, so the inner compressor used
    /// to keep its own +1.6 dB default and apply it to every preset. The managed
    /// `CompressorEffect` derives one from threshold and ratio instead; these are
    /// the values that formula gives for the factory presets.
    #[test]
    fn compressor_makeup_matches_the_managed_formula() {
        for (threshold, ratio, want_db) in [
            (0.158f32, 2.0f32, 0.806f32),
            (0.200, 1.8, 0.352),
            (0.126, 1.5, 0.800),
            (0.251, 3.0, 0.000),
            (0.200, 2.5, 0.475),
        ] {
            let mut sm = SmartMaster::new(SR);
            sm.set_param(PARAM_COMP_ENABLED, 1.0);
            sm.set_param(PARAM_COMP_THRESHOLD, threshold);
            sm.set_param(PARAM_COMP_RATIO, ratio);
            sm.set_param(PARAM_LIMIT_THRESHOLD, 0.0);
            sm.set_param(PARAM_LIMIT_CEILING, 0.0);

            // Well under the threshold, so only the makeup shows up.
            let amp = 0.02;
            let mut buf = stereo_tone(1_000.0, amp, 24_000);
            sm.process(&mut buf, 2);

            let peak = buf[buf.len() / 2..]
                .iter()
                .fold(0.0f32, |m, s| m.max(s.abs()));
            let got_db = 20.0 * (peak / amp).log10();
            assert!(
                (got_db - want_db).abs() < 0.05,
                "threshold {threshold} ratio {ratio}: {got_db} dB, want {want_db}"
            );
        }
    }

    #[test]
    fn limiter_no_longer_ducks_under_the_threshold() {
        // A tone 6 dB over threshold should land *at* the threshold, not 6 dB
        // under it the way the squared gain law used to leave it.
        let mut sm = SmartMaster::new(SR);
        sm.set_param(PARAM_LIMIT_THRESHOLD, -6.0);
        sm.set_param(PARAM_LIMIT_CEILING, 0.0);

        let mut buf = stereo_tone(400.0, 1.0, 48_000);
        sm.process(&mut buf, 2);

        let peak = buf[buf.len() / 2..]
            .iter()
            .fold(0.0f32, |m, s| m.max(s.abs()));
        let peak_db = 20.0 * peak.log10();
        assert!(
            (peak_db + 6.0).abs() < 1.5,
            "expected about -6 dBFS, got {peak_db}"
        );
    }

    #[test]
    fn subsonic_filter_removes_rumble() {
        let mut sm = SmartMaster::new(SR);
        sm.set_param(PARAM_SUBSONIC_ENABLED, 1.0);
        sm.set_param(PARAM_SUBSONIC_FREQ, 60.0);

        let mut buf = stereo_tone(15.0, 0.5, 48_000);
        sm.process(&mut buf, 2);
        assert!(tail_rms(&buf) < 0.02, "subsonic content survived");
    }

    #[test]
    fn peq_band_cuts_where_it_is_pointed() {
        let mut sm = SmartMaster::new(SR);
        sm.set_param(PARAM_PEQ_BASE + 1, 1_000.0);
        sm.set_param(PARAM_PEQ_BASE + 2, 2.0);
        sm.set_param(PARAM_PEQ_BASE + 3, -12.0);

        let mut cut = stereo_tone(1_000.0, 0.2, 48_000);
        sm.process(&mut cut, 2);
        sm.reset();
        let mut away = stereo_tone(100.0, 0.2, 48_000);
        sm.process(&mut away, 2);

        assert!(
            tail_rms(&cut) < tail_rms(&away) * 0.4,
            "the PEQ band did not cut"
        );
    }

    #[test]
    fn output_trim_scales_the_main_band() {
        let mut sm = SmartMaster::new(SR);
        sm.set_param(PARAM_CROSSOVER_ENABLED, 1.0);
        sm.set_param(PARAM_CROSSOVER_FREQ, 100.0);
        sm.set_param(PARAM_LIMIT_THRESHOLD, 0.0);

        let mut unity = stereo_tone(1_000.0, 0.2, 24_000);
        sm.process(&mut unity, 2);

        sm.reset();
        sm.set_param(PARAM_OUT_GAIN_L, -6.0);
        sm.set_param(PARAM_OUT_GAIN_L + 1, -6.0);
        let mut trimmed = stereo_tone(1_000.0, 0.2, 24_000);
        sm.process(&mut trimmed, 2);

        let ratio = tail_rms(&trimmed) / tail_rms(&unity);
        assert!((ratio - 0.5).abs() < 0.08, "trim ratio {ratio}");
    }

    #[test]
    fn param_roundtrip_across_all_ids() {
        let mut sm = SmartMaster::new(SR);
        sm.set_param(PARAM_MIX, 0.7);
        sm.set_param(PARAM_BAND_0, 6.0);
        sm.set_param(PARAM_BAND_29, -4.0);
        sm.set_param(PARAM_SUB_ENABLED, 1.0);
        sm.set_param(PARAM_SUB_MIX, 0.5);
        sm.set_param(PARAM_COMP_ENABLED, 1.0);
        sm.set_param(PARAM_COMP_THRESHOLD, 0.25);
        sm.set_param(PARAM_COMP_RATIO, 6.0);
        sm.set_param(PARAM_COMP_ATTACK, 12.0);
        sm.set_param(PARAM_COMP_RELEASE, 150.0);
        sm.set_param(PARAM_COMP_KNEE, 10.0);
        sm.set_param(PARAM_CROSSOVER_FREQ, 90.0);
        sm.set_param(PARAM_CROSSOVER_ENABLED, 1.0);
        sm.set_param(PARAM_DELAY_L, 1.5);
        sm.set_param(PARAM_INVERT_SUB, 1.0);
        sm.set_param(PARAM_OUT_GAIN_SUB, -3.0);
        sm.set_param(PARAM_MAIN_LIMIT_THRESHOLD, -2.0);
        sm.set_param(PARAM_SUB_LIMIT_THRESHOLD, -4.0);
        sm.set_param(PARAM_LIMIT_THRESHOLD, -1.0);
        sm.set_param(PARAM_LIMIT_CEILING, -0.3);
        sm.set_param(PARAM_LIMIT_RELEASE, 80.0);
        sm.set_param(PARAM_SUBSONIC_ENABLED, 1.0);
        sm.set_param(PARAM_SUBSONIC_FREQ, 45.0);
        sm.set_param(PARAM_SUB_LOW_LEVEL, 0.6);
        sm.set_param(PARAM_SUB_HIGH_LEVEL, 0.4);
        sm.set_param(PARAM_PEQ_BASE, 2.0);
        sm.set_param(PARAM_PEQ_BASE + 1, 8_000.0);
        sm.set_param(PARAM_PEQ_BASE + 2, 0.9);
        sm.set_param(PARAM_PEQ_BASE + 3, 3.5);

        assert_eq!(sm.get_param(PARAM_MIX), Some(0.7));
        assert_eq!(sm.get_param(PARAM_BAND_0), Some(6.0));
        assert_eq!(sm.get_param(PARAM_BAND_29), Some(-4.0));
        assert_eq!(sm.get_param(PARAM_SUB_ENABLED), Some(1.0));
        assert_eq!(sm.get_param(PARAM_SUB_MIX), Some(0.5));
        assert_eq!(sm.get_param(PARAM_COMP_ENABLED), Some(1.0));
        assert_eq!(sm.get_param(PARAM_COMP_THRESHOLD), Some(0.25));
        assert_eq!(sm.get_param(PARAM_COMP_RATIO), Some(6.0));
        assert_eq!(sm.get_param(PARAM_COMP_ATTACK), Some(12.0));
        assert_eq!(sm.get_param(PARAM_COMP_RELEASE), Some(150.0));
        assert_eq!(sm.get_param(PARAM_COMP_KNEE), Some(10.0));
        assert_eq!(sm.get_param(PARAM_CROSSOVER_FREQ), Some(90.0));
        assert_eq!(sm.get_param(PARAM_CROSSOVER_ENABLED), Some(1.0));
        assert_eq!(sm.get_param(PARAM_DELAY_L), Some(1.5));
        assert_eq!(sm.get_param(PARAM_INVERT_SUB), Some(1.0));
        assert_eq!(sm.get_param(PARAM_OUT_GAIN_SUB), Some(-3.0));
        assert_eq!(sm.get_param(PARAM_MAIN_LIMIT_THRESHOLD), Some(-2.0));
        assert_eq!(sm.get_param(PARAM_SUB_LIMIT_THRESHOLD), Some(-4.0));
        assert_eq!(sm.get_param(PARAM_LIMIT_THRESHOLD), Some(-1.0));
        assert_eq!(sm.get_param(PARAM_LIMIT_CEILING), Some(-0.3));
        assert_eq!(sm.get_param(PARAM_LIMIT_RELEASE), Some(80.0));
        assert_eq!(sm.get_param(PARAM_SUBSONIC_ENABLED), Some(1.0));
        assert_eq!(sm.get_param(PARAM_SUBSONIC_FREQ), Some(45.0));
        assert_eq!(sm.get_param(PARAM_SUB_LOW_LEVEL), Some(0.6));
        assert_eq!(sm.get_param(PARAM_SUB_HIGH_LEVEL), Some(0.4));
        assert_eq!(sm.get_param(PARAM_PEQ_BASE), Some(2.0));
        assert_eq!(sm.get_param(PARAM_PEQ_BASE + 1), Some(8_000.0));
        assert_eq!(sm.get_param(PARAM_PEQ_BASE + 2), Some(0.9));
        assert_eq!(sm.get_param(PARAM_PEQ_BASE + 3), Some(3.5));
    }

    #[test]
    fn every_param_id_is_within_the_declared_window() {
        let sm = SmartMaster::new(SR);
        for id in 0..=PARAM_PEQ_END {
            let _ = sm.get_param(id);
        }
        assert!(sm.get_param(PARAM_PEQ_END).is_some());
        assert_eq!(sm.get_param(PARAM_PEQ_END + 1), None);
    }

    #[test]
    fn phase_alignment_engages_and_stays_finite() {
        let mut sm = SmartMaster::new(SR);
        sm.set_param(PARAM_DELAY_L, 0.5);
        sm.set_param(PARAM_INVERT_SUB, 1.0);
        let mut buf = stereo_tone(120.0, 0.6, 4_096);
        sm.process(&mut buf, 2);
        assert!(buf.iter().all(|s| s.is_finite()));
    }

    #[test]
    fn unknown_param_is_rejected() {
        let mut sm = SmartMaster::new(SR);
        assert!(!sm.set_param(999, 1.0));
        assert_eq!(sm.get_param(999), None);
    }

    #[test]
    fn reset_restores_reproducibility() {
        let mut sm = SmartMaster::new(SR);
        sm.set_param(PARAM_BAND_0 + 10, 8.0);
        sm.set_param(PARAM_COMP_ENABLED, 1.0);
        let input = stereo_tone(300.0, 0.5, 2_048);

        let mut first = input.clone();
        sm.process(&mut first, 2);
        sm.reset();
        let mut second = input.clone();
        sm.process(&mut second, 2);
        assert_eq!(first, second);
    }

    fn play(sm: &mut SmartMaster, buf: &mut [f32]) {
        for block in buf.chunks_mut(1_024) {
            sm.process(block, 2);
        }
    }

    /// What is left of the left channel's second half without its best fitting sine, in dB
    /// against that sine: noise and distortion together.
    fn residual_db(buf: &[f32], freq: f64, sample_rate: f64) -> f64 {
        let x: Vec<f64> = buf[buf.len() / 2..]
            .chunks(2)
            .map(|f| f[0] as f64)
            .collect();
        let w = 2.0 * std::f64::consts::PI * freq / sample_rate;
        let [mut ss, mut cc, mut sc, mut xs, mut xc] = [0.0f64; 5];
        for (i, v) in x.iter().enumerate() {
            let (s, c) = (w * i as f64).sin_cos();
            ss += s * s;
            cc += c * c;
            sc += s * c;
            xs += v * s;
            xc += v * c;
        }
        let det = ss * cc - sc * sc;
        let (a, b) = ((xs * cc - xc * sc) / det, (xc * ss - xs * sc) / det);
        let rest: f64 = x
            .iter()
            .enumerate()
            .map(|(i, v)| {
                let (s, c) = (w * i as f64).sin_cos();
                (v - a * s - b * c).powi(2)
            })
            .sum();
        10.0 * (rest / (0.5 * (a * a + b * b) * x.len() as f64)).log10()
    }

    /// In `f32` the filters sat at -60 dB here, and at -40 on a 192 kHz device.
    #[test]
    fn the_filters_add_no_noise_at_any_rate() {
        for sample_rate in [48_000.0f32, 192_000.0] {
            let mut sm = SmartMaster::new(sample_rate);
            for (band, gain) in [
                (0, 2.0),
                (1, 3.0),
                (3, 3.0),
                (5, 2.0),
                (11, -2.0),
                (28, 2.0),
            ] {
                sm.set_param(PARAM_BAND_0 + band, gain);
            }
            for (id, value) in [
                (PARAM_SUBSONIC_ENABLED, 1.0),
                (PARAM_CROSSOVER_ENABLED, 1.0),
                (PARAM_PEQ_BASE + 1, 45.0),
                (PARAM_PEQ_BASE + 2, 5.0),
                (PARAM_PEQ_BASE + 3, -6.0),
                (PARAM_LIMIT_THRESHOLD, 0.0),
                (PARAM_LIMIT_CEILING, 0.0),
            ] {
                sm.set_param(id, value);
            }

            let mut buf: Vec<f32> = (0..sample_rate as usize)
                .flat_map(|i| {
                    let t = i as f64 / sample_rate as f64;
                    let v = 0.35 * (2.0 * std::f64::consts::PI * 1_000.0 * t).sin();
                    [v as f32; 2]
                })
                .collect();
            play(&mut sm, &mut buf);

            let left = residual_db(&buf, 1_000.0, sample_rate as f64);
            assert!(left < -120.0, "{sample_rate} Hz: residual at {left:.1} dB");
        }
    }

    /// The fourth difference all but removes a 100 Hz tone, a click stands out of it.
    #[test]
    fn settings_move_without_a_click() {
        let cases: [(&str, &[(u32, f32)], &[(u32, f32)]); 7] = [
            (
                "crossover frequency",
                &[(PARAM_CROSSOVER_ENABLED, 1.0)],
                &[(PARAM_CROSSOVER_FREQ, 110.0)],
            ),
            ("crossover on", &[], &[(PARAM_CROSSOVER_ENABLED, 1.0)]),
            (
                "crossover off",
                &[(PARAM_CROSSOVER_ENABLED, 1.0)],
                &[(PARAM_CROSSOVER_ENABLED, 0.0)],
            ),
            (
                "gains",
                &[],
                &[(PARAM_OUT_GAIN_L, 3.0), (PARAM_OUT_GAIN_L + 1, 3.0)],
            ),
            (
                "sub delay",
                &[(PARAM_DELAY_SUB, 1.0)],
                &[(PARAM_DELAY_SUB, 4.0)],
            ),
            (
                "sub polarity",
                &[(PARAM_CROSSOVER_ENABLED, 1.0)],
                &[(PARAM_INVERT_SUB, 1.0)],
            ),
            (
                "compressor",
                &[(PARAM_COMP_THRESHOLD, 0.1)],
                &[(PARAM_COMP_ENABLED, 1.0)],
            ),
        ];

        for (name, before, change) in cases {
            let mut sm = SmartMaster::new(SR);
            for &(id, value) in before {
                sm.set_param(id, value);
            }
            let mut buf = stereo_tone(100.0, 0.25, 48_000);
            let (first, rest) = buf.split_at_mut(24_576 * 2);
            play(&mut sm, first);
            for &(id, value) in change {
                sm.set_param(id, value);
            }
            play(&mut sm, rest);

            let left: Vec<f64> = buf.chunks(2).map(|f| f[0] as f64).collect();
            let click = left[12_000..].windows(5).fold(0.0f64, |m, w| {
                m.max((w[0] - 4.0 * w[1] + 6.0 * w[2] - 4.0 * w[3] + w[4]).abs())
            });
            let click = 20.0 * click.log10();
            assert!(click < -50.0, "{name} clicks at {click:.1} dB");
        }
    }

    #[test]
    fn left_right_gains_work_without_the_crossover() {
        let mut sm = SmartMaster::new(SR);
        sm.set_param(PARAM_OUT_GAIN_L + 1, -6.0);
        assert_eq!(
            sm.latency_samples(),
            240,
            "a gain must not pull the split in"
        );

        let mut buf = stereo_tone(60.0, 0.2, 24_000);
        play(&mut sm, &mut buf);
        let want = db_to_lin(-6.0);
        for f in buf[24_000..].chunks(2) {
            assert!((f[1] - f[0] * want).abs() < 1.0e-6);
        }
    }

    /// The EQ used to clip at 1.5 in the middle of the chain, long before any limiter.
    #[test]
    fn a_boost_past_full_scale_reaches_the_limiter_unclipped() {
        let mut sm = SmartMaster::new(SR);
        sm.set_param(PARAM_BAND_0 + 17, 9.0);
        sm.set_param(PARAM_LIMIT_THRESHOLD, -3.0);
        let mut buf = stereo_tone(1_000.0, 0.9, 48_000);
        play(&mut sm, &mut buf);

        let left = residual_db(&buf, 1_000.0, SR as f64);
        assert!(left < -60.0, "distorts at {left:.1} dB");
    }
}
