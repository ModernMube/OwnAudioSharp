using FluentAssertions;
using Ownaudio.Core;
using OwnaudioNET.Core;
using OwnaudioNET.Engine;
using OwnaudioNET.Mixing;
using OwnaudioNET.Sources;
using Xunit;

namespace Ownaudio.OwnaudioNET.Tests.Mixing;

/// <summary>
/// The two times of the API: a source's Position is content time, where it is in its own audio,
/// the master clock is project time and only ever runs on. They part at a loop and at any tempo
/// but 1. Needs a real render, so a device, with the bus muted.
/// </summary>
[Collection("RustNativeChain")]
public sealed class AudioMixerPositionTests : IDisposable
{
    private const int SampleRate = 48000;
    private const double Round = 0.5;

    private readonly AudioConfig _config = new AudioConfig { SampleRate = SampleRate, Channels = 2, BufferSize = 512 };
    private readonly List<string> _wavs = new List<string>();
    private readonly bool? _priorOverride;

    public AudioMixerPositionTests()
    {
        _priorOverride = RustNativeChain.Override;
        RustNativeChain.Override = true;
    }

    public void Dispose()
    {
        RustNativeChain.Override = _priorOverride;
        foreach (string wav in _wavs) File.Delete(wav);
    }

    private static float[] _tone(double seconds)
    {
        var _samples = new float[(int)(SampleRate * seconds) * 2];
        Array.Fill(_samples, 0.25f);
        return _samples;
    }

    private FileSource _file(double seconds)
    {
        string _path = Path.Combine(Path.GetTempPath(), $"ownaudio_position_{Guid.NewGuid():N}.wav");
        _wavs.Add(_path);
        using (var writer = new WaveFileWriter(_path, _config)) writer.WriteSamples(_tone(seconds));
        return new FileSource(_path);
    }

    private GroupSource _group(double seconds)
    {
        using FileSource _clip = _file(seconds);
        var _source = new GroupSource(SampleRate, 2);
        _source.AddClip(_clip.FilePath, 0.0);
        return _source;
    }

    private SampleSource _sample(double seconds) => new SampleSource(_tone(seconds), _config);

    private AudioMixer _muted(IAudioEngine engine) => new AudioMixer(engine, 512) { MasterVolume = 0f };

    [DeviceFact]
    public void ALoop_TakesPositionBackToZero()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource source in new BaseAudioSource[] { _file(Round), _sample(Round) })
        {
            string _kind = source.GetType().Name;
            using var mixer = _muted(engine);
            source.Loop = true;
            mixer.AddSource(source);
            mixer.Start();

            var _seen = new List<double>();
            for (int i = 0; i < 130; i++) { _seen.Add(source.Position); Thread.Sleep(10); }

            _seen.Should().OnlyContain(p => p >= 0.0 && p < Round, _kind);
            _seen.Zip(_seen.Skip(1)).Count(x => x.Second < x.First).Should().BeGreaterThanOrEqualTo(2, $"{_kind} went round twice");
        }
    }

    /// <summary>
    /// The native counter is rounds ahead by then, the last round still has to read right.
    /// </summary>
    [DeviceFact]
    public void LoopTurnedOffLater_TheLastRoundEndsAtTheEnd()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource source in new BaseAudioSource[] { _file(Round), _sample(Round) })
        {
            string _kind = source.GetType().Name;
            using var mixer = _muted(engine);
            source.Loop = true;
            mixer.AddSource(source);
            mixer.Start();
            SpinWait.SpinUntil(() => source.Position > 0.3, 3000).Should().BeTrue(_kind);
            SpinWait.SpinUntil(() => source.Position is > 0.05 and < 0.2, 3000).Should().BeTrue(_kind);

            source.Loop = false;
            Thread.Sleep(100);
            source.Position.Should().BeInRange(0.1, 0.45, _kind);

            SpinWait.SpinUntil(() => source.State == AudioState.EndOfStream, 3000).Should().BeTrue(_kind);
            source.Position.Should().Be(source.Duration, _kind);
        }
    }

    /// <summary>
    /// The song goes on while the file goes round, and SetTempoSynced must not seek it back.
    /// </summary>
    [DeviceFact]
    public void TheMasterClock_RunsOnThroughALoop()
    {
        using var engine = DeviceTest.StartEngine(_config);
        using var mixer = _muted(engine);
        using var source = _file(Round);
        source.Loop = true;
        mixer.AddSource(source);
        mixer.Start();

        SpinWait.SpinUntil(() => mixer.MasterClock.CurrentTimestamp > 1.1, 5000).Should().BeTrue("the loop doesn't hold it");
        source.SetTempoSynced(1.1f);
        Thread.Sleep(100);

        mixer.MasterClock.CurrentTimestamp.Should().BeGreaterThan(1.1);
    }

    [DeviceFact]
    public void ASampleAtAnotherTempo_TellsTheSamePlaceAsAFile()
    {
        using var engine = DeviceTest.StartEngine(_config);
        using var mixer = _muted(engine);
        using var file = _file(5.0);
        using var sample = _sample(5.0);
        file.Tempo = sample.Tempo = 1.2f;
        mixer.AddSource(file);
        mixer.AddSource(sample);
        mixer.Start();

        SpinWait.SpinUntil(() => mixer.MasterClock.CurrentTimestamp > 1.5, 5000).Should().BeTrue();

        sample.Position.Should().BeApproximately(file.Position, 0.05);
        sample.Position.Should().BeGreaterThan(mixer.MasterClock.CurrentTimestamp * 1.1, "content runs ahead of the clock");
    }

    /// <summary>
    /// A loop whose start lies before the last seek: the clock goes back with the tracks, and
    /// one that joins afterwards lands where the others are.
    /// </summary>
    [DeviceFact]
    public void AnArmedJump_BackBehindTheLastSeek_TakesTheMasterClockWithIt()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource source in new BaseAudioSource[] { _file(6.0), _group(6.0) })
        {
            string _kind = source.GetType().Name;
            using var mixer = _muted(engine);
            using var late = _file(6.0);
            bool _jumped = false;
            mixer.JumpTaken += (_, e) => _jumped = !e.Late;

            mixer.AddSource(source);
            mixer.Start();
            mixer.Seek(3.0);
            mixer.ArmJump(3.6, 0.5).Should().BeTrue(_kind);
            SpinWait.SpinUntil(() => Volatile.Read(ref _jumped), 5000).Should().BeTrue(_kind);
            Thread.Sleep(200);

            double _clock = mixer.MasterClock.CurrentTimestamp;
            _clock.Should().BeInRange(0.5, 1.5, _kind);
            Thread.Sleep(300);
            mixer.MasterClock.CurrentTimestamp.Should().BeInRange(_clock + 0.15, _clock + 0.6, _kind);

            mixer.AddSource(late);
            Thread.Sleep(300);
            late.Position.Should().BeApproximately(source.Position, 0.1, _kind);
        }
    }
}
