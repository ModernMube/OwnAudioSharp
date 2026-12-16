using System;
using System.Runtime.InteropServices;
using Ownaudio.Native.RustAudio.Interop;
using Ownaudio.Safe.Handles;

namespace Ownaudio.Safe;

/// <summary>
/// Offline time-stretch, the same SoundTouch the tracks play through. Runs on the caller thread:
/// push frames in, pull them out, change Tempo between pushes as often as needed, Flush at the end.
/// The tempo change reaches the output only after the pipeline's latency, so whoever needs exact
/// lengths counts the frames coming out.
/// </summary>
public sealed class TimeStretch : IDisposable
{
    private readonly TimeStretchHandle _handle;
    private readonly int _channels;
    private double _tempo = 1.0;
    private bool _disposed;

    public TimeStretch(int channels, int sampleRate)
    {
        _channels = Math.Max(1, channels);

        int code = OwnAudioNative.ownaudio_v1_stretch_create((uint)_channels, (uint)sampleRate, out IntPtr rawHandle);
        if (code != 0 || rawHandle == IntPtr.Zero)
            throw new InvalidOperationException($"Failed to create the native stretcher (code {code}).");

        _handle = new TimeStretchHandle();
        Marshal.InitHandle(_handle, rawHandle);
    }

    public int Channels => _channels;

    /// <summary>
    /// 1.0 = untouched, 1.25 = 25% faster, so shorter. Has to be above 0.
    /// </summary>
    public double Tempo
    {
        get => _tempo;
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!(value > 0) || double.IsInfinity(value)) throw new ArgumentOutOfRangeException(nameof(value));

            OwnAudioNative.ownaudio_v1_stretch_set_tempo(_handle.DangerousGetHandle(), value);
            _tempo = value;
        }
    }

    /// <summary>
    /// Pushes interleaved frames, the span needs frames * Channels elements.
    /// </summary>
    public void Put(ReadOnlySpan<float> samples, int frames)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (frames <= 0 || samples.IsEmpty) return;

        OwnAudioNative.ownaudio_v1_stretch_put(
            _handle.DangerousGetHandle(),
            ref MemoryMarshal.GetReference(samples),
            (nuint)frames,
            (nuint)samples.Length);
    }

    /// <summary>
    /// Fills output with whatever is ready.
    /// </summary>
    /// <returns>Frames written, 0 when nothing is ready yet.</returns>
    public int Receive(Span<float> output)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (output.Length < _channels) return 0;

        OwnAudioNative.ownaudio_v1_stretch_receive(
            _handle.DangerousGetHandle(),
            ref MemoryMarshal.GetReference(output),
            (nuint)(output.Length / _channels),
            (nuint)output.Length,
            out nuint frames);
        return (int)frames;
    }

    /// <summary>
    /// No more input; the tail comes out on the next Receive calls.
    /// </summary>
    public void Flush()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        OwnAudioNative.ownaudio_v1_stretch_flush(_handle.DangerousGetHandle());
    }

    public void Dispose()
    {
        if (_disposed) return;

        _disposed = true;
        _handle.Dispose();
    }
}
