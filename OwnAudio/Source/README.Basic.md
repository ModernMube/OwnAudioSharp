# OwnAudioSharp.Basic

The desktop edition of OwnAudioSharp with the extras taken out. It has the same Rust engine and the same API as [`OwnAudioSharp`](https://www.nuget.org/packages/OwnAudioSharp), but it doesn't pull in ONNX Runtime, Avalonia or MIDI.

| | OwnAudioSharp | Basic |
|---|:-:|:-:|
| Playback, recording, mixing | yes | yes |
| Tempo and pitch | yes | yes |
| Built-in effects, SmartMaster | yes | yes |
| VST3 and AudioUnit plugins | yes | yes |
| Network sync | yes | yes |
| MIDI | yes | – |
| Chord detection (`ChordDetect`) | yes | – |
| Note transcription | yes | – |
| Matchering | yes | – |
| Avalonia waveform control (`WaveDisplayControl`) | yes | – |
| Package size (4.0.13) | 26 MB | 12 MB |

The namespaces are identical, so moving to the full package later means changing the package reference and nothing else.

```csharp
using OwnaudioNET;
using OwnaudioNET.Effects;
using OwnaudioNET.Mixing;
using OwnaudioNET.Sources;

await OwnaudioNet.InitializeAsync();
OwnaudioNet.Start();

var mixer = new AudioMixer(OwnaudioNet.Engine!.UnderlyingEngine);
mixer.Start();

// Effects for a single source go through SourceWithEffects
var song = new SourceWithEffects(new FileSource("song.mp3"));
song.AddEffect(new EqualizerEffect());
song.AddEffect(new ReverbEffect { RoomSize = 0.5f });

song.Volume = 0.8f;
song.Pan = -0.3f;        // -1 left, +1 right
song.PitchShift = 2;     // semitones
song.Tempo = 1.1f;       // 0.8 to 1.2

mixer.AddSource(song);   // starts playing, the mixer is already running

Console.ReadKey();

mixer.Dispose();
await OwnaudioNet.ShutdownAsync();
```

Runs on Windows, macOS and Linux (x64 and arm64) with .NET 10. Plays MP3, FLAC, WAV, OGG/Vorbis, AAC, ALAC, MP4/M4A and AIFF. There is no FFmpeg fallback for other formats.

Documentation: <https://modernmube.github.io/OwnAudioSharp/><br>
Source: <https://github.com/ModernMube/OwnAudioSharp>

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
