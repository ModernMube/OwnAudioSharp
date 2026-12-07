# ChordDetect

Finds the chords, key and tempo of a recording.

```csharp
var (chords, key, bpm) = ChordDetect.DetectFromFile("song.wav");

Console.WriteLine($"Key: {key}  Tempo: {bpm} BPM");
foreach (var c in chords)
    Console.WriteLine(c);   // e.g. "12.0s-14.5s: Am7 (0.83) [A, C, E, G]"
```

Namespace: `OwnaudioNET.Features.OwnChordDetect`. Only the full desktop package has it.

| Method | |
| --- | --- |
| `DetectFromFile(audioFile, intervalSecond = 1, progress = null)` | Analyses one file. |
| `DetectFromFiles(audioFiles, intervalSecond = 1, progress = null)` | Mixes several files to mono first. For multitrack projects. |
| `DetectRealtime(notes, mode = Optimized, buffersize = 5)` | Takes notes you already have and returns the chord that has been most stable lately. It doesn't listen to audio. |

The first two also accept an `INoteTranscriber` as their second argument, see [below](#transcription-backends).

- If no tempo can be found (speech, for example) `bpm` is 120. The analysis then uses windows of `intervalSecond` instead of beats. In all other cases `intervalSecond` is ignored.
- `progress` goes from 0 to 1 over the whole run and is called on your thread. Transcription takes up most of it (5% to 85%).

A chord name can also be `C/E` for an inversion, `N` for silence, or `Unknown` when there are notes but no chord fits well enough.

## How it works

```
audio file
   │  decoded to mono at the transcriber's sample rate
   ▼
INoteTranscriber     BasicPitch or MT3
   ▼
List<Note>           drums are dropped here
   ▼
SongChordAnalyzer    key, then one chord per window, then merged
   ▼
(List<TimedChord>, MusicalKey, int bpm)
```

The tempo comes from the engine's own detector (`Ownaudio.Safe.BpmDetect`).

## Transcription backends

The analysis works on a `List<Note>`. What produces the notes is up to you: anything that
implements `INoteTranscriber` will do, and there are two to choose from.

| Backend | Package | Rate | Notes |
| --- | --- | --- | --- |
| `BasicPitchTranscriber` | built in, `nmp.onnx` is embedded (200 KB) | 22050 | The default. Fast. Hears pitches but can't tell instruments apart. |
| `Mt3Transcriber` | `OwnAudioSharp.Mt3`, models supplied by you | 16000 | A transformer that labels every note with a MIDI program and marks drums. Takes minutes per song. |

```csharp
using var mt3 = new Mt3Transcriber(Mt3ModelPaths.FromDirectory("/models/mt3"));
var (chords, key, bpm) = ChordDetect.DetectFromFile("song.wav", mt3);
```

MT3 needs four model files (about 290 MB), see the [MT3 readme](../../Mt3/README.md). It
usually gives better chords, because it recognises percussion and the analyzer can leave it out.
With BasicPitch nothing is ever marked as a drum.

## Data model

### `Note`

What a transcriber returns. Defined in [Note.cs](../Extensions/Transcription/Note.cs).

| Field | Meaning |
| --- | --- |
| `StartTime`, `EndTime` | seconds |
| `Pitch` | MIDI pitch 0–127 (`Pitch % 12` gives the pitch class) |
| `Amplitude` | 0.0–1.0 |
| `PitchBend` | optional |
| `Program` | MIDI program; always 0 from BasicPitch, filled in by MT3 |
| `IsDrum` | percussion flag; only MT3 ever sets it |

### The rest

- `TimedChord`: `StartTime`, `EndTime`, `ChordName`, `Confidence` (0–1), `Notes`.
- `ChordAnalysis`: the result for a single set of notes. On top of name and confidence it has
  an `Explanation`, the `Alternatives`, and the `Chromagram` it was based on.
- `MusicalKey`: `KeyName`, `IsMajor`, `Sharps`, `Flats`. `PreferredNoteNames` decides
  between C♯ and D♭.

## Internals

### Key: [KeyDetector](Core/KeyDetector.cs)

Krumhansl–Schmuckler: a 12-bin chromagram, weighted by duration and amplitude, is
correlated with the 24 major and minor key profiles. The `_keyDefs` table decides
between sharps and flats.

### Chord dictionary: [ChordTemplates](Core/ChordTemplates.cs)

Each chord is a 12-element template. The root weighs 1.0, the third 0.85, the fifth 0.65
and extensions less and less, following Krumhansl and Kessler's probe-tone ratings.

The basic dictionary has major, minor, 7, maj7 and m7. The extended one adds sus, dim, aug,
6ths, 9ths, 11ths, 13ths, altered and half-diminished chords.

### Matching: [ChordDetector](Detectors/ChordDetector.cs)

| Mode | Behavior |
| --- | --- |
| `Basic` | basic dictionary |
| `Extended` | extended dictionary |
| `KeyAware` | extended, with names spelled for the key. The song analyzer uses this one. |
| `Optimized` | extended, and reports ambiguous results and alternatives |

How a window is scored:

1. `ComputeChromagram` weights each pitch class by `Amplitude × overlap
   duration`, so sustained chord tones outweigh brief passing notes, and by
   register: full weight up to E5 (MIDI 76), half an octave higher, so a melody
   line above the voicing doesn't pass for a chord tone. The result is
   log-compressed against the loudest bin (`log(1 + 3x)`), so a root doubled in
   several octaves doesn't drown out the third, then normalized to sum 1.
2. `_rankChords` takes the cosine similarity with every template and then adjusts the
   ranking:
   - chords with four or more tones lose a little, and more the bigger they are, so a
     plain triad wins a near-tie;
   - chords with tones that aren't sounding lose more;
   - a chord whose root is in the bass gains a little, and so does one that fits the key
     (`DiatonicBonus`). Minor keys count natural and harmonic minor, so E7 belongs to A minor.

   The confidence you get back is the plain cosine, without these adjustments.
3. In `Optimized` mode, candidates within `ambiguityThreshold` of the best are
   reported as ambiguous (names joined with ` | `) plus an `Alternatives` list.
4. **Inversions** are named with a slash (`C/E`) when one chord tone other than
   the root holds the bottom of the texture for at least 60% of the time. The
   lowest sounding note is followed through the span. A bass alternating
   between root and fifth stays root position, and a bass outside the chord is
   not written. `AnalyzeChord` does this per call, `SongChordAnalyzer` once per
   merged segment.

Matching doesn't allocate: the templates are prepared up front and the ranking runs on the
stack. Please keep it that way.

`BaseChordDetector`, `ExtendedChordDetector`, `OptimizedChordDetector` and
`KeyAwareChordDetector` are old names for a `ChordDetector` with the mode preset.

### Whole songs: [SongChordAnalyzer](Analysis/SongChordAnalyzer.cs)

Turns a full note list into a `List<TimedChord>`:

1. Sort notes, detect the key, and hand it to a `KeyAware` `ChordDetector`.
2. Slide a window (`_windowSize`, hop `_hopSize`) across the song. For each
   window, collect the notes and prune them (`_selectNoteSet`): try all notes first, then repeatedly drop the weakest
   note (amplitude × time inside the window) until a chord is found or only 3
   notes remain. The bass note is never dropped, since it is the best hint at the
   root. This gets rid of passing tones and ornaments that would hide the chord.
3. Viterbi picks the path, then `_mergeAdjacent` fuses consecutive identical
   labels (duration-weighted confidence). A segment shorter than
   `minimumChordDuration` hands its time to the chords it touches instead of
   leaving a hole: between two different chords the boundary moves to its
   middle, between two of the same chord the three become one. Only short
   segments with no chord next to them (silence on both sides) are dropped.
   Without a tempo each window is reported for the stretch between the
   midpoints to its neighbours' centres; with one, only the on-beat windows are
   reported, each for its beat cell. Either way the returned segments never
   overlap even though the windows do; adjacency and the minimum still go by
   the windows' full span.

Use `AnalyzeSongInKey(notes, key)` to skip auto-detection and force a key.

#### Beat-driven window sizing

When `bpm > 0` the beat sets all three sizes and the `windowSize` / `hopSize` /
`minimumChordDuration` arguments are ignored:

| | Length | At 60 BPM | At 120 BPM | At 180 BPM |
| --- | --- | --- | --- | --- |
| Window | quarter note (`60/bpm` s) | 1.000 s | 0.500 s | 0.333 s |
| Hop | eighth note (50% overlap) | 0.500 s | 0.250 s | 0.167 s |
| Minimum chord | quarter note | 1.000 s | 0.500 s | 0.333 s |

A shorter window mostly sees passing tones. A longer one sees two chords at once
whenever the harmony changes. No chord shorter than a quarter note is reported.

The windows sit on tracked beats.
[Analysis/BeatTracker.cs](Analysis/BeatTracker.cs) builds an onset envelope
from the note starts (amplitude × length, capped at one beat) and places the
beats with dynamic programming (Ellis 2007): each beat may land 0.8–1.25 periods
after the previous one, with a log-squared penalty for straying from the
nominal period. That finds the phase and follows a tempo that drifts. Beat
windows run beat to beat, off-beat windows between them; only the beat windows
are reported, so chord changes land on the beats. The tempo is passed to the
analyzer unrounded; `ChordDetect` only rounds what it returns.

Without a tempo (`bpm == 0`) all three arguments are used exactly as given.

### Streaming: [RealTimeChordDetector](Detectors/RealTimeChordDetector.cs)

For notes that arrive bit by bit. Each call
to `ProcessNotes` remembers the chord it found and returns the most frequent one of the
last `bufferSize` calls, with a stability of `occurrences / bufferSize`. Calls where
nothing was certain enough count too and lower the stability.

```csharp
var rt = new RealTimeChordDetector(bufferSize: 5);
var (chord, stability) = rt.ProcessNotes(latestNotes);
if (stability > 0.6f) { /* accept */ }
```

## Tuning

| Knob | Where | Effect |
| --- | --- | --- |
| `confidenceThreshold` | `ChordDetector` ctor | Below this similarity a chord is `"Unknown"`. |
| `ambiguityThreshold` | `ChordDetector` ctor (Optimized) | How close rivals must be to be reported as ambiguous. |
| `FourthTonePenalty`, `FifthTonePenalty`, `SixthTonePenalty` | `ChordDetector` consts | How strongly simpler chords are preferred. |
| `DiatonicBonus` | `ChordDetector` const | How strongly chords in the key are preferred. |
| `minimumChordDuration` | `SongChordAnalyzer` ctor | Shortest chord reported. Only used without a tempo. |
| `OnsetThreshold` / `FrameThreshold` / `MinNoteLength` | `NotesConvertOptions`, passed to `BasicPitchTranscriber` | How readily BasicPitch reports notes. |
| `bufferSize` | `RealTimeChordDetector` ctor | How many calls the stability is based on. |

## Adding chords

Append a `(suffix, intervals)` entry to `_allChordDefs` (or `_basicChordDefs`) in
[ChordTemplates.cs](Core/ChordTemplates.cs). List the intervals root first, then third, fifth
and extensions, because the weights go by position.

For a single chord at run time, call `ChordDetector.AddChordTemplate(name, pitchClasses)`.

---

## Development Tools

This project is developed with the following tools:

| | |
|:--:|:--|
| ![Claude Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/claude.svg) | **Anthropic** — Claude Code |
| ![Visual Studio Code](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/vscode.svg) | **Microsoft** — Visual Studio Code |
| ![Visual Studio 2022](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/visualstudio.svg) | **Microsoft** — Visual Studio 2022 |
| ![Rider](https://raw.githubusercontent.com/ModernMube/OwnAudioSharp/main/docs/assets/tools/rider.svg) | **JetBrains** — Rider |
