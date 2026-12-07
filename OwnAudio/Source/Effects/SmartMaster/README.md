# SmartMaster

A master-bus effect laid out like a dbx DriveRack: EQ, subharmonics and compression first, then a crossover with separate alignment and limiting for mains and sub. It can measure the room through a microphone and build an EQ curve from the result. Presets are JSON files.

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
otherwise the signal goes straight to the output limiter.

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

await sm.StartMeasurementAsync();           // the whole calibration
var status = sm.GetMeasurementStatus();     // poll progress / step / warnings
sm.CancelMeasurement();                     // give up
```

Before you start:

- The effect has to be on a mixer's master bus (`mixer.AddMasterEffect(sm)`). The
  noise plays and the mic records through that mixer.
- The mixer has to be running, and the engine initialised with
  `audioConfig.EnableInput = true`.
- Stop the music, or it gets measured too.

The mic is muted in the mix, so it can't feed back. The effect is bypassed during
the measurement and your current settings don't change. The result is saved as a
preset called `measured`; load it when you want to hear it:

```csharp
sm.Load("measured");
```

---

## How the measurement works

In [SmartMasterMeasurementService.cs](SmartMasterMeasurementService.cs). Progress is
reported through `MeasurementStatusInfo`: status, 0–1 progress, step text, warnings.

The noise is a `StreamingSource` added to the mixer for the duration of the
run; the mic is the monitor's `InputSource` + `EffectTap`, which sits ahead of
the track gain, so the capture comes in at full level with the monitor muted.

1. **Initializing.** The reference spectrum (8 s of the same pink noise through
   the same analyzer, cached per sample rate).
2. **Left and right channel.** Pink noise on one channel only, 1.6 s averaged,
   midrange level against the reference. Neither channel reaching the mic
   (under −70 dB), or one channel 18 dB under the other ⇒ error (aborts).
3. **Analyzing spectrum.** Pink noise on L+R, 1 s settle, then 4 s of mic
   capture averaged into the 30 third-octave bands. The same noise is run through the same
   analyzer as a reference, and the per-band deviation is taken against that,
   gain-aligned on 200 Hz – 2 kHz. Measuring against the analyzer's own answer
   rather than a flat line takes the window's low-frequency smearing out of the
   result, so a perfect system reads 0 dB at every band, at any playback volume.
4. **Checking the low end.** Uses the same band data, so the volume doesn't matter:
   - capture below −60 dBFS ⇒ no verdict, because the mic may be off,
   - 40–80 Hz more than 12 dB under the midrange ⇒ weak low end, left to the EQ,
   - 20–31.5 Hz more than 12 dB under a healthy 40–80 Hz ⇒ subharmonic synth,
     with `Mix` ramped 0.08–0.18 by the size of the deficit.

   The synth isn't offered for the weak-low case. It is an
   octave divider, so on a box that is already down at 60 Hz it would only add
   energy further down, where even less comes out.
5. **Calculating the correction.** Build a fresh `SmartMasterConfig`. The deviation
   is 1-2-1 smoothed first (a single mic position is full of narrow interference
   dips that say nothing about the system), then aimed at a house target curve
   (warm at the bottom, rolled off on top) and applied at 65%. A room isn't a
   minimum-phase system, and correcting it 1:1 mostly makes it sound worse. Boosts
   are capped short (bass bands 0–4 ≤ +2 dB, others ≤ +6 dB, all ≥ −12 dB)
   because filling a null costs headroom and rarely fills it. Phase-alignment
   delays / polarity come from the channel results, the subharmonic synth from
   step 4.
6. Save to `measured.smartmaster.json` and report **Completed** (with any
   warnings). The measured preset is not applied automatically.

---

## Configuration

All of it is in [SmartMasterConfig.cs](SmartMasterConfig.cs).

| Field | Meaning |
| --- | --- |
| `SubsonicEnabled` / `SubsonicFrequency` | 24 dB/oct subsonic high-pass on the input. |
| `GraphicEQGains[30]` | 30-band graphic EQ curve in dB (0 = flat) at the ISO centres 20 Hz – 16 kHz. The bells are `GraphicBandQ` (2.5) wide and overlap; the effect solves the filter gains so the response runs through these values (`GetGraphicFilterGains`). |
| `ParametricEQ[8]` | Input PEQ: `Shape` (bell / low shelf / high shelf), `Frequency`, `Q`, `GainDb`. |
| `SubharmonicEnabled` / `SubharmonicMix` / `SubharmonicLowLevel` / `SubharmonicHighLevel` | Octave-divider sub synth: master level plus the 24–36 Hz and 36–56 Hz band levels. `Mix` is a parallel level, not a dry/wet crossfade. |
| `CompressorEnabled` / `Threshold` / `Ratio` / `Attack` / `Release` / `Knee` | Compressor. `Threshold` is linear 0–1; `Knee` is the OverEasy width in dB. |
| `CrossoverEnabled` / `CrossoverFrequency` | Crossover section switch and split point in Hz. |
| `OutputGains[3]` | Per-band trim in dB: main L, main R, sub. |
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
| [SmartMasterMeasurementService.cs](SmartMasterMeasurementService.cs) | Automatic room/speaker calibration: pink noise through the mixer, mic back through the monitor. |
| [SmartMasterMicMonitor.cs](SmartMasterMicMonitor.cs) | The measurement mic: a muted `InputSource` on the mixer read through an effect tap; level meter + band averaging. |
| [SmartMasterStatus.cs](SmartMasterStatus.cs) | `MeasurementStatus` enum + `MeasurementStatusInfo`. |
| [SmartMasterJsonContext.cs](SmartMasterJsonContext.cs) | Source-generated JSON context (for AOT and trimming). |
| [Components/](Components/) | DSP building blocks the measurement uses, plus the public filter types (see below). |

### Components

None of these are on the audio path. The measurement uses the first two. The others
are public filter types from before the Rust engine; they still work on their own.

| Component | Role | Used by |
| --- | --- | --- |
| [PinkNoise.cs](Components/PinkNoise.cs) | Streaming Voss-McCartney pink noise with a per-channel mask. | measurement |
| [SmartMasterSpectrumAnalyzer.cs](Components/SmartMasterSpectrumAnalyzer.cs) | FFT-based 30-band ISO third-octave levels, streamed or from a buffer. | measurement, mic monitor |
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
