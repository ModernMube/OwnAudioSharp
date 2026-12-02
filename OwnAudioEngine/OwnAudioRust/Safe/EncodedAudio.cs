using System;
using System.Runtime.InteropServices;
using Ownaudio.Native.RustAudio.Interop;
using Ownaudio.Safe.Exceptions;
using Ownaudio.Safe.Handles;

namespace Ownaudio.Safe;

/// <summary>
/// An encoded audio file (wav, mp3, flac, ogg, m4a, aiff...) kept in native memory, so it
/// can be decoded or played without ever touching the disk. The bytes are copied in once;
/// every decoder and file track opened from it shares them and keeps them alive on its own,
/// so disposing this early is fine.
/// </summary>
public sealed class EncodedAudio : IDisposable
{
    private readonly MediaHandle _handle;

    /// <summary>
    /// Copies data in. The format comes from the content, extensionHint ("mp3") only helps.
    /// Bad content is only noticed when something gets opened from it.
    /// </summary>
    public EncodedAudio(ReadOnlySpan<byte> data, string? extensionHint = null)
    {
        if (data.IsEmpty) throw new ArgumentException("Encoded audio can't be empty.", nameof(data));

        int code = OwnAudioNative.ownaudio_v1_media_create(
            ref MemoryMarshal.GetReference(data), (nuint)data.Length, extensionHint, out IntPtr raw);
        ErrorCodeMapper.ThrowIfError(code, nameof(EncodedAudio));

        _handle = new MediaHandle();
        Marshal.InitHandle(_handle, raw);
        Length = data.Length;
    }

    /// <summary>
    /// Size of the encoded data in bytes.
    /// </summary>
    public int Length { get; }

    internal IntPtr NativeHandle
    {
        get
        {
            ObjectDisposedException.ThrowIf(_handle.IsClosed, this);
            return _handle.DangerousGetHandle();
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _handle.Dispose();
}
