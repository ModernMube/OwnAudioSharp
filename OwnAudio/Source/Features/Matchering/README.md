# Matchering

Makes one recording sound like another. It measures the tone, stereo width, density and loudness of a reference track and either renders your track to match, or gives you the settings for a live chain. In place of a reference you can use one of ten presets for common playback systems.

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

Two or three references of one style usually work better than one, because their average has no key and no arrangement of its own:

```csharp
analyzer.ProcessEQMatching("mix.wav", new[] { "ref1.wav", "ref2.wav" }, "mastered.wav");
```

Both calls also take a `MatchOptions`:

```csharp
analyzer.ProcessEQMatching("mix.wav", "reference.wav", "mastered.wav",
    new MatchOptions { EqAmount = 1f, Smooth = false, LowLimitHz = 40f });
```

| Option | Default | Meaning |
| --- | --- | --- |
| `EqAmount` | 0.65 with a reference, 1 with a preset | How much of the EQ curve is applied, 0…1. |
| `Smooth` | on | Follow only the broad contour of the reference. Turned off, every band is matched, and the key and arrangement of the reference show up in the tone too. Presets are always smooth. |
| `LowLimitHz`, `HighLimitHz` | 20, 20000 | No matching outside of these. |
| `Balance` | 0 | Extra tilt: dB at 10 kHz, the opposite at 100 Hz. Positive is brighter. |
| `DynamicsAmount` | 1 | How much of the compression is applied, 0…1. At 0 only the limiter works. |
| `WidthAmount` | 1 | How much of the stereo width is matched, 0…1. |

`BatchProcessWithEnhancedPreset` runs one preset over a list of files and carries on if one of them fails. Pass an empty `baseSampleFile`, or a recording whose tone the preset should build on instead of the neutral master. `AudioAnalyzer.GetAvailablePresets()` lists the presets.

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

Put them on the master in that order. The EQ curve is the one a render uses by default: 65% of the reference's broad contour, or the full curve of a preset. This is the simpler chain: the render also matches the stereo width, compresses in four bands and corrects itself, which the live effects can't do. You don't need a limiter after them; `OwnDynamicAmpEffect` has a true-peak limiter of its own.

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

The levels are for listening on that system, not delivery specs. A broadcaster asking for EBU R128, for example, wants −23 LUFS.

| System | Loudness, ceiling | Tone | Rider in a render |
| --- | --- | --- | --- |
| `ConcertPA` | −14 LUFS, −1 dBTP | Cut under 35 Hz, −1.5 dB at 315–400 Hz and 3–4 kHz | off |
| `ClubPA` | −8 LUFS, −0.5 dBTP | +2 dB at 50–80 Hz, −1.5 dB at 200–400 Hz, a little air | off |
| `HiFiSpeakers` | −16 LUFS, −1 dBTP | Flat, +0.5 dB of air | off |
| `StudioMonitors` | −18 LUFS, −1 dBTP | Flat | off |
| `Headphones` | −14 LUFS, −1 dBTP | +1.5 dB under 63 Hz, −1 dB at 3–5 kHz | ±1 dB |
| `Earbuds` | −13 LUFS, −1 dBTP | +1 dB of bass, −1.5 dB at 2.5–4 kHz, −1 dB to 8 kHz | ±1.5 dB |
| `CarStereo` | −11 LUFS, −1 dBTP | Less under 50 Hz and at 125–200 Hz, +1.5 dB at 2–4 kHz | ±2 dB |
| `Television` | −14 LUFS, −2 dBTP | Cut under 50 Hz, −1.5 dB at 160–250 Hz, +2 dB at 1.25–3 kHz | ±2 dB |
| `RadioBroadcast` | −10 LUFS, −1 dBTP | Cut under 31 Hz, +1 dB at 2–4 kHz, down at 16 kHz | ±2 dB |
| `Smartphone` | −11 LUFS, −1 dBTP | Cut under 80 Hz, +1.5 dB at 200–400 Hz, −1.5 dB at 4–6 kHz | ±2 dB |

The curve goes on a neutral master: the average third-octave spectrum of commercial recordings, about 5 dB per octave down between 100 Hz and 4 kHz (after Pestana et al., *Spectral Characteristics of Popular Commercial Recordings 1950–2010*, AES 135). Your mix gets the preset's curve in full. Where its own broad contour is more than 2 dB away from the neutral one, it is also pulled about halfway back, by 4 dB at most. Presets don't touch the stereo width.

`DynamicRange` is the peak-to-loudness ratio that is left at the preset's loudness. A mix that already fits is hardly compressed: that is the normal case for `StudioMonitors` and `HiFiSpeakers`.

| Taken from the preset | Stays measured |
| --- | --- |
| OwnCompressor knee, attack, release, auto release, look-ahead, detector, key high-pass | Threshold, ratio, range, channel mode, stereo link |
| OwnDynamicAmp target, window, rise / fall rates, tolerance, smoothing, relative gate, ceiling, limiter timing | Initial gain, boost / cut room of a live profile, freeze threshold |

With `eqOnlyMode` there is no compression, only tone, level and the limiter.

`PlaybackPreset.Compression` and `.DynamicAmp` hold similar values for the older `CompressorEffect` and `DynamicAmpEffect`.

## How it works

```
mid/side EQ ─► 4 band compressor ─► bus compressor ─► gain, peak shaver ─► rider + limiter ─► output
     ▲                                                                                          │
     └────────────────────── tone and level error, up to three passes ◄─────────────────────────┘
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

1. `_calcEqAdjustments` takes the difference in dB and smooths it. It removes the overall level difference (measured between 100 Hz and 10 kHz), bends corrections over 6 dB toward a limit of 9 dB, and doesn't boost where the source has next to nothing.
2. For a live profile, `_deconvolveToBandGains` converts that curve to band gains. Neighboring third-octave bands overlap, so setting each band to the value you want gives you too much of it. Solving the 30×30 system brings the result to within about 0.1–0.35 dB of the curve.

For the Q of each band, [Audiomatchering.qfactors.cs](Audiomatchering.qfactors.cs) weighs up the frequency, the size of the correction, its neighbors and the level ratio between source and target.

### Compressor and leveler of a live profile

[Audiomatchering.dynamics.cs](Audiomatchering.dynamics.cs). The compressor works on the peak-to-loudness ratio (PLR), where `excess = PLR(source) − PLR(target)`:

| Parameter | Derivation |
| --- | --- |
| Threshold | Source LUFS + 0.35 × PLR (3…8 dB), so only the peaks cross it. A source already denser than the target (excess ≤ 1 dB): true peak − 4 dB. |
| Ratio | Takes 60% of the excess off the true peak, 5 dB at most; the limiter has the rest. 1.5:1 on a denser source. Clamped 1.2…4. |
| Range | That reduction + 1 dB (2 dB on a denser source), a hard limit on how far it compresses. |
| Knee | 12 dB at gentle ratios, narrowing to 4 dB as the ratio rises. |
| Attack / release | Attack 30 ms, faster with the excess (down to 5 ms); release from the source's loudness range (80…400 ms), with auto release on. |
| Look-ahead | 2 ms, so a slow attack still catches the transient. |
| Channel mode / link | Mid/side for a stereo source (side above −30 dB against the mid); the link drops from 0.8 toward 0.5 when the source is wider than the target, so its side is held on its own. |
| Key high-pass | 20…150 Hz, higher the more of the source's energy sits under 80 Hz. |

The leveler (`OwnDynamicAmpEffect`) works on integrated loudness and loudness range:

| Parameter | Derivation |
| --- | --- |
| Target | Target's integrated LUFS, or the preset's `Leveler.TargetLoudness`. |
| Window / rates / tolerance | Source with more loudness range than the target: 3…12 s window, faster rates and a 0.5…1.5 dB tolerance, so the rider takes the extra range out. Otherwise a 10…30 s window and 1 dB tolerance that only sets the level. |
| Relative gate | Target's loudness range + 4 LU (8…20), so the quiet parts the target keeps are kept. |
| Freeze threshold | Under the source's noise floor (−70…−40 LUFS), so fades and pauses never pump up. Moved with the level the rider actually gets. |
| Ceiling | Target's true peak, held between −3 and −1 dBTP. |
| Initial gain / boost / cut | The loudness difference (plus the cut-only shift), with 6 dB of room either way. |

### Rendering

[Audiomatchering.render.cs](Audiomatchering.render.cs) and [Audiomatchering.filters.cs](Audiomatchering.filters.cs).

- **EQ.** One linear phase filter on mid and side. The side gets the width difference on top, ±4 dB at most. Under 125 Hz it only ever gets narrower.
- **Four bands** (split at 120, 800 and 5000 Hz), each through its own `OwnCompressor`. `BandDensityDb` tells how much looser a band is than the reference's, and only that much is taken out, up to 4 dB and 2.5:1. A band that is already denser is left alone.
- **Bus compressor.** 1 dB at most against a reference and 2 dB for a preset, or nothing if the bands were enough.
- **Gain** to the target loudness. A reference that peaks over the ceiling (−1 dBTP at most) is matched in peak-to-loudness ratio instead, so the result is quieter by the difference and not squashed harder than the reference is. When the limiter would have more than 3 dB to do, the tips of the peaks are shaved off first, 4x oversampled.
- **Rider and true-peak limiter.** The rider has 2 dB at most, and none if the reference moves as much as the source or the limiter has enough to do. The more the limiter has to do, the faster it releases.
- **Correction.** The result is measured. What the dynamics did to the tone, level and ceiling is corrected in the next pass, which starts from the source again. Three passes at most.

A very dynamic mix matched to a very loud reference can end up with a little less loudness range than the reference has.

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
