using System;
using System.Threading;
using Logger;
using Ownaudio.Core;

namespace OwnaudioNET.Engine;

/// <summary>
/// Linux only: listing ALSA devices opens every PCM and now and then one never comes back. So a
/// lost default device is brought back without a listing, and Dispose doesn't wait for one forever.
/// </summary>
internal sealed partial class RustAudioEngine : IAudioEngine
{
    private const int ListingPatienceMs = 2000;

    private int _recovering;

    /// <summary>
    /// For the tests, runs ahead of every device listing on Linux.
    /// </summary>
    internal Action? BeforeListing;

    /// <summary>
    /// ALSA's "default" is always there, so nothing has to be looked up to reopen on it.
    /// Off _monitorLock on purpose, a listing that got stuck is holding that.
    /// </summary>
    private void _recoverDefault()
    {
        if (_monitorPaused || _disposed || Interlocked.Exchange(ref _recovering, 1) != 0) return;

        try
        {
            _pollOwnOutput();

            bool _reopened = false, _ok = false;
            lock (_stateLock)
            {
                if (_disposed || _config is null) return;

                bool _fallback = _config.FallbackToDefaultOnDisconnect;
                if (_selectedInputDevice is null) _input.Look(true, true, pinned: false, _fallback);
                if (_selectedOutputDevice is null)
                {
                    _output.Look(true, true, pinned: false, _fallback);
                    _reopened = _reopenOwnOutput(out _ok);
                }
            }

            if (_reopened) DeviceReopened(output: true, _ok);
        }
        catch (Exception ex)
        {
            Log.Error("[RustEngine] Bringing the default device back failed", ex);
        }
        finally
        {
            Volatile.Write(ref _recovering, 0);
        }
    }

    /// <summary>
    /// Waits out a look that is under way, but not one that is stuck. The native engine outlives
    /// that one, see AudioEngine.
    /// </summary>
    private void _stopMonitorOnLinux()
    {
        bool _entered = Monitor.TryEnter(_monitorLock, ListingPatienceMs);

        try
        {
            if (!_entered) Log.Warning("[RustEngine] A device listing is stuck, going on without it");
            _monitor?.Dispose();
            _monitor = null;
        }
        finally
        {
            if (_entered) Monitor.Exit(_monitorLock);
        }
    }
}
