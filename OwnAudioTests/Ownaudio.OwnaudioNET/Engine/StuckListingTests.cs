using System;
using System.Diagnostics;
using System.Threading;
using FluentAssertions;
using Ownaudio.Core;
using OwnaudioNET.Engine;
using Xunit;
using AudioEngineFactory = OwnaudioNET.Engine.AudioEngineFactory;

namespace Ownaudio.OwnaudioNET.Tests.Engine;

/// <summary>
/// An ALSA listing that never comes back must not take the engine with it. Linux only, passes
/// silently elsewhere and without a device, like the other device tests.
/// </summary>
[Collection("RustNativeChain")]
public sealed class StuckListingTests : IDisposable
{
    private readonly ManualResetEventSlim _listing = new(false);
    private readonly ManualResetEventSlim _letGo = new(false);

    public void Dispose() => _letGo.Set();

    [Fact]
    public void LostDefault_ComesBack_WhileAListingIsStuck()
    {
        if (_engineWithStuckListing() is not { } _engine) return;

        _engine.DeviceLost(output: true);
        _engine.Status.Should().Be(EngineStatus.DeviceDisconnected);

        SpinWait.SpinUntil(() => _engine.Status == EngineStatus.Running, 5000).Should().BeTrue();

        _letGo.Set();
        _engine.Dispose();
    }

    [Fact]
    public void Dispose_GivesUpOnAStuckListing()
    {
        if (_engineWithStuckListing() is not { } _engine) return;

        var _watch = Stopwatch.StartNew();
        _engine.Stop().Should().Be(0);
        _engine.Dispose();
        _watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(6));

        //The look comes back to a disposed engine, that has to be harmless
        _letGo.Set();
        Thread.Sleep(300);
    }

    [Fact]
    public void LostDefault_IsNotListedFor_AndStillReported()
    {
        if (_startedEngine() is not { } _engine) return;

        using (_engine)
        {
            int _lists = 0;
            _engine.PauseDeviceMonitoring();
            _engine.BeforeListing = () => Interlocked.Increment(ref _lists);

            _engine.DeviceLost(output: true);
            _lists.Should().Be(0);

            AudioDeviceReconnectedEventArgs? _back = null;
            _engine.DeviceReconnected += (_, e) => Volatile.Write(ref _back, e);
            _engine.ResumeDeviceMonitoring();

            SpinWait.SpinUntil(() => Volatile.Read(ref _back) is not null, 5000).Should().BeTrue();
            _engine.Status.Should().Be(EngineStatus.Running);
        }
    }

    /// <summary>
    /// A listener makes the watcher list every second, and that one gets stuck.
    /// </summary>
    private RustAudioEngine? _engineWithStuckListing()
    {
        if (_startedEngine() is not { } _engine) return null;

        _engine.BeforeListing = () =>
        {
            _listing.Set();
            _letGo.Wait();
        };
        _engine.DeviceStateChanged += (_, _) => { };

        _listing.Wait(5000).Should().BeTrue("the watcher lists once somebody listens");
        return _engine;
    }

    private static RustAudioEngine? _startedEngine()
    {
        if (!OperatingSystem.IsLinux() || !AudioEngineFactory.IsNativeEngineAvailable()) return null;

        try
        {
            var _engine = AudioEngineFactory.CreateEngine(new AudioConfig { SampleRate = 48000, Channels = 2, BufferSize = 512 }) as RustAudioEngine;
            _engine?.Start();
            return _engine;
        }
        catch
        {
            return null;
        }
    }
}
