using System;
using FluentAssertions;
using Ownaudio.Core;
using OwnaudioNET;
using OwnaudioNET.Core;
using OwnaudioNET.Engine;
using OwnaudioNET.Mixing;
using OwnaudioNET.Sources;
using Xunit;
using AudioEngineFactory = OwnaudioNET.Engine.AudioEngineFactory;

namespace Ownaudio.OwnaudioNET.Tests.Mixing;

/// <summary>
/// Tests for the fully-native Rust-native backing of <see cref="SampleSource"/>: the in-memory
/// buffer is served by a native <see cref="Ownaudio.Audio.Tracks.MemoryTrack"/> in the mixer's shared
/// session, so — like <see cref="FileSource"/> — the audio path is entirely native and the managed
/// side is only a controller.
/// </summary>
/// <remarks>
/// The tests use the mock engine and never open a device, so they are hardware-free; they verify the
/// control-plane wiring (track creation, control-state mirroring, teardown). The native serving of
/// the buffer itself is covered by the Rust <c>memory_source</c> unit tests and the FFI smoke tests.
/// </remarks>
[Collection("RustNativeChain")]
public sealed class AudioMixerRustNativeSampleSourceTests : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;
    private const int MixerBufferFrames = 512;

    private readonly bool? _priorOverride;
    private readonly IAudioEngine _engine;
    private readonly AudioConfig _config;

    public AudioMixerRustNativeSampleSourceTests()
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

    private SampleSource CreateSampleSource(int frames)
    {
        var samples = new float[frames * Channels];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = 0.5f;
        }

        return new SampleSource(samples, _config);
    }

    [Fact]
    public void AddSampleSource_AttachesNativeMemoryTrack()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        mixer.RustSession.Should().BeNull();

        using var source = CreateSampleSource(SampleRate);
        mixer.AddSource(source).Should().BeTrue();

        mixer.RustSession.Should().NotBeNull();
        mixer.RustSession!.Tracks.Count.Should().Be(1);
        source.RustTrack.Should().NotBeNull();
        source.RustTrack.Should().BeSameAs(mixer.RustSession!.Tracks[0]);
        source.RustMemoryTrack.Should().NotBeNull();
    }

    [Fact]
    public void AddEffectWrappedSampleSource_AttachesTrack()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var source = CreateSampleSource(SampleRate);
        using var wrapped = new SourceWithEffects(source);

        mixer.AddSource(wrapped).Should().BeTrue();

        mixer.RustSession!.Tracks.Count.Should().Be(1);
        source.RustTrack.Should().NotBeNull();
    }

    [Fact]
    public void SyncControlState_MirrorsVolumeAndLoop()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var source = CreateSampleSource(SampleRate);
        source.Volume = 0.5f;
        source.Loop = true;
        mixer.AddSource(source);

        mixer.SyncRustControlStateOnce();

        source.RustTrack!.Gain.Should().BeApproximately(0.5f, 0.0001f);
        source.RustMemoryTrack!.Loop.Should().BeTrue();
    }

    /// <summary>
    /// The switch reaches the native track whichever side of the attach it is flipped on; what
    /// the session's *_all calls then do with it is the Rust command tests' business.
    /// </summary>
    [Fact]
    public void FollowsTransport_ReachesTheNativeTrack_BeforeOrAfterAttach()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var early = CreateSampleSource(SampleRate);
        using var late = CreateSampleSource(SampleRate);
        early.FollowsTransport = false;

        mixer.AddSource(early);
        mixer.AddSource(late);
        late.FollowsTransport = false;

        early.FollowsTransport.Should().BeFalse();
        late.FollowsTransport.Should().BeFalse();
        new SampleSource(new float[8], _config).FollowsTransport.Should().BeTrue("a source follows by default");

        var act = () => { mixer.RustSession!.PlayAll(); mixer.RustSession.PauseAll(); mixer.RustSession.StopAll(); };
        act.Should().NotThrow();
    }

    /// <summary>
    /// The managed side keeps its hands off too: a free source added to a running mixer, a
    /// prepared start and a mixer stop leave it where it was.
    /// </summary>
    [Fact]
    public void AFreeSource_IsNeitherStartedNorStoppedByTheMixer()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var free = CreateSampleSource(SampleRate);
        using var song = CreateSampleSource(SampleRate);
        free.FollowsTransport = false;

        mixer.Start();
        mixer.AddSource(free);
        mixer.AddSource(song);

        free.State.Should().NotBe(AudioState.Playing, "a running mixer does not start it on the way in");
        song.State.Should().Be(AudioState.Playing);

        mixer.StartPreparedSources(0.0);
        free.State.Should().NotBe(AudioState.Playing, "nor does the transport's start");

        free.Play();
        mixer.Stop();
        free.State.Should().Be(AudioState.Playing, "and the transport's stop leaves it ringing");
        song.State.Should().NotBe(AudioState.Playing);
    }

    [Fact]
    public void RemoveSampleSource_RemovesTrack()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var a = CreateSampleSource(SampleRate);
        using var b = CreateSampleSource(SampleRate);
        mixer.AddSource(a);
        mixer.AddSource(b);
        mixer.RustSession!.Tracks.Count.Should().Be(2);

        mixer.RemoveSource(a).Should().BeTrue();

        mixer.RustSession!.Tracks.Count.Should().Be(1);
        a.RustTrack.Should().BeNull();
        b.RustTrack.Should().NotBeNull();
    }

    [Fact]
    public void SubmitSamples_ReloadsNativeSourceWithoutError()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var source = new SampleSource(SampleRate, _config); // dynamic buffer
        mixer.AddSource(source);

        var newData = new float[SampleRate * Channels];
        Action submit = () => source.SubmitSamples(newData);

        submit.Should().NotThrow();
        mixer.RustSession!.Tracks.Count.Should().Be(1);
    }

    /// <summary>
    /// A stereo source used to open at the bus width, on four outputs it ran at double speed.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public void OnAWideBus_TheSourceKeepsItsOwnWidth(int channels)
    {
        //The mixer takes its width from the global engine, not from the one it is handed
        OwnaudioNet.Shutdown();
        OwnaudioNet.Initialize(new AudioConfig { SampleRate = SampleRate, Channels = 4, BufferSize = MixerBufferFrames }, useMockEngine: true);

        try
        {
            using var mixer = AudioMixer.Create(OwnaudioNet.Engine!);
            mixer.Config.Channels.Should().Be(4);

            var config = new AudioConfig { SampleRate = SampleRate, Channels = channels, BufferSize = MixerBufferFrames };
            using var source = new SampleSource(new float[SampleRate * channels], config) { AllowDynamicUpdate = true };
            mixer.AddSource(source);

            source.RustMemoryTrack!.Channels.Should().Be(channels);

            source.SubmitSamples(new float[2 * SampleRate * channels]);
            source.RustMemoryTrack!.Channels.Should().Be(channels, "a new buffer comes in the source's config too");
        }
        finally { OwnaudioNet.Shutdown(); }
    }

    [Fact]
    public void AMonoSource_GoesToTheFrontPair_UntilItIsRouted()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var mono = new SampleSource(new float[SampleRate], new AudioConfig { SampleRate = SampleRate, Channels = 1 });
        using var stereo = CreateSampleSource(SampleRate);

        mixer.WantedRoute(mono)!.SourceForChannel.Should().Equal(0, 0);
        mixer.WantedRoute(stereo).Should().BeNull();

        mono.OutputRoute = new OutputRoute(new[] { -1, 0 });
        mixer.WantedRoute(mono)!.SourceForChannel.Should().Equal(-1, 0);
    }

    [Fact]
    public void RoutedSampleSource_SyncTickAppliesWithoutError()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var source = CreateSampleSource(SampleRate);
        source.RouteToChannels(1, 0);
        mixer.AddSource(source);

        Action tick = () => mixer.SyncRustChannelMapsOnce();

        tick.Should().NotThrow();
        mixer.RustSession!.Tracks.Count.Should().Be(1);
    }

    [Fact]
    public void ClearSources_RemovesAllTracks()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        mixer.AddSource(CreateSampleSource(SampleRate));
        mixer.AddSource(CreateSampleSource(SampleRate));

        mixer.ClearSources();

        mixer.RustSession!.Tracks.Count.Should().Be(0);
    }

    /// <summary>
    /// Under a mock engine the native track never moves, so a position other than zero could only
    /// come from what was read before the mixer took the source over.
    /// </summary>
    [Fact]
    public void Position_IsTheNativeTracks_OnceInAMixer()
    {
        using var mixer = new AudioMixer(_engine, MixerBufferFrames);
        using var source = CreateSampleSource(SampleRate);
        source.Play();
        source.ReadSamples(new float[4800], 2400);
        source.Position.Should().BeGreaterThan(0.0);

        mixer.AddSource(source);
        source.Position.Should().Be(0.0);

        source.Seek(0.5).Should().BeTrue();
        source.Position.Should().Be(0.5);

        mixer.RemoveSource(source.Id);
        source.Position.Should().Be(0.0);
    }
}
