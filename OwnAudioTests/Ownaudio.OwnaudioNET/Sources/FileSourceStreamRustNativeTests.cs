using System;
using System.IO;
using FluentAssertions;
using Ownaudio.Core;
using Ownaudio.Decoders;
using OwnaudioNET.Engine;
using OwnaudioNET.Mixing;
using OwnaudioNET.Sources;
using Xunit;
using AudioEngineFactory = OwnaudioNET.Engine.AudioEngineFactory;

namespace Ownaudio.OwnaudioNET.Tests.Sources;

/// <summary>
/// A FileSource built from a Stream has to get a native track just like a path based one.
/// It used to carry a fake "stream_source" path, so AddSource tried to open that and
/// standalone Play stayed silent.
/// </summary>
[Collection("RustNativeChain")]
public sealed class FileSourceStreamRustNativeTests : IDisposable
{
    private const int SampleRate = 48000;
    private const int Channels = 2;

    private readonly bool? _priorOverride;
    private readonly IAudioEngine _engine;

    public FileSourceStreamRustNativeTests()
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
    public void AddSource_StreamSource_GetsNativeTrack()
    {
        using var mixer = new AudioMixer(_engine, 512);
        using var source = new FileSource(_wavStream(SampleRate / 2), AudioFormat.Wav);

        mixer.AddSource(source).Should().BeTrue();

        source.RustTrack.Should().NotBeNull();
        source.RustFileTrack.Should().NotBeNull();
        mixer.RemoveSource(source);
    }

    [Fact]
    public void Play_StandaloneStreamSource_BuildsNativeBackend()
    {
        using var source = new FileSource(_wavStream(SampleRate / 2), AudioFormat.Wav);

        source.Play();

        source.RustTrack.Should().NotBeNull();
        source.Stop();
    }

    /// <summary>
    /// Decoded straight from memory: no path, and nothing lands in the temp dir on the way -
    /// not for the decoder, the native track, nor the data extraction.
    /// </summary>
    [Fact]
    public void StreamSource_NeverTouchesTheDisk()
    {
        int _before = _spills();
        using var mixer = new AudioMixer(_engine, 512);

        using (var source = new FileSource(_wavStream(SampleRate / 4)))
        {
            source.FilePath.Should().BeNull();
            mixer.AddSource(source);
            source.GetFloatAudioData(TimeSpan.Zero).Should().NotBeEmpty();
            _spills().Should().Be(_before);
            mixer.RemoveSource(source);
        }

        _spills().Should().Be(_before);
    }

    [Fact]
    public void StreamSource_ExtractsTheWholeSignal()
    {
        using var source = new FileSource(_wavStream(SampleRate / 2));

        float[] _all = source.GetFloatAudioData(TimeSpan.Zero);

        (_all.Length / Channels).Should().BeCloseTo(SampleRate / 2, 64);
        _all.Should().Contain(s => s != 0f);
    }

    /// <summary>
    /// A custom decoder has nothing the engine could open - that's a clear refusal, not a
    /// "file not found" about a made up path.
    /// </summary>
    [Fact]
    public void CustomDecoderSource_IsRefusedByANativeMixer()
    {
        using var mixer = new AudioMixer(_engine, 512);
        using var source = new FileSource(new Characterization.DeterministicSignalDecoder(Channels, SampleRate, SampleRate));

        Action act = () => mixer.AddSource(source);

        act.Should().Throw<InvalidOperationException>().WithMessage("*custom decoder*");
        mixer.SourceCount.Should().Be(0);
    }

    private static int _spills() => Directory.GetFiles(Path.GetTempPath(), "ownaudio_stream_*").Length;

    [Fact]
    public void Ctor_WithoutFormat_SniffsItAndDisposesTheStream()
    {
        using var mixer = new AudioMixer(_engine, 512);
        var _wav = _wavStream(SampleRate / 2);

        using var source = new FileSource(_wav);

        _wav.CanRead.Should().BeFalse();
        source.Duration.Should().BeApproximately(0.5, 0.01);
        mixer.AddSource(source).Should().BeTrue();
        source.RustFileTrack.Should().NotBeNull();
        mixer.RemoveSource(source);
    }

    [Fact]
    public void Ctor_LeaveOpen_KeepsTheStream()
    {
        using var _wav = _wavStream(SampleRate / 2);

        using var source = new FileSource(_wav, leaveOpen: true);

        _wav.CanRead.Should().BeTrue();
    }

    /// <summary>
    /// The format hint overload never owned the stream, it still doesn't.
    /// </summary>
    [Fact]
    public void Ctor_WithFormat_LeavesTheStreamOpen()
    {
        using var _wav = _wavStream(SampleRate / 2);

        using var source = new FileSource(_wav, AudioFormat.Wav);

        _wav.CanRead.Should().BeTrue();
    }

    /// <summary>
    /// Android asset streams may not seek; it's read once to the end, so it doesn't have to.
    /// </summary>
    [Fact]
    public void NonSeekableStream_Plays()
    {
        using var mixer = new AudioMixer(_engine, 512);
        using var source = new FileSource(new ForwardOnlyStream(_wavStream(SampleRate / 2)));

        source.Duration.Should().BeApproximately(0.5, 0.01);
        mixer.AddSource(source).Should().BeTrue();
        source.RustFileTrack.Should().NotBeNull();
        mixer.RemoveSource(source);
    }

    [Fact]
    public void Disposed_StreamGetsDisposedEvenWhenItWontDecode()
    {
        var _junk = new MemoryStream(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 });

        Action act = () => new FileSource(_junk);

        act.Should().Throw<Exception>();
        _junk.CanRead.Should().BeFalse();
    }

    /// <summary>
    /// Read only, no seeking, like some platform asset streams.
    /// </summary>
    private sealed class ForwardOnlyStream : Stream
    {
        private readonly Stream _inner;

        public ForwardOnlyStream(Stream inner) { _inner = inner; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) _inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>
    /// Builds a 16-bit PCM wav in memory, frames long.
    /// </summary>
    private static MemoryStream _wavStream(int frames)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        int dataLen = frames * Channels * 2;

        w.Write("RIFF"u8);
        w.Write(36 + dataLen);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((ushort)1);
        w.Write((ushort)Channels);
        w.Write(SampleRate);
        w.Write(SampleRate * Channels * 2);
        w.Write((ushort)(Channels * 2));
        w.Write((ushort)16);
        w.Write("data"u8);
        w.Write(dataLen);

        for (int i = 0; i < frames; i++)
        {
            short _value = (short)((i % 1000) * 30);
            for (int c = 0; c < Channels; c++) w.Write(_value);
        }

        w.Flush();
        ms.Position = 0;
        return ms;
    }
}
