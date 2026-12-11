using System;
using System.Diagnostics.CodeAnalysis;
using Logger;
using Ownaudio.Audio.Tracks;
using Ownaudio.Safe;
using OwnaudioNET.Engine;

namespace OwnaudioNET.Mixing;

/// <summary>
/// The output opened ahead of the first source, see RustAudioEngine.CanLendOutput. It is kept
/// apart from the session fields, so until it is taken the mixer looks and acts as one without output.
/// </summary>
public sealed partial class AudioMixer
{
    private MultiTrackSession? _idleSession;
    private AudioOutputStream? _idleOutput;

    /// <summary>
    /// Opens the output of a mixer that started with nothing on it. Failing is fine,
    /// the first source tries again and tells the caller.
    /// </summary>
    private void _openIdleOutput()
    {
        if (!_rustNative || _engine is not RustAudioEngine _rustEngine) return;

        lock (_rustSessionLock)
        {
            if (_rustSession is not null || _idleSession is not null || !_rustEngine.CanLendOutput) return;
            if (_rustEngine.NativeEngine is not { } _nativeEngine) return;

            MultiTrackSession? _session = null;
            try
            {
                _session = new MultiTrackSession((float)_config.SampleRate, (ushort)_config.Channels);
                _rustEngine.ReleaseOutput();
                _idleOutput = _session.OpenOutput(_nativeEngine, _rustEngine.SelectedOutputDevice, _config.BufferSize);
                _idleSession = _session;
                _rustEngine.LendOutput(_idleOutput, _dropIdleOutput);
            }
            catch (Exception ex)
            {
                Log.Warning($"[Mixer] Output could not be opened ahead, the first source will: {ex.Message}");
                _session?.Dispose();
                try { _rustEngine.RestoreOutput(); }
                catch (Exception restoreEx) { Log.Error("[Mixer] Engine playback could not be restored either", restoreEx); }
            }
        }
    }

    /// <summary>
    /// Makes the idle output the session's own. False when there is none worth taking.
    /// Call under _rustSessionLock.
    /// </summary>
    [MemberNotNullWhen(true, nameof(_rustSession))]
    private bool _takeIdleOutput()
    {
        if (_idleSession is null || _idleOutput is null || _engine is not RustAudioEngine _rustEngine) return false;

        if (!_isRunning || _idleOutput.PollErrorState(out _) != AudioStreamErrorKind.None)
        {
            _dropIdleOutput();
            return false;
        }

        _rustEngine.IdleOutputGone();
        _rustSession = _idleSession;
        AudioOutputStream _stream = _idleOutput;
        _idleSession = null;
        _idleOutput = null;

        _sessionDrives(_rustEngine, _stream);
        return true;
    }

    /// <summary>
    /// Closes the idle output and hands the device back to the engine.
    /// </summary>
    private void _dropIdleOutput()
    {
        lock (_rustSessionLock)
        {
            if (_idleSession is null || _engine is not RustAudioEngine _rustEngine) return;

            _rustEngine.IdleOutputGone();
            try { _idleSession.Dispose(); }
            catch (Exception ex) { Log.Error("[Mixer] Idle output dispose failed", ex); }

            _idleSession = null;
            _idleOutput = null;

            try { _rustEngine.RestoreOutputWhenNeeded(); }
            catch (Exception ex) { Log.Error("[Mixer] Engine playback could not be restored, it stays released", ex); }
        }
    }
}
