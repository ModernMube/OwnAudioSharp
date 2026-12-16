using System;
using System.Runtime.InteropServices;

namespace Ownaudio.Native.RustAudio.Interop;

/// <summary>
/// P/Invokes for the offline SoundTouch stretcher. 0 = ok, error code otherwise.
/// </summary>
internal static unsafe partial class OwnAudioNative
{
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_stretch_create(
        uint channels,
        uint sampleRate,
        out IntPtr outStretch);

    /// <summary>
    /// Tempo for what gets pushed from here on, 1.0 = untouched.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_stretch_set_tempo(IntPtr stretch, double tempo);

    /// <summary>
    /// Pushes interleaved frames.
    /// </summary>
    /// <param name="stretch"></param>
    /// <param name="samples"></param>
    /// <param name="frames">frames, not samples</param>
    /// <param name="sampleCount">f32 elements actually there</param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_stretch_put(
        IntPtr stretch,
        ref float samples,
        nuint frames,
        nuint sampleCount);

    /// <summary>
    /// Pulls ready frames, outFrames = how many landed.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_stretch_receive(
        IntPtr stretch,
        ref float output,
        nuint maxFrames,
        nuint capacity,
        out nuint outFrames);

    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_stretch_flush(IntPtr stretch);

    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial void ownaudio_v1_stretch_destroy(IntPtr stretch);
}
