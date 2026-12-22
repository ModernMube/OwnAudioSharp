//! Formal proof for TODO item 2.3: the effect render hot path is allocation-free
//! in steady state.
//!
//! A counting global allocator (installed only for this test binary) tallies every
//! heap allocation while "armed". Each native DSP effect is constructed and warmed
//! up with the allocator disarmed (one-time growth — buffer pre-sizing, channel
//! layout, coefficient tables — is allowed), then `process` is called repeatedly
//! with the allocator armed and the allocation count is asserted to be exactly
//! zero. This mechanically guarantees no `process` call touches the allocator on
//! the real-time audio thread.
//!
//! `PitchShift` is intentionally excluded: it is backed by the vendored SoundTouch
//! WSOLA processor whose internal FIFO management is outside this crate's control;
//! its own scratch is pre-sized (see `effects/pitch_shift.rs`), but SoundTouch's
//! allocation behaviour is not something this test can meaningfully assert.

use std::alloc::{GlobalAlloc, Layout, System};
use std::cell::Cell;

use ownaudio_core::effects::{
    AutoGain, Chorus, Compressor, Delay, Distortion, DynamicAmp, Effect, Enhancer, Equalizer,
    Equalizer30, Flanger, Gate, Limiter, Overdrive, OwnCompressor, OwnDelay, OwnDynamicAmp,
    OwnReverb, Phaser, PitchShift, Reverb, Rotary, SmartMaster, VstAudioBuffer, VstEffect,
};
use ownaudio_core::multitrack::{
    command_channel, MultiTrackMixer, TrackSource, TrackState, MASTER_EFFECT_TARGET,
};

/// Counts allocations made by the armed thread; otherwise a pass-through to the
/// system allocator.
struct CountingAllocator;

// The allocator is process-wide but the arm/count state is per-thread, so a
// measurement only ever sees its own thread's allocations.  With global state
// here, libtest's own bookkeeping — spawning test threads, capturing output,
// reporting results — allocates on other threads outside any lock this file
// could hold, and those allocations landed on whichever test happened to be
// armed at the time.  The shortest test lost that race most often.
//
// `Cell` has no destructor and the initialiser is `const`, so `with` neither
// allocates nor recurses back into the allocator; `try_with` keeps a late
// allocation during thread teardown from panicking.
thread_local! {
    static ALLOC_COUNT: Cell<usize> = const { Cell::new(0) };
    static ARMED: Cell<bool> = const { Cell::new(false) };
}

#[inline]
fn note_alloc() {
    let armed = ARMED.try_with(|a| a.get()).unwrap_or(false);
    if armed {
        let _ = ALLOC_COUNT.try_with(|c| c.set(c.get() + 1));
    }
}

unsafe impl GlobalAlloc for CountingAllocator {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        note_alloc();
        System.alloc(layout)
    }

    // A free can block just like an allocation, so it counts too.
    unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
        note_alloc();
        System.dealloc(ptr, layout);
    }

    unsafe fn alloc_zeroed(&self, layout: Layout) -> *mut u8 {
        note_alloc();
        System.alloc_zeroed(layout)
    }

    unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, new_size: usize) -> *mut u8 {
        note_alloc();
        System.realloc(ptr, layout, new_size)
    }
}

#[global_allocator]
static ALLOCATOR: CountingAllocator = CountingAllocator;

/// Runs `f` with this thread's allocator armed and returns the number of
/// allocations it made.
fn count_allocs(f: impl FnOnce()) -> usize {
    ALLOC_COUNT.with(|c| c.set(0));
    ARMED.with(|a| a.set(true));
    f();
    ARMED.with(|a| a.set(false));
    ALLOC_COUNT.with(|c| c.get())
}

#[test]
fn effect_process_is_allocation_free_in_steady_state() {
    const SAMPLE_RATE: f32 = 48_000.0;
    const CHANNELS: u16 = 2;
    const FRAMES: usize = 512;
    const WARMUP_BLOCKS: usize = 8;
    const MEASURED_BLOCKS: usize = 64;

    // All native DSP effects. Constructed with the allocator disarmed, so the boxes
    // and any internal buffers allocate freely here.
    let effects: Vec<(&str, Box<dyn Effect>)> = vec![
        ("Reverb", Box::new(Reverb::new(SAMPLE_RATE))),
        ("OwnReverb", Box::new(OwnReverb::new(SAMPLE_RATE))),
        ("OwnCompressor", Box::new(OwnCompressor::new(SAMPLE_RATE))),
        ("OwnDelay", Box::new(OwnDelay::new(SAMPLE_RATE))),
        ("OwnDynamicAmp", Box::new(OwnDynamicAmp::new(SAMPLE_RATE))),
        ("Equalizer", Box::new(Equalizer::new(SAMPLE_RATE))),
        ("Equalizer30", Box::new(Equalizer30::new(SAMPLE_RATE))),
        ("Compressor", Box::new(Compressor::new(SAMPLE_RATE))),
        ("Limiter", Box::new(Limiter::new(SAMPLE_RATE))),
        ("Delay", Box::new(Delay::new(SAMPLE_RATE))),
        ("Chorus", Box::new(Chorus::new(SAMPLE_RATE))),
        ("Distortion", Box::new(Distortion::new(SAMPLE_RATE))),
        ("Overdrive", Box::new(Overdrive::new(SAMPLE_RATE))),
        ("Flanger", Box::new(Flanger::new(SAMPLE_RATE))),
        ("Phaser", Box::new(Phaser::new(SAMPLE_RATE))),
        ("Rotary", Box::new(Rotary::new(SAMPLE_RATE))),
        ("AutoGain", Box::new(AutoGain::new(SAMPLE_RATE))),
        ("Enhancer", Box::new(Enhancer::new(SAMPLE_RATE))),
        ("Gate", Box::new(Gate::new(SAMPLE_RATE))),
        ("DynamicAmp", Box::new(DynamicAmp::new(SAMPLE_RATE))),
        ("SmartMaster", Box::new(SmartMaster::new(SAMPLE_RATE))),
    ];

    for (name, mut effect) in effects {
        // A loud-ish signal so envelopes, filters and gates are actually exercised
        // (some effects short-circuit on silence). Enable a non-trivial EQ band /
        // active state where relevant by driving several bands via set_param.
        let mut buffer = vec![0.0f32; FRAMES * CHANNELS as usize];
        for (i, s) in buffer.iter_mut().enumerate() {
            *s = 0.3 * ((i as f32) * 0.05).sin();
        }

        // Encourage effects that lazily size per-channel or per-band state to grow
        // now, while the allocator is disarmed.
        for band in 2..8u32 {
            effect.set_param(band, 3.0); // harmless for effects without that param id
        }

        // Warm up: the first blocks may perform one-time growth (channel state,
        // look-ahead lines, SoundTouch-independent scratch), all allowed here.
        for _ in 0..WARMUP_BLOCKS {
            effect.process(&mut buffer, CHANNELS);
        }

        // Measure: steady-state processing must not allocate at all.
        let allocs = count_allocs(|| {
            for _ in 0..MEASURED_BLOCKS {
                effect.process(&mut buffer, CHANNELS);
            }
        });

        assert_eq!(
            allocs, 0,
            "{name}::process allocated {allocs} time(s) across {MEASURED_BLOCKS} steady-state blocks"
        );
    }
}

#[test]
fn toggling_the_pitch_shift_is_allocation_free() {
    // Going idle empties SoundTouch and coming back refills it, both on the audio thread.
    let mut fx = PitchShift::new(48_000.0);
    fx.set_param(2, 4.0);
    let mut buffer = vec![0.1f32; 512 * 2];
    for _ in 0..64 {
        fx.process(&mut buffer, 2);
    }

    let allocs = count_allocs(|| {
        for on in [false, true, false, true] {
            fx.set_enabled(on);
            for _ in 0..32 {
                fx.process(&mut buffer, 2);
            }
        }
    });
    assert_eq!(allocs, 0, "toggling allocated {allocs} time(s)");
}

/// A plugin stub that copies input planes to output planes without allocating,
/// standing in for a real `VST3Plugin_ProcessAudio` callback.
unsafe extern "C" fn vst_passthrough(
    _handle: *mut std::os::raw::c_void,
    buffer: *mut VstAudioBuffer,
) -> bool {
    let b = &*buffer;
    for c in 0..b.num_channels as usize {
        let inp = *b.inputs.add(c);
        let outp = *b.outputs.add(c);
        for f in 0..b.num_samples as usize {
            *outp.add(f) = *inp.add(f);
        }
    }
    true
}

#[test]
fn vst_effect_process_is_allocation_free_in_steady_state() {
    // The VST bridge deinterleaves into pre-allocated planar scratch, calls the
    // (non-allocating) plugin stub, and reinterleaves — none of which may touch
    // the allocator on the audio thread once the scratch is sized in `new`.
    const CHANNELS: u16 = 2;
    const FRAMES: usize = 512;

    let mut effect = VstEffect::new(std::ptr::null_mut(), vst_passthrough, CHANNELS, FRAMES, 0);
    // Exercise the dry/wet path too, which uses the pre-allocated dry buffer.
    effect.set_param(1, 0.5);

    let mut buffer = vec![0.0f32; FRAMES * CHANNELS as usize];
    for (i, s) in buffer.iter_mut().enumerate() {
        *s = 0.3 * ((i as f32) * 0.05).sin();
    }

    for _ in 0..8 {
        effect.process(&mut buffer, CHANNELS);
    }

    let allocs = count_allocs(|| {
        for _ in 0..64 {
            effect.process(&mut buffer, CHANNELS);
        }
    });

    assert_eq!(
        allocs, 0,
        "VstEffect::process allocated {allocs} time(s) across 64 steady-state blocks"
    );
}

/// A [`TrackSource`] that always fills the requested block with silence.
struct SilenceSource;

impl TrackSource for SilenceSource {
    fn read(&mut self, out: &mut [f32]) -> usize {
        out.fill(0.0);
        out.len()
    }
}

#[test]
fn mixer_mix_is_allocation_free_in_steady_state() {
    // The top-level real-time render call: draining the (empty) command queue,
    // clearing the output, and additively mixing every active track must not touch
    // the allocator once the per-track scratch has been sized on the first blocks.
    const SAMPLE_RATE: f32 = 48_000.0;
    const CHANNELS: u16 = 2;
    const FRAMES: usize = 512;
    const TRACKS: usize = 8;

    let mut mixer = MultiTrackMixer::new(SAMPLE_RATE, CHANNELS);
    for _ in 0..TRACKS {
        let (id, shared) = mixer.add_track();
        mixer.set_track_source(id, Some(Box::new(SilenceSource)));
        shared.set_state(TrackState::Playing);
    }

    let mut output = vec![0.0f32; FRAMES * CHANNELS as usize];

    // Warm up so any one-time per-track scratch growth happens with the allocator
    // disarmed.
    for _ in 0..8 {
        mixer.mix(&mut output);
    }

    let allocs = count_allocs(|| {
        for _ in 0..64 {
            mixer.mix(&mut output);
        }
    });

    assert_eq!(
        allocs, 0,
        "MultiTrackMixer::mix allocated {allocs} time(s) across 64 steady-state blocks"
    );
}

/// The pipeline starts over on a tenth of a second of audio there, in blocks far smaller.
#[test]
fn turning_the_pitch_around_is_allocation_free() {
    for (rate, channels, frames) in [
        (48_000.0, 2u16, 32usize),
        (96_000.0, 6, 64),
        (44_100.0, 1, 2_048),
    ] {
        let mut fx = PitchShift::new(rate);
        let mut buf = vec![0.1f32; frames * channels as usize];
        fx.prepare(channels, buf.len());

        let blocks = rate as usize / frames;
        let mut semitones = 12.0;
        let allocs = count_allocs(|| {
            for i in 0..blocks {
                if i % (blocks / 8) == 0 {
                    semitones = -semitones;
                    fx.set_param(2, semitones);
                }
                fx.process(&mut buf, channels);
            }
        });
        assert_eq!(allocs, 0, "{rate} Hz, {channels} channels, {frames} frames");
    }
}

/// Everything a user does while the music plays, thrown at the mixer in random order: tempo,
/// pitch, source width (past the bus too), effects coming and going, their knobs, block sizes. From the very
/// first block on, there is no warm-up here.
#[test]
fn live_changes_never_touch_the_allocator() {
    const RATE: f32 = 48_000.0;
    const MAX_SAMPLES: usize = 4_096;

    let effects: [fn() -> Box<dyn Effect>; 7] = [
        || Box::new(Equalizer::new(RATE)),
        || Box::new(Equalizer30::new(RATE)),
        || Box::new(Limiter::new(RATE)),
        || Box::new(PitchShift::new(RATE)),
        || Box::new(SmartMaster::new(RATE)),
        || Box::new(OwnCompressor::new(RATE)),
        || Box::new(AutoGain::new(RATE)),
    ];

    for bus in [1u16, 2, 8] {
        let mut mixer = MultiTrackMixer::with_buffer_size(RATE, bus, MAX_SAMPLES);
        let (mut ctl, rx) = command_channel(256, RATE, bus, MAX_SAMPLES);
        mixer.attach_command_receiver(rx);

        let tracks: Vec<_> = (0..3)
            .map(|_| {
                let (id, shared) = ctl.add_track().unwrap();
                ctl.set_track_source(id, Some(Box::new(SilenceSource)))
                    .unwrap();
                shared.set_state(TrackState::Playing);
                (id, shared)
            })
            .collect();

        let mut seed = 0x2545_f491u32;
        let mut roll = |n: u32| {
            seed ^= seed << 13;
            seed ^= seed >> 17;
            seed ^= seed << 5;
            seed % n
        };
        let mut out = vec![0.0f32; MAX_SAMPLES];
        let mut live = Vec::new();

        for round in 0..100 {
            let (id, shared) = &tracks[roll(3) as usize];
            let target = if roll(4) == 0 {
                MASTER_EFFECT_TARGET
            } else {
                *id
            };
            match roll(6) {
                0 => shared.set_tempo_ratio(0.5 + roll(151) as f32 * 0.01),
                1 => shared.set_pitch_semitones(roll(241) as f32 * 0.1 - 12.0),
                2 => ctl.set_source_channels(*id, 1 + roll(8) as u16).unwrap(),
                3 if live.len() < 8 => {
                    let fx = effects[roll(7) as usize]();
                    live.push((target, ctl.add_effect(target, fx).unwrap()));
                }
                4 if !live.is_empty() => {
                    let (target, fx) = live.swap_remove(roll(live.len() as u32) as usize);
                    ctl.remove_effect(target, fx).unwrap();
                }
                _ => {
                    for (target, fx) in &live {
                        let value = roll(41) as f32 - 20.0;
                        ctl.set_effect_param(*target, *fx, roll(92), value).unwrap();
                    }
                }
            }

            let frames = 1 + roll(MAX_SAMPLES as u32 / bus as u32) as usize;
            let allocs = count_allocs(|| mixer.mix(&mut out[..frames * bus as usize]));
            assert_eq!(allocs, 0, "{bus} channels, round {round}, {frames} frames");
            ctl.collect_retired();
        }
    }
}

/// A surround file lands on a stereo track that has its effects already. One effect at a time,
/// the random run above rarely gets to this.
#[test]
fn a_wider_source_never_touches_the_allocator() {
    const RATE: f32 = 48_000.0;
    let effects: [Box<dyn Effect>; 6] = [
        Box::new(AutoGain::new(RATE)),
        Box::new(Equalizer::new(RATE)),
        Box::new(Equalizer30::new(RATE)),
        Box::new(Limiter::new(RATE)),
        Box::new(PitchShift::new(RATE)),
        Box::new(SmartMaster::new(RATE)),
    ];

    for effect in effects {
        let kind = effect.effect_type();
        let mut mixer = MultiTrackMixer::with_buffer_size(RATE, 2, 1024);
        let (mut ctl, rx) = command_channel(64, RATE, 2, 1024);
        mixer.attach_command_receiver(rx);
        let mut out = [0.0f32; 1024];

        let (id, shared) = ctl.add_track().unwrap();
        ctl.set_track_source(id, Some(Box::new(SilenceSource)))
            .unwrap();
        let fx = ctl.add_effect(id, effect).unwrap();
        // A band up, a flat EQ doesn't run its filters.
        ctl.set_effect_param(id, fx, 5, 6.0).unwrap();
        shared.set_pitch_semitones(2.0);
        shared.set_state(TrackState::Playing);
        mixer.mix(&mut out);

        for channels in [6, 12, 2] {
            ctl.set_track_source_with_channels(id, Box::new(SilenceSource), channels)
                .unwrap();
            let allocs = count_allocs(|| (0..20).for_each(|_| mixer.mix(&mut out)));
            assert_eq!(allocs, 0, "{kind:?} on {channels} channels");
        }
    }
}
