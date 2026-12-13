//! Unit tests for the streaming decoder (Symphonia backend + StreamingTrack).

use super::backend::symphonia_backend::SymphoniaBackend;
use super::open_streaming;
use super::test_support::{linear_ramp, mono_ramp, TempWav};
use super::{AudioDecoderBackend, Media};

const SR: u32 = 44_100;

/// Decodes an entire backend into a single interleaved buffer.
fn drain_backend(backend: &mut dyn AudioDecoderBackend) -> Vec<f32> {
    let mut all = Vec::new();
    let mut buf = vec![0.0f32; 4096];
    loop {
        let r = backend.read_frames(&mut buf).expect("read_frames");
        all.extend_from_slice(&buf[..r.samples_written]);
        if r.is_eof {
            break;
        }
    }
    all
}

#[test]
fn symphonia_wav_decode_matches_reference() {
    let frames = 5000;
    let ramp = mono_ramp(frames);
    let wav = TempWav::write(1, SR, &ramp);

    let mut backend = SymphoniaBackend::open(wav.path_str(), 0, 0).expect("open");
    let info = backend.stream_info();
    assert_eq!(info.channels, 1);
    assert_eq!(info.sample_rate, SR);

    let decoded = drain_backend(&mut backend);
    assert_eq!(decoded.len(), frames, "decoded sample count should match");

    for (i, &expected) in ramp.iter().enumerate() {
        let exp = expected as f32 / 32768.0;
        assert!(
            (decoded[i] - exp).abs() < 1e-3,
            "sample {i}: got {}, expected {exp}",
            decoded[i]
        );
    }
}

/// The very same wav, once from disk and once out of memory with no hint, decodes the same.
#[test]
fn memory_media_decodes_like_the_file() {
    let wav = TempWav::write(2, SR, &linear_ramp(3000));
    let bytes = std::fs::read(&wav.path).expect("read wav");

    let from_file = drain_backend(&mut SymphoniaBackend::open(wav.path_str(), 0, 0).expect("file"));
    let mut backend = SymphoniaBackend::open(Media::memory(bytes, None), 0, 0).expect("memory");

    assert_eq!(backend.stream_info().channels, 2);
    assert_eq!(drain_backend(&mut backend), from_file);
}

#[test]
fn memory_media_that_is_not_audio_fails_to_open() {
    let junk = Media::memory(vec![7u8; 64], Some("wav"));
    assert!(SymphoniaBackend::open(junk, 0, 0).is_err());
}

#[test]
fn stream_info_reports_unknown_duration_helpers() {
    let ramp = mono_ramp(2000);
    let wav = TempWav::write(1, SR, &ramp);
    let backend = SymphoniaBackend::open(wav.path_str(), 0, 0).expect("open");
    let info = backend.stream_info();
    assert!(!info.has_unknown_duration());
    // ~2000 frames / 44100 Hz ≈ 45 ms
    assert!(
        info.duration_ms >= 40 && info.duration_ms <= 50,
        "duration_ms={}",
        info.duration_ms
    );
}

#[test]
fn eof_detection() {
    let ramp = mono_ramp(1024);
    let wav = TempWav::write(1, SR, &ramp);
    let mut backend = SymphoniaBackend::open(wav.path_str(), 0, 0).expect("open");

    let mut buf = vec![0.0f32; 4096];
    let mut saw_eof = false;
    for _ in 0..16 {
        let r = backend.read_frames(&mut buf).expect("read");
        if r.is_eof {
            saw_eof = true;
            break;
        }
    }
    assert!(saw_eof, "EOF must be reported at end of stream");
}

#[test]
fn seek_is_sample_accurate() {
    let frames = 12_000;
    // value == frame index, so a decoded sample maps uniquely back to its frame.
    let ramp = linear_ramp(frames);
    let wav = TempWav::write(1, SR, &ramp);
    let mut backend = SymphoniaBackend::open(wav.path_str(), 0, 0).expect("open");

    let target = 4000u64;
    backend.seek(target).expect("seek");

    let mut buf = vec![0.0f32; 16];
    let r = backend.read_frames(&mut buf).expect("read after seek");
    assert!(r.samples_written > 0);

    // Recover the landed frame from the first decoded sample.
    let landed = (buf[0] * 32768.0).round() as i64;
    let delta = (landed - target as i64).abs();
    assert!(
        delta <= 2,
        "seek landed at frame {landed}, expected {target} (±2)"
    );
}

#[test]
fn channel_upmix_mono_to_stereo() {
    let frames = 1000;
    let ramp = mono_ramp(frames);
    let wav = TempWav::write(1, SR, &ramp);

    let mut backend = SymphoniaBackend::open(wav.path_str(), 0, 2).expect("open");
    assert_eq!(backend.stream_info().channels, 2);

    let decoded = drain_backend(&mut backend);
    assert_eq!(
        decoded.len(),
        frames * 2,
        "stereo output is double the frames"
    );
    // Left and right must be identical for a duplicated mono source.
    for f in 0..frames {
        assert!((decoded[f * 2] - decoded[f * 2 + 1]).abs() < 1e-6);
    }
}

#[test]
fn channel_downmix_stereo_to_mono() {
    let frames = 500;
    // Interleaved stereo: L = +x, R = -x → mono average ≈ 0.
    let mut inter = Vec::with_capacity(frames * 2);
    for i in 0..frames {
        let v = ((i % 100) as i16) * 100;
        inter.push(v);
        inter.push(-v);
    }
    let wav = TempWav::write(2, SR, &inter);

    let mut backend = SymphoniaBackend::open(wav.path_str(), 0, 1).expect("open");
    assert_eq!(backend.stream_info().channels, 1);

    let decoded = drain_backend(&mut backend);
    assert_eq!(decoded.len(), frames);
    for &s in &decoded {
        assert!(s.abs() < 1e-3, "downmix of +x/-x should cancel, got {s}");
    }
}

#[test]
fn resampling_changes_frame_count_by_ratio() {
    let frames = 8000;
    let ramp = mono_ramp(frames);
    let wav = TempWav::write(1, SR, &ramp);

    // 44100 → 48000 upsample.
    let mut backend = SymphoniaBackend::open(wav.path_str(), 48_000, 0).expect("open");
    assert_eq!(backend.stream_info().sample_rate, 48_000);

    let decoded = drain_backend(&mut backend);
    let ratio = decoded.len() as f64 / frames as f64;
    let expected = 48_000.0 / 44_100.0;
    assert!(
        (ratio - expected).abs() < 0.05,
        "resample ratio {ratio:.4} should be near {expected:.4}"
    );
    assert!(decoded.iter().all(|s| s.is_finite()));
}

#[test]
fn streaming_track_reads_full_stream() {
    let frames = 20_000;
    let ramp = mono_ramp(frames);
    let wav = TempWav::write(1, SR, &ramp);

    let mut track = open_streaming(wav.path_str(), 0, 0, SR as usize).expect("open streaming");
    assert_eq!(track.stream_info().channels, 1);

    let mut total = 0usize;
    let mut buf = vec![0.0f32; 1024];
    // Poll until EOF, sleeping briefly to let the prefetch thread fill the ring.
    for _ in 0..2000 {
        let n = track.read(&mut buf);
        total += n;
        if n == 0 {
            if track.is_eof() {
                break;
            }
            std::thread::sleep(std::time::Duration::from_millis(2));
        }
    }

    assert!(track.is_eof(), "track should reach EOF");
    assert_eq!(
        total, frames,
        "streamed sample count should equal source frames"
    );
}

#[test]
fn streaming_track_seek_then_read() {
    let frames = 12_000;
    let ramp = linear_ramp(frames);
    let wav = TempWav::write(1, SR, &ramp);

    let target = 6000u64;
    let mut track = open_streaming(wav.path_str(), 0, 0, SR as usize).expect("open streaming");
    track.seek(target);

    // Give the prefetch thread time to perform the seek and refill.
    let mut buf = vec![0.0f32; 64];
    let mut got = None;
    for _ in 0..500 {
        let n = track.read(&mut buf);
        if n > 0 {
            got = Some(buf[0]);
            break;
        }
        std::thread::sleep(std::time::Duration::from_millis(2));
    }

    let first = got.expect("should read samples after seek");
    let landed = (first * 32768.0).round() as i64;
    let delta = (landed - target as i64).abs();
    // A few frames of slack: the ring may briefly hold pre-seek samples.
    assert!(
        delta <= 64,
        "post-seek landed at frame {landed}, expected {target}"
    );
}

/// What the mixer's resume gate waits on: not primed while a seek is in flight, primed once the
/// prefetch filled the ring at the new place — and the first read then lands on the target.
#[test]
fn streaming_track_is_primed_only_once_the_seek_has_refilled() {
    let wav = TempWav::write(1, SR, &linear_ramp(30_000));
    let mut track = open_streaming(wav.path_str(), 0, 0, 8_192).expect("open streaming");

    let wait_primed = |track: &mut crate::decoder::StreamingTrack| {
        (0..1_000).any(|_| {
            std::thread::sleep(std::time::Duration::from_millis(1));
            track.primed()
        })
    };
    assert!(wait_primed(&mut track), "the opening fill primes it");

    let target = 20_000u64;
    track.seek(target);
    assert!(!track.primed(), "a seek in flight is never primed");
    assert!(
        wait_primed(&mut track),
        "the stale ring is dropped while waiting, so it refills"
    );

    let mut buf = vec![0.0f32; 64];
    assert_eq!(
        track.read(&mut buf),
        64,
        "primed means there is audio to read"
    );
    let landed = (buf[0] * 32768.0).round() as i64;
    assert!(
        (landed - target as i64).abs() <= 64,
        "landed at {landed}, expected {target}"
    );
}

#[test]
fn a_seek_after_eof_is_not_eof() {
    let wav = TempWav::write(1, SR, &mono_ramp(2_000));
    let mut track = open_streaming(wav.path_str(), 0, 0, SR as usize).expect("open streaming");

    let mut buf = vec![0.0f32; 1024];
    for _ in 0..500 {
        if track.read(&mut buf) == 0 && track.is_eof() {
            break;
        }
        std::thread::sleep(std::time::Duration::from_millis(2));
    }
    assert!(track.is_eof());

    //Until the prefetch thread takes the seek on, the old latch must not show through
    track.seek(0);
    assert!(!track.is_eof());
}

#[test]
fn drop_stops_prefetch_thread() {
    let ramp = mono_ramp(100_000);
    let wav = TempWav::write(1, SR, &ramp);
    // Opening and immediately dropping must not hang or panic (thread joins).
    let track = open_streaming(wav.path_str(), 0, 0, SR as usize).expect("open");
    drop(track);
}

#[test]
fn open_missing_file_errors() {
    let result = open_streaming("/nonexistent/path/to/file.wav", 0, 0, 4096);
    assert!(result.is_err());
}

/// Resolves a fixture path under `tests/fixtures/` relative to this crate.
fn fixture_path(name: &str) -> String {
    format!("{}/tests/fixtures/{name}", env!("CARGO_MANIFEST_DIR"))
}

/// Decodes a compressed fixture end-to-end and checks it's a plausible mono
/// 44.1 kHz, non-silent stream. Shared by the AAC and ALAC tests below.
fn assert_decodes_as_mono_tone(path: &str) {
    let mut backend = SymphoniaBackend::open(path, 0, 0).expect("open");
    let info = backend.stream_info();
    assert_eq!(info.channels, 1);
    assert_eq!(info.sample_rate, 44_100);

    let decoded = drain_backend(&mut backend);
    // 1 second @ 44.1 kHz; loose lower bound to allow for encoder framing/padding differences.
    assert!(
        decoded.len() > 40_000,
        "expected ~44100 decoded samples, got {}",
        decoded.len()
    );
    assert!(decoded.iter().all(|s| s.is_finite()));
    assert!(
        decoded.iter().any(|&s| s.abs() > 0.01),
        "decoded audio should not be silent"
    );
}

#[test]
fn symphonia_decodes_aac_in_m4a() {
    assert_decodes_as_mono_tone(&fixture_path("aac_mono.m4a"));
}

#[test]
fn symphonia_decodes_alac_in_m4a() {
    assert_decodes_as_mono_tone(&fixture_path("alac_mono.m4a"));
}

/// Seeks a mono fixture and checks exactly the tail past the target comes out.
/// The decoder's gapless trim and our post-seek drop both shift the count, so
/// any disagreement between them shows up here as a short or long tail.
fn assert_seek_leaves_exact_tail(path: &str) {
    let full = drain_backend(&mut SymphoniaBackend::open(path, 0, 0).expect("open")).len();

    let target = 20_000;
    let mut backend = SymphoniaBackend::open(path, 0, 0).expect("open");
    backend.seek(target as u64).expect("seek");
    let rest = drain_backend(&mut backend).len();

    let expected = full - target;
    assert!(
        rest.abs_diff(expected) <= 2,
        "{rest} frames after seeking to {target}, expected {expected} (±2)"
    );
}

#[test]
fn aac_seek_leaves_exact_tail() {
    assert_seek_leaves_exact_tail(&fixture_path("aac_mono.m4a"));
}

#[test]
fn alac_seek_leaves_exact_tail() {
    assert_seek_leaves_exact_tail(&fixture_path("alac_mono.m4a"));
}

/// Rewound at its end, a file has to give the very same round again: the same length, whatever the
/// encoder put in front and behind, and the same audio.
fn assert_rewinds_to_the_same_round(path: &str) {
    let mut backend = SymphoniaBackend::open(path, 0, 0).expect("open");
    backend.set_looping(true);
    let first = drain_backend(&mut backend);

    for round in 2..4 {
        assert_eq!(backend.rewind().expect("rewind"), 0);
        let again = drain_backend(&mut backend);
        assert_eq!(again.len(), first.len(), "round {round}");
        let off = first
            .iter()
            .zip(&again)
            .map(|(a, b)| (a - b).abs())
            .fold(0.0f32, f32::max);
        assert!(off < 1e-3, "round {round} is off by {off}");
    }
}

#[test]
fn aac_rewinds_to_the_same_round() {
    assert_rewinds_to_the_same_round(&fixture_path("aac_mono.m4a"));
}

#[test]
fn alac_rewinds_to_the_same_round() {
    assert_rewinds_to_the_same_round(&fixture_path("alac_mono.m4a"));
}

/// Play it to the end, then back into the middle. The MP4 reader used to be dead after that.
#[test]
fn an_m4a_that_has_ended_can_be_seeked_back() {
    for name in ["aac_mono.m4a", "alac_mono.m4a"] {
        let mut backend = SymphoniaBackend::open(fixture_path(name).as_str(), 0, 0).expect("open");
        let full = drain_backend(&mut backend).len();
        backend.seek(20_000).expect("seek");
        let rest = drain_backend(&mut backend).len();
        assert!(
            rest.abs_diff(full - 20_000) <= 2,
            "{name}: {rest} of {full}"
        );
    }
}

/// The resampler holds back a part of every chunk. After a seek nothing of the old place may come
/// out of it, nor shift the new one.
#[test]
fn a_resampled_seek_does_not_depend_on_where_the_file_was() {
    let wav = TempWav::write(1, SR, &linear_ramp(30_000));
    let after_seek = |read_first: usize| {
        let mut backend = SymphoniaBackend::open(wav.path_str(), 48_000, 0).expect("open");
        let _ = backend.read_frames(&mut vec![0.0f32; read_first]);
        backend.seek(20_000).expect("seek");
        drain_backend(&mut backend)
    };

    let fresh = after_seek(0);
    for read_first in [1_500, 5_000, 11_111] {
        assert_eq!(after_seek(read_first), fresh, "after {read_first} frames");
    }
}
