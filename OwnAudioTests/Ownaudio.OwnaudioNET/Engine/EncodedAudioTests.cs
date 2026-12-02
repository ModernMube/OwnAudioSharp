using System;
using System.IO;
using System.Threading;
using FluentAssertions;
using Ownaudio.Audio.Tracks;
using Ownaudio.Safe;
using Xunit;

namespace Ownaudio.OwnaudioNET.Tests.Engine;

/// <summary>
/// Encoded bytes in native memory: what's opened from them keeps its own share, so the
/// EncodedAudio can go right away.
/// </summary>
public sealed class EncodedAudioTests
{
    private const int SampleRate = 48000;

    [Fact]
    public void Decoder_ReadsOnAfterTheMediaIsDisposed()
    {
        StreamingAudioDecoder _decoder;
        using (var media = new EncodedAudio(_wav(SampleRate / 4), "wav"))
            _decoder = new StreamingAudioDecoder(media);

        using (_decoder)
        {
            _decoder.StreamInfo.Channels.Should().Be(2);
            _decoder.StreamInfo.SampleRate.Should().Be(SampleRate);

            var _buf = new float[2048];
            int _got = 0;
            for (int i = 0; i < 500 && _got == 0; i++)
            {
                _got = _decoder.Read(_buf);
                if (_got == 0) Thread.Sleep(2);
            }
            _got.Should().BeGreaterThan(0);
        }
    }

    [Fact]
    public void FileTrack_OpensFromMedia_AndOutlivesIt()
    {
        using var session = new MultiTrackSession(SampleRate, 2);

        FileTrack _track;
        using (var media = new EncodedAudio(_wav(SampleRate / 4)))
            _track = session.AddFileTrack(media);

        session.Tracks.Count.Should().Be(1);
        _track.Loop = true;
        _track.Loop.Should().BeTrue();
    }

    [Fact]
    public void Junk_FailsWhenOpened_NotWhenStored()
    {
        using var media = new EncodedAudio(new byte[256]);

        Action act = () => new StreamingAudioDecoder(media).Dispose();

        act.Should().Throw<Exception>();
    }

    [Fact]
    public void Disposed_MediaRefusesToOpen()
    {
        var media = new EncodedAudio(_wav(1000));
        media.Dispose();

        Action act = () => new StreamingAudioDecoder(media);

        act.Should().Throw<ObjectDisposedException>();
    }

    private static byte[] _wav(int frames)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        int dataLen = frames * 4;

        w.Write("RIFF"u8);
        w.Write(36 + dataLen);
        w.Write("WAVEfmt "u8);
        w.Write(16);
        w.Write((ushort)1);
        w.Write((ushort)2);
        w.Write(SampleRate);
        w.Write(SampleRate * 4);
        w.Write((ushort)4);
        w.Write((ushort)16);
        w.Write("data"u8);
        w.Write(dataLen);
        for (int i = 0; i < frames * 2; i++) w.Write((short)((i % 500) * 40));

        w.Flush();
        return ms.ToArray();
    }
}
