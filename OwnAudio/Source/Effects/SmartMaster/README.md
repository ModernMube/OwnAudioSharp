# SmartMaster

A master-bus effect laid out like a dbx DriveRack: EQ, subharmonics and compression first, then a crossover with separate alignment and limiting for mains and sub. It can measure the room through a microphone, from one to four positions, and correct what it finds. Presets are JSON files.

The DSP is in Rust, in [`ownaudio-core/src/effects/smartmaster/`](../../../../OwnAudioEngineRust/ownaudio-core/src/effects/smartmaster/). This folder holds the configuration, the presets and the measurement. `Process()` runs a separate native instance of the same effect.

Namespace: `OwnaudioNET.Effects.SmartMaster`. Start with `SmartMasterEffect`.

---

## Signal chain

```
in ─► [Subsonic HPF] ─► Graphic EQ (30-band) ─► [Parametric EQ] ─► [Subharmonic] ─► [Compressor]
                                                                                        │
    ┌───────────────────────────────────────────────────────────────────────────────────┘
    ▼  (only when the crossover section is engaged)
  split ─┬─ main L/R (highs) ─► trim ─► delay/polarity ─► main limiter ─┐
         └─ mono sub (lows)  ─► trim ─► delay/polarity ─► sub limiter  ─┴─► sum
                                                                            │
                                                     output limiter ◄───────┘
```

Stages in brackets are skipped when disabled. The crossover section runs when
`CrossoverEnabled` is set, or when any alignment delay / polarity flip needs it;
otherwise the signal goes straight to the output limiter. The left and right
`OutputGains` apply either way.

The compressor follows the RMS level, so a kick drum doesn't pull the whole mix down.
The filters run in double precision: the noise they add is below -140 dB, at 192 kHz too.

You can move any setting while the music plays. Switching the crossover on or off
changes the latency, so it dips to silence for a few milliseconds.

The two band limiters protect drivers. At the default 0 dBFS threshold they
do next to nothing until a preset lowers it.

Only the limiters add latency, through their lookahead. `LatencySamples` reports it.

`Process()` replaces NaN and Inf samples with zero and counts them in `SanitizedSampleCount`. If that number goes up, something earlier in the chain is broken.

---

## Presets

```csharp
var sm = new SmartMasterEffect();
sm.Initialize(audioConfig);

sm.LoadSpeakerPreset(SpeakerType.Club);   // built-in factory preset
sm.Save("my-room");                        // persist current config
sm.Load("my-room");                        // restore it later
sm.ResetToDefaults();                      // flat, and saved as "default"

var cfg = sm.GetConfiguration();           // the live SmartMasterConfig
cfg.GraphicEQGains[5] = 2.5f;              // 63 Hz
sm.ApplyConfiguration();                   // rebuild the chain from it
sm.ApplyConfiguration(otherConfig);        // or hand it one built elsewhere
```

`GetConfiguration()` returns the live object. On a mixer your edits are picked up
within about 15 ms. Anywhere else, call `ApplyConfiguration()` to send them to the
native effect.

Presets are JSON files under
`%UserProfile%/.ownaudio/smartmasterpresets/*.smartmaster.json`. Factory presets
for every `SpeakerType` are written there on first `Initialize` if missing.

## Room calibration

```csharp
sm.StartMicMonitoring();                    // live mic level for a UI meter
float db = sm.GetLastMicLevel();

await sm.StartMeasurementAsync(new MeasurementOptions
{
    Positions = 3,
    MoveMicrophone = (position, token) => ShowMoveMicDialogAsync(position, token),
    KeepCurrentSettings = true
});
var status = sm.GetMeasurementStatus();     // poll progress / step / warnings
sm.CancelMeasurement();                     // give up
```

`StartMeasurementAsync()` without options measures from one position.

| Option | Meaning |
| --- | --- |
| `Positions` | 1 to 4. Use three or four if you can: one spot is full of its own reflections. |
| `MoveMicrophone` | Awaited before the 2nd, 3rd and 4th position. Return when the mic stands. |
| `Target` | `RecommendedCurve` (warm at the bottom, falling towards the top) or `Flat`. |
| `KeepCurrentSettings` | Puts the correction on top of the settings in use, a speaker preset for example. Otherwise the result starts from a clean configuration. |
| `MicResponse` | The mic's own error in dB at the 30 EQ bands, from its calibration sheet. |

Put the mic at ear height. The first position is centred, as far from each speaker as they
are from each other. For the others move it by about a third of that distance.

Before you start:

- The effect has to be on a mixer's master bus (`mixer.AddMasterEffect(sm)`). The
  sweeps play and the mic records through that mixer.
- The mixer has to be running, and the engine initialised with
  `audioConfig.EnableInput = true`.
- Stop the music, or it gets measured too.
- Start with the volume low. The sweeps are at -14 dBFS peak and cover the whole range.

The mic is muted in the mix, so it can't feed back. The effect is bypassed during
the measurement and your current settings don't change. The result is saved as a
preset called `measured`; load it when you want to hear it:

```csharp
sm.Load("measured");
```

---

## How the measurement works

[SmartMasterMeasurementService.cs](SmartMasterMeasurementService.cs) plays and records,
[RoomAnalysis.cs](Components/RoomAnalysis.cs) does the maths. Progress is reported through
`MeasurementStatusInfo`: status, 0–1 progress, step text, warnings.

1. **Sweeps.** A 2.7 s logarithmic sweep on the left speaker, then on the right. At the first
   position the left one plays again, which gives away the drift between the clocks of the
   output and the mic. A position takes 9 to 13 seconds.
2. **Impulse responses.** The recording is deconvolved with the sweep. That separates the
   sound of the room from distortion and from most of the noise.
3. **Checks**, at the first position:
   - no sweep reaches the mic, or one side is more than 18 dB down ⇒ error,
   - the mic input clips ⇒ error,
   - one side is up to 3 dB louder ⇒ it is turned down, more than that ⇒ warning,
   - the speakers are wired in opposite polarity ⇒ warning,
   - one side arrives more than 1 ms later ⇒ warning. The delay is in `ChannelDelays`, but it
     isn't applied: it would only be right for that one spot.
4. **Averaging.** Half a second of each response, a sixth of an octave smooth, averaged as
   power over both speakers and all positions.
5. **Correction.** The eight parametric bands are fitted to the difference from the target,
   between the lowest and the highest frequency the speakers reproduce.
   - Narrow dips stay. They are two waves cancelling, and more level cancels just the same.
   - Boosts stop at +6 dB (+3 below 60 Hz), cuts at -12.
   - Above 300 Hz the filters are wide.
   - Whatever drowns in the noise of the room is left out.
   - From one position 70% of the correction is applied, from more all of it.
6. **Low end.** 40–80 Hz more than 12 dB under the midrange ⇒ warning. If that range is fine
   but 20–31.5 Hz is more than 12 dB under it, the subharmonic synth is switched on, with
   `Mix` from 0.08 to 0.18 (not with `KeepCurrentSettings`).
7. The result is saved to `measured.smartmaster.json`. It is not applied automatically.

The crossover frequency and the alignment of the sub are yours to set, the measurement
doesn't touch them.

---

## Configuration

All of it is in [SmartMasterConfig.cs](SmartMasterConfig.cs).

| Field | Meaning |
| --- | --- |
| `SubsonicEnabled` / `SubsonicFrequency` | 24 dB/oct subsonic high-pass on the input. |
| `GraphicEQGains[30]` | 30-band graphic EQ curve in dB (0 = flat) at the ISO centres 20 Hz – 16 kHz. The bells are `GraphicBandQ` (2.5) wide and overlap; the effect solves the filter gains so the response runs through these values (`GetGraphicFilterGains`). |
| `ParametricEQ[8]` | Input PEQ: `Shape` (bell / low shelf / high shelf), `Frequency`, `Q`, `GainDb`. |
| `SubharmonicEnabled` / `SubharmonicMix` / `SubharmonicLowLevel` / `SubharmonicHighLevel` | Octave-divider sub synth: master level plus the 24–36 Hz and 36–56 Hz band levels. `Mix` is a parallel level, not a dry/wet crossfade. |
| `CompressorEnabled` / `Threshold` / `Ratio` / `Attack` / `Release` / `Knee` | Compressor. `Threshold` is a linear RMS level, 0–1; `Knee` is the OverEasy width in dB. |
| `CrossoverEnabled` / `CrossoverFrequency` | Crossover section switch and split point in Hz. |
| `OutputGains[3]` | Gain in dB: main L, main R, sub. L and R work without the crossover too. |
| `TimeDelays[3]` / `PhaseInvert[3]` | Per-band alignment (main L / main R / sub). |
| `MainLimiterThreshold` / `SubLimiterThreshold` | Driver-protection limiters in dBFS; 0 leaves them open. |
| `LimiterThreshold` / `LimiterCeiling` / `LimiterRelease` | Output limiter. |
| `MicInputGain` | Measurement/monitor mic gain (1.0 = unity). |
| `LastMeasurement` | The `MeasurementResults` that produced this config, if any. |

Band and channel counts come from `SmartMasterConfig.EqBands` (30),
`AlignChannels` (3) and `ParametricBands` (8); every array property fits what it
is given to that length, so an older 31-band preset or a hand-trimmed JSON can't
silently disable a stage.

Serialization goes through `SmartMasterRustNextJsonContext` (System.Text.Json
source generator) so presets work under Native AOT / trimming.

### Speaker presets

`SpeakerType` has `Default` (flat), `HiFi`, `Headphone`,
`Studio`, `Club`, `Concert`. Each sets a voicing curve on the graphic EQ plus
subsonic / subharmonic / compressor / limiter values; `Club` and `Concert` also
engage the crossover section with its own trims and driver limiters.

The parametric EQ is flat in every preset. The graphic EQ does the voicing, which
leaves the eight parametric bands free for your room. Alignment delays are zero
for a similar reason: without a measurement they would only comb the crossover
region.

---

## Files

| File | Responsibility |
| --- | --- |
| [SmartMasterEffect.cs](SmartMasterEffect.cs) | The effect itself. |
| [SmartMasterConfig.cs](SmartMasterConfig.cs) | Serializable configuration + `MeasurementResults`. |
| [SmartMasterPresetManager.cs](SmartMasterPresetManager.cs) | Load/save presets, create factory presets on disk. |
| [SmartMasterPresetFactory.cs](SmartMasterPresetFactory.cs) | `SpeakerType` enum + built-in speaker preset definitions. |
| [SmartMasterMeasurementService.cs](SmartMasterMeasurementService.cs) | The room measurement: sweeps through the mixer, mic back through the monitor. |
| [MeasurementOptions.cs](MeasurementOptions.cs) | Positions, target curve and the other options of a measurement. |
| [SmartMasterMicMonitor.cs](SmartMasterMicMonitor.cs) | The measurement mic: a muted `InputSource` on the mixer read through an effect tap; level meter + recording. |
| [SmartMasterStatus.cs](SmartMasterStatus.cs) | `MeasurementStatus` enum + `MeasurementStatusInfo`. |
| [SmartMasterJsonContext.cs](SmartMasterJsonContext.cs) | Source-generated JSON context (for AOT and trimming). |
| [Components/](Components/) | DSP building blocks the measurement uses, plus the public filter types (see below). |

### Components

None of these are on the audio path. The measurement uses the first three. The others
are public filter types from before the Rust engine; they still work on their own.

| Component | Role | Used by |
| --- | --- | --- |
| [SweepProbe.cs](Components/SweepProbe.cs) | Logarithmic sweep and its deconvolution. | measurement |
| [RoomAnalysis.cs](Components/RoomAnalysis.cs) | From the recordings to a configuration. | measurement |
| [ParametricFit.cs](Components/ParametricFit.cs) | Fits the eight parametric bands to a curve. | measurement |
| [Biquad.cs](Components/Biquad.cs) | RBJ coefficient builders (HP/LP/BP/peaking/shelf) + denormal-flushed TDF-II state. | the filters below |
| [SubsonicFilter.cs](Components/SubsonicFilter.cs) | 4th-order Butterworth subsonic high-pass, 24 dB/oct. | callers only |
| [ParametricEqStage.cs](Components/ParametricEqStage.cs) | 8-band sweepable input PEQ (bell / low shelf / high shelf). | callers only |
| [CrossoverFilter.cs](Components/CrossoverFilter.cs) | Linkwitz-Riley 4th-order (2× cascaded Butterworth) low/high split. | callers only |
| [PhaseAlignment.cs](Components/PhaseAlignment.cs) | Per-channel (main L / main R / Sub) time delay + phase inversion. | callers only |
| [SubharmonicSynth.cs](Components/SubharmonicSynth.cs) | Two-band octave divider (48–72→24–36 Hz, 72–112→36–56 Hz), added in parallel. | callers only |
| [FIRFilter.cs](Components/FIRFilter.cs) | Generic linear-phase windowed-sinc FIR. | callers only |

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
