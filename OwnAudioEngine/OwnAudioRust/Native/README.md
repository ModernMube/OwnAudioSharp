# Native

P/Invoke declarations for the Rust engine (`ownaudio_ffi`), as they are in C. Everything here is `internal`. The [Safe](../Safe/README.md) folder has the classes to use.

The declarations are in `RustAudio/Interop`, one partial `OwnAudioNative` file per subject:

| File | Functions |
|---|---|
| `OwnAudioNative.Abi.cs` | version check, last error message |
| `OwnAudioNative.Engine.cs` | create and destroy the engine |
| `OwnAudioNative.Device.cs` | list devices |
| `OwnAudioNative.Stream.cs` | output and input streams |
| `OwnAudioNative.Callback.cs` | callback signatures |
| `OwnAudioNative.Track.cs` | mixer, tracks and their sources |
| `OwnAudioNative.Effects.cs` | effects on tracks, on the master, and standalone |
| `OwnAudioNative.Decoder.cs` | decoding files |
| `OwnAudioNative.Media.cs` | audio files held in memory |
| `OwnAudioNative.Bpm.cs` | tempo detection |

The structs that cross the border are in `RustAudio/Structs`. Their layout has to match [ownaudio-ffi](../../../OwnAudioEngineRust/ownaudio-ffi/README.md).

Almost every function returns an error code, 0 for success. The rest of the story is in `ownaudio_v1_last_error_message`. `ErrorCodeMapper` in Safe turns both into an exception.

## The library

Prebuilt libraries are in [runtimes](../runtimes), one folder for each platform. GitHub Actions builds and commits them, so don't commit your own.

| Platform | Architectures |
|---|---|
| Windows | x64, arm64 |
| macOS | x64, arm64 |
| Linux | x64, arm64 |
| Android | arm, arm64, x64 |
| iOS | arm64; simulator arm64 and x64 |

`NativeLibraryLoader` finds the right one. On iOS there is nothing to find: the library is linked into the app, and the P/Invoke name is `__Internal`. On Android, `AndroidJniBootstrap` hands the app context to the engine first, because it can't open a device without it.

To try a change in the Rust code, build it and copy the result over the one in `runtimes`:

```bash
cd OwnAudioEngineRust
cargo build --release -p ownaudio-ffi
cp target/release/libownaudio_ffi.dylib ../OwnAudioEngine/OwnAudioRust/runtimes/osx-arm64/native/
```

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
