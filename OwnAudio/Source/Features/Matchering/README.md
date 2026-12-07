# Matchering

Makes one recording sound like another. It measures the spectrum and loudness of a reference track, works out the EQ, compression and leveling that take your track there, and either renders the result or gives you the settings. In place of a reference you can use one of ten presets for common playback systems.

Everything is in `OwnaudioNET.Features.Matchering`, on the `AudioAnalyzer` class. The full desktop package and the mobile package include it; Basic doesn't.

Recordings have to be longer than 10 seconds. Analysis takes a few seconds per song, so run it off the UI thread.

## Rendering a file

```csharp
var analyzer = new AudioAnalyzer();

// like a reference
analyzer.ProcessEQMatching("mix.wav", "reference.wav", "mastered.wav");

// for a playback system
analyzer.ProcessWithEnhancedPreset("mix.wav", "club.wav", PlaybackSystem.ClubPA);
```

The output is a 24-bit WAV.

`BatchProcessWithEnhancedPreset` runs one preset over a list of files and carries on if one of them fails. `baseSampleFile` is the recording the preset is applied to; pass an empty string for the built-in one. `AudioAnalyzer.GetAvailablePresets()` lists the presets.

## Settings for a live chain

To hear the match while the song plays, ask for a `MatcheringProfile` and set up the effects yourself:

```csharp
var analyzer = new AudioAnalyzer();

AudioSpectrum mix = analyzer.AnalyzeAudioBuffer(masterSum, 48000, 2);   // or AnalyzeAudioFile
AudioSpectrum reference = analyzer.AnalyzeAudioFile("reference.wav");

MatcheringProfile profile = analyzer.CalculateProfile(mix, reference, 48000);
// with a preset: analyzer.CalculateProfile(mix, PlaybackSystem.ClubPA, 48000)

var eq = new Equalizer30BandEffect(sampleRate: 48000f);
for (int band = 0; band < 30; band++)
    eq.SetBandGain(band, eq.GetBandFrequency(band), profile.QFactors[band], profile.BandGainsDb[band]);

var compressor = new OwnCompressorEffect();
var leveler = new OwnDynamicAmpEffect();
profile.Compressor.ApplyTo(compressor);
profile.Leveler.ApplyTo(leveler);
```

Put them on the master in that order. You don't need a limiter after them; `OwnDynamicAmpEffect` has a true-peak limiter of its own.

| Member | Meaning |
| --- | --- |
| `WantedCurveDb[30]` | The curve you should end up hearing, in dB. Draw this one. |
| `BandGainsDb[30]` | What to set the 30 EQ bands to so that curve comes out, in dB. |
| `QFactors[30]` | The Q for each band. |
| `Compressor` | `OwnCompressorSettings`. Call `ApplyTo(effect)` to use it. |
| `Leveler` | `OwnDynamicAmpSettings`. Call `ApplyTo(effect)` to use it. |
| `CompThresholdDb`, `CompRatio` | The same as `Compressor.ThresholdDb` / `Ratio`, kept for existing callers. |
| `TargetLoudness` | The rider's target, LUFS (the same as `Leveler.TargetLoudness`). |
| `MaxGain`, `AmpAttackSeconds`, `AmpReleaseSeconds` | Settings for the older `DynamicAmpEffect`. From the preset if there is one, otherwise 6, 0.1 and 0.5. |
| `SourceLoudness` | Integrated loudness of the source, LUFS. |
| `SourceCrestDb`, `TargetCrestDb` | Sample peak to RMS, dB. |
| `SourcePeakToLoudnessDb`, `TargetPeakToLoudnessDb` | True peak to integrated loudness, dB. The compressor works on the difference. |
| `CutOnlyShiftDb` | How far the curve got pushed down; 0 when `cutOnly` was off. |

The profile contains no audio, so you can serialize it into a project file.

Two optional arguments of `CalculateProfile`:

- `fixedQ` is the Q used for every band. Pass 0 to get a Q calculated per band.
- `cutOnly` (on by default) shifts the whole curve down until the loudest band is at 0 dB, so the EQ never boosts into clipping. The leveler makes up for it. `CutOnlyShiftDb` is the amount.

You can also call the parts separately: `GetPresetTargetSpectrum(system)` returns the spectrum a preset aims for, and `MeasureLoudness(samples, rate, channels)` only measures loudness.

## Presets

Each `PlaybackSystem` has a 30-band curve, a target loudness and its own compressor and leveler settings:

| System | OwnCompressor | OwnDynamicAmp |
| --- | --- | --- |
| `ConcertPA` | 1.8:1, 8 dB knee, M/S, key HPF 60 Hz | −16 LUFS, 12 s window, −1 dBTP |
| `ClubPA` | 2.5:1, 5 ms attack, fixed release, L/R, key HPF 100 Hz | −11 LUFS, 4 s window, 0.5 dB tolerance, −0.5 dBTP |
| `HiFiSpeakers` | 1.2:1, 12 dB knee, RMS, 3 dB range | −18 LUFS, 30 s window, gate −8 LU (keeps the quiet parts) |
| `StudioMonitors` | 1.1:1, RMS, 2 dB range | −20 LUFS, 30 s window, gate −6 LU |
| `Headphones` | 1.8:1, M/S link 0.7 (width held) | −14 LUFS, 10 s window |
| `Earbuds` | 2.5:1, 2 ms attack, key HPF 80 Hz | −13 LUFS, 6 s window |
| `CarStereo` | 2.8:1, RMS, 10 dB range | −11 LUFS, 3 s window, gate −20 LU (quiet parts lifted over road noise) |
| `Television` | 3:1, RMS, key HPF 120 Hz | −14 LUFS, 3 s window, −2 dBTP |
| `RadioBroadcast` | 4.5:1, 0.5 ms attack, 5 ms look-ahead, 14 dB range | −10 LUFS, 2 s window, gate −24 LU |
| `Smartphone` | 3.5:1, M/S link 0.6, key HPF 150 Hz | −11 LUFS, 3 s window |

A preset isn't a fixed EQ. It is applied to a sample recording embedded in the library (`basesample.bin`), and your track is matched to the result:

| Taken from the preset | Stays measured |
| --- | --- |
| OwnCompressor knee, attack, release, auto release, look-ahead, detector, key high-pass | Threshold, ratio, range, channel mode, stereo link |
| OwnDynamicAmp target, window, rise / fall rates, tolerance, smoothing, relative gate, ceiling, limiter timing | Initial gain, boost / cut room, freeze threshold |

With `eqOnlyMode` the preset's compressor is left out of that sample.

`PlaybackPreset.Compression` and `.DynamicAmp` hold similar values for the older `CompressorEffect` and `DynamicAmpEffect`. `DynamicRange` is informative; nothing enforces it.

## How it works

```
source ─► spectrum, loudness ─┐
                              ├─► EQ curve ─► compressor ─► leveler ─► output
target ─► spectrum, loudness ─┘
```

### Spectrum

[Audiomatchering.cs](Audiomatchering.cs). The recording is cut into 10-second segments with 20% overlap. Segments below −60 dBFS are skipped. The rest go through an FFT (Hann window, 0.35 s) and are reduced to the 30 ISO third-octave bands from 20 Hz to 16 kHz. Every array of 30 in the API follows that order.

Segments that differ too much from the others (over 2.5σ in more than 30% of the bands) are thrown out. The remaining ones are averaged, weighted by energy, dynamic range and position in the song. These numbers are the defaults in `SegmentedAnalysisConfig`; `AudioAnalyzer` has no setting for them.

### Loudness

[Audiomatchering.loudness.cs](Audiomatchering.loudness.cs). Measured over the whole recording, with the same math as `OwnDynamicAmpEffect`:

| Reading | How |
| --- | --- |
| `IntegratedLufs` | BS.1770-4 K-weighting (the rider's own coefficients, rebuilt per sample rate), 400 ms blocks every 100 ms, −70 LUFS absolute and −10 LU relative gate. |
| `LoudnessRangeLu` | EBU Tech 3342: 3 s short-term blocks, −70 LUFS / −20 LU gates, 95th minus 10th percentile. |
| `TruePeakDbtp` | 4× oversampled through the rider limiter's windowed sinc kernel. |
| `NoiseFloorLufs` | 10th percentile of the non-silent momentary blocks. |
| `SideToMidDb` | Side energy against mid energy (−60 for mono). |
| `PeakToLoudnessDb` | `TruePeakDbtp − IntegratedLufs`, the crest the compressor works on. |

### EQ

[Audiomatchering.equalizer.cs](Audiomatchering.equalizer.cs).

1. `_calcEqAdjustments` smooths both spectra and takes the difference in dB. It removes the overall level difference, which is the leveler's job, and limits each band to ±9 dB.
2. `_deconvolveToBandGains` converts that curve to band gains. Neighboring third-octave bands overlap, so setting each band to the value you want gives you too much of it. Solving the 30×30 system brings the result to within about 0.1–0.35 dB of the curve.

For the Q of each band, [Audiomatchering.qfactors.cs](Audiomatchering.qfactors.cs) weighs up the frequency, the size of the correction, its neighbors and the level ratio between source and target.

### Compressor and leveler

[Audiomatchering.dynamics.cs](Audiomatchering.dynamics.cs). The compressor works on the peak-to-loudness ratio (PLR), where `excess = PLR(source) − PLR(target)`:

| Parameter | Derivation |
| --- | --- |
| Threshold | Source LUFS + 0.35 × PLR (3…8 dB), so only the peaks cross it. A source already denser than the target (excess ≤ 1 dB): true peak − 4 dB. |
| Ratio | Takes the excess (at most 85% of the overshoot) off the true peak; 1.5:1 on a denser source. Clamped 1.2…6. |
| Range | Excess + 2 dB (2 dB on a denser source), a hard limit on how far it compresses. |
| Knee | 12 dB at gentle ratios, narrowing to 4 dB as the ratio rises. |
| Attack / release | Attack 30 ms, faster with the excess (down to 5 ms); release from the source's loudness range (80…400 ms), with auto release on. |
| Look-ahead | 2 ms, so a slow attack still catches the transient. |
| Channel mode / link | Mid/side for a stereo source (side above −30 dB against the mid); the link drops from 0.8 toward 0.5 when the source is wider than the target, so its side is held on its own. |
| Key high-pass | 20…150 Hz, higher the more of the source's energy sits under 80 Hz. |

The leveler (`OwnDynamicAmpEffect`) works on integrated loudness and loudness range:

| Parameter | Derivation |
| --- | --- |
| Target | Target's integrated LUFS, or the preset's `DynamicAmp.TargetLevel`. |
| Window / rates / tolerance | Source with more loudness range than the target: 3…12 s window, faster rates and a 0.5…1.5 dB tolerance, so the rider takes the extra range out. Otherwise a 10…30 s window and 1 dB tolerance that only sets the level. |
| Relative gate | Target's loudness range + 4 LU (8…20), so the quiet parts the target keeps are kept. |
| Freeze threshold | Under the source's noise floor (−70…−40 LUFS), so fades and pauses never pump up. Moved with the level the rider actually gets: the pre-gain, the cut-only shift and what the EQ and compressor left. |
| Ceiling | Target's true peak, held between −3 and −1 dBTP. |
| Initial gain / boost / cut | The loudness difference (plus the cut-only shift or the render's pre-gain), with 6 dB of room either way. |

### Rendering

[Audiomatchering.chain.cs](Audiomatchering.chain.cs). The source is first turned down by up to 12 dB, depending on how much the EQ boosts. The EQ and compressor run next. The loudness of what comes out is measured, and the leveler starts with exactly the gain that is missing, so the beginning of the song doesn't fade in. The delay from the look-ahead of the effects is removed at the end.

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
