using System;
using Ownaudio.Native.RustAudio.Interop;

namespace Ownaudio.Safe.Handles;

/// <summary>
/// Encoded bytes in native memory (ownaudio_v1_media_create). Releasing only drops this
/// handle's share, decoders and tracks opened from it hold their own.
/// </summary>
public sealed class MediaHandle : NativePtrHandle
{
    /// <inheritdoc/>
    protected override void Destroy(IntPtr ptr) => OwnAudioNative.ownaudio_v1_media_destroy(ptr);
}
