<div align="center">
  <img src="ownaudio-logo.svg" width="440" alt="OwnAudio">
</div>

<div align="center">
  <a href="https://www.nuget.org/packages/OwnAudioSharp"><img src="https://img.shields.io/nuget/v/OwnAudioSharp?label=NuGet" alt="NuGet"></a>
  <a href="https://modernmube.github.io/OwnAudioSharp"><img src="https://img.shields.io/badge/docs-website-darkgreen" alt="Documentation"></a>
  <a href="https://github.com/ModernMube/OwnAudioSharp/actions/workflows/tests.yml"><img src="https://github.com/ModernMube/OwnAudioSharp/actions/workflows/tests.yml/badge.svg" alt="Tests"></a>
  <a href="https://www.buymeacoffee.com/ModernMube"><img src="https://img.shields.io/badge/buy%20me%20a-coffee-orange" alt="Buy Me a Coffee"></a>
</div>

# OwnAudioSharp

Audio playback, recording, mixing and effects for .NET 10 on Windows, macOS, Linux, Android and iOS.

You program against a C# API. The audio itself (decoding, time-stretching, mixing, effects, device I/O) is handled by a Rust engine that ships inside the NuGet package. A garbage collection can't stall the playback callback, because the callback doesn't run any managed code.

```csharp
using OwnaudioNET;
using OwnaudioNET.Effects;
using OwnaudioNET.Mixing;
using OwnaudioNET.Sources;

await OwnaudioNet.InitializeAsync();
OwnaudioNet.Start();

var mixer = new AudioMixer(OwnaudioNet.Engine!.UnderlyingEngine);
mixer.Start();

var song = new FileSource("song.mp3");
mixer.AddSource(song);               // the mixer is running, so this starts playing
song.Tempo = 0.9f;                   // slower, same pitch
mixer.AddMasterEffect(new ReverbEffect { RoomSize = 0.7f, Mix = 0.3f });

Console.ReadKey();

mixer.Dispose();
await OwnaudioNet.ShutdownAsync();
```

## Packages

| Package | Platforms | Contents |
|---|---|---|
| [`OwnAudioSharp`](https://www.nuget.org/packages/OwnAudioSharp) | Windows, macOS, Linux | Everything except MT3. |
| [`OwnAudioSharp.Basic`](https://www.nuget.org/packages/OwnAudioSharp.Basic) | Windows, macOS, Linux | Playback, recording, mixing, effects, plugins, network sync. No MIDI, chord detection, note transcription, matchering or waveform control, so no ONNX Runtime or Avalonia either. |
| [`OwnAudioSharp.Mobile`](https://www.nuget.org/packages/OwnAudioSharp.Mobile) | Android, iOS | Like the full package, without chord detection, note transcription and the waveform control. |
| [`OwnAudioSharp.Midi`](https://www.nuget.org/packages/OwnAudioSharp.Midi) | all five | MIDI on its own. The full package depends on it and Mobile contains it, so you rarely add it yourself. |
| [`OwnAudioSharp.Mt3`](https://www.nuget.org/packages/OwnAudioSharp.Mt3) | Windows, Linux, macOS arm64 | Add-on for the full package: MT3 transcription. |

Desktop packages carry x64 and arm64 binaries (MT3 has no macOS x64 build). You don't need FFmpeg or any other codec pack: the engine decodes MP3, FLAC, WAV, OGG/Vorbis, AAC, ALAC, MP4/M4A and AIFF itself, and nothing else.

## What's in it

**Playback and mixing**
- Up to 30 sources on one mixer, all on the same clock
- Tempo (0.8–1.2×) and pitch per source, independent of each other
- Clip lanes: several files on one track, movable during playback (`GroupSource`)
- One-shots, generated audio and in-memory samples
- Jumps and stops that land on an exact frame, and fades the engine runs itself

**Effects**
- Reverb, delay, EQ (10 and 30 band), compressors, limiter, gate, chorus, flanger, phaser, rotary, distortion and more, per track or on the master
- VST3 plugins on the desktop, AudioUnits on macOS and iOS ([details](OwnAudio/Source/Effects/VST/README.md))
- [SmartMaster](OwnAudio/Source/Effects/SmartMaster/README.md), a PA-style master chain that can calibrate itself with a microphone
- Before/after spectrum of any effect chain

**I/O**
- Recording the mix to WAV, live inputs, per-source routing on multichannel interfaces
- [MIDI](OwnAudio/Midi/README.md) ports, Standard MIDI Files and a 24 PPQN clock
- Playback in step across several machines on a LAN

**Analysis**
- [Chord and key detection](OwnAudio/Source/Features/ChorDetect/README.md)
- Note transcription with BasicPitch (built in) or [MT3](OwnAudio/Source/Mt3/README.md)
- [Matchering](OwnAudio/Source/Features/Matchering/README.md): EQ and dynamics taken from a reference track

## Documentation

The [website](https://modernmube.github.io/OwnAudioSharp/) has a [quick start](https://modernmube.github.io/OwnAudioSharp/documents/quickstart.html), [recipes](https://modernmube.github.io/OwnAudioSharp/documents/recipes.html) to copy from, the [API](https://modernmube.github.io/OwnAudioSharp/documents/api-core.html) page by page, and [troubleshooting](https://modernmube.github.io/OwnAudioSharp/documents/troubleshooting.html).

[`OwnAudio/Examples`](OwnAudio/Examples) has runnable projects. They were rewritten for 4.x, so if you copied code from an older one, compare it with the current version: the dropout and underrun events it may have used are obsolete and never fire. The [Multitrack Player](OwnAudio/Examples/Ownaudio.Example.MultitrackPlayer/README.md) is the one to read first.

For a bigger program built on the library, see [OwnMusicAi](https://github.com/ModernMube/OwnMusicAi). It generates songs locally with the open YuE2-3B model and uses OwnAudioSharp for the audio.

## A few examples

### Several clips on one track

```csharp
var lane = new GroupSource(sampleRate: 48000, channels: 2);
lane.AddClip("take1.wav", 0.0);
SourceClip solo = lane.AddClip("solo.wav", 32.0);

mixer.AddSource(lane);
solo.StartSeconds = 36.0;   // can be moved while it plays
```

The clips share one fader and one effect chain, so a reverb tail carries on across a cut. [More on GroupSource](https://modernmube.github.io/OwnAudioSharp/documents/api-sources.html#groupsource)

### Writing WAV files

`mixer.StartRecording("session.wav")` records the mix after the master effects. To write something else, such as a single source or your own samples, use `WaveFileWriter`. It streams 32-bit float PCM:

```csharp
var source = new FileSource("song.flac");
source.Play();

using (var wav = new WaveFileWriter("copy.wav", source.Config))
{
    float[] buffer = new float[4096 * source.Config.Channels];

    while (!source.IsEndOfStream)
    {
        int frames = source.ReadSamples(buffer, 4096);
        if (frames <= 0) break;

        wav.WriteSamples(buffer.AsSpan(0, frames * source.Config.Channels));
    }
}   // Dispose writes the final header
```

### Chords

```csharp
var (chords, key, bpm) = ChordDetect.DetectFromFile("song.mp3");

// the same with MT3, which keeps the instruments apart
using var mt3 = new Mt3Transcriber(Mt3ModelPaths.FromDirectory("/models/mt3"));
var (chords2, key2, bpm2) = ChordDetect.DetectFromFile("song.mp3", mt3);
```

The MT3 weights (about 290 MB) are a [separate download](OwnAudio/Source/Mt3/README.md).

### Mastering settings from a reference

```csharp
var analyzer = new AudioAnalyzer();

AudioSpectrum mix = analyzer.AnalyzeAudioBuffer(masterSum, 48000, 2);   // float[], interleaved
MatcheringProfile profile = analyzer.CalculateProfile(mix, PlaybackSystem.ClubPA, 48000);

var eq = new Equalizer30BandEffect(sampleRate: 48000f);
for (int band = 0; band < 30; band++)
    eq.SetBandGain(band, eq.GetBandFrequency(band), profile.QFactors[band], profile.BandGainsDb[band]);

var compressor = new OwnCompressorEffect();
var leveler = new OwnDynamicAmpEffect();
profile.Compressor.ApplyTo(compressor);
profile.Leveler.ApplyTo(leveler);
```

Analysing a whole song takes seconds, so keep it off the UI thread.

## Mobile

With the NuGet package there is nothing to set up; the native libraries end up in your APK or app bundle. Add `RECORD_AUDIO` to the Android manifest if you record.

| | Minimum | Architectures |
|---|---|---|
| Android | 8.0 (API 26), because the engine links AAudio | arm64-v8a, armeabi-v7a, x86_64 |
| iOS | 12.2 (15 for plugin hosting) | device arm64, simulator arm64 and x64 |

If you reference the projects in this repository instead, **always pass `-p:BuildMobile=true`**:

```bash
dotnet build YourApp.csproj -p:BuildMobile=true
```

Without it the engine projects only offer plain `net10.0`. The app still builds and installs, then fails in `Initialize`:

```
AudioEngineException: Failed to initialize Rust audio engine:
  internal panic in native audio engine: android context was not initialized
```

The property has to be on the command line, where restore sees it too. Setting it in the project file doesn't work. iOS builds also need a `RuntimeIdentifier` (`ios-arm64`, `iossimulator-arm64` or `iossimulator-x64`). The [Android](OwnAudio/Examples/Ownaudio.Example.Android/README.md) and [iOS](OwnAudio/Examples/Ownaudio.Example.iOS/README.md) samples show the whole procedure.

## How it's built

```
your app
  OwnaudioNET      AudioMixer, sources, effects           OwnAudio/Source
  OwnAudioRust     P/Invoke binding                       OwnAudioEngine/OwnAudioRust
  ───────────────────────────── C ABI ─────────────────────────────
  ownaudio-ffi                                            OwnAudioEngineRust/ownaudio-ffi
  ownaudio-core    decoders, mixer, effects, streams      OwnAudioEngineRust/ownaudio-core
  cpal             WASAPI/ASIO, CoreAudio, ALSA, AAudio
```

C# effects and sources are handles: setting a property sends a parameter to the Rust object behind it. One consequence is that you can't put your own `IEffectProcessor` on a mixer, since it has no native counterpart. Write it as a plugin, or process the samples before they reach the mixer. Chord detection, matchering and waveform extraction do run in C#, outside the audio path.

Each layer has its own README: [Ownaudio.Core](OwnAudioEngine/Ownaudio.Core/README.md), OwnAudioRust ([HighLevel](OwnAudioEngine/OwnAudioRust/HighLevel/README.md), [Safe](OwnAudioEngine/OwnAudioRust/Safe/README.md), [Native](OwnAudioEngine/OwnAudioRust/Native/README.md)), [ownaudio-ffi](OwnAudioEngineRust/ownaudio-ffi/README.md), [ownaudio-core](OwnAudioEngineRust/ownaudio-core/README.md).

### Building and testing

```bash
dotnet build Ownaudio.sln
dotnet test OwnAudioTests/Ownaudio.OwnaudioNET/Ownaudio.Test.OwnaudioNET.csproj   # no sound card needed

cd OwnAudioEngineRust && cargo build --release && cargo test
```

The prebuilt engine and MIDI libraries are checked in, so you only need Rust if you change the native code.

### Why Rust

Version 1 wrapped MiniAudio, PortAudio and FFmpeg. Version 2 replaced them with a fully managed engine, which was portable but not consistent enough for real-time audio. Version 3 went back to native I/O and still mixed in C#, so a busy host application could stall the mixing. Version 4 moved the whole chain to Rust.

## Contributing and support

Bugs and feature requests go to [GitHub Issues](https://github.com/ModernMube/OwnAudioSharp/issues). Changes are listed in the [changelog](CHANGELOG.md).

If the library saves you time, you can [buy me a coffee](https://www.buymeacoffee.com/ModernMube).

MIT licensed, see [LICENSE](LICENSE).

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
