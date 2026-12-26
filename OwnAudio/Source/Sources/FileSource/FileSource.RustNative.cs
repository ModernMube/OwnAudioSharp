using System;
using System.IO;
using Logger;
using Ownaudio.Audio.Tracks;
using OwnaudioNET.Core;
using OwnaudioNET.Synchronization;

namespace OwnaudioNET.Sources;

/// <summary>
/// Rust-native backend for FileSource. A standalone source owns a private single
/// track session, a mixer-added source is attached to the mixer's shared session.
/// </summary>
public partial class FileSource : IRustNativeChainSource, IRustClockedSource
{
    /// <inheritdoc/>
    AudioTrack? IRustNativeChainSource.RustTrack => RustTrack;

    /// <inheritdoc/>
    void IRustNativeChainSource.DetachRustTrack() => DetachRustTrack();

    /// <inheritdoc/>
    AudioTrack? IRustClockedSource.RustTrack => RustTrack;

    /// <inheritdoc/>
    double IRustClockedSource.RustNativeRealPosition => RustNativeRealPosition;

    void IRustClockedSource.RebaseRustNativeProject(double seconds)
    {
        lock (_rustBackendLock) { _rustProjectBaseSeconds = seconds; }
    }

    /// <inheritdoc/>
    void IRustClockedSource.ApplyRustNativeSync() => ApplyRustNativeSync();

    double? IRustClockedSource.ArmRustNativeJump(ulong id, double atContent, double toContent)
    {
        lock (_rustBackendLock)
        {
            if (_rustFileTrack is null) return null;

            double _offset = StartOffset * (_tempo <= 0f ? 1f : _tempo);
            double _at = atContent - _offset;
            double _to = toContent - _offset;
            if (_at < 0.0 || _to < 0.0 || _to >= Duration) return null;

            try
            {
                _rustFileTrack.ArmJump(id, TimeSpan.FromSeconds(_at), TimeSpan.FromSeconds(_to));
                return _at;
            }
            catch (Exception ex)
            {
                Log.Error($"[FileSource] '{_filePath}' could not arm a jump to {_to:F3}s, it seeks instead", ex);
                return null;
            }
        }
    }

    double? IRustClockedSource.ArmRustNativeStop(ulong id, double atContent)
    {
        lock (_rustBackendLock)
        {
            if (_rustFileTrack is null) return null;

            double _at = atContent - StartOffset * (_tempo <= 0f ? 1f : _tempo);
            if (_at < 0.0 || _at >= Duration) return double.NaN;

            _rustFileTrack.ArmStop(id, TimeSpan.FromSeconds(_at));
            return _at;
        }
    }

    double IRustClockedSource.RustNativeContentPosition => _rustNativePosition;

    void IRustClockedSource.DisarmRustNativeJump()
    {
        lock (_rustBackendLock) { _rustFileTrack?.DisarmJump(); }
    }

    ulong IRustClockedSource.RustNativeJumpTaken
    {
        get { lock (_rustBackendLock) { return _rustFileTrack?.JumpState.Taken ?? 0; } }
    }

    ulong IRustClockedSource.RustNativeJumpMissed
    {
        get { lock (_rustBackendLock) { return _rustFileTrack?.JumpState.Missed ?? 0; } }
    }

    /// <summary>
    /// Rust-native mode flag, fixed at construction.
    /// </summary>
    private readonly bool _rustNative;

    /// <summary>
    /// Guards backend create/attach/teardown.
    /// </summary>
    private readonly object _rustBackendLock = new object();

    /// <summary>
    /// Private session in standalone mode, null when attached to a mixer.
    /// </summary>
    private MultiTrackSession? _ownedRustSession;

    /// <summary>
    /// Native file source feeding _rustTrack when we own the backend.
    /// </summary>
    private FileTrack? _rustFileTrack;

    /// <summary>
    /// Native track rendering this source, null before the backend exists.
    /// </summary>
    private AudioTrack? _rustTrack;

    /// <summary>
    /// True when the track belongs to a mixer session, we must not dispose it.
    /// </summary>
    private bool _rustBackendAttached;

    /// <summary>
    /// Width the native side decodes and effects us at. null (the default) means the session's,
    /// which is what it always was. Set it to the file's own width and a stereo song on an 8
    /// channel bus costs a stereo chain instead of an eight channel one — where it lands on the
    /// bus is <see cref="BaseAudioSource.OutputRoute"/>'s business, not this. Read when the
    /// source is attached, so set it before adding it to a mixer. A source opened with
    /// targetChannels 1 starts out at 1, and plays mono in the middle of the front pair.
    /// </summary>
    public int? DecodeChannels { get; set; }

    /// <summary>
    /// Content time (sec) of the last seek, the track position restarts at zero after a seek.
    /// </summary>
    private double _rustPositionBaseSeconds;

    /// <summary>
    /// The native track has come to its end and hasn't been seeked since. It goes on counting
    /// silence there, so Position stops listening to it.
    /// </summary>
    private volatile bool _ranOut;

    /// <summary>
    /// Looped at some point since the last seek. The native track counts on through the rounds,
    /// Position has to fold that, also once Loop is off again and the last round plays.
    /// </summary>
    private volatile bool _looped;

    /// <inheritdoc/>
    Action? IRustClockedSource.ReplayEnded { get => _replayEnded; set => _replayEnded = value; }

    private Action? _replayEnded;

    /// <summary>
    /// Pause() came after the end. The state can't show that, a seek back has to know it.
    /// </summary>
    private bool _pausedAtEnd;

    bool IRustClockedSource.PausedAtEnd => _pausedAtEnd;

    bool IRustClockedSource.ParkedAtEnd
    {
        get { lock (_rustBackendLock) { return !Loop && Duration > 0.0 && _rustPositionBaseSeconds >= Duration; } }
    }

    void IRustClockedSource.Revive(bool paused)
    {
        bool _waits = paused || _pausedAtEnd;
        _pausedAtEnd = false;

        lock (_rustBackendLock)
        {
            if (_waits) _rustTrack?.Pause();
            else _rustTrack?.Play();
        }

        State = _waits ? AudioState.Paused : AudioState.Playing;
    }

    /// <summary>
    /// Project (wall clock) time of the last seek, content base divided by tempo.
    /// Keeps the two timelines coherent across seeks at non-unity tempo.
    /// </summary>
    private double _rustProjectBaseSeconds;

    /// <summary>
    /// Rust-native mode, captured once at construction.
    /// </summary>
    internal bool IsRustNativeChain => _rustNative;

    /// <summary>
    /// File path for the mixer facade.
    /// </summary>
    internal string? FilePath => _filePath;

    /// <summary>
    /// Native track or null.
    /// </summary>
    internal AudioTrack? RustTrack
    {
        get { lock (_rustBackendLock) { return _rustTrack; } }
    }

    /// <summary>
    /// A mixer renders us. The standalone backend doesn't count, nothing ever plays that one.
    /// </summary>
    private bool _inMixer
    {
        get { lock (_rustBackendLock) { return _rustBackendAttached; } }
    }

    /// <summary>
    /// Native file source or null.
    /// </summary>
    internal FileTrack? RustFileTrack
    {
        get { lock (_rustBackendLock) { return _rustFileTrack; } }
    }

    /// <summary>
    /// Lazily builds the standalone backend, repeated calls return the existing track.
    /// </summary>
    /// <returns></returns>
    internal AudioTrack EnsureStandaloneRustBackend()
    {
        if (!_rustNative) throw new InvalidOperationException("Rust-native chain is not enabled for this source.");

        ThrowIfDisposed();

        lock (_rustBackendLock)
        {
            if (_rustBackendAttached)
                throw new InvalidOperationException("Attached to a mixer session, cannot own a standalone backend.");

            if (_rustTrack is not null) return _rustTrack;

            var _session = new MultiTrackSession(
                (float)_streamInfo.SampleRate,
                (ushort)_streamInfo.Channels);

            try
            {
                FileTrack _fileTrack = OpenRustFileTrack(_session, (ushort)_streamInfo.Channels);
                _ownedRustSession = _session;
                _rebindFinishedHandler(_fileTrack);
                _rustFileTrack = _fileTrack;
                _rustTrack = _fileTrack.Track;
                _rustBackendAttached = false;
                _applyControlStateToTrack();

                Log.Info($"[FileSource] Standalone native backend up for '{_sourceName}': "
                    + $"{_streamInfo.SampleRate}Hz {_streamInfo.Channels}ch");

                return _rustTrack;
            }
            catch (Exception ex)
            {
                Log.Error($"[FileSource] Native backend for '{_sourceName}' failed to come up", ex);
                _session.Dispose();
                throw;
            }
        }
    }

    /// <summary>
    /// Opens our native file track in session - from the file, or from the in-memory bytes of
    /// a stream source. A custom decoder has neither, so it can't run natively at all.
    /// </summary>
    internal FileTrack OpenRustFileTrack(MultiTrackSession session, ushort channels)
    {
        if (_media is not null) return session.AddFileTrack(_media, channels);
        if (_filePath is not null) return session.AddFileTrack(_filePath, channels);

        throw new InvalidOperationException(
            "This FileSource reads a custom decoder, the native engine has nothing to open - it can't play in rust-native mode.");
    }

    private string _sourceName => _filePath is not null ? Path.GetFileName(_filePath) : $"<memory, {_media?.Length ?? 0} bytes>";

    /// <summary>
    /// Attaches this source to a track living in a mixer's shared session, the source
    /// references but never disposes it. AttachToClock has already seeked us by now, the new
    /// track has to go there too.
    /// </summary>
    /// <param name="track"></param>
    /// <param name="fileTrack"></param>
    internal void AttachRustTrack(AudioTrack track, FileTrack? fileTrack)
    {
        ArgumentNullException.ThrowIfNull(track);

        lock (_rustBackendLock)
        {
            //We drop the private session if Play() ran before AddSource, the mixer track takes over
            if (_ownedRustSession is not null)
            {
                _rebindFinishedHandler(null);
                _ownedRustSession.Dispose();
                _ownedRustSession = null;
                _rustFileTrack = null;
                _rustTrack = null;
            }

            _rebindFinishedHandler(fileTrack);
            _rustTrack = track;
            _rustFileTrack = fileTrack;
            _rustBackendAttached = true;
            _applyControlStateToTrack();
            if (_rustPositionBaseSeconds > 0.0) _rustNativeSeek(_rustPositionBaseSeconds);

            //We keep it audible if the source was already playing before attach
            if (State == AudioState.Playing) _rustTrack.Play();
        }
    }

    /// <summary>
    /// Inverse of AttachRustTrack, the mixer session keeps the track so we only unref it.
    /// </summary>
    internal void DetachRustTrack()
    {
        lock (_rustBackendLock)
        {
            if (!_rustBackendAttached) return;

            _rebindFinishedHandler(null);
            _rustTrack = null;
            _rustFileTrack = null;
            _rustBackendAttached = false;
            _ranOut = false;
            _looped = false;
            _rustPositionBaseSeconds = 0.0;
            _rustProjectBaseSeconds = 0.0;
        }
    }

    /// <summary>
    /// Hooks our EOS handler onto a file track and drops it off the previous one. The native
    /// decoder latches the end itself, we just listen. Call under _rustBackendLock.
    /// </summary>
    /// <param name="next">the file track to listen on, null to only unhook</param>
    private void _rebindFinishedHandler(FileTrack? next)
    {
        if (_rustFileTrack is not null) _rustFileTrack.Completed -= _onRustTrackCompleted;
        if (next is not null) next.Completed += _onRustTrackCompleted;
    }

    /// <summary>
    /// Native end-of-stream: the decoder is done and the prefetch ring is drained. Fires on a
    /// timer thread, so StateChanged handlers have to cope with that.
    /// </summary>
    private void _onRustTrackCompleted(object? sender, TrackFeedCompletedEventArgs e)
    {
        if (_disposed || Loop) return;

        //A seek may have come in between, then nothing has rendered yet
        lock (_rustBackendLock) { _ranOut = _rustTrack is { RenderedFrames: > 0 }; }
        _isEndOfStream = true;
        _pausedAtEnd = false;
        State = AudioState.EndOfStream;
    }

    /// <summary>
    /// Pushes gain, tempo, pitch and loop onto the backing track. Call under _rustBackendLock.
    /// </summary>
    private void _applyControlStateToTrack()
    {
        if (_rustTrack is null) return;

        _rustTrack.Gain = Volume;
        _rustTrack.Pan = Pan;
        //Stretch stage pinned on so the first tempo change lands on a warm FIFO, no click
        _rustTrack.SetStretchAlwaysOn(true);
        _rustTrack.Tempo = _nativeTempo;
        _rustTrack.PitchSemitones = _pitchShift;

        SyncRustLoop();
    }

    /// <summary>
    /// Hands Loop to the native decoder, every control tick comes by here.
    /// </summary>
    internal void SyncRustLoop()
    {
        lock (_rustBackendLock)
        {
            if (_rustFileTrack is null) return;

            _rustFileTrack.Loop = Loop;
            if (Loop) _looped = true;
        }
    }

    /// <summary>
    /// Builds a standalone backend for transport calls when none exists. A custom decoder
    /// source has nothing to open natively, so nothing is built for it.
    /// </summary>
    private void _ensureRustBackendForTransport()
    {
        lock (_rustBackendLock)
        {
            if (_rustTrack is not null || _rustBackendAttached) return;
        }

        if(_media is not null || (!string.IsNullOrEmpty(_filePath) && File.Exists(_filePath))) EnsureStandaloneRustBackend();
    }

    /// <summary>
    /// Native Play, makes sure a backend exists then starts the track.
    /// </summary>
    private void _rustNativePlay()
    {
        _ensureRustBackendForTransport();
        if (_ranOut) _replayEnded?.Invoke();
        _pausedAtEnd = false;
        _isEndOfStream = false;

        lock (_rustBackendLock)
        {
            _applyControlStateToTrack();
            _rustTrack?.Play();
        }

        base.Play();
    }

    /// <summary>
    /// Native Pause.
    /// </summary>
    private void _rustNativePause()
    {
        lock (_rustBackendLock) { _rustTrack?.Pause(); }
        _pausedAtEnd = State == AudioState.EndOfStream;
        base.Pause();
    }

    /// <summary>
    /// Native Stop.
    /// </summary>
    private void _rustNativeStop()
    {
        lock (_rustBackendLock) { _rustTrack?.Stop(); }
        base.Stop();
    }

    /// <summary>
    /// Seeks the native decoder and track, records the content and project bases so
    /// Position and the master clock stay coherent at any tempo. Content time in.
    /// </summary>
    /// <param name="positionInSeconds"></param>
    /// <returns></returns>
    private bool _rustNativeSeek(double positionInSeconds)
    {
        lock (_rustBackendLock)
        {
            _ranOut = false;
            _looped = Loop;
            _rustPositionBaseSeconds = positionInSeconds;
            float _tempoNow = _tempo <= 0f ? 1f : _tempo;
            _rustProjectBaseSeconds = positionInSeconds / _tempoNow;
            _rustFileTrack?.Seek(TimeSpan.FromSeconds(positionInSeconds));
            _rustTrack?.Seek(TimeSpan.FromSeconds(positionInSeconds));
        }

        return true;
    }

    /// <summary>
    /// Content position in seconds, seek base plus the track's tempo aware content time. Never
    /// folded by a loop, the jumps and the network sync need it to run on.
    /// </summary>
    private double _rustNativePosition
    {
        get
        {
            lock (_rustBackendLock)
            {
                return _rustPositionBaseSeconds + (_rustTrack?.ContentPosition.TotalSeconds ?? 0.0);
            }
        }
    }

    /// <summary>
    /// The same folded into the file, by the length the native side measured on the last round.
    /// </summary>
    private double _loopPosition
    {
        get
        {
            double _round = RustFileTrack?.RoundSeconds ?? 0.0;
            if (_round <= 0.0) _round = Duration;

            return Math.Min(_rustNativePosition % _round, Duration);
        }
    }

    /// <summary>
    /// Project (wall clock) position, this feeds the shared MasterClock so a stretched
    /// track does not run the clock at content rate.
    /// </summary>
    internal double RustNativeRealPosition
    {
        get
        {
            lock (_rustBackendLock)
            {
                return _rustProjectBaseSeconds + (_rustTrack?.Position.TotalSeconds ?? 0.0);
            }
        }
    }

    /// <summary>
    /// What the native track really runs at: our tempo times the clock's network trim.
    /// </summary>
    private float _nativeTempo => _tempo * (_masterClock?.TempoTrim ?? 1f);

    /// <summary>
    /// From the mixer's control tick: keeps the network follower's trim on the native track.
    /// The track setter skips an unchanged value, so an idle tick costs no native call.
    /// </summary>
    internal void ApplyRustNativeSync()
    {
        if (!_rustNative) return;

        lock (_rustBackendLock)
        {
            if (_rustTrack is not null) _rustTrack.Tempo = _nativeTempo;
        }
    }

    /// <summary>
    /// Tears down the backend, only the owned standalone session is disposed.
    /// </summary>
    private void _disposeRustBackend()
    {
        lock (_rustBackendLock)
        {
            _rebindFinishedHandler(null);

            if (!_rustBackendAttached) _ownedRustSession?.Dispose();

            _ownedRustSession = null;
            _rustFileTrack = null;
            _rustTrack = null;
        }
    }
}
