using FluentAssertions;
using Ownaudio.Core;
using OwnaudioNET.Engine;
using OwnaudioNET.Mixing;
using OwnaudioNET.Sources;
using Xunit;
using AudioEngineFactory = OwnaudioNET.Engine.AudioEngineFactory;

namespace Ownaudio.OwnaudioNET.Tests.Sources;

/// <summary>
/// Who moves a StreamingSource: without a mixer whatever ReadSamples took, in one the native
/// track. The generator writes its own frame index, so a skipped block shows up as a number.
/// Mock engine, the native track never moves here.
/// </summary>
[Collection("RustNativeChain")]
public sealed class StreamingSourcePositionTests : IDisposable
{
    private const int SampleRate = 48000;
    private const int Frames = 4800;

    private readonly bool? _priorOverride;
    private readonly AudioConfig _config = new AudioConfig { SampleRate = SampleRate, Channels = 1, BufferSize = 512 };
    private readonly float[] _buffer = new float[Frames];
    private readonly StreamingSource _source;
    private long _firstRendered = -1;

    public StreamingSourcePositionTests()
    {
        _priorOverride = RustNativeChain.Override;
        RustNativeChain.Override = true;
        _source = new StreamingSource(_renderIndex, _config);
    }

    public void Dispose()
    {
        _source.Dispose();
        RustNativeChain.Override = _priorOverride;
    }

    private void _renderIndex(Span<float> buffer, int frames, long position)
    {
        Interlocked.CompareExchange(ref _firstRendered, position, -1);
        for (int i = 0; i < frames; i++) buffer[i] = position + i;
    }

    /// <summary>
    /// The pump used to render its look-ahead into a track nobody plays, so the first read
    /// started 120 ms in. The sleep gives it the time to do that.
    /// </summary>
    [Fact]
    public void WithoutAMixer_ItFollowsReadSamples()
    {
        _source.Play();
        Thread.Sleep(50);
        _source.Position.Should().Be(0.0);

        _source.ReadSamples(_buffer, Frames);
        _buffer[0].Should().Be(0f);
        _source.Position.Should().BeApproximately(0.1, 1e-9);

        _source.Seek(0.5).Should().BeTrue();
        _source.Position.Should().Be(0.5);

        _source.ReadSamples(_buffer, Frames);
        _buffer[0].Should().Be(24000f);
        _source.Position.Should().BeApproximately(0.6, 1e-9);

        _source.Stop();
        _source.Position.Should().Be(0.0);
    }

    /// <summary>
    /// Playing before AddSource is fine, the mixer gets the audio from the very first frame.
    /// </summary>
    [Fact]
    public void PlayedBeforeAddSource_TheMixerGetsTheStart()
    {
        using var engine = AudioEngineFactory.CreateMockEngine(_config);
        using var mixer = new AudioMixer(engine, 512);

        _source.Play();
        Thread.Sleep(50);
        Interlocked.Exchange(ref _firstRendered, -1);
        mixer.AddSource(_source);

        SpinWait.SpinUntil(() => Interlocked.Read(ref _firstRendered) >= 0, TimeSpan.FromSeconds(5));
        Interlocked.Read(ref _firstRendered).Should().Be(0);
        _source.Position.Should().Be(0.0, "the look-ahead is queued, not heard");
    }

    /// <summary>
    /// The generator doesn't start over when a mixer takes it, so the position can't either.
    /// </summary>
    [Fact]
    public void AMixerGoesOnFromWhatWasRead()
    {
        using var engine = AudioEngineFactory.CreateMockEngine(_config);
        using var mixer = new AudioMixer(engine, 512);

        _source.Play();
        _source.ReadSamples(_buffer, Frames);
        Interlocked.Exchange(ref _firstRendered, -1);
        mixer.AddSource(_source);

        SpinWait.SpinUntil(() => Interlocked.Read(ref _firstRendered) >= 0, TimeSpan.FromSeconds(5));
        Interlocked.Read(ref _firstRendered).Should().Be(Frames);
        _source.Position.Should().BeApproximately(0.1, 1e-9);

        mixer.RemoveSource(_source.Id);
        _source.Position.Should().Be(0.0);
    }
}
