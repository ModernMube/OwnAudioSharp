# HighLevel

The native mixer as C# classes. `AudioMixer` in OwnaudioNET is built on this and is what applications should use.

| Class | |
|---|---|
| `MultiTrackSession` | the mixer: tracks, master volume and effects, output stream |
| `AudioTrack` | a track; volume, pan, tempo, pitch, effects, routing |
| `FileTrack` | a track that plays a file |
| `MemoryTrack` | a track that plays samples from memory |
| `GroupTrack`, `GroupClip` | a track with several files on its timeline |
| `InputTrack`, `CaptureBridge` | recording inputs on tracks; with `CaptureBridge` several tracks share one device |
| `TrackFeeder` | fills an `AudioTrack` from a `StreamingAudioDecoder` |

The namespaces are `Ownaudio.Audio`, `Ownaudio.Audio.Tracks` and `Ownaudio.Audio.Effects`.

```csharp
using Ownaudio.Audio.Effects;
using Ownaudio.Audio.Tracks;
using Ownaudio.Safe;

using (var engine = AudioEngine.Create())
using (var session = new MultiTrackSession(48000f, 2))
{
    FileTrack drums = session.AddFileTrack("drums.wav");
    FileTrack vocals = session.AddFileTrack("vocals.wav");
    vocals.Track.Gain = 0.8f;

    var reverb = vocals.Track.Effects.Add<ReverbEffect>(48000f);
    reverb.RoomSize = 0.7f;
    reverb.Mix = 0.25f;

    session.OpenOutput(engine);
    session.PlayAll();

    Console.ReadLine();
}
```

`PlayAll` starts every track in the same audio block. Disposing the session disposes the tracks with it, but not the engine.

Audio doesn't go through C# at all here. The native mixer decodes, mixes and calls the device by itself; your changes are put in a queue, and it picks them up at the next block. When that queue is full, you get a `CommandQueueFullException`.

## Tracks

| `AudioTrack` | |
|---|---|
| `Gain` | 1 is the original volume |
| `Pan` | −1 to 1 |
| `Tempo` | 0.25 to 4 |
| `PitchSemitones` | −24 to 24 |
| `Muted` | |
| `Peaks` | level meter |
| `Position` | how long the track has been playing |
| `ContentPosition` | where that is in the file; differs from `Position` when the tempo isn't 1 |
| `FadeTo` | fades to a level and leaves `Gain` alone |
| `SetOutputRoute` | which channel goes to which output |
| `SetFollowsTransport(false)` | `PlayAll` and the others skip this track |

Set these on the `Track` property of a `FileTrack` and its relatives. Seeking is different: call `Seek` on the `FileTrack`, because it has to move the file as well.

A track from `AddTrack` has no source. Put samples in it with `Write`, which never waits: if the buffer is full, it takes fewer and returns how many. The buffer is two seconds long.

`FileTrack`, `MemoryTrack` and `GroupTrack` raise `Completed` at the end. The event args have a `Reason`.

## Effects

Effects go on `AudioTrack.Effects` or `MultiTrackSession.MasterEffects`. The processing is in Rust; these classes only set its parameters.

| Effect | Parameters |
|---|---|
| `AutoGainEffect` | `TargetLevel`, `AttackCoefficient`, `ReleaseCoefficient`, `MaxGain`, `MinGain`, `GateThreshold` |
| `ChorusEffect` | `Rate`, `Depth`, `Voices`, `Mix` |
| `CompressorEffect` | `ThresholdDb`, `Ratio`, `AttackMs`, `ReleaseMs`, `MakeupDb` |
| `DelayEffect` | `TimeMs`, `Feedback`, `Damping`, `PingPong`, `Mix` |
| `DistortionEffect` | `Drive`, `OutputGain`, `Mix` |
| `DynamicAmpEffect` | `TargetRmsDb`, `AttackTime`, `ReleaseTime`, `NoiseGateDb`, `MaxGain`, `MaxGainReductionDb`, `RmsWindowSeconds`, `MaxGainChangeDbPerSecond`, `Mix` |
| `EnhancerEffect` | `Gain`, `CutoffFrequency`, `Mix` |
| `Equalizer30Effect` | `Band0` to `Band29`, `Mix` |
| `EqualizerEffect` | `Band0` to `Band9`, `Mix` |
| `FlangerEffect` | `Rate`, `Depth`, `Feedback`, `Mix` |
| `GateEffect` | `ThresholdDb`, `AttackMs`, `ReleaseMs`, `HoldMs`, `Mix` |
| `LimiterEffect` | `ThresholdDb`, `CeilingDb`, `ReleaseMs`, `LookaheadMs` |
| `OverdriveEffect` | `Gain`, `Tone`, `OutputLevel`, `Mix` |
| `OwnCompressorEffect` | `Threshold`, `Ratio`, `Knee`, `Attack`, `Release`, `AutoRelease`, `Lookahead`, `RmsDetector`, `FeedbackTopology`, `StereoLink`, `MidSide`, `SidechainHighPass`, `Makeup`, `AutoMakeup`, `Range`, `Mix` |
| `OwnDelayEffect` | `TimeLeft`, `TimeRight`, `Feedback`, `CrossFeedback`, `CrossfadeTimeMode`, `Glide`, `Drive`, `LowCut`, `HighCut`, `Diffusion`, `ModRate`, `ModDepth`, `DuckAmount`, `DuckThreshold`, `DuckAttack`, `DuckRelease`, `Width`, `Freeze`, `Mix` |
| `OwnDynamicAmpEffect` | `TargetLoudness`, `Window`, `MaxBoost`, `MaxCut`, `RiseRate`, `FallRate`, `Tolerance`, `Smoothing`, `RelativeGate`, `FreezeThreshold`, `Ceiling`, `LimiterEnabled`, `Lookahead`, `LimiterRelease`, `InitialGain`, `Mix` |
| `OwnReverbEffect` | `PreDelay`, `Decay`, `Size`, `Damping`, `LowDamping`, `Diffusion`, `ModRate`, `ModDepth`, `Width`, `EarlyLevel`, `LateLevel`, `DuckDepth`, `DuckAttack`, `DuckRelease`, `Freeze`, `Mix` |
| `PhaserEffect` | `Rate`, `Depth`, `Feedback`, `Stages`, `Mix` |
| `PitchShiftEffect` | `Semitones`, `Mix` |
| `ReverbEffect` | `RoomSize`, `Damping`, `Width`, `WetLevel`, `DryLevel`, `Mix` |
| `RotaryEffect` | `HornSpeed`, `RotorSpeed`, `Intensity`, `IsFast`, `Mix` |

All of them have `IsEnabled` too.

OwnaudioNET.Effects has classes for the same effects with other property names (`Time` in place of `TimeMs`, for example), so look at your `using` lines if a property is missing.

`SetParam` and `GetParam` on the chain reach parameters that have no property, by number. The numbers are in [ownaudio-core](../../../OwnAudioEngineRust/ownaudio-core/README.md#effects).

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
