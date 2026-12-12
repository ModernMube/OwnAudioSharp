//! Shared, lock-free stream error state.
//!
//! cpal delivers stream errors (device removed, backend failure, format change)
//! on an internal callback — [`AudioEngine::open_output_stream`] and
//! [`AudioEngine::open_input_stream`] route those into a [`StreamErrorState`]
//! that both the audio side (writer) and the control side (poller) share through
//! an `Arc`. The control thread polls it periodically to raise a device-lost /
//! faulted event, instead of the error vanishing into an `eprintln!`.
//!
//! [`AudioEngine::open_output_stream`]: crate::AudioEngine::open_output_stream
//! [`AudioEngine::open_input_stream`]: crate::AudioEngine::open_input_stream

use std::sync::atomic::{AtomicU32, AtomicU64, Ordering};
use std::time::{Duration, Instant};

/// How long a backend error has to go on before it is a fault.
///
/// ALSA's pulse plugin answers EIO between the open and the first word from the server, a few
/// ms in which cpal asks hundreds of times, and then plays. cpal keeps asking on ALSA, so an
/// error that is there to stay comes again and gets reported. Elsewhere it may come only once
/// and counts right away.
const BACKEND_PATIENCE: Duration = if cfg!(target_os = "linux") {
    Duration::from_millis(500)
} else {
    Duration::ZERO
};

/// Classification of a cpal stream error, published to the control side.
///
/// The numeric values are part of the FFI contract (mirrored by the C# enum),
/// so existing discriminants must stay stable.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(u32)]
pub enum StreamErrorKind {
    /// No error has been observed on this stream.
    None = 0,
    /// The audio device is no longer available (unplugged, disabled, lost on
    /// sleep/wake or a mixer sample-rate change).
    DeviceNotAvailable = 1,
    /// A backend-specific error the platform reported that is not a plain device
    /// removal.
    BackendSpecific = 2,
}

impl StreamErrorKind {
    /// Reconstructs a kind from its raw discriminant, mapping unknown values to
    /// [`StreamErrorKind::BackendSpecific`].
    #[inline]
    pub fn from_u32(raw: u32) -> Self {
        match raw {
            0 => StreamErrorKind::None,
            1 => StreamErrorKind::DeviceNotAvailable,
            _ => StreamErrorKind::BackendSpecific,
        }
    }
}

/// Lock-free error state shared between a stream's cpal error callback and the
/// control thread that polls it.
///
/// Every field is a plain atomic, so the (rare) error callback never blocks and
/// the poll path is wait-free. `count` lets the control side distinguish a fresh
/// error from a previously-seen one even if `kind` repeats.
#[derive(Debug)]
pub struct StreamErrorState {
    /// Most recent [`StreamErrorKind`] discriminant.
    kind: AtomicU32,
    /// Monotonic count of errors reported on this stream since it opened.
    count: AtomicU64,
    /// See [`BACKEND_PATIENCE`].
    patience: Duration,
    /// What the two times below are measured from.
    opened: Instant,
    /// Start of the current run of backend errors in µs, 0 when there is none.
    failing_since: AtomicU64,
    /// The last backend error of that run, in µs.
    last_failure: AtomicU64,
}

impl StreamErrorState {
    /// Creates a clean state with no error recorded.
    pub fn new() -> Self {
        Self::with_patience(BACKEND_PATIENCE)
    }

    fn with_patience(patience: Duration) -> Self {
        Self {
            kind: AtomicU32::new(StreamErrorKind::None as u32),
            count: AtomicU64::new(0),
            patience,
            opened: Instant::now(),
            failing_since: AtomicU64::new(0),
            last_failure: AtomicU64::new(0),
        }
    }

    /// The stream moved a block, whatever the backend complained about is over.
    #[inline]
    pub fn block_done(&self) {
        self.failing_since.store(0, Ordering::Relaxed);
    }

    /// Records a cpal stream error, called from the audio backend's error
    /// callback. Never blocks or allocates.
    ///
    /// Device-loss-class errors (device gone, host gone, stream invalidated by a
    /// route/sample-rate change) collapse to [`StreamErrorKind::DeviceNotAvailable`]
    /// so the control side treats them uniformly as "the stream stopped and must
    /// be reopened"; anything else is reported as
    /// [`StreamErrorKind::BackendSpecific`].
    ///
    /// An xrun is a glitch, not a fault — the stream keeps running — so it is
    /// left out entirely. Since cpal 0.18.2 CoreAudio, AAudio, PipeWire and WASAPI
    /// capture report every one of them, and counting them would raise a fault
    /// per dropout. Returns `false` for those.
    ///
    /// Also `false` for a backend error that may still pass, see [`BACKEND_PATIENCE`].
    pub fn record(&self, err: &cpal::Error) -> bool {
        self.record_at(err, self.opened.elapsed())
    }

    fn record_at(&self, err: &cpal::Error, now: Duration) -> bool {
        let kind = match err.kind() {
            cpal::ErrorKind::Xrun => return false,
            cpal::ErrorKind::DeviceNotAvailable
            | cpal::ErrorKind::HostUnavailable
            | cpal::ErrorKind::StreamInvalidated => StreamErrorKind::DeviceNotAvailable,
            _ if !self.outlasts_patience(now) => return false,
            _ => StreamErrorKind::BackendSpecific,
        };
        self.kind.store(kind as u32, Ordering::Release);
        self.count.fetch_add(1, Ordering::AcqRel);
        true
    }

    /// Whether the backend has been failing for too long now. A lasting failure is told once
    /// per patience, not on every try.
    fn outlasts_patience(&self, now: Duration) -> bool {
        if self.patience.is_zero() {
            return true;
        }

        let now = (now.as_micros() as u64).max(1);
        let patience = self.patience.as_micros() as u64;
        let since = self.failing_since.load(Ordering::Relaxed);
        let last = self.last_failure.swap(now, Ordering::Relaxed);

        // Two errors with silence between them (a paused stream) are not one long failure
        if since == 0 || now.saturating_sub(last) > patience {
            self.failing_since.store(now, Ordering::Relaxed);
            return false;
        }
        if now.saturating_sub(since) < patience {
            return false;
        }
        self.failing_since.store(now, Ordering::Relaxed);
        true
    }

    /// Returns the most recently recorded error kind.
    #[inline]
    pub fn kind(&self) -> StreamErrorKind {
        StreamErrorKind::from_u32(self.kind.load(Ordering::Acquire))
    }

    /// Returns the number of errors reported on this stream so far. A change in
    /// this value between two polls means a new error occurred.
    #[inline]
    pub fn count(&self) -> u64 {
        self.count.load(Ordering::Acquire)
    }
}

impl Default for StreamErrorState {
    fn default() -> Self {
        Self::new()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn xrun_is_not_a_fault() {
        let state = StreamErrorState::new();
        assert!(!state.record(&cpal::Error::new(cpal::ErrorKind::Xrun)));
        assert_eq!(state.kind(), StreamErrorKind::None);
        assert_eq!(state.count(), 0);
    }

    #[test]
    fn device_loss_and_backend_errors_are_counted() {
        let state = StreamErrorState::with_patience(Duration::ZERO);

        assert!(state.record(&cpal::Error::new(cpal::ErrorKind::StreamInvalidated)));
        assert_eq!(state.kind(), StreamErrorKind::DeviceNotAvailable);

        assert!(state.record(&cpal::Error::new(cpal::ErrorKind::BackendError)));
        assert_eq!(state.kind(), StreamErrorKind::BackendSpecific);
        assert_eq!(state.count(), 2);
    }

    const PATIENCE: Duration = Duration::from_millis(500);

    /// One backend error per ms over the given stretch, returns how many were reported.
    fn fail(state: &StreamErrorState, ms: std::ops::Range<u64>) -> usize {
        let err = cpal::Error::new(cpal::ErrorKind::BackendError);
        ms.filter(|&at| state.record_at(&err, Duration::from_millis(at)))
            .count()
    }

    #[test]
    fn errors_while_the_stream_starts_are_no_fault() {
        let state = StreamErrorState::with_patience(PATIENCE);
        assert_eq!(fail(&state, 0..50), 0);
        state.block_done();
        assert_eq!(fail(&state, 400..800), 0, "the block started it over");

        assert_eq!(state.kind(), StreamErrorKind::None);
        assert_eq!(state.count(), 0);
    }

    #[test]
    fn a_backend_that_stays_down_is_a_fault() {
        let state = StreamErrorState::with_patience(PATIENCE);
        assert_eq!(fail(&state, 10..1600), 3, "once per patience");

        assert_eq!(state.kind(), StreamErrorKind::BackendSpecific);
        assert_eq!(state.count(), 3);
    }

    #[test]
    fn errors_far_apart_are_not_one_long_failure() {
        let state = StreamErrorState::with_patience(PATIENCE);
        assert_eq!(fail(&state, 0..5), 0);
        assert_eq!(fail(&state, 60_000..60_005), 0);
        assert_eq!(state.kind(), StreamErrorKind::None);
    }

    #[test]
    fn a_lost_device_never_waits() {
        let state = StreamErrorState::with_patience(PATIENCE);
        assert_eq!(fail(&state, 0..5), 0);
        assert!(state.record(&cpal::Error::new(cpal::ErrorKind::DeviceNotAvailable)));
        assert_eq!(state.kind(), StreamErrorKind::DeviceNotAvailable);
        assert_eq!(state.count(), 1);
    }

    #[test]
    fn only_linux_has_patience() {
        assert_eq!(BACKEND_PATIENCE.is_zero(), !cfg!(target_os = "linux"));
    }
}
