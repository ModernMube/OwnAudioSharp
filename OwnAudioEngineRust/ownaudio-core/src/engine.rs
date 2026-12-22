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
        let error_state = Arc::new(StreamErrorState::new());
        let err_fn = {
            let error_state = Arc::clone(&error_state);
            move |e: cpal::Error| stream_failed(&error_state, &e, "output")
        };

        // Buffers are made here, for the asked block size or a roomy guess. They only grow if the
        // OS comes with a bigger block than that.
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
        let adapted = move |data: &mut [f32]| {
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

        let probe = OutputProbe {
            channels: dst_channels,
            sample_rate: config.sample_rate,
            latency_frames: Arc::new(AtomicU32::new(0)),
            callback_frames: Arc::new(AtomicU32::new(0)),
            load: Arc::new(crate::load::LoadCounters::new(config.sample_rate)),
        };
        let latency_frames = Arc::clone(&probe.latency_frames);
        let callback_frames = Arc::clone(&probe.callback_frames);
        let load_counters = Arc::clone(&probe.load);

        use crate::format::{f32_to_i16, f32_to_i32, f32_to_u16};
        let (dev, cfg) = (cpal_device, stream_config);
        let stream = match sample_format {
            cpal::SampleFormat::F32 => output_stream(dev, cfg, 0.0, probe, err_fn, adapted),
            cpal::SampleFormat::I16 => {
                let render = rendered_as(pre_alloc, f32_to_i16, adapted);
                output_stream(dev, cfg, 0i16, probe, err_fn, render)
            }
            cpal::SampleFormat::I32 => {
                let render = rendered_as(pre_alloc, f32_to_i32, adapted);
                output_stream(dev, cfg, 0i32, probe, err_fn, render)
            }
            // Silence is the mid-point here, not 0.
            cpal::SampleFormat::U16 => {
                let render = rendered_as(pre_alloc, f32_to_u16, adapted);
                output_stream(dev, cfg, 32768u16, probe, err_fn, render)
            }
            other => return Err(unhandled_format(other)),
        }?;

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

        let error_state = Arc::new(StreamErrorState::new());
        let err_fn = {
            let error_state = Arc::clone(&error_state);
            move |e: cpal::Error| stream_failed(&error_state, &e, "input")
        };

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
        let adapted = move |data: &[f32]| {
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

        // Still device-native in the callback, the remap runs inside `adapted`.
        let probe = InputProbe {
            channels: src_channels.max(1),
            sample_rate: config.sample_rate,
            latency_frames: Arc::new(AtomicU32::new(0)),
            callback_frames: Arc::new(AtomicU32::new(0)),
        };
        let latency_frames = Arc::clone(&probe.latency_frames);
        let callback_frames = Arc::clone(&probe.callback_frames);

        use crate::format::{i16_to_f32, i32_to_f32, u16_to_f32};
        let (dev, cfg) = (&cpal_device, stream_config);
        let stream = match sample_format {
            cpal::SampleFormat::F32 => input_stream(dev, cfg, probe, err_fn, adapted),
            cpal::SampleFormat::I16 => {
                let capture = captured_from(pre_alloc, i16_to_f32, adapted);
                input_stream(dev, cfg, probe, err_fn, capture)
            }
            cpal::SampleFormat::I32 => {
                let capture = captured_from(pre_alloc, i32_to_f32, adapted);
                input_stream(dev, cfg, probe, err_fn, capture)
            }
            cpal::SampleFormat::U16 => {
                let capture = captured_from(pre_alloc, u16_to_f32, adapted);
                input_stream(dev, cfg, probe, err_fn, capture)
            }
            other => return Err(unhandled_format(other)),
        }?;

        Ok(InputStream {
            stream,
            error_state,
            latency_frames,
            callback_frames,
            device_channels,
        })
    }
}

/// What an output callback notes down for the control side, block by block.
struct OutputProbe {
    channels: usize,
    sample_rate: u32,
    latency_frames: Arc<AtomicU32>,
    /// What the driver really hands us. cpal takes `BufferSize::Fixed` as a request, not a promise.
    callback_frames: Arc<AtomicU32>,
    load: Arc<crate::load::LoadCounters>,
}

/// Capture side counterpart of [`OutputProbe`].
struct InputProbe {
    channels: usize,
    sample_rate: u32,
    latency_frames: Arc<AtomicU32>,
    callback_frames: Arc<AtomicU32>,
}

/// Opens an output stream in the device's own format. `silence` is what goes out when `render`
/// panics, a panic must not unwind into cpal's C frames.
fn output_stream<T: cpal::SizedSample + Send + 'static>(
    device: &cpal::Device,
    config: cpal::StreamConfig,
    silence: T,
    probe: OutputProbe,
    err_fn: impl FnMut(cpal::Error) + Send + 'static,
    mut render: impl FnMut(&mut [T]) + Send + 'static,
) -> Result<cpal::Stream> {
    let stream = device.build_output_stream(
        config,
        move |data: &mut [T], info: &cpal::OutputCallbackInfo| {
            store_output_latency(&probe.latency_frames, info, probe.sample_rate);
            let frames = data.len() / probe.channels;
            probe
                .callback_frames
                .store(frames as u32, Ordering::Relaxed);
            crate::load::measured(&probe.load, frames as u64, || {
                crate::rt_guard::guard_output(data, silence, |data| render(data));
            });
        },
        err_fn,
        None,
    )?;
    Ok(stream)
}

/// Same for capture. There is nothing to silence here, a panic is just swallowed.
fn input_stream<T: cpal::SizedSample>(
    device: &cpal::Device,
    config: cpal::StreamConfig,
    probe: InputProbe,
    err_fn: impl FnMut(cpal::Error) + Send + 'static,
    mut capture: impl FnMut(&[T]) + Send + 'static,
) -> Result<cpal::Stream> {
    let stream = device.build_input_stream(
        config,
        move |data: &[T], info: &cpal::InputCallbackInfo| {
            store_input_latency(&probe.latency_frames, info, probe.sample_rate);
            let frames = data.len() / probe.channels;
            probe
                .callback_frames
                .store(frames as u32, Ordering::Relaxed);
            crate::rt_guard::guard_input(|| capture(data));
        },
        err_fn,
        None,
    )?;
    Ok(stream)
}

/// Lets an f32 `render` fill a device that wants another format.
fn rendered_as<T>(
    samples: usize,
    convert: fn(&[f32], &mut [T]),
    mut render: impl FnMut(&mut [f32]),
) -> impl FnMut(&mut [T]) {
    let mut tmp = vec![0.0f32; samples];
    move |data| {
        if data.len() > tmp.len() {
            tmp.resize(data.len(), 0.0);
        }
        let buf = &mut tmp[..data.len()];
        render(buf);
        convert(buf, data);
    }
}

/// The other way round, for what a device captured.
fn captured_from<T>(
    samples: usize,
    convert: fn(&[T], &mut [f32]),
    mut capture: impl FnMut(&[f32]),
) -> impl FnMut(&[T]) {
    let mut tmp = vec![0.0f32; samples];
    move |data| {
        if data.len() > tmp.len() {
            tmp.resize(data.len(), 0.0);
        }
        let buf = &mut tmp[..data.len()];
        convert(data, buf);
        capture(buf);
    }
}

fn unhandled_format(format: cpal::SampleFormat) -> AudioError {
    AudioError::UnsupportedConfig(format!("unhandled sample format: {format:?}"))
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

#[cfg(test)]
mod format_tests {
    use super::*;
    use crate::format::{f32_to_i16, f32_to_i32, f32_to_u16, i16_to_f32, i32_to_f32, u16_to_f32};

    /// The second block is bigger than the buffer was made for.
    #[test]
    fn a_render_reaches_the_device_in_its_own_format() {
        fn play<T: Copy + Default>(convert: fn(&[f32], &mut [T])) -> [T; 6] {
            let mut render = rendered_as(2, convert, |buf| {
                buf.fill(0.0);
                buf[0] = 0.5;
            });
            render(&mut [T::default(); 2]);
            let mut out = [T::default(); 6];
            render(&mut out);
            out
        }

        let i16s = play(f32_to_i16);
        assert!((i16s[0] - 16_384).abs() <= 1 && i16s[1..] == [0; 5]);
        let i32s = play(f32_to_i32);
        assert!((i32s[0] - (1 << 30)).abs() <= 1 && i32s[1..] == [0; 5]);
        let u16s = play(f32_to_u16);
        assert!(u16s[0].abs_diff(49_152) <= 1);
        assert!(u16s[1..].iter().all(|s| s.abs_diff(32_768) <= 1));
    }

    #[test]
    fn a_capture_arrives_as_f32() {
        fn record<T>(convert: fn(&[T], &mut [f32]), data: &[T]) -> Vec<f32> {
            let mut got = Vec::new();
            captured_from(1, convert, |buf| got.extend_from_slice(buf))(data);
            got
        }

        for got in [
            record(i16_to_f32, &[0i16, -16_384, 8_192]),
            record(i32_to_f32, &[0i32, -(1 << 30), 1 << 29]),
            record(u16_to_f32, &[32_768u16, 16_384, 40_960]),
        ] {
            assert_eq!(got.len(), 3);
            for (g, want) in got.iter().zip([0.0, -0.5, 0.25]) {
                assert!((g - want).abs() < 1e-3, "{got:?}");
            }
        }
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
