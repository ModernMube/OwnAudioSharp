use std::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Arc, Mutex};

use cpal::traits::DeviceTrait;

use crate::{
    config::{validate_input_config_adaptive, validate_output_config_adaptive, StreamConfig},
    device::{
        collect_input_devices, collect_output_devices, resolve_duplex_device, resolve_input_device,
        resolve_output_device, AudioDeviceInfo,
    },
    error::{AudioError, Result},
    stream::{InputStream, OutputStream},
    stream_error::StreamErrorState,
};

/// Entry point for all audio I/O operations.
///
/// `AudioEngine` holds a `cpal::Host` that determines which OS audio backend
/// is used for device enumeration and stream creation.  Use [`AudioEngine::new`]
/// for the platform default host (WASAPI on Windows, CoreAudio on macOS, ALSA on Linux),
/// or [`AudioEngine::new_with_host`] to select a specific host explicitly.
pub struct AudioEngine {
    host: cpal::Host,
    /// Devices kept from the last enumeration, so opening a stream by name can skip the
    /// re-enumeration that ASIO cannot serve once a stream is open. A `cpal::Device` is
    /// only metadata — it holds no driver open — so caching it costs nothing.
    output_cache: Mutex<Vec<(String, cpal::Device)>>,
    input_cache: Mutex<Vec<(String, cpal::Device)>>,
    /// ASIO only: one `cpal::Device` instance per name, shared across both directions. Capture
    /// and playback have to be built on the same instance or cpal can't merge them into a duplex,
    /// and the second `ASIOCreateBuffers` wipes the first stream's buffers (render-only capture).
    /// Resolved once before any stream opens and reused, since ASIO can't enumerate afterwards.
    shared_device: Mutex<Vec<(String, cpal::Device)>>,
    /// Linux only: the last output config a probe found served exactly as asked. Probing opens
    /// the PCM, which takes seconds on some cards, so the same open again goes straight in.
    #[cfg(target_os = "linux")]
    probed_output: Mutex<Option<(ProbeKey, cpal::StreamConfig, cpal::SampleFormat)>>,
}

/// Everything a probe's answer depends on: device, rate, channels, format, buffer.
#[cfg(target_os = "linux")]
type ProbeKey = (
    Option<String>,
    u32,
    u16,
    crate::config::SampleFormat,
    Option<u32>,
);

impl AudioEngine {
    /// Creates a new engine instance using the platform default audio host.
    ///
    /// This call is cheap and does not open any audio device.
    pub fn new() -> Result<Self> {
        Ok(AudioEngine::with_host(cpal::default_host()))
    }

    /// Creates a new engine instance using an explicitly provided `cpal::Host`.
    ///
    /// This is used by the FFI layer to select non-default host APIs such as ASIO
    /// on Windows.  Prefer [`AudioEngine::new`] unless a specific host is required.
    pub fn new_with_host(host: cpal::Host) -> Result<Self> {
        Ok(AudioEngine::with_host(host))
    }

    fn with_host(host: cpal::Host) -> Self {
        AudioEngine {
            host,
            output_cache: Mutex::new(Vec::new()),
            input_cache: Mutex::new(Vec::new()),
            shared_device: Mutex::new(Vec::new()),
            #[cfg(target_os = "linux")]
            probed_output: Mutex::new(None),
        }
    }

    /// True when this engine drives the ASIO host, where capture and playback must share one
    /// `cpal::Device` instance. Every other host keeps its separate input/output resolution.
    fn is_asio(&self) -> bool {
        self.host.id().name() == "ASIO"
    }

    /// ASIO only: the one device instance both directions build on. Resolved (and cached) on the
    /// first call — which happens before any stream is open — then reused, since cpal cannot
    /// enumerate ASIO once a driver is loaded. Cloning shares the underlying `asio_streams`.
    fn resolve_shared_device(&self, name: Option<&str>) -> Result<cpal::Device> {
        if let Ok(cache) = self.shared_device.lock() {
            let hit = match name {
                Some(n) => cache.iter().find(|(cn, _)| cn == n).map(|(_, d)| d.clone()),
                None => cache.first().map(|(_, d)| d.clone()),
            };
            if let Some(device) = hit {
                return Ok(device);
            }
        }

        let device = resolve_duplex_device(&self.host, name)?;
        let resolved_name = device
            .description()
            .map(|d| d.name().to_owned())
            .unwrap_or_default();

        if let Ok(mut cache) = self.shared_device.lock() {
            if !cache.iter().any(|(cn, _)| *cn == resolved_name) {
                cache.push((resolved_name, device.clone()));
            }
        }

        Ok(device)
    }

    /// Looks up a previously enumerated output device by name.
    fn cached_output_device(&self, name: &str) -> Option<cpal::Device> {
        let cache = self.output_cache.lock().ok()?;
        cache
            .iter()
            .find(|(cached, _)| cached == name)
            .map(|(_, device)| device.clone())
    }

    /// Capture side counterpart of [`AudioEngine::cached_output_device`].
    fn cached_input_device(&self, name: &str) -> Option<cpal::Device> {
        let cache = self.input_cache.lock().ok()?;
        cache
            .iter()
            .find(|(cached, _)| cached == name)
            .map(|(_, device)| device.clone())
    }

    /// Returns a list of all available output devices on this engine's host.
    ///
    /// Unlike [`crate::device::list_output_devices`], which always queries the
    /// platform default host, this respects the host the engine was created
    /// with, so an ASIO engine lists ASIO devices rather than WASAPI endpoints.
    pub fn list_output_devices(&self) -> Result<Vec<AudioDeviceInfo>> {
        let collected = collect_output_devices(&self.host)?;

        if let Ok(mut cache) = self.output_cache.lock() {
            *cache = collected
                .iter()
                .map(|(device, info)| (info.name.clone(), device.clone()))
                .collect();
        }

        Ok(collected.into_iter().map(|(_, info)| info).collect())
    }

    /// Returns a list of all available input devices on this engine's host.
    ///
    /// Unlike [`crate::device::list_input_devices`], which always queries the
    /// platform default host, this respects the host the engine was created
    /// with, so an ASIO engine lists ASIO devices rather than WASAPI endpoints.
    pub fn list_input_devices(&self) -> Result<Vec<AudioDeviceInfo>> {
        let collected = collect_input_devices(&self.host)?;

        if let Ok(mut cache) = self.input_cache.lock() {
            *cache = collected
                .iter()
                .map(|(device, info)| (info.name.clone(), device.clone()))
                .collect();
        }

        Ok(collected.into_iter().map(|(_, info)| info).collect())
    }

    /// Opens an output stream on the given device (or the system default if
    /// `device` is `None`).
    ///
    /// `callback` is invoked on the audio real-time thread for every buffer.
    /// It receives a mutable slice of interleaved f32 samples that it must
    /// fill completely.
    ///
    /// # Real-time safety
    /// The callback runs on a high-priority OS thread. It must **not**:
    /// - allocate heap memory (`Vec::new`, `String`, `Box`, etc.)
    /// - acquire a non-real-time-safe lock
    /// - perform blocking I/O
    pub fn open_output_stream(
        &self,
        device: Option<&AudioDeviceInfo>,
        config: &StreamConfig,
        callback: impl FnMut(&mut [f32]) + Send + 'static,
    ) -> Result<OutputStream> {
        let cpal_device = if self.is_asio() {
            self.resolve_shared_device(device.map(|d| d.name.as_str()))?
        } else {
            match device.map(|d| d.name.as_str()) {
                Some(name) => match self.cached_output_device(name) {
                    Some(cached) => cached,
                    None => resolve_output_device(&self.host, Some(name))?,
                },
                None => resolve_output_device(&self.host, None)?,
            }
        };

        #[cfg(target_os = "linux")]
        {
            self.open_output_probed_once(device, &cpal_device, config, callback)
        }
        #[cfg(not(target_os = "linux"))]
        {
            let probed = validate_output_config_adaptive(&cpal_device, config)?;
            Self::build_output(&cpal_device, config, probed, callback)
        }
    }

    /// Probes the device only when this very open has not been probed before. A remembered
    /// config that no longer opens costs one extra attempt, then it is probed as ever.
    #[cfg(target_os = "linux")]
    fn open_output_probed_once(
        &self,
        device: Option<&AudioDeviceInfo>,
        cpal_device: &cpal::Device,
        config: &StreamConfig,
        callback: impl FnMut(&mut [f32]) + Send + 'static,
    ) -> Result<OutputStream> {
        let key: ProbeKey = (
            device.map(|d| d.name.clone()),
            config.sample_rate,
            config.channels,
            config.sample_format,
            config.buffer_size_frames,
        );

        // Only read, never taken out: a failed open mostly means somebody else has the PCM,
        // and that says nothing against the config.
        let known = self.probed_output.lock().ok().and_then(|slot| {
            slot.as_ref()
                .filter(|(k, _, _)| *k == key)
                .map(|&(_, stream_config, format)| (stream_config, format))
        });

        let Some((stream_config, format)) = known else {
            let probed = validate_output_config_adaptive(cpal_device, config)?;
            let stream = Self::build_output(cpal_device, config, probed, callback)?;
            self.remember_probe(key, config, probed);
            return Ok(stream);
        };

        // cpal swallows the callback of an open that fails, and a second attempt needs it. So it
        // waits in a slot until the first block, which a failed open never gets to.
        let slot = Arc::new(Mutex::new(Some(callback)));
        let deferred = || {
            let slot = Arc::clone(&slot);
            let mut own = None;
            move |data: &mut [f32]| {
                if own.is_none() {
                    own = slot.try_lock().ok().and_then(|mut s| s.take());
                }
                match own.as_mut() {
                    Some(callback) => callback(data),
                    None => data.fill(0.0),
                }
            }
        };

        let probed = (stream_config, format, stream_config.channels);
        if let Ok(stream) = Self::build_output(cpal_device, config, probed, deferred()) {
            self.remember_probe(key, config, probed);
            return Ok(stream);
        }

        let probed = validate_output_config_adaptive(cpal_device, config)?;
        let stream = Self::build_output(cpal_device, config, probed, deferred())?;
        self.remember_probe(key, config, probed);
        Ok(stream)
    }

    /// Only an exact match is kept: an adapted one depends on what the device offers today,
    /// and it clears whatever was remembered before.
    #[cfg(target_os = "linux")]
    fn remember_probe(
        &self,
        key: ProbeKey,
        config: &StreamConfig,
        (stream_config, format, channels): (cpal::StreamConfig, cpal::SampleFormat, u16),
    ) {
        let exact = channels == config.channels
            && format == crate::config::to_cpal_format(config.sample_format);
        if let Ok(mut slot) = self.probed_output.lock() {
            *slot = exact.then_some((key, stream_config, format));
        }
    }

    /// Builds the output stream on a device whose config is already settled.
    fn build_output(
        cpal_device: &cpal::Device,
        config: &StreamConfig,
        (stream_config, sample_format, device_channels): (
            cpal::StreamConfig,
            cpal::SampleFormat,
            u16,
        ),
        mut callback: impl FnMut(&mut [f32]) + Send + 'static,
    ) -> Result<OutputStream> {
        // Shared error state: the cpal error callback records device-lost /
        // backend failures here, and the returned stream hands the same Arc to
        // the control side so it can poll and surface the fault instead of it
        // being lost to an eprintln. The closure is moved into exactly one of the
        // mutually-exclusive sample-format arms below.
        let error_state = Arc::new(StreamErrorState::new());
        let err_fn = {
            let error_state = Arc::clone(&error_state);
            move |e: cpal::Error| stream_failed(&error_state, &e, "output")
        };

        // Pre-allocate the f32 conversion buffer once, at stream-init time.  If
        // buffer_size_frames is known we size it exactly; otherwise we use a
        // conservative upper bound (4096 frames × channels) that fits any
        // realistic callback buffer.  In the callback we only ever take a
        // sub-slice (`tmp[..data.len()]`); the buffer is grown solely if the OS
        // hands us a larger buffer than anticipated — a one-time amortized cost,
        // never a per-callback allocation in steady state.
        let frames_hint = config.buffer_size_frames.unwrap_or(4096) as usize;
        let pre_alloc = frames_hint * device_channels as usize;

        // The mix keeps the session's own width; only the last step widens it to what
        // the driver asked for, so per-track channel routing still addresses the
        // session's channels and nothing downstream sees the device count.
        let src_channels = config.channels.max(1) as usize;
        let dst_channels = device_channels.max(1) as usize;
        let mut mix_scratch: Vec<f32> = vec![0.0; frames_hint * src_channels];
        // Only the stream's own thread can raise itself, so it does that on its first block
        #[cfg(target_os = "linux")]
        let mut promoted = false;
        let blocks = Arc::clone(&error_state);
        let mut adapted = move |data: &mut [f32]| {
            blocks.block_done();
            #[cfg(target_os = "linux")]
            if !promoted {
                promoted = true;
                crate::rt_priority::promote_current_thread();
            }
            if src_channels == dst_channels {
                callback(data);
                return;
            }
            let needed = data.len() / dst_channels * src_channels;
            if needed > mix_scratch.len() {
                mix_scratch.resize(needed, 0.0);
            }
            let mix = &mut mix_scratch[..needed];
            callback(mix);
            crate::format::spread_channels_into(mix, src_channels, data, dst_channels);
        };

        // Hardware playback latency, refreshed from the cpal timestamp on every
        // callback (`playback - callback`). The Arc is cloned into whichever
        // sample-format arm below actually runs, and the same Arc is handed to
        // the returned stream so the control side can read it.
        let latency_frames = Arc::new(AtomicU32::new(0));
        let sample_rate = config.sample_rate;

        // DSP load accounting: every callback books how long it took against the
        // wall-clock budget its frame count buys. Same Arc goes to the returned
        // stream so the control side can read it while audio runs.
        let load_counters = Arc::new(crate::load::LoadCounters::new(sample_rate));

        // What the driver really hands us per callback. cpal takes BufferSize::Fixed
        // as a request, not a promise, so the callback length is the only truth here.
        let callback_frames = Arc::new(AtomicU32::new(0));

        // cpal 0.18: build_*_stream takes StreamConfig by value (it is Copy).
        //
        // Every data callback body is wrapped in `rt_guard::guard_output` so a
        // panic (from the user/FFI callback or a format-conversion bug) can
        // never unwind across the cpal/C audio-thread frame (UB).  On panic the
        // device buffer is filled with per-format silence.
        let stream = match sample_format {
            cpal::SampleFormat::F32 => {
                let lat = Arc::clone(&latency_frames);
                let load = Arc::clone(&load_counters);
                let cb_frames = Arc::clone(&callback_frames);
                cpal_device.build_output_stream(
                    stream_config,
                    move |data: &mut [f32], info: &cpal::OutputCallbackInfo| {
                        store_output_latency(&lat, info, sample_rate);
                        let frames = (data.len() / dst_channels) as u64;
                        cb_frames.store(frames as u32, Ordering::Relaxed);
                        crate::load::measured(&load, frames, || {
                            crate::rt_guard::guard_output(data, 0.0, |buf| adapted(buf));
                        });
                    },
                    err_fn,
                    None,
                )?
            }
            cpal::SampleFormat::I16 => {
                let mut tmp = vec![0f32; pre_alloc];
                let lat = Arc::clone(&latency_frames);
                let load = Arc::clone(&load_counters);
                let cb_frames = Arc::clone(&callback_frames);
                cpal_device.build_output_stream(
                    stream_config,
                    move |data: &mut [i16], info: &cpal::OutputCallbackInfo| {
                        store_output_latency(&lat, info, sample_rate);
                        let frames = (data.len() / dst_channels) as u64;
                        cb_frames.store(frames as u32, Ordering::Relaxed);
                        crate::load::measured(&load, frames, || {
                            crate::rt_guard::guard_output(data, 0i16, |data| {
                                if data.len() > tmp.len() {
                                    tmp.resize(data.len(), 0.0);
                                }
                                let buf = &mut tmp[..data.len()];
                                adapted(buf);
                                crate::format::f32_to_i16(buf, data);
                            });
                        });
                    },
                    err_fn,
                    None,
                )?
            }
            cpal::SampleFormat::I32 => {
                let mut tmp = vec![0f32; pre_alloc];
                let lat = Arc::clone(&latency_frames);
                let load = Arc::clone(&load_counters);
                let cb_frames = Arc::clone(&callback_frames);
                cpal_device.build_output_stream(
                    stream_config,
                    move |data: &mut [i32], info: &cpal::OutputCallbackInfo| {
                        store_output_latency(&lat, info, sample_rate);
                        let frames = (data.len() / dst_channels) as u64;
                        cb_frames.store(frames as u32, Ordering::Relaxed);
                        crate::load::measured(&load, frames, || {
                            crate::rt_guard::guard_output(data, 0i32, |data| {
                                if data.len() > tmp.len() {
                                    tmp.resize(data.len(), 0.0);
                                }
                                let buf = &mut tmp[..data.len()];
                                adapted(buf);
                                crate::format::f32_to_i32(buf, data);
                            });
                        });
                    },
                    err_fn,
                    None,
                )?
            }
            cpal::SampleFormat::U16 => {
                let mut tmp = vec![0f32; pre_alloc];
                let lat = Arc::clone(&latency_frames);
                let load = Arc::clone(&load_counters);
                let cb_frames = Arc::clone(&callback_frames);
                cpal_device.build_output_stream(
                    stream_config,
                    move |data: &mut [u16], info: &cpal::OutputCallbackInfo| {
                        store_output_latency(&lat, info, sample_rate);
                        let frames = (data.len() / dst_channels) as u64;
                        cb_frames.store(frames as u32, Ordering::Relaxed);
                        crate::load::measured(&load, frames, || {
                            // u16 silence is the mid-point (32768), not 0.
                            crate::rt_guard::guard_output(data, 32768u16, |data| {
                                if data.len() > tmp.len() {
                                    tmp.resize(data.len(), 0.0);
                                }
                                let buf = &mut tmp[..data.len()];
                                adapted(buf);
                                crate::format::f32_to_u16(buf, data);
                            });
                        });
                    },
                    err_fn,
                    None,
                )?
            }
            other => {
                return Err(AudioError::UnsupportedConfig(format!(
                    "unhandled sample format: {other:?}"
                )))
            }
        };

        Ok(OutputStream {
            stream,
            error_state,
            latency_frames,
            callback_frames,
            load_counters,
            device_channels,
        })
    }

    /// The device an input stream would be built on, resolved exactly the way
    /// [`AudioEngine::open_input_stream`] resolves it: shared with the output on ASIO (where
    /// both directions must sit on one `cpal::Device`), cached or freshly looked up
    /// everywhere else.
    ///
    /// Having this in one place is what keeps a capture bridge from quietly landing on a
    /// different card than the one the configuration names.
    fn resolve_input_target(&self, device: Option<&AudioDeviceInfo>) -> Result<cpal::Device> {
        if self.is_asio() {
            return self.resolve_shared_device(device.map(|d| d.name.as_str()));
        }
        match device.map(|d| d.name.as_str()) {
            Some(name) => match self.cached_input_device(name) {
                Some(cached) => Ok(cached),
                None => resolve_input_device(&self.host, Some(name)),
            },
            None => resolve_input_device(&self.host, None),
        }
    }

    /// Widest capture configuration the given input device offers, asked of the device
    /// itself rather than of the host — so it still answers on ASIO, where enumeration is
    /// off the table once a driver is loaded.
    ///
    /// This is what a capture bridge opens at: all the physical inputs at once, so each live
    /// track can pick its own channels out of the one stream.
    pub fn max_input_channels(&self, device: Option<&AudioDeviceInfo>) -> Result<u16> {
        let cpal_device = self.resolve_input_target(device)?;
        let widest = cpal_device
            .supported_input_configs()?
            .map(|range| range.channels())
            .max()
            .unwrap_or(0);

        match widest {
            0 => Err(AudioError::UnsupportedConfig(
                "device reports no input configuration".into(),
            )),
            n => Ok(n),
        }
    }

    /// Opens an input stream on the given device (or the system default if
    /// `device` is `None`).
    ///
    /// `callback` receives a read-only slice of interleaved f32 samples for
    /// each captured buffer.
    ///
    /// # Real-time safety
    /// Same constraints apply as for [`open_output_stream`].
    pub fn open_input_stream(
        &self,
        device: Option<&AudioDeviceInfo>,
        config: &StreamConfig,
        mut callback: impl FnMut(&[f32]) + Send + 'static,
    ) -> Result<InputStream> {
        let cpal_device = self.resolve_input_target(device)?;
        let (stream_config, sample_format, device_channels) =
            validate_input_config_adaptive(&cpal_device, config)?;

        // See `open_output_stream` for the rationale; the input path mirrors it.
        let error_state = Arc::new(StreamErrorState::new());
        let err_fn = {
            let error_state = Arc::clone(&error_state);
            move |e: cpal::Error| stream_failed(&error_state, &e, "input")
        };

        // `tmp` (used by the integer paths below) holds device-native frames, so
        // size it by the device channel count; `remap_scratch` holds the adapted
        // output, so size it by the requested count.
        let frames_hint = config.buffer_size_frames.unwrap_or(4096) as usize;
        let pre_alloc = frames_hint * device_channels as usize;

        // Adapt the device-native channel count to the requested one before the
        // samples reach the user callback, so a mono-only capture device still
        // feeds a stereo stream (and vice versa). Pre-sized so the remap allocates
        // nothing on the audio thread once running; an exact match copies nothing.
        let src_channels = device_channels as usize;
        let dst_channels = config.channels as usize;
        let mut remap_scratch: Vec<f32> = Vec::with_capacity(frames_hint * dst_channels);
        // Only the stream's own thread can raise itself, so it does that on its first block
        #[cfg(target_os = "linux")]
        let mut promoted = false;
        let blocks = Arc::clone(&error_state);
        let mut adapted = move |data: &[f32]| {
            blocks.block_done();
            #[cfg(target_os = "linux")]
            if !promoted {
                promoted = true;
                crate::rt_priority::promote_current_thread();
            }
            if src_channels == dst_channels {
                callback(data);
            } else {
                crate::format::remap_channels_into(
                    data,
                    src_channels,
                    dst_channels,
                    &mut remap_scratch,
                );
                callback(&remap_scratch);
            }
        };

        // Hardware capture latency, refreshed from the cpal timestamp on every
        // callback (`callback - capture`). Cloned into whichever sample-format
        // arm runs; the same Arc is handed to the returned stream.
        let latency_frames = Arc::new(AtomicU32::new(0));
        let callback_frames = Arc::new(AtomicU32::new(0));
        let sample_rate = config.sample_rate;

        // `data` is still device-native here — the remap runs inside `adapted` — so
        // the frame count divides by the device channel count, not the requested one.
        let src_frame = device_channels.max(1) as usize;

        // Each input callback body is wrapped in `rt_guard::guard_input` so a
        // panic cannot unwind across the cpal/C audio-thread frame (UB).  Input
        // has no output buffer to sanitise, so the panic is simply swallowed.
        let stream = match sample_format {
            cpal::SampleFormat::F32 => {
                let lat = Arc::clone(&latency_frames);
                let cb_frames = Arc::clone(&callback_frames);
                cpal_device.build_input_stream(
                    stream_config,
                    move |data: &[f32], info: &cpal::InputCallbackInfo| {
                        store_input_latency(&lat, info, sample_rate);
                        cb_frames.store((data.len() / src_frame) as u32, Ordering::Relaxed);
                        crate::rt_guard::guard_input(|| adapted(data));
                    },
                    err_fn,
                    None,
                )?
            }
            cpal::SampleFormat::I16 => {
                let mut tmp = vec![0f32; pre_alloc];
                let lat = Arc::clone(&latency_frames);
                let cb_frames = Arc::clone(&callback_frames);
                cpal_device.build_input_stream(
                    stream_config,
                    move |data: &[i16], info: &cpal::InputCallbackInfo| {
                        store_input_latency(&lat, info, sample_rate);
                        cb_frames.store((data.len() / src_frame) as u32, Ordering::Relaxed);
                        crate::rt_guard::guard_input(|| {
                            if data.len() > tmp.len() {
                                tmp.resize(data.len(), 0.0);
                            }
                            let buf = &mut tmp[..data.len()];
                            crate::format::i16_to_f32(data, buf);
                            adapted(buf);
                        });
                    },
                    err_fn,
                    None,
                )?
            }
            cpal::SampleFormat::I32 => {
                let mut tmp = vec![0f32; pre_alloc];
                let lat = Arc::clone(&latency_frames);
                let cb_frames = Arc::clone(&callback_frames);
                cpal_device.build_input_stream(
                    stream_config,
                    move |data: &[i32], info: &cpal::InputCallbackInfo| {
                        store_input_latency(&lat, info, sample_rate);
                        cb_frames.store((data.len() / src_frame) as u32, Ordering::Relaxed);
                        crate::rt_guard::guard_input(|| {
                            if data.len() > tmp.len() {
                                tmp.resize(data.len(), 0.0);
                            }
                            let buf = &mut tmp[..data.len()];
                            crate::format::i32_to_f32(data, buf);
                            adapted(buf);
                        });
                    },
                    err_fn,
                    None,
                )?
            }
            cpal::SampleFormat::U16 => {
                let mut tmp = vec![0f32; pre_alloc];
                let lat = Arc::clone(&latency_frames);
                let cb_frames = Arc::clone(&callback_frames);
                cpal_device.build_input_stream(
                    stream_config,
                    move |data: &[u16], info: &cpal::InputCallbackInfo| {
                        store_input_latency(&lat, info, sample_rate);
                        cb_frames.store((data.len() / src_frame) as u32, Ordering::Relaxed);
                        crate::rt_guard::guard_input(|| {
                            if data.len() > tmp.len() {
                                tmp.resize(data.len(), 0.0);
                            }
                            let buf = &mut tmp[..data.len()];
                            crate::format::u16_to_f32(data, buf);
                            adapted(buf);
                        });
                    },
                    err_fn,
                    None,
                )?
            }
            other => {
                return Err(AudioError::UnsupportedConfig(format!(
                    "unhandled sample format: {other:?}"
                )))
            }
        };

        Ok(InputStream {
            stream,
            error_state,
            latency_frames,
            callback_frames,
            device_channels,
        })
    }
}

/// Turns the gap between two cpal stream instants (the later one first) into a
/// frame count. cpal already folds the hardware latency into the capture/playback
/// timestamps, so this just reads it back out. Saturates to 0 if the order flips.
#[inline]
fn latency_frames_between(
    later: cpal::StreamInstant,
    earlier: cpal::StreamInstant,
    sample_rate: u32,
) -> u32 {
    let secs = later.duration_since(earlier).as_secs_f64();
    (secs * sample_rate as f64).round() as u32
}

/// Store the capture-side hardware latency: how far behind the callback the ADC
/// sat when these samples were grabbed (`callback - capture`).
#[inline]
fn store_input_latency(slot: &AtomicU32, info: &cpal::InputCallbackInfo, sample_rate: u32) {
    let ts = info.timestamp();
    let frames = latency_frames_between(ts.callback, ts.capture, sample_rate);
    slot.store(frames, Ordering::Relaxed);
}

/// cpal's error callback, the same for both directions.
fn stream_failed(state: &StreamErrorState, err: &cpal::Error, direction: &str) {
    if state.record(err) {
        eprintln!("[ownaudio-core] {direction} stream error: {err}");
    }

    // On ALSA this is the stream's own thread and cpal asks again at once, a failing backend
    // would keep a whole core busy
    if cfg!(target_os = "linux") && err.kind() == cpal::ErrorKind::BackendError {
        std::thread::sleep(std::time::Duration::from_millis(1));
    }
}

/// Store the playback-side hardware latency: how far ahead of the DAC the
/// callback runs (`playback - callback`).
#[inline]
fn store_output_latency(slot: &AtomicU32, info: &cpal::OutputCallbackInfo, sample_rate: u32) {
    let ts = info.timestamp();
    let frames = latency_frames_between(ts.playback, ts.callback, sample_rate);
    slot.store(frames, Ordering::Relaxed);
}

impl Default for AudioEngine {
    fn default() -> Self {
        AudioEngine::with_host(cpal::default_host())
    }
}

#[cfg(all(test, target_os = "linux"))]
mod tests {
    use super::*;

    fn asked() -> StreamConfig {
        StreamConfig {
            sample_rate: 48_000,
            channels: 2,
            sample_format: crate::config::SampleFormat::F32,
            buffer_size_frames: Some(512),
        }
    }

    fn served(channels: u16) -> (cpal::StreamConfig, cpal::SampleFormat, u16) {
        let config = cpal::StreamConfig {
            channels,
            sample_rate: 48_000,
            buffer_size: cpal::BufferSize::Fixed(512),
        };
        (config, cpal::SampleFormat::F32, channels)
    }

    fn key() -> ProbeKey {
        let c = asked();
        (
            None,
            c.sample_rate,
            c.channels,
            c.sample_format,
            c.buffer_size_frames,
        )
    }

    /// Needs no sound card, nothing is opened here.
    #[test]
    fn an_adapted_config_wipes_the_remembered_one() {
        let engine = AudioEngine::default();

        engine.remember_probe(key(), &asked(), served(2));
        assert!(engine.probed_output.lock().unwrap().is_some());

        engine.remember_probe(key(), &asked(), served(4));
        assert!(engine.probed_output.lock().unwrap().is_none());
    }
}
