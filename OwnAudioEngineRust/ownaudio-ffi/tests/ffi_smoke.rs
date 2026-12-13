/// FFI smoke tests — exercise the extern "C" surface directly from Rust.
///
/// These tests intentionally avoid any C# code; they validate that the ABI
/// layer itself is correct before the C# binding (step 4) is built.
///
/// Functions are linked via `rlib` so they are callable as ordinary Rust fns.
/// `unsafe` is used only where raw pointers are dereferenced inside callbacks.
use ownaudio_ffi::{
    error_code::OwnAudioErrorCode,
    ffi_config::{OwnAudioSampleFormat, OwnAudioStreamConfig},
    ffi_device::{
        ownaudio_v1_free_device_list, ownaudio_v1_list_input_devices,
        ownaudio_v1_list_output_devices, OwnAudioDeviceInfo,
    },
    ffi_stream::{
        ownaudio_v1_engine_create, ownaudio_v1_engine_destroy,
        ownaudio_v1_input_stream_get_callback_frames, ownaudio_v1_open_output_stream,
        ownaudio_v1_output_stream_destroy, ownaudio_v1_output_stream_get_callback_frames,
        ownaudio_v1_output_stream_pause, ownaudio_v1_output_stream_play,
    },
    handles::{OwnAudioEngineHandle, OwnAudioOutputStreamHandle},
};
use std::sync::{Mutex, MutexGuard, PoisonError};

/// Cargo runs these tests in parallel, and some devices take a single stream at a time (a card
/// on plain ALSA hw). Every test that touches the real device holds this for its whole run.
static DEVICE: Mutex<()> = Mutex::new(());

/// A failed test poisons the lock; the next ones can still have the device.
fn lock_device() -> MutexGuard<'static, ()> {
    DEVICE.lock().unwrap_or_else(PoisonError::into_inner)
}

// ---------------------------------------------------------------------------
// Null-safety tests — these must never panic
// ---------------------------------------------------------------------------

#[test]
fn engine_create_null_out_returns_null_pointer_error() {
    unsafe {
        let code = ownaudio_v1_engine_create(std::ptr::null_mut());
        assert_eq!(code, OwnAudioErrorCode::NullPointer as i32);
    }
}

#[test]
fn engine_destroy_null_is_safe() {
    unsafe {
        ownaudio_v1_engine_destroy(std::ptr::null_mut());
    }
}

#[test]
fn list_output_devices_null_out_returns_null_pointer_error() {
    unsafe {
        let mut count: usize = 0;
        let code = ownaudio_v1_list_output_devices(std::ptr::null_mut(), &mut count);
        assert_eq!(code, OwnAudioErrorCode::NullPointer as i32);
    }
}

#[test]
fn free_device_list_null_is_safe() {
    unsafe {
        ownaudio_v1_free_device_list(std::ptr::null_mut(), 0);
    }
}

#[test]
fn output_stream_play_null_is_invalid_handle() {
    unsafe {
        let code = ownaudio_v1_output_stream_play(std::ptr::null_mut());
        assert_eq!(code, OwnAudioErrorCode::InvalidHandle as i32);
    }
}

#[test]
fn output_stream_pause_null_is_invalid_handle() {
    unsafe {
        let code = ownaudio_v1_output_stream_pause(std::ptr::null_mut());
        assert_eq!(code, OwnAudioErrorCode::InvalidHandle as i32);
    }
}

#[test]
fn callback_frames_rejects_bad_pointers() {
    unsafe {
        let mut frames: u32 = 7;
        assert_eq!(
            ownaudio_v1_output_stream_get_callback_frames(std::ptr::null_mut(), &mut frames),
            OwnAudioErrorCode::InvalidHandle as i32
        );
        assert_eq!(
            ownaudio_v1_input_stream_get_callback_frames(std::ptr::null_mut(), &mut frames),
            OwnAudioErrorCode::InvalidHandle as i32
        );
        assert_eq!(
            ownaudio_v1_output_stream_get_callback_frames(
                std::ptr::null_mut(),
                std::ptr::null_mut()
            ),
            OwnAudioErrorCode::NullPointer as i32
        );
    }
}

#[test]
fn output_stream_destroy_null_is_safe() {
    unsafe {
        ownaudio_v1_output_stream_destroy(std::ptr::null_mut());
    }
}

// ---------------------------------------------------------------------------
// Engine lifecycle smoke test
// ---------------------------------------------------------------------------

#[test]
fn engine_create_and_destroy_smoke() {
    unsafe {
        let mut handle: *mut OwnAudioEngineHandle = std::ptr::null_mut();
        let code = ownaudio_v1_engine_create(&mut handle);
        assert_eq!(
            code,
            OwnAudioErrorCode::Success as i32,
            "engine_create failed"
        );
        assert!(
            !handle.is_null(),
            "engine handle must not be null on success"
        );
        ownaudio_v1_engine_destroy(handle);
    }
}

// ---------------------------------------------------------------------------
// Device enumeration smoke tests
// ---------------------------------------------------------------------------

#[test]
fn list_output_devices_smoke() {
    let _device = lock_device();
    unsafe {
        let mut devices: *mut OwnAudioDeviceInfo = std::ptr::null_mut();
        let mut count: usize = 0;
        let code = ownaudio_v1_list_output_devices(&mut devices, &mut count);
        assert_eq!(
            code,
            OwnAudioErrorCode::Success as i32,
            "list_output_devices failed"
        );
        // count == 0 is valid on headless CI; just ensure no crash.
        ownaudio_v1_free_device_list(devices, count);
    }
}

#[test]
fn list_input_devices_smoke() {
    let _device = lock_device();
    unsafe {
        let mut devices: *mut OwnAudioDeviceInfo = std::ptr::null_mut();
        let mut count: usize = 0;
        let code = ownaudio_v1_list_input_devices(&mut devices, &mut count);
        assert_eq!(
            code,
            OwnAudioErrorCode::Success as i32,
            "list_input_devices failed"
        );
        ownaudio_v1_free_device_list(devices, count);
    }
}

// ---------------------------------------------------------------------------
// Output stream lifecycle smoke test
// ---------------------------------------------------------------------------

/// Silent-output stream: create engine → open stream → play → pause → destroy.
///
/// Requires a real audio device.  On headless CI the `open_output_stream` call
/// will return `DeviceNotFound` / `UnsupportedConfig` / `StreamBuildFailed`,
/// which the test treats as expected non-panic outcomes.
#[test]
fn output_stream_create_play_pause_destroy_smoke() {
    let _device = lock_device();
    unsafe {
        let mut engine: *mut OwnAudioEngineHandle = std::ptr::null_mut();
        let code = ownaudio_v1_engine_create(&mut engine);
        assert_eq!(code, OwnAudioErrorCode::Success as i32);

        let config = OwnAudioStreamConfig {
            sample_rate: 48_000,
            channels: 2,
            sample_format: OwnAudioSampleFormat::F32,
            buffer_size_frames: 0,
        };

        unsafe extern "C" fn silence_callback(
            buffer: *mut f32,
            frame_count: usize,
            channels: u16,
            _user_data: *mut std::os::raw::c_void,
        ) {
            let len = frame_count * channels as usize;
            // SAFETY: buffer and len are provided by the audio engine.
            let slice = unsafe { std::slice::from_raw_parts_mut(buffer, len) };
            slice.fill(0.0);
        }

        let mut stream: *mut OwnAudioOutputStreamHandle = std::ptr::null_mut();
        let open_code = ownaudio_v1_open_output_stream(
            engine,
            std::ptr::null(), // use default device
            &config,
            Some(silence_callback),
            std::ptr::null_mut(),
            &mut stream,
        );

        if open_code == OwnAudioErrorCode::Success as i32 {
            assert!(!stream.is_null());

            let play_code = ownaudio_v1_output_stream_play(stream);
            assert_eq!(play_code, OwnAudioErrorCode::Success as i32);

            std::thread::sleep(std::time::Duration::from_millis(100));

            let pause_code = ownaudio_v1_output_stream_pause(stream);
            assert_eq!(pause_code, OwnAudioErrorCode::Success as i32);

            ownaudio_v1_output_stream_destroy(stream);
        } else {
            // No audio device available (headless CI) — not a failure.
            let allowed = [
                OwnAudioErrorCode::DeviceNotFound as i32,
                OwnAudioErrorCode::UnsupportedConfig as i32,
                OwnAudioErrorCode::StreamBuildFailed as i32,
            ];
            assert!(
                allowed.contains(&open_code),
                "unexpected error code {open_code} when no audio device available"
            );
        }

        ownaudio_v1_engine_destroy(engine);
    }
}

// ---------------------------------------------------------------------------
// Track-source feed (ring buffer) tests
// ---------------------------------------------------------------------------

mod track_source {
    use ownaudio_ffi::error_code::ownaudio_v1_last_error_message;
    use ownaudio_ffi::error_code::OwnAudioErrorCode;
    use ownaudio_ffi::ffi_capture::{
        ownaudio_v1_capture_channel_count, ownaudio_v1_capture_close, ownaudio_v1_capture_pause,
        ownaudio_v1_capture_play, ownaudio_v1_track_attach_capture,
        ownaudio_v1_track_detach_capture,
    };
    use ownaudio_ffi::ffi_config::{OwnAudioSampleFormat, OwnAudioStreamConfig};
    use ownaudio_ffi::ffi_source::{
        ownaudio_v1_track_clear_source, ownaudio_v1_track_set_ring_source,
        ownaudio_v1_track_source_destroy, ownaudio_v1_track_source_free_samples,
        ownaudio_v1_track_source_write,
    };
    use ownaudio_ffi::ffi_stream::{
        ownaudio_v1_engine_create, ownaudio_v1_engine_destroy,
        ownaudio_v1_mixer_open_output_stream, ownaudio_v1_output_stream_destroy,
        ownaudio_v1_output_stream_play,
    };
    use ownaudio_ffi::ffi_track::{
        ownaudio_v1_mixer_create, ownaudio_v1_mixer_destroy, ownaudio_v1_mixer_get_master_peaks,
        ownaudio_v1_mixer_pause_all, ownaudio_v1_mixer_play_all, ownaudio_v1_mixer_set_master_gain,
        ownaudio_v1_mixer_set_master_pan, ownaudio_v1_mixer_stop_all,
        ownaudio_v1_track_clear_output_channel_map, ownaudio_v1_track_create,
        ownaudio_v1_track_destroy, ownaudio_v1_track_get_peaks,
        ownaudio_v1_track_get_rendered_content_frames, ownaudio_v1_track_get_rendered_frames,
        ownaudio_v1_track_remove, ownaudio_v1_track_reset_position, ownaudio_v1_track_set_gain,
        ownaudio_v1_track_set_output_channel_map, ownaudio_v1_track_set_pan,
        ownaudio_v1_track_set_start_delay_frames,
    };
    use ownaudio_ffi::ffi_track::{
        ownaudio_v1_mixer_set_master_channel_scope, ownaudio_v1_track_clear_output_route,
        ownaudio_v1_track_set_output_route, ownaudio_v1_track_set_source_channels,
    };
    use ownaudio_ffi::handles::{
        OwnAudioEngineHandle, OwnAudioMixerHandle, OwnAudioOutputStreamHandle, OwnAudioTrackHandle,
        OwnAudioTrackSourceHandle,
    };

    #[test]
    fn transport_all_null_handle_is_invalid_handle() {
        unsafe {
            assert_eq!(
                ownaudio_v1_mixer_pause_all(std::ptr::null_mut()),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_mixer_stop_all(std::ptr::null_mut()),
                OwnAudioErrorCode::InvalidHandle as i32
            );
        }
    }

    /// Four threads adding and removing tracks on one mixer handle, which is what the
    /// managed side does without ever saying so: a UI thread loading a file while a
    /// thread-pool worker takes the transport's sources back off. Before the handle had
    /// a lock, two of them met inside `MixerController` with a `&mut` each and dropped a
    /// removed track's ring buffer twice — a segfault hours into a run, never in a short
    /// test.
    ///
    /// The stream is what makes it a real reproduction rather than a lock-contention
    /// test: without an audio thread draining the command queue nothing is ever retired,
    /// so there is nothing to drop twice. Where there is no device (CI) the test still
    /// runs, just without that half.
    #[test]
    fn mixer_handle_survives_concurrent_track_churn() {
        let _device = crate::lock_device();
        struct Handle(*mut OwnAudioMixerHandle);
        unsafe impl Send for Handle {}

        let mut engine: *mut OwnAudioEngineHandle = std::ptr::null_mut();
        let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
        let mut stream: *mut OwnAudioOutputStreamHandle = std::ptr::null_mut();

        unsafe {
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 2, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_engine_create(&mut engine),
                OwnAudioErrorCode::Success as i32
            );

            let config = OwnAudioStreamConfig {
                sample_rate: 48_000,
                channels: 2,
                sample_format: OwnAudioSampleFormat::F32,
                buffer_size_frames: 0,
            };

            if ownaudio_v1_mixer_open_output_stream(
                engine,
                mixer,
                std::ptr::null(),
                &config,
                &mut stream,
            ) == OwnAudioErrorCode::Success as i32
            {
                ownaudio_v1_output_stream_play(stream);
            }
        }

        let threads: Vec<_> = (0..4)
            .map(|_| {
                let handle = Handle(mixer);
                std::thread::spawn(move || {
                    let mixer = handle;
                    for _ in 0..40 {
                        let mut track: *mut OwnAudioTrackHandle = std::ptr::null_mut();
                        unsafe {
                            if ownaudio_v1_track_create(mixer.0, &mut track)
                                != OwnAudioErrorCode::Success as i32
                            {
                                continue;
                            }
                            ownaudio_v1_track_remove(mixer.0, track);
                            ownaudio_v1_track_destroy(track);
                        }
                    }
                })
            })
            .collect();

        for t in threads {
            t.join().expect("a churn thread panicked");
        }

        unsafe {
            ownaudio_v1_output_stream_destroy(stream);
            ownaudio_v1_mixer_destroy(mixer);
            ownaudio_v1_engine_destroy(engine);
        }
    }

    /// A device switch under a live session: the first stream goes, the mixer comes back with
    /// its tracks and opens again. While the first one lives a second is refused.
    #[test]
    fn mixer_opens_again_after_its_stream_is_gone() {
        let _device = crate::lock_device();
        let config = OwnAudioStreamConfig {
            sample_rate: 48_000,
            channels: 2,
            sample_format: OwnAudioSampleFormat::F32,
            buffer_size_frames: 0,
        };

        let mut engine: *mut OwnAudioEngineHandle = std::ptr::null_mut();
        let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
        let mut stream: *mut OwnAudioOutputStreamHandle = std::ptr::null_mut();

        unsafe {
            ownaudio_v1_mixer_create(48_000.0, 2, &mut mixer);
            ownaudio_v1_engine_create(&mut engine);

            let mut open = |device: *const std::os::raw::c_char| {
                ownaudio_v1_mixer_open_output_stream(engine, mixer, device, &config, &mut stream)
            };

            // A device that isn't there must not cost us the mixer either
            let gone = std::ffi::CString::new("no such device").unwrap();
            assert_ne!(open(gone.as_ptr()), OwnAudioErrorCode::Success as i32);

            // No device on CI, nothing to switch then
            if open(std::ptr::null()) == OwnAudioErrorCode::Success as i32 {
                assert_eq!(
                    open(std::ptr::null()),
                    OwnAudioErrorCode::InvalidHandle as i32
                );

                ownaudio_v1_output_stream_destroy(stream);
                assert_eq!(
                    ownaudio_v1_mixer_open_output_stream(
                        engine,
                        mixer,
                        std::ptr::null(),
                        &config,
                        &mut stream
                    ),
                    OwnAudioErrorCode::Success as i32
                );
            }

            ownaudio_v1_output_stream_destroy(stream);
            ownaudio_v1_mixer_destroy(mixer);
            ownaudio_v1_engine_destroy(engine);
        }
    }

    #[test]
    fn mixer_play_pause_stop_all_smoke() {
        unsafe {
            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 2, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );

            let mut track_a: *mut OwnAudioTrackHandle = std::ptr::null_mut();
            let mut track_b: *mut OwnAudioTrackHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_create(mixer, &mut track_a),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_track_create(mixer, &mut track_b),
                OwnAudioErrorCode::Success as i32
            );

            assert_eq!(
                ownaudio_v1_mixer_play_all(mixer),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_mixer_pause_all(mixer),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_mixer_stop_all(mixer),
                OwnAudioErrorCode::Success as i32
            );

            ownaudio_v1_track_destroy(track_a);
            ownaudio_v1_track_destroy(track_b);
            ownaudio_v1_mixer_destroy(mixer);
        }
    }

    #[test]
    fn output_route_and_source_channels_smoke() {
        unsafe {
            // Null handles are rejected before anything is dereferenced.
            let route: [i32; 4] = [0, -1, 0, 1];
            assert_eq!(
                ownaudio_v1_track_set_output_route(
                    std::ptr::null_mut(),
                    route.as_ptr(),
                    std::ptr::null(),
                    route.len()
                ),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_track_clear_output_route(std::ptr::null_mut()),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_track_set_source_channels(std::ptr::null_mut(), 2),
                OwnAudioErrorCode::InvalidHandle as i32
            );

            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 4, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );
            let mut track: *mut OwnAudioTrackHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_create(mixer, &mut track),
                OwnAudioErrorCode::Success as i32
            );

            let gains: [f32; 4] = [1.0, 1.0, 0.5, 1.0];
            assert_eq!(
                ownaudio_v1_track_set_output_route(
                    track,
                    route.as_ptr(),
                    gains.as_ptr(),
                    route.len()
                ),
                OwnAudioErrorCode::Success as i32
            );
            // Null gains mean unity, and a positive length with a null map is a null-pointer error.
            assert_eq!(
                ownaudio_v1_track_set_output_route(
                    track,
                    route.as_ptr(),
                    std::ptr::null(),
                    route.len()
                ),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_track_set_output_route(track, std::ptr::null(), std::ptr::null(), 2),
                OwnAudioErrorCode::NullPointer as i32
            );
            // Both ways of clearing.
            assert_eq!(
                ownaudio_v1_track_set_output_route(track, std::ptr::null(), std::ptr::null(), 0),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_track_clear_output_route(track),
                OwnAudioErrorCode::Success as i32
            );

            assert_eq!(
                ownaudio_v1_track_set_source_channels(track, 2),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_track_set_source_channels(track, 0),
                OwnAudioErrorCode::Success as i32
            );

            ownaudio_v1_track_destroy(track);
            ownaudio_v1_mixer_destroy(mixer);
        }
    }

    #[test]
    fn output_route_rejects_what_it_cannot_render() {
        unsafe {
            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 4, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );
            let mut track: *mut OwnAudioTrackHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_create(mixer, &mut track),
                OwnAudioErrorCode::Success as i32
            );

            // Past the engine's routable reach.
            let long_route = [0i32; 17];
            assert_eq!(
                ownaudio_v1_track_set_output_route(
                    track,
                    long_route.as_ptr(),
                    std::ptr::null(),
                    long_route.len()
                ),
                OwnAudioErrorCode::UnsupportedConfig as i32
            );
            assert!(!ownaudio_v1_last_error_message().is_null());

            // Naming a source channel a stereo track has not got.
            assert_eq!(
                ownaudio_v1_track_set_source_channels(track, 2),
                OwnAudioErrorCode::Success as i32
            );
            let too_wide: [i32; 4] = [0, 1, 2, 0];
            assert_eq!(
                ownaudio_v1_track_set_output_route(
                    track,
                    too_wide.as_ptr(),
                    std::ptr::null(),
                    too_wide.len()
                ),
                OwnAudioErrorCode::UnsupportedConfig as i32
            );

            // A gain that would spread NaN across the whole bus.
            let route: [i32; 2] = [0, 1];
            let poisoned: [f32; 2] = [1.0, f32::NAN];
            assert_eq!(
                ownaudio_v1_track_set_output_route(
                    track,
                    route.as_ptr(),
                    poisoned.as_ptr(),
                    route.len()
                ),
                OwnAudioErrorCode::UnsupportedConfig as i32
            );

            // What the track can render still goes through.
            assert_eq!(
                ownaudio_v1_track_set_output_route(
                    track,
                    route.as_ptr(),
                    std::ptr::null(),
                    route.len()
                ),
                OwnAudioErrorCode::Success as i32
            );

            ownaudio_v1_track_destroy(track);
            ownaudio_v1_mixer_destroy(mixer);
        }
    }

    #[test]
    fn master_channel_scope_smoke() {
        unsafe {
            let scope: [u32; 2] = [0, 1];
            assert_eq!(
                ownaudio_v1_mixer_set_master_channel_scope(
                    std::ptr::null_mut(),
                    scope.as_ptr(),
                    scope.len()
                ),
                OwnAudioErrorCode::InvalidHandle as i32
            );

            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 4, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );

            assert_eq!(
                ownaudio_v1_mixer_set_master_channel_scope(mixer, scope.as_ptr(), scope.len()),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_mixer_set_master_channel_scope(mixer, std::ptr::null(), 2),
                OwnAudioErrorCode::NullPointer as i32
            );
            // len == 0 hands the whole bus back to the master stage.
            assert_eq!(
                ownaudio_v1_mixer_set_master_channel_scope(mixer, std::ptr::null(), 0),
                OwnAudioErrorCode::Success as i32
            );

            ownaudio_v1_mixer_destroy(mixer);
        }
    }

    #[test]
    fn capture_bridge_rejects_bad_handles_without_a_device() {
        // No audio hardware in CI, so this only proves the guards: every capture entry point
        // must refuse a null handle rather than dereference it, and closing null is a no-op.
        unsafe {
            let mut channels: u16 = 0;
            assert_eq!(
                ownaudio_v1_capture_channel_count(std::ptr::null_mut(), &mut channels),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_capture_play(std::ptr::null_mut()),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_capture_pause(std::ptr::null_mut()),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_track_detach_capture(std::ptr::null_mut(), std::ptr::null_mut()),
                OwnAudioErrorCode::InvalidHandle as i32
            );

            let map: [u32; 2] = [0, 1];
            assert_eq!(
                ownaudio_v1_track_attach_capture(
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    map.as_ptr(),
                    map.len()
                ),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_track_attach_capture(
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null(),
                    2
                ),
                OwnAudioErrorCode::NullPointer as i32
            );

            ownaudio_v1_capture_close(std::ptr::null_mut());
        }
    }

    #[test]
    fn output_channel_map_set_and_clear_smoke() {
        unsafe {
            // A null track handle is rejected by both routing entry points.
            assert_eq!(
                ownaudio_v1_track_clear_output_channel_map(std::ptr::null_mut()),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            let empty: [u32; 0] = [];
            assert_eq!(
                ownaudio_v1_track_set_output_channel_map(std::ptr::null_mut(), empty.as_ptr(), 0),
                OwnAudioErrorCode::InvalidHandle as i32
            );

            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 4, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );
            let mut track: *mut OwnAudioTrackHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_create(mixer, &mut track),
                OwnAudioErrorCode::Success as i32
            );

            // Install, then clear via both len==0 and the dedicated clear entry point.
            let map: [u32; 2] = [2, 3];
            assert_eq!(
                ownaudio_v1_track_set_output_channel_map(track, map.as_ptr(), map.len()),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_track_set_output_channel_map(track, std::ptr::null(), 0),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_track_clear_output_channel_map(track),
                OwnAudioErrorCode::Success as i32
            );

            // A non-null map pointer with a positive length that is out of range is still accepted
            // (entries beyond the mixer's channel count are simply ignored at render time).
            assert_eq!(
                ownaudio_v1_track_set_output_channel_map(track, map.as_ptr(), map.len()),
                OwnAudioErrorCode::Success as i32
            );

            ownaudio_v1_track_destroy(track);
            ownaudio_v1_mixer_destroy(mixer);
        }
    }

    #[test]
    fn master_gain_and_metering_contract_smoke() {
        unsafe {
            // Null handle → InvalidHandle; null out-pointers → NullPointer.
            assert_eq!(
                ownaudio_v1_mixer_set_master_gain(std::ptr::null_mut(), 0.5),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            let mut l = 9.0f32;
            let mut r = 9.0f32;
            assert_eq!(
                ownaudio_v1_mixer_get_master_peaks(std::ptr::null_mut(), &mut l, &mut r),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_track_get_peaks(std::ptr::null_mut(), &mut l, &mut r),
                OwnAudioErrorCode::InvalidHandle as i32
            );

            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 2, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );
            let mut track: *mut OwnAudioTrackHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_create(mixer, &mut track),
                OwnAudioErrorCode::Success as i32
            );

            assert_eq!(
                ownaudio_v1_mixer_get_master_peaks(mixer, std::ptr::null_mut(), &mut r),
                OwnAudioErrorCode::NullPointer as i32
            );
            assert_eq!(
                ownaudio_v1_track_get_peaks(track, &mut l, std::ptr::null_mut()),
                OwnAudioErrorCode::NullPointer as i32
            );

            // Setting the master gain succeeds; a fresh mixer/track reports zero peaks.
            assert_eq!(
                ownaudio_v1_mixer_set_master_gain(mixer, 0.5),
                OwnAudioErrorCode::Success as i32
            );

            // Pan: null handle → InvalidHandle; real handles accept the request (values are
            // clamped internally, so an out-of-range request still succeeds).
            assert_eq!(
                ownaudio_v1_mixer_set_master_pan(std::ptr::null_mut(), -0.5),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_track_set_pan(std::ptr::null_mut(), 0.5),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_mixer_set_master_pan(mixer, -0.75),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_track_set_gain(track, 0.8),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_track_set_pan(track, 2.0),
                OwnAudioErrorCode::Success as i32
            );
            let (mut ml, mut mr) = (9.0f32, 9.0f32);
            assert_eq!(
                ownaudio_v1_mixer_get_master_peaks(mixer, &mut ml, &mut mr),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!((ml, mr), (0.0, 0.0));
            let (mut tl, mut tr) = (9.0f32, 9.0f32);
            assert_eq!(
                ownaudio_v1_track_get_peaks(track, &mut tl, &mut tr),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!((tl, tr), (0.0, 0.0));

            // Start-delay: null handle → InvalidHandle; a real track accepts the request.
            assert_eq!(
                ownaudio_v1_track_set_start_delay_frames(std::ptr::null_mut(), 100),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_track_set_start_delay_frames(track, 4096),
                OwnAudioErrorCode::Success as i32
            );

            ownaudio_v1_track_destroy(track);
            ownaudio_v1_mixer_destroy(mixer);
        }
    }

    #[test]
    fn get_rendered_frames_contract_smoke() {
        unsafe {
            // Null handle → InvalidHandle; null out-pointer → NullPointer.
            let mut frames: u64 = 999;
            assert_eq!(
                ownaudio_v1_track_get_rendered_frames(std::ptr::null_mut(), &mut frames),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_track_reset_position(std::ptr::null_mut()),
                OwnAudioErrorCode::InvalidHandle as i32
            );

            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 2, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );
            let mut track: *mut OwnAudioTrackHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_create(mixer, &mut track),
                OwnAudioErrorCode::Success as i32
            );

            assert_eq!(
                ownaudio_v1_track_get_rendered_frames(track, std::ptr::null_mut()),
                OwnAudioErrorCode::NullPointer as i32
            );

            // Content-frame accessor mirrors the rendered-frame accessor's null contract.
            let mut content: f64 = 999.0;
            assert_eq!(
                ownaudio_v1_track_get_rendered_content_frames(std::ptr::null_mut(), &mut content),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_track_get_rendered_content_frames(track, std::ptr::null_mut()),
                OwnAudioErrorCode::NullPointer as i32
            );

            // A fresh track has rendered nothing yet; reset keeps it at zero.
            let mut frames: u64 = 42;
            assert_eq!(
                ownaudio_v1_track_get_rendered_frames(track, &mut frames),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(frames, 0);

            let mut content: f64 = 42.0;
            assert_eq!(
                ownaudio_v1_track_get_rendered_content_frames(track, &mut content),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(content, 0.0);

            assert_eq!(
                ownaudio_v1_track_reset_position(track),
                OwnAudioErrorCode::Success as i32
            );
            let mut frames: u64 = 42;
            assert_eq!(
                ownaudio_v1_track_get_rendered_frames(track, &mut frames),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(frames, 0);
            let mut content: f64 = 42.0;
            assert_eq!(
                ownaudio_v1_track_get_rendered_content_frames(track, &mut content),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(content, 0.0);

            ownaudio_v1_track_destroy(track);
            ownaudio_v1_mixer_destroy(mixer);
        }
    }

    #[test]
    fn write_null_handle_is_null_pointer() {
        unsafe {
            let mut written: usize = 123;
            let samples = [0.0f32; 4];
            let code = ownaudio_v1_track_source_write(
                std::ptr::null_mut(),
                samples.as_ptr(),
                samples.len(),
                &mut written,
            );
            assert_eq!(code, OwnAudioErrorCode::NullPointer as i32);
        }
    }

    #[test]
    fn destroy_null_is_safe() {
        unsafe {
            ownaudio_v1_track_source_destroy(std::ptr::null_mut());
        }
    }

    #[test]
    fn set_ring_source_write_and_free_smoke() {
        unsafe {
            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 2, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );
            assert!(!mixer.is_null());

            let mut track: *mut OwnAudioTrackHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_create(mixer, &mut track),
                OwnAudioErrorCode::Success as i32
            );

            let mut source: *mut OwnAudioTrackSourceHandle = std::ptr::null_mut();
            let cap = 8usize;
            assert_eq!(
                ownaudio_v1_track_set_ring_source(mixer, track, cap, &mut source),
                OwnAudioErrorCode::Success as i32
            );
            assert!(!source.is_null());

            // The empty ring exposes its full capacity as free.
            let mut free: usize = 0;
            assert_eq!(
                ownaudio_v1_track_source_free_samples(source, &mut free),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(free, cap);

            // Writing more than fits accepts only the capacity, reports it back.
            let data = [1.0f32; 16];
            let mut written: usize = 0;
            assert_eq!(
                ownaudio_v1_track_source_write(source, data.as_ptr(), data.len(), &mut written),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(written, cap);

            // Now full: zero free, next write accepts nothing.
            assert_eq!(
                ownaudio_v1_track_source_free_samples(source, &mut free),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(free, 0);
            assert_eq!(
                ownaudio_v1_track_source_write(source, data.as_ptr(), data.len(), &mut written),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(written, 0);

            // Clearing the source and re-installing is accepted.
            assert_eq!(
                ownaudio_v1_track_clear_source(mixer, track),
                OwnAudioErrorCode::Success as i32
            );

            ownaudio_v1_track_source_destroy(source);
            ownaudio_v1_track_destroy(track);
            ownaudio_v1_mixer_destroy(mixer);
        }
    }
}

// ---------------------------------------------------------------------------
// File-backed track source tests
// ---------------------------------------------------------------------------

mod file_source {
    use ownaudio_ffi::error_code::OwnAudioErrorCode;
    use ownaudio_ffi::ffi_file_source::{
        ownaudio_v1_file_source_destroy, ownaudio_v1_file_source_get_round_frames,
        ownaudio_v1_file_source_is_finished, ownaudio_v1_file_source_seek,
        ownaudio_v1_file_source_set_loop, ownaudio_v1_track_open_file,
    };
    use ownaudio_ffi::ffi_source::ownaudio_v1_track_clear_source;
    use ownaudio_ffi::ffi_track::{
        ownaudio_v1_mixer_create, ownaudio_v1_mixer_destroy, ownaudio_v1_track_create,
        ownaudio_v1_track_destroy,
    };
    use ownaudio_ffi::handles::{
        OwnAudioFileSourceHandle, OwnAudioMixerHandle, OwnAudioTrackHandle,
    };
    use std::ffi::CString;
    use std::io::Write;
    use std::path::PathBuf;

    /// Writes a short stereo 16-bit PCM WAV to a unique temp path and returns it.
    /// Removed on drop.
    pub(super) struct TempWav {
        path: PathBuf,
    }

    impl TempWav {
        pub(super) fn new(frames: usize) -> Self {
            use std::sync::atomic::{AtomicU64, Ordering};
            static COUNTER: AtomicU64 = AtomicU64::new(0);
            let id = COUNTER.fetch_add(1, Ordering::Relaxed);
            let path = std::env::temp_dir().join(format!(
                "ownaudio_ffi_test_{}_{}.wav",
                std::process::id(),
                id
            ));

            let channels: u16 = 2;
            let sample_rate: u32 = 44_100;
            let interleaved: Vec<i16> = vec![1_000i16; frames * channels as usize];
            let data_len = (interleaved.len() * 2) as u32;
            let byte_rate = sample_rate * channels as u32 * 2;
            let block_align = channels * 2;

            let mut buf: Vec<u8> = Vec::with_capacity(44 + data_len as usize);
            buf.extend_from_slice(b"RIFF");
            buf.extend_from_slice(&(36 + data_len).to_le_bytes());
            buf.extend_from_slice(b"WAVE");
            buf.extend_from_slice(b"fmt ");
            buf.extend_from_slice(&16u32.to_le_bytes());
            buf.extend_from_slice(&1u16.to_le_bytes()); // PCM
            buf.extend_from_slice(&channels.to_le_bytes());
            buf.extend_from_slice(&sample_rate.to_le_bytes());
            buf.extend_from_slice(&byte_rate.to_le_bytes());
            buf.extend_from_slice(&block_align.to_le_bytes());
            buf.extend_from_slice(&16u16.to_le_bytes());
            buf.extend_from_slice(b"data");
            buf.extend_from_slice(&data_len.to_le_bytes());
            for &s in &interleaved {
                buf.extend_from_slice(&s.to_le_bytes());
            }

            let mut file = std::fs::File::create(&path).expect("create temp wav");
            file.write_all(&buf).expect("write temp wav");
            file.flush().expect("flush temp wav");

            TempWav { path }
        }

        pub(super) fn c_path(&self) -> CString {
            CString::new(self.path.to_str().unwrap()).unwrap()
        }

        pub(super) fn bytes(&self) -> Vec<u8> {
            std::fs::read(&self.path).unwrap()
        }
    }

    impl Drop for TempWav {
        fn drop(&mut self) {
            let _ = std::fs::remove_file(&self.path);
        }
    }

    #[test]
    fn control_null_handles_are_invalid() {
        unsafe {
            assert_eq!(
                ownaudio_v1_file_source_set_loop(std::ptr::null_mut(), 1),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_file_source_seek(std::ptr::null_mut(), 0),
                OwnAudioErrorCode::InvalidHandle as i32
            );

            let mut finished: u8 = 9;
            assert_eq!(
                ownaudio_v1_file_source_is_finished(std::ptr::null_mut(), &mut finished),
                OwnAudioErrorCode::InvalidHandle as i32
            );
        }
    }

    #[test]
    fn is_finished_null_out_is_null_pointer() {
        unsafe {
            // A null out-pointer is reported before the handle is even examined.
            assert_eq!(
                ownaudio_v1_file_source_is_finished(std::ptr::null_mut(), std::ptr::null_mut()),
                OwnAudioErrorCode::NullPointer as i32
            );
        }
    }

    #[test]
    fn destroy_null_is_safe() {
        unsafe {
            ownaudio_v1_file_source_destroy(std::ptr::null_mut());
        }
    }

    #[test]
    fn open_file_null_args_are_null_pointer() {
        unsafe {
            let mut source: *mut OwnAudioFileSourceHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_open_file(
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null(),
                    44_100,
                    2,
                    0,
                    &mut source,
                ),
                OwnAudioErrorCode::NullPointer as i32
            );
        }
    }

    #[test]
    fn open_file_control_and_teardown_smoke() {
        unsafe {
            let wav = TempWav::new(4_000);
            let path = wav.c_path();

            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(44_100.0, 2, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );
            let mut track: *mut OwnAudioTrackHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_create(mixer, &mut track),
                OwnAudioErrorCode::Success as i32
            );

            let mut source: *mut OwnAudioFileSourceHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_open_file(
                    mixer,
                    track,
                    path.as_ptr(),
                    44_100,
                    2,
                    8_192,
                    &mut source
                ),
                OwnAudioErrorCode::Success as i32
            );
            assert!(!source.is_null());

            // A freshly opened source is not finished, and the control calls succeed.
            let mut finished: u8 = 9;
            assert_eq!(
                ownaudio_v1_file_source_is_finished(source, &mut finished),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(finished, 0);

            let mut round: u64 = 9;
            assert_eq!(
                ownaudio_v1_file_source_get_round_frames(source, &mut round),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(round, 0, "no round is over yet");
            assert_eq!(
                ownaudio_v1_file_source_get_round_frames(source, std::ptr::null_mut()),
                OwnAudioErrorCode::NullPointer as i32
            );

            assert_eq!(
                ownaudio_v1_file_source_set_loop(source, 1),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_file_source_seek(source, 1_000),
                OwnAudioErrorCode::Success as i32
            );

            // Tear down in the documented order: clear the track's source (retires the
            // decoding source off the audio thread), then destroy the control handle.
            assert_eq!(
                ownaudio_v1_track_clear_source(mixer, track),
                OwnAudioErrorCode::Success as i32
            );
            ownaudio_v1_file_source_destroy(source);
            ownaudio_v1_track_destroy(track);
            ownaudio_v1_mixer_destroy(mixer);
        }
    }
}

// ---------------------------------------------------------------------------
// Encoded media in memory
// ---------------------------------------------------------------------------

mod media {
    use super::file_source::TempWav;
    use ownaudio_ffi::error_code::OwnAudioErrorCode;
    use ownaudio_ffi::ffi_decoder::{
        ownaudio_v1_decoder_destroy, ownaudio_v1_decoder_get_stream_info,
        ownaudio_v1_decoder_open_media, ownaudio_v1_decoder_read, OwnAudioStreamInfo,
    };
    use ownaudio_ffi::ffi_file_source::{
        ownaudio_v1_file_source_destroy, ownaudio_v1_file_source_is_finished,
        ownaudio_v1_track_open_media,
    };
    use ownaudio_ffi::ffi_media::{ownaudio_v1_media_create, ownaudio_v1_media_destroy};
    use ownaudio_ffi::ffi_source::ownaudio_v1_track_clear_source;
    use ownaudio_ffi::ffi_track::{
        ownaudio_v1_mixer_create, ownaudio_v1_mixer_destroy, ownaudio_v1_track_create,
        ownaudio_v1_track_destroy,
    };
    use ownaudio_ffi::handles::{
        OwnAudioDecoderHandle, OwnAudioFileSourceHandle, OwnAudioMediaHandle, OwnAudioMixerHandle,
        OwnAudioTrackHandle,
    };

    unsafe fn media_of(bytes: &[u8]) -> *mut OwnAudioMediaHandle {
        let mut media = std::ptr::null_mut();
        assert_eq!(
            ownaudio_v1_media_create(bytes.as_ptr(), bytes.len(), c"wav".as_ptr(), &mut media),
            OwnAudioErrorCode::Success as i32
        );
        media
    }

    #[test]
    fn create_rejects_null_and_empty() {
        unsafe {
            let mut media = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_media_create(std::ptr::null(), 10, std::ptr::null(), &mut media),
                OwnAudioErrorCode::NullPointer as i32
            );
            assert_eq!(
                ownaudio_v1_media_create([1u8].as_ptr(), 0, std::ptr::null(), &mut media),
                OwnAudioErrorCode::DecoderOpenFailed as i32
            );
            ownaudio_v1_media_destroy(std::ptr::null_mut());
        }
    }

    #[test]
    fn opens_from_null_media_are_null_pointer() {
        unsafe {
            let mut decoder: *mut OwnAudioDecoderHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_decoder_open_media(std::ptr::null_mut(), 0, 0, 0.0, &mut decoder),
                OwnAudioErrorCode::NullPointer as i32
            );
        }
    }

    /// The decoder keeps its own share, so the media handle can go before a single read.
    #[test]
    fn decoder_outlives_its_media_handle() {
        unsafe {
            let wav = TempWav::new(4_000);
            let media = media_of(&wav.bytes());
            drop(wav);

            let mut decoder: *mut OwnAudioDecoderHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_decoder_open_media(media, 0, 0, 0.0, &mut decoder),
                OwnAudioErrorCode::Success as i32
            );
            ownaudio_v1_media_destroy(media);

            let mut info = std::mem::zeroed::<OwnAudioStreamInfo>();
            assert_eq!(
                ownaudio_v1_decoder_get_stream_info(decoder, &mut info),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!((info.channels, info.sample_rate), (2, 44_100));

            let mut buf = vec![0.0f32; 1024];
            let mut got = 0usize;
            for _ in 0..500 {
                let mut written = 0usize;
                ownaudio_v1_decoder_read(decoder, buf.as_mut_ptr(), buf.len(), &mut written);
                got += written;
                if got > 0 {
                    break;
                }
                std::thread::sleep(std::time::Duration::from_millis(2));
            }
            assert!(got > 0, "nothing decoded out of memory");

            ownaudio_v1_decoder_destroy(decoder);
        }
    }

    #[test]
    fn junk_media_fails_to_open_a_decoder() {
        unsafe {
            let media = media_of(&[3u8; 128]);
            let mut decoder: *mut OwnAudioDecoderHandle = std::ptr::null_mut();
            assert_ne!(
                ownaudio_v1_decoder_open_media(media, 0, 0, 0.0, &mut decoder),
                OwnAudioErrorCode::Success as i32
            );
            assert!(decoder.is_null());
            ownaudio_v1_media_destroy(media);
        }
    }

    #[test]
    fn track_opens_from_media_and_tears_down() {
        unsafe {
            let wav = TempWav::new(4_000);
            let media = media_of(&wav.bytes());

            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            ownaudio_v1_mixer_create(44_100.0, 2, &mut mixer);
            let mut track: *mut OwnAudioTrackHandle = std::ptr::null_mut();
            ownaudio_v1_track_create(mixer, &mut track);

            let mut source: *mut OwnAudioFileSourceHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_open_media(mixer, track, media, 44_100, 2, 8_192, &mut source),
                OwnAudioErrorCode::Success as i32
            );
            ownaudio_v1_media_destroy(media);

            let mut finished: u8 = 9;
            assert_eq!(
                ownaudio_v1_file_source_is_finished(source, &mut finished),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(finished, 0);

            ownaudio_v1_track_clear_source(mixer, track);
            ownaudio_v1_file_source_destroy(source);
            ownaudio_v1_track_destroy(track);
            ownaudio_v1_mixer_destroy(mixer);
        }
    }
}

// ---------------------------------------------------------------------------
// Group track source tests
// ---------------------------------------------------------------------------

mod group_source {
    use super::file_source::TempWav;
    use ownaudio_ffi::error_code::OwnAudioErrorCode;
    use ownaudio_ffi::ffi_group_source::{
        ownaudio_v1_group_clip_destroy, ownaudio_v1_group_clip_open,
        ownaudio_v1_group_source_add_clip, ownaudio_v1_group_source_destroy,
        ownaudio_v1_group_source_get_end_frame, ownaudio_v1_group_source_is_finished,
        ownaudio_v1_group_source_remove_clip, ownaudio_v1_group_source_seek,
        ownaudio_v1_group_source_set_clip_start, ownaudio_v1_track_open_group,
    };
    use ownaudio_ffi::ffi_source::ownaudio_v1_track_clear_source;
    use ownaudio_ffi::ffi_track::{
        ownaudio_v1_mixer_create, ownaudio_v1_mixer_destroy, ownaudio_v1_track_create,
        ownaudio_v1_track_destroy,
    };
    use ownaudio_ffi::handles::{
        OwnAudioGroupClipHandle, OwnAudioGroupSourceHandle, OwnAudioMixerHandle,
        OwnAudioTrackHandle,
    };

    const OK: i32 = OwnAudioErrorCode::Success as i32;

    /// Loads a temp wav for groups at 44.1 kHz stereo, memory up to 30 seconds.
    unsafe fn open_clip(wav: &TempWav) -> (*mut OwnAudioGroupClipHandle, u64, u8) {
        let mut clip: *mut OwnAudioGroupClipHandle = std::ptr::null_mut();
        let (mut length, mut in_memory) = (0u64, 0u8);
        assert_eq!(
            ownaudio_v1_group_clip_open(
                wav.c_path().as_ptr(),
                44_100,
                2,
                44_100 * 30,
                &mut clip,
                &mut length,
                &mut in_memory
            ),
            OK
        );
        (clip, length, in_memory)
    }

    #[test]
    fn null_handles_are_rejected() {
        unsafe {
            let mut byte = 0u8;
            let mut frames = 0u64;
            assert_eq!(
                ownaudio_v1_group_source_seek(std::ptr::null_mut(), 0),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_group_source_is_finished(std::ptr::null_mut(), &mut byte),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_group_source_get_end_frame(std::ptr::null_mut(), &mut frames),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_group_source_remove_clip(std::ptr::null_mut(), 1, std::ptr::null_mut()),
                OwnAudioErrorCode::NullPointer as i32
            );
            ownaudio_v1_group_source_destroy(std::ptr::null_mut());
            ownaudio_v1_group_clip_destroy(std::ptr::null_mut());
        }
    }

    #[test]
    fn clips_add_move_remove_and_teardown() {
        unsafe {
            let first = TempWav::new(4_000);
            let second = TempWav::new(2_000);

            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(ownaudio_v1_mixer_create(44_100.0, 2, &mut mixer), OK);
            let mut track: *mut OwnAudioTrackHandle = std::ptr::null_mut();
            assert_eq!(ownaudio_v1_track_create(mixer, &mut track), OK);

            let mut source: *mut OwnAudioGroupSourceHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_open_group(mixer, track, 44_100, 2, &mut source),
                OK
            );
            assert!(!source.is_null());

            let (clip_a, len_a, mem_a) = open_clip(&first);
            assert_eq!(len_a, 4_000);
            assert_eq!(mem_a, 1, "a short clip lives in memory");
            let (clip_b, _, _) = open_clip(&second);

            let (mut id_a, mut id_b) = (0u64, 0u64);
            assert_eq!(
                ownaudio_v1_group_source_add_clip(source, clip_a, 0, &mut id_a),
                OK
            );
            assert_eq!(
                ownaudio_v1_group_source_add_clip(source, clip_b, 10_000, &mut id_b),
                OK
            );
            assert_ne!(id_a, id_b);

            //The group keeps its share of the audio, the handle may go before it
            ownaudio_v1_group_clip_destroy(clip_a);

            let mut end = 0u64;
            assert_eq!(ownaudio_v1_group_source_get_end_frame(source, &mut end), OK);
            assert_eq!(end, 12_000);

            let mut found = 0u8;
            assert_eq!(
                ownaudio_v1_group_source_set_clip_start(source, id_b, 20_000, &mut found),
                OK
            );
            assert_eq!(found, 1);
            assert_eq!(ownaudio_v1_group_source_get_end_frame(source, &mut end), OK);
            assert_eq!(end, 22_000);

            let mut removed = 0u8;
            assert_eq!(
                ownaudio_v1_group_source_remove_clip(source, id_b, &mut removed),
                OK
            );
            assert_eq!(removed, 1);
            assert_eq!(
                ownaudio_v1_group_source_remove_clip(source, id_b, &mut removed),
                OK
            );
            assert_eq!(removed, 0, "already gone");

            let missing = std::ffi::CString::new("no_such_file_anywhere.wav").unwrap();
            let mut clip_x: *mut OwnAudioGroupClipHandle = std::ptr::null_mut();
            let (mut len_x, mut mem_x) = (0u64, 0u8);
            assert_ne!(
                ownaudio_v1_group_clip_open(
                    missing.as_ptr(),
                    44_100,
                    2,
                    0,
                    &mut clip_x,
                    &mut len_x,
                    &mut mem_x
                ),
                OK
            );
            assert!(clip_x.is_null());

            let mut id_x = 0u64;
            assert_eq!(
                ownaudio_v1_group_source_add_clip(source, std::ptr::null_mut(), 0, &mut id_x),
                OwnAudioErrorCode::InvalidHandle as i32
            );

            let mut finished = 9u8;
            assert_eq!(ownaudio_v1_group_source_seek(source, 100), OK);
            assert_eq!(
                ownaudio_v1_group_source_is_finished(source, &mut finished),
                OK
            );
            assert_eq!(finished, 0);

            assert_eq!(ownaudio_v1_track_clear_source(mixer, track), OK);
            ownaudio_v1_group_source_destroy(source);
            ownaudio_v1_group_clip_destroy(clip_b);
            ownaudio_v1_track_destroy(track);
            ownaudio_v1_mixer_destroy(mixer);
        }
    }
}

// ---------------------------------------------------------------------------
// Memory-backed track source tests
// ---------------------------------------------------------------------------

mod memory_source {
    use ownaudio_ffi::error_code::OwnAudioErrorCode;
    use ownaudio_ffi::ffi_memory_source::{
        ownaudio_v1_memory_source_destroy, ownaudio_v1_memory_source_is_finished,
        ownaudio_v1_memory_source_seek, ownaudio_v1_memory_source_set_loop,
        ownaudio_v1_track_open_memory,
    };
    use ownaudio_ffi::ffi_source::ownaudio_v1_track_clear_source;
    use ownaudio_ffi::ffi_track::{
        ownaudio_v1_mixer_create, ownaudio_v1_mixer_destroy, ownaudio_v1_track_create,
        ownaudio_v1_track_destroy,
    };
    use ownaudio_ffi::handles::{
        OwnAudioMemorySourceHandle, OwnAudioMixerHandle, OwnAudioTrackHandle,
    };

    #[test]
    fn control_null_handles_are_invalid() {
        unsafe {
            assert_eq!(
                ownaudio_v1_memory_source_set_loop(std::ptr::null_mut(), 1),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_memory_source_seek(std::ptr::null_mut(), 0),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            let mut finished: u8 = 9;
            assert_eq!(
                ownaudio_v1_memory_source_is_finished(std::ptr::null_mut(), &mut finished),
                OwnAudioErrorCode::InvalidHandle as i32
            );
        }
    }

    #[test]
    fn open_memory_null_args_are_null_pointer() {
        unsafe {
            let mut source: *mut OwnAudioMemorySourceHandle = std::ptr::null_mut();
            // Null mixer/track/out.
            assert_eq!(
                ownaudio_v1_track_open_memory(
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null(),
                    0,
                    2,
                    0,
                    &mut source,
                ),
                OwnAudioErrorCode::NullPointer as i32
            );
            ownaudio_v1_memory_source_destroy(std::ptr::null_mut());
        }
    }

    #[test]
    fn open_memory_control_and_teardown_smoke() {
        unsafe {
            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 2, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );
            let mut track: *mut OwnAudioTrackHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_create(mixer, &mut track),
                OwnAudioErrorCode::Success as i32
            );

            // A one-second stereo buffer of constant samples.
            let samples = vec![0.25f32; 48_000 * 2];
            let mut source: *mut OwnAudioMemorySourceHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_open_memory(
                    mixer,
                    track,
                    samples.as_ptr(),
                    samples.len(),
                    2,
                    0,
                    &mut source,
                ),
                OwnAudioErrorCode::Success as i32
            );
            assert!(!source.is_null());

            let mut finished: u8 = 9;
            assert_eq!(
                ownaudio_v1_memory_source_is_finished(source, &mut finished),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(finished, 0);

            assert_eq!(
                ownaudio_v1_memory_source_set_loop(source, 1),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_memory_source_seek(source, 1_000),
                OwnAudioErrorCode::Success as i32
            );

            // Documented teardown order: clear the track's source, then destroy the handle.
            assert_eq!(
                ownaudio_v1_track_clear_source(mixer, track),
                OwnAudioErrorCode::Success as i32
            );
            ownaudio_v1_memory_source_destroy(source);
            ownaudio_v1_track_destroy(track);
            ownaudio_v1_mixer_destroy(mixer);
        }
    }
}

// ---------------------------------------------------------------------------
// Input-capture track source tests (null-handle contracts; opening a real
// device needs hardware and is covered by the C# integration path)
// ---------------------------------------------------------------------------

mod input_source {
    use ownaudio_ffi::error_code::OwnAudioErrorCode;
    use ownaudio_ffi::ffi_input_source::{
        ownaudio_v1_input_source_destroy, ownaudio_v1_input_source_get_peaks,
        ownaudio_v1_input_source_pause, ownaudio_v1_input_source_play,
        ownaudio_v1_track_open_input,
    };
    use ownaudio_ffi::handles::OwnAudioInputSourceHandle;

    #[test]
    fn control_null_handles_are_invalid() {
        unsafe {
            assert_eq!(
                ownaudio_v1_input_source_play(std::ptr::null_mut()),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_input_source_pause(std::ptr::null_mut()),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            let mut l = 9.0f32;
            let mut r = 9.0f32;
            assert_eq!(
                ownaudio_v1_input_source_get_peaks(std::ptr::null_mut(), &mut l, &mut r),
                OwnAudioErrorCode::InvalidHandle as i32
            );
        }
    }

    #[test]
    fn get_peaks_null_out_is_null_pointer() {
        unsafe {
            assert_eq!(
                ownaudio_v1_input_source_get_peaks(
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut()
                ),
                OwnAudioErrorCode::NullPointer as i32
            );
        }
    }

    #[test]
    fn open_input_null_args_are_null_pointer() {
        unsafe {
            let mut input: *mut OwnAudioInputSourceHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_open_input(
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null(),
                    48_000,
                    2,
                    0,
                    &mut input,
                ),
                OwnAudioErrorCode::NullPointer as i32
            );
            ownaudio_v1_input_source_destroy(std::ptr::null_mut());
        }
    }
}

// ---------------------------------------------------------------------------
// Master effect bus tests
// ---------------------------------------------------------------------------

mod master_effect {
    use ownaudio_ffi::error_code::OwnAudioErrorCode;
    use ownaudio_ffi::ffi_effects::{
        ownaudio_v1_effect_get_param, ownaudio_v1_effect_reset, ownaudio_v1_effect_set_param,
        ownaudio_v1_mixer_add_master_effect, ownaudio_v1_mixer_remove_master_effect,
    };
    use ownaudio_ffi::ffi_track::{ownaudio_v1_mixer_create, ownaudio_v1_mixer_destroy};
    use ownaudio_ffi::handles::{OwnAudioEffectHandle, OwnAudioMixerHandle};

    const EFFECT_TYPE_COMPRESSOR: u32 = 2;
    const PARAM_THRESHOLD: u32 = 2;

    #[test]
    fn reset_null_args_are_null_pointer() {
        unsafe {
            assert_eq!(
                ownaudio_v1_effect_reset(std::ptr::null_mut(), std::ptr::null_mut()),
                OwnAudioErrorCode::NullPointer as i32
            );
        }
    }

    #[test]
    fn add_master_effect_null_args_are_null_pointer() {
        unsafe {
            let mut effect: *mut OwnAudioEffectHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_add_master_effect(std::ptr::null_mut(), 0, 48_000.0, &mut effect),
                OwnAudioErrorCode::NullPointer as i32
            );
        }
    }

    #[test]
    fn add_master_effect_unknown_type_is_invalid_handle() {
        unsafe {
            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 2, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );
            let mut effect: *mut OwnAudioEffectHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_add_master_effect(mixer, 9_999, 48_000.0, &mut effect),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            ownaudio_v1_mixer_destroy(mixer);
        }
    }

    #[test]
    fn add_set_param_and_remove_master_effect_smoke() {
        unsafe {
            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 2, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );

            let mut effect: *mut OwnAudioEffectHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_add_master_effect(
                    mixer,
                    EFFECT_TYPE_COMPRESSOR,
                    48_000.0,
                    &mut effect
                ),
                OwnAudioErrorCode::Success as i32
            );
            assert!(!effect.is_null());

            // Setting a known param succeeds and is reflected by the control-side shadow.
            assert_eq!(
                ownaudio_v1_effect_set_param(mixer, effect, PARAM_THRESHOLD, -18.0),
                OwnAudioErrorCode::Success as i32
            );
            let mut value: f32 = 0.0;
            assert_eq!(
                ownaudio_v1_effect_get_param(mixer, effect, PARAM_THRESHOLD, &mut value),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(value, -18.0);

            // A reset queues fine and leaves the params where they were.
            assert_eq!(
                ownaudio_v1_effect_reset(mixer, effect),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_effect_get_param(mixer, effect, PARAM_THRESHOLD, &mut value),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(value, -18.0);

            // The dedicated master remove retires the effect and destroys the handle.
            assert_eq!(
                ownaudio_v1_mixer_remove_master_effect(mixer, effect),
                OwnAudioErrorCode::Success as i32
            );

            ownaudio_v1_mixer_destroy(mixer);
        }
    }
}

// ---------------------------------------------------------------------------
// VST3 plugin effect tests
// ---------------------------------------------------------------------------

mod vst_effect {
    use std::os::raw::c_void;

    use ownaudio_ffi::error_code::OwnAudioErrorCode;
    use ownaudio_ffi::ffi_effects::{
        ownaudio_v1_effect_get_param, ownaudio_v1_effect_set_param,
        ownaudio_v1_mixer_add_master_vst_effect, ownaudio_v1_mixer_remove_master_effect,
        ownaudio_v1_track_add_vst_effect,
    };
    use ownaudio_ffi::ffi_track::{
        ownaudio_v1_mixer_create, ownaudio_v1_mixer_destroy, ownaudio_v1_track_create,
    };
    use ownaudio_ffi::handles::{OwnAudioEffectHandle, OwnAudioMixerHandle, OwnAudioTrackHandle};
    use ownaudio_ffi::VstAudioBuffer;

    /// Common param ids shared by every effect (mirrors `PARAM_ENABLED` / `PARAM_MIX`).
    const PARAM_ENABLED: u32 = 0;
    const PARAM_MIX: u32 = 1;

    /// Plugin stub that copies input planes straight to output planes.
    unsafe extern "C" fn passthrough(_handle: *mut c_void, buffer: *mut VstAudioBuffer) -> bool {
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
    fn add_track_vst_effect_null_mixer_is_null_pointer() {
        unsafe {
            let mut effect: *mut OwnAudioEffectHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_add_vst_effect(
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    Some(passthrough),
                    2,
                    512,
                    0,
                    &mut effect,
                ),
                OwnAudioErrorCode::NullPointer as i32
            );
        }
    }

    #[test]
    fn add_master_vst_effect_null_process_fn_is_null_pointer() {
        unsafe {
            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 2, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );
            let mut effect: *mut OwnAudioEffectHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_add_master_vst_effect(
                    mixer,
                    std::ptr::null_mut(),
                    None,
                    2,
                    512,
                    0,
                    &mut effect,
                ),
                OwnAudioErrorCode::NullPointer as i32
            );
            ownaudio_v1_mixer_destroy(mixer);
        }
    }

    #[test]
    fn add_master_vst_effect_param_roundtrip_and_remove() {
        unsafe {
            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 2, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );

            // A distinct non-null sentinel stands in for the opaque plugin handle;
            // the passthrough stub never dereferences it.
            let fake_handle = 0x1234usize as *mut c_void;
            let mut effect: *mut OwnAudioEffectHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_add_master_vst_effect(
                    mixer,
                    fake_handle,
                    Some(passthrough),
                    2,
                    512,
                    0,
                    &mut effect,
                ),
                OwnAudioErrorCode::Success as i32
            );
            assert!(!effect.is_null());

            // The bridge exposes only the shared enabled/mix params; mix roundtrips.
            assert_eq!(
                ownaudio_v1_effect_set_param(mixer, effect, PARAM_MIX, 0.25),
                OwnAudioErrorCode::Success as i32
            );
            let mut value: f32 = 0.0;
            assert_eq!(
                ownaudio_v1_effect_get_param(mixer, effect, PARAM_MIX, &mut value),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(value, 0.25);

            // A plugin-specific param id is unknown to the bridge shadow.
            assert_eq!(
                ownaudio_v1_effect_set_param(mixer, effect, 42, 1.0),
                OwnAudioErrorCode::InvalidHandle as i32
            );

            assert_eq!(
                ownaudio_v1_mixer_remove_master_effect(mixer, effect),
                OwnAudioErrorCode::Success as i32
            );
            ownaudio_v1_mixer_destroy(mixer);
        }
    }

    #[test]
    fn add_track_vst_effect_smoke() {
        unsafe {
            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 2, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );
            let mut track: *mut OwnAudioTrackHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_create(mixer, &mut track),
                OwnAudioErrorCode::Success as i32
            );

            let fake_handle = 0xBEEFusize as *mut c_void;
            let mut effect: *mut OwnAudioEffectHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_add_vst_effect(
                    mixer,
                    track,
                    fake_handle,
                    Some(passthrough),
                    2,
                    512,
                    0,
                    &mut effect,
                ),
                OwnAudioErrorCode::Success as i32
            );
            assert!(!effect.is_null());

            // Enabled defaults to 1.0 (active) and is readable through the shadow.
            let mut value: f32 = -1.0;
            assert_eq!(
                ownaudio_v1_effect_get_param(mixer, effect, PARAM_ENABLED, &mut value),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(value, 1.0);

            ownaudio_v1_mixer_destroy(mixer);
        }
    }
}

// ---------------------------------------------------------------------------
// Standalone effect (no mixer) — Process() path
// ---------------------------------------------------------------------------

mod standalone_effect {
    use ownaudio_ffi::error_code::OwnAudioErrorCode;
    use ownaudio_ffi::ffi_standalone_effect::{
        ownaudio_v1_standalone_effect_create, ownaudio_v1_standalone_effect_destroy,
        ownaudio_v1_standalone_effect_get_param, ownaudio_v1_standalone_effect_latency,
        ownaudio_v1_standalone_effect_process, ownaudio_v1_standalone_effect_reset,
        ownaudio_v1_standalone_effect_set_param,
    };
    use ownaudio_ffi::handles::OwnAudioStandaloneEffectHandle;

    const EFFECT_TYPE_DISTORTION: u32 = 6;
    const PARAM_DRIVE: u32 = 2;

    #[test]
    fn create_null_out_is_null_pointer() {
        unsafe {
            assert_eq!(
                ownaudio_v1_standalone_effect_create(
                    EFFECT_TYPE_DISTORTION,
                    48_000.0,
                    2,
                    std::ptr::null_mut()
                ),
                OwnAudioErrorCode::NullPointer as i32
            );
        }
    }

    #[test]
    fn create_unknown_type_is_invalid_handle() {
        unsafe {
            let mut effect: *mut OwnAudioStandaloneEffectHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_standalone_effect_create(9_999, 48_000.0, 2, &mut effect),
                OwnAudioErrorCode::InvalidHandle as i32
            );
        }
    }

    #[test]
    fn create_bad_rate_is_unsupported_config() {
        unsafe {
            let mut effect: *mut OwnAudioStandaloneEffectHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_standalone_effect_create(EFFECT_TYPE_DISTORTION, 0.0, 2, &mut effect),
                OwnAudioErrorCode::UnsupportedConfig as i32
            );
        }
    }

    #[test]
    fn destroy_null_is_safe() {
        unsafe {
            ownaudio_v1_standalone_effect_destroy(std::ptr::null_mut());
        }
    }

    #[test]
    fn set_process_reset_smoke() {
        unsafe {
            let mut effect: *mut OwnAudioStandaloneEffectHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_standalone_effect_create(
                    EFFECT_TYPE_DISTORTION,
                    48_000.0,
                    2,
                    &mut effect
                ),
                OwnAudioErrorCode::Success as i32
            );
            assert!(!effect.is_null());

            assert_eq!(
                ownaudio_v1_standalone_effect_set_param(effect, PARAM_DRIVE, 4.0),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_standalone_effect_set_param(effect, 1, 1.0),
                OwnAudioErrorCode::Success as i32
            );

            let mut drive = 0.0f32;
            assert_eq!(
                ownaudio_v1_standalone_effect_get_param(effect, PARAM_DRIVE, &mut drive),
                OwnAudioErrorCode::Success as i32
            );
            assert!((drive - 4.0).abs() < 1e-6);

            let mut buf = [0.5f32, 0.5];
            assert_eq!(
                ownaudio_v1_standalone_effect_process(effect, buf.as_mut_ptr(), 1, 2),
                OwnAudioErrorCode::Success as i32
            );
            // Drive 4 into 0.5 is 2.0, which soft-clips — wet output is not the dry 0.5.
            assert_ne!(buf[0], 0.5);

            assert_eq!(
                ownaudio_v1_standalone_effect_set_param(effect, 0, 0.0),
                OwnAudioErrorCode::Success as i32
            );
            buf = [0.5, 0.5];
            assert_eq!(
                ownaudio_v1_standalone_effect_process(effect, buf.as_mut_ptr(), 1, 2),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(buf[0], 0.5);

            assert_eq!(
                ownaudio_v1_standalone_effect_reset(effect),
                OwnAudioErrorCode::Success as i32
            );

            let mut latency: u32 = 99;
            assert_eq!(
                ownaudio_v1_standalone_effect_latency(effect, &mut latency),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(latency, 0);

            ownaudio_v1_standalone_effect_destroy(effect);
        }
    }

    #[test]
    fn unknown_param_is_invalid_handle() {
        unsafe {
            let mut effect: *mut OwnAudioStandaloneEffectHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_standalone_effect_create(
                    EFFECT_TYPE_DISTORTION,
                    48_000.0,
                    2,
                    &mut effect
                ),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!(
                ownaudio_v1_standalone_effect_set_param(effect, 42, 1.0),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            ownaudio_v1_standalone_effect_destroy(effect);
        }
    }
}

// ---------------------------------------------------------------------------
// Command queue back-pressure
// ---------------------------------------------------------------------------

mod command_queue {
    use ownaudio_core::effects::EffectType;
    use ownaudio_ffi::error_code::OwnAudioErrorCode;
    use ownaudio_ffi::ffi_effects::{
        ownaudio_v1_effect_destroy, ownaudio_v1_effect_reset, ownaudio_v1_mixer_add_master_effect,
    };
    use ownaudio_ffi::ffi_track::{ownaudio_v1_mixer_create, ownaudio_v1_mixer_destroy};
    use ownaudio_ffi::handles::{OwnAudioEffectHandle, OwnAudioMixerHandle};

    /// Nothing renders here, so nothing drains the queue: the call that finds it full must say
    /// so with its own code, not as an internal error a caller can only tell apart by the text.
    #[test]
    fn a_full_queue_answers_with_its_own_code() {
        unsafe {
            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 2, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );

            let mut effect: *mut OwnAudioEffectHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_add_master_effect(
                    mixer,
                    EffectType::Reverb as u32,
                    48_000.0,
                    &mut effect
                ),
                OwnAudioErrorCode::Success as i32
            );

            let mut code = OwnAudioErrorCode::Success as i32;
            for _ in 0..4096 {
                code = ownaudio_v1_effect_reset(mixer, effect);
                if code != OwnAudioErrorCode::Success as i32 {
                    break;
                }
            }

            assert_eq!(code, OwnAudioErrorCode::CommandQueueFull as i32);

            ownaudio_v1_effect_destroy(effect);
            ownaudio_v1_mixer_destroy(mixer);
        }
    }
}

// ---------------------------------------------------------------------------
// Fade ramps
// ---------------------------------------------------------------------------

mod fade {
    use ownaudio_ffi::error_code::OwnAudioErrorCode;
    use ownaudio_ffi::ffi_fade::{
        ownaudio_v1_mixer_get_master_fade, ownaudio_v1_mixer_master_fade, ownaudio_v1_track_fade,
        ownaudio_v1_track_get_fade,
    };
    use ownaudio_ffi::ffi_track::{
        ownaudio_v1_mixer_create, ownaudio_v1_mixer_destroy, ownaudio_v1_track_create,
        ownaudio_v1_track_destroy,
    };
    use ownaudio_ffi::handles::{OwnAudioMixerHandle, OwnAudioTrackHandle};

    /// Nothing renders here, so a ramp that was asked for stays pending — and the level
    /// still reads unity, where it was.
    #[test]
    fn a_requested_fade_is_pending_until_rendered() {
        unsafe {
            let mut mixer: *mut OwnAudioMixerHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_mixer_create(48_000.0, 2, &mut mixer),
                OwnAudioErrorCode::Success as i32
            );
            let mut track: *mut OwnAudioTrackHandle = std::ptr::null_mut();
            assert_eq!(
                ownaudio_v1_track_create(mixer, &mut track),
                OwnAudioErrorCode::Success as i32
            );

            let (mut level, mut done) = (0.0f32, 0u8);
            assert_eq!(
                ownaudio_v1_track_get_fade(track, &mut level, &mut done),
                OwnAudioErrorCode::Success as i32
            );
            assert_eq!((level, done), (1.0, 1));

            assert_eq!(
                ownaudio_v1_track_fade(track, 0.0, 4800),
                OwnAudioErrorCode::Success as i32
            );
            ownaudio_v1_track_get_fade(track, &mut level, &mut done);
            assert_eq!((level, done), (1.0, 0));

            assert_eq!(
                ownaudio_v1_mixer_master_fade(mixer, 0.0, 4800),
                OwnAudioErrorCode::Success as i32
            );
            ownaudio_v1_mixer_get_master_fade(mixer, &mut level, &mut done);
            assert_eq!(done, 0);

            ownaudio_v1_track_destroy(track);
            ownaudio_v1_mixer_destroy(mixer);
        }
    }

    #[test]
    fn the_fade_getters_refuse_null() {
        unsafe {
            let mut level = 0.0f32;
            let mut done = 0u8;
            assert_eq!(
                ownaudio_v1_track_get_fade(std::ptr::null_mut(), &mut level, &mut done),
                OwnAudioErrorCode::InvalidHandle as i32
            );
            assert_eq!(
                ownaudio_v1_mixer_get_master_fade(
                    std::ptr::null_mut(),
                    std::ptr::null_mut(),
                    &mut done
                ),
                OwnAudioErrorCode::NullPointer as i32
            );
            assert_eq!(
                ownaudio_v1_track_fade(std::ptr::null_mut(), 0.0, 1),
                OwnAudioErrorCode::InvalidHandle as i32
            );
        }
    }
}
