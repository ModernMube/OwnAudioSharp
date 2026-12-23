using System;
using System.Collections.Generic;
using System.Threading;
using FluentAssertions;
using Ownaudio.Core;
using OwnaudioNET.Core;
using OwnaudioNET.Effects.VST;
using OwnaudioNET.Engine;
using OwnaudioNET.Mixing;
using OwnaudioNET.Sources;
using OwnVST3Host;
using Xunit;
using AudioEngineFactory = OwnaudioNET.Engine.AudioEngineFactory;

namespace Ownaudio.OwnaudioNET.Tests.Mixing;

/// <summary>
/// Covers the source parameters that used to stop at the managed object: tempo/pitch on the
/// non-file sources, pan on a standalone backend, and the PlaybackEnded latch the control tick
/// drives now that sources pick up the native EOS.
/// </summary>
/// <remarks>
/// Mock engine, no device — control plane only. Whether the native track actually stretches is
/// the Rust side's business and is covered there.
/// </remarks>
[Collection("RustNativeChain")]
public sealed class AudioMixerRustNativeParameterWiringTests : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int MixerBufferFrames = 512;

    private readonly bool? _priorOverride;
    private readonly IAudioEngine _engine;
    private readonly AudioConfig _config;

    public AudioMixerRustNativeParameterWiringTests()
    {
        _priorOverride = RustNativeChain.Override;
        RustNativeChain.Override = true;

        _config = new AudioConfig { SampleRate = SampleRate, Channels = Channels, BufferSize = MixerBufferFrames };
        _engine = AudioEngineFactory.CreateMockEngine(_config);
    }

    public void Dispose()
    {
        RustNativeChain.Override = _priorOverride;
        _engine.Dispose();
    }

    private SampleSource _createSampleSource()
    {
        var _samples = new float[SampleRate * Channels];
        for (int i = 0; i < _samples.Length; i++) _samples[i] = 0.25f;

        return new SampleSource(_samples, _config);
    }

    private StreamingSource _createStreamingSource()
    {
        return new StreamingSource((buffer, frames, startFrame) => buffer.Clear(), _config);
    }

    [Fact]
    public void SampleSource_TempoAndPitch_ReachTheNativeTrack()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var source = _createSampleSource();
        mixer.AddSource(source);

        source.Tempo = 1.15f;
        source.PitchShift = -4.0f;

        source.RustTrack!.Tempo.Should().BeApproximately(1.15f, 1e-4f);
        source.RustTrack!.PitchSemitones.Should().BeApproximately(-4.0f, 1e-4f);
    }

    [Fact]
    public void StreamingSource_TempoAndPitch_ReachTheNativeTrack()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var source = _createStreamingSource();
        mixer.AddSource(source);

        source.Tempo = 0.9f;
        source.PitchShift = 7.0f;

        source.RustTrack!.Tempo.Should().BeApproximately(0.9f, 1e-4f);
        source.RustTrack!.PitchSemitones.Should().BeApproximately(7.0f, 1e-4f);
    }

    /// <summary>
    /// Opened at the bus width a narrow stream ran fast and queued way past its look-ahead, and
    /// a wide one got no audio at all.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void StreamingSource_KeepsItsOwnWidth(int channels)
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);

        var config = new AudioConfig { SampleRate = SampleRate, Channels = channels, BufferSize = MixerBufferFrames };
        using var source = new StreamingSource((buffer, frames, startFrame) => buffer.Clear(), config);
        mixer.AddSource(source);

        source.RustTrack!.SourceChannels.Should().Be(channels);
        using (var tap = mixer.CreateEffectTap(source.Id)) tap.Channels.Should().Be(channels);

        int _empty = source.RustTrack!.FreeSampleCount;
        int _target = (int)Math.Round(source.LookAheadSeconds * SampleRate) * channels;
        source.Play();

        SpinWait.SpinUntil(() => _empty - source.RustTrack!.FreeSampleCount >= _target, TimeSpan.FromSeconds(5));
        Thread.Sleep(50);
        (_empty - source.RustTrack!.FreeSampleCount).Should().Be(_target, "that is the look-ahead in its own frames");
    }

    [Fact]
    public void AMonoStream_GoesToTheFrontPair_UntilItIsRouted()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var mono = new StreamingSource((buffer, frames, startFrame) => buffer.Clear(), new AudioConfig { SampleRate = SampleRate, Channels = 1 });
        using var stereo = _createStreamingSource();

        mixer.WantedRoute(mono)!.SourceForChannel.Should().Equal(0, 0);
        mixer.WantedRoute(stereo).Should().BeNull();

        mono.OutputRoute = new OutputRoute(new[] { -1, 0 });
        mixer.WantedRoute(mono)!.SourceForChannel.Should().Equal(-1, 0);
    }

    [Fact]
    public void SampleSource_TempoSetBeforeAttach_LandsOnAttach()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var source = _createSampleSource();
        source.Tempo = 1.2f;

        mixer.AddSource(source);

        source.RustTrack!.Tempo.Should().BeApproximately(1.2f, 1e-4f);
    }

    [Fact]
    public void StandaloneSampleSource_AppliesPan()
    {
        using var source = _createSampleSource();
        source.Pan = -0.6f;

        source.EnsureStandaloneRustBackend();

        source.RustTrack!.Pan.Should().BeApproximately(-0.6f, 1e-4f);
    }

    [Fact]
    public void PlaybackEnded_FiresOnceWhenEveryStoppedSourceIsDone()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var source = _createSampleSource();
        mixer.AddSource(source);

        int _raised = 0;
        mixer.PlaybackEnded += (_, _) => _raised++;

        //Nothing has finished yet, so the tick must stay quiet
        mixer.PollRustPlaybackEndedOnce();
        _raised.Should().Be(0);

        source.MarkEndOfStreamForTests();

        mixer.PollRustPlaybackEndedOnce();
        mixer.PollRustPlaybackEndedOnce();

        _raised.Should().Be(1, "the latch has to hold across ticks");
    }

    [Fact]
    public void PlaybackEnded_RearmsAfterTheSourcePlaysAgain()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var source = _createSampleSource();
        mixer.AddSource(source);

        int _raised = 0;
        mixer.PlaybackEnded += (_, _) => _raised++;

        source.MarkEndOfStreamForTests();
        mixer.PollRustPlaybackEndedOnce();

        source.Play();
        mixer.PollRustPlaybackEndedOnce();

        source.MarkEndOfStreamForTests();
        mixer.PollRustPlaybackEndedOnce();

        _raised.Should().Be(2);
    }

    /// <summary>
    /// The plugin may change its latency on the chain, so it has to go out with every mirror and
    /// not just when the bridge is built. Id 2 is PARAM_LATENCY in vst.rs. No plugin loaded here, hence the 0.
    /// </summary>
    [Fact]
    public void APluginsLatency_IsMirroredNextToEnableAndMix()
    {
        using var wrapper = new ThreadedVst3Wrapper();
        using var effect = new VST3EffectProcessor(wrapper) { Enabled = false, Mix = 0.5f };
        var _sent = new Dictionary<uint, float>();

        RustEffectAdapters.Mirror(effect, (id, value) => _sent[id] = value);

        _sent.Should().Equal(new Dictionary<uint, float> { [0] = 0f, [1] = 0.5f, [2] = 0f });
    }
}
