using System;
using Logger;
using Ownaudio.Audio.Tracks;
using OwnaudioNET.Core;

namespace OwnaudioNET.Sources;

/// <summary>
/// Rust-native backend for SampleSource: a native MemoryTrack owns the buffer, managed side just drives it.
/// Standalone source owns a private single-track session; one added to a mixer is attached to the shared one.
/// </summary>
public sealed partial class SampleSource : IRustNativeChainSource
{
    /// <summary>
    /// Runs on the rust-native chain? Latched once in the ctor, stable for life.
    /// </summary>
    private readonly bool _rustNative;

    /// <summary>
    /// Guards create/attach/teardown of the native backend.
    /// </summary>
    private readonly object _rustBackendLock = new();

    /// <summary>
    /// Owned single-track session in standalone mode, else null.
    /// </summary>
    private MultiTrackSession? _ownedRustSession;

    /// <summary>
    /// Native memory source feeding us, when the backend is owned.
    /// </summary>
    private MemoryTrack? _rustMemoryTrack;

    /// <summary>
    /// Native track rendering us, null before the backend exists.
    /// </summary>
    private AudioTrack? _rustTrack;

    /// <summary>
    /// True when the track belongs to a mixer's shared session.
    /// </summary>
    private bool _rustBackendAttached;

    /// <summary>
    /// Content time (sec) of the last seek target.
    /// </summary>
    private double _rustPositionBase;

    /// <summary>
    /// Was this source built for the rust-native chain?
    /// </summary>
    internal bool IsRustNativeChain => _rustNative;

    /// <inheritdoc/>
    AudioTrack? IRustNativeChainSource.RustTrack => RustTrack;

    /// <inheritdoc/>
    void IRustNativeChainSource.DetachRustTrack() => DetachRustTrack();

    /// <summary>
    /// The native track backing us, null on legacy or before build.
    /// </summary>
    internal AudioTrack? RustTrack
    {
        get { lock (_rustBackendLock) return _rustTrack; }
    }

    /// <summary>
    /// A mixer renders us. The standalone backend doesn't count, nothing ever plays that one.
    /// </summary>
    private bool _inMixer
    {
        get { lock (_rustBackendLock) return _rustBackendAttached; }
    }

    /// <summary>
    /// The native memory source driving our track, null on legacy or before build.
    /// </summary>
    internal MemoryTrack? RustMemoryTrack
    {
        get { lock (_rustBackendLock) return _rustMemoryTrack; }
    }

    /// <summary>
    /// Snapshot of the current buffer so the mixer can open a matching native track.
    /// Under the data lock so it never races SubmitSamples.
    /// </summary>
    /// <returns></returns>
    internal float[] GetRustSampleSnapshot()
    {
        lock (_dataLock) return _sampleData ?? Array.Empty<float>();
    }

    /// <summary>
    /// Lazily builds the standalone backend: a private single-track session over our buffer. Idempotent.
    /// </summary>
    /// <returns></returns>
    internal AudioTrack EnsureStandaloneRustBackend()
    {
        ThrowIfDisposed();

        lock (_rustBackendLock)
        {
            if (_rustBackendAttached)
                throw new InvalidOperationException("This source is attached to a mixer's shared session; it cannot own a standalone backend.");

            if (_rustTrack != null) return _rustTrack;

            var _session = new MultiTrackSession((float)_config.SampleRate, (ushort)_config.Channels);

            try
            {
                MemoryTrack _memoryTrack = _session.AddMemoryTrack(GetRustSampleSnapshot(), Loop);
                _ownedRustSession = _session;
                _rebindFinishedHandler(_memoryTrack);
                _rustMemoryTrack = _memoryTrack;
                _rustTrack = _memoryTrack.Track;
                _rustBackendAttached = false;
                _applyControlState();

                Log.Info($"[SampleSource] Standalone native backend up for '{Id}': "
                    + $"{_config.SampleRate}Hz {_config.Channels}ch, loop {Loop}");

                return _rustTrack;
            }
            catch (Exception ex)
            {
                Log.Error($"[SampleSource] Native backend for '{Id}' failed to come up", ex);
                _session.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// Attaches us to a track living in a mixer's shared session. We reference but don't own it, so we won't dispose it.
    /// A Seek from before the mixer is done over on it.
    /// </summary>
    /// <param name="track"></param>
    /// <param name="memoryTrack"></param>
    internal void AttachRustTrack(AudioTrack track, MemoryTrack memoryTrack)
    {
        lock (_rustBackendLock)
        {
            //Played standalone before being added to a mixer? Kill that transient backend, re-home onto the shared track.
            if (_ownedRustSession != null)
            {
                _rebindFinishedHandler(null);
                _ownedRustSession.Dispose();
                _ownedRustSession = null;
                _rustMemoryTrack = null;
                _rustTrack = null;
            }

            _rebindFinishedHandler(memoryTrack);
            _rustTrack = track;
            _rustMemoryTrack = memoryTrack;
            _rustBackendAttached = true;
            _applyControlState();
            if (_rustPositionBase > 0.0) _rustSeek(_rustPositionBase);

            if (State == AudioState.Playing) _rustTrack.Play();
        }
    }

    /// <summary>
    /// Detaches us from a mixer-owned track. The mixer owns it, so we just drop the refs, never dispose.
    /// </summary>
    internal void DetachRustTrack()
    {
        lock (_rustBackendLock)
        {
            if(!_rustBackendAttached) return;

            _rebindFinishedHandler(null);
            _rustTrack = null;
            _rustMemoryTrack = null;
            _rustBackendAttached = false;
            _ranOut = false;
            _looped = false;
            _rustPositionBase = 0.0;
        }

        lock (_dataLock) _readPosition = 0;
    }

    /// <summary>
    /// Moves our EOS handler over to another memory track, dropping it off the old one.
    /// Call under the backend lock.
    /// </summary>
    /// <param name="next">the track to listen on, null to only unhook</param>
    private void _rebindFinishedHandler(MemoryTrack? next)
    {
        if (_rustMemoryTrack is not null) _rustMemoryTrack.Completed -= _onRustTrackCompleted;
        if (next is not null) next.Completed += _onRustTrackCompleted;
    }

    /// <summary>
    /// Native end of buffer. Fires on a timer thread.
    /// </summary>
    private void _onRustTrackCompleted(object? sender, TrackFeedCompletedEventArgs e)
    {
        if (_disposed || Loop) return;

        lock (_rustBackendLock) _ranOut = _rustTrack is { RenderedFrames: > 0 };
        _pausedAtEnd = false;
        State = AudioState.EndOfStream;
    }

    /// <summary>
    /// Pushes our control state (gain, pan, loop) onto the backing track. Call under the backend lock.
    /// </summary>
    private void _applyControlState()
    {
        if (_rustTrack == null) return;

        _rustTrack.Gain = Volume;
        _rustTrack.Pan = Pan;
        _rustTrack.SetStretchAlwaysOn(true);
        _rustTrack.Tempo = _tempo;
        _rustTrack.PitchSemitones = _pitchShift;
        _rustTrack.SetFollowsTransport(_followsTransport);
        _rustTrack.SetGated(_followsTransport);
        SyncRustLoop();
    }

    /// <summary>
    /// Hands Loop to the native source, every control tick comes by here.
    /// </summary>
    internal void SyncRustLoop()
    {
        lock (_rustBackendLock)
        {
            if (_rustMemoryTrack is null) return;

            _rustMemoryTrack.Loop = Loop;
            if (Loop) _looped = true;
        }
    }

    private float _tempo = 1.0f;
    private float _pitchShift = 0.0f;
    private bool _followsTransport = true;

    /// <summary>
    /// True (the default): the mixer's Start / Pause / Stop start, pause and stop us with the
    /// rest. False: only our own Play / Pause / Stop do — a one-shot pad sitting on the mixer
    /// that sounds whatever the transport is doing. Neither AddSource on a running mixer nor
    /// StartPreparedSources plays it, and the resume gate after a seek doesn't hold it.
    /// </summary>
    public bool FollowsTransport
    {
        get => _followsTransport;
        set
        {
            _followsTransport = value;
            lock (_rustBackendLock)
            {
                if (_rustTrack is null) return;
                _rustTrack.SetFollowsTransport(value);
                _rustTrack.SetGated(value);
            }
        }
    }

    /// <summary>
    /// Tempo multiplier, mirrored onto the native track.
    /// </summary>
    public override float Tempo
    {
        get => _tempo;
        set
        {
            _tempo = Math.Clamp(value, AudioConstants.MinTempo, AudioConstants.MaxTempo);
            lock (_rustBackendLock)
            {
                if (_rustTrack is not null) _rustTrack.Tempo = _tempo;
            }
        }
    }

    /// <summary>
    /// Pitch shift in semitones, -12..+12. Goes straight to the native stretch stage.
    /// </summary>
    public override float PitchShift
    {
        get => _pitchShift;
        set
        {
            _pitchShift = Math.Clamp(value, -12.0f, 12.0f);
            lock (_rustBackendLock)
            {
                if (_rustTrack is not null) _rustTrack.PitchSemitones = _pitchShift;
            }
        }
    }

    /// <summary>
    /// The native track has played the buffer out and hasn't been seeked or reloaded since.
    /// </summary>
    private volatile bool _ranOut;

    /// <summary>
    /// Looped since the last seek or reload, so the native position may be rounds ahead.
    /// </summary>
    private volatile bool _looped;

    /// <summary>
    /// Pause() came after the end. A host that pauses and resumes everything it has would
    /// otherwise set off every sample that is long over.
    /// </summary>
    private bool _pausedAtEnd;

    /// <summary>
    /// Rust-native Play, builds the standalone backend on demand. One that has run out starts over.
    /// </summary>
    private void _rustPlay()
    {
        if (_ranOut && !_pausedAtEnd) _rustSeek(0.0);
        _pausedAtEnd = false;

        bool _needBackend;
        lock (_rustBackendLock) _needBackend = _rustTrack == null && !_rustBackendAttached;
        if (_needBackend) EnsureStandaloneRustBackend();

        lock (_rustBackendLock)
        {
            _applyControlState();
            _rustTrack?.Play();
        }

        base.Play();
    }

    /// <summary>
    /// Rust-native Pause.
    /// </summary>
    private void _rustPause()
    {
        lock (_rustBackendLock) _rustTrack?.Pause();
        _pausedAtEnd = _ranOut;

        base.Pause();
    }

    /// <summary>
    /// Rust-native Stop, rewinds the memory source.
    /// </summary>
    private void _rustStop()
    {
        lock (_rustBackendLock)
        {
            _rustTrack?.Stop();
            _rustMemoryTrack?.Seek(TimeSpan.Zero);
            _ranOut = false;
            _looped = Loop;
            _rustPositionBase = 0.0;
        }

        base.Stop();
    }

    /// <summary>
    /// Rust-native Seek: repositions the memory source and records the base so Position reads content time.
    /// </summary>
    /// <param name="positionInSeconds"></param>
    /// <returns></returns>
    private bool _rustSeek(double positionInSeconds)
    {
        lock (_rustBackendLock)
        {
            _ranOut = false;
            _looped = Loop;
            _rustPositionBase = positionInSeconds;
            _rustMemoryTrack?.Seek(TimeSpan.FromSeconds(positionInSeconds));
            _rustTrack?.Seek(TimeSpan.FromSeconds(positionInSeconds));
        }

        return true;
    }

    /// <summary>
    /// Rust-native position: last seek base plus the content the track has gone through since.
    /// </summary>
    private double _rustPosition
    {
        get
        {
            lock (_rustBackendLock)
                return _rustPositionBase + (_rustTrack?.ContentPosition.TotalSeconds ?? 0.0);
        }
    }

    /// <summary>
    /// Swaps the native memory source's buffer so a dynamic SubmitSamples lands natively.
    /// No-op before a backend exists (next build picks up the new buffer).
    /// </summary>
    /// <param name="samples"></param>
    private void _rustSubmit(ReadOnlySpan<float> samples)
    {
        lock (_rustBackendLock)
        {
            _rustMemoryTrack?.Reload(samples);
            _ranOut = false;
            _looped = Loop;
            _rustPositionBase = 0.0;
        }
    }

    /// <summary>
    /// Tears the backend down. Owned session gets disposed; an attached track is left to its mixer.
    /// </summary>
    private void _disposeRustBackend()
    {
        lock (_rustBackendLock)
        {
            _rebindFinishedHandler(null);

            if (!_rustBackendAttached) _ownedRustSession?.Dispose();

            _ownedRustSession = null;
            _rustMemoryTrack = null;
            _rustTrack = null;
        }
    }
}
