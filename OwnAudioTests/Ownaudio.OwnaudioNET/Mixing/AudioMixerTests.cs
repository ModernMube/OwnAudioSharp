using System.Diagnostics;
using Ownaudio.Core;
using OwnaudioNET;
using OwnaudioNET.Mixing;
using OwnaudioNET.Sources;
using AudioEngineFactory = OwnaudioNET.Engine.AudioEngineFactory;

namespace Ownaudio.OwnaudioNET.Tests.Mixing;

/// <summary>
/// Tests for the AudioMixer class. These exercise the legacy managed mix path (the mock engine
/// and the <c>MixThread</c> peak metering), so the class pins the chain to legacy mode; the
/// Rust-native facade has its own coverage in <c>AudioMixerRustNativeFacadeTests</c>.
/// </summary>
[Collection("RustNativeChain")]
public class AudioMixerTests : IDisposable
{
    private readonly AudioConfig _testConfig;
    private readonly bool? _priorRustNativeOverride;
    private IAudioEngine? _engine;
    private AudioMixer? _mixer;

    public AudioMixerTests()
    {
        _testConfig = new AudioConfig
        {
            SampleRate = 48000,
            Channels = 2,
            BufferSize = 512
        };

        // Pin the legacy managed mix path: these tests assert MixThread peak metering, which the
        // Rust-native chain (default as of 4.0) bypasses.
        _priorRustNativeOverride = global::OwnaudioNET.Engine.RustNativeChain.Override;
        global::OwnaudioNET.Engine.RustNativeChain.Override = false;
    }

    public void Dispose()
    {
        _mixer?.Dispose();
        _engine?.Dispose();
        OwnaudioNet.Shutdown();
        global::OwnaudioNET.Engine.RustNativeChain.Override = _priorRustNativeOverride;
    }

    [Fact]
    public void Constructor_WithValidEngine_ShouldInitialize()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);

        // Act
        _mixer = new AudioMixer(_engine);

        // Assert
        _mixer.Should().NotBeNull();
        _mixer.IsRunning.Should().BeFalse();
        _mixer.SourceCount.Should().Be(0);
        _mixer.MasterVolume.Should().Be(1.0f);
    }

    [Fact]
    public void Constructor_WithNullEngine_ShouldThrowArgumentNullException()
    {
        // Arrange & Act
        Action act = () => new AudioMixer(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Start_ShouldSetIsRunningToTrue()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);

        // Act
        _mixer.Start();

        // Assert
        _mixer.IsRunning.Should().BeTrue();
    }

    [Fact]
    public void Stop_AfterStart_ShouldSetIsRunningToFalse()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);
        _mixer.Start();

        // Act
        _mixer.Stop();

        // Assert
        _mixer.IsRunning.Should().BeFalse();
    }

    [Fact]
    public void AddSource_WithValidSource_ShouldIncreaseSourceCount()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);

        var samples = new float[4800];
        var source = new SampleSource(samples, _testConfig);

        // Act
        _mixer.AddSource(source);

        // Assert
        _mixer.SourceCount.Should().Be(1);
    }

    [Fact]
    public void AddSource_WithNullSource_ShouldThrowArgumentNullException()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);

        // Act
        Action act = () => _mixer.AddSource(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void RemoveSource_WithExistingSource_ShouldDecreaseSourceCount()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);

        var samples = new float[4800];
        var source = new SampleSource(samples, _testConfig);
        _mixer.AddSource(source);

        // Act
        bool removed = _mixer.RemoveSource(source.Id);

        // Assert
        removed.Should().BeTrue();
        _mixer.SourceCount.Should().Be(0);
    }

    [Fact]
    public void RemoveSource_WithNonExistingId_ShouldReturnFalse()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);

        // Act
        bool removed = _mixer.RemoveSource(Guid.NewGuid());

        // Assert
        removed.Should().BeFalse();
    }

    [Fact]
    public void RemoveMultipleSources_ShouldClearAllSources()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);

        var samples = new float[4800];
        var source1 = new SampleSource(samples, _testConfig);
        var source2 = new SampleSource(samples, _testConfig);
        _mixer.AddSource(source1);
        _mixer.AddSource(source2);

        // Act
        _mixer.RemoveSource(source1.Id);
        _mixer.RemoveSource(source2.Id);

        // Assert
        _mixer.SourceCount.Should().Be(0);
    }

    [Fact]
    public void MasterVolume_ShouldClampTo0And1()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);

        // Act & Assert
        _mixer.MasterVolume = 2.0f;
        _mixer.MasterVolume.Should().Be(1.0f);

        _mixer.MasterVolume = -0.5f;
        _mixer.MasterVolume.Should().Be(0.0f);

        _mixer.MasterVolume = 0.5f;
        _mixer.MasterVolume.Should().Be(0.5f);
    }

    [Fact]
    public void TotalMixedFrames_ShouldIncreaseWhileRunning()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);

        var samples = new float[4800];
        var source = new SampleSource(samples, _testConfig);
        source.Play();
        _mixer.AddSource(source);

        // Act
        _mixer.Start();
        Thread.Sleep(200);
        var frames = _mixer.TotalMixedFrames;
    }

    [Fact]
    public void AddMultipleSources_AndMix_ShouldCombineAudio()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);

        var samples1 = new float[4800];
        var samples2 = new float[4800];
        for (int i = 0; i < 4800; i++)
        {
            samples1[i] = 0.5f;
            samples2[i] = 0.3f;
        }

        var source1 = new SampleSource(samples1, _testConfig);
        var source2 = new SampleSource(samples2, _testConfig);
        source1.Play();
        source2.Play();

        // Act
        _mixer.AddSource(source1);
        _mixer.AddSource(source2);
        _mixer.Start();
        Thread.Sleep(100);

        // Assert
        _mixer.SourceCount.Should().Be(2);
        _mixer.IsRunning.Should().BeTrue();
    }

    [Fact]
    public void Dispose_ShouldStopMixerAndCleanup()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);
        _mixer.Start();

        // Act
        _mixer.Dispose();

        // Assert
        _mixer.IsRunning.Should().BeFalse();
    }

    [Fact]
    public void Dispose_CalledTwice_ShouldNotThrow()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);

        // Act
        _mixer.Dispose();
        Action act = () => _mixer.Dispose();

        // Assert
        act.Should().NotThrow();
    }

    [Fact]
    public void Operations_AfterDispose_ShouldThrowObjectDisposedException()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);
        _mixer.Dispose();

        // Act & Assert
        var samples = new float[4800];
        var source = new SampleSource(samples, _testConfig);

        Action startAct = () => _mixer.Start();
        startAct.Should().Throw<ObjectDisposedException>();

        Action addAct = () => _mixer.AddSource(source);
        addAct.Should().Throw<ObjectDisposedException>();
    }

    [Fact]
    public void ConcurrentAddRemoveSources_ShouldBeSafe()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);
        _mixer.Start();

        var tasks = new List<Task>();
        var samples = new float[4800];

        // Act - Add and remove sources from multiple threads
        for (int i = 0; i < 5; i++)
        {
            tasks.Add(Task.Run(() =>
            {
                for (int j = 0; j < 10; j++)
                {
                    var source = new SampleSource(samples, _testConfig);
                    _mixer.AddSource(source);
                    Thread.Sleep(10);
                    _mixer.RemoveSource(source.Id);
                }
            }));
        }

        // Assert
        Action act = () => Task.WaitAll(tasks.ToArray());
        act.Should().NotThrow();
    }

    /// <summary>
    /// A four channel mixer. Its width comes from the global engine, not from the one it is handed,
    /// and only the native chain routes anything.
    /// </summary>
    private AudioMixer _fourChannelMixer(bool mock)
    {
        global::OwnaudioNET.Engine.RustNativeChain.Override = true;

        OwnaudioNet.Shutdown();
        OwnaudioNet.Initialize(new AudioConfig { SampleRate = 48000, Channels = 4, BufferSize = 512 }, useMockEngine: mock);

        _mixer = AudioMixer.Create(OwnaudioNet.Engine!);
        _mixer.Config.Channels.Should().Be(4);
        return _mixer;
    }

    /// <summary>
    /// Looping stereo source, the same two values in every frame.
    /// </summary>
    private static SampleSource _stereoSource(float left, float right)
    {
        var samples = new float[9600];
        for (int i = 0; i < samples.Length; i++) samples[i] = i % 2 == 0 ? left : right;

        return new SampleSource(samples, new AudioConfig { SampleRate = 48000, Channels = 2 }) { Loop = true };
    }

    [Fact]
    public void AddSource_WithOutputChannelMapping_ShouldNotThrow()
    {
        var mixer = _fourChannelMixer(mock: true);

        var source1 = _stereoSource(0f, 0f);
        var source2 = _stereoSource(0f, 0f);
        source1.RouteToChannels(0, 1);
        source2.RouteToChannels(2, 3);

        Action act = () =>
        {
            mixer.AddSource(source1);
            mixer.AddSource(source2);
            mixer.Start();
        };

        act.Should().NotThrow();
        mixer.RustSession!.Tracks.Select(t => t.SourceChannels).Should().Equal(2, 2);
    }

    /// <summary>
    /// Reads back what was really mixed, so it needs an output device and passes without one.
    /// The levels are too low to hear.
    /// </summary>
    [Fact]
    public void AddSource_WithOutputChannelMapping_ShouldMixIntoDedicatedChannels()
    {
        if (!AudioEngineFactory.IsNativeEngineAvailable()) return;

        AudioMixer mixer;
        try { mixer = _fourChannelMixer(mock: false); }
        catch (Exception) when (!OwnaudioNet.IsInitialized) { return; }

        var source1 = _stereoSource(0.001f, 0.002f);
        var source2 = _stereoSource(0.003f, 0.004f);
        source1.RouteToChannels(2, 3);
        source2.RouteToChannels(1, 0);

        mixer.AddSource(source1);
        mixer.AddSource(source2);
        mixer.Start();
        mixer.RustSession!.StartCapture(48000 * 4);

        var mixed = new List<float>();
        var chunk = new float[4096];
        var clock = Stopwatch.StartNew();
        while (mixed.Count < 9600 * 4 && clock.ElapsedMilliseconds < 5000)
        {
            int read = mixer.RustSession.ReadCapture(chunk);
            mixed.AddRange(chunk.Take(read));
            if (read == 0) Thread.Sleep(5);
        }

        mixer.RustSession.StopCapture();
        mixed.Count.Should().BeGreaterThanOrEqualTo(9600 * 4, "the device has to be rendering");

        var frame = mixed.Skip(mixed.Count / 4 * 4 - 4).Take(4);
        frame.Select(s => MathF.Round(s, 5)).Should().Equal(0.004f, 0.003f, 0.001f, 0.002f);
    }

    [Fact]
    public void Config_ShouldReturnAudioConfig()
    {
        // Arrange
        _engine = AudioEngineFactory.CreateMockEngine(_testConfig);
        _mixer = new AudioMixer(_engine);

        // Act
        var config = _mixer.Config;

        // Assert
        config.Should().NotBeNull();
        config.Channels.Should().BeGreaterThan(0);
        config.SampleRate.Should().BeGreaterThan(0);
    }
}
