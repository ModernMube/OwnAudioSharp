# Safe

C# classes over the [P/Invoke declarations](../Native/README.md): native memory is owned by a `SafeHandle`, error codes become exceptions, and callbacks are ordinary delegates.

If you want to play files or mix tracks, you are in the wrong place. Use `AudioMixer` from OwnaudioNET. This layer is for when you want to fill the audio buffer yourself, or only need a decoder.

Namespaces: `Ownaudio.Safe`, `Ownaudio.Safe.Callbacks`, `Ownaudio.Safe.Exceptions`.

## Playing

A 440 Hz tone for two seconds:

```csharp
using Ownaudio.Safe;
using Ownaudio.Safe.Callbacks;

double phase = 0;

using (var engine = AudioEngine.Create())
using (var stream = engine.OpenOutputStream(null, new AudioStreamConfig(48000, 2), (in AudioOutputCallbackArgs args) =>
{
    for (int frame = 0; frame < args.FrameCount; frame++)
    {
        float sample = (float)Math.Sin(phase) * 0.2f;
        phase += 2 * Math.PI * 440 / 48000;

        args.Buffer[frame * 2] = sample;
        args.Buffer[frame * 2 + 1] = sample;
    }
}))
{
    stream.Play();
    Thread.Sleep(2000);
}
```

`null` is the default device. A stream doesn't start until you call `Play`.

The callback runs on the audio thread. If it is late, you hear a click, so don't allocate, lock or do I/O in it. `args.Buffer` is only valid until it returns. If your callback throws, the stream keeps going and raises `CallbackError` on another thread.

Dispose the streams before the engine.

## Recording

```csharp
using var input = engine.OpenBufferedInputStream(null, new AudioStreamConfig(48000, 1));
input.Play();

float[] buffer = new float[4096];
int read = input.Read(buffer);
```

A buffered stream has no callback. The engine collects the samples and you get them with `Read` when you have time. `DroppedFrames` counts what was lost because you came too late. There is an `OpenInputStream` with a callback too, and `OpenBufferedOutputStream` for playing with `Write`.

## Configuration

`AudioStreamConfig` takes:

| | |
|---|---|
| `sampleRate` | 8000 to 192000 |
| `channels` | 1 to 256 |
| `sampleFormat` | `F32` (the default), `I16`, `U16` or `I32`. Your callback gets floats either way. |
| `bufferSizeFrames` | 16 to 8192, or 0 to let the system choose |

`AudioEngine.Create` can also take a `HostApi`. ASIO is only there if the native library was built with it. `engine.EnumerateOutputDevices()` and `EnumerateInputDevices()` return what you can pass as the device.

## Decoding

```csharp
using Ownaudio.Safe;

using (var decoder = new StreamingAudioDecoder("song.flac", targetSampleRate: 48000, targetChannels: 2))
{
    float[] buffer = new float[4096];

    while (!decoder.IsEndOfStream)
    {
        int read = decoder.Read(buffer);
        // ...
    }
}
```

It reads WAV, MP3, FLAC, Ogg Vorbis, AAC, ALAC and AIFF. Without the two target arguments you get the rate and channels of the file. A native thread decodes ahead, two seconds unless you ask for something else. `Read` doesn't wait for it, so it can return 0 before the end.

For a file that is in memory, wrap it in an `EncodedAudio` and pass that in place of the path.

`BpmDetect` estimates tempo. Give it the samples with `InputSamples` and ask for the result with `GetBpm`, which is 0 until it has enough.

## Exceptions

They all derive from `OwnAudioException`, which has an `ErrorCode`.

| Exception | Reason |
|---|---|
| `DeviceException` | no such device, or the devices can't be listed |
| `StreamException` | the device doesn't support the configuration, or the stream can't be opened or started |
| `DecoderException` | the file can't be opened or decoded |
| `HostApiNotAvailableException` | this host API doesn't exist here |
| `AsioDriverNotFoundException` | no ASIO driver |
| `CommandQueueFullException` | too many mixer changes at once; nothing happened, try again a little later |
| `AbiVersionMismatchException` | the native library belongs to another version |

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
