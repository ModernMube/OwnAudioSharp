using System;
using System.Collections.Generic;
using System.Threading;
using FluentAssertions;
using Ownaudio.Core;
using OwnaudioNET.Engine;
using OwnaudioNET.Mixing;
using Xunit;
using AudioEngineFactory = OwnaudioNET.Engine.AudioEngineFactory;

namespace Ownaudio.OwnaudioNET.Tests.Mixing;

/// <summary>
/// The mixer opens its output next to the engine's, and only makes the engine let go first when
/// the device won't take two. Passes silently without a device, unless OWNAUDIO_EXCLUSIVE_DEVICE
/// is set: CI does that on a card that really serves a single stream.
/// </summary>
[Collection("RustNativeChain")]
public sealed class AudioMixerSharedOutputTests : IDisposable
{
    private static readonly AudioConfig Config = new() { SampleRate = 48000, Channels = 2, BufferSize = 512 };
    private static readonly bool _exclusive = Environment.GetEnvironmentVariable("OWNAUDIO_EXCLUSIVE_DEVICE") == "1";

    private readonly bool? _priorOverride = RustNativeChain.Override;

    //Whether the engine still held the device, once per try
    private readonly List<bool> _tries = new List<bool>();

    public AudioMixerSharedOutputTests() => RustNativeChain.Override = true;

    public void Dispose() => RustNativeChain.Override = _priorOverride;

    [Fact]
    public void SharedDevice_OpensNextToTheEngine()
    {
        if (_exclusive || _startedEngine() is not { } _engine) return;
        using (_engine)
        {
            using var mixer = _mixer(_engine);
            mixer.Start();
            mixer.PlayOneShot(new float[9600]);

            _tries[0].Should().BeTrue("the engine keeps the device until ours is open");
            _engine.HoldsOutput.Should().BeFalse();
        }
    }

    [Fact]
    public void BusyDevice_IsTriedAgain_OnceTheEngineLetGo()
    {
        if (_startedEngine() is not { } _engine) return;
        using (_engine)
        {
            using var mixer = _mixer(_engine, failing: () => _engine.HoldsOutput);
            mixer.Start();
            mixer.PlayOneShot(new float[9600]);

            _tries.Should().Equal(true, false);
            _playsToTheEnd(mixer);
        }
    }

    [Fact]
    public void NoOutputAtAll_ThrowsAndTheEngineGetsItsOwnBack()
    {
        if (_startedEngine() is not { } _engine) return;
        using (_engine)
        {
            using var mixer = _mixer(_engine, failing: () => true);
            mixer.Start();

            Action _play = () => mixer.PlayOneShot(new float[9600]);
            _play.Should().Throw<InvalidOperationException>().WithMessage("busy");

            _engine.HoldsOutput.Should().BeTrue();
            _engine.TrySend(new float[256]).Should().Be(256);
        }
    }

    [Fact]
    public void ExclusiveDevice_FallsBackForReal()
    {
        if (!_exclusive) return;

        using RustAudioEngine? _engine = _startedEngine();
        _engine.Should().NotBeNull("OWNAUDIO_EXCLUSIVE_DEVICE promises a card");

        using var mixer = _mixer(_engine!);
        mixer.Start();
        mixer.PlayOneShot(new float[9600]);

        _tries.Should().Equal(true, false);
        _playsToTheEnd(mixer);
    }

    /// <summary>
    /// Notes every try, and refuses the ones failing says so to.
    /// </summary>
    private AudioMixer _mixer(RustAudioEngine engine, Func<bool>? failing = null)
    {
        var _new = new AudioMixer(engine, 512);
        _new.BeforeSessionOpen = () =>
        {
            _tries.Add(engine.HoldsOutput);
            if (failing?.Invoke() == true) throw new InvalidOperationException("busy");
        };
        return _new;
    }

    private static void _playsToTheEnd(AudioMixer mixer) =>
        SpinWait.SpinUntil(() => mixer.ActiveOneShots == 0, 5000).Should().BeTrue("the one-shot runs out on a live output");

    private static RustAudioEngine? _startedEngine()
    {
        if (!AudioEngineFactory.IsNativeEngineAvailable()) return null;

        try
        {
            if (AudioEngineFactory.CreateEngine(Config) is not RustAudioEngine _engine) return null;
            if (_engine.Start() == 0) return _engine;
            _engine.Dispose();
        }
        catch { }

        return null;
    }
}
