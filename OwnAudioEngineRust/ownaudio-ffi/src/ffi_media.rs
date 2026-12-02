//! Encoded audio in memory, so a host can decode an asset or a download without
//! writing it to disk first.
//!
//! [`ownaudio_v1_media_create`] copies the bytes once into a shared buffer; every
//! decoder and file source opened from the handle shares that buffer, and keeps it
//! alive on its own - the handle itself can be destroyed as soon as they're open.

use std::ffi::CStr;
use std::os::raw::c_char;

use ownaudio_core::Media;

use crate::error_code::{set_last_error, OwnAudioErrorCode};
use crate::handles::{MediaWrapper, OwnAudioMediaHandle};

/// Copies `len` bytes of encoded audio (wav, mp3, flac, ogg, m4a, aiff...) into a new
/// media handle. `hint` is an optional NUL-terminated extension like `"mp3"`, or null -
/// the format is sniffed from the content either way, the hint only helps the probe.
///
/// Returns `OwnAudioErrorCode::Success` (0) on success. Nothing is decoded yet, bad
/// content only shows up when a decoder or file source is opened from it.
///
/// # Safety
/// - `data` must be readable for `len` bytes.
/// - `hint` must be null or a NUL-terminated UTF-8 string.
/// - `out_media` must point to a writable pointer slot.
#[no_mangle]
pub unsafe extern "C" fn ownaudio_v1_media_create(
    data: *const u8,
    len: usize,
    hint: *const c_char,
    out_media: *mut *mut OwnAudioMediaHandle,
) -> i32 {
    let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        if data.is_null() || out_media.is_null() {
            return OwnAudioErrorCode::NullPointer as i32;
        }
        if len == 0 {
            set_last_error("media is empty");
            return OwnAudioErrorCode::DecoderOpenFailed as i32;
        }

        let hint = if hint.is_null() {
            None
        } else {
            match unsafe { CStr::from_ptr(hint) }.to_str() {
                Ok(h) => Some(h),
                Err(_) => {
                    set_last_error("media hint is not valid UTF-8");
                    return OwnAudioErrorCode::DecoderOpenFailed as i32;
                }
            }
        };

        let bytes = unsafe { std::slice::from_raw_parts(data, len) };
        let wrapper = Box::new(MediaWrapper {
            media: Media::memory(bytes, hint),
        });
        unsafe {
            *out_media = Box::into_raw(wrapper) as *mut OwnAudioMediaHandle;
        }

        OwnAudioErrorCode::Success as i32
    }));

    crate::error_code::finish_catch_unwind(result)
}

/// Drops the handle's share of the bytes; decoders and file sources opened from it
/// keep theirs. Null is fine.
///
/// # Safety
/// `media` must be null or a live handle from `ownaudio_v1_media_create`.
#[no_mangle]
pub unsafe extern "C" fn ownaudio_v1_media_destroy(media: *mut OwnAudioMediaHandle) {
    let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        if !media.is_null() {
            drop(unsafe { Box::from_raw(media as *mut MediaWrapper) });
        }
    }));
}
