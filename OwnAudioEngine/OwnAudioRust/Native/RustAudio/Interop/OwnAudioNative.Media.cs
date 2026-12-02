using System;
using System.Runtime.InteropServices;

namespace Ownaudio.Native.RustAudio.Interop;

/// <summary>
/// P/Invokes for encoded audio held in native memory - decoders and file tracks opened
/// from it need no file on disk.
/// </summary>
internal static unsafe partial class OwnAudioNative
{
    /// <summary>
    /// Copies len bytes into a new media handle. Nothing gets decoded yet.
    /// </summary>
    /// <param name="data"></param>
    /// <param name="len"></param>
    /// <param name="hint">extension like "mp3", or null - the content is sniffed anyway</param>
    /// <param name="outMedia"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ownaudio_v1_media_create(
        ref byte data,
        nuint len,
        string? hint,
        out IntPtr outMedia);

    /// <summary>
    /// Drops the handle's share, whatever was opened from it keeps its own. Zero is fine.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial void ownaudio_v1_media_destroy(IntPtr media);

    /// <summary>
    /// ownaudio_v1_decoder_open, from a media handle instead of a path.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_decoder_open_media(
        IntPtr media,
        uint targetSampleRate,
        uint targetChannels,
        float prefetchSeconds,
        out IntPtr outDecoder);

    /// <summary>
    /// ownaudio_v1_track_open_file, from a media handle instead of a path.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_open_media(
        IntPtr mixer,
        IntPtr track,
        IntPtr media,
        uint targetSampleRate,
        uint targetChannels,
        nuint prefetchFrames,
        out IntPtr outSource);
}
