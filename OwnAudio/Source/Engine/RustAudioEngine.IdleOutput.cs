using System;
using System.Threading;
using Logger;
using Ownaudio.Core;
using RustSafe = Ownaudio.Safe;

namespace OwnaudioNET.Engine;

/// <summary>
/// Linux only: a mixer with nothing to play yet opens its output at Start, so the first sound
/// doesn't wait for a slow ALSA device. Until it plays the device is only lent to it, whoever
/// needs it sooner - a push, another mixer, a device switch - takes it back.
/// </summary>
internal sealed partial class RustAudioEngine : IAudioEngine
{
    private Action? _idleGiveBack;
    private RustSafe.AudioOutputStream? _idleStream;

    /// <summary>
    /// The app pushes audio itself, its stream is never taken away ahead of time.
    /// </summary>
    private volatile bool _pushed;

    /// <summary>
    /// Our stream is due back, the next push opens it.
    /// </summary>
    private volatile bool _restorePending;

    /// <summary>
    /// True when a mixer may take the device before it has anything to play.
    /// </summary>
    internal bool CanLendOutput
    {
        get
        {
            if (!OperatingSystem.IsLinux()) return false;

            lock (_stateLock)
            {
                return !_disposed && _running && !_pushed && !_outputReleased && !_output.Down
                    && (_outputStream is not null || _restorePending);
            }
        }
    }

    /// <summary>
    /// A mixer holds the device on an idle stream. giveBack has to close it and restore our output.
    /// </summary>
    internal void LendOutput(RustSafe.AudioOutputStream stream, Action giveBack)
    {
        _idleStream = stream;
        Volatile.Write(ref _idleGiveBack, giveBack);
    }

    /// <summary>
    /// The idle stream went live or was closed, nothing to take back any more.
    /// </summary>
    internal void IdleOutputGone()
    {
        Volatile.Write(ref _idleGiveBack, null);
        _idleStream = null;
    }

    /// <summary>
    /// Takes the device back from an idle mixer. Call it off _stateLock, the mixer locks first.
    /// </summary>
    internal void ReclaimIdleOutput() => Interlocked.Exchange(ref _idleGiveBack, null)?.Invoke();

    /// <summary>
    /// The stream a push goes to, opened first if its restore was put off.
    /// </summary>
    private RustSafe.AudioOutputStream? _pushStream()
    {
        _pushed = true;

        RustSafe.AudioOutputStream? _stream = _outputStream;
        if (_stream is not null) return _stream;

        ReclaimIdleOutput();
        if (_restorePending)
        {
            lock (_stateLock)
            {
                if (_restorePending && !_outputReleased)
                {
                    _restorePending = false;
                    try { RestoreOutput(); }
                    catch (Exception ex) { Log.Error("[RustEngine] Playback could not be restored, it stays released", ex); }
                }
            }
        }

        return _outputStream;
    }
}
