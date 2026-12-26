using FluentAssertions;
using Ownaudio.Core;
using OwnaudioNET.Engine;
using OwnaudioNET.Interfaces;
using OwnaudioNET.Mixing;
using OwnaudioNET.Monitoring;
using OwnaudioNET.Sources;
using Xunit;
using AudioEngineFactory = OwnaudioNET.Engine.AudioEngineFactory;

namespace Ownaudio.OwnaudioNET.Tests.Mixing;

/// <summary>
/// Where a source starts on the mixer. The audio is a ramp from the first frame to the last, so
/// the device tests read off the tap which second of it we hear. Position alone won't do, it
/// used to claim the right spot over the wrong audio. The bus is muted, the tap sits ahead of it.
/// </summary>
[Collection("RustNativeChain")]
public sealed class AudioMixerStartPositionTests : IDisposable
{
    private const int SampleRate = 48000;
    private const int Seconds = 3;

    /// <summary>
    /// 16 bit steps of the ramp are 4.5 frames wide, the rest is slack for the stretch stage.
    /// </summary>
    private const double Tolerance = 0.005;

    private readonly AudioConfig _config = new AudioConfig { SampleRate = SampleRate, Channels = 1, BufferSize = 512 };
    private readonly string _wavPath = Path.Combine(Path.GetTempPath(), $"ownaudio_start_{Guid.NewGuid():N}.wav");
    private readonly float[] _ramp = new float[SampleRate * Seconds];
    private readonly bool? _priorOverride;

    public AudioMixerStartPositionTests()
    {
        _priorOverride = RustNativeChain.Override;
        RustNativeChain.Override = true;

        for (int i = 0; i < _ramp.Length; i++) _ramp[i] = (i + 1) / (float)_ramp.Length;
        _writeRamp();
    }

    public void Dispose()
    {
        RustNativeChain.Override = _priorOverride;
        File.Delete(_wavPath);
    }

    private void _writeRamp()
    {
        int _bytes = _ramp.Length * 2;
        using var w = new BinaryWriter(File.Create(_wavPath));

        w.Write("RIFF"u8); w.Write(36 + _bytes);
        w.Write("WAVEfmt "u8); w.Write(16);
        w.Write((short)1); w.Write((short)1);
        w.Write(SampleRate); w.Write(SampleRate * 2);
        w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(_bytes);
        foreach (float x in _ramp) w.Write((short)(x * 32767f));
    }

    private FileSource _file(double offset = 0.0) => new FileSource(_wavPath) { StartOffset = offset };

    private GroupSource _group(double offset = 0.0)
    {
        var group = new GroupSource(SampleRate, 1) { StartOffset = offset };
        group.AddClip(_wavPath, 0.0);
        return group;
    }

    private AudioMixer _muted(IAudioEngine engine) => new AudioMixer(engine, 512) { MasterVolume = 0f };

    private static EffectTap _tap(AudioMixer mixer, BaseAudioSource source) => mixer.CreateEffectTap(source.Id, SampleRate * 4);

    /// <summary>
    /// The second of the ramp the track came in on. Read a bit after the first sound, the stretch
    /// stage may still be filling up there.
    /// </summary>
    private static double _enteredAt(EffectTap tap)
    {
        Thread.Sleep(300);
        var _pre = new float[SampleRate * 4];
        int _frames = tap.Read(_pre, new float[_pre.Length]);

        int _first = Array.FindIndex(_pre, x => x != 0f) / tap.Channels;
        _pre.Should().Contain(x => x != 0f, "the track has to be heard");
        _frames.Should().BeGreaterThan(_first + 2400);

        return _pre[(_first + 2400) * tap.Channels] * Seconds - 2400 / (double)SampleRate;
    }

    [DeviceFact]
    public void ASampleSourceSeekedBeforeTheAdd_IsHeardFromThere()
    {
        using var engine = DeviceTest.StartEngine(_config);
        using var mixer = _muted(engine);
        using var source = new SampleSource(_ramp, _config);

        source.Seek(1.0);
        mixer.AddSource(source);
        using var tap = _tap(mixer, source);
        mixer.Start();

        _enteredAt(tap).Should().BeApproximately(1.0, Tolerance);
    }

    [DeviceFact]
    public void ATrackAddedOnceTheClockIsAhead_IsHeardFromTheClock()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource source in new BaseAudioSource[] { _file(), _group() })
        {
            using var mixer = _muted(engine);
            mixer.Seek(1.0);
            mixer.AddSource(source);
            using var tap = _tap(mixer, source);
            mixer.Start();

            _enteredAt(tap).Should().BeApproximately(1.0, Tolerance, source.GetType().Name);
        }
    }

    [DeviceFact]
    public void PreparedSources_AreHeardFromTheStartPosition()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource source in new BaseAudioSource[] { _file(), _group() })
        {
            using var mixer = _muted(engine);
            mixer.AddSourcePrepared(source);
            using var tap = _tap(mixer, source);
            mixer.StartPreparedSources(1.0);
            mixer.Start();

            _enteredAt(tap).Should().BeApproximately(1.0, Tolerance, source.GetType().Name);
        }
    }

    /// <summary>
    /// Stop rewinds the sources. With the clock left behind only the offset one jumped ahead.
    /// </summary>
    [DeviceFact]
    public void AfterAStop_ATrackWithAnOffsetStartsFromItsHeadAgain()
    {
        using var engine = DeviceTest.StartEngine(_config);
        using var mixer = _muted(engine);
        var plain = _file();
        var late = _file(offset: 0.1);
        mixer.AddSource(plain);
        mixer.AddSource(late);

        mixer.Start();
        Thread.Sleep(500);
        mixer.Stop();

        using var plainTap = _tap(mixer, plain);
        using var lateTap = _tap(mixer, late);
        mixer.Start();

        _enteredAt(plainTap).Should().BeApproximately(0.0, Tolerance);
        _enteredAt(lateTap).Should().BeApproximately(0.0, Tolerance);
    }

    /// <summary>
    /// The clock keeps the time played at the old tempo, so it is no longer the content over the
    /// new one. The offset tracks were put back by it on every resume, and leapt away.
    /// </summary>
    [DeviceFact]
    public void AfterATempoChange_AResumeGoesOnFromThePause()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (double offset in new[] { 0.0, 0.05, -0.05 })
        foreach (BaseAudioSource source in new BaseAudioSource[] { _file(offset), _group(offset) })
        {
            string _case = $"{source.GetType().Name}, offset {offset}";
            using var mixer = _muted(engine);
            source.Tempo = 0.8f;
            mixer.AddSource(source);
            mixer.Start();
            Thread.Sleep(1000);
            source.Tempo = 1f;
            Thread.Sleep(100);

            mixer.Pause();
            Thread.Sleep(100);
            double _at = source.Position;
            using var tap = _tap(mixer, source);
            mixer.Start();

            _enteredAt(tap).Should().BeApproximately(_at, 0.05, _case);
        }
    }

    /// <summary>
    /// The same with the tempo changed on the paused song, right after a seek.
    /// </summary>
    [DeviceFact]
    public void ATempoChangeOnAPausedSong_LeavesTheTrackWhereItWasSeeked()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource source in new BaseAudioSource[] { _file(0.05), _group(0.05) })
        {
            using var mixer = _muted(engine);
            source.Tempo = 0.8f;
            mixer.AddSource(source);
            mixer.Start();
            Thread.Sleep(200);

            mixer.Pause();
            mixer.Seek(1.5);
            double _at = source.Position;
            source.Tempo = 1f;
            using var tap = _tap(mixer, source);
            mixer.Start();

            _enteredAt(tap).Should().BeApproximately(_at, 0.05, source.GetType().Name);
        }
    }

    /// <summary>
    /// An offset edit moves the track by the difference and nothing else, whatever the tempo was
    /// before. The clock goes on as if nothing had happened.
    /// </summary>
    [DeviceFact]
    public void AnOffsetEditAfterATempoChange_MovesTheTrackByTheDifference()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource moved in new BaseAudioSource[] { _file(0.05), _group(0.05) })
        {
            string _kind = moved.GetType().Name;
            using var mixer = _muted(engine);
            var plain = _file(0.05);
            plain.Tempo = 0.8f;
            moved.Tempo = 0.8f;
            mixer.AddSource(plain);
            mixer.AddSource(moved);
            mixer.Start();
            Thread.Sleep(1000);
            plain.Tempo = 1f;
            moved.Tempo = 1f;
            Thread.Sleep(100);

            double _ahead = mixer.MasterClock.CurrentTimestamp - plain.Position;
            ((IMasterClockSource)moved).StartOffset = 0.15;
            Thread.Sleep(200);

            (plain.Position - moved.Position).Should().BeApproximately(0.1, 0.03, _kind);
            (mixer.MasterClock.CurrentTimestamp - plain.Position).Should().BeApproximately(_ahead, 0.03, $"{_kind}, the clock");

            using var plainTap = _tap(mixer, plain);
            using var movedTap = _tap(mixer, moved);
            (_enteredAt(plainTap) - _enteredAt(movedTap)).Should().BeApproximately(0.1, 0.05, $"{_kind}, as heard");
        }
    }

    /// <summary>
    /// Moved further than it has played, it waits in silence and starts from its head.
    /// </summary>
    [DeviceFact]
    public void AnOffsetEditBeyondWhatHasPlayed_StartsTheTrackLater()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource moved in new BaseAudioSource[] { _file(), _group() })
        {
            string _kind = moved.GetType().Name;
            using var mixer = _muted(engine);
            var plain = _file();
            mixer.AddSource(plain);
            mixer.AddSource(moved);
            mixer.Start();
            Thread.Sleep(300);

            ((IMasterClockSource)moved).StartOffset = 0.8;
            Thread.Sleep(150);
            moved.Position.Should().Be(0.0, _kind);

            SpinWait.SpinUntil(() => moved.Position > 0.1, 3000).Should().BeTrue(_kind);
            (plain.Position - moved.Position).Should().BeApproximately(0.8, 0.05, _kind);
        }
    }

    /// <summary>
    /// A track that comes in late lands beside the ones that are playing, with an offset of its own
    /// too. By the clock alone it was ahead of them.
    /// </summary>
    [DeviceFact]
    public void ATrackAddedAfterATempoChange_ComesInWithTheOthers()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource late in new BaseAudioSource[] { _file(), _group(), _file(0.1) })
        {
            string _kind = late.GetType().Name;
            double _behind = ((IMasterClockSource)late).StartOffset;
            using var mixer = _muted(engine);
            var plain = _file();
            plain.Tempo = 0.8f;
            mixer.AddSource(plain);
            mixer.Start();
            Thread.Sleep(1000);
            plain.Tempo = 1f;
            Thread.Sleep(100);

            double _ahead = mixer.MasterClock.CurrentTimestamp - plain.Position;
            mixer.AddSource(late);
            Thread.Sleep(200);

            (plain.Position - late.Position).Should().BeApproximately(_behind, 0.03, _kind);
            (mixer.MasterClock.CurrentTimestamp - plain.Position).Should().BeApproximately(_ahead, 0.03, $"{_kind}, the clock");

            using var plainTap = _tap(mixer, plain);
            using var lateTap = _tap(mixer, late);
            (_enteredAt(plainTap) - _enteredAt(lateTap)).Should().BeApproximately(_behind, 0.05, $"{_kind}, as heard");
        }
    }

    /// <summary>
    /// Off and straight back on is how a host puts an effect chain on a track. The only one of the
    /// song has nobody else to go by.
    /// </summary>
    [DeviceFact]
    public void TheOnlyTrack_TakenOffAndPutBack_GoesOnWhereItWas()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (bool paused in new[] { false, true })
        foreach (BaseAudioSource source in new BaseAudioSource[] { _file(), _group(), _file(0.05) })
        {
            string _case = $"{source.GetType().Name}, offset {((IMasterClockSource)source).StartOffset}, paused {paused}";
            using var mixer = _muted(engine);
            source.Tempo = 0.8f;
            mixer.AddSource(source);
            mixer.Start();
            Thread.Sleep(1000);
            source.Tempo = 1f;
            Thread.Sleep(100);
            if (paused) { mixer.Pause(); Thread.Sleep(50); }

            double _at = source.Position;
            double _clock = mixer.MasterClock.CurrentTimestamp;
            mixer.RemoveSource(source);
            mixer.AddSource(source);
            using var tap = _tap(mixer, source);
            if (paused) mixer.Start();

            _enteredAt(tap).Should().BeApproximately(_at, 0.06, _case);
            (mixer.MasterClock.CurrentTimestamp - source.Position).Should().BeApproximately(_clock - _at, 0.04, $"{_case}, the clock");
        }
    }

    /// <summary>
    /// Where in the tap the ramp leaps ahead, or falls silent for a stop. In seconds.
    /// </summary>
    private static double _leapsAt(EffectTap tap)
    {
        var _pre = new float[SampleRate * 4];
        int _frames = tap.Read(_pre, new float[_pre.Length]);

        for (int i = 240; i < _frames; i++)
        {
            float _was = _pre[(i - 240) * tap.Channels], _now = _pre[i * tap.Channels];
            if (_was > 0f && (_now < _was * 0.5f || _now > _was + 0.2f)) return i / (double)SampleRate;
        }

        return double.NaN;
    }

    /// <summary>
    /// A jump and a stop are armed in song seconds, and every track has to be there at once. One with
    /// an offset gave it up at the old tempo, it was worked out at the new one.
    /// </summary>
    [DeviceFact]
    public void ArmedAfterATempoChange_TracksWithAnOffsetGoWithTheOthers()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (var (moved, stop, edit) in new (BaseAudioSource, bool, bool)[]
            { (_file(0.5), false, false), (_group(0.5), false, false), (_file(0.5), true, false), (_file(0.5), false, true) })
        {
            string _case = $"{moved.GetType().Name}, stop {stop}, edited {edit}";
            using var mixer = _muted(engine);
            var plain = _file();
            plain.Tempo = 0.8f;
            moved.Tempo = 0.8f;
            mixer.AddSource(plain);
            mixer.AddSource(moved);
            mixer.Start();
            Thread.Sleep(900);
            plain.Tempo = 1f;
            moved.Tempo = 1f;
            if (edit) ((IMasterClockSource)moved).StartOffset = 0.45;
            Thread.Sleep(150);

            using var plainTap = _tap(mixer, plain);
            using var movedTap = _tap(mixer, moved);
            double _at = plain.Position + 0.5;
            (stop ? mixer.ArmStop(_at) : mixer.ArmJump(_at, _at + 1.0)).Should().BeTrue(_case);
            Thread.Sleep(750);

            _leapsAt(movedTap).Should().BeApproximately(_leapsAt(plainTap), 0.03, _case);
        }
    }

    /// <summary>
    /// Paused before its offset is up, a track has the rest of the silence still ahead of it.
    /// </summary>
    [DeviceFact]
    public void PausedInItsOffsetSilence_ATrackWaitsOutTheRest()
    {
        using var engine = DeviceTest.StartEngine(_config);
        using var mixer = _muted(engine);
        var plain = _file();
        var late = _file(offset: 1.0);
        mixer.AddSource(plain);
        mixer.AddSource(late);
        mixer.Start();
        Thread.Sleep(400);
        mixer.Pause();
        Thread.Sleep(100);

        mixer.Start();
        Thread.Sleep(200);
        late.Position.Should().Be(0.0);

        SpinWait.SpinUntil(() => late.Position > 0.1, 3000).Should().BeTrue();
        (plain.Position - late.Position).Should().BeApproximately(1.0, 0.05);
    }

    /// <summary>
    /// A pause in the count-in ends it: the next Start lets every track go at once.
    /// </summary>
    [DeviceFact]
    public void PausedInTheCountIn_AllTracksComeInOnTheResume()
    {
        using var engine = DeviceTest.StartEngine(_config);
        using var mixer = _muted(engine);
        var plain = _file();
        var early = _file(offset: -0.5);
        mixer.AddSourcePrepared(plain);
        mixer.AddSourcePrepared(early);
        mixer.Pause();
        mixer.StartPreparedSources(0.0, TimeSpan.FromSeconds(2));
        mixer.Start();
        Thread.Sleep(300);
        mixer.Pause();
        Thread.Sleep(100);

        mixer.Start();
        Thread.Sleep(400);

        plain.Position.Should().BeGreaterThan(0.1);
        (early.Position - plain.Position).Should().BeApproximately(0.5, 0.05);
    }

    /// <summary>
    /// Old code reads the clock after a Stop to go on from there later, so it has to stay readable.
    /// </summary>
    [Fact]
    public void AfterAStop_TheClockHoldsUntilTheNextStartOrAdd()
    {
        using var engine = AudioEngineFactory.CreateMockEngine(_config);
        using var mixer = new AudioMixer(engine, 512);

        void stopAt2()
        {
            mixer.Start();
            mixer.Seek(2.0);
            mixer.Stop();
            mixer.MasterClock.CurrentTimestamp.Should().Be(2.0);
        }

        stopAt2();
        mixer.Start();
        mixer.MasterClock.CurrentTimestamp.Should().Be(0.0);

        stopAt2();
        var late = _file();
        mixer.AddSource(late);
        late.Position.Should().Be(0.0);

        stopAt2();
        mixer.Seek(mixer.MasterClock.CurrentTimestamp);
        mixer.Start();
        mixer.MasterClock.CurrentTimestamp.Should().Be(2.0, "that one was asked for");
    }

    /// <summary>
    /// Seek, then StartPreparedSources() without a position: it has always gone from the seek.
    /// </summary>
    [Fact]
    public void APreparedStartWithoutAPosition_KeepsTheSeek()
    {
        using var engine = AudioEngineFactory.CreateMockEngine(_config);
        using var mixer = new AudioMixer(engine, 512);
        var file = _file();
        var group = _group();
        mixer.AddSourcePrepared(file);
        mixer.AddSourcePrepared(group);

        mixer.Seek(1.0);
        mixer.StartPreparedSources();

        file.Position.Should().Be(1.0);
        group.Position.Should().Be(1.0);
    }

    /// <summary>
    /// A second on the clock is two in a file at double tempo, and past the end there's nothing
    /// left to play. That one used to start over.
    /// </summary>
    [Fact]
    public void ALateTrack_FollowsTheClockAtItsOwnTempo()
    {
        using var engine = AudioEngineFactory.CreateMockEngine(_config);
        using var mixer = new AudioMixer(engine, 512);
        mixer.Seek(1.0);

        foreach (BaseAudioSource source in new BaseAudioSource[] { _file(), _group() })
        {
            source.Tempo = 1.2f;
            mixer.AddSource(source);
            source.Position.Should().BeApproximately(1.2, 1e-6, source.GetType().Name);
        }

        mixer.Seek(10.0);
        foreach (BaseAudioSource source in new BaseAudioSource[] { _file(), _group() })
        {
            mixer.AddSource(source);
            source.Position.Should().BeApproximately(Seconds, 1e-6, source.GetType().Name);
        }
    }
}
