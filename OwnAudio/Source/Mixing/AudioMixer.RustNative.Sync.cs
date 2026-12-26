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
/// The control-rate mirror: volume, pan, loop, the master bus and start offsets.
/// </summary>
public sealed partial class AudioMixer
{
    /// <summary>
    /// One pass of mirroring volume/pan/loop onto every attached track, and pulling the
    /// track's peaks back for metering (the managed OnSamplesRead path that used to feed
    /// them doesn't run here). Goes through the resolvers so an effect-wrapped track isn't
    /// skipped. Public-ish for deterministic tests.
    /// </summary>
    internal void SyncRustControlStateOnce()
    {
        IAudioSource[] _sources = Volatile.Read(ref _rustSourceSnapshot);
        foreach (IAudioSource source in _sources)
        {
            BaseAudioSource? _owner = _resolve<BaseAudioSource>(source);
            if (_owner is not IRustNativeChainSource _backed) continue;

            AudioTrack? _track = _backed.RustTrack;
            if (_track is null) continue;

            _track.Gain = _owner.Volume;
            _track.Pan = _owner.Pan;

            //Only the file and memory tracks loop natively, the other two have nowhere to put it
            switch (_owner)
            {
                case FileSource _fs: _fs.SyncRustLoop(); break;
                case SampleSource _ss: _ss.SyncRustLoop(); break;
            }

            _owner.SetOutputLevels(_owner.State == AudioState.Playing ? _track.Peaks : (0f, 0f));

            try { _owner.TickPosition(); }
            catch (Exception ex) { _logRustApplyError("PositionChanged handler", _owner.Id, ex); }
        }
    }

    /// <summary>
    /// Pushes master volume/pan onto the native master bus and reads its peaks back into
    /// LeftPeak/RightPeak, which the missing MixThread used to compute.
    /// </summary>
    internal void SyncRustMasterOnce()
    {
        MultiTrackSession? _session;
        lock (_rustSessionLock) { _session = _rustSession; }

        if (_session is null)
            return;

        _session.MasterGain = _masterVolume;
        _session.MasterPan = _masterPan;

        (float _left, float _right) = _session.GetMasterPeaks();
        _leftPeak = _left;
        _rightPeak = _right;
    }

    /// <summary>
    /// Applies a source's StartOffset against a project position: content = project - offset.
    /// Non-negative content seeks the decoder there, negative holds the track silent for the
    /// remaining frames. Call under _rustSessionLock.
    /// </summary>
    /// <param name="fs"></param>
    /// <param name="projectPosition">project timeline position in seconds</param>
    /// <param name="preRollFrames">silence on top of whatever the offset asks, a count-in's</param>
    private void _applyRustStartOffset(IRustClockedSource fs, double projectPosition, long preRollFrames = 0)
    {
        AudioTrack? _track = fs.RustTrack;
        if (_track is null)
            return;

        double _offset = fs.StartOffset;
        double _local = projectPosition - _offset;

        if (_local >= 0.0)
        {
            //Seek target is wall-clock but the decoder speaks content time, so scale by tempo
            float _tempo = fs.Tempo <= 0f ? 1f : fs.Tempo;
            fs.Seek(Math.Clamp(_local * _tempo, 0.0, fs.Duration));
            _track.SetStartDelayFrames(preRollFrames);
        }
        else
        {
            fs.Seek(0.0);
            _track.SetStartDelayFrames((long)Math.Round(-_local * _config.SampleRate) + preRollFrames);
        }

        _rustAppliedStartOffsets[fs.Id] = _offset;
    }

    /// <summary>
    /// A resume leaves a track that is in the song already where the pause caught it. The clock
    /// can't tell its content once the tempo has changed, it still counts the time played at the
    /// old one. Not before its offset is up: the silence left is the clock's to say.
    /// </summary>
    private bool _keepsItsPlace(IRustClockedSource fs, double projectPosition)
        => _resuming && projectPosition >= fs.StartOffset
            && _rustAppliedStartOffsets.TryGetValue(fs.Id, out double _applied) && _applied == fs.StartOffset;

    /// <summary>
    /// Count-in silence on every file and clip track, before any of them is told to play — a
    /// track already playing would have rendered a block of the song first. The next Start
    /// applies it once more with the offsets and lets it go.
    /// </summary>
    private void _holdForPreRoll(double startPosition, long frames)
    {
        lock (_rustSessionLock)
        {
            _rustPreRollFrames = frames;
            if (frames == 0) return;

            foreach (IAudioSource source in _sources.Values)
            {
                IRustClockedSource? _fs = _resolve<IRustClockedSource>(source);
                if (_fs?.RustTrack is null) continue;

                try { _applyRustStartOffset(_fs, startPosition, frames); }
                catch (Exception ex) { Log.Error($"[Mixer] Track '{_fs.Id}' could not be held for the count-in", ex); }
            }
        }
    }

    /// <summary>
    /// Drops a freshly attached track onto the clock before it is allowed to play. Without it
    /// the track runs from the head of the file until the next tick catches it — 15 ms of the
    /// wrong audio and an audible jump when it lands.
    /// </summary>
    /// <param name="source"></param>
    internal void AlignRustSourceToClock(IAudioSource source)
    {
        if (!_rustNative) return;

        IRustClockedSource? _fs = _resolve<IRustClockedSource>(source);
        if (_fs?.RustTrack is null) return;

        lock (_rustSessionLock)
        {
            try { _applyRustStartOffset(_fs, _masterClock.CurrentTimestamp, _rustPreRollFrames); }
            catch (Exception ex) { Log.Error($"[Mixer] Hot-swapped source '{_fs.Id}' could not be put on the clock", ex); }
        }
    }

    /// <summary>
    /// Puts every track on the clock ahead of a prepared start. Not when one is playing already,
    /// the clock is that one's then.
    /// </summary>
    private void _alignPreparedSources()
    {
        IAudioSource[] _all = _sources.Values.ToArray();

        foreach (IAudioSource source in _all)
            if (_resolve<IRustClockedSource>(source)?.State == AudioState.Playing) return;

        foreach (IAudioSource source in _all) AlignRustSourceToClock(source);
    }

    /// <summary>
    /// Play on a track that has run out. With nothing else left of the song it starts over and the
    /// clock goes with it. Otherwise it only joins when the song has started over ahead of it — a
    /// host resuming all its tracks mustn't set off the short ones that are over. The clock trails
    /// the end by a tick or two, so being short of it proves nothing, half way does.
    /// </summary>
    private void _replayEnded(IRustClockedSource ended)
    {
        if (!_songGoing(ended) && !_masterClock.IsNetworkControlled) _masterClock.SeekTo(0.0);

        double _local = (_masterClock.CurrentTimestamp - ended.StartOffset) * ended.Tempo;
        if (_local < ended.Duration / 2) AlignRustSourceToClock(ended);
    }

    /// <summary>
    /// Is another clocked track playing, or paused in the middle? A stream counts only when the
    /// host paused us after our end: then it resumes a song that goes on over a click or a synth,
    /// otherwise a live one would keep us from ever being played again.
    /// </summary>
    private bool _songGoing(IRustClockedSource besides)
    {
        foreach (IAudioSource source in _sources.Values)
        {
            if (source.State is not (AudioState.Playing or AudioState.Paused)) continue;
            if (besides.PausedAtEnd && _resolve<StreamingSource>(source) is not null) return true;

            IRustClockedSource? _fs = _resolve<IRustClockedSource>(source);
            if (_fs is not null && !ReferenceEquals(_fs, besides)) return true;
        }

        return false;
    }

    /// <summary>
    /// A new offset on a track that is in the song already: it moves by the difference from where
    /// it stands, the clock can't tell its content after a tempo change. The clock itself must not
    /// feel it, so the project position is put right after the seek. Call under _rustSessionLock.
    /// </summary>
    private void _shiftByOffset(IRustClockedSource fs, double applied)
    {
        double _offset = fs.StartOffset;
        float _tempo = fs.Tempo <= 0f ? 1f : fs.Tempo;

        //Over is over, Position would stand at the end and take us back into the song
        double _content = fs.State == AudioState.EndOfStream ? fs.RustNativeContentPosition : fs.Position;
        double _project = fs.RustNativeRealPosition + applied - _offset;
        double _target = _content + (applied - _offset) * _tempo;
        double _silence = Math.Max(0.0, -_target / _tempo);

        fs.Seek(Math.Clamp(_target, 0.0, fs.Duration));
        fs.RebaseRustNativeProject(_project + _silence);
        fs.RustTrack!.SetStartDelayFrames((long)Math.Round(_silence * _config.SampleRate));

        _rustAppliedStartOffsets[fs.Id] = _offset;
    }

    /// <summary>
    /// Realigns any track whose StartOffset changed since it was last applied, so a live
    /// offset edit lands without an explicit seek. Untouched offsets are left alone.
    /// </summary>
    internal void SyncRustStartOffsetsOnce()
    {
        double _project = _masterClock.CurrentTimestamp;

        IAudioSource[] _sources = Volatile.Read(ref _rustSourceSnapshot);
        lock (_rustSessionLock)
        {
            foreach (IAudioSource source in _sources)
            {
                IRustClockedSource? _fs = _resolve<IRustClockedSource>(source);
                if (_fs?.RustTrack is null)
                    continue;

                bool _known = _rustAppliedStartOffsets.TryGetValue(_fs.Id, out double _applied);
                if (_known && _applied == _fs.StartOffset)
                    continue;

                try
                {
                    if (_known && _project >= _applied && _fs.State != AudioState.Stopped) _shiftByOffset(_fs, _applied);
                    else _applyRustStartOffset(_fs, _project);
                }
                catch (Exception ex) { _logRustApplyError("Start offset", _fs.Id, ex); }
            }
        }
    }
}
