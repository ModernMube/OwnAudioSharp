//! Linkwitz-Riley 4th-order crossover: every channel is split into a low (sub) and a high
//! (L/R) band, each two cascaded Butterworth biquads. The two bands sum back flat.
//!
//! A new frequency fades in. The incoming filters run along silently until they have settled,
//! then take over, so the split can be tuned by ear while the music plays.

use super::biquad::{Coeffs, State};

/// Channels the filter state is kept for (stereo mastering chain).
const CHANNELS: usize = 2;

const BUTTERWORTH_Q: f32 = std::f32::consts::FRAC_1_SQRT_2;

/// How long the incoming filters listen before they are heard, and how long the fade takes.
const SETTLE_MS: f32 = 40.0;
const FADE_MS: f32 = 20.0;

/// The filters of one split frequency.
#[derive(Clone, Copy)]
struct Split {
    frequency: f32,
    lp: Coeffs,
    hp: Coeffs,
    /// `[channel][stage]`
    lp_state: [[State; 2]; CHANNELS],
    hp_state: [[State; 2]; CHANNELS],
}

impl Split {
    fn new(sample_rate: f32, frequency: f32) -> Self {
        Self {
            frequency,
            lp: Coeffs::lowpass(sample_rate, frequency, BUTTERWORTH_Q),
            hp: Coeffs::highpass(sample_rate, frequency, BUTTERWORTH_Q),
            lp_state: Default::default(),
            hp_state: Default::default(),
        }
    }

    /// `(low, high)` for one sample.
    #[inline]
    fn tick(&mut self, x: f32, channel: usize) -> (f32, f32) {
        let x = x as f64;
        let [lp1, lp2] = &mut self.lp_state[channel];
        let [hp1, hp2] = &mut self.hp_state[channel];

        let low = lp2.tick(&self.lp, lp1.tick(&self.lp, x));
        let high = hp2.tick(&self.hp, hp1.tick(&self.hp, x));
        (low as f32, high as f32)
    }
}

/// Linkwitz-Riley crossover that can be retuned while it plays.
pub struct Crossover {
    sample_rate: f32,
    /// What was asked for last. `current` gets there one fade later.
    frequency: f32,
    current: Split,
    next: Split,
    /// Frames into the hand-over from `current` to `next`, `None` while there isn't one.
    handover: Option<usize>,
    settle: usize,
    fade: usize,
    started: bool,
}

impl Crossover {
    /// Creates a crossover at `frequency` Hz for the given sample rate.
    pub fn new(sample_rate: f32, frequency: f32) -> Self {
        let sample_rate = if sample_rate > 0.0 {
            sample_rate
        } else {
            44_100.0
        };
        let split = Split::new(sample_rate, frequency.max(1.0));
        Self {
            sample_rate,
            frequency: split.frequency,
            current: split,
            next: split,
            handover: None,
            settle: (SETTLE_MS * 0.001 * sample_rate) as usize,
            fade: ((FADE_MS * 0.001 * sample_rate) as usize).max(1),
            started: false,
        }
    }

    /// Takes effect at once before the first block, fades in after it.
    pub fn set_frequency(&mut self, frequency: f32) {
        self.frequency = frequency.max(1.0);
        if !self.started {
            self.current = Split::new(self.sample_rate, self.frequency);
        }
    }

    /// Splits a stereo block: the highs stay in `left` / `right`, the lows go to `low_l` / `low_r`.
    pub fn process(
        &mut self,
        left: &mut [f32],
        right: &mut [f32],
        low_l: &mut [f32],
        low_r: &mut [f32],
    ) {
        self.started = true;

        let highs = left.iter_mut().zip(right.iter_mut());
        let lows = low_l.iter_mut().zip(low_r.iter_mut());
        for ((hl, hr), (ll, lr)) in highs.zip(lows) {
            // A knob that is still being turned waits for the running fade to finish.
            if self.handover.is_none() && (self.frequency - self.current.frequency).abs() > 0.01 {
                self.next = Split::new(self.sample_rate, self.frequency);
                self.handover = Some(0);
            }

            let (in_l, in_r) = (*hl, *hr);
            (*ll, *hl) = self.current.tick(in_l, 0);
            (*lr, *hr) = self.current.tick(in_r, 1);

            if let Some(at) = self.handover {
                let t = at.saturating_sub(self.settle) as f32 / self.fade as f32;
                let (low, high) = self.next.tick(in_l, 0);
                *ll += (low - *ll) * t;
                *hl += (high - *hl) * t;
                let (low, high) = self.next.tick(in_r, 1);
                *lr += (low - *lr) * t;
                *hr += (high - *hr) * t;

                self.handover = Some(at + 1);
                if at + 1 >= self.settle + self.fade {
                    self.current = self.next;
                    self.handover = None;
                }
            }
        }
    }

    /// Clears the filter state, and lands on the last frequency asked for.
    pub fn reset(&mut self) {
        self.current = Split::new(self.sample_rate, self.frequency);
        self.handover = None;
        self.started = false;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn rms(buf: &[f32]) -> f32 {
        (buf.iter().map(|s| s * s).sum::<f32>() / buf.len() as f32).sqrt()
    }

    fn tone(freq: f32, frames: usize) -> Vec<f32> {
        (0..frames)
            .map(|i| (2.0 * std::f32::consts::PI * freq * i as f32 / 48_000.0).sin())
            .collect()
    }

    /// The same signal on both channels, `(high, low)` of the left one back.
    fn split(x: &mut Crossover, input: &[f32]) -> (Vec<f32>, Vec<f32>) {
        let mut l = input.to_vec();
        let mut r = input.to_vec();
        let mut low_l = vec![0.0; input.len()];
        let mut low_r = vec![0.0; input.len()];
        x.process(&mut l, &mut r, &mut low_l, &mut low_r);
        assert_eq!(l, r);
        assert_eq!(low_l, low_r);
        (l, low_l)
    }

    #[test]
    fn each_band_gets_its_own_tones() {
        for (freq, low_wins) in [(50.0, true), (2_000.0, false)] {
            let mut x = Crossover::new(48_000.0, 200.0);
            let (high, low) = split(&mut x, &tone(freq, 4_096));
            let (high, low) = (rms(&high[2_048..]), rms(&low[2_048..]));
            assert_eq!(low > high, low_wins, "{freq} Hz: low {low}, high {high}");
        }
    }

    #[test]
    fn the_bands_sum_back_flat() {
        for freq in [30.0, 60.0, 80.0, 110.0, 400.0] {
            let mut x = Crossover::new(48_000.0, 80.0);
            let input = tone(freq, 48_000);
            let (high, low) = split(&mut x, &input);
            let sum: Vec<f32> = high.iter().zip(&low).map(|(h, l)| h + l).collect();
            let db = 20.0 * (rms(&sum[24_000..]) / rms(&input[24_000..])).log10();
            assert!(db.abs() < 0.02, "{freq} Hz sums to {db} dB");
        }
    }

    #[test]
    fn a_new_frequency_fades_in_without_a_step() {
        let input = tone(100.0, 48_000);
        let mut x = Crossover::new(48_000.0, 80.0);
        let (mut high, _) = split(&mut x, &input[..24_000]);
        x.set_frequency(140.0);
        high.extend(split(&mut x, &input[24_000..]).0);

        let step = high[4_800..]
            .windows(2)
            .fold(0.0f32, |m, w| m.max((w[1] - w[0]).abs()));
        assert!(step < 0.015, "jumped by {step}");

        let (settled, _) = split(&mut Crossover::new(48_000.0, 140.0), &input);
        let (got, want) = (rms(&high[43_200..]), rms(&settled[43_200..]));
        assert!((got - want).abs() < 1.0e-3, "landed on {got}, want {want}");
    }

    #[test]
    fn reset_clears_state() {
        let mut x = Crossover::new(48_000.0, 120.0);
        let input = tone(80.0, 512);
        let first = split(&mut x, &input);
        x.reset();
        assert_eq!(first, split(&mut x, &input));
    }
}
