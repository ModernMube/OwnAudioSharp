/// Open the default output, play a 440 Hz sine for ~1 second, stop cleanly.
///
/// Ignored by default — headless CI has no device to open.  Run with `-- --ignored`.
#[test]
#[ignore = "needs a real output device"]
fn sine_wave_output_smoke() {
    use ownaudio_core::{AudioEngine, StreamConfig};
    use std::f32::consts::TAU;

    let engine = AudioEngine::new().expect("AudioEngine::new failed");
    let config = StreamConfig::stereo_f32(48_000);

    let sample_rate = config.sample_rate as f32;
    let channels = config.channels as usize;
    let freq = 440.0_f32;
    let mut phase = 0.0_f32;
    let phase_step = freq / sample_rate;

    let stream = engine
        .open_output_stream(None, &config, move |buf| {
            // REAL-TIME PATH: no heap allocation here.
            for frame in buf.chunks_mut(channels) {
                let sample = (phase * TAU).sin() * 0.2;
                for ch in frame.iter_mut() {
                    *ch = sample;
                }
                phase = (phase + phase_step) % 1.0;
            }
        })
        .expect("open_output_stream failed");

    stream.play().expect("play failed");
    std::thread::sleep(std::time::Duration::from_millis(1_000));
    // Dropping `stream` here stops and destroys the Cpal stream.
}

/// Full-chain smoke test: sine wave → ring buffer → resampler (44100 → 48000)
/// → mixer → output stream.  Passes if the chain produces finite samples with
/// no errors or panics.  Does not require an audio device to be present.
#[test]
fn ring_buffer_resampler_mixer_chain() {
    use ownaudio_core::{format, ring_buffer, MultiTrackMixer, Resampler, TrackState};
    use std::f32::consts::TAU;

    let input_rate = 44_100u32;
    let output_rate = 48_000u32;
    let channels = 2usize;
    let frames = 512usize;

    // 1. Generate interleaved stereo sine at 44 100 Hz.
    let mut source_interleaved = vec![0.0f32; frames * channels];
    let freq = 440.0f32;
    let sr = input_rate as f32;
    for (i, chunk) in source_interleaved.chunks_mut(channels).enumerate() {
        let s = (i as f32 / sr * freq * TAU).sin() * 0.3;
        for sample in chunk.iter_mut() {
            *sample = s;
        }
    }

    // 2. Write into ring buffer and read it back.
    let buf_cap = source_interleaved.len() * 2;
    let (mut writer, mut reader) = ring_buffer(buf_cap);
    let written = writer.write(&source_interleaved);
    assert_eq!(written, source_interleaved.len());

    let mut rb_out = vec![0.0f32; written];
    let read = reader.read(&mut rb_out);
    assert_eq!(read, written);

    // 3. Deinterleave → planar for the resampler.
    let mut planar_in = vec![vec![0.0f32; frames]; channels];
    format::deinterleave(&rb_out, channels, &mut planar_in);

    // 4. Resample from 44 100 → 48 000.
    let mut rs = Resampler::new(input_rate, output_rate, channels, frames).unwrap();
    let out_max = rs.output_frames_max();
    let mut planar_resampled = vec![vec![0.0f32; out_max]; channels];
    let frames_out = rs.process(&planar_in, &mut planar_resampled).unwrap();

    for ch in &planar_resampled {
        assert!(
            ch[..frames_out].iter().all(|&s| s.is_finite()),
            "resampled output must be finite"
        );
    }

    assert!(frames_out > 0, "resampler must produce output frames");

    // 5. Two tracks play the same thing, each from a ring of its own.
    let resampled: Vec<f32> = (0..frames_out)
        .flat_map(|f| [planar_resampled[0][f], planar_resampled[1][f]])
        .collect();
    let mut mixer = MultiTrackMixer::new(output_rate as f32, channels as u16);
    for _ in 0..2 {
        let (mut writer, reader) = ring_buffer(resampled.len());
        assert_eq!(writer.write(&resampled), resampled.len());
        let (id, shared) = mixer.add_track();
        mixer.set_track_source(id, Some(Box::new(reader)));
        shared.set_state(TrackState::Playing);
    }

    let mut mixed = vec![0.0f32; resampled.len()];
    mixer.mix(&mut mixed);
    assert!(mixed.iter().any(|s| s.abs() > 0.1), "nothing came through");
    assert!(mixed.iter().zip(&resampled).all(|(m, s)| *m == s * 2.0));
}

/// Smoke test: enumerate output and input devices without panicking.
#[test]
fn device_list_smoke() {
    use ownaudio_core::{list_input_devices, list_output_devices};

    let outputs = list_output_devices().expect("list_output_devices failed");
    let inputs = list_input_devices().expect("list_input_devices failed");

    println!("Output devices ({}):", outputs.len());
    for d in &outputs {
        println!("  {:?}", d);
    }

    println!("Input devices ({}):", inputs.len());
    for d in &inputs {
        println!("  {:?}", d);
    }

    // At least one output device must exist on any real machine.
    assert!(!outputs.is_empty(), "no output devices found");
}
