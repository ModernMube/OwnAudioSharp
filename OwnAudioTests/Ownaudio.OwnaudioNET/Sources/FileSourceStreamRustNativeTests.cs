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
    /// The spilled copy goes with the source, nothing is left in the temp dir.
    /// </summary>
    [Fact]
    public void Dispose_StreamSource_DeletesSpilledFile()
    {
        var source = new FileSource(_wavStream(SampleRate / 4), AudioFormat.Wav);
        source.Play();

        string _spill = source.FilePath!;
        File.Exists(_spill).Should().BeTrue();

        source.Dispose();

        File.Exists(_spill).Should().BeFalse();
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
