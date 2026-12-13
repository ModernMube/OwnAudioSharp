using System;
using System.Threading;
using Ownaudio.Native.RustAudio.Interop;
using Ownaudio.Safe.Exceptions;
using Ownaudio.Safe.Handles;

namespace Ownaudio.Audio.Tracks;

/// <summary>
/// File-backed track where the whole audio path stays native: a Rust prefetch thread
/// owns the decoder and feeds the track, no managed pump anywhere. Looping and EOS are
/// handled down there too; we only toggle Loop, ask for a Seek and watch for the end.
/// </summary>
public sealed class FileTrack : IDisposable
{
    #region Fields

    /// <summary>
    /// How often we poke the finished latch. It's a single native flag read, no audio.
    /// </summary>
    private const int FinishPollMilliseconds = 15;

    private readonly AudioTrack _track;
    private readonly FileSourceHandle _sourceHandle;
    private readonly float _sampleRate;
    private readonly object _sync = new();

    private Timer? _finishPoll;
    private bool _loop;
    private bool _completedRaised;

    /// <summary>
    /// A seek went out. The native end latch only clears once audio flows from the new place, so
    /// on a stopped track, or with the prefetch still on its way, it tells the end we have left.
    /// </summary>
    private bool _latchStale;

    /// <summary>
    /// Rendered that much since the seek and still at the end: it was a seek to the end.
    /// </summary>
    private const double StaleLatchSeconds = 0.25;

    /// <summary>
    /// The native lib is older than the round length.
    /// </summary>
    private bool _noRoundFrames;

    private bool _disposed;

    #endregion

    #region Construction

    /// <summary>
    /// Wraps a native file source already opened on the track. sampleRate is only used
    /// to turn seek times into frames.
    /// </summary>
    internal FileTrack(AudioTrack track, FileSourceHandle sourceHandle, float sampleRate)
    {
        _track = track;
        _sourceHandle = sourceHandle;
        _sampleRate = sampleRate;

        _finishPoll = new Timer(_pollFinished, null, FinishPollMilliseconds, FinishPollMilliseconds);
    }

    #endregion

    #region Events

    /// <summary>
    /// Fires once on end-of-stream, on a timer thread. Not raised for a looping source
    /// and not on Dispose.
    /// </summary>
    public event EventHandler<TrackFeedCompletedEventArgs>? Completed;

    #endregion

    #region Propertyes

    /// <summary>
    /// The track we render into.
    /// </summary>
    public AudioTrack Track => _track;

    /// <summary>
    /// Loop playback: on EOS the native decoder rewinds and keeps feeding seamlessly.
    /// Skipped when unchanged, the sync tick assigns this every tick.
    /// </summary>
    public bool Loop
    {
        get { lock (_sync) { return _loop; } }
        set
        {
            lock (_sync)
            {
                if (value == _loop) { return; }
                _loop = value;
                if (_disposed) { return; }

                int code = OwnAudioNative.ownaudio_v1_file_source_set_loop(
                    _sourceHandle.DangerousGetHandle(),
                    (byte)(value ? 1 : 0));
                ErrorCodeMapper.ThrowIfError(code, nameof(Loop));
            }
        }
    }

    /// <summary>
    /// True when the source hit EOS without looping. Clears once audio flows again
    /// after a Seek.
    /// </summary>
    public bool IsFinished
    {
        get
        {
            lock (_sync)
            {
                if (_disposed) { return false; }

                int code = OwnAudioNative.ownaudio_v1_file_source_is_finished(
                    _sourceHandle.DangerousGetHandle(),
                    out byte finished);
                ErrorCodeMapper.ThrowIfError(code, nameof(IsFinished));
                return finished != 0;
            }
        }
    }

    /// <summary>
    /// Exact length of one round of the loop in seconds, 0 until the first is over. The duration
    /// is whole milliseconds, a position folded with that drifts.
    /// </summary>
    public double RoundSeconds
    {
        get
        {
            lock (_sync)
            {
                if (_disposed || _noRoundFrames) { return 0.0; }

                try
                {
                    int code = OwnAudioNative.ownaudio_v1_file_source_get_round_frames(
                        _sourceHandle.DangerousGetHandle(),
                        out ulong frames);
                    ErrorCodeMapper.ThrowIfError(code, nameof(RoundSeconds));
                    return frames / (double)_sampleRate;
                }
                catch (EntryPointNotFoundException)
                {
                    _noRoundFrames = true;
                    return 0.0;
                }
            }
        }
    }

    #endregion

    #region Seeking

    /// <summary>
    /// Asks the native decoder to reposition. Non-blocking — the prefetch thread does it
    /// on its next round. This only moves the decoder; reset the track's rendered
    /// position separately with <see cref="AudioTrack.Seek"/>.
    /// </summary>
    /// <param name="position"></param>
    /// <summary>
    /// When the cursor reaches at, the file goes on from to — inside the block, by swapping to a
    /// second stream of it prefetched at to. That one is opened on the first call (it may block on
    /// the file) and seeked on every one, so arm well ahead: a jump whose moment comes before it
    /// is ready does not happen and shows in JumpMissed.
    /// </summary>
    public void ArmJump(ulong id, TimeSpan at, TimeSpan to)
    {
        ulong atFrame = (ulong)Math.Round(Math.Max(0.0, at.TotalSeconds) * _sampleRate);
        ulong toFrame = (ulong)Math.Round(Math.Max(0.0, to.TotalSeconds) * _sampleRate);

        lock (_sync)
        {
            if (_disposed) { return; }

            int code = OwnAudioNative.ownaudio_v1_file_source_arm_jump(_sourceHandle.DangerousGetHandle(), id, atFrame, toFrame);
            ErrorCodeMapper.ThrowIfError(code, nameof(ArmJump));
        }
    }

    /// <summary>
    /// When the cursor reaches at, the file fades out over a few milliseconds and stays silent
    /// until the next seek. Takes the armed jump's place and shows in JumpState the same way.
    /// </summary>
    public void ArmStop(ulong id, TimeSpan at)
    {
        ulong atFrame = (ulong)Math.Round(Math.Max(0.0, at.TotalSeconds) * _sampleRate);

        lock (_sync)
        {
            if (_disposed) { return; }

            int code = OwnAudioNative.ownaudio_v1_file_source_arm_jump(_sourceHandle.DangerousGetHandle(), id, atFrame, ulong.MaxValue);
            ErrorCodeMapper.ThrowIfError(code, nameof(ArmStop));
        }
    }

    public void DisarmJump()
    {
        lock (_sync)
        {
            if (_disposed) { return; }

            int code = OwnAudioNative.ownaudio_v1_file_source_disarm_jump(_sourceHandle.DangerousGetHandle());
            ErrorCodeMapper.ThrowIfError(code, nameof(DisarmJump));
        }
    }

    /// <summary>
    /// The last jump carried out and the last one missed, 0 for none.
    /// </summary>
    public (ulong Taken, ulong Missed) JumpState
    {
        get
        {
            lock (_sync)
            {
                if (_disposed) { return (0, 0); }

                int code = OwnAudioNative.ownaudio_v1_file_source_jump_state(_sourceHandle.DangerousGetHandle(), out ulong taken, out ulong missed);
                ErrorCodeMapper.ThrowIfError(code, nameof(JumpState));
                return (taken, missed);
            }
        }
    }

    public void Seek(TimeSpan position)
    {
        double seconds = Math.Max(0.0, position.TotalSeconds);
        ulong frame = (ulong)Math.Round(seconds * _sampleRate);

        lock (_sync)
        {
            if (_disposed) { return; }

            int code = OwnAudioNative.ownaudio_v1_file_source_seek(_sourceHandle.DangerousGetHandle(), frame);
            ErrorCodeMapper.ThrowIfError(code, nameof(Seek));
            _latchStale = true;

            //The poll stopped itself when it last fired, so a seek after EOS has to wind it back up
            _completedRaised = false;
            _finishPoll?.Change(FinishPollMilliseconds, FinishPollMilliseconds);
        }
    }

    #endregion

    #region Finished polling

    private void _pollFinished(object? state)
    {
        TrackFeedCompletedEventArgs? args = null;

        lock (_sync)
        {
            if (_disposed || _completedRaised || _loop) { return; }

            int code = OwnAudioNative.ownaudio_v1_file_source_is_finished(
                _sourceHandle.DangerousGetHandle(),
                out byte finished);
            if (code != 0) { return; }
            if (finished == 0) { _latchStale = false; return; }
            if (_latchStale && _track.RenderedFrames < StaleLatchSeconds * _sampleRate) { return; }

            _latchStale = false;
            _completedRaised = true;
            args = new TrackFeedCompletedEventArgs(TrackFeedEndReason.EndOfStream, null);

            _finishPoll?.Change(Timeout.Infinite, Timeout.Infinite);
        }

        Completed?.Invoke(this, args!);
    }

    #endregion

    #region IDisposable

    /// <summary>
    /// Stops the poll timer and releases the native control handle. The track stays,
    /// it belongs to the session.
    /// </summary>
    public void Dispose()
    {
        Timer? timer;
        lock (_sync)
        {
            if (_disposed) { return; }

            _disposed = true;
            timer = _finishPoll;
            _finishPoll = null;
        }

        timer?.Dispose();
        _sourceHandle.Dispose();
    }

    #endregion
}
