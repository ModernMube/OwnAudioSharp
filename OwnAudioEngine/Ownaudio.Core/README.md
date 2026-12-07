# Ownaudio.Core

Interfaces and types that the engine and the API have in common: configuration, device information, the engine and decoder interfaces, logging. No audio is processed here.

It isn't a NuGet package of its own. The OwnAudioSharp packages contain it.

| Type | |
|---|---|
| `AudioConfig` | sample rate, channels, buffer size, devices |
| `AudioDeviceInfo`, `AudioDeviceState` | a device |
| `EngineHostType`, `EngineStatus` | which audio system to use; what the engine is doing |
| `IAudioEngine` | an audio engine |
| `AudioEngineFactory` | creates it |
| `IAudioDecoder` | a decoder |
| `AudioDecoderFactory` | creates it from a path or a `Stream` |
| `AudioException` | what they throw |
| `Log` | logging |

`LockFreeRingBuffer<T>`, `AudioFramePool` and `PooledAudioFrame` are obsolete and will be removed in 5.0.

## The engine

`Ownaudio.Core` doesn't know the Rust engine. OwnaudioNET registers it with `AudioEngineFactory.Register`, and the decoders with `AudioDecoderFactory.RegisterNativeDecoder`, when it is loaded. `MockAudioEngine` in OwnaudioNET is another implementation of `IAudioEngine`; the tests use it.

Applications don't need any of this. `OwnaudioNet.Initialize` creates the engine:

```csharp
using Ownaudio.Core;
using OwnaudioNET;

var config = new AudioConfig { SampleRate = 48000, Channels = 2, BufferSize = 256 };

if (!config.Validate(out string? error))
    Console.WriteLine(error);

OwnaudioNet.Initialize(config);
```

`Initialize`, `Stop` and the device methods of `IAudioEngine` can block, and so can `Send` when its buffer is full. On a UI thread, use the `Async` versions from `AudioEngineAsyncExtensions`.

## Decoding a file

```csharp
using Ownaudio.Decoders;

using (IAudioDecoder decoder = AudioDecoderFactory.Create("song.mp3", 48000, 2))
{
    Console.WriteLine($"{decoder.StreamInfo.Duration}, {decoder.StreamInfo.SampleRate} Hz");
    float[] samples = decoder.ReadAllSamples();
}
```

Leave out the sample rate and channel count to get what is in the file. To read in pieces, call `ReadFrames` with a byte array; it fills it with 32-bit floats.

## Logging

Logging is off until you set a level.

```csharp
using Logger;

Log.LoggerLevel = Log.Level.Warning;
Log.ToFile("ownaudio.log");
```

`Log.Sink` is an event, if you want the messages in your own logger.

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
