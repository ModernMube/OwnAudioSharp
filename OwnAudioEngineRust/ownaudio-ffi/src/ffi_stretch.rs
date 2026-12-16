//! Offline time-stretch: the same SoundTouch the tracks play through, driven from the caller's
//! thread. Meant for rendering a stretched copy of a file — push frames in, pull frames out, change
//! the tempo between pushes as often as you like, flush at the end.

use ownaudio_soundtouch::{SettingId, SoundTouchProcessor};

use crate::error_code::OwnAudioErrorCode;
use crate::handles::OwnAudioStretchHandle;

unsafe fn stretch_from_ptr<'a>(
    ptr: *mut OwnAudioStretchHandle,
) -> Option<&'a mut SoundTouchProcessor> {
    (ptr as *mut SoundTouchProcessor).as_mut()
}

/// Makes a stretcher for `channels` interleaved channels at `sample_rate`. Set up like the
/// playback path (no quick seek, anti-alias on), so a rendered copy sounds like a live stretch.
/// Free it with [`ownaudio_v1_stretch_destroy`].
///
/// # Safety
/// `out_stretch` must point to a writable pointer slot.
#[no_mangle]
pub unsafe extern "C" fn ownaudio_v1_stretch_create(
    channels: u32,
    sample_rate: u32,
    out_stretch: *mut *mut OwnAudioStretchHandle,
) -> i32 {
    let result = std::panic::catch_unwind(|| {
        if out_stretch.is_null() {
            return OwnAudioErrorCode::NullPointer as i32;
        }

        let mut proc = SoundTouchProcessor::new();
        if proc.set_sample_rate(sample_rate).is_err()
            || proc.set_channels(channels as usize).is_err()
        {
            return OwnAudioErrorCode::UnsupportedConfig as i32;
        }
        proc.set_setting(SettingId::UseQuickSeek, 0);
        proc.set_setting(SettingId::UseAntiAliasFilter, 1);

        unsafe {
            *out_stretch = Box::into_raw(Box::new(proc)) as *mut OwnAudioStretchHandle;
        }
        OwnAudioErrorCode::Success as i32
    });

    crate::error_code::finish_catch_unwind(result)
}

/// Tempo for whatever is pushed from now on; 1.0 is unchanged, 1.25 plays 25% faster (shorter).
/// Frames already inside the pipeline keep the old tempo for its latency's worth.
///
/// # Safety
/// `handle` must be live.
#[no_mangle]
pub unsafe extern "C" fn ownaudio_v1_stretch_set_tempo(
    handle: *mut OwnAudioStretchHandle,
    tempo: f64,
) -> i32 {
    let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let Some(proc) = (unsafe { stretch_from_ptr(handle) }) else {
            return OwnAudioErrorCode::InvalidHandle as i32;
        };
        if !(tempo.is_finite() && tempo > 0.0) {
            return OwnAudioErrorCode::UnsupportedConfig as i32;
        }
        proc.set_tempo(tempo);
        OwnAudioErrorCode::Success as i32
    }));

    crate::error_code::finish_catch_unwind(result)
}

/// Pushes `frames` interleaved frames. `sample_count` is how many `f32`s are behind `samples`,
/// the frames are clipped to it.
///
/// # Safety
/// `handle` must be live, `samples` readable for `sample_count` values.
#[no_mangle]
pub unsafe extern "C" fn ownaudio_v1_stretch_put(
    handle: *mut OwnAudioStretchHandle,
    samples: *const f32,
    frames: usize,
    sample_count: usize,
) -> i32 {
    let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        if samples.is_null() {
            return OwnAudioErrorCode::NullPointer as i32;
        }
        let Some(proc) = (unsafe { stretch_from_ptr(handle) }) else {
            return OwnAudioErrorCode::InvalidHandle as i32;
        };

        let frames = frames.min(sample_count / proc.channels().max(1));
        if frames == 0 {
            return OwnAudioErrorCode::Success as i32;
        }
        let src = unsafe { std::slice::from_raw_parts(samples, sample_count) };
        match proc.put_samples(src, frames) {
            Ok(()) => OwnAudioErrorCode::Success as i32,
            Err(_) => OwnAudioErrorCode::InternalError as i32,
        }
    }));

    crate::error_code::finish_catch_unwind(result)
}

/// Pulls up to `max_frames` stretched frames into `output` (room for `capacity` `f32`s), the
/// count lands in `*out_frames`. Zero just means nothing is ready yet — push more.
///
/// # Safety
/// `handle` must be live, `output` writable for `capacity` values, `out_frames` writable.
#[no_mangle]
pub unsafe extern "C" fn ownaudio_v1_stretch_receive(
    handle: *mut OwnAudioStretchHandle,
    output: *mut f32,
    max_frames: usize,
    capacity: usize,
    out_frames: *mut usize,
) -> i32 {
    let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        if output.is_null() || out_frames.is_null() {
            return OwnAudioErrorCode::NullPointer as i32;
        }
        let Some(proc) = (unsafe { stretch_from_ptr(handle) }) else {
            return OwnAudioErrorCode::InvalidHandle as i32;
        };

        let max_frames = max_frames.min(capacity / proc.channels().max(1));
        let dst = unsafe { std::slice::from_raw_parts_mut(output, capacity) };
        let got = proc.receive_samples(dst, max_frames);
        unsafe {
            *out_frames = got;
        }
        OwnAudioErrorCode::Success as i32
    }));

    crate::error_code::finish_catch_unwind(result)
}

/// End of input: squeezes the tail out of the pipeline, receive it afterwards.
///
/// # Safety
/// `handle` must be live.
#[no_mangle]
pub unsafe extern "C" fn ownaudio_v1_stretch_flush(handle: *mut OwnAudioStretchHandle) -> i32 {
    let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let Some(proc) = (unsafe { stretch_from_ptr(handle) }) else {
            return OwnAudioErrorCode::InvalidHandle as i32;
        };
        proc.flush();
        OwnAudioErrorCode::Success as i32
    }));

    crate::error_code::finish_catch_unwind(result)
}

/// Frees a stretcher. Null is ignored.
///
/// # Safety
/// `handle` must come from [`ownaudio_v1_stretch_create`] and not be freed yet.
#[no_mangle]
pub unsafe extern "C" fn ownaudio_v1_stretch_destroy(handle: *mut OwnAudioStretchHandle) {
    if handle.is_null() {
        return;
    }
    let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| unsafe {
        drop(Box::from_raw(handle as *mut SoundTouchProcessor));
    }));
}
