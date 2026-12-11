using System;
using System.Threading;
using FluentAssertions;
using Ownaudio.Core;
using OwnaudioNET.Engine;
using OwnaudioNET.Mixing;
using Xunit;
using AudioEngineFactory = OwnaudioNET.Engine.AudioEngineFactory;

namespace Ownaudio.OwnaudioNET.Tests.Mixing;

/// <summary>
/// The output a mixer opens ahead of its first source: Linux only, and whoever needs the device
/// sooner gets it back. Passes silently without a device, like the other device tests.
/// </summary>
[Collection("RustNativeChain")]
public sealed class AudioMixerIdleOutputTests : IDisposable
{
    private static readonly AudioConfig Config = new() { SampleRate = 48000, Channels = 2, BufferSize = 512 };

    private readonly bool? _priorOverride = RustNativeChain.Override;

    public AudioMixerIdleOutputTests() => RustNativeChain.Override = true;

    public void Dispose() => RustNativeChain.Override = _priorOverride;

    [Fact]
    public void EmptyStart_OpensAhead_OnLinuxOnly()
    {
        if (_startedEngine() is not { } _engine) return;
        using (_engine)
        {
            _engine.CanLendOutput.Should().Be(OperatingSystem.IsLinux());

            using var mixer = new AudioMixer(_engine, 512);
            mixer.Start();

            _engine.CanLendOutput.Should().BeFalse();
            mixer.PlayOneShot(new float[9600]);
        }
    }

    [Fact]
    public void Push_TakesTheDeviceBackFromAnIdleMixer()
    {
        if (_startedEngine() is not { } _engine) return;
        using (_engine)
        {
            using var mixer = new AudioMixer(_engine, 512);
            mixer.Start();

            _engine.TrySend(new float[256]).Should().Be(256);
        }
    }

    [Fact]
    public void Push_StillPlays_AfterTheMixerIsGone()
    {
        if (_startedEngine() is not { } _engine) return;
        using (_engine)
        {
            using (var mixer = new AudioMixer(_engine, 512))
            {
                mixer.Start();
                mixer.PlayOneShot(new float[9600]);
                Thread.Sleep(150);
            }

            _engine.TrySend(new float[256]).Should().Be(256);
        }
    }

    [Fact]
    public void AppThatPushes_KeepsItsOutput_WhenAnEmptyMixerStarts()
    {
        if (_startedEngine() is not { } _engine) return;
        using (_engine)
        {
            _engine.TrySend(new float[256]);

            using var mixer = new AudioMixer(_engine, 512);
            mixer.Start();

            _engine.OutputRingFrames.Should().BePositive("the push stream is the one with a ring");
            _engine.TrySend(new float[256]).Should().Be(256);
        }
    }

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
