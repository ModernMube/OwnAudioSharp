using System;
using System.IO;
using System.Threading;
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
/// Fire and forget: PlayOneShot hands the source to the mixer, which drops and disposes it
/// once it ended or got stopped. The native EOS needs a real render, so the native tests end
/// a shot by stopping it, the managed one lets the mix thread run it out.
/// </summary>
[Collection("RustNativeChain")]
public sealed class AudioMixerOneShotTests : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;

    private readonly bool? _priorOverride;
    private readonly IAudioEngine _engine;

    public AudioMixerOneShotTests()
    {
        _priorOverride = RustNativeChain.Override;
        RustNativeChain.Override = true;

        _engine = AudioEngineFactory.CreateMockEngine(
            new AudioConfig { SampleRate = SampleRate, Channels = Channels, BufferSize = 512 });
    }

    public void Dispose()
    {
        RustNativeChain.Override = _priorOverride;
        _engine.Dispose();
    }

    [Fact]
    public void PlayOneShot_OnStoppedMixer_Throws()
    {
        using var mixer = new AudioMixer(_engine, 512);

        Action act = () => mixer.PlayOneShot(_tone(SampleRate / 10));

        act.Should().Throw<InvalidOperationException>();
        mixer.SourceCount.Should().Be(0);
    }

    [Fact]
    public void PlayOneShot_AddsAPlayingTransportFreeSource()
    {
        using var mixer = new AudioMixer(_engine, 512);
        mixer.Start();

        Guid _id = mixer.PlayOneShot(_tone(SampleRate / 10), volume: 0.5f);

        var _shot = mixer.GetSources().Should().ContainSingle().Which.Should().BeOfType<SampleSource>().Subject;
        _shot.Id.Should().Be(_id);
        _shot.FollowsTransport.Should().BeFalse();
        _shot.Volume.Should().BeApproximately(0.5f, 0.0001f);
        _shot.State.Should().Be(AudioState.Playing);
        _shot.RustTrack.Should().NotBeNull();
        mixer.ActiveOneShots.Should().Be(1);

        mixer.Stop();
    }

    [Fact]
    public void StoppedOneShot_IsRemovedAndDisposed()
    {
        using var mixer = new AudioMixer(_engine, 512);
        mixer.Start();
        mixer.PlayOneShot(_tone(SampleRate));
        var _shot = (SampleSource)mixer.GetSources()[0];

        _shot.Stop();

        SpinWait.SpinUntil(() => mixer.SourceCount == 0, 2000).Should().BeTrue();
        mixer.ActiveOneShots.Should().Be(0);
        SpinWait.SpinUntil(() => mixer.RustSession!.Tracks.Count == 0, 2000).Should().BeTrue("the pool takes the track off after the source");
        SpinWait.SpinUntil(() => _isDisposed(_shot), 2000).Should().BeTrue();

        mixer.Stop();
    }

    [Fact]
    public void RemoveSource_OnAOneShot_DisposesIt()
    {
        using var mixer = new AudioMixer(_engine, 512);
        mixer.Start();
        Guid _id = mixer.PlayOneShot(_tone(SampleRate));
        var _shot = (SampleSource)mixer.GetSources()[0];

        mixer.RemoveSource(_id).Should().BeTrue();

        SpinWait.SpinUntil(() => _isDisposed(_shot), 2000).Should().BeTrue();
        mixer.ActiveOneShots.Should().Be(0);

        mixer.Stop();
    }

    [Fact]
    public void ClearSources_DisposesPendingOneShots()
    {
        using var mixer = new AudioMixer(_engine, 512);
        mixer.Start();
        mixer.PlayOneShot(_tone(SampleRate));
        mixer.PlayOneShot(_tone(SampleRate));
        var _shots = mixer.GetSources();

        mixer.ClearSources();

        mixer.ActiveOneShots.Should().Be(0);
        foreach (var _shot in _shots) _isDisposed(_shot).Should().BeTrue();

        mixer.Stop();
    }

    /// <summary>
    /// The stream gets decoded to the mixer's format: 44.1k mono in, 48k stereo out.
    /// </summary>
    [Fact]
    public void LoadSamples_FromStream_ConvertsToTheMixerFormat()
    {
        using var mixer = new AudioMixer(_engine, 512);
        using var _wav = _wavStream(sampleRate: 44100, channels: 1, frames: 44100);

        float[] _samples = mixer.LoadSamples(_wav);

        (_samples.Length / Channels).Should().BeCloseTo(SampleRate, 2000);
        _samples.Should().Contain(s => s != 0f);
    }

    [Fact]
    public void PlayOneShot_FromStream_TakesTheStreamOver()
    {
        using var mixer = new AudioMixer(_engine, 512);
        mixer.Start();
        var _wav = _wavStream(SampleRate, Channels, SampleRate / 10);

        mixer.PlayOneShot(_wav);

        mixer.ActiveOneShots.Should().Be(1);
        _wav.CanRead.Should().BeFalse();

        mixer.Stop();
    }

    [Fact]
    public void PlayOneShot_FromStream_LeaveOpen_KeepsIt()
    {
        using var mixer = new AudioMixer(_engine, 512);
        mixer.Start();
        using var _wav = _wavStream(SampleRate, Channels, SampleRate / 10);

        mixer.PlayOneShot(_wav, leaveOpen: true);

        _wav.CanRead.Should().BeTrue();

        mixer.Stop();
    }

    /// <summary>
    /// Real device, real native EOS: the shot runs out by itself and the mixer cleans it up.
    /// Plays 50 ms of silence. No device, no test - returns early like the other smoke tests.
    /// </summary>
    [Fact]
    public void OnADevice_OneShotEndsByItself_AndIsReleased()
    {
        if (!AudioEngineFactory.IsNativeEngineAvailable()) return;

        var config = new AudioConfig { SampleRate = SampleRate, Channels = Channels, BufferSize = 512, EnableOutput = true, EnableInput = false };

        IAudioEngine engine;
        try { engine = AudioEngineFactory.CreateEngine(config); }
        catch { return; }

        try
        {
            using var mixer = new AudioMixer(engine, 512);
            mixer.Start();

            mixer.PlayOneShot(new float[SampleRate / 20 * Channels]);

            SpinWait.SpinUntil(() => mixer.SourceCount == 0, 3000).Should().BeTrue();
            mixer.ActiveOneShots.Should().Be(0);

            mixer.Stop();
        }
        finally
        {
            engine.Dispose();
        }
    }

    private static bool _isDisposed(object source)
    {
        try { ((SampleSource)source).Seek(0); }
        catch (ObjectDisposedException) { return true; }
        return false;
    }

    private static float[] _tone(int frames)
    {
        var _samples = new float[frames * Channels];
        for (int i = 0; i < _samples.Length; i++) _samples[i] = 0.25f;
        return _samples;
    }

    /// <summary>
    /// 16-bit PCM wav in memory.
    /// </summary>
    private static MemoryStream _wavStream(int sampleRate, int channels, int frames)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        int dataLen = frames * channels * 2;

        w.Write("RIFF"u8);
        w.Write(36 + dataLen);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((ushort)1);
        w.Write((ushort)channels);
        w.Write(sampleRate);
        w.Write(sampleRate * channels * 2);
        w.Write((ushort)(channels * 2));
        w.Write((ushort)16);
        w.Write("data"u8);
        w.Write(dataLen);

        for (int i = 0; i < frames * channels; i++) w.Write((short)((i % 1000) * 30));

        w.Flush();
        ms.Position = 0;
        return ms;
    }
}
