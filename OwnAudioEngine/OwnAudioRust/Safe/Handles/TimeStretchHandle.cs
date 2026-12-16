using System;
using Ownaudio.Native.RustAudio.Interop;

namespace Ownaudio.Safe.Handles;

/// <summary>
/// Stretcher pointer from ownaudio_v1_stretch_create.
/// </summary>
public sealed class TimeStretchHandle : NativePtrHandle
{
    /// <inheritdoc/>
    protected override void Destroy(IntPtr ptr) => OwnAudioNative.ownaudio_v1_stretch_destroy(ptr);
}
