# OwnAudioSharp.Mt3

MT3 music transcription for OwnAudioSharp, as an `INoteTranscriber`.

The transcriber built into OwnAudioSharp (BasicPitch) tells you which pitches sound. MT3 also tells you which instrument plays each one and which notes are drums. That helps chord detection in particular, because the percussion can be left out.

It is a package of its own because ONNX Runtime is linked into the native library and adds about 26 MB per platform.

## Setup

```bash
dotnet add package OwnAudioSharp.Mt3
```

It runs on Windows and Linux (x64 and arm64) and on Apple Silicon Macs. There is no Intel Mac build, because the `ort` crate has no prebuilt ONNX Runtime for it.

The model isn't included. Download these four files into one folder and keep their names:

| File | Size |
| --- | --- |
| [`mt3_encoder.onnx`](https://huggingface.co/ModernMube/HTDemucs_onnx/resolve/main/mt3-onnx/mt3_encoder.onnx?download=true) | 92 MB |
| [`mt3_decoder_init.onnx`](https://huggingface.co/ModernMube/HTDemucs_onnx/resolve/main/mt3-onnx/mt3_decoder_init.onnx?download=true) | 101 MB |
| [`mt3_decoder_step.onnx`](https://huggingface.co/ModernMube/HTDemucs_onnx/resolve/main/mt3-onnx/mt3_decoder_step.onnx?download=true) | 89 MB |
| [`vocab.json`](https://huggingface.co/ModernMube/HTDemucs_onnx/resolve/main/mt3-onnx/vocab.json?download=true) | < 1 KB |

```bash
mkdir -p ~/models/mt3 && cd ~/models/mt3

BASE=https://huggingface.co/ModernMube/HTDemucs_onnx/resolve/main/mt3-onnx
for f in mt3_encoder.onnx mt3_decoder_init.onnx mt3_decoder_step.onnx vocab.json; do
  curl -L -o "$f" "$BASE/$f?download=true"
done
```

Take all four from the same place. Files from different exports will load without an error and transcribe nonsense.

You can export your own MT3 checkpoint. If you do, check its license: YourMT3, where most PyTorch MT3 weights come from, is GPL-3.0. This package doesn't contain any of its code.

## Usage

Pass the folder to `Mt3ModelPaths.FromDirectory`. For chords:

```csharp
using var transcriber = new Mt3Transcriber(Mt3ModelPaths.FromDirectory("/Users/me/models/mt3"));

var (chords, key, bpm) = ChordDetect.DetectFromFile("song.wav", transcriber);
```

For the notes themselves:

```csharp
// mono samples at transcriber.PreferredSampleRate, which is 16000
var notes = transcriber.Transcribe(samples, transcriber.PreferredSampleRate,
    p => Console.Write($"\r{p:P0}"));

foreach (var n in notes.Where(n => !n.IsDrum))
    Console.WriteLine($"{n.StartTime:F2}s pitch {n.Pitch} program {n.Program}");
```

This is slow. MT3 generates up to a thousand tokens for every two seconds of audio, so a song can take minutes on the CPU. Run it in the background and show the progress. If you need an answer sooner, use `BasicPitchTranscriber`.

## Building from source

All of the inference is Rust code in `rust-mt3/`. The C# side passes samples in and gets notes back. The compiled libraries are not in the repository because of their size, so in a checkout you have to build the one for your machine:

```bash
cd OwnAudio/Source/Mt3/rust-mt3
cargo build --release -p ownaudio-mt3-ffi

RID=osx-arm64   # or win-x64, linux-x64, linux-arm64, win-arm64
mkdir -p ../runtimes/$RID/native
cp target/release/libownaudio_mt3_ffi.dylib ../runtimes/$RID/native/
```

`runtimes/` is in `.gitignore`.

The tests for decoding tokens into notes don't need ONNX Runtime, so they build in seconds:

```bash
cargo test -p ownaudio-mt3-core --no-default-features
```
