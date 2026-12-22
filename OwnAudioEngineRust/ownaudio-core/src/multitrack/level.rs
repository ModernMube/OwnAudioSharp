//! The gain, pan and metering step a track and the master bus have in common.

use crate::smoothing::SmoothedParam;

/// Closer than this a ramp counts as arrived.
const SETTLE_EPS: f32 = 1.0e-6;

/// Left and right gain for a pan position in `[-1.0, +1.0]`. Equal power, scaled so the center
/// is `(1.0, 1.0)` and an un-panned track goes through as it is; hard left is `(√2, 0)`.
#[inline]
pub(crate) fn equal_power_pan(p: f32) -> (f32, f32) {
    let angle = (p.clamp(-1.0, 1.0) + 1.0) * std::f32::consts::FRAC_PI_4;
    (
        std::f32::consts::SQRT_2 * angle.cos(),
        std::f32::consts::SQRT_2 * angle.sin(),
    )
}

/// What a single frame gets multiplied by.
#[derive(Clone, Copy)]
pub(crate) struct FrameLevel {
    pub(crate) gain: f32,
    left: f32,
    right: f32,
}

impl FrameLevel {
    pub(crate) const UNITY: Self = Self {
        gain: 1.0,
        left: 1.0,
        right: 1.0,
    };

    /// Pan weight of a channel. Only the first two have a side, the rest carry gain alone.
    #[inline]
    pub(crate) fn pan(&self, channel: usize) -> f32 {
        match channel {
            0 => self.left,
            1 => self.right,
            _ => 1.0,
        }
    }
}

/// Gain and pan sliding toward whatever was asked for last, so neither zips nor clicks.
pub(crate) struct LevelRamp {
    gain: SmoothedParam,
    pan: SmoothedParam,
}

impl LevelRamp {
    pub(crate) fn new(gain: f32, pan: f32, sample_rate: f32, time_ms: f32) -> Self {
        Self {
            gain: SmoothedParam::new(gain, sample_rate, time_ms),
            pan: SmoothedParam::new(pan, sample_rate, time_ms),
        }
    }

    pub(crate) fn set_target(&mut self, gain: f32, pan: f32) {
        self.gain.set_target(gain);
        self.pan.set_target(pan);
    }

    /// Straight there, no slide.
    pub(crate) fn snap(&mut self, gain: f32, pan: f32) {
        self.gain.snap(gain);
        self.pan.snap(pan);
    }

    /// Resting at unity and center: the samples can go through untouched.
    pub(crate) fn is_neutral(&self) -> bool {
        self.gain.is_settled(SETTLE_EPS)
            && (self.gain.target() - 1.0).abs() <= SETTLE_EPS
            && self.pan.is_settled(SETTLE_EPS)
            && self.pan.target().abs() <= SETTLE_EPS
    }

    /// Hands out the level of one frame after the other. The trig runs per frame only while the
    /// pan is moving.
    #[inline]
    pub(crate) fn frames(&mut self) -> impl FnMut() -> FrameLevel + '_ {
        let neutral = self.is_neutral();
        let resting = self
            .pan
            .is_settled(SETTLE_EPS)
            .then(|| equal_power_pan(self.pan.current()));

        move || {
            if neutral {
                return FrameLevel::UNITY;
            }
            let gain = self.gain.advance();
            let pan = self.pan.advance();
            let (left, right) = resting.unwrap_or_else(|| equal_power_pan(pan));
            FrameLevel { gain, left, right }
        }
    }
}

/// Left and right peak of a block, off channels 0 and 1.
#[derive(Clone, Copy, Default)]
pub(crate) struct Peaks {
    pub(crate) left: f32,
    pub(crate) right: f32,
}

impl Peaks {
    /// Takes in a frame at the level it is heard at.
    #[inline]
    pub(crate) fn add(&mut self, frame: &[f32], level: FrameLevel) {
        self.left = self.left.max((frame[0] * level.gain * level.left).abs());
        if let Some(s) = frame.get(1) {
            self.right = self.right.max((s * level.gain * level.right).abs());
        }
    }

    /// One channel shows on both meters.
    pub(crate) fn mono(self) -> Self {
        Self {
            right: self.left,
            ..self
        }
    }
}
