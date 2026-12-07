# ownaudio-ffi

The C interface of [ownaudio-core](../ownaudio-core/README.md). It compiles to the `ownaudio_ffi` library that OwnAudioSharp loads.

```bash
cargo build --release -p ownaudio-ffi
```

This makes a dynamic and a static library, and generates [include/ownaudio_ffi.h](include/ownaudio_ffi.h) from the source. The header has every function with its description. Don't edit it.

| Feature | |
|---|---|
| `asio` | ASIO on Windows. Set `ASIO_SDK_DIR` to the Steinberg ASIO SDK. |
| `midi` | puts the MIDI library in too; only used for iOS, where two static Rust libraries can't be linked into the same app |

## Conventions

Function names start with `ownaudio_v1_`.

They return 0 or an error code (`error_code.rs`), except for the ones that free something. `ownaudio_v1_last_error_message` describes the last error on the calling thread; the string is ours, don't free it. A panic is caught and comes back as `InternalPanic`.

Handles are pointers that you must give back to the matching `_destroy` function, once. Null is ignored. Track and effect handles only refer to something in the mixer, so call `_remove` first to take it out, then `_destroy`. Lists of devices go back to `ownaudio_v1_free_device_list`.

Samples are interleaved 32-bit floats. A frame is one sample for every channel.

Pass null as the device name for the default device.

## From C

```c
#include <math.h>
#include <stdio.h>
#include "ownaudio_ffi.h"

static void render(float *out, uintptr_t frames, uint16_t channels, void *user_data)
{
    double *phase = user_data;

    for (uintptr_t i = 0; i < frames; i++) {
        float s = (float)(0.2 * sin(*phase));
        *phase += 2 * 3.14159265 * 440 / 48000;
        for (uint16_t c = 0; c < channels; c++)
            *out++ = s;
    }
}

int main(void)
{
    struct OwnAudioEngineHandle *engine;
    struct OwnAudioOutputStreamHandle *stream;
    struct OwnAudioStreamConfig config = { 48000, 2, F32, 0 };
    double phase = 0;

    if (ownaudio_v1_engine_create(&engine) != 0 ||
        ownaudio_v1_open_output_stream(engine, NULL, &config, render, &phase, &stream) != 0) {
        puts(ownaudio_v1_last_error_message());
        return 1;
    }

    ownaudio_v1_output_stream_play(stream);
    getchar();

    ownaudio_v1_output_stream_destroy(stream);
    ownaudio_v1_engine_destroy(engine);
    return 0;
}
```

The callback runs on the audio thread: no allocation, no locks, no I/O. It may still be called until the stream is destroyed, so `user_data` has to live at least that long.

## Changing the interface

The C# declarations are in [OwnAudioRust/Native](../../OwnAudioEngine/OwnAudioRust/Native/README.md) and have to be changed by hand. `tests/layout.rs` checks the size and layout of the structs.

If old C# code would crash with the new library, raise the ABI version, both in `ffi_abi.rs` and as `AudioEngine.ExpectedAbiVersion` in C#.

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
