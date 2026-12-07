# OwnAudioSharp

Audio playback, recording, mixing and effects for .NET 10 on Windows, macOS and Linux. The API is C#; decoding, mixing, effects and device I/O run in a Rust engine that comes with the package.

This is the full desktop package. If you don't need the analysis features, MIDI or the Avalonia waveform control, [`OwnAudioSharp.Basic`](https://www.nuget.org/packages/OwnAudioSharp.Basic) is less than half the size. For phones and tablets there is [`OwnAudioSharp.Mobile`](https://www.nuget.org/packages/OwnAudioSharp.Mobile).

```csharp
using OwnaudioNET;
using OwnaudioNET.Mixing;
using OwnaudioNET.Sources;

await OwnaudioNet.InitializeAsync();
OwnaudioNet.Start();

var mixer = new AudioMixer(OwnaudioNet.Engine!.UnderlyingEngine);

// Two stems that have to start together
mixer.AddSourcePrepared(new FileSource("vocals.wav"));
mixer.AddSourcePrepared(new FileSource("backing.mp3"));

mixer.Start();
mixer.StartPreparedSources();

Console.ReadKey();

mixer.Dispose();
await OwnaudioNet.ShutdownAsync();
```

## Features

- Up to 30 sources on one clock, each with its own volume, pan, tempo (0.8–1.2×) and pitch
- `GroupSource`: several files laid out on one track
- Effects per source or on the master: EQ, compressor, limiter, reverb, delay, modulation, distortion
- VST3 plugins with their editor window, plus AudioUnits on macOS
- SmartMaster, a master chain that can measure the room with a microphone
- WAV recording of the mix, live inputs, routing to the outputs of a multichannel interface
- Before/after spectrum of an effect chain
- Synchronised playback between machines on a LAN
- MIDI ports, files and clock, through the `OwnAudioSharp.Midi` dependency
- Chord and key detection, note transcription, matchering
- `WaveDisplayControl`, a waveform control for Avalonia

## Formats and platforms

Plays MP3, FLAC, WAV, OGG/Vorbis, AAC, ALAC, MP4/M4A and AIFF. The decoder is part of the engine. FFmpeg is no longer used, so files in any other format won't open.

Native binaries are included for Windows, macOS and Linux, x64 and arm64.

## Links

[Quick start](https://modernmube.github.io/OwnAudioSharp/documents/quickstart.html) · [Recipes](https://modernmube.github.io/OwnAudioSharp/documents/recipes.html) · [Source](https://github.com/ModernMube/OwnAudioSharp) · [Issues](https://github.com/ModernMube/OwnAudioSharp/issues)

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
