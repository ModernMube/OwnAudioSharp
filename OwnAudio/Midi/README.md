# OwnAudioSharp.Midi

MIDI ports, MIDI files and MIDI clock for .NET. The work is done by a small Rust library, which is part of the package. It can be used on its own; the full OwnAudioSharp package already depends on it.

```bash
dotnet add package OwnAudioSharp.Midi
```

|  | Windows | macOS | Linux | iOS | Android |
|---|---|---|---|---|---|
| Ports | WinMM | CoreMIDI | ALSA sequencer | CoreMIDI, not tested on a device yet | no |
| Virtual ports | no | yes | yes | yes | no |
| Files, clock | yes | yes | yes | yes | yes |

Android has no port support because [midir](https://crates.io/crates/midir), the crate behind the ports, doesn't support it. The port lists are empty there, and opening a port throws `PlatformNotSupportedException`.

The assembly is trimmable and works with Native AOT.

## Ports

```csharp
using OwnAudio.Midi.IO;

foreach (string name in MidiPortFactory.GetInputPortNames())
    Console.WriteLine(name);

using (IMidiInputPort input = MidiPortFactory.OpenInput("USB MIDI Interface"))
{
    input.MessageReceived += msg =>
    {
        if (msg.IsNoteOn) Console.WriteLine($"note {msg.Data1}, velocity {msg.Data2}, channel {msg.Channel}");
        else if (msg.IsControlChange) Console.WriteLine($"CC {msg.Data1} = {msg.Data2}");
    };

    input.Start();
    Console.ReadLine();
}
```

The name has to match one from the list exactly, otherwise you get an `ArgumentException`. Messages arrive on a thread of the MIDI backend, so switch to the UI thread yourself if you need it.

`msg.Channel` counts from 0. `IsNoteOff` is also true for a note-on with velocity 0, which many keyboards send. `Timestamp` is in microseconds and only good for measuring the time between two messages.

### Sending

```csharp
using OwnAudio.Midi.IO;

using (IMidiOutputPort output = MidiPortFactory.OpenOutput("USB MIDI Interface"))
{
    output.Send(new MidiMessage(0x90, 60, 100));   // note on, middle C
    await Task.Delay(500);
    output.Send(new MidiMessage(0x80, 60, 0));     // note off

    output.Send(new MidiMessage(0xB0, 7, 100));    // volume
    output.Send(new MidiMessage(0xC0, 4, 0));      // program change

    int bend = 10000;   // 0-16383, the middle is 8192
    output.Send(new MidiMessage(0xE0, (byte)(bend & 0x7F), (byte)(bend >> 7)));
}
```

Add the channel to the status byte: `0x92` is a note-on on the third channel. Messages go out immediately. The timestamp is ignored.

### SysEx

```csharp
input.SysExReceived += data => Console.WriteLine(Convert.ToHexString(data));

output.SendSysEx([0xF0, 0x7E, 0x7F, 0x06, 0x01, 0xF7]);
```

`data` is the complete message with the `F0` and `F7`. It is a `ReadOnlySpan<byte>` over native memory, so copy it if you want to keep it.

### Virtual ports

A virtual port shows up in other programs as if it were a device:

```csharp
using IMidiInputPort virtualIn = MidiPortFactory.CreateVirtualInput("MyApp In");
using IMidiOutputPort virtualOut = MidiPortFactory.CreateVirtualOutput("MyApp Out");
```

Windows throws `PlatformNotSupportedException`, because WinMM has no such thing.

### Devices plugged in and out

```csharp
MidiPortFactory.PortsChanged += () => Console.WriteLine("MIDI devices changed");
MidiPortFactory.StartMonitoring();
```

This checks the port list every 1.5 seconds. `PortsChanged` is raised on a thread pool thread. `StopMonitoring` turns it off.

## Files

`MidiFileReader` and `MidiFileWriter` handle standard MIDI files, from a path or a `Stream`.

```csharp
using OwnAudio.Midi.File;

MidiFile file = MidiFileReader.Read("song.mid");
Console.WriteLine($"format {file.Format}, {file.Tracks.Count} tracks, {file.TicksPerBeat} ticks per beat");

foreach (MidiTrack track in file.Tracks)
{
    long tick = 0;

    foreach (MidiEvent evt in track.Events)
    {
        tick += evt.DeltaTime;

        if (evt.IsTempoChange)
            Console.WriteLine($"{tick}: {60_000_000.0 / evt.GetTempoMicroseconds():F1} BPM");
        else if (evt.Type == MidiEventType.Midi)
            Console.WriteLine($"{tick}: {evt.Status:X2} {evt.Data1} {evt.Data2}");
    }
}
```

`DeltaTime` is in ticks since the previous event of the same track. At a constant tempo, `ticks * tempoMicroseconds / (1_000_000.0 * file.TicksPerBeat)` gives you seconds. If the tempo changes in the song, add up the parts between the changes.

Meta and SysEx events have their bytes in `MetaData`.

A `MidiEvent` can't be changed, so editing means making new ones. This moves a song up by two semitones:

```csharp
using OwnAudio.Midi.File;

MidiFile song = MidiFileReader.Read("song.mid");
var tracks = new List<MidiTrack>();

foreach (MidiTrack track in song.Tracks)
{
    var events = new List<MidiEvent>();

    foreach (MidiEvent evt in track.Events)
    {
        int kind = evt.Status & 0xF0;
        bool isNote = evt.Type == MidiEventType.Midi && (kind == 0x80 || kind == 0x90);

        if (isNote && (evt.Status & 0x0F) != 9)   // leave the drums alone
            events.Add(new MidiEvent(evt.DeltaTime, evt.Status, (byte)Math.Clamp(evt.Data1 + 2, 0, 127), evt.Data2));
        else
            events.Add(evt);
    }

    tracks.Add(new MidiTrack(events));
}

MidiFileWriter.Write(new MidiFile(song.Format, song.TicksPerBeat, tracks.ToArray()), "song+2.mid");
```

The same three types are enough to write a file from nothing. The end-of-track event is added for you:

```csharp
using OwnAudio.Midi.File;

int tempo = 60_000_000 / 120;

var events = new List<MidiEvent>();
events.Add(new MidiEvent(0, 0x51, [(byte)(tempo >> 16), (byte)(tempo >> 8), (byte)tempo]));

foreach (byte note in new byte[] { 60, 62, 64, 65, 67, 69, 71, 72 })
{
    events.Add(new MidiEvent(0, 0x90, note, 80));
    events.Add(new MidiEvent(480, 0x80, note, 0));
}

MidiFileWriter.Write(new MidiFile(0, 480, [new MidiTrack(events)]), "scale.mid");
```

### Recording a keyboard

```csharp
using OwnAudio.Midi.File;
using OwnAudio.Midi.IO;

const ushort ticksPerBeat = 480;
int tempo = 500_000;   // 120 BPM

var events = new List<MidiEvent>();
events.Add(new MidiEvent(0, 0x51, [(byte)(tempo >> 16), (byte)(tempo >> 8), (byte)tempo]));

long first = -1, lastTick = 0;

using (IMidiInputPort input = MidiPortFactory.OpenInput(MidiPortFactory.GetInputPortNames()[0]))
{
    input.MessageReceived += msg =>
    {
        if (msg.IsSystem) return;   // clock and active sensing don't belong in a file
        if (first < 0) first = msg.Timestamp;

        long tick = (msg.Timestamp - first) * ticksPerBeat / tempo;
        events.Add(new MidiEvent((int)(tick - lastTick), msg.Status, msg.Data1, msg.Data2));
        lastTick = tick;
    };

    input.Start();
    Console.WriteLine("Recording, press Enter to stop");
    Console.ReadLine();
}

MidiFileWriter.Write(new MidiFile(0, ticksPerBeat, [new MidiTrack(events)]), "take.mid");
```

## Clock

`MidiClock` sends MIDI clock (24 pulses per beat) to an output port, from a thread of its own:

```csharp
using OwnAudio.Midi.Clock;
using OwnAudio.Midi.IO;

using IMidiOutputPort output = MidiPortFactory.OpenOutput("Drum Machine");
using var clock = new MidiClock(120.0, output);

clock.Start();       // also sends FA
clock.Bpm = 128.0;   // 20-300, can change while running
clock.Stop();        // also sends FC
clock.Continue();    // also sends FB
```

`AudioEngineMidiClock` counts audio samples, so it can't drift away from the audio over a long song. Call it from your own render code, once per block:

```csharp
var clock = new AudioEngineMidiClock();
clock.UpdateTempo(120.0, 48000);

void Render(int frames)
{
    clock.ProcessAudioBlock(frames, output);
}
```

The pulses that belong to a block are all sent when you make the call, so a single pulse can be off by up to the length of a block. `Start` and `Stop` messages are up to you.

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
