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

Other names you can get:

| Name | |
| --- | --- |
| `C/E` | An inversion. |
| `F/G` | A bass note from outside the chord, held for most of it. |
| `C5` | A power chord. Next to a C or a Cm it becomes part of that chord. |
| `N`, `Unknown` | Silence, and notes that fit no chord. Only from `AnalyzeChord` and the realtime detector, a song just has a gap there. |

## How it works

```
audio file
   │  decoded to mono at the transcriber's sample rate
   ▼
INoteTranscriber     BasicPitch or MT3
   ▼
List<Note>           drums are dropped here
   ▼
SongChordAnalyzer    key, chords, key again from the chords, chords again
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
- `MusicalKey`: `KeyName`, `IsMajor`, `Sharps`, `Flats`. `PreferredNoteNames` spells
  the notes of the scale.

## Internals

### Key: [KeyDetector](Core/KeyDetector.cs)

Krumhansl–Schmuckler: a 12-bin chromagram, weighted by duration and amplitude, is
correlated with the 24 major and minor key profiles. Keys go by the name with fewer
accidentals (Db major, Bb minor), F# and Eb minor where it is a tie.

Notes alone mix up a key and its relative minor. So once the chords are there,
`DetectKeyFromChords` decides again: how well they fit the key, whether there is a V–I into it,
and whether the song starts and ends on its tonic.

### Chords and the key: [KeyFit](Core/KeyFit.cs)

The key only ever adds a small bonus to a chord, it never rules one out. A clearly played C#m
in C major stays a C#m.

| Bonus | Chords |
| --- | --- |
| `InKeyBonus` | In the scale. In minor the harmonic one counts too, so E7 belongs to A minor. |
| `FunctionalBonus` | Borrowed from the parallel key (Fm, Ab and Bb in C), secondary dominants (E7 to Am), leading-tone diminished chords (C#dim7 to Dm), tritone substitutes (Db7), the Neapolitan. |
| none | Everything else. |

### Spelling: [NoteSpelling](Core/NoteSpelling.cs)

Roots are spelled by their place in the key: `Bb` and not `A#` in C, but `C#dim7` before Dm.
Chord tones are stacked in thirds, so C7 is C E G Bb and A7 is A C# E G. Double accidentals are
written as the plain note. Without a key roots get sharps.

### Chord dictionary: [ChordTemplates](Core/ChordTemplates.cs)

Each chord is a 12-element template. The root weighs 1.0, the third 0.85, the fifth 0.65
and extensions less and less, following Krumhansl and Kessler's probe-tone ratings.

The basic dictionary has major, minor, 7, maj7, m7 and 5. The extended one adds sus, 7sus4, dim,
aug, mMaj7, 6ths, 6/9, 9ths, 11ths, 13ths, altered and half-diminished chords.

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
     plain triad wins a near-tie. So do sus chords, and sixths and ninths without a seventh;
   - tones that are missing or too soft cost more. Leaving out a perfect fifth costs half,
     players do that all the time;
   - a chord whose root is in the bass gains a little, and so does one that fits the key.

   The confidence you get back is the plain cosine, without these adjustments.
3. In `Optimized` mode, candidates within `ambiguityThreshold` of the best are
   reported as ambiguous (names joined with ` | `) plus an `Alternatives` list.
4. **The bass** is named with a slash (`C/E`, `F/G`) when one note other than the root holds
   the bottom of the texture for at least 60% of the time. The lowest sounding note is
   followed through the span, so a bass that alternates between root and fifth, or walks,
   stays root position. `AnalyzeChord` does this per call, `SongChordAnalyzer` once per chord.

Matching doesn't allocate: the templates are prepared up front and the ranking runs on the
stack. Please keep it that way.

`BaseChordDetector`, `ExtendedChordDetector`, `OptimizedChordDetector` and
`KeyAwareChordDetector` are old names for a `ChordDetector` with the mode preset.

### Whole songs: [SongChordAnalyzer](Analysis/SongChordAnalyzer.cs)

Turns a full note list into a `List<TimedChord>`:

1. Detect the key, or the keys if the song modulates.
2. Cut the song into beats. Without a tempo, into pieces of `hopSize`.
3. [ChordProgressionDecoder](Analysis/ChordProgressionDecoder.cs) finds the chords and where
   they change together. It tries every stretch of up to 8 beats as one chord, scored on all the
   notes in it, and dynamic programming picks the best chain. That is how a picked chord or a
   walking bass is understood: no single beat has the whole chord, the bar does.
4. Decide on the key again from the chords, and repeat step 3 with it.
5. Merge power chords into a neighbour with the same root, then name the bass and collect the
   notes over the whole length of each chord.

What the decoder weighs up:

- Every change costs something, less for a fourth or a fifth in the root than for a tritone.
  Going to a chord that only leaves notes out (Cmaj7 to Em) costs extra.
- Each beat is also checked on its own, for notes that aren't in the chord and for a bass that
  isn't. This keeps the changes on the right beat.
- The bass note a chord starts on counts for all of it.
- A chord holds through one beat of rest, not through two.

Use `AnalyzeSongInKey(notes, key)` to skip auto-detection and force a key.

#### Beats

When `bpm > 0` chords change on beats and last a quarter note at least. `windowSize`, `hopSize`
and `minimumChordDuration` are ignored.

[Analysis/BeatTracker.cs](Analysis/BeatTracker.cs) builds an onset envelope
from the note starts (amplitude × length, capped at one beat) and places the
beats with dynamic programming (Ellis 2007): each beat may land 0.8–1.25 periods
after the previous one, with a log-squared penalty for straying from the
nominal period. That finds the phase and follows a tempo that drifts. Low notes and
notes that weren't sounding just before count for more, that is where the harmony changes.
The tempo is passed to the
analyzer unrounded; `ChordDetect` only rounds what it returns.

Without a tempo (`bpm == 0`) a chord can change every `hopSize`, and lasts for `windowSize` or
`minimumChordDuration`, whichever is longer.

#### How accurate it is

`MusicalCorpusTests` plays 14 styles in all twelve keys, with missing, wrong and doubled notes
like a transcriber makes, and measures the share of the time where the chord is right. These are
synthetic notes: on a recording the transcription adds errors of its own.

| Style | Root and quality | Root |
| --- | --- | --- |
| Pop, minor keys, power chords, borrowed chords, secondary dominants, sus and altered | 97–100% | 98–100% |
| Broken chords | 94–96% | 98% |
| Pedal bass | 94% | 94% |
| Jazz with a walking bass | 82% | 84% |
| Alberti bass under a melody | 74% | 85% |

A melody with nothing under it gets chords too, the ones its notes suggest. Bar lines aren't
detected, so a Cmaj7 can turn into Em on a weak beat, after the C is gone from the bass.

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
| `ColourTonePenalty`, `SusPenalty` | `ChordDetector` consts | The same for sixths, ninths and sus chords. |
| `InKeyBonus`, `FunctionalBonus` | `KeyFit` consts | How strongly chords that fit the key are preferred. |
| `ChordChangePenalty`, `ForeignNotePenalty`, `ForeignBassPenalty` | `ChordProgressionDecoder` consts | How easily the chord changes. |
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
