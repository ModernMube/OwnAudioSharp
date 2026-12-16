//! Offline stretch through the extern "C" surface: length follows the tempo, pitch doesn't.

use ownaudio_ffi::error_code::OwnAudioErrorCode;
use ownaudio_ffi::ffi_stretch::*;
use ownaudio_ffi::handles::OwnAudioStretchHandle;

const RATE: u32 = 48_000;
const OK: i32 = OwnAudioErrorCode::Success as i32;

/// Runs `seconds` of a stereo 440 Hz sine through at `tempo`, hands back the output.
fn stretch_sine(seconds: f64, tempo: f64) -> Vec<f32> {
    let frames = (seconds * RATE as f64) as usize;
    let input: Vec<f32> = (0..frames)
        .flat_map(|i| {
            let s = (i as f64 * 440.0 * std::f64::consts::TAU / RATE as f64).sin() as f32 * 0.5;
            [s, s]
        })
        .collect();

    let mut out = Vec::new();
    let mut block = vec![0f32; 2048 * 2];
    unsafe {
        let mut h: *mut OwnAudioStretchHandle = std::ptr::null_mut();
        assert_eq!(ownaudio_v1_stretch_create(2, RATE, &mut h), OK);
        assert_eq!(ownaudio_v1_stretch_set_tempo(h, tempo), OK);

        let mut drain = |h, out: &mut Vec<f32>| loop {
            let mut got = 0usize;
            assert_eq!(
                ownaudio_v1_stretch_receive(h, block.as_mut_ptr(), 2048, block.len(), &mut got),
                OK
            );
            if got == 0 {
                break;
            }
            out.extend_from_slice(&block[..got * 2]);
        };

        for chunk in input.chunks(1024 * 2) {
            assert_eq!(
                ownaudio_v1_stretch_put(h, chunk.as_ptr(), chunk.len() / 2, chunk.len()),
                OK
            );
            drain(h, &mut out);
        }
        assert_eq!(ownaudio_v1_stretch_flush(h), OK);
        drain(h, &mut out);
        ownaudio_v1_stretch_destroy(h);
    }
    out
}

fn zero_crossings_per_second(stereo: &[f32]) -> f64 {
    let left: Vec<f32> = stereo.iter().step_by(2).copied().collect();
    let mid = &left[left.len() / 4..left.len() * 3 / 4];
    let crossings = mid
        .windows(2)
        .filter(|w| (w[0] < 0.0) != (w[1] < 0.0))
        .count();
    crossings as f64 / (mid.len() as f64 / RATE as f64)
}

#[test]
fn slower_tempo_makes_it_longer_at_the_same_pitch() {
    let out = stretch_sine(4.0, 0.8);
    let seconds = out.len() as f64 / 2.0 / RATE as f64;
    assert!((seconds - 5.0).abs() < 0.05, "got {seconds:.3} s");
    assert!((zero_crossings_per_second(&out) - 880.0).abs() < 10.0);
}

#[test]
fn faster_tempo_makes_it_shorter_at_the_same_pitch() {
    let out = stretch_sine(5.0, 1.25);
    let seconds = out.len() as f64 / 2.0 / RATE as f64;
    assert!((seconds - 4.0).abs() < 0.05, "got {seconds:.3} s");
    assert!((zero_crossings_per_second(&out) - 880.0).abs() < 10.0);
}

#[test]
fn bad_input_gets_an_error_code_not_a_crash() {
    unsafe {
        assert_eq!(
            ownaudio_v1_stretch_create(2, RATE, std::ptr::null_mut()),
            OwnAudioErrorCode::NullPointer as i32
        );
        assert_eq!(
            ownaudio_v1_stretch_set_tempo(std::ptr::null_mut(), 1.0),
            OwnAudioErrorCode::InvalidHandle as i32
        );

        let mut h: *mut OwnAudioStretchHandle = std::ptr::null_mut();
        assert_eq!(ownaudio_v1_stretch_create(2, RATE, &mut h), OK);
        assert_ne!(ownaudio_v1_stretch_set_tempo(h, 0.0), OK);
        assert_ne!(ownaudio_v1_stretch_set_tempo(h, f64::NAN), OK);
        ownaudio_v1_stretch_destroy(h);
        ownaudio_v1_stretch_destroy(std::ptr::null_mut());
    }
}
