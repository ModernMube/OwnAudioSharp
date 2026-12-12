using System;
using System.Collections.Generic;
using System.Threading;
using Logger;
using Ownaudio.Core;
using RustSafe = Ownaudio.Safe;

namespace OwnaudioNET.Engine;

/// <summary>
/// The device watcher. cpal has no hot-plug callback, so a timer looks at the device list once
/// a second — and only while somebody listens or a device is missing, enumeration isn't free.
/// ASIO is left out of it, a live driver can't be enumerated or switched.
/// </summary>
internal sealed partial class RustAudioEngine : IAudioEngine
{
    #region Fields

    private const int MonitorIntervalMs = 1000;

    /// <summary>
    /// Held for a whole look, so Dispose can't pull the native engine out from under it.
    /// Always before _stateLock, and never while an event is out.
    /// </summary>
    private readonly object _monitorLock = new object();

    private Timer? _monitor;
    private volatile bool _monitorPaused;
    private List<AudioDeviceInfo>? _knownOutputs;
    private List<AudioDeviceInfo>? _knownInputs;

    private readonly DeviceRecovery _output = new DeviceRecovery();
    private readonly DeviceRecovery _input = new DeviceRecovery();

    #endregion

    #region IAudioEngine — device events / monitoring

    /// <inheritdoc />
    public event EventHandler<AudioDeviceChangedEventArgs>? OutputDeviceChanged;

    /// <inheritdoc />
    public event EventHandler<AudioDeviceChangedEventArgs>? InputDeviceChanged;

    /// <inheritdoc />
    public event EventHandler<AudioDeviceStateChangedEventArgs>? DeviceStateChanged;

    /// <inheritdoc />
    public event EventHandler<AudioDeviceReconnectedEventArgs>? DeviceReconnected;

    /// <inheritdoc />
    public void PauseDeviceMonitoring() => _monitorPaused = true;

    /// <inheritdoc />
    public void ResumeDeviceMonitoring() => _monitorPaused = false;

    private bool _watched => OutputDeviceChanged is not null || InputDeviceChanged is not null
        || DeviceStateChanged is not null || DeviceReconnected is not null;

    #endregion

    #region Lost and found

    /// <summary>
    /// A stream on our device reported it gone. The mixer calls this for the session's streams,
    /// the watcher for our own.
    /// </summary>
    internal void DeviceLost(bool output)
    {
        lock (_stateLock)
        {
            if (_disposed) return;

            DeviceRecovery _direction = output ? _output : _input;
            if (!_direction.Lose(_currentDeviceName(output))) return;

            if (_running) _status = EngineStatus.DeviceDisconnected;

            Log.Warning($"[RustEngine] {(output ? "Output" : "Input")} device '{_direction.LostDevice}' is gone, "
                + (_isAsioHost() ? "an ASIO driver has to be reopened by the host" : "looking for a way back"));

            _monitor?.Change(0, MonitorIntervalMs);
        }
    }

    /// <summary>
    /// True once when the session should reopen its stream on the SelectedOutput/InputDevice.
    /// Cheap enough for the mixer's tick.
    /// </summary>
    internal bool TakeReopen(bool output)
    {
        DeviceRecovery _direction = output ? _output : _input;
        if (!_direction.ReopenDue || _monitorPaused) return false;

        lock (_stateLock) { return _direction.TakeReopen(); }
    }

    /// <summary>
    /// The answer to a TakeReopen. Raises events, so call it off every lock.
    /// </summary>
    internal void DeviceReopened(bool output, bool ok)
    {
        string _lost, _now;
        bool _home, _wasOnFallback, _onFallback;

        lock (_stateLock)
        {
            DeviceRecovery _direction = output ? _output : _input;
            _lost = _direction.LostDevice;
            _wasOnFallback = !_direction.Down;
            _home = _direction.Reopened(ok);
            _onFallback = _direction.OnFallback;
            _now = _currentDeviceName(output);

            //Linux doesn't list for a name when the device goes, so it may have had none
            if (OperatingSystem.IsLinux() && _lost.Length == 0) _lost = _now;

            if (_running) _status = _output.Down || _input.Down ? EngineStatus.DeviceDisconnected : EngineStatus.Running;
        }

        if (!ok) return;

        Log.Info($"[RustEngine] {(output ? "Output" : "Input")} picked up again on '{_now}'");

        //A switch of the plain system default shows up in the device list, the watcher tells that one
        if (_onFallback) _raiseChanged(output, _lost, _now);
        else if (_wasOnFallback) _raiseChanged(output, _defaultName(output), _lost);

        if (_home && _now == _lost)
            DeviceReconnected?.Invoke(this, new AudioDeviceReconnectedEventArgs(_lost, _lost, output, _known(output, _lost)));
    }

    /// <summary>
    /// Name of what this direction plays or records on, the default's when nothing was picked.
    /// </summary>
    private string _currentDeviceName(bool output)
    {
        RustSafe.AudioDevice? _device = output ? SelectedOutputDevice : SelectedInputDevice;
        return _device?.Name ?? _defaultName(output);
    }

    private string _defaultName(bool output)
    {
        if ((output ? _knownOutputs : _knownInputs) is { } _list)
        {
            foreach (AudioDeviceInfo info in _list)
                if (info.IsDefault) return info.Name;
        }

        foreach (RustSafe.AudioDevice device in _deviceSnapshot(output))
            if (output ? device.IsDefaultOutput : device.IsDefaultInput) return device.Name;

        return "";
    }

    /// <summary>
    /// Initialize skips the listing unless it has to, so whoever asks first pays for it, once.
    /// </summary>
    private IReadOnlyList<RustSafe.AudioDevice> _deviceSnapshot(bool output)
    {
        IReadOnlyList<RustSafe.AudioDevice>? _list = output ? _outputDeviceSnapshot : _inputDeviceSnapshot;
        if (_list is not null) return _list;

        //We are under _stateLock here and an ALSA listing may never come back
        if (OperatingSystem.IsLinux()) return Array.Empty<RustSafe.AudioDevice>();

        try { _list = output ? _engine?.EnumerateOutputDevices() : _engine?.EnumerateInputDevices(); }
        catch (Exception ex) { Log.Warning($"[RustEngine] Device list unavailable: {ex.Message}"); }

        _list ??= Array.Empty<RustSafe.AudioDevice>();
        if (output) _outputDeviceSnapshot = _list;
        else _inputDeviceSnapshot = _list;
        return _list;
    }

    private AudioDeviceInfo _known(bool output, string name)
    {
        if ((output ? _knownOutputs : _knownInputs) is { } _list)
        {
            foreach (AudioDeviceInfo info in _list)
                if (info.Name == name) return info;
        }

        return new AudioDeviceInfo(name, name, "RustAudio", !output, output, false, AudioDeviceState.Active);
    }

    #endregion

    #region The watcher

    private void _startMonitor()
    {
        if (_isAsioHost()) return;
        _monitor = new Timer(_ => _look(), null, MonitorIntervalMs, MonitorIntervalMs);
    }

    /// <summary>
    /// Waits out a look that is under way. Off _stateLock, the look takes that too.
    /// </summary>
    private void _stopMonitor()
    {
        if (OperatingSystem.IsLinux())
        {
            _stopMonitorOnLinux();
            return;
        }

        lock (_monitorLock)
        {
            _monitor?.Dispose();
            _monitor = null;
        }
    }

    private void _look()
    {
        if (OperatingSystem.IsLinux()) _recoverDefault();

        if (_monitorPaused || _disposed || !Monitor.TryEnter(_monitorLock)) return;

        List<AudioDeviceInfo>? _outputsBefore, _inputsBefore;
        bool _reopened = false, _ok = false;

        try
        {
            if (_monitor is null) return;

            //On Linux _recoverDefault did it
            if (!OperatingSystem.IsLinux()) _pollOwnOutput();

            if (!_watched && !_needsListing(_output, _selectedOutputDevice) && !_needsListing(_input, _selectedInputDevice))
            {
                //What we knew goes stale from here on, the next listener starts clean
                _knownOutputs = _knownInputs = null;
                return;
            }

            _outputsBefore = _knownOutputs;
            _inputsBefore = _knownInputs;
            if (_outputEnabled) _knownOutputs = GetOutputDevices();
            if (_inputEnabled) _knownInputs = GetInputDevices();

            //Dispose may have given up on us
            if (OperatingSystem.IsLinux() && _disposed) return;

            lock (_stateLock)
            {
                _lookFor(_output, _knownOutputs, _selectedOutputDevice);
                _lookFor(_input, _knownInputs, _selectedInputDevice);
            }

            _reopened = _reopenOwnOutput(out _ok);
        }
        catch (Exception ex)
        {
            Log.Warning($"[RustEngine] Device watcher tripped: {ex.Message}");
            return;
        }
        finally
        {
            Monitor.Exit(_monitorLock);
        }

        try
        {
            if (_outputsBefore is not null) _tellChanges(true, _outputsBefore, _knownOutputs!, _selectedOutputDevice is not null);
            if (_inputsBefore is not null) _tellChanges(false, _inputsBefore, _knownInputs!, _selectedInputDevice is not null);
            if (_reopened) DeviceReopened(output: true, _ok);
        }
        catch (Exception ex)
        {
            Log.Error("[RustEngine] A device event handler threw", ex);
        }
    }

    /// <summary>
    /// Lost, and only the device list can tell what to do. The Linux default is _recoverDefault's.
    /// </summary>
    private static bool _needsListing(DeviceRecovery direction, RustSafe.AudioDevice? pinned) =>
        direction.Waiting && (!OperatingSystem.IsLinux() || pinned is not null);

    private void _lookFor(DeviceRecovery direction, List<AudioDeviceInfo>? devices, RustSafe.AudioDevice? pinned)
    {
        if (!_needsListing(direction, pinned) || devices is null) return;

        string _lost = direction.LostDevice;
        direction.Look(
            devices.Exists(d => d.Name == _lost),
            devices.Exists(d => d.IsDefault),
            pinned is not null,
            _config!.FallbackToDefaultOnDisconnect);
    }

    /// <summary>
    /// Fault check on the push stream. A session's stream is the mixer's to watch.
    /// </summary>
    private void _pollOwnOutput()
    {
        bool _gone, _idleGone;
        lock (_stateLock)
        {
            _idleGone = _pollIdle() == RustSafe.AudioStreamErrorKind.DeviceNotAvailable;
            _gone = _outputStream?.PollErrorState(out _) == RustSafe.AudioStreamErrorKind.DeviceNotAvailable;
        }

        if (_idleGone) ReclaimIdleOutput();
        if (_gone || _idleGone) DeviceLost(output: true);
    }

    /// <summary>
    /// The mixer may be closing its idle stream right now, that is no fault.
    /// </summary>
    private RustSafe.AudioStreamErrorKind _pollIdle()
    {
        try { return _idleStream?.PollErrorState(out _) ?? RustSafe.AudioStreamErrorKind.None; }
        catch (ObjectDisposedException) { return RustSafe.AudioStreamErrorKind.None; }
    }

    private bool _reopenOwnOutput(out bool ok)
    {
        ok = false;

        lock (_stateLock)
        {
            if (_disposed || _config is null || _outputReleased || !_output.TakeReopen()) return false;

            try
            {
                _reopenOutputStream(_config);
                if (_running) _outputStream!.Play();
                ok = true;
            }
            catch (Exception ex)
            {
                Log.Warning($"[RustEngine] Output would not reopen on '{_currentDeviceName(true)}': {ex.Message}");
            }

            return true;
        }
    }

    /// <summary>
    /// Compares two looks at the device list and raises what differs.
    /// </summary>
    private void _tellChanges(bool output, List<AudioDeviceInfo> before, List<AudioDeviceInfo> now, bool pinned)
    {
        foreach (AudioDeviceInfo old in before)
            if (!now.Exists(d => d.Name == old.Name)) _raiseState(old, AudioDeviceState.NotPresent);

        foreach (AudioDeviceInfo fresh in now)
            if (!before.Exists(d => d.Name == fresh.Name)) _raiseState(fresh, AudioDeviceState.Active);

        if (pinned) return;

        string? _was = before.Find(d => d.IsDefault)?.Name;
        string? _is = now.Find(d => d.IsDefault)?.Name;
        if (_is is not null && _was is not null && _is != _was) _raiseChanged(output, _was, _is);
    }

    private void _raiseState(AudioDeviceInfo device, AudioDeviceState state)
    {
        Log.Info($"[RustEngine] Device '{device.Name}' is now {state}");

        var _info = new AudioDeviceInfo(device.DeviceId, device.Name, device.EngineName, device.IsInput, device.IsOutput,
            device.IsDefault && state == AudioDeviceState.Active, state, device.MaxInputChannels, device.MaxOutputChannels);

        DeviceStateChanged?.Invoke(this, new AudioDeviceStateChangedEventArgs(device.DeviceId, state, _info));
    }

    private void _raiseChanged(bool output, string was, string now)
    {
        var _args = new AudioDeviceChangedEventArgs(was, now, _known(output, now));
        if (output) OutputDeviceChanged?.Invoke(this, _args);
        else InputDeviceChanged?.Invoke(this, _args);
    }

    #endregion
}
