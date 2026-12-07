# ownaudio-core

The OwnAudioSharp audio engine: devices and streams, file decoding, the mixer and the effects. C# reaches it through [ownaudio-ffi](../ownaudio-ffi/README.md).

| Module | |
|---|---|
| `engine`, `device`, `stream` | devices and streams, over [cpal](https://crates.io/crates/cpal) |
| `decoder` | file decoding, over [Symphonia](https://crates.io/crates/symphonia) |
| `resampler` | sample rate conversion, over [rubato](https://crates.io/crates/rubato) |
| `multitrack` | the mixer: tracks, their sources, the clock, tempo and pitch |
| `effects` | effects |
| `ringbuffer` | lock-free buffer between threads, over [rtrb](https://crates.io/crates/rtrb) |
| `rt_guard`, `denormal`, `load` | real-time thread setup and load measurement |

Tempo and pitch are done by `ownaudio-soundtouch`, in the same workspace.

Two files, mixed:

```rust
use ownaudio_core::{AudioEngine, FileTrackSource, MultiTrackMixer, StreamConfig};
use std::time::Duration;

fn main() -> ownaudio_core::Result<()> {
    let mut mixer = MultiTrackMixer::new(48_000.0, 2);

    for (path, gain) in [("drums.wav", 1.0), ("vocals.wav", 0.8)] {
        let (id, track) = mixer.add_track();
        let (source, _control) = FileTrackSource::open(path, 48_000, 2, 96_000)?;

        track.set_gain(gain);
        mixer.set_track_source(id, Some(Box::new(source)));
    }

    mixer.play_all();

    let engine = AudioEngine::new()?;
    let stream = engine.open_output_stream(None, &StreamConfig::stereo_f32(48_000), move |out| mixer.mix(out))?;
    stream.play()?;

    std::thread::sleep(Duration::from_secs(10));
    Ok(())
}
```

`96_000` is how many frames the source decodes ahead. `track` is an `Arc<TrackShared>`; keep it, and you can change the volume while the mixer is on the audio thread. `_control` is for seeking and looping.

## The audio thread

`MultiTrackMixer::mix` and `Effect::process` run on the audio thread, where they must not allocate, lock, do I/O or panic. If you need a buffer, allocate it when the effect is created. Other threads talk to the mixer through atomics and a command queue (`multitrack/command.rs`).

`tests/effect_alloc_free.rs` fails if an effect allocates while processing.

## Effects

An effect implements the `Effect` trait. Its parameters have numbers, and these numbers are what C# uses, so don't renumber them. 0 is on/off and 1 is dry/wet mix. The rest, starting at 2:

| | Effect | Parameters |
|---|---|---|
| 0 | `Reverb` | room size, damping, width, wet level, dry level |
| 1 | `Equalizer` | 10 band gains in dB |
| 2 | `Compressor` | threshold, ratio, attack, release, makeup, knee |
| 3 | `Limiter` | threshold, ceiling, release, look-ahead |
| 4 | `Delay` | time (ms), feedback, damping, ping pong |
| 5 | `Chorus` | rate, depth, voices |
| 6 | `Distortion` | drive, output gain |
| 7 | `Overdrive` | gain, tone, output level |
| 8 | `Flanger` | rate, depth, feedback |
| 9 | `Phaser` | rate, depth, feedback, stages |
| 10 | `Rotary` | horn speed, rotor speed, intensity, fast |
| 11 | `AutoGain` | target level, attack, release, max gain, min gain, gate threshold |
| 12 | `Enhancer` | gain, cutoff |
| 13 | `Gate` | threshold, attack, release, hold |
| 14 | `PitchShift` | semitones |
| 15 | `DynamicAmp` | target RMS (dB), attack time, release time, noise gate (dB), max gain, max gain reduction (dB), RMS window (s), max gain change (dB/s), initial gain |
| 16 | `Equalizer30` | see below |
| 19 | `OwnReverb` | pre delay, decay, size, damping, low damping, diffusion, modulation rate, modulation depth, width, early level, late level, duck depth, duck attack, duck release, freeze |
| 20 | `OwnCompressor` | threshold, ratio, knee, attack, release, auto release, look-ahead, detector, topology, stereo link, channel mode, sidechain high-pass, makeup, auto makeup, range |
| 21 | `OwnDelay` | time left, time right, feedback, cross feedback, time mode, glide, drive, low cut, high cut, diffusion, modulation rate, modulation depth, duck amount, duck threshold, duck attack, duck release, width, freeze |
| 22 | `OwnDynamicAmp` | target loudness, window, max boost, max cut, rise rate, fall rate, tolerance, smoothing, relative gate, freeze threshold, ceiling, limiter on, look-ahead, limiter release, initial gain |

`Equalizer30` has the gains at 2–31, the Qs at 32–61 and the frequencies at 62–91. The compressor, the limiter and auto gain don't have a mix.

SmartMaster (18) has its parameters at 32 and up, in `effects/smartmaster/mod.rs`. 17 is a VST plugin, where the numbers are the plugin's own.

Numbers from 1000 are meters, which can only be read. An effect that delays the sound reports it in `latency_samples`.

To add one, you also have to extend `create_effect` in `ownaudio-ffi/src/ffi_effects.rs` and write the C# class.

## Testing

```bash
cargo test -p ownaudio-core
cargo bench -p ownaudio-core
```

`tests/dsp_contract.rs` runs sine waves through the effects and checks what comes out against `OwnAudioTests/dsp-contract.json`. The C# tests read the same file.

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
