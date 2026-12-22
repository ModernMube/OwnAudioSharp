using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Ownaudio.Native.RustAudio.Interop;
using Ownaudio.Safe.Exceptions;
using Ownaudio.Safe.Handles;

namespace Ownaudio.Audio.Tracks;

/// <summary>
/// One track inside a <see cref="MultiTrackSession"/>. Feed it with Write, everything
/// else (gain/pan/tempo/pitch) goes straight down to the Rust side.
/// </summary>
public sealed class AudioTrack : IDisposable
{
    #region Fields

    /// <summary>
    /// Ring capacity in seconds of audio. Enough look-ahead that a producer can run
    /// ahead of the audio thread without overflowing.
    /// </summary>
    public const float SourceBufferSeconds = 2.0f;

    private readonly TrackHandle _handle;
    private readonly ushort _channels;
    private TrackSourceHandle _sourceHandle;
    private readonly IntPtr _mixerHandle;
    private readonly float _sampleRate;
    private bool _disposed;

    private float _gain            = 1.0f;
    private float _pan             = 0.0f;
    private float _tempo           = 1.0f;
    private float _pitchSemitones  = 0.0f;
    private bool  _muted           = false;
    private bool  _tapping         = false;
    private int   _sourceChannels  = 0;

    #endregion

    #region Construction

    internal AudioTrack(TrackHandle handle, IntPtr mixerHandle, float sampleRate, ushort channels)
    {
        _handle      = handle;
        _mixerHandle = mixerHandle;
        _sampleRate  = sampleRate;
        _channels    = Math.Max((ushort)1, channels);
        Effects      = new TrackEffectChain(mixerHandle, handle.DangerousGetHandle());

        _sourceHandle = _installRingSource();
    }

    /// <summary>
    /// Hangs a fresh lock-free ring on the track and hands back its write handle.
    /// </summary>
    private TrackSourceHandle _installRingSource()
    {
        nuint capacity = (nuint)Math.Max(1, (long)(_sampleRate * _channels * SourceBufferSeconds));
        int code = OwnAudioNative.ownaudio_v1_track_set_ring_source(
            _mixerHandle,
            _handle.DangerousGetHandle(),
            capacity,
            out IntPtr rawSource);
        ErrorCodeMapper.ThrowIfError(code, nameof(_installRingSource));

        var handle = new TrackSourceHandle();
        Marshal.InitHandle(handle, rawSource);
        return handle;
    }

    #endregion

    #region Propertyes

    /// <summary>
    /// The track's effect chain.
    /// </summary>
    public TrackEffectChain Effects { get; }

    /// <summary>
    /// Linear gain, 1.0 = unity. The sync tick re-assigns this every tick, so we skip
    /// the P/Invoke when nothing changed — the mirror starts at the native default.
    /// </summary>
    public float Gain
    {
        get => _gain;
        set
        {
            float clamped = MathF.Max(0f, value);
            if (clamped == _gain) { return; }

            _gain = clamped;
            if (!_disposed)
                OwnAudioNative.ownaudio_v1_track_set_gain(_handle.DangerousGetHandle(), _gain);
        }
    }

    /// <summary>
    /// Stereo pan, -1..+1, equal-power law normalized at center so a centered track
    /// passes through untouched. Same unchanged-value skip as Gain.
    /// </summary>
    public float Pan
    {
        get => _pan;
        set
        {
            float clamped = Math.Clamp(value, -1.0f, 1.0f);
            if (clamped == _pan) { return; }

            _pan = clamped;
            if (!_disposed)
                OwnAudioNative.ownaudio_v1_track_set_pan(_handle.DangerousGetHandle(), _pan);
        }
    }

    /// <summary>
    /// Tempo ratio, 1.0 = normal speed. Clamped to 0.25..4.
    /// </summary>
    public float Tempo
    {
        get => _tempo;
        set
        {
            float clamped = Math.Clamp(value, 0.25f, 4.0f);
            if (clamped == _tempo) { return; }

            _tempo = clamped;
            if (!_disposed)
                OwnAudioNative.ownaudio_v1_track_set_tempo(_handle.DangerousGetHandle(), _tempo);
        }
    }

    /// <summary>
    /// Pitch shift in semitones, -24..+24.
    /// </summary>
    public float PitchSemitones
    {
        get => _pitchSemitones;
        set
        {
            float clamped = Math.Clamp(value, -24f, 24f);
            if (clamped == _pitchSemitones) { return; }

            _pitchSemitones = clamped;
            if (!_disposed)
                OwnAudioNative.ownaudio_v1_track_set_pitch(_handle.DangerousGetHandle(), _pitchSemitones);
        }
    }

    /// <summary>
    /// Pins the SoundTouch stretch stage on for the track's whole life. A tempo/pitch
    /// capable source calls this once at bind time, so the first tempo change lands on
    /// an already-warm FIFO instead of clicking its way in from bypass.
    /// </summary>
    /// <param name="enabled">true = keep the stretch stage always in the path.</param>
    public void SetStretchAlwaysOn(bool enabled)
    {
        if (_disposed) { return; }

        int code = OwnAudioNative.ownaudio_v1_track_set_stretch_always_on(
            _handle.DangerousGetHandle(),
            enabled ? 1 : 0);
        ErrorCodeMapper.ThrowIfError(code, nameof(SetStretchAlwaysOn));
    }

    /// <summary>
    /// Silences the track output.
    /// </summary>
    public bool Muted
    {
        get => _muted;
        set
        {
            if (value == _muted) { return; }

            _muted = value;
            if (!_disposed)
                OwnAudioNative.ownaudio_v1_track_set_mute(_handle.DangerousGetHandle(), value ? 1f : 0f);
        }
    }

    /// <summary>
    /// Output frames actually rendered into the mix since the last reset. This is the
    /// rendered position, it lags the fed one by the ring depth — that's why Position
    /// rides on this and not on what Write accepted.
    /// </summary>
    public ulong RenderedFrames
    {
        get
        {
            if (_disposed) { return 0; }

            int code = OwnAudioNative.ownaudio_v1_track_get_rendered_frames(
                _handle.DangerousGetHandle(),
                out ulong frames);
            ErrorCodeMapper.ThrowIfError(code, nameof(RenderedFrames));
            return frames;
        }
    }

    /// <summary>
    /// Project frames the source jumped by since the last reset — an armed jump it carried out
    /// inside a block. Position already counts it in.
    /// </summary>
    public long JumpShiftFrames
    {
        get
        {
            if (_disposed) { return 0; }

            int code = OwnAudioNative.ownaudio_v1_track_get_jump_shift_frames(_handle.DangerousGetHandle(), out long frames);
            ErrorCodeMapper.ThrowIfError(code, nameof(JumpShiftFrames));
            return frames;
        }
    }

    /// <summary>
    /// Wall-clock playback position, advancing at the real rate no matter the tempo, plus any jump
    /// the source made. This is the one to drive a shared master clock with. Counted from the last
    /// reset, so a jump back behind that point takes it below zero.
    /// </summary>
    public TimeSpan Position
    {
        get
        {
            if (_sampleRate <= 0f) return TimeSpan.Zero;
            double frames = (double)RenderedFrames + JumpShiftFrames;
            return TimeSpan.FromSeconds(frames / _sampleRate);
        }
    }

    /// <summary>
    /// Content-timeline frames advanced through since the last reset — the per-block
    /// tempo integrated (Σ frames × tempo), so it follows a live time-stretch.
    /// </summary>
    public double RenderedContentFrames
    {
        get
        {
            if (_disposed) { return 0.0; }

            int code = OwnAudioNative.ownaudio_v1_track_get_rendered_content_frames(
                _handle.DangerousGetHandle(),
                out double frames);
            ErrorCodeMapper.ThrowIfError(code, nameof(RenderedContentFrames));
            return frames;
        }
    }

    /// <summary>
    /// Tempo-aware position: where in the source the audio you hear actually is.
    /// A file source reports this one, matching the old managed chain.
    /// </summary>
    public TimeSpan ContentPosition
    {
        get
        {
            if (_sampleRate <= 0f) return TimeSpan.Zero;
            return TimeSpan.FromSeconds(RenderedContentFrames / _sampleRate);
        }
    }

    /// <summary>
    /// Last measured output peaks of this track's own contribution, post effects and
    /// gain. Only updated while rendering, so a stopped track keeps its last value.
    /// </summary>
    public (float Left, float Right) Peaks
    {
        get
        {
            if (_disposed) { return (0f, 0f); }

            int code = OwnAudioNative.ownaudio_v1_track_get_peaks(
                _handle.DangerousGetHandle(),
                out float left,
                out float right);
            ErrorCodeMapper.ThrowIfError(code, nameof(Peaks));
            return (left, right);
        }
    }

    /// <summary>
    /// Start-offset silence: the track emits this many frames of nothing before it
    /// starts contributing. Sample-accurate late entry without moving the source. 0 clears it.
    /// </summary>
    /// <param name="frames">Silence length in output frames.</param>
    public void SetStartDelayFrames(long frames)
    {
        if (_disposed) { return; }

        ulong value = frames <= 0 ? 0UL : (ulong)frames;
        int code = OwnAudioNative.ownaudio_v1_track_set_start_delay_frames(
            _handle.DangerousGetHandle(),
            value);
        ErrorCodeMapper.ThrowIfError(code, nameof(SetStartDelayFrames));
    }

    /// <summary>
    /// Whether the session's resume gate holds this track after a seek (the default). Off for
    /// a live input, so its monitoring never drops out while a file track is still decoding.
    /// </summary>
    public void SetGated(bool gated)
    {
        if (_disposed) { return; }

        int code = OwnAudioNative.ownaudio_v1_track_set_gated(_handle.DangerousGetHandle(), gated ? 1 : 0);
        ErrorCodeMapper.ThrowIfError(code, nameof(SetGated));
    }

    /// <summary>
    /// Off: the session's PlayAll / PauseAll / StopAll leave this track alone and only its own
    /// Play / Pause / Stop move it — a pad that sounds whether the song runs or not.
    /// </summary>
    public void SetFollowsTransport(bool follows)
    {
        if (_disposed) { return; }

        int code = OwnAudioNative.ownaudio_v1_track_set_follows_transport(_handle.DangerousGetHandle(), follows ? 1 : 0);
        ErrorCodeMapper.ThrowIfError(code, nameof(SetFollowsTransport));
    }

    /// <summary>
    /// Per-track output routing: source channel i lands on output mapping[i], every
    /// other output gets nothing from us. Empty span clears the routing.
    /// </summary>
    /// <param name="mapping">Zero-based output channel index per source channel.</param>
    public void SetOutputChannelMap(ReadOnlySpan<int> mapping)
    {
        if (_disposed) { return; }

        if (mapping.IsEmpty)
        {
            ClearOutputChannelMap();
            return;
        }

        Span<uint> map = stackalloc uint[mapping.Length];
        for (int i = 0; i < mapping.Length; i++)
        {
            if(mapping[i] < 0)
                throw new ArgumentException($"Output channel index at position {i} is negative ({mapping[i]}).", nameof(mapping));

            map[i] = (uint)mapping[i];
        }

        int code = OwnAudioNative.ownaudio_v1_track_set_output_channel_map(
            _handle.DangerousGetHandle(),
            in map[0],
            (nuint)map.Length);
        ErrorCodeMapper.ThrowIfError(code, nameof(SetOutputChannelMap));
    }

    /// <summary>
    /// Back to the straight identity mix, channel i → output i.
    /// </summary>
    public void ClearOutputChannelMap()
    {
        if (_disposed) { return; }

        int code = OwnAudioNative.ownaudio_v1_track_clear_output_channel_map(
            _handle.DangerousGetHandle());
        ErrorCodeMapper.ThrowIfError(code, nameof(ClearOutputChannelMap));
    }

    /// <summary>
    /// Destination indexed routing: bus channel dst takes source channel sourceForChannel[dst] at
    /// gains[dst], negative means that bus channel gets nothing from us. Two destinations may name
    /// the same source - that's the fan out a source indexed map can't do. Empty span clears it.
    /// </summary>
    /// <param name="sourceForChannel">source channel index per bus channel, -1 for unbound</param>
    /// <param name="gains">linear gain per bus channel, empty for unity</param>
    public void SetOutputRoute(ReadOnlySpan<int> sourceForChannel, ReadOnlySpan<float> gains = default)
    {
        if (_disposed) { return; }

        if (sourceForChannel.IsEmpty)
        {
            ClearOutputRoute();
            return;
        }

        if (!gains.IsEmpty && gains.Length != sourceForChannel.Length)
            throw new ArgumentException(
                $"Gain count ({gains.Length}) must match the route length ({sourceForChannel.Length}).", nameof(gains));

        ref readonly float firstGain = ref gains.IsEmpty
            ? ref Unsafe.NullRef<float>()
            : ref MemoryMarshal.GetReference(gains);

        int code = OwnAudioNative.ownaudio_v1_track_set_output_route(
            _handle.DangerousGetHandle(),
            in sourceForChannel[0],
            in firstGain,
            (nuint)sourceForChannel.Length);
        ErrorCodeMapper.ThrowIfError(code, nameof(SetOutputRoute));
    }

    /// <summary>
    /// Drops the destination indexed route.
    /// </summary>
    public void ClearOutputRoute()
    {
        if (_disposed) { return; }

        int code = OwnAudioNative.ownaudio_v1_track_clear_output_route(_handle.DangerousGetHandle());
        ErrorCodeMapper.ThrowIfError(code, nameof(ClearOutputRoute));
    }

    /// <summary>
    /// The width we decode, stretch and effect at, independent of the bus. 0 follows the bus.
    /// A stereo file on an 8 channel bus stays a stereo chain - that's the whole point.
    /// Set it while binding a source, not mid playback.
    /// </summary>
    public int SourceChannels
    {
        get => _sourceChannels;
        set
        {
            if (value < 0 || value > ushort.MaxValue)
                throw new ArgumentOutOfRangeException(nameof(value), value, "Source channel count is out of range.");

            if (!_disposed)
            {
                int code = OwnAudioNative.ownaudio_v1_track_set_source_channels(
                    _handle.DangerousGetHandle(),
                    (ushort)value);
                ErrorCodeMapper.ThrowIfError(code, nameof(SourceChannels));
            }
            _sourceChannels = value;
        }
    }

    #endregion

    #region Transport

    /// <summary>
    /// Ramps the track down or up to target (0 silence, 1 unity) over duration, straight in dB,
    /// frame by frame on the audio thread. Gain stays where the user put it; a new call takes
    /// over from wherever the last one got to. A track that does not render does not move.
    /// </summary>
    public void FadeTo(float target, TimeSpan duration)
    {
        _throwIfDisposed();
        int code = OwnAudioNative.ownaudio_v1_track_fade(_handle.DangerousGetHandle(), target, FadeFrames(duration, _sampleRate));
        ErrorCodeMapper.ThrowIfError(code, nameof(FadeTo));
    }

    /// <summary>
    /// Where the fade stands after the last rendered block, and whether the last FadeTo landed.
    /// </summary>
    public (float Level, bool Done) FadeState
    {
        get
        {
            _throwIfDisposed();
            int code = OwnAudioNative.ownaudio_v1_track_get_fade(_handle.DangerousGetHandle(), out float level, out byte done);
            ErrorCodeMapper.ThrowIfError(code, nameof(FadeState));
            return (level, done != 0);
        }
    }

    internal static uint FadeFrames(TimeSpan duration, float sampleRate)
        => (uint)Math.Clamp(duration.TotalSeconds * sampleRate, 0.0, uint.MaxValue);

    /// <summary>
    /// Starts or resumes this track.
    /// </summary>
    public void Play()
    {
        _throwIfDisposed();
        int code = OwnAudioNative.ownaudio_v1_track_play(_handle.DangerousGetHandle());
        ErrorCodeMapper.ThrowIfError(code, nameof(Play));
    }

    /// <summary>
    /// Pauses, position kept.
    /// </summary>
    public void Pause()
    {
        _throwIfDisposed();
        int code = OwnAudioNative.ownaudio_v1_track_pause(_handle.DangerousGetHandle());
        ErrorCodeMapper.ThrowIfError(code, nameof(Pause));
    }

    /// <summary>
    /// Stops and rewinds to zero.
    /// </summary>
    public void Stop()
    {
        _throwIfDisposed();
        int code = OwnAudioNative.ownaudio_v1_track_stop(_handle.DangerousGetHandle());
        ErrorCodeMapper.ThrowIfError(code, nameof(Stop));
    }

    /// <summary>
    /// Seeks the track and resets the rendered counter, so Position restarts from the
    /// target. The decoder seek itself happens on the feeder side.
    /// </summary>
    /// <param name="position"></param>
    public void Seek(TimeSpan position)
    {
        _throwIfDisposed();
        ulong sample = (ulong)(position.TotalSeconds * _sampleRate);
        int code = OwnAudioNative.ownaudio_v1_track_seek(_handle.DangerousGetHandle(), sample);
        ErrorCodeMapper.ThrowIfError(code, nameof(Seek));

        int resetCode = OwnAudioNative.ownaudio_v1_track_reset_position(_handle.DangerousGetHandle());
        ErrorCodeMapper.ThrowIfError(resetCode, nameof(Seek));
    }

    #endregion

    #region Source feed

    /// <summary>
    /// Throws away whatever is sitting in the source ring. The feeder uses this on a
    /// seek so the stale pre-seek look-ahead doesn't play out first.
    /// </summary>
    public void ClearSource()
    {
        _throwIfDisposed();
        int code = OwnAudioNative.ownaudio_v1_track_clear_source(_mixerHandle, _handle.DangerousGetHandle());
        ErrorCodeMapper.ThrowIfError(code, nameof(ClearSource));
    }

    /// <summary>
    /// Drops the queued feed and re-arms with a fresh empty ring, so the next Write is
    /// the next thing heard. ClearSource alone detaches the ring for good, which is no
    /// good for a producer that keeps feeding. Call it from the feeding thread.
    /// </summary>
    public void ResetFeed()
    {
        _throwIfDisposed();

        TrackSourceHandle stale = _sourceHandle;
        _sourceHandle = _installRingSource();
        stale.Dispose();
    }

    /// <summary>
    /// Pushes interleaved f32 into the lock-free feed. Non-blocking: when the ring is
    /// full fewer (or zero) samples land and the caller retries the rest later.
    /// </summary>
    /// <returns>How many samples actually landed there.</returns>
    public int Write(ReadOnlySpan<float> samples)
    {
        _throwIfDisposed();
        if (samples.IsEmpty) { return 0; }

        int code = OwnAudioNative.ownaudio_v1_track_source_write(
            _sourceHandle.DangerousGetHandle(),
            in MemoryMarshal.GetReference(samples),
            (nuint)samples.Length,
            out nuint written);
        ErrorCodeMapper.ThrowIfError(code, nameof(Write));
        return (int)written;
    }

    /// <summary>
    /// How many samples fit right now without overflowing.
    /// </summary>
    public int FreeSampleCount
    {
        get
        {
            _throwIfDisposed();
            int code = OwnAudioNative.ownaudio_v1_track_source_free_samples(
                _sourceHandle.DangerousGetHandle(),
                out nuint free);
            ErrorCodeMapper.ThrowIfError(code, nameof(FreeSampleCount));
            return (int)free;
        }
    }

    #endregion

    #region Effect tap

    /// <summary>
    /// Starts mirroring this track's audio on both sides of its effect chain, so an analyzer can
    /// see what the chain got and what it made of it. Sits ahead of gain, pan and PDC.
    /// </summary>
    /// <param name="capacitySamples">ring size per side, a few blocks is plenty</param>
    public void StartFxTap(int capacitySamples)
    {
        _throwIfDisposed();
        int code = OwnAudioNative.ownaudio_v1_track_fx_tap_start(
            _mixerHandle,
            _handle.DangerousGetHandle(),
            (nuint)Math.Max(1, capacitySamples));
        ErrorCodeMapper.ThrowIfError(code, nameof(StartFxTap));
        _tapping = true;
    }

    /// <summary>
    /// Drains a chunk of the tap. Both spans come back filled to the same length, so index i is the
    /// same instant on either side. Short reads are normal, 0 means nothing new yet.
    /// </summary>
    /// <returns>How many samples landed in each span.</returns>
    public int ReadFxTap(Span<float> pre, Span<float> post)
    {
        _throwIfDisposed();

        int len = Math.Min(pre.Length, post.Length);
        if (len == 0) { return 0; }

        int code;
        nuint read;
        unsafe
        {
            fixed (float* preptr = pre)
            fixed (float* postptr = post)
            {
                code = OwnAudioNative.ownaudio_v1_track_fx_tap_read(
                    _mixerHandle,
                    _handle.DangerousGetHandle(),
                    preptr,
                    postptr,
                    (nuint)len,
                    out read);
            }
        }

        ErrorCodeMapper.ThrowIfError(code, nameof(ReadFxTap));
        return (int)read;
    }

    /// <summary>
    /// Stops the tap. Harmless when nothing is tapping.
    /// </summary>
    public void StopFxTap()
    {
        if (_disposed || !_tapping) { return; }
        _tapping = false;
        int code = OwnAudioNative.ownaudio_v1_track_fx_tap_stop(_mixerHandle, _handle.DangerousGetHandle());
        ErrorCodeMapper.ThrowIfError(code, nameof(StopFxTap));
    }

    #endregion

    #region IDisposable

    /// <summary>
    /// Drops the source ring and the track handle.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        StopFxTap();
        _disposed = true;
        _sourceHandle.Dispose();
        _handle.Dispose();
    }

    #endregion

    #region Internal helpers

    /// <summary>
    /// Raw native handle for the session.
    /// </summary>
    internal IntPtr GetNativeHandle() => _handle.DangerousGetHandle();

    private void _throwIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(AudioTrack));
    }

    #endregion
}
