//! Real-time pitch shifter (semitone-accurate).
//!
//! Thin wrapper over [`ownaudio_soundtouch::SoundTouchProcessor`], mirroring the
//! managed `OwnaudioNET.Processing.SoundTouchProcessor` wrapper: it applies the
//! same mandatory settings (quick-seek **off**, anti-alias filter **on**) and
//! drives pitch via semitones while leaving tempo unchanged.
//!
//! ## Block-based adaptation
//!
//! SoundTouch is a latency-introducing FIFO: feeding `N` frames does not yield
//! `N` frames immediately.  The [`Effect`] contract, however, is block-in-place
//! (`N` in → `N` in the same buffer).  This wrapper bridges the two by relying
//! on SoundTouch's own internal output buffering: each block it pushes the dry
//! input, then pulls up to one block of processed output.  Because pure pitch
//! shifting has an input/output ratio of exactly 1.0, the internal buffer stays
//! bounded near the latency and the pull rate matches the push rate in steady
//! state — so after warm-up `process` neither allocates nor drifts.
//!
//! How early the first output shows up depends on the pitch and the block size, so
//! pulling it as soon as it is there would land the wet anywhere from 3 to 33 ms ahead
//! of the reported latency, with nothing in reserve for SoundTouch's bursts.  We hold it
//! back until it is exactly as late as we said, see `pull_wet`.
//!
//! ## Latency reporting and dry alignment (A.5 / A.6)
//!
//! The WSOLA pipeline delays the wet signal by a fixed number of frames.  The
//! effect reports that latency through [`Effect::latency_samples`] so the mixer's
//! plugin delay compensation keeps a pitched track aligned with the others.  The
//! reported latency is a *constant* (computed once from the sample rate at unity
//! pitch), because the [`Effect`] contract requires the value to stay fixed while
//! the effect is in a chain — including while bypassed.  To make that constant
//! truthful in every state, the output is **always** delayed by the same number
//! of frames through a dry look-behind line: an active pitch shift blends the
//! latency-aligned dry with the wet (so `mix < 1` no longer comb-filters two
//! time-misaligned copies), while a bypassed or unity-pitch effect passes the dry
//! signal through the same delay.  A short equal-power-free linear crossfade
//! covers the active↔bypass transition so toggling pitch on or off does not click.
//!
//! SoundTouch keeps running until that crossfade is over, then rests. It is emptied before
//! it starts again, so coming back never replays what was in its FIFO, and the delayed dry
//! stays on until the FIFO has filled up.
//!
//! Going from a shift down to a shift up (or back) turns the SoundTouch pipeline around, and
//! the stage that has to go first comes up empty. There is no dry to hide that behind, so we
//! start it over on the input we still have and crossfade from what the old pitch left us.

use super::{Effect, EffectType, PARAM_ENABLED, PARAM_MIX};
use ownaudio_soundtouch::{SettingId, SoundTouchProcessor};
use std::any::Any;

/// Parameter ID 2 — pitch shift in semitones (-12.0 … +12.0).
pub const PARAM_SEMITONES: u32 = 2;

/// Below this absolute semitone amount the effect is a transparent (but still
/// latency-delayed) bypass, avoiding the cost of running SoundTouch at unity.
const BYPASS_THRESHOLD: f32 = 0.01;

/// Conservative up-front scratch capacity, in samples, matching the mixer's
/// default block convention (a 4096-frame stereo callback).  Pre-sizing here
/// keeps the very first `process` call allocation-free on the audio thread; a
/// larger-than-anticipated block grows it once (amortised, never in steady
/// state).
const PREALLOC_SCRATCH: usize = 4096 * 2;

/// Duration of the active↔bypass crossfade, in seconds.
const CROSSFADE_SECONDS: f32 = 0.01;

/// Input kept on top of the latency, in seconds. An octave up starts from 33 ms further back.
const HISTORY_MARGIN: f32 = 0.04;

/// Drift of the wet we put up with, in seconds. Way under what WSOLA wanders on its own.
const ALIGN_TOLERANCE: f32 = 0.001;

/// A pitch change moves the wet a bit, SoundTouch gets it back by running up to this much
/// faster or slower for a while.
const ALIGN_MAX_NUDGE: f64 = 0.05;

/// Where the SoundTouch FIFO stands.
#[derive(Clone, Copy, PartialEq)]
enum WetState {
    /// Nothing goes in while we are bypassed. What it holds is stale.
    Idle,
    /// Input goes in, but the output is not due yet.
    Filling,
    Flowing,
}

/// Real-time pitch shift effect backed by the WSOLA SoundTouch pipeline.
pub struct PitchShift {
    enabled: bool,
    mix: f32,
    semitones: f32,
    sample_rate: f32,
    /// Channel count the processor is currently configured for (0 = none yet).
    channels: u16,
    processor: Option<SoundTouchProcessor>,
    wet_state: WetState,
    /// Reusable wet-signal scratch, pre-sized to [`PREALLOC_SCRATCH`] and grown
    /// at most once should a larger block ever arrive.
    scratch: Vec<f32>,

    /// Fixed reported latency in frames, computed once from the sample rate.
    latency_frames: usize,
    /// The last `history_frames` of input, interleaved, laid out when the channel count is
    /// first known. The dry is read from here, and so is what a new start needs.
    history: Vec<f32>,
    history_frames: usize,
    /// Frame write cursor into `history`, the oldest one it has.
    history_write: usize,
    /// Pitch the processor runs at, `semitones` is where it should go.
    applied: f32,
    /// What the old pitch had left when the pipeline turned around, faded out over the new one.
    tail: Vec<f32>,
    /// Frames in `tail`, and how many of them are played.
    tail_frames: usize,
    tail_read: usize,
    /// Current wet/bypass crossfade position (1.0 = fully wet, 0.0 = bypass). Starts out
    /// wet: there is no dry to hold on to yet, and it would be heard unshifted.
    wet_fade: f32,
    /// Per-frame crossfade increment.
    fade_inc: f32,
}

impl PitchShift {
    /// Creates a new [`PitchShift`] with no shift (0 semitones), fully wet.
    pub fn new(sample_rate: f32) -> Self {
        let latency_frames = Self::compute_latency(sample_rate);
        let fade_inc = if sample_rate > 0.0 {
            (1.0 / (CROSSFADE_SECONDS * sample_rate)).clamp(1.0e-4, 1.0)
        } else {
            1.0
        };
        Self {
            enabled: true,
            mix: 1.0,
            semitones: 0.0,
            sample_rate,
            channels: 0,
            processor: None,
            wet_state: WetState::Idle,
            scratch: vec![0.0; PREALLOC_SCRATCH],
            latency_frames,
            history: Vec::new(),
            history_frames: latency_frames + (HISTORY_MARGIN * sample_rate.max(0.0)) as usize,
            history_write: 0,
            applied: 0.0,
            tail: Vec::new(),
            tail_frames: 0,
            tail_read: 0,
            wet_fade: 1.0,
            fade_inc,
        }
    }

    /// Measures the SoundTouch pipeline's initial latency (frames) at unity pitch
    /// for `sample_rate`.  The value depends only on the sample rate and the fixed
    /// sequence/seek/overlap settings, so it is a stable constant for the effect's
    /// lifetime; returns 0 when the sample rate is invalid.
    fn compute_latency(sample_rate: f32) -> usize {
        if sample_rate <= 0.0 {
            return 0;
        }
        let mut proc = SoundTouchProcessor::new();
        if proc.set_sample_rate(sample_rate as u32).is_err() {
            return 0;
        }
        if proc.set_channels(2).is_err() {
            return 0;
        }
        proc.set_setting(SettingId::UseQuickSeek, 0);
        proc.set_setting(SettingId::UseAntiAliasFilter, 1);
        proc.set_pitch_semitones(0.0);
        proc.get_setting(SettingId::InitialLatency).max(0) as usize
    }

    /// Builds the SoundTouch processor and the dry look-behind line for the given channel
    /// count, or re-lays the ones we have when only the width changed.  Returns `false` if it
    /// could not be configured (invalid sample rate / channel count), in which case the effect
    /// bypasses.
    fn ensure_configured(&mut self, channels: u16) -> bool {
        if self.processor.is_some() && self.channels == channels {
            return true;
        }
        if channels as usize > ownaudio_soundtouch::MAX_CHANNELS {
            return false;
        }

        let mut proc = match self.processor.take() {
            Some(proc) => proc,
            None => {
                let mut proc = SoundTouchProcessor::new();
                if proc.set_sample_rate(self.sample_rate as u32).is_err() {
                    return false;
                }
                // Mandatory settings, identical to the managed wrapper.
                proc.set_setting(SettingId::UseQuickSeek, 0);
                proc.set_setting(SettingId::UseAntiAliasFilter, 1);
                proc.set_pitch_semitones(self.semitones as f64);
                self.applied = self.semitones;
                proc
            }
        };
        if proc.set_channels(channels as usize).is_err() {
            return false;
        }

        self.channels = channels;
        self.processor = Some(proc);
        self.wet_state = WetState::Idle;
        self.wet_fade = 1.0;

        // Lay the history out for the new width; the reported latency itself is
        // channel-independent.
        self.history.clear();
        self.history
            .resize(self.history_frames * channels as usize, 0.0);
        self.history_write = 0;
        let fade = (CROSSFADE_SECONDS * self.sample_rate) as usize;
        self.tail.resize(fade * channels as usize, 0.0);
        self.tail_frames = 0;
        self.tail_read = 0;
        true
    }

    /// Runs one block through SoundTouch into `scratch` and returns the frame the wet is good
    /// from, `frames` if there is none of it yet. Everything before that is silence.
    /// `active` is false for the last few, while it is fading out.
    fn pull_wet(&mut self, input: &[f32], frames: usize, ch: usize, active: bool) -> usize {
        let Some(proc) = self.processor.as_mut() else {
            return frames;
        };
        // On the way out the pitch stays what it was, the dry takes over anyway.
        let mut turns = false;
        if active && self.applied != self.semitones {
            turns = self.wet_state == WetState::Flowing
                && (self.applied > 0.0) != (self.semitones > 0.0);
            if !turns {
                proc.set_pitch_semitones(self.semitones as f64);
                self.applied = self.semitones;
            }
        }
        if self.wet_state == WetState::Idle {
            proc.set_tempo(1.0);
            proc.clear();
            self.wet_state = WetState::Filling;
            self.tail_read = self.tail_frames;
        }
        let _ = proc.put_samples(input, frames);
        // One at a time: with a crossfade still on, the old pitch stays until it's through.
        if turns && self.tail_read == self.tail_frames {
            self.turn_around(input, frames, ch);
        }
        let Some(proc) = self.processor.as_mut() else {
            return frames;
        };

        // Frames we can take and still be as late as we said. One block, once it flows.
        let due = proc.average_latency() - self.latency_frames as f64;
        let mut from = 0;

        if self.wet_state == WetState::Filling {
            let ready = due.round().max(0.0) as usize;
            if ready == 0 || proc.available_samples() < ready {
                self.scratch[..input.len()].fill(0.0);
                return frames;
            }
            proc.receive_samples_discard(ready.saturating_sub(frames));
            from = frames.saturating_sub(ready);
            self.wet_state = WetState::Flowing;
        } else {
            let late = due - frames as f64;
            let nudge = if late.abs() > (ALIGN_TOLERANCE * self.sample_rate) as f64 {
                (late / (0.2 * self.sample_rate as f64)).clamp(-ALIGN_MAX_NUDGE, ALIGN_MAX_NUDGE)
            } else {
                0.0
            };
            proc.set_tempo(1.0 + nudge);
        }

        let wet = &mut self.scratch[..input.len()];
        wet[..from * ch].fill(0.0);
        let got = proc.receive_samples(&mut wet[from * ch..], frames - from);
        wet[(from + got) * ch..].fill(0.0);

        let left = self.tail_read..self.tail_frames;
        for (new, i) in wet[from * ch..].chunks_exact_mut(ch).zip(left) {
            let gain = (i + 1) as f32 / (self.tail_frames + 1) as f32;
            for (new, old) in new.iter_mut().zip(&self.tail[i * ch..]) {
                *new = old + (*new - old) * gain;
            }
            self.tail_read += 1;
        }
        from
    }

    /// Starts the processor over at the new pitch, on as much of the past as it takes to be
    /// right where the old one was. `input` is the current block, it's in the old one already.
    fn turn_around(&mut self, input: &[f32], frames: usize, ch: usize) {
        let Some(proc) = self.processor.as_mut() else {
            return;
        };
        let fade = self.tail.len() / ch;
        self.tail_frames = proc.receive_samples(&mut self.tail, fade);
        self.tail_read = 0;

        proc.set_tempo(1.0);
        proc.set_pitch_semitones(self.semitones as f64);
        self.applied = self.semitones;
        proc.clear();

        let latency = self.latency_frames as f64;
        let back = (latency - proc.average_latency()).round().max(0.0) as usize;
        let back = back.min(self.history_frames);
        let from = (self.history_write + self.history_frames - back) % self.history_frames;
        let first = back.min(self.history_frames - from);
        let _ = proc.put_samples(&self.history[from * ch..], first);
        let _ = proc.put_samples(&self.history, back - first);
        let _ = proc.put_samples(input, frames);

        let due = (proc.average_latency() - latency).round().max(0.0) as usize;
        proc.receive_samples_discard(due.saturating_sub(frames));
    }
}

impl Effect for PitchShift {
    fn effect_type(&self) -> EffectType {
        EffectType::PitchShift
    }

    fn prepare(&mut self, channels: u16, max_samples: usize) {
        if channels == 0 || !self.ensure_configured(channels) {
            return;
        }
        if let Some(proc) = self.processor.as_mut() {
            proc.reserve(max_samples / channels as usize);
        }
        if self.scratch.len() < max_samples {
            self.scratch.resize(max_samples, 0.0);
        }
    }

    fn take_buffers(&mut self, spare: &mut dyn Any) {
        let Some(spare) = spare.downcast_mut::<Self>() else {
            return;
        };
        if spare.sample_rate != self.sample_rate {
            return;
        }
        std::mem::swap(&mut self.processor, &mut spare.processor);
        std::mem::swap(&mut self.scratch, &mut spare.scratch);
        std::mem::swap(&mut self.history, &mut spare.history);
        std::mem::swap(&mut self.tail, &mut spare.tail);
        self.channels = spare.channels;
        if let Some(proc) = self.processor.as_mut() {
            proc.set_pitch_semitones(self.semitones as f64);
            self.applied = self.semitones;
        }
        self.wet_state = WetState::Idle;
        self.wet_fade = 1.0;
        self.history_write = 0;
        self.tail_frames = 0;
        self.tail_read = 0;
    }

    fn process(&mut self, buffer: &mut [f32], channels: u16) {
        if channels == 0 {
            return;
        }
        if !self.ensure_configured(channels) {
            return;
        }

        let ch = channels as usize;
        let frames = buffer.len() / ch;
        if frames == 0 {
            return;
        }

        let active = self.enabled && self.semitones.abs() >= BYPASS_THRESHOLD;

        // 1. Produce the wet block. Switched off, it has to last until the crossfade is
        //    through with it.
        let running = active || (self.wet_state == WetState::Flowing && self.wet_fade > 0.0);
        let mut wet_from = frames;
        if running {
            if self.scratch.len() < buffer.len() {
                self.scratch.resize(buffer.len(), 0.0);
            }
            wet_from = self.pull_wet(buffer, frames, ch, active);
        } else {
            self.wet_state = WetState::Idle;
        }

        // 2. Without a latency line (invalid sample rate) fall back to the legacy
        //    in-place blend — there is no delay to honour.
        if self.latency_frames == 0 || self.history.is_empty() {
            if active {
                if self.mix >= 0.999 {
                    buffer.copy_from_slice(&self.scratch[..buffer.len()]);
                } else {
                    let wet = self.mix;
                    let dry = 1.0 - wet;
                    for (b, &w) in buffer.iter_mut().zip(self.scratch.iter()) {
                        *b = (*b * dry) + (w * wet);
                    }
                }
            }
            return;
        }

        // 3. Delay every channel by the reported latency and crossfade between the
        //    bypass path (delayed dry) and the active path (wet blended with the
        //    latency-aligned dry).
        let cap = self.history_frames;
        let mix = self.mix;
        let inc = self.fade_inc;
        let mut wr = self.history_write;
        let mut rd = (wr + cap - self.latency_frames) % cap;
        let mut fade = self.wet_fade;

        for f in 0..frames {
            // Not due yet: whatever was playing stays.
            if !active {
                fade = (fade - inc).max(0.0);
            } else if f >= wet_from {
                fade = (fade + inc).min(1.0);
            }

            for c in 0..ch {
                let idx = f * ch + c;
                let input = buffer[idx];

                let delayed = self.history[rd * ch + c];
                self.history[wr * ch + c] = input;

                let wet = if running { self.scratch[idx] } else { 0.0 };
                let active_out = wet * mix + delayed * (1.0 - mix);
                buffer[idx] = delayed + (active_out - delayed) * fade;
            }

            wr = if wr + 1 == cap { 0 } else { wr + 1 };
            rd = if rd + 1 == cap { 0 } else { rd + 1 };
        }

        self.history_write = wr;
        self.wet_fade = fade;
    }

    fn set_param(&mut self, param_id: u32, value: f32) -> bool {
        match param_id {
            PARAM_ENABLED => {
                self.enabled = value >= 0.5;
                true
            }
            PARAM_MIX => {
                self.mix = value.clamp(0.0, 1.0);
                true
            }
            PARAM_SEMITONES => {
                self.semitones = value.clamp(-12.0, 12.0);
                true
            }
            _ => false,
        }
    }

    fn get_param(&self, param_id: u32) -> Option<f32> {
        match param_id {
            PARAM_ENABLED => Some(if self.enabled { 1.0 } else { 0.0 }),
            PARAM_MIX => Some(self.mix),
            PARAM_SEMITONES => Some(self.semitones),
            _ => None,
        }
    }

    fn reset(&mut self) {
        self.wet_state = WetState::Idle;
        self.history.fill(0.0);
        self.history_write = 0;
        self.wet_fade = 1.0;
    }

    /// Bypass is ours to do, see the dry line in `process`. If the chain skipped us the
    /// track would jump ahead by the whole WSOLA latency.
    fn is_enabled(&self) -> bool {
        true
    }

    fn set_enabled(&mut self, enabled: bool) {
        self.enabled = enabled;
    }

    fn latency_samples(&self) -> u32 {
        // Constant across the effect's lifetime and independent of the pitch
        // amount or bypass state, because the output is always delayed by this
        // many frames (see the module-level A.5/A.6 note).
        self.latency_frames as u32
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn process_seconds(pitch: &mut PitchShift, channels: u16, seconds: f32, sr: f32) -> Vec<f32> {
        let block = 1024usize;
        let mut phase = 0.0f32;
        let total = (seconds * sr) as usize;
        let mut out = Vec::new();
        let mut produced = 0;
        let mut buf = vec![0.0f32; block * channels as usize];
        while produced < total {
            for f in 0..block {
                let s = (phase).sin() * 0.5;
                phase += 0.05;
                for c in 0..channels as usize {
                    buf[f * channels as usize + c] = s;
                }
            }
            pitch.process(&mut buf, channels);
            out.extend_from_slice(&buf);
            produced += block;
        }
        out
    }

    #[test]
    fn reports_nonzero_constant_latency() {
        let p = PitchShift::new(44100.0);
        let l = p.latency_samples();
        assert!(
            l > 0,
            "SoundTouch pitch shift must report its WSOLA latency"
        );
        // The report is a fixed constant — unaffected by pitch or bypass.
        let mut p2 = PitchShift::new(44100.0);
        p2.set_param(PARAM_SEMITONES, 7.0);
        let mut buf = vec![0.1f32; 4096 * 2];
        p2.process(&mut buf, 2);
        assert_eq!(p2.latency_samples(), l);
        p2.set_param(PARAM_SEMITONES, 0.0);
        p2.process(&mut buf, 2);
        assert_eq!(p2.latency_samples(), l);
    }

    #[test]
    fn zero_semitones_is_pure_latency_delay() {
        // At unity pitch the effect is a transparent bypass, but it still delays
        // the signal by its reported latency so the value it advertises to the
        // plugin delay compensation is truthful.  The delayed output must
        // reproduce the input exactly, shifted by `latency` frames.
        let mut p = PitchShift::new(44100.0);
        let l = p.latency_samples() as usize;
        let ch = 2usize;
        let frames = l + 2048;
        let mut input = vec![0.0f32; frames * ch];
        for f in 0..frames {
            let s = ((f as f32) * 0.05).sin() * 0.5;
            input[f * ch] = s;
            input[f * ch + 1] = s * 0.8;
        }
        let mut buf = input.clone();
        p.process(&mut buf, 2);
        // Output frame n (n >= l) equals input frame n - l.
        for f in l..frames {
            for c in 0..ch {
                let got = buf[f * ch + c];
                let want = input[(f - l) * ch + c];
                assert!(
                    (got - want).abs() < 1.0e-6,
                    "frame {f} ch {c}: {got} != delayed input {want}"
                );
            }
        }
    }

    #[test]
    fn disabled_is_pure_latency_delay() {
        // A disabled effect keeps its constant latency (the contract forbids a
        // bypass toggle from changing the alignment), so it too delays the dry
        // signal rather than passing it through untouched.
        let mut p = PitchShift::new(44100.0);
        p.set_param(PARAM_SEMITONES, 5.0);
        p.set_enabled(false);
        assert!(p.is_enabled(), "the chain has to keep driving the line");
        assert_eq!(p.get_param(PARAM_ENABLED), Some(0.0));
        let l = p.latency_samples() as usize;
        let ch = 2usize;
        let frames = l + 1024;
        let mut input = vec![0.0f32; frames * ch];
        for f in 0..frames {
            let s = ((f as f32) * 0.07).sin() * 0.4;
            input[f * ch] = s;
            input[f * ch + 1] = s;
        }
        let mut buf = input.clone();
        p.process(&mut buf, 2);
        for f in l..frames {
            let got = buf[f * ch];
            let want = input[(f - l) * ch];
            assert!((got - want).abs() < 1.0e-6, "frame {f}: {got} != {want}");
        }
    }

    /// Tone, a stretch of silence while off (or at zero semitones), then back on.
    #[test]
    fn coming_back_does_not_replay_the_old_audio() {
        let park: [fn(&mut PitchShift); 2] = [
            |p| p.set_enabled(false),
            |p| _ = p.set_param(PARAM_SEMITONES, 0.0),
        ];
        for (how, park) in park.iter().enumerate() {
            for semitones in [-12.0, 4.0, 12.0] {
                let mut p = PitchShift::new(48_000.0);
                p.set_param(PARAM_SEMITONES, semitones);
                process_seconds(&mut p, 2, 0.5, 48_000.0);

                park(&mut p);
                let silence = [0.0f32; 1_024];
                for _ in 0..40 {
                    p.process(&mut silence.clone(), 2);
                }

                p.set_enabled(true);
                p.set_param(PARAM_SEMITONES, semitones);
                for _ in 0..40 {
                    let mut buf = silence;
                    p.process(&mut buf, 2);
                    let peak = buf.iter().fold(0.0f32, |m, s| m.max(s.abs()));
                    assert_eq!(peak, 0.0, "way {how}, {semitones} st: old audio came back");
                }
            }
        }
    }

    /// Emptying the FIFO must not trade the leftover for a hole: the dry has to hold the
    /// line until the shifted signal is really there.
    #[test]
    fn coming_back_leaves_no_gap() {
        let mut p = PitchShift::new(48_000.0);
        p.set_param(PARAM_SEMITONES, 4.0);
        p.set_enabled(false);
        process_seconds(&mut p, 2, 0.5, 48_000.0);

        p.set_enabled(true);
        // 256 frames hold two full periods of the tone, a quiet window means a hole.
        let out = process_seconds(&mut p, 2, 0.3, 48_000.0);
        for (i, window) in out.chunks_exact(512).enumerate() {
            let peak = window.iter().fold(0.0f32, |m, s| m.max(s.abs()));
            assert!(peak > 0.2, "hole at frame {}, peak {peak}", i * 256);
        }
        assert_eq!(p.wet_fade, 1.0, "never got back to the shifted signal");
    }

    /// Noise that swells twice a second. The pitch doesn't touch the swell, so comparing its
    /// phase going in and coming out gives the real average delay.
    fn swelling_noise(frames: usize) -> Vec<f32> {
        let mut seed = 1u32;
        (0..frames)
            .map(|i| {
                seed ^= seed << 13;
                seed ^= seed >> 17;
                seed ^= seed << 5;
                let noise = seed as f32 / u32::MAX as f32 - 0.5;
                let swell = 0.5 + 0.5 * (2.0 * std::f32::consts::PI * i as f32 / 24_000.0).sin();
                noise * swell * 0.8
            })
            .collect()
    }

    fn swell_phase(signal: &[f32]) -> f64 {
        let (mut re, mut im) = (0.0, 0.0);
        for (i, &s) in signal.iter().enumerate() {
            let (sin, cos) = (2.0 * std::f64::consts::PI * i as f64 / 24_000.0).sin_cos();
            let energy = s as f64 * s as f64;
            re += energy * cos;
            im += energy * sin;
        }
        im.atan2(re)
    }

    #[test]
    fn shifted_signal_is_as_late_as_reported_and_has_no_holes() {
        let input = swelling_noise(48_000 * 5);
        for semitones in [-12.0, -5.0, -1.0, 1.0, 4.0, 12.0] {
            for block in [512, 4_096] {
                let mut p = PitchShift::new(48_000.0);
                p.set_param(PARAM_SEMITONES, semitones);
                let mut out = input.clone();
                for b in out.chunks_mut(block) {
                    p.process(b, 1);
                }

                // Four whole seconds, past the start.
                let span = 24_000..24_000 * 9;
                let turn = swell_phase(&out[span.clone()]) - swell_phase(&input[span]);
                let turn = turn.rem_euclid(2.0 * std::f64::consts::PI);
                let delay = turn / (2.0 * std::f64::consts::PI) * 24_000.0;
                let off_ms = (delay - p.latency_samples() as f64) / 48.0;
                assert!(
                    off_ms.abs() < 6.0,
                    "{semitones} st, block {block}: wet is off by {off_ms:.1} ms"
                );

                let hole = out[24_000..]
                    .windows(16)
                    .any(|w| w.iter().all(|s| *s == 0.0));
                assert!(!hole, "{semitones} st, block {block}: the wet ran dry");
            }
        }
    }

    /// The tone moves 0.025 a frame at most (0.05 an octave up), anything over that is a click.
    #[test]
    fn switching_off_does_not_click() {
        let off: [fn(&mut PitchShift); 2] = [
            |p| p.set_enabled(false),
            |p| _ = p.set_param(PARAM_SEMITONES, 0.0),
        ];
        for (how, off) in off.iter().enumerate() {
            for semitones in [-7.0, 4.0, 12.0] {
                let mut p = PitchShift::new(48_000.0);
                p.set_param(PARAM_SEMITONES, semitones);
                let mut frame = 0;
                let mut last = 0.0f32;
                for round in 0..80 {
                    if round == 60 {
                        off(&mut p);
                    }
                    let mut buf: Vec<f32> = (frame..frame + 512)
                        .map(|i| (i as f32 * 0.05).sin() * 0.5)
                        .collect();
                    frame += 512;
                    p.process(&mut buf, 1);
                    for &s in buf.iter() {
                        assert!(
                            round < 59 || (s - last).abs() < 0.06,
                            "way {how}, {semitones} st: jumped {last} -> {s}"
                        );
                        last = s;
                    }
                }
            }
        }
    }

    /// Riding the pitch knob must not leave the track somewhere else than it was.
    #[test]
    fn pitch_moves_do_not_push_the_wet_out_of_line() {
        let mut p = PitchShift::new(48_000.0);
        let mut buf = vec![0.0f32; 512];
        for i in 0..400 {
            if i < 100 && i % 10 == 0 {
                p.set_param(PARAM_SEMITONES, if i % 20 == 0 { 3.0 } else { -8.0 });
            }
            p.process(&mut buf, 1);
        }
        let late = p.processor.as_ref().unwrap().average_latency() - p.latency_samples() as f64;
        assert!(late.abs() < 60.0, "still {late:.0} frames off");
    }

    /// Down to up turns the SoundTouch pipeline around. It used to run dry there, 22 ms of
    /// silence from an octave to the other.
    #[test]
    fn turning_the_pitch_around_leaves_no_hole() {
        let noise = swelling_noise(48_000 * 2);
        for (from, to) in [(-2.0, 2.0), (-12.0, 12.0), (12.0, -12.0), (0.1, -7.0)] {
            for block in [64, 480, 4_096] {
                let mut p = PitchShift::new(48_000.0);
                p.set_param(PARAM_SEMITONES, from);
                let mut out = noise.clone();
                let mut late = 0.0f64;
                for (i, b) in out.chunks_mut(block).enumerate() {
                    if i == 49_152 / block {
                        p.set_param(PARAM_SEMITONES, to);
                    }
                    p.process(b, 1);
                    if i > 49_152 / block {
                        let now = p.processor.as_ref().unwrap().average_latency()
                            - p.latency_samples() as f64;
                        late = late.max(now.abs());
                    }
                }
                let hole = out[24_000..]
                    .windows(16)
                    .position(|w| w.iter().all(|s| *s == 0.0));
                assert_eq!(hole, None, "{from} -> {to} st, block {block}");
                assert!(
                    late < 600.0,
                    "{from} -> {to} st, block {block}: {late:.0} off"
                );
            }
        }
    }

    /// Same tone as in `switching_off_does_not_click`, a knob ridden across zero in every block.
    #[test]
    fn turning_the_pitch_around_does_not_click() {
        for depth in [2.0, 12.0] {
            for every in [1, 7, 60] {
                let mut p = PitchShift::new(48_000.0);
                p.set_param(PARAM_SEMITONES, depth);
                let mut last = 0.0f32;
                for round in 0..400usize {
                    if round > 60 && round % every == 0 {
                        let up = (round / every) % 2 == 0;
                        p.set_param(PARAM_SEMITONES, if up { depth } else { -depth });
                    }
                    let mut buf: Vec<f32> = (round * 256..round * 256 + 256)
                        .map(|i| (i as f32 * 0.05).sin() * 0.5)
                        .collect();
                    p.process(&mut buf, 1);
                    for &s in &buf {
                        assert!(
                            round < 59 || (s - last).abs() < 0.06,
                            "{depth} st every {every} blocks: jumped {last} -> {s}"
                        );
                        last = s;
                    }
                }
            }
        }
    }

    #[test]
    fn shifted_output_is_finite_and_nonsilent() {
        let mut p = PitchShift::new(44100.0);
        assert!(p.set_param(PARAM_SEMITONES, 4.0));
        let out = process_seconds(&mut p, 2, 0.5, 44100.0);
        assert!(out.iter().all(|v| v.is_finite()));
        // After the initial latency the shifted signal must carry energy.
        let tail = &out[out.len() / 2..];
        let energy: f64 = tail.iter().map(|&v| (v as f64) * (v as f64)).sum();
        assert!(energy > 1.0, "pitch-shifted output unexpectedly silent");
    }

    #[test]
    fn param_roundtrip() {
        let mut p = PitchShift::new(48000.0);
        assert!(p.set_param(PARAM_SEMITONES, 20.0)); // clamps to 12
        assert_eq!(p.get_param(PARAM_SEMITONES), Some(12.0));
        assert!(p.set_param(PARAM_MIX, 0.4));
        assert_eq!(p.get_param(PARAM_MIX), Some(0.4));
        assert_eq!(p.get_param(99), None);
    }

    #[test]
    fn unknown_param_returns_false() {
        let mut p = PitchShift::new(44100.0);
        assert!(!p.set_param(99, 1.0));
    }
}
