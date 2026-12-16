use std::sync::atomic::{AtomicBool, AtomicU32, AtomicU64};
use std::sync::{Arc, Mutex, MutexGuard};

use ownaudio_core::multitrack::{FxTapReader, MixerController};
use ownaudio_core::{
    AudioEngine, CaptureController, FileSourceControl, GroupClipData, GroupSourceControl,
    InputStream, Media, MemorySourceControl, MixerShared, MultiTrackMixer, OutputStream,
    RingBufferReader, RingBufferWriter, StreamingTrack, TrackShared,
};

/// Opaque handle to an [`AudioEngine`] instance.
///
/// The C# side holds this as `IntPtr`.  Create with
/// `ownaudio_v1_engine_create`; release with `ownaudio_v1_engine_destroy`.
#[repr(C)]
pub struct OwnAudioEngineHandle {
    _private: [u8; 0],
}

/// Opaque handle to an output audio stream.
///
/// Create with `ownaudio_v1_open_output_stream`; release with
/// `ownaudio_v1_output_stream_destroy`.
#[repr(C)]
pub struct OwnAudioOutputStreamHandle {
    _private: [u8; 0],
}

/// Opaque handle to an input audio stream.
///
/// Create with `ownaudio_v1_open_input_stream`; release with
/// `ownaudio_v1_input_stream_destroy`.
#[repr(C)]
pub struct OwnAudioInputStreamHandle {
    _private: [u8; 0],
}

/// Opaque handle to a streaming audio file decoder.
///
/// Create with `ownaudio_v1_decoder_open`; release with
/// `ownaudio_v1_decoder_destroy`.
#[repr(C)]
pub struct OwnAudioDecoderHandle {
    _private: [u8; 0],
}

/// Opaque handle to encoded audio held in memory.
///
/// Create with `ownaudio_v1_media_create`; release with `ownaudio_v1_media_destroy`.
/// Decoders and file sources opened from it share the bytes, so it can go right after.
#[repr(C)]
pub struct OwnAudioMediaHandle {
    _private: [u8; 0],
}

/// Opaque handle to a native BPM detector.
///
/// Create with `ownaudio_v1_bpm_create`; release with `ownaudio_v1_bpm_destroy`. Wraps a boxed
/// `ownaudio_soundtouch::BpmDetect` driven offline from the caller's thread.
#[repr(C)]
pub struct OwnAudioBpmHandle {
    _private: [u8; 0],
}

/// Opaque handle to an offline SoundTouch stretcher.
///
/// Create with `ownaudio_v1_stretch_create`; release with `ownaudio_v1_stretch_destroy`.
#[repr(C)]
pub struct OwnAudioStretchHandle {
    _private: [u8; 0],
}

// Internal wrapper types — never exposed across the FFI boundary

pub(crate) struct EngineWrapper {
    pub inner: AudioEngine,
}

pub(crate) struct DecoderWrapper {
    pub inner: StreamingTrack,
}

pub(crate) struct MediaWrapper {
    pub media: Media,
}

pub(crate) struct OutputStreamWrapper {
    pub inner: OutputStream,
    /// Present when the stream was opened without a callback: the host pushes
    /// into this ring with `ownaudio_v1_output_stream_write` and the render
    /// callback drains it, so no managed code runs on the audio thread.
    pub render: Option<RenderBridge>,
}

/// Write side of the native render ring, plus what the callback reports back.
pub(crate) struct RenderBridge {
    pub writer: RingBufferWriter,
    /// Depth the ring was actually opened with, after the caller's request was
    /// clamped up to a workable minimum.
    pub ring_frames: u32,
    /// Frames the callback had to fill with silence because the ring ran dry.
    pub underrun_frames: Arc<AtomicU64>,
    /// Set by the host, honoured by the callback — only the reader may move the
    /// read side, so a flush has to be handed over rather than done in place.
    pub clear_requested: Arc<AtomicBool>,
}

pub(crate) struct InputStreamWrapper {
    pub inner: InputStream,
    /// Present when the stream was opened without a callback: capture then lands
    /// in a native ring the host drains with `ownaudio_v1_input_stream_read`,
    /// so no managed code runs on the audio thread.
    pub capture: Option<CaptureBridge>,
}

/// Read side of the native capture ring plus the overflow tally the callback keeps.
pub(crate) struct CaptureBridge {
    pub reader: RingBufferReader,
    pub dropped_frames: Arc<AtomicU64>,
}

// SAFETY: cpal::Stream is not Send on all platforms (e.g. macOS AudioQueue).
// The FFI contract places thread-safety responsibility on the caller: handle
// pointers must not be used concurrently from multiple threads without
// external synchronization.
unsafe impl Send for OutputStreamWrapper {}
unsafe impl Sync for OutputStreamWrapper {}
unsafe impl Send for InputStreamWrapper {}
unsafe impl Sync for InputStreamWrapper {}

// Helper: safely dereference an opaque handle pointer

/// Casts a raw `*mut OwnAudioEngineHandle` back to `&mut EngineWrapper`.
///
/// Returns `None` if the pointer is null.
///
/// # Safety
/// The caller must guarantee that `ptr` was obtained from
/// `ownaudio_v1_engine_create` and has not been destroyed yet.
pub(crate) unsafe fn engine_from_ptr<'a>(
    ptr: *mut OwnAudioEngineHandle,
) -> Option<&'a mut EngineWrapper> {
    if ptr.is_null() {
        None
    } else {
        Some(&mut *(ptr as *mut EngineWrapper))
    }
}

/// Casts a raw `*mut OwnAudioOutputStreamHandle` back to `&mut OutputStreamWrapper`.
pub(crate) unsafe fn output_stream_from_ptr<'a>(
    ptr: *mut OwnAudioOutputStreamHandle,
) -> Option<&'a mut OutputStreamWrapper> {
    if ptr.is_null() {
        None
    } else {
        Some(&mut *(ptr as *mut OutputStreamWrapper))
    }
}

/// Casts a raw `*mut OwnAudioInputStreamHandle` back to `&mut InputStreamWrapper`.
pub(crate) unsafe fn input_stream_from_ptr<'a>(
    ptr: *mut OwnAudioInputStreamHandle,
) -> Option<&'a mut InputStreamWrapper> {
    if ptr.is_null() {
        None
    } else {
        Some(&mut *(ptr as *mut InputStreamWrapper))
    }
}

/// Casts a raw `*mut OwnAudioDecoderHandle` back to `&mut DecoderWrapper`.
///
/// Returns `None` if the pointer is null.
///
/// # Safety
/// The caller must guarantee that `ptr` was obtained from
/// `ownaudio_v1_decoder_open` and has not been destroyed yet.
pub(crate) unsafe fn decoder_from_ptr<'a>(
    ptr: *mut OwnAudioDecoderHandle,
) -> Option<&'a mut DecoderWrapper> {
    if ptr.is_null() {
        None
    } else {
        Some(&mut *(ptr as *mut DecoderWrapper))
    }
}

/// Casts a raw `*mut OwnAudioMediaHandle` back to `&MediaWrapper`, `None` on null.
///
/// # Safety
/// `ptr` has to come from `ownaudio_v1_media_create` and not be destroyed yet.
pub(crate) unsafe fn media_from_ptr<'a>(ptr: *mut OwnAudioMediaHandle) -> Option<&'a MediaWrapper> {
    (ptr as *const MediaWrapper).as_ref()
}

// Mixer / track / effect opaque handles

/// Opaque handle to a [`MultiTrackMixer`] instance.
///
/// Create with `ownaudio_v1_mixer_create`; release with `ownaudio_v1_mixer_destroy`.
#[repr(C)]
pub struct OwnAudioMixerHandle {
    _private: [u8; 0],
}

/// Opaque handle to a single audio [`Track`] inside a mixer.
///
/// Create with `ownaudio_v1_track_create`; release with `ownaudio_v1_track_destroy`.
#[repr(C)]
pub struct OwnAudioTrackHandle {
    _private: [u8; 0],
}

/// Opaque handle to an audio effect inside a track's effect chain.
///
/// Create with `ownaudio_v1_track_add_effect`; release with `ownaudio_v1_effect_destroy`.
#[repr(C)]
pub struct OwnAudioEffectHandle {
    _private: [u8; 0],
}

/// Mixer-free effect: create, set params, process, destroy — all on the caller's thread.
///
/// Create with `ownaudio_v1_standalone_effect_create`; release with
/// `ownaudio_v1_standalone_effect_destroy`. Not the same object as a mixer twin;
/// sharing one handle between those two paths would race the audio thread.
#[repr(C)]
pub struct OwnAudioStandaloneEffectHandle {
    _private: [u8; 0],
}

/// Opaque handle to the write side of a track's audio-feed ring buffer.
///
/// Create with `ownaudio_v1_track_set_ring_source`; release with
/// `ownaudio_v1_track_source_destroy`.  The matching read side is owned by the
/// track on the audio thread, so the control thread pushes decoded samples
/// through this handle without ever touching the mixer.
#[repr(C)]
pub struct OwnAudioTrackSourceHandle {
    _private: [u8; 0],
}

/// Opaque handle to the control side of a file-backed track source.
///
/// Create with `ownaudio_v1_track_open_file`; release with
/// `ownaudio_v1_file_source_destroy`.  The decoded audio is produced entirely on
/// the native prefetch thread, so — unlike [`OwnAudioTrackSourceHandle`] — the
/// control thread never pushes samples; it only toggles looping, polls the
/// end-of-stream latch and requests seeks.
#[repr(C)]
pub struct OwnAudioFileSourceHandle {
    _private: [u8; 0],
}

/// Opaque handle to the control side of a memory-backed track source.
///
/// Create with `ownaudio_v1_track_open_memory`; release with
/// `ownaudio_v1_memory_source_destroy`.  The interleaved buffer is owned by the
/// audio thread after installation, so — like [`OwnAudioFileSourceHandle`] — the
/// control thread never pushes samples; it only toggles looping, polls the
/// end-of-stream latch and requests seeks.
#[repr(C)]
pub struct OwnAudioMemorySourceHandle {
    _private: [u8; 0],
}

/// Opaque handle to the control side of a group track source.
///
/// Create with `ownaudio_v1_track_open_group`; release with
/// `ownaudio_v1_group_source_destroy`.  The clips play on the audio thread; the
/// control thread adds, moves and removes them, seeks the group's timeline and
/// polls the end-of-stream latch through this handle.
#[repr(C)]
pub struct OwnAudioGroupSourceHandle {
    _private: [u8; 0],
}

/// Opaque handle to a clip loaded for group sources.
///
/// Create with `ownaudio_v1_group_clip_open`; release with
/// `ownaudio_v1_group_clip_destroy`.  Independent of any track: the same clip can
/// be placed on any number of groups, one after the other or at once, without
/// being decoded again.
#[repr(C)]
pub struct OwnAudioGroupClipHandle {
    _private: [u8; 0],
}

/// Opaque handle to the control side of an input-capture track source.
///
/// Create with `ownaudio_v1_track_open_input`; release with
/// `ownaudio_v1_input_source_destroy`.  A native input stream captures on its own
/// audio thread and writes straight into the track's ring buffer (read by the
/// mixer audio thread) — no managed callback is involved, so no audio data ever
/// crosses into managed code.  The control thread only starts/stops capture and
/// reads metering peaks.
#[repr(C)]
pub struct OwnAudioInputSourceHandle {
    _private: [u8; 0],
}

/// Opaque handle to a shared capture bridge — one input stream fanned out to several
/// tracks.
///
/// Create with `ownaudio_v1_capture_open`; release with `ownaudio_v1_capture_close`.
/// Where [`OwnAudioInputSourceHandle`] is one stream per track, this is one stream for all
/// of them, each track taking the physical channels it names. On ASIO that is the
/// difference between working and not: a driver is a single-client affair, and every extra
/// registered callback walks its channel buffers again.
#[repr(C)]
pub struct OwnAudioCaptureHandle {
    _private: [u8; 0],
}

// Internal wrappers

/// Owns one multi-track mixer's control- and audio-side state.
///
/// The [`MultiTrackMixer`] is the audio thread's exclusive data; the control
/// thread (this FFI layer) only ever touches it through `controller`, the
/// lock-free command queue.  Structural changes (tracks, sources, effects,
/// effect parameters) are enqueued on `controller` and drained by the mixer at
/// the top of each render block, so they never race the audio thread.
///
/// `mixer` holds the [`MultiTrackMixer`] until an output stream borrows it (see
/// [`MixerLoan`]), at which point it becomes `None` and the mixer renders on the
/// cpal audio thread.  Parameter reads and structural writes keep working through
/// `controller` regardless.
///
/// Reachable only through [`MixerWrapper`], which is to say only one caller at a
/// time — see the lock there for why.
pub(crate) struct MixerState {
    /// Control-thread command queue / parameter shadow for the mixer.
    pub controller: MixerController,
    /// The mixer itself, `None` while an output stream has it on the audio thread.
    pub mixer: MixerHome,
    /// Shared master-bus block, cloned from the mixer at creation so master gain
    /// can be set and metering peaks read lock-free even after the mixer has been
    /// moved onto the audio thread by an output stream.
    pub master_shared: Arc<MixerShared>,
    /// Output sample rate the mixer was created with (Hz).
    pub sample_rate: f32,
    /// Output channel count the mixer was created with.
    pub channels: u16,
    /// Read side of the master-output capture ring while recording is active.
    /// Installed by `ownaudio_v1_mixer_capture_start`, drained by
    /// `ownaudio_v1_mixer_capture_read`, and dropped by `..._capture_stop`.
    /// The matching writer lives inside the mixer on the audio thread.
    pub capture_reader: Option<ownaudio_core::RingBufferReader>,
    /// Read sides of the live effect-chain taps, keyed by the track id they
    /// watch (`MASTER_EFFECT_TARGET` for the master chain). Installed by
    /// `ownaudio_v1_mixer_fx_tap_start`, dropped by `..._fx_tap_stop`.
    pub fx_tap_readers: Vec<(u64, FxTapReader)>,
}

/// Where a mixer lives between two output streams.
pub(crate) type MixerHome = Arc<Mutex<Option<MultiTrackMixer>>>;

/// A mixer out on an output stream. Goes back home when the stream drops its callback, so
/// the same session can open again on another device after the first one was unplugged.
/// Rendering never touches the lock, only the drop does.
pub(crate) struct MixerLoan {
    mixer: Option<MultiTrackMixer>,
    home: MixerHome,
}

impl MixerLoan {
    /// `None` while another stream still has the mixer.
    pub fn take(home: &MixerHome) -> Option<Self> {
        let mixer = home.lock().unwrap_or_else(|e| e.into_inner()).take()?;
        Some(MixerLoan {
            mixer: Some(mixer),
            home: Arc::clone(home),
        })
    }

    #[inline]
    pub fn mix(&mut self, output: &mut [f32]) {
        if let Some(mixer) = &mut self.mixer {
            mixer.mix(output);
        }
    }
}

impl Drop for MixerLoan {
    fn drop(&mut self) {
        *self.home.lock().unwrap_or_else(|e| e.into_inner()) = self.mixer.take();
    }
}

/// The mixer handle itself: one lock over everything a caller can reach.
///
/// The callers are managed threads — a UI thread, a thread-pool worker running a
/// transport command, a finalizer — and nothing on that side promises they arrive one
/// at a time. Two of them inside [`MixerController`] at once means two `&mut` to the
/// same retirement queue, and a removed track's ring buffer gets dropped twice; it
/// takes hours of playing to hit and lands as a segfault in `Arc::drop_slow`.
///
/// The audio thread never comes here — it owns the [`MultiTrackMixer`] outright once a
/// stream has taken it — so this lock is control-side only and cannot hold up a render
/// block. What it does not solve is destroy racing use: `ownaudio_v1_mixer_destroy`
/// frees the lock along with everything under it.
pub(crate) struct MixerWrapper {
    state: Mutex<MixerState>,
}

impl MixerWrapper {
    pub fn new(state: MixerState) -> Self {
        MixerWrapper {
            state: Mutex::new(state),
        }
    }

    /// Poisoning is nothing to act on here: the panic that set it was already caught at
    /// the FFI boundary and turned into an error code, and this is still the only state
    /// there is.
    pub fn lock(&self) -> MutexGuard<'_, MixerState> {
        self.state.lock().unwrap_or_else(|e| e.into_inner())
    }
}

/// References a track inside a mixer by its stable id.
///
/// The `*mut MixerWrapper` is non-owning; the mixer must outlive all track
/// handles.  The cloned [`TrackShared`] lets parameter setters mutate the track
/// lock-free without dereferencing the mixer pointer, and stays valid even if
/// the track is removed from the mixer.
pub(crate) struct TrackWrapper {
    /// Back-pointer to the owning mixer (non-owning).
    /// Reserved for the structural lock-free command-queue (TODO 2.6), which
    /// will route add/remove through this pointer; parameter setters reach the
    /// track via `shared` instead.
    #[allow(dead_code)]
    pub mixer: *mut MixerWrapper,
    /// Stable id of the track within the mixer.
    pub id: u64,
    /// Shared atomic parameter block for the track.
    pub shared: Arc<TrackShared>,
}

/// Owns a boxed [`ownaudio_core::effects::Effect`] that is not on any mixer chain.
///
/// `set_param` / `process` / `reset` run immediately on the caller's thread — there is
/// no command queue. The matching mixer twin, if any, is a different allocation.
pub(crate) struct StandaloneEffectWrapper {
    pub effect: Box<dyn ownaudio_core::effects::Effect>,
    pub channels: u16,
}

/// References a single effect inside a track's effect chain.
///
/// All pointer fields are non-owning; the mixer must outlive all effect handles.
pub(crate) struct EffectWrapper {
    /// Back-pointer to the owning mixer (non-owning).
    /// Reserved for future use when effect-level mixer queries are added.
    #[allow(dead_code)]
    pub mixer: *mut MixerWrapper,
    /// Stable id of the containing track.
    pub track_id: u64,
    /// Stable id of this effect within the track's chain.  Unlike a positional
    /// index, this stays valid when sibling effects are removed.
    pub effect_id: u64,
}

/// Owns the write side of a track's audio-feed ring buffer.
///
/// The control thread (FFI / C#) pushes decoded interleaved samples through
/// `writer`; the matching [`RingBufferReader`] was installed as the track's
/// [`TrackSource`] on the audio thread.  Both ends are lock-free and
/// independently owned, so dropping this handle never disturbs the audio thread.
///
/// [`RingBufferReader`]: ownaudio_core::RingBufferReader
/// [`TrackSource`]: ownaudio_core::TrackSource
pub(crate) struct TrackSourceWrapper {
    /// Lock-free producer feeding the track's source.
    pub writer: RingBufferWriter,
}

/// Owns the control side of a file-backed track source.
///
/// The matching [`FileTrackSource`] was installed as the track's source on the
/// audio thread, where it decodes on its own prefetch thread. This handle keeps
/// the shared [`FileSourceControl`] so the control thread can toggle looping,
/// poll the finished latch and request seeks without touching the audio thread.
///
/// [`FileTrackSource`]: ownaudio_core::FileTrackSource
pub(crate) struct FileSourceWrapper {
    /// Shared control block for the audio-thread file source.
    pub control: Arc<FileSourceControl>,
}

/// Owns the control side of a memory-backed track source.
///
/// The matching [`MemoryTrackSource`] was installed as the track's source on the
/// audio thread, where it serves its interleaved buffer directly. This handle
/// keeps the shared [`MemorySourceControl`] so the control thread can toggle
/// looping, poll the finished latch and request seeks without touching the audio
/// thread.
///
/// [`MemoryTrackSource`]: ownaudio_core::MemoryTrackSource
pub(crate) struct MemorySourceWrapper {
    /// Shared control block for the audio-thread memory source.
    pub control: Arc<MemorySourceControl>,
}

/// Owns the control side of a group track source.
///
/// The matching [`GroupTrackSource`] was installed as the track's source on the
/// audio thread. Every call on the shared [`GroupSourceControl`] takes `&self` and
/// serialises clip edits behind its own lock, so this wrapper is only ever lent out
/// shared.
///
/// [`GroupTrackSource`]: ownaudio_core::GroupTrackSource
pub(crate) struct GroupSourceWrapper {
    /// Shared control block for the audio-thread group source.
    pub control: Arc<GroupSourceControl>,
}

/// Lock-free peak metering for a native input capture, shared between the cpal
/// capture callback (writer) and the control thread (reader). Values are stored as
/// `f32` bits in an [`AtomicU32`].
pub(crate) struct InputPeaks {
    /// Most recent left-channel capture peak, as `f32` bits.
    pub left: AtomicU32,
    /// Most recent right-channel capture peak, as `f32` bits (equals left on mono).
    pub right: AtomicU32,
}

/// Owns the control side of an input-capture track source.
///
/// The native [`InputStream`] captures on its own audio thread and writes straight
/// into the track's ring buffer (whose reader was installed as the track's source
/// on the mixer audio thread). This handle keeps the stream alive and the shared
/// [`InputPeaks`] so the control thread can start/stop capture and read metering,
/// without ever touching audio data.
pub(crate) struct InputSourceWrapper {
    /// The native input stream feeding the track's ring buffer.
    pub stream: InputStream,
    /// Shared capture peak metering.
    pub peaks: Arc<InputPeaks>,
}

/// Owns the control side of a shared capture bridge.
///
/// The [`InputStream`] captures on its own thread and hands each block to the
/// [`CaptureHub`] living inside its callback; this side only starts/stops it, reads peaks,
/// and attaches or detaches per-track taps through `controller`. No audio data passes
/// through here.
///
/// [`CaptureHub`]: ownaudio_core::CaptureHub
pub(crate) struct CaptureState {
    /// The one input stream every attached track feeds off.
    pub stream: InputStream,
    /// Attach / detach channel into the capture callback.
    pub controller: CaptureController,
    /// Physical capture channels this bridge fans out.
    pub channels: u16,
    /// Shared capture peak metering, measured over the first two physical channels.
    pub peaks: Arc<InputPeaks>,
}

/// The capture handle: the same lock over the same kind of state as [`MixerWrapper`],
/// for the same reason — `controller` is an `&mut` channel and the callers are managed
/// threads that arrive whenever they like.
///
/// One function takes both this lock and the mixer's ([`ownaudio_v1_track_attach_capture`],
/// mixer first, capture second). Keep that order if a second one ever needs the pair.
///
/// [`ownaudio_v1_track_attach_capture`]: crate::ffi_capture::ownaudio_v1_track_attach_capture
pub(crate) struct CaptureWrapper {
    state: Mutex<CaptureState>,
}

impl CaptureWrapper {
    pub fn new(state: CaptureState) -> Self {
        CaptureWrapper {
            state: Mutex::new(state),
        }
    }

    pub fn lock(&self) -> MutexGuard<'_, CaptureState> {
        self.state.lock().unwrap_or_else(|e| e.into_inner())
    }
}

unsafe impl Send for CaptureWrapper {}
unsafe impl Sync for CaptureWrapper {}

/// Casts a raw `*mut OwnAudioCaptureHandle` back to its state, locked for as long as the
/// caller holds the guard.
pub(crate) unsafe fn capture_from_ptr<'a>(
    ptr: *mut OwnAudioCaptureHandle,
) -> Option<MutexGuard<'a, CaptureState>> {
    if ptr.is_null() {
        None
    } else {
        Some((*(ptr as *mut CaptureWrapper)).lock())
    }
}

unsafe impl Send for MixerWrapper {}
unsafe impl Sync for MixerWrapper {}
unsafe impl Send for TrackWrapper {}
unsafe impl Send for EffectWrapper {}
unsafe impl Send for StandaloneEffectWrapper {}
unsafe impl Send for TrackSourceWrapper {}
unsafe impl Send for FileSourceWrapper {}
unsafe impl Sync for FileSourceWrapper {}
unsafe impl Send for MemorySourceWrapper {}
unsafe impl Sync for MemorySourceWrapper {}
unsafe impl Send for GroupSourceWrapper {}
unsafe impl Sync for GroupSourceWrapper {}
unsafe impl Send for InputSourceWrapper {}
unsafe impl Sync for InputSourceWrapper {}

// Helper functions

/// Casts a raw `*mut OwnAudioMixerHandle` back to its state, locked for as long as the
/// caller holds the guard. Every entry point that touches a mixer comes through here,
/// which is what makes the one-at-a-time rule true instead of hoped for.
pub(crate) unsafe fn mixer_from_ptr<'a>(
    ptr: *mut OwnAudioMixerHandle,
) -> Option<MutexGuard<'a, MixerState>> {
    if ptr.is_null() {
        None
    } else {
        Some((*(ptr as *mut MixerWrapper)).lock())
    }
}

/// Casts a raw `*mut OwnAudioTrackHandle` back to `&mut TrackWrapper`.
pub(crate) unsafe fn track_from_ptr<'a>(
    ptr: *mut OwnAudioTrackHandle,
) -> Option<&'a mut TrackWrapper> {
    if ptr.is_null() {
        None
    } else {
        Some(&mut *(ptr as *mut TrackWrapper))
    }
}

/// Casts a raw `*mut OwnAudioEffectHandle` back to `&mut EffectWrapper`.
pub(crate) unsafe fn effect_from_ptr<'a>(
    ptr: *mut OwnAudioEffectHandle,
) -> Option<&'a mut EffectWrapper> {
    if ptr.is_null() {
        None
    } else {
        Some(&mut *(ptr as *mut EffectWrapper))
    }
}

/// Casts a raw `*mut OwnAudioStandaloneEffectHandle` back to `&mut StandaloneEffectWrapper`.
pub(crate) unsafe fn standalone_effect_from_ptr<'a>(
    ptr: *mut OwnAudioStandaloneEffectHandle,
) -> Option<&'a mut StandaloneEffectWrapper> {
    if ptr.is_null() {
        None
    } else {
        Some(&mut *(ptr as *mut StandaloneEffectWrapper))
    }
}

/// Casts a raw `*mut OwnAudioTrackSourceHandle` back to `&mut TrackSourceWrapper`.
pub(crate) unsafe fn track_source_from_ptr<'a>(
    ptr: *mut OwnAudioTrackSourceHandle,
) -> Option<&'a mut TrackSourceWrapper> {
    if ptr.is_null() {
        None
    } else {
        Some(&mut *(ptr as *mut TrackSourceWrapper))
    }
}

/// Casts a raw `*mut OwnAudioFileSourceHandle` back to `&mut FileSourceWrapper`.
pub(crate) unsafe fn file_source_from_ptr<'a>(
    ptr: *mut OwnAudioFileSourceHandle,
) -> Option<&'a mut FileSourceWrapper> {
    if ptr.is_null() {
        None
    } else {
        Some(&mut *(ptr as *mut FileSourceWrapper))
    }
}

/// Casts a raw `*mut OwnAudioMemorySourceHandle` back to `&mut MemorySourceWrapper`.
pub(crate) unsafe fn memory_source_from_ptr<'a>(
    ptr: *mut OwnAudioMemorySourceHandle,
) -> Option<&'a mut MemorySourceWrapper> {
    if ptr.is_null() {
        None
    } else {
        Some(&mut *(ptr as *mut MemorySourceWrapper))
    }
}

/// Casts a raw `*mut OwnAudioGroupClipHandle` back to `&GroupClipData`.
pub(crate) unsafe fn group_clip_from_ptr<'a>(
    ptr: *mut OwnAudioGroupClipHandle,
) -> Option<&'a GroupClipData> {
    if ptr.is_null() {
        None
    } else {
        Some(&*(ptr as *const GroupClipData))
    }
}

/// Casts a raw `*mut OwnAudioGroupSourceHandle` back to `&GroupSourceWrapper`.
pub(crate) unsafe fn group_source_from_ptr<'a>(
    ptr: *mut OwnAudioGroupSourceHandle,
) -> Option<&'a GroupSourceWrapper> {
    if ptr.is_null() {
        None
    } else {
        Some(&*(ptr as *const GroupSourceWrapper))
    }
}

/// Casts a raw `*mut OwnAudioInputSourceHandle` back to `&mut InputSourceWrapper`.
pub(crate) unsafe fn input_source_from_ptr<'a>(
    ptr: *mut OwnAudioInputSourceHandle,
) -> Option<&'a mut InputSourceWrapper> {
    if ptr.is_null() {
        None
    } else {
        Some(&mut *(ptr as *mut InputSourceWrapper))
    }
}
