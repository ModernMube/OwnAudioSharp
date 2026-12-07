using Ownaudio;
using Ownaudio.Core;
using Ownaudio.Decoders;
using Ownaudio.Safe;
using OwnaudioNET.BufferManagement;
using OwnaudioNET.Core;
using OwnaudioNET.Events;
using OwnaudioNET.Interfaces;
using System;
using System.IO;

namespace OwnaudioNET.Sources;

/// <summary>
/// Stream based constructors for FileSource.
/// </summary>
public partial class FileSource
{
    /// <summary>
    /// The encoded bytes a stream source decodes from, null for a file or a custom decoder.
    /// The analysis decoder owns them, the native track opens its own share.
    /// </summary>
    private readonly EncodedAudio? _media;

    #region Stream-Based Constructors

    /// <summary>
    /// Builds a source from any readable stream (an app asset, an embedded resource, a download...),
    /// format sniffed from the content. The stream is copied out right here, so unless
    /// leaveOpen is set it gets disposed before the ctor returns.
    /// </summary>
    public FileSource(
        Stream stream,
        bool leaveOpen = false,
        int bufferSizeInFrames = 8192,
        int targetSampleRate = 48000,
        int targetChannels = 2)
        : this(_createDecoderFromStream(stream, AudioFormat.Unknown, leaveOpen, targetSampleRate, targetChannels), bufferSizeInFrames)
    {
        if (targetChannels == 1) DecodeChannels = 1;
    }

    /// <summary>
    /// Builds a source from a stream with a format hint. The stream is left open.
    /// </summary>
    /// <param name="stream"></param>
    /// <param name="format"></param>
    /// <param name="bufferSizeInFrames"></param>
    /// <param name="targetSampleRate"></param>
    /// <param name="targetChannels"></param>
    public FileSource(
        Stream stream,
        AudioFormat format,
        int bufferSizeInFrames = 8192,
        int targetSampleRate = 48000,
        int targetChannels = 2)
        : this(_createDecoderFromStream(stream, format, true, targetSampleRate, targetChannels), bufferSizeInFrames)
    {
        if (targetChannels == 1) DecodeChannels = 1;
    }

    /// <summary>
    /// Builds a source around a ready decoder, handy for custom decoder implementations.
    /// A native in-memory decoder (what the stream ctors make) lends its bytes to the native
    /// track too; a custom one has nothing the native engine could open.
    /// </summary>
    /// <param name="decoder"></param>
    /// <param name="bufferSizeInFrames"></param>
    public FileSource(IAudioDecoder decoder, int bufferSizeInFrames = 8192)
    {
        if (decoder == null)
            throw new ArgumentNullException(nameof(decoder));

        _bufferSizeInFrames = bufferSizeInFrames;
        _decoder = decoder;
        _streamInfo = _decoder.StreamInfo;
        _media = (decoder as OwnaudioNET.Engine.RustNativeDecoder)?.Media;

        _rustNative = OwnaudioNET.Engine.RustNativeChain.Enabled;

        _config = new AudioConfig
        {
            SampleRate = _streamInfo.SampleRate,
            Channels = _streamInfo.Channels,
            BufferSize = bufferSizeInFrames
        };

        _decodeBuffer = new byte[bufferSizeInFrames * _streamInfo.Channels * sizeof(float)];
        _pendingDecoded = new float[bufferSizeInFrames * _streamInfo.Channels];

        _currentPosition = 0.0;
        _isEndOfStream = false;
    }

    #endregion

    #region Helper Methods

    /// <summary>
    /// Decoder from a stream, only reading is needed - it's read once to the end into memory.
    /// Disposes the stream afterwards unless leaveOpen, even when decoding failed.
    /// </summary>
    private static IAudioDecoder _createDecoderFromStream(Stream stream, AudioFormat format, bool leaveOpen, int targetSampleRate, int targetChannels)
    {
        if (stream == null)
            throw new ArgumentNullException(nameof(stream));

        try
        {
            if(!stream.CanRead)
                throw new ArgumentException("Stream must support reading.", nameof(stream));

            return AudioDecoderFactory.Create(stream, format, targetSampleRate, targetChannels);
        }
        finally
        {
            if (!leaveOpen) stream.Dispose();
        }
    }

    #endregion
}
