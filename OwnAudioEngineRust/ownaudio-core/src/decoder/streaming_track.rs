//! Prefetching streaming track: a background thread decodes ahead into a
//! lock-free ring buffer so the real-time consumer never blocks on I/O.

use std::collections::VecDeque;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::{Arc, OnceLock};
use std::thread::{JoinHandle, Thread};
use std::time::Duration;

use rtrb::{Consumer, Producer, RingBuffer};

use crate::decoder::backend::create_backend;
use crate::decoder::stream_info::AudioStreamInfo;
use crate::decoder::{AudioDecoderBackend, Media};
use crate::error::Result;
use crate::ringbuffer::{ring_buffer, RingBufferReader, RingBufferWriter};

/// Minimum ring-buffer capacity in frames, regardless of the requested size.
const MIN_PREFETCH_FRAMES: usize = 4_096;

/// Number of interleaved samples decoded per prefetch iteration.
const DECODE_CHUNK_SAMPLES: usize = 8_192;

/// Fresh frames after a seek at which the source counts as caught up: enough for a cold stretch
/// stage to fill its first block from (it pulls a few thousand), far less than a full ring. The
/// whole ring (two seconds by default) took 30 tracks a third of a second to decode.
const PRIMED_FRAMES: usize = 8_192;

/// Loop seams the prefetch may have under way, the cold end of a file only a few frames long.
const MAX_WRAPS: usize = 2_048;

/// Longest the prefetch rests between two looks at a full ring. Every open file has its own
/// thread doing this, playing or not, so the half millisecond it used to be cost 32 files half
/// a core. A seek or a dry ring doesn't wait for it, see [`SeekState::wake`].
const MAX_REST: Duration = Duration::from_millis(10);

/// The rest is this fraction of what the ring holds, so a small one is still looked at in time.
const RESTS_PER_RING: f64 = 128.0;

/// How long the prefetch may leave a ring of `frames` alone.
fn rest_for(frames: usize, sample_rate: u32) -> Duration {
    let ring = frames as f64 / sample_rate.max(1) as f64;
    Duration::from_secs_f64(ring / RESTS_PER_RING).min(MAX_REST)
}

/// Shared seek-request state between the control side and the prefetch thread.
///
/// The atomics are grouped into a single allocation so a control-side
/// owner can keep the ability to reposition the stream even after the
/// [`StreamingTrack`] itself has been handed off (for example moved into a
/// mixer track source owned by the audio thread). Obtain a handle with
/// [`StreamingTrack::seek_state`].
pub(crate) struct SeekState {
    /// Set by [`request`](Self::request); consumed (swapped to `false`) by the
    /// prefetch thread when it performs the seek.
    requested: AtomicBool,
    /// `true` from the moment a seek is requested until the prefetch thread has
    /// repositioned the backend; suppresses stale reads in between.
    pending: AtomicBool,
    /// Target output frame for a pending seek.
    frame: AtomicU64,
    /// The prefetch thread, there from the moment the stream is open.
    prefetch: OnceLock<Thread>,
}

impl SeekState {
    /// Creates an idle seek state (no seek requested).
    fn new() -> Self {
        Self {
            requested: AtomicBool::new(false),
            pending: AtomicBool::new(false),
            frame: AtomicU64::new(0),
            prefetch: OnceLock::new(),
        }
    }

    /// Requests a seek to `frame_position` (output frames). Non-blocking — the
    /// prefetch thread performs the actual seek on its next iteration.
    pub(crate) fn request(&self, frame_position: u64) {
        self.frame.store(frame_position, Ordering::Release);
        self.pending.store(true, Ordering::Release);
        self.requested.store(true, Ordering::Release);
        self.wake();
    }

    /// Cuts the prefetch thread's rest short. Never blocks, so the audio thread may call it too,
    /// though it is a syscall when the thread does rest: for a seek or a dry ring, not every block.
    fn wake(&self) {
        if let Some(thread) = self.prefetch.get() {
            thread.unpark();
        }
    }

    /// Returns `true` while a requested seek has not yet been applied by the
    /// prefetch thread.
    #[inline]
    fn is_pending(&self) -> bool {
        self.pending.load(Ordering::Acquire)
    }
}

/// A streaming audio file reader with a dedicated prefetch thread.
///
/// The decoded output is exposed through [`read`](Self::read), which is
/// real-time safe: it only pops from a lock-free SPSC ring buffer and never
/// allocates or blocks.  The prefetch thread is stopped and joined on drop.
pub struct StreamingTrack {
    /// Read side of the ring buffer, consumed by the audio callback.
    reader: RingBufferReader,

    /// Shared seek-request state, driven by [`seek`](Self::seek) and consumed by
    /// the prefetch thread.
    seek: Arc<SeekState>,
    /// Signals the prefetch thread to exit.
    stop_signal: Arc<AtomicBool>,
    /// Set by the prefetch thread once the source is fully decoded.
    eof_reached: Arc<AtomicBool>,
    /// The end came with the loop on, so the file could not start over: Loop coming on changes
    /// nothing then. Only means anything while `eof_reached` is set.
    end_is_final: Arc<AtomicBool>,
    /// Where the last seek's audio begins, in samples ever written to the ring; what lies before
    /// it is stale. Set by the prefetch thread once it has repositioned the backend.
    fresh_from: Arc<AtomicU64>,
    /// Samples ever taken out of the ring, read or dropped.
    taken: u64,
    /// While on, the prefetch goes on with the start of the file after its end.
    looping: Arc<AtomicBool>,
    /// Where a new round of the loop begins, counted as `fresh_from`. [`read`](Self::read) stops
    /// there until [`wrap`](Self::wrap) steps over.
    wraps: Consumer<u64>,
    /// Fresh samples in the ring at which the prefetch counts as caught up: [`PRIMED_FRAMES`],
    /// or as full as the prefetch keeps a smaller ring.
    primed_samples: u64,

    stream_info: AudioStreamInfo,

    /// Prefetch thread handle, joined in [`Drop`].
    prefetch_thread: Option<JoinHandle<()>>,
}

impl StreamingTrack {
    /// Opens `media` (a path or bytes in memory), selects a backend and spawns the
    /// prefetch thread.
    ///
    /// See [`open_streaming`](crate::decoder::open_streaming) for the parameter
    /// semantics.
    pub fn open(
        media: impl Into<Media>,
        target_sample_rate: u32,
        target_channels: u32,
        prefetch_frames: usize,
    ) -> Result<Self> {
        Self::open_looping(
            media.into(),
            target_sample_rate,
            target_channels,
            prefetch_frames,
            Arc::default(),
        )
    }

    /// Same, and the owner of `looping` can have the file start over at its end at any time, with
    /// no gap as long as it says so before the prefetch has run dry.
    pub(crate) fn open_looping(
        media: Media,
        target_sample_rate: u32,
        target_channels: u32,
        prefetch_frames: usize,
        looping: Arc<AtomicBool>,
    ) -> Result<Self> {
        let backend = create_backend(media, target_sample_rate, target_channels)?;
        let stream_info = backend.stream_info();
        let channels = stream_info.channels.max(1) as usize;

        let frames = prefetch_frames.max(MIN_PREFETCH_FRAMES);
        let capacity_samples = frames * channels;

        let (writer, reader) = ring_buffer(capacity_samples);

        let seek = Arc::new(SeekState::new());
        let stop_signal = Arc::new(AtomicBool::new(false));
        let eof_reached = Arc::new(AtomicBool::new(false));
        let end_is_final = Arc::new(AtomicBool::new(false));
        let fresh_from = Arc::new(AtomicU64::new(0));
        let (wraps_tx, wraps) = RingBuffer::new(MAX_WRAPS);

        let prefetch = Prefetch {
            backend,
            writer,
            channels: channels as u64,
            written: 0,
            wraps: wraps_tx,
            ahead: VecDeque::new(),
            last_wrap: None,
            seek: Arc::clone(&seek),
            looping: Arc::clone(&looping),
            stop_signal: Arc::clone(&stop_signal),
            eof_reached: Arc::clone(&eof_reached),
            end_is_final: Arc::clone(&end_is_final),
            fresh_from: Arc::clone(&fresh_from),
            rest: rest_for(frames, stream_info.sample_rate),
        };
        let prefetch_thread = std::thread::Builder::new()
            .name("ownaudio-prefetch".to_string())
            .spawn(move || prefetch.run())
            .expect("failed to spawn prefetch thread");
        let _ = seek.prefetch.set(prefetch_thread.thread().clone());

        Ok(Self {
            reader,
            seek,
            stop_signal,
            eof_reached,
            end_is_final,
            fresh_from,
            taken: 0,
            looping,
            wraps,
            primed_samples: (PRIMED_FRAMES * channels).min(
                capacity_samples
                    .saturating_sub(DECODE_CHUNK_SAMPLES)
                    .max(capacity_samples / 2),
            ) as u64,
            stream_info,
            prefetch_thread: Some(prefetch_thread),
        })
    }

    /// Pops up to `dst.len()` decoded interleaved `f32` samples into `dst`.
    ///
    /// Returns the number of samples written.  Real-time safe: never blocks or
    /// allocates.  A return value smaller than `dst.len()` indicates either EOF
    /// or a transient prefetch underrun; the caller should silence the rest. In a
    /// loop it may be the end of a round too, see [`wrap`](Self::wrap).
    #[inline]
    pub fn read(&mut self, dst: &mut [f32]) -> usize {
        // While a seek is in flight, suppress reads so the consumer never sees
        // pre-seek samples still buffered in the ring.
        if self.seek.is_pending() {
            return 0;
        }

        self.drop_stale();
        // counted before looking for a seam: one is published ahead of the samples behind it
        let mut n = self.reader.available().min(dst.len());
        if let Ok(&at) = self.wraps.peek() {
            n = n.min((at - self.taken) as usize);
        }
        let read = self.reader.read(&mut dst[..n]);
        self.taken += read as u64;

        // Ran dry: whoever reads faster than real time would sit out the whole rest otherwise
        if read < dst.len() && self.reader.available() == 0 && !self.ended() {
            self.seek.wake();
        }
        read
    }

    /// Steps over into the next round if the last read got to the end of this one and looping is
    /// on; with it off the stream ends there, whatever has been prefetched behind it.
    pub(crate) fn wrap(&mut self) -> bool {
        if self.seek.is_pending() || !self.looping.load(Ordering::Relaxed) {
            return false;
        }
        self.drop_stale();
        self.at_seam() && self.wraps.pop().is_ok()
    }

    fn at_seam(&self) -> bool {
        self.taken >= self.fresh_from.load(Ordering::Acquire)
            && self.wraps.peek().is_ok_and(|&at| at == self.taken)
    }

    /// Drops what a seek left behind in the ring, so the next read is from the new position.
    fn drop_stale(&mut self) {
        let fresh = self.fresh_from.load(Ordering::Acquire);
        if self.taken >= fresh {
            return;
        }
        self.taken += self.reader.skip((fresh - self.taken) as usize) as u64;
        while self.wraps.peek().is_ok_and(|&at| at < fresh) {
            let _ = self.wraps.pop();
        }
        // the ring was full of it, the prefetch could not start on the new place until now
        self.seek.wake();
    }

    /// Requests a seek to `frame_position` (output frames).  Non-blocking — the
    /// prefetch thread performs the actual seek on its next iteration.
    pub fn seek(&self, frame_position: u64) {
        self.seek.request(frame_position);
    }

    /// Returns a shared handle to this track's seek state, so a control-side
    /// owner can keep repositioning the stream after the track has been moved
    /// elsewhere (for example into a mixer track source on the audio thread).
    pub(crate) fn seek_state(&self) -> Arc<SeekState> {
        Arc::clone(&self.seek)
    }

    /// Where the last seek asked to go, output frames.
    pub(crate) fn seek_target(&self) -> u64 {
        self.seek.frame.load(Ordering::Acquire)
    }

    /// Decoded output format metadata.
    pub fn stream_info(&self) -> AudioStreamInfo {
        self.stream_info
    }

    /// The prefetch has caught up at the current place: no seek in flight, and the ring holds
    /// [`PRIMED_FRAMES`] of fresh audio — enough for a cold stretch stage to fill its first block
    /// from. Or the file has nothing more to give. Drops what the seek left behind on the way,
    /// since nothing reads while the mixer waits on this.
    pub fn primed(&mut self) -> bool {
        if self.seek.is_pending() {
            return false;
        }
        self.drop_stale();
        self.reader.available() as u64 >= self.primed_samples || self.ended()
    }

    /// The file has nothing more to give. Not yet if it ended with the loop off and the loop is on
    /// by now: the prefetch takes it round when it wakes, and until then the ring stops dead at
    /// a seam it hasn't published.
    fn ended(&self) -> bool {
        self.eof_reached.load(Ordering::Acquire)
            && (self.end_is_final.load(Ordering::Relaxed) || !self.looping.load(Ordering::Relaxed))
    }

    /// Returns `true` once the source has been fully decoded and the ring
    /// buffer has been drained, or at the end of a round after looping was
    /// turned off. Never while a seek is in flight — the latch from
    /// before the seek is stale until the prefetch thread takes it on.
    pub fn is_eof(&self) -> bool {
        if self.seek.is_pending() {
            return false;
        }
        (self.ended() && self.reader.available() == 0)
            || (!self.looping.load(Ordering::Relaxed) && self.at_seam())
    }
}

impl Drop for StreamingTrack {
    fn drop(&mut self) {
        self.stop_signal.store(true, Ordering::Release);
        self.seek.wake();
        if let Some(handle) = self.prefetch_thread.take() {
            let _ = handle.join();
        }
    }
}

/// What the prefetch thread owns: the decoder and the write side of the ring.
struct Prefetch {
    backend: Box<dyn AudioDecoderBackend>,
    writer: RingBufferWriter,
    channels: u64,
    /// Samples ever written to the ring.
    written: u64,
    wraps: Producer<u64>,
    /// Seams the ring hasn't got to yet: the resampler still owes the end of the round before.
    ahead: VecDeque<u64>,
    /// The seam made last since a seek.
    last_wrap: Option<u64>,

    seek: Arc<SeekState>,
    looping: Arc<AtomicBool>,
    stop_signal: Arc<AtomicBool>,
    eof_reached: Arc<AtomicBool>,
    end_is_final: Arc<AtomicBool>,
    fresh_from: Arc<AtomicU64>,
    /// See [`rest_for`].
    rest: Duration,
}

impl Prefetch {
    fn run(mut self) {
        let mut decode_buf = vec![0.0f32; DECODE_CHUNK_SAMPLES];

        while !self.stopped() {
            // Pending seek takes priority and invalidates buffered data.
            if self.seek.requested.swap(false, Ordering::AcqRel) {
                self.carry_out_seek();
                continue;
            }

            // Don't decode if the ring buffer can't take a full chunk, or the seams in it.
            if self.writer.free() < decode_buf.len() || self.wraps.slots() <= self.ahead.len() {
                std::thread::park_timeout(self.rest);
                continue;
            }

            let looping = self.looping.load(Ordering::Relaxed);
            self.backend.set_looping(looping);
            let ended = match self.backend.read_frames(&mut decode_buf) {
                Ok(result) => {
                    self.push(&decode_buf[..result.samples_written]);
                    result.is_eof
                }
                Err(e) => {
                    log::error!("prefetch: decode error: {e}");
                    true
                }
            };
            if !ended || (looping && self.rewind()) {
                continue;
            }

            // A file that could not start over ends for good, otherwise Loop may still come on.
            self.end_is_final.store(looping, Ordering::Relaxed);
            self.eof_reached.store(true, Ordering::Release);
            while !self.stopped()
                && !self.seek.requested.load(Ordering::Acquire)
                && (looping || !self.looping.load(Ordering::Relaxed))
            {
                std::thread::park_timeout(MAX_REST);
            }
        }
    }

    fn stopped(&self) -> bool {
        self.stop_signal.load(Ordering::Acquire)
    }

    fn carry_out_seek(&mut self) {
        let frame = self.seek.frame.load(Ordering::Acquire);
        self.ahead.clear();
        self.last_wrap = None;
        self.eof_reached.store(false, Ordering::Release);
        if let Err(e) = self.backend.seek(frame) {
            log::error!("prefetch: seek to frame {frame} failed: {e}");
        }
        // Everything still sitting in the ring is pre-seek data, the consumer drops it up to here.
        self.fresh_from.store(self.written, Ordering::Release);
        // Release the consumer now that the new position is in effect.
        self.seek.pending.store(false, Ordering::Release);
    }

    /// Writes `samples`, which the ring has room for. The seams they run past go first, and only
    /// then: one made before a seek is always behind the seek's `fresh_from`, one after it never.
    fn push(&mut self, samples: &[f32]) {
        let end = self.written + samples.len() as u64;
        while self.ahead.front().is_some_and(|&at| at < end) {
            if let Some(at) = self.ahead.pop_front() {
                let _ = self.wraps.push(at);
            }
        }
        self.writer.write(samples);
        self.written = end;
    }

    /// Takes the decoder back to the start for another round. `false` if it can't, or if the
    /// round before had nothing in it and this would go on forever.
    fn rewind(&mut self) -> bool {
        let held = match self.backend.rewind() {
            Ok(frames) => frames * self.channels,
            Err(e) => {
                log::error!("prefetch: the loop could not start over: {e}");
                return false;
            }
        };
        let at = self.written + held;
        if self.last_wrap.replace(at) == Some(at) {
            return false;
        }
        self.ahead.push_back(at);
        self.eof_reached.store(false, Ordering::Release);
        true
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_big_ring_rests_long_and_a_small_one_short() {
        assert_eq!(rest_for(88_200, 48_000), MAX_REST);
        assert!(rest_for(MIN_PREFETCH_FRAMES, 48_000) < Duration::from_millis(1));
        assert!(rest_for(MIN_PREFETCH_FRAMES, 192_000) > Duration::ZERO);
    }

    /// Parks with no timeout at all, so this hangs if the request doesn't wake it.
    #[test]
    fn a_seek_wakes_a_resting_prefetch() {
        let seek = Arc::new(SeekState::new());
        let sleeper = {
            let seek = Arc::clone(&seek);
            std::thread::spawn(move || {
                while !seek.requested.load(Ordering::Acquire) {
                    std::thread::park();
                }
            })
        };
        seek.prefetch.set(sleeper.thread().clone()).unwrap();

        seek.request(1_234);
        sleeper.join().unwrap();
    }
}
