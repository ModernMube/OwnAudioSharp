# OwnAudioSharp.Mobile

OwnAudioSharp for Android and iOS: playback, recording, mixing, effects, matchering and MIDI from C#, on the same Rust engine as the desktop package.

It isn't tied to a UI framework. MAUI, Avalonia, Uno and native Android or iOS apps all use it the same way. There is no waveform control for that reason; get the data with `FileSource.GetPeaks` and draw it yourself. Chord detection and note transcription are desktop only.

```csharp
using OwnaudioNET;
using OwnaudioNET.Mixing;
using OwnaudioNET.Sources;

await OwnaudioNet.InitializeAsync();
OwnaudioNet.Start();

var mixer = new AudioMixer(OwnaudioNet.Engine!.UnderlyingEngine);
mixer.Start();

// App assets come as streams. FileSource takes those as well as paths.
var song = new FileSource(stream);
mixer.AddSource(song);
```

## Requirements

| | Minimum | Architectures |
|---|---|---|
| Android | 8.0 (API 26), because the engine links AAudio | arm64-v8a, armeabi-v7a, x86_64 |
| iOS | 12.2 | device arm64, simulator arm64 and x64 |

The native libraries are in the package and the SDK puts them into your app. On Android you need the `RECORD_AUDIO` permission to record, none to play. Background playback and lock screen controls are up to your app; the library doesn't touch them.

## Plugins

On iOS and iPadOS 15 or later you can host AudioUnits, both Apple's own and third-party AUv3 extensions. `AudioPluginBrowser.ScanAsync` lists them and `VST3PluginHost.CreateAsync` loads one. Plugin editors can't be opened on iOS, and Android has no plugin hosting.

## MIDI

The `OwnAudio.Midi` API is compiled into this package, so **don't add `OwnAudioSharp.Midi` as well**. On Android only MIDI files and the clock work. Hardware ports are not implemented there.

## Formats

MP3, FLAC, WAV, OGG/Vorbis, AAC, ALAC, MP4/M4A and AIFF, decoded by the engine.

## Links

[Documentation](https://modernmube.github.io/OwnAudioSharp/) · [Android sample](https://github.com/ModernMube/OwnAudioSharp/tree/main/OwnAudio/Examples/Ownaudio.Example.Android) · [iOS sample](https://github.com/ModernMube/OwnAudioSharp/tree/main/OwnAudio/Examples/Ownaudio.Example.iOS) · [Source](https://github.com/ModernMube/OwnAudioSharp)

MIT License, Copyright (c) 2025 ModernMube

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
