using FluentAssertions;
using Ownaudio.Core;
using OwnaudioNET.Engine;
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
