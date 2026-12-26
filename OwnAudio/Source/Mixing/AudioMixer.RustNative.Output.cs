using System;
using System.Collections.Generic;
using System.Threading;
using Logger;
using Ownaudio.Audio.Tracks;
using Ownaudio.Safe;
using OwnaudioNET.Core;
using OwnaudioNET.Effects.VST;
using OwnaudioNET.Engine;
using OwnaudioNET.Events;
using OwnaudioNET.Interfaces;
using OwnaudioNET.Sources;

namespace OwnaudioNET.Mixing;

/// <summary>
/// The sync tick thread, the pollers, seeking and the output stream itself.
/// </summary>
public sealed partial class AudioMixer
{
    /// <summary>
    /// Hands the network sync's tempo trim to every timeline track. Nothing reaches the native
    /// side while the trim stands still.
    /// </summary>
    internal void DriveRustNativeSyncOnce()
    {
        IAudioSource[] _sources = Volatile.Read(ref _rustSourceSnapshot);
        foreach (IAudioSource source in _sources)
        {
            _resolve<IRustClockedSource>(source)?.ApplyRustNativeSync();
        }
    }

    /// <summary>
    /// Starts the control tick unless it already runs.
    /// </summary>
    private void _startRustSyncTick()
    {
        lock (_rustSessionLock)
        {
            if (_rustSyncThread is not null)
                return;

            _rustSyncStop = false;
            _rustSyncThread = new Thread(_rustSyncLoop)
            {
                Name = "AudioMixer.RustControlSync",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
            };
            _rustSyncThread.Start();
        }
    }

    /// <summary>
    /// Signals and joins the control tick. Idempotent.
    /// </summary>
    private void _stopRustSyncTick()
    {
        Thread? _thread;
        lock (_rustSessionLock)
        {
            _thread = _rustSyncThread;
            _rustSyncStop = true;
            _rustSyncThread = null;
        }

        if (_thread is not null && _thread != Thread.CurrentThread) _thread.Join();
    }

    /// <summary>
    /// The control tick itself. A transient error mustn't kill it, but a repeating one gets
    /// reported and eventually stops the loop instead of spinning for hours.
    /// </summary>
    private void _rustSyncLoop()
    {
        while (!_rustSyncStop)
        {
            try
            {
                SyncRustControlStateOnce();
                SyncRustMasterOnce();
                SyncRustStartOffsetsOnce();
                SyncRustChannelMapsOnce();
                SyncRustOutputRoutesOnce();
                SyncRustCaptureChannelsOnce();
                MirrorRustMasterEffectsOnce();
                ReconcileRustTrackEffectsOnce();
                DriveRustNativeSyncOnce();
                _advanceMasterClockFromTracks();
                PollRustPlaybackEndedOnce();
                PollRustStreamFaultOnce();
                _recoverRustStreams();
                _pollResumeGate();
                _pollJump();

                _rustSyncConsecutiveErrors = 0;
                _rustApplyErrors = 0;
            }
            catch (Exception ex)
            {
                if (_handleLoopError("Rust-native control sync tick", ex, ref _rustSyncConsecutiveErrors))
                    break;
            }

            Thread.Sleep(RustControlSyncIntervalMs);
        }
    }

    /// <summary>
    /// Raises PlaybackEnded once every attached source has run out. Sources sit on the native
    /// EOS latch, so this is just the tick noticing that none of them is playing any more.
    /// A source still Playing (or a fresh one showing up) re-arms the latch.
    /// </summary>
    internal void PollRustPlaybackEndedOnce()
    {
        IAudioSource[] _sources = Volatile.Read(ref _rustSourceSnapshot);
        if (_sources.Length == 0)
        {
            _rustPlaybackEndedRaised = false;
            return;
        }

        bool _allDone = true;
        foreach (IAudioSource source in _sources)
        {
            if (source.State != AudioState.EndOfStream) { _allDone = false; break; }
        }

        if (!_allDone)
        {
            _rustPlaybackEndedRaised = false;
            return;
        }

        if (_rustPlaybackEndedRaised) return;

        _rustPlaybackEndedRaised = true;
        RaisePlaybackEnded();
    }

    /// <summary>
    /// Drives the master clock from the furthest-along playing track in local playback —
    /// without the MixThread the clock would just sit frozen. A clock the app itself marked
    /// IsNetworkControlled is left alone; the network sync never sets that, it only trims the tempo.
    /// </summary>
    private void _advanceMasterClockFromTracks()
    {
        if (_masterClock.IsNetworkControlled)
            return;

        double _projectPos = -1.0;
        IAudioSource[] _sources = Volatile.Read(ref _rustSourceSnapshot);

        //A seek moves the clock and the tracks under this lock, we mustn't write back from before it
        lock (_rustSessionLock)
        {
            foreach (IAudioSource source in _sources)
            {
                IRustClockedSource? _fs = _resolve<IRustClockedSource>(source);
                if (_fs is null || _fs.State != AudioState.Playing) continue;

                //A track still sitting in its start-offset silence would drag the clock to its offset
                if (_fs.StartOffset > 0.0 && (_fs.RustTrack?.RenderedFrames ?? 0UL) == 0UL)
                    continue;

                //Project position, not content Position: a stretched track must not run the shared
                //clock at its own content rate and desync everyone else
                double _p = _fs.StartOffset + _fs.RustNativeRealPosition;

                //Seeked past its end it has nothing to say about a song that stands further on
                if (_fs.ParkedAtEnd && _p < _masterClock.CurrentTimestamp) continue;

                if (_p > _projectPos) _projectPos = _p;
            }

            if (_projectPos >= 0.0) _masterClock.SeekTo(_projectPos);
        }
    }

    /// <summary>
    /// Polls both directions for a fresh fault (device lost, backend error): the session
    /// output, and the shared capture every input source feeds off.
    /// </summary>
    internal void PollRustStreamFaultOnce()
    {
        AudioStreamErrorKind _outputKind = AudioStreamErrorKind.None;
        AudioStreamErrorKind _captureKind = AudioStreamErrorKind.None;
        ulong _outputCount = _rustLastStreamErrorCount;
        ulong _captureCount = _rustLastCaptureErrorCount;

        lock (_rustSessionLock)
        {
            if (_rustOutputStream is { } _stream)
                _outputKind = _stream.PollErrorState(out _outputCount);

            if (_rustCapture is { } _capture)
                _captureKind = _capture.PollErrorState(out _captureCount);
        }

        _raiseRustFault(AudioStreamDirection.Output, _outputKind, _outputCount, ref _rustLastStreamErrorCount);
        _raiseRustFault(AudioStreamDirection.Input, _captureKind, _captureCount, ref _rustLastCaptureErrorCount);
    }

    /// <summary>
    /// Moves the session's streams when the engine says so: onto the default device after ours
    /// went away, and back once it returns. The tracks never notice, they live in the mixer.
    /// </summary>
    private void _recoverRustStreams()
    {
        if (_engine is not RustAudioEngine _rustEngine) return;

        if (_rustReleasedEngine is not null && _rustEngine.TakeReopen(output: true))
            _rustEngine.DeviceReopened(output: true, _reopenRustOutput());

        if (_rustCapture is not null && _rustEngine.TakeReopen(output: false))
            _rustEngine.DeviceReopened(output: false, _reopenRustCapture(_rustEngine));
    }

    private bool _reopenRustOutput()
    {
        lock (_rustSessionLock)
        {
            if (_rustSession is null) return false;

            try
            {
                _rustOutputStream = null;
                _rustSession.CloseOutput();
                _openRustOutput();
                return _rustOutputStream is not null;
            }
            catch (Exception ex)
            {
                Log.Warning($"[Mixer] Session output would not reopen: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>
    /// A fresh bridge under the same tracks. Dropping the applied maps makes the next tick tap
    /// it. The old one only goes when there is a new one, an input source can't do without.
    /// </summary>
    private bool _reopenRustCapture(RustAudioEngine rustEngine)
    {
        lock (_rustSessionLock)
        {
            if (_rustSession is null || rustEngine.NativeEngine is not { } _nativeEngine) return false;

            CaptureBridge? _old = _rustCapture;
            if (!_openRustCapture(rustEngine, _nativeEngine)) return false;

            if (_old is not null) _rustSession.CloseCapture(_old);
            _rustAppliedCaptureMaps.Clear();

            foreach (IAudioSource source in _sources.Values)
            {
                InputSource? _ins = _resolve<InputSource>(source);
                if (_ins?.RustTrack is { } _track) _ins.AttachRustCapture(_track, _rustCapture!);
            }

            return true;
        }
    }

    /// <summary>
    /// Fires StreamFaulted once per fresh fault on one direction. The count is monotonic,
    /// so comparing it catches a repeat of the same kind too. Off the session lock, so a
    /// handler may call back in.
    /// </summary>
    /// <param name="direction"></param>
    /// <param name="kind"></param>
    /// <param name="count">error total the stream reported now</param>
    /// <param name="lastSeen">that direction's last reported total</param>
    private void _raiseRustFault(AudioStreamDirection direction, AudioStreamErrorKind kind, ulong count,
        ref ulong lastSeen)
    {
        if (count == lastSeen)
            return;

        lastSeen = count;

        if (kind == AudioStreamErrorKind.None)
            return;

        if (kind == AudioStreamErrorKind.DeviceNotAvailable)
            (_engine as RustAudioEngine)?.DeviceLost(direction == AudioStreamDirection.Output);

        AudioStreamFaultKind _fault = kind == AudioStreamErrorKind.DeviceNotAvailable
            ? AudioStreamFaultKind.DeviceNotAvailable
            : AudioStreamFaultKind.BackendSpecific;

        string _what = direction == AudioStreamDirection.Output
            ? "output stream"
            : "shared capture stream, every input source is silent";

        Log.FatalError($"[Mixer] Native {_what} faulted: {_fault} (fault #{count})");

        StreamFaulted?.Invoke(this, new AudioStreamFaultEventArgs(_fault, count, direction));
    }

    /// <summary>
    /// Seek across the shared session: moves the clock and repositions every native decoder,
    /// since nothing in the managed pipeline carries the seek down for us.
    /// </summary>
    /// <param name="projectSeconds"></param>
    internal void SeekRustNative(double projectSeconds)
    {
        if (projectSeconds < 0.0) projectSeconds = 0.0;

        DisarmJump();

        bool _paused = _songPaused();
        lock (_rustSessionLock)
        {
            _masterClock.SeekTo(projectSeconds);
            _leftAt = null;

            foreach (IAudioSource source in _sources.Values)
            {
                IRustClockedSource? _fs = _resolve<IRustClockedSource>(source);
                if (_fs is null)
                    continue;

                //Natively it never stopped playing, it would be heard as soon as it is back in the song
                if (_paused && _fs.State == AudioState.EndOfStream) _fs.RustTrack?.Pause();

                try { _applyRustStartOffset(_fs, projectSeconds); }
                catch (Exception ex) { Log.Error($"[Mixer] Seek of native track '{_fs.Id}' to {projectSeconds:F3}s failed", ex); }
            }

            _rustSession?.ArmResumeGate();
        }

        if (_isRunning) _reviveEnded(_paused);
    }

    /// <summary>
    /// The tracks that had run out and the seek took back before their end. On a paused mixer
    /// the next Start sees to them.
    /// </summary>
    private void _reviveEnded(bool paused)
    {
        foreach (IAudioSource source in _sources.Values)
            if (_resolve<IRustClockedSource>(source) is { } _fs && _backInSong(_fs)) _fs.Revive(paused);
    }

    private static bool _backInSong(IAudioSource source)
        => source.State == AudioState.EndOfStream && !source.IsEndOfStream && source.Position < source.Duration;

    /// <summary>
    /// Is the song held by its own tracks, some paused and none playing?
    /// </summary>
    private bool _songPaused()
    {
        bool _held = false;
        foreach (IAudioSource source in _sources.Values)
        {
            AudioState? _state = _resolve<IRustClockedSource>(source)?.State;
            if (_state == AudioState.Playing) return false;
            if (_state == AudioState.Paused) _held = true;
        }

        return _held;
    }

    /// <summary>
    /// What the resume gate did after a seek or a start, told when it is worth telling: it
    /// waited longer than a block for the slowest track, or gave up on one.
    /// </summary>
    private void _pollResumeGate()
    {
        MultiTrackSession? _session;
        lock (_rustSessionLock) { _session = _rustSession; }
        if (_session?.TakeResumeGateReport() is not { } report) return;

        double _ms = report.HeldFrames * 1000.0 / _config.SampleRate;
        if (report.GaveUp)
            Log.Warning($"[Mixer] Resume gate gave up after {_ms:F0} ms, a track was still not ready and comes in late");
        else if (report.HeldFrames > _config.BufferSize)
            Log.Info($"[Mixer] Resume gate held {_ms:F0} ms for the slowest track");
    }

    /// <summary>
    /// Opens the session's native output on the engine device once, the engine's own push output
    /// closes for it. If ours won't open, the engine gets the device back. No-op without a
    /// session or a rust engine.
    /// </summary>
    private void _openRustOutput()
    {
        if (_rustOutputStream is not null || _rustSession is null)
            return;

        RustAudioEngine? _rustEngine = _engine as RustAudioEngine;
        AudioEngine? _nativeEngine = _rustEngine?.NativeEngine;
        if (_rustEngine is null || _nativeEngine is null)
        {
            Log.Error("[Mixer] Rust-native output cannot open: the mixer is not sitting on a live RustAudioEngine");
            return;
        }

        _rustEngine.ReclaimIdleOutput();

        try { _rustOutputStream = _openBesideEngine(_rustSession, _rustEngine, _nativeEngine); }
        catch
        {
            if (_rustReleasedEngine is null)
            {
                try { _rustEngine.RestoreOutput(); }
                catch (Exception ex) { Log.Error("[Mixer] Engine playback could not be restored either", ex); }
            }
            throw;
        }

        _sessionDrives(_rustEngine, _rustOutputStream);
    }

    /// <summary>
    /// For the tests, runs ahead of every try to open a session output.
    /// </summary>
    internal Action? BeforeSessionOpen;

    /// <summary>
    /// Opens the session's output while the engine still holds the device, then closes the
    /// engine's. That's quick wherever the device is shared. One that takes a single stream
    /// (ALSA hw, WASAPI exclusive) refuses, there the engine lets go first and we try once more.
    /// </summary>
    private AudioOutputStream _openBesideEngine(MultiTrackSession session, RustAudioEngine rustEngine, AudioEngine nativeEngine)
    {
        AudioOutputStream _stream;
        try { _stream = _openSessionOutput(session, rustEngine, nativeEngine); }
        catch (Exception ex) when (rustEngine.HoldsOutput)
        {
            Log.Info($"[Mixer] No second stream on this device, the engine closes its own first: {ex.Message}");
            rustEngine.ReleaseOutput();
            return _openSessionOutput(session, rustEngine, nativeEngine);
        }

        rustEngine.ReleaseOutput();
        return _stream;
    }

    /// <summary>
    /// The device buffer is this path's whole latency knob: the mixer renders in the callback,
    /// so there is no render ring stacked on it the way a push stream has one.
    /// </summary>
    private AudioOutputStream _openSessionOutput(MultiTrackSession session, RustAudioEngine rustEngine, AudioEngine nativeEngine)
    {
        BeforeSessionOpen?.Invoke();
        return session.OpenOutput(nativeEngine, rustEngine.SelectedOutputDevice, _config.BufferSize);
    }

    /// <summary>
    /// The session's stream has the device from here on.
    /// </summary>
    private void _sessionDrives(RustAudioEngine _rustEngine, AudioOutputStream stream)
    {
        _rustOutputStream = stream;
        _rustLastStreamErrorCount = 0;
        _rustReleasedEngine = _rustEngine;

        //Ours now drives the device, so the engine's width and buffer diagnostics read it
        _rustEngine.TrackSessionOutput(_rustOutputStream);
        _rustDiagnosticEngine = _rustEngine;

        Log.Info($"[Mixer] Session output opened on '{_rustEngine.SelectedOutputDevice?.Name ?? "(default)"}': "
            + $"{_describeSessionWidth(_rustEngine)}, buffer {_config.BufferSize} frames requested, "
            + "no render ring (the mixer renders in the device callback)");
    }

    /// <summary>
    /// The bus width against what the device opened with. They part company on a card that only
    /// offers one width — the mix stays at the bus width and the engine spreads it over the rest
    /// — and that is exactly when someone asks why a route landed on the wrong socket.
    /// </summary>
    /// <param name="engine"></param>
    private string _describeSessionWidth(RustAudioEngine engine)
    {
        int _opened = engine.ActualOutputChannels;
        return _opened <= 0 || _opened == _config.Channels
            ? $"{_config.Channels}ch bus"
            : $"{_config.Channels}ch bus -> {_opened}ch device";
    }

    /// <summary>
    /// Transport start: opens the device output and fires every track against the shared clock.
    /// </summary>
    private void _startRustOutput()
    {
        lock (_rustSessionLock)
        {
            _openRustOutput();

            if (_rustOutputStream is null)
                return;

            //Offsets must be in place before PlayAll, otherwise the first block is already wrong
            double _project = _masterClock.CurrentTimestamp;
            foreach (IAudioSource source in _sources.Values)
            {
                IRustClockedSource? _fs = _resolve<IRustClockedSource>(source);
                if (_fs?.RustTrack is null)
                    continue;

                try
                {
                    bool _keeps = _keepsItsPlace(_fs, _project);
                    if (_fs.StartOffset != 0.0 && !_keeps)
                    {
                        _applyRustStartOffset(_fs, _project, _rustPreRollFrames);
                    }
                    else
                    {
                        _fs.RustTrack.SetStartDelayFrames(_rustPreRollFrames);
                        if (!_keeps) _rustAppliedStartOffsets[_fs.Id] = default;
                    }
                }
                catch (Exception ex)
                {
                    Log.Error($"[Mixer] Track '{_fs.Id}' starts misaligned, its offset could not be applied", ex);
                }
            }

            _rustPreRollFrames = 0;
            _resuming = false;
            _rustSession?.PlayAll();
        }
    }

    /// <summary>
    /// Opens the output when a source shows up on an already running mixer that had none yet —
    /// the session is built lazily, so a Start() before the first source finds nothing to open.
    /// AddSource plays the sources itself, so only the device stream is needed here.
    /// </summary>
    private void _ensureRustOutputAfterAttach()
    {
        if (!_rustNative || !_isRunning)
            return;

        lock (_rustSessionLock)
        {
            if (_rustOutputStream is not null)
                return;

            _openRustOutput();
        }
    }

    /// <summary>
    /// Transport stop: stops all tracks while the output is live.
    /// </summary>
    private void _stopRustOutput()
    {
        lock (_rustSessionLock)
        {
            if (_rustOutputStream is not null) _rustSession?.StopAll();
        }
    }

    /// <summary>
    /// Transport pause: pauses all tracks while the output is live.
    /// </summary>
    private void _pauseRustOutput()
    {
        lock (_rustSessionLock)
        {
            if (_rustOutputStream is not null) _rustSession?.PauseAll();
        }
    }

    /// <summary>
    /// Tears down the session (tracks, feeders, output stream) and the tick, then hands the
    /// device back to the engine. Not onto a lost device though — reopening there throws
    /// out of Dispose and leaves the master effects behind.
    /// </summary>
    private void _disposeRustSession()
    {
        _stopRustSyncTick();
        _dropIdleOutput();

        lock (_rustSessionLock)
        {
            bool _deviceGone = _rustOutputStream?.PollErrorState(out _) == AudioStreamErrorKind.DeviceNotAvailable;

            //Native effects live on the session mixer, disposing it frees them — just drop the pairings
            _rustMasterEffects.Clear();
            _rustRemovalsOwed.Clear();

            foreach (var routing in _rustEffectSources)
                routing.Source.NativeChainReconciler = SourceWithEffects.NoNativeChain;

            _rustEffectSources.Clear();
            _rustAttachedTracks.Clear();

            try { _rustSession?.Dispose(); }
            catch (Exception ex) { Log.Error("[Mixer] Native session dispose failed, native tracks may leak", ex); }

            _rustSession = null;
            _rustCapture = null;
            _rustLastCaptureErrorCount = 0;
            _rustAppliedCaptureMaps.Clear();
            _rustAppliedRoutes.Clear();
            _rustOutputStream = null;

            //What we lent the engine for its diagnostics died with the session
            _rustDiagnosticEngine?.TrackSessionOutput(null);
            _rustDiagnosticEngine?.TrackSessionCapture(0);
            _rustDiagnosticEngine = null;

            if (_deviceGone)
            {
                Log.Info("[Mixer] Output device is gone, engine playback stays released");
            }
            else
            {
                try { _rustReleasedEngine?.RestoreOutputWhenNeeded(); }
                catch (Exception ex) { Log.Error("[Mixer] Engine playback could not be restored, it stays released", ex); }
            }
            _rustReleasedEngine = null;

            Log.Info("[Mixer] Native session disposed, device handed back to the engine");
        }
    }
}
