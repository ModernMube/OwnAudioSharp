using FluentAssertions;
using Ownaudio.Core;
using OwnaudioNET.Core;
using OwnaudioNET.Engine;
using OwnaudioNET.Mixing;
using OwnaudioNET.Sources;
using Xunit;
using AudioEngineFactory = OwnaudioNET.Engine.AudioEngineFactory;

namespace Ownaudio.OwnaudioNET.Tests.Mixing;

/// <summary>
/// What a source does once it has run out, and what Play, Stop and a seek make of it then. The
/// end only comes from a real render, hence the device. The bus is muted, the levels we look at
/// are the track's own.
/// </summary>
[Collection("RustNativeChain")]
public sealed class AudioMixerReplayTests : IDisposable
{
    private const int SampleRate = 48000;
    private const double Brief = 0.3;

    private readonly AudioConfig _config = new AudioConfig { SampleRate = SampleRate, Channels = 2, BufferSize = 512 };
    private readonly List<string> _wavs = new List<string>();
    private readonly bool? _priorOverride;

    public AudioMixerReplayTests()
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
        string _path = Path.Combine(Path.GetTempPath(), $"ownaudio_replay_{Guid.NewGuid():N}.wav");
        _wavs.Add(_path);
        using (var writer = new WaveFileWriter(_path, _config)) writer.WriteSamples(_tone(seconds));
        return new FileSource(_path);
    }

    private GroupSource _group(double seconds)
    {
        FileSource _clip = _file(seconds);
        _clip.Dispose();

        var group = new GroupSource(SampleRate, 2);
        group.AddClip(_wavs[^1], 0.0);
        return group;
    }

    private SampleSource _sample(double seconds) => new SampleSource(_tone(seconds), _config);

    private StreamingSource _click() => new StreamingSource((buffer, _, _) => buffer.Clear(), _config);

    private IEnumerable<BaseAudioSource> _ofEachKind(double seconds)
    {
        yield return _file(seconds);
        yield return _group(seconds);
        yield return _sample(seconds);
    }

    private AudioMixer _muted(IAudioEngine engine) => new AudioMixer(engine, 512) { MasterVolume = 0f };

    private static void _waitForTheEnd(BaseAudioSource source)
        => SpinWait.SpinUntil(() => source.State == AudioState.EndOfStream, TimeSpan.FromSeconds(5)).Should().BeTrue("it has to run out");

    [DeviceFact]
    public void ASourceThatRanOut_StandsAtItsEnd_AndPlayStartsItOver()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource source in _ofEachKind(Brief))
        {
            string _kind = source.GetType().Name;
            using var mixer = _muted(engine);
            mixer.AddSource(source);
            mixer.Start();
            _waitForTheEnd(source);
            Thread.Sleep(200);

            source.Position.Should().Be(source.Duration, _kind);
            source.IsEndOfStream.Should().BeTrue(_kind);

            source.Play();
            Thread.Sleep(120);

            source.State.Should().Be(AudioState.Playing, _kind);
            source.Position.Should().BeInRange(0.02, 0.25, _kind);
            source.OutputLevels.left.Should().BeGreaterThan(0f, _kind);

            _waitForTheEnd(source);
        }
    }

    /// <summary>
    /// A host pausing and resuming everything it has. The short one was over long before that.
    /// </summary>
    [DeviceFact]
    public void ResumingEveryTrack_DoesNotSetOffTheOnesThatAreOver()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource brief in _ofEachKind(Brief))
        {
            string _kind = brief.GetType().Name;
            using var mixer = _muted(engine);
            using var song = _file(5.0);
            mixer.AddSource(brief);
            mixer.AddSource(song);
            mixer.Start();
            _waitForTheEnd(brief);

            brief.Pause();
            song.Pause();
            brief.Play();
            song.Play();
            Thread.Sleep(120);

            brief.OutputLevels.left.Should().Be(0f, _kind);
            brief.Position.Should().Be(brief.Duration, _kind);
            song.Position.Should().BeGreaterThan(Brief, "the song goes on");
        }
    }

    /// <summary>
    /// A click has no length and no clock, but the song still goes on over it. Paused and resumed
    /// with it the recording stays over, and the clock stays where it was.
    /// </summary>
    [DeviceFact]
    public void ResumingOverAClick_DoesNotStartTheRecordingOver()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource brief in new BaseAudioSource[] { _file(Brief), _group(Brief) })
        {
            string _kind = brief.GetType().Name;
            using var mixer = _muted(engine);
            using var click = _click();
            mixer.AddSource(brief);
            mixer.AddSource(click);
            mixer.Start();
            click.Play();
            _waitForTheEnd(brief);
            double _clock = mixer.MasterClock.CurrentTimestamp;

            brief.Pause();
            click.Pause();
            brief.Play();
            click.Play();
            Thread.Sleep(120);

            brief.OutputLevels.left.Should().Be(0f, _kind);
            brief.Position.Should().Be(brief.Duration, _kind);
            mixer.MasterClock.CurrentTimestamp.Should().BeGreaterThanOrEqualTo(_clock, _kind);
        }
    }

    /// <summary>
    /// Without a pause after the end it is no resume: a live synth on the mixer doesn't keep a
    /// recording from being played again.
    /// </summary>
    [DeviceFact]
    public void PlayAfterTheEnd_StartsOver_BesideARunningStream()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource brief in new BaseAudioSource[] { _file(Brief), _group(Brief) })
        {
            string _kind = brief.GetType().Name;
            using var mixer = _muted(engine);
            using var synth = _click();
            mixer.AddSource(brief);
            mixer.AddSource(synth);
            mixer.Start();
            synth.Play();
            _waitForTheEnd(brief);

            brief.Play();
            Thread.Sleep(120);

            brief.Position.Should().BeInRange(0.02, 0.25, _kind);
            brief.OutputLevels.left.Should().BeGreaterThan(0f, _kind);
        }
    }

    /// <summary>
    /// The track is parked at its end there, and stays Playing until the end latch is believed
    /// again. It used to take the clock back to that end meanwhile.
    /// </summary>
    [DeviceFact]
    public void AMixerSeekPastTheEnd_LeavesTheClockThere()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource source in new BaseAudioSource[] { _file(1.0), _group(1.0) })
        {
            string _kind = source.GetType().Name;
            using var mixer = _muted(engine);
            mixer.AddSource(source);
            mixer.Start();
            Thread.Sleep(150);

            mixer.Seek(5.0);
            for (int i = 0; i < 20; i++)
            {
                Thread.Sleep(25);
                mixer.MasterClock.CurrentTimestamp.Should().Be(5.0, _kind);
            }
            source.State.Should().Be(AudioState.EndOfStream, _kind);

            mixer.Seek(0.2);
            Thread.Sleep(120);
            source.State.Should().Be(AudioState.Playing, _kind);
            mixer.MasterClock.CurrentTimestamp.Should().BeInRange(0.21, 0.5, $"{_kind}, back in the song it leads the clock");
        }
    }

    /// <summary>
    /// The native end latch outlives the rewind until something renders, a stopped track used to
    /// fall back into EndOfStream on it and the next Start left the clock behind.
    /// </summary>
    [DeviceFact]
    public void StoppedAfterTheEnd_ItStaysStopped()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource source in _ofEachKind(Brief))
        {
            using var mixer = _muted(engine);
            mixer.AddSource(source);
            mixer.Start();
            _waitForTheEnd(source);

            mixer.Stop();
            Thread.Sleep(100);

            source.State.Should().Be(AudioState.Stopped, source.GetType().Name);
            source.Position.Should().Be(0.0, source.GetType().Name);
        }
    }

    /// <summary>
    /// The same latch while the prefetch is still seeking, about every fifth replay of a file
    /// claimed to be over as soon as it began.
    /// </summary>
    [DeviceFact]
    public void AReplayedFile_IsNotOverStraightAway()
    {
        using var engine = DeviceTest.StartEngine(_config);
        using var mixer = _muted(engine);
        using var source = _file(Brief);
        mixer.AddSource(source);
        mixer.Start();

        for (int i = 0; i < 25; i++)
        {
            _waitForTheEnd(source);
            Thread.Sleep(i);
            source.Seek(0.0);
            source.Play();
            Thread.Sleep(100);
            source.State.Should().Be(AudioState.Playing, $"round {i}");
        }
    }

    /// <summary>
    /// The native track plays on by itself after a seek, only the state stayed at the end and the
    /// clock with it.
    /// </summary>
    [DeviceFact]
    public void AMixerSeekAfterTheEnd_PutsTheTrackBackInTheSong()
    {
        using var engine = DeviceTest.StartEngine(_config);

        foreach (BaseAudioSource source in new BaseAudioSource[] { _file(Brief), _group(Brief) })
        {
            string _kind = source.GetType().Name;
            using var mixer = _muted(engine);
            mixer.AddSource(source);
            mixer.Start();
            _waitForTheEnd(source);

            mixer.Seek(0.0);
            Thread.Sleep(120);

            source.State.Should().Be(AudioState.Playing, _kind);
            source.OutputLevels.left.Should().BeGreaterThan(0f, _kind);
            mixer.MasterClock.CurrentTimestamp.Should().BeInRange(0.02, 0.25, _kind);

            _waitForTheEnd(source);
            mixer.Pause();
            mixer.Seek(0.0);
            mixer.Start();
            source.State.Should().Be(AudioState.Playing, $"{_kind}, the Start brings it back on a paused mixer");
        }
    }

    /// <summary>
    /// A paused song is seeked: the track that was over comes back paused as well, and one that
    /// is over at the new place stays over.
    /// </summary>
    [Fact]
    public void AMixerSeek_RevivesOnlyWhatTheSongNeeds()
    {
        using var engine = AudioEngineFactory.CreateMockEngine(_config);
        using var mixer = new AudioMixer(engine, 512);
        mixer.Start();

        foreach (BaseAudioSource brief in new BaseAudioSource[] { _file(Brief), _group(Brief) })
        {
            string _kind = brief.GetType().Name;
            using var song = _file(5.0);
            mixer.AddSource(song);
            mixer.AddSource(brief);

            brief.MarkEndOfStreamForTests();
            mixer.Seek(1.0);
            brief.State.Should().Be(AudioState.EndOfStream, _kind);

            mixer.Seek(0.0);
            brief.State.Should().Be(AudioState.Playing, _kind);

            brief.MarkEndOfStreamForTests();
            song.Pause();
            mixer.Seek(0.0);
            brief.State.Should().Be(AudioState.Paused, _kind);

            brief.Play();
            brief.MarkEndOfStreamForTests();
            brief.Pause();
            song.Play();
            mixer.Seek(0.0);
            brief.State.Should().Be(AudioState.Paused, $"{_kind}, it was paused after its end");

            mixer.RemoveSource(song.Id);
            mixer.RemoveSource(brief.Id);
        }
    }

    [Fact]
    public void Stop_WorksOnAPausedMixerToo()
    {
        using var engine = AudioEngineFactory.CreateMockEngine(_config);
        using var mixer = new AudioMixer(engine, 512);
        using var source = _file(2.0);
        mixer.AddSource(source);
        mixer.Start();
        source.Play();
        mixer.Seek(1.0);

        mixer.Pause();
        mixer.Stop();

        source.State.Should().Be(AudioState.Stopped);
        source.Position.Should().Be(0.0);
    }
}
