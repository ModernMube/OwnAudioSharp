using System.Runtime.CompilerServices;
using Logger;
using OwnaudioNET.Core;
using OwnaudioNET.Interfaces;
using OwnaudioNET.Sources;

namespace OwnaudioNET.Mixing;

public sealed partial class AudioMixer
{
    /// <summary>
    /// Starts or resumes the mixer. Sources may still be added afterwards.
    /// </summary>
    public void Start()
    {
        _throwIfDisposed();

        if (_isRunning)
            return;

        lock (_effectsLock)
        {
            foreach (var effect in _masterEffects)
            {
                if (!effect.IsReady)
                {
                    Log.Error($"[Mixer] Start blocked, master effect '{effect.Name}' is not ready");
                    throw new InvalidOperationException(
                        $"Cannot start mixer: effect '{effect.Name}' is not ready for audio processing. " +
                        $"For VST3 effects call and await VST3PluginHost.InitializeAudioAsync() first.");
                }
            }
        }

        _isRunning = true;
        _isPaused = false;
        _pauseEvent.Set();

        _rewindStoppedClock();
        _startRustOutput();
        _openIdleOutput();
        _followNativeStart();
        _startRustSyncTick();

        Log.Info($"[Mixer] Started ({(_rustNative ? "rust-native" : "managed")}), {_sources.Count} sources");
    }

    /// <summary>
    /// The native start sets every track of the session going, so the sources have to say
    /// Playing too — the clock only follows those that do. A live input or a stream stays as
    /// its owner left it, nothing is heard of those before their own Play().
    /// </summary>
    private void _followNativeStart()
    {
        if (_rustOutputStream is null) return;

        foreach (var source in _sources.Values)
        {
            if (source.State is not (AudioState.Stopped or AudioState.Paused) && !_backInSong(source)) continue;
            if (!FollowsTransport(source)) continue;
            if (_resolve<BaseAudioSource>(source) is not (FileSource or GroupSource or SampleSource)) continue;

            try { source.Play(); }
            catch (Exception ex) { Log.Error($"[Mixer] Source '{source.Id}' failed to start with the mixer", ex); }
        }
    }

    /// <summary>
    /// Pauses playback without tearing anything down. Start() resumes.
    /// </summary>
    public void Pause()
    {
        _throwIfDisposed();

        if (!_isRunning)
            return;

        if (_rustNative) _pauseRustOutput();
        _dropIdleOutput();

        _isRunning = false;
        _isPaused = true;
        _resuming = true;
        _pauseEvent.Reset();

        Log.Info($"[Mixer] Paused at {_masterClock.CurrentTimestamp:F3}s");
    }

    /// <summary>
    /// Stops the mixer. Sources are stopped but stay registered, and they rewind. The clock still
    /// tells where we stopped, until the next Start or AddSource takes it back to zero as well.
    /// </summary>
    public void Stop()
    {
        _throwIfDisposed();

        if (!_isRunning && !_isPaused)
            return;

        _isPaused = false;
        _resuming = false;
        _forgetSongPlace();
        _pauseEvent.Reset();

        _stopRustOutput();
        _dropIdleOutput();
        _stopRustSyncTick();

        foreach (var source in _sources.Values)
        {
            if (!FollowsTransport(source)) continue;
            try { source.Stop(); }
            catch (Exception ex) { Log.Error($"[Mixer] Source '{source.Id}' refused to stop", ex); }
        }

        _isRunning = false;
        _stoppedAt = _masterClock.CurrentTimestamp;
        Log.Info($"[Mixer] Stopped at {_stoppedAt:F3}s");
    }

    /// <summary>
    /// Between a Pause and whatever ends it. Stop has work to do then, too.
    /// </summary>
    private bool _isPaused;

    /// <summary>
    /// The next Start goes on from a Pause, with no Stop and no prepared start in between.
    /// </summary>
    private bool _resuming;

    /// <summary>
    /// Where the last Stop left the clock, null once something has moved on from there.
    /// </summary>
    private double? _stoppedAt;

    /// <summary>
    /// Takes the clock back to the sources Stop has rewound, or the ones with a StartOffset and the
    /// new ones would go where we stopped. A clock somebody has moved since stays put.
    /// </summary>
    private void _rewindStoppedClock()
    {
        if (_stoppedAt == _masterClock.CurrentTimestamp && !_masterClock.IsNetworkControlled)
            _masterClock.SeekTo(0.0);

        _stoppedAt = null;
    }

    /// <summary>
    /// Tears the mixer down and releases everything it owns.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;

        OwnaudioNet.UnregisterAudioMixer(this);

        if (_isRunning)
        {
            try { Stop(); }
            catch (Exception ex) { Log.Error("[Mixer] Stop during dispose failed, tearing down anyway", ex); }
        }

        StopRecording();
        ClearSources();

        if (_rustNative) _disposeRustSession();

        lock (_effectsLock)
        {
            foreach (var effect in _masterEffects)
            {
                try { effect?.Dispose(); }
                catch (Exception ex) { Log.Error($"[Mixer] Master effect '{effect?.Name}' dispose failed", ex); }
            }
            _masterEffects.Clear();
        }

        _pauseEvent?.Dispose();
        _disposed = true;

        Log.Info("[Mixer] Disposed");
    }

    /// <summary>
    /// Jumps the mixer to a position. Playing sources riding the clock pull themselves
    /// back via drift correction; EndOfStream ones covering the new spot get revived.
    /// </summary>
    /// <param name="positionInSeconds"></param>
    public void Seek(double positionInSeconds)
    {
        _throwIfDisposed();

        if (positionInSeconds < 0) positionInSeconds = 0;
        _stoppedAt = null;

        //No managed MixThread on the rust chain, so every native track has to be moved by hand
        if (_rustNative)
        {
            SeekRustNative(positionInSeconds);
            Log.Info($"[Mixer] Seek to {positionInSeconds:F3}s (rust-native)");
            return;
        }

        _masterClock.SeekTo(positionInSeconds);
        Log.Info($"[Mixer] Seek to {positionInSeconds:F3}s");

        foreach (var source in _sources.Values.ToArray())
        {
            if (source.State != AudioState.EndOfStream)
                continue;

            double _target = positionInSeconds;
            double _duration = source.Duration;

            if (source is IMasterClockSource mcs)
            {
                float _tempo = source.Tempo <= 0f ? 1.0f : source.Tempo;

                if (positionInSeconds >= mcs.StartOffset + _duration / _tempo)
                    continue;

                _target = Math.Max(0.0, (positionInSeconds - mcs.StartOffset) * _tempo);
            }
            else if (positionInSeconds >= _duration) continue;

            try
            {
                source.Seek(_target);
                source.Play();
            }
            catch (Exception ex)
            {
                Log.Error($"[Mixer] Reviving source '{source.Id}' at {_target:F3}s failed, it stays at end-of-stream", ex);
            }
        }
    }

    /// <summary>
    /// Parks the clock at startPosition and kicks off every source that isn't playing yet.
    /// Pair it with AddSourcePrepared + PreBuffer for a drift-free multitrack start. Zero leaves
    /// the tracks where they stand, so a Seek ahead of it holds.
    /// </summary>
    /// <param name="startPosition"></param>
    public void StartPreparedSources(double startPosition = 0.0)
    {
        _throwIfDisposed();
        _startPrepared(startPosition);
    }

    /// <summary>
    /// The same start with a count-in in front: every file and clip track holds silence for
    /// preRoll first, sample for sample, then enters at startPosition — the master clock stands
    /// at startPosition all the while. Generator sources (a click, a synth) are not held: they
    /// render from the first block, and it is theirs to count. Rust-native only; the hold lands
    /// on the next Start, so call it on a paused mixer, as the plain one.
    /// </summary>
    /// <param name="startPosition"></param>
    /// <param name="preRoll"></param>
    public void StartPreparedSources(double startPosition, TimeSpan preRoll)
    {
        _throwIfDisposed();
        _throwUnlessRustNative(nameof(StartPreparedSources));

        long _frames = preRoll <= TimeSpan.Zero ? 0 : (long)Math.Round(preRoll.TotalSeconds * _config.SampleRate);
        _holdForPreRoll(startPosition, _frames);
        _startPrepared(startPosition);
    }

    private void _startPrepared(double startPosition)
    {
        _stoppedAt = null;
        _resuming = false;
        _forgetSongPlace();
        _masterClock.SeekTo(startPosition);
        if (startPosition > 0.0) _alignPreparedSources();
        if (_rustNative) lock (_rustSessionLock) { _rustSession?.ArmResumeGate(); }

        int _started = 0;
        bool _joining = _sources.Values.Any(s => s.State is AudioState.Playing or AudioState.Paused
            && FollowsTransport(s) && _resolve<BaseAudioSource>(s) is FileSource or GroupSource or SampleSource);
        foreach (var source in _sources.Values.ToArray())
        {
            //The new ones join a song that is going, what is over in it stays over
            if (_joining && source.State == AudioState.EndOfStream) continue;

            if (source.State != AudioState.Playing && FollowsTransport(source))
            {
                try { source.Play(); _started++; }
                catch (Exception ex) { Log.Error($"[Mixer] Prepared source '{source.Id}' failed to start", ex); }
            }
        }

        Log.Info($"[Mixer] {_started} prepared sources started from {startPosition:F3}s");
    }

    /// <summary>
    /// Guard at the top of the public methods.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void _throwIfDisposed()
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(AudioMixer));
    }
}
