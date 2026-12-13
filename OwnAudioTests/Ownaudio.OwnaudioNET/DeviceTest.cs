using Ownaudio.Core;
using OwnaudioNET.Engine;
using AudioEngineFactory = OwnaudioNET.Engine.AudioEngineFactory;

namespace Ownaudio.OwnaudioNET.Tests;

/// <summary>
/// A test that needs a real output device. Without one it shows up as skipped, not as a green
/// test that checked nothing.
/// </summary>
internal sealed class DeviceFactAttribute : FactAttribute
{
    /// <summary>
    /// We try the device once per run, every test asks for the same answer.
    /// </summary>
    private static readonly Lazy<string?> _whyNot = new Lazy<string?>(_probe);

    public DeviceFactAttribute() => Skip = _whyNot.Value;

    /// <summary>
    /// For the ALSA only ones.
    /// </summary>
    public bool LinuxOnly
    {
        get => false;
        set { if (value && !OperatingSystem.IsLinux()) Skip = "Linux only"; }
    }

    private static string? _probe()
    {
        try
        {
            using var _engine = DeviceTest.StartEngine(new AudioConfig { SampleRate = 48000, Channels = 2, BufferSize = 512 });
            return null;
        }
        catch (Exception e) { return $"No usable output device: {e.Message}"; }
    }
}

/// <summary>
/// Opens the device for a <see cref="DeviceFactAttribute"/> test.
/// </summary>
internal static class DeviceTest
{
    /// <summary>
    /// An engine with its own push output already running.
    /// </summary>
    public static RustAudioEngine StartEngine(AudioConfig config)
    {
        var _engine = (RustAudioEngine)AudioEngineFactory.CreateEngine(config);
        int _code = _engine.Start();
        if (_code == 0) return _engine;

        _engine.Dispose();
        throw new InvalidOperationException($"the output doesn't start ({_code})");
    }
}
