//! Per-channel time-delay and polarity alignment for main L, main R and sub, up to 50 ms.
//!
//! Both can be changed while the music plays: a new delay fades over from the old tap to the
//! new one, a polarity flip glides through zero. The lines are allocated at construction.

use crate::smoothing::{RampedParam, DEFAULT_SMOOTH_MS};

/// Number of aligned channels (L, R, Sub).
const CHANNELS: usize = 3;

const MAX_DELAY_MS: f32 = 50.0;
const FADE_MS: f32 = 10.0;

/// One channel's delay line with the tap it plays from.
struct Line {
    buffer: Vec<f32>,
    write: usize,
    /// Delay heard now, in samples, and the one asked for.
    delay: usize,
    target: usize,
    /// The tap being faded in, with the frames done so far.
    fading: Option<(usize, usize)>,
    polarity: RampedParam,
    started: bool,
}

impl Line {
    fn new(sample_rate: f32) -> Self {
        let len = (sample_rate * MAX_DELAY_MS * 0.001) as usize + 1;
        Self {
            buffer: vec![0.0; len],
            write: 0,
            delay: 0,
            target: 0,
            fading: None,
            polarity: RampedParam::new(1.0, sample_rate, DEFAULT_SMOOTH_MS),
            started: false,
        }
    }

    #[inline]
    fn tap(&self, delay: usize) -> f32 {
        let len = self.buffer.len();
        self.buffer[(self.write + len - delay) % len]
    }

    fn process(&mut self, block: &mut [f32], fade: usize) {
        self.started = true;
        self.polarity.begin_block();

        for sample in block {
            self.buffer[self.write] = *sample;

            if self.fading.is_none() && self.target != self.delay {
                self.fading = Some((self.target, 0));
            }

            let mut out = self.tap(self.delay);
            if let Some((next, done)) = self.fading {
                out += (self.tap(next) - out) * (done as f32 / fade as f32);
                self.fading = Some((next, done + 1));
                if done + 1 >= fade {
                    self.delay = next;
                    self.fading = None;
                }
            }

            *sample = out * self.polarity.advance();
            self.write = (self.write + 1) % self.buffer.len();
        }
    }

    fn reset(&mut self) {
        self.buffer.fill(0.0);
        self.write = 0;
        self.delay = self.target;
        self.fading = None;
        self.polarity.reset(self.polarity.target());
        self.started = false;
    }
}

/// Per-channel time-delay + polarity alignment.
pub struct PhaseAlignment {
    sample_rate: f32,
    fade: usize,
    lines: [Line; CHANNELS],
}

impl PhaseAlignment {
    pub fn new(sample_rate: f32) -> Self {
        let sample_rate = if sample_rate > 0.0 {
            sample_rate
        } else {
            44_100.0
        };
        Self {
            sample_rate,
            fade: ((FADE_MS * 0.001 * sample_rate) as usize).max(1),
            lines: std::array::from_fn(|_| Line::new(sample_rate)),
        }
    }

    /// One channel's delay in milliseconds, to the nearest sample.
    pub fn set_delay_ms(&mut self, channel: usize, delay_ms: f32) {
        if let Some(line) = self.lines.get_mut(channel) {
            let samples = (delay_ms.max(0.0) * self.sample_rate / 1000.0).round() as usize;
            line.target = samples.min(line.buffer.len() - 1);
            if !line.started {
                line.delay = line.target;
            }
        }
    }

    /// Sets one channel's polarity flip.
    pub fn set_invert(&mut self, channel: usize, invert: bool) {
        if let Some(line) = self.lines.get_mut(channel) {
            line.polarity.set(if invert { -1.0 } else { 1.0 });
        }
    }

    /// Applies delay and polarity to one channel's `buffer` in place.
    pub fn process_channel(&mut self, buffer: &mut [f32], channel: usize) {
        if let Some(line) = self.lines.get_mut(channel) {
            line.process(buffer, self.fade);
        }
    }

    /// Clears every channel's delay line.
    pub fn reset(&mut self) {
        self.lines.iter_mut().for_each(Line::reset);
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn zero_delay_no_invert_is_passthrough() {
        let mut p = PhaseAlignment::new(48_000.0);
        let input: Vec<f32> = (0..256).map(|i| (i as f32 * 0.01).sin()).collect();
        let mut buf = input.clone();
        p.process_channel(&mut buf, 0);
        assert_eq!(buf, input);
    }

    #[test]
    fn invert_flips_polarity() {
        let mut p = PhaseAlignment::new(48_000.0);
        p.set_invert(1, true);
        let input: Vec<f32> = (0..128).map(|i| (i as f32 * 0.02).sin()).collect();
        let mut buf = input.clone();
        p.process_channel(&mut buf, 1);
        for (a, b) in buf.iter().zip(input.iter()) {
            assert_eq!(*a, -*b);
        }
    }

    #[test]
    fn delay_shifts_signal() {
        let mut p = PhaseAlignment::new(48_000.0);
        // 1 ms at 48 kHz = 48 samples.
        p.set_delay_ms(0, 1.0);
        let mut buf = vec![0.0f32; 200];
        buf[0] = 1.0; // impulse
        p.process_channel(&mut buf, 0);
        assert_eq!(buf[0], 0.0, "impulse must be delayed away from sample 0");
        assert_eq!(buf[48], 1.0, "impulse should appear 48 samples later");
    }

    #[test]
    fn reset_clears_delay_line() {
        let mut p = PhaseAlignment::new(48_000.0);
        p.set_delay_ms(2, 2.0);
        let mut a = vec![0.5f32; 300];
        p.process_channel(&mut a, 2);
        p.reset();

        let mut b1 = vec![0.5f32; 300];
        p.process_channel(&mut b1, 2);
        p.reset();
        let mut b2 = vec![0.5f32; 300];
        p.process_channel(&mut b2, 2);
        assert_eq!(b1, b2);
    }

    #[test]
    fn a_moved_delay_and_a_flip_do_not_step() {
        let tone = |from: usize| -> Vec<f32> {
            (from..from + 9_600)
                .map(|i| (2.0 * std::f32::consts::PI * 80.0 * i as f32 / 48_000.0).sin())
                .collect()
        };
        let mut p = PhaseAlignment::new(48_000.0);
        let mut out = tone(0);
        p.process_channel(&mut out, 2);
        p.set_delay_ms(2, 3.0);
        p.set_invert(2, true);
        let mut rest = tone(9_600);
        p.process_channel(&mut rest, 2);

        // Settled it has to be exactly the old signal, 144 samples later and upside down.
        let want = tone(9_600 - 144);
        assert!((rest[9_000] + want[9_000]).abs() < 1.0e-5);

        out.extend(rest);
        let step = out
            .windows(2)
            .fold(0.0f32, |m, w| m.max((w[1] - w[0]).abs()));
        assert!(step < 0.03, "jumped by {step}");
    }
}
