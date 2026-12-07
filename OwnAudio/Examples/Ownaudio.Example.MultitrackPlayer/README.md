# Multitrack player

An Avalonia example that plays several files in sync. It shows how to use one mixer for all tracks, and how to put a plugin and SmartMaster on the master bus.

```bash
dotnet run --project OwnAudio/Examples/Ownaudio.Example.MultitrackPlayer/Ownaudio.Example.MultitrackPlayer.csproj
```

You need the .NET 10 SDK. The native engine is in the repository.

## Features

- WAV, MP3 and FLAC tracks with volume, mute, solo and a level meter. A track added during playback starts at the current position.
- Play, pause, stop and seek. Playback stops when all tracks have ended.
- Master volume, tempo and pitch (±12 semitones) for all tracks.
- One VST3 plugin on the master bus, or an AudioUnit on macOS.
- SmartMaster with speaker presets, which can be saved to `*.smartmaster.json`. Room measurement isn't included.
- DSP load in the status bar. A peak of 100 % is a dropout.

## Layout

```
Services/AudioService.cs                   engine + mixer lifecycle, fault and end-of-playback events
ViewModels/TrackViewModel.cs               one track: FileSource, fader, mute, solo, meters
ViewModels/MainWindowViewModel.cs          startup, events, shutdown order
ViewModels/MainWindowViewModel.Transport.cs  play / pause / stop / seek, position, DSP load
ViewModels/MainWindowViewModel.Tracks.cs   add / remove, solo, level meters
ViewModels/MainWindowViewModel.Master.cs   master volume, tempo, pitch
ViewModels/MainWindowViewModel.Plugin.cs   master plugin (AudioPluginBrowser, VST3PluginHost)
ViewModels/MainWindowViewModel.SmartMaster.cs  Smart Master
MainWindow.axaml(.cs)                      the UI, file pickers, seek slider handling
```

## How it works

### Playing

All tracks are added with `AddSourcePrepared`, so they start together:

```csharp
mixer.Seek(start);
foreach (var t in tracks) mixer.AddSourcePrepared(t.Source);
mixer.Pause();
mixer.StartPreparedSources(start);
mixer.Start();
```

Pausing calls `Pause` on the mixer and on each source. To resume, each source gets `Play` and the mixer `Start`. Stopping also removes the sources from the mixer, but the files stay open for the next time.

### Position

To seek, always call `mixer.Seek`. If you only move a source or the clock, it doesn't last, because the mixer sets the clock from the tracks.

The position shown is `mixer.MasterClock.CurrentTimestamp`. The duration is that of the longest file divided by the tempo.

### Tempo, mute and solo

Tempo and pitch are set on each `FileSource` with `SetTempoSmooth` and `SetPitchSmooth`, at every step of the slider. Mute and solo only change the volume; `TrackViewModel.Level` calculates it.

### Plugin and SmartMaster

Turning the plugin off sets `Enabled` and doesn't remove it, so the latency stays the same. SmartMaster is created when you first turn it on and is always the last effect.

### Shutting down

First the mixer is disposed, which also disposes the master effects, then the engine, the plugin host and the sources.

If the output device is unplugged, `AudioMixer.StreamFaulted` stops playback. After that it plays on the default device.

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
