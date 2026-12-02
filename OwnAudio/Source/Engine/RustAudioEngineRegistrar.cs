using System.Runtime.CompilerServices;
using Ownaudio.Core;

namespace OwnaudioNET.Engine;

/// <summary>
/// Wires the Rust engine and the Symphonia decoder into the core factories at module load, so the low level
/// factories hand back the native stuff with no setup code. Same trick the old PortAudio/MiniAudio layer did.
/// </summary>
internal static class RustAudioEngineRegistrar
{
    /// <summary>
    /// Runs on assembly load and registers both creators.
    /// </summary>
    [ModuleInitializer]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Usage",
        "CA2255:The 'ModuleInitializer' attribute should not be used in libraries",
        Justification = "Deliberate: auto-registers the Rust engine and decoder into the core " +
            "factories on assembly load so consumers of the low-level factories need no setup code.")]
    internal static void Register()
    {
        Ownaudio.Core.AudioEngineFactory.Register(() => new RustAudioEngine());
        Ownaudio.Decoders.AudioDecoderFactory.RegisterNativeDecoder(
            (path, sampleRate, channels) => new RustNativeDecoder(path, sampleRate, channels));
        Ownaudio.Decoders.AudioDecoderFactory.RegisterNativeMemoryDecoder(_openFromMemory);
    }

    /// <summary>
    /// Bytes into native memory, decoder on top that owns them. Media goes if the open fails.
    /// </summary>
    private static Ownaudio.Decoders.IAudioDecoder _openFromMemory(ReadOnlySpan<byte> data, string? hint, int sampleRate, int channels)
    {
        var _media = new Ownaudio.Safe.EncodedAudio(data, hint);
        try { return new RustNativeDecoder(_media, sampleRate, channels, ownsMedia: true); }
        catch
        {
            _media.Dispose();
            throw;
        }
    }
}
