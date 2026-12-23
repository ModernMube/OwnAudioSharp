using System;
using System.Collections.Generic;
using System.Linq;
using OwnaudioNET.Features.Extensions;
using OwnaudioNET.Features.OwnChordDetect.Analysis;
using OwnaudioNET.Features.OwnChordDetect.Evaluation;

namespace Ownaudio.OwnaudioNET.Tests.ChordDetect;

/// <summary>
/// Little songs with known chords, played the way people play them: strummed, picked, walked
/// under, with a melody on top. The notes come out as dirty as a transcriber's, with late onsets,
/// lost notes, overtone ghosts and a few wrong ones. Seeded, so every run sees the same songs.
/// </summary>
internal static class MusicalCorpus
{
    private const float Beat = 0.5f;

    /// <summary>
    /// Chord name in C or A minor, with how many beats it lasts.
    /// </summary>
    internal readonly record struct Step(string Name, int Beats);

    /// <summary>
    /// How one chord turns into notes. Gets the voicing, its first beat and its length.
    /// </summary>
    internal delegate void Player(Song song, int[] voicing, int beat, int beats);

    internal sealed record Style(string Name, Player Play, bool Melody, Step[][] Progressions);

    /// <summary>
    /// Notes of one song plus the truth behind them.
    /// </summary>
    internal sealed class Song
    {
        internal readonly List<Note> Notes = new List<Note>();
        internal readonly List<(float start, float end, ChordSymbol chord)> Truth = new List<(float, float, ChordSymbol)>();
        internal readonly Random Random;

        internal Song(int seed) { Random = new Random(seed); }

        internal void Add(float beat, float beats, int pitch, float amplitude = 0.7f)
        {
            Notes.Add(new Note(beat * Beat, (beat + beats) * Beat, pitch, amplitude, null));
        }
    }

    /// <summary>
    /// Bass note first, the way it would sit on a piano or a guitar.
    /// </summary>
    private static readonly Dictionary<string, int[]> _voicings = new Dictionary<string, int[]>
    {
        ["C"] = new[] { 36, 52, 55, 60 }, ["Dm"] = new[] { 38, 53, 57, 62 }, ["Em"] = new[] { 40, 52, 55, 59 },
        ["F"] = new[] { 41, 53, 57, 60 }, ["G"] = new[] { 43, 55, 59, 62 }, ["Am"] = new[] { 45, 52, 57, 60 },
        ["E"] = new[] { 40, 52, 56, 59 }, ["Fm"] = new[] { 41, 53, 56, 60 }, ["Bb"] = new[] { 46, 53, 58, 62 },
        ["Ab"] = new[] { 44, 51, 56, 60 }, ["Eb"] = new[] { 39, 51, 55, 58 }, ["D"] = new[] { 38, 54, 57, 62 },
        ["C#m"] = new[] { 37, 52, 56, 61 },
        ["E7"] = new[] { 40, 56, 59, 62 }, ["A7"] = new[] { 45, 55, 61, 64 }, ["D7"] = new[] { 38, 54, 57, 60 },
        ["G7"] = new[] { 43, 53, 59, 62 }, ["Dm7"] = new[] { 38, 53, 57, 60 }, ["Am7"] = new[] { 45, 55, 60, 64 },
        ["Cmaj7"] = new[] { 36, 52, 55, 59 }, ["Fmaj7"] = new[] { 41, 52, 57, 60 }, ["Bm7b5"] = new[] { 47, 53, 57, 62 },
        ["G7sus4"] = new[] { 43, 53, 60, 62 }, ["E7b9"] = new[] { 40, 56, 59, 62, 65 }, ["AmMaj7"] = new[] { 45, 56, 60, 64 },
        ["F#dim7"] = new[] { 42, 57, 60, 63 }, ["Db7"] = new[] { 37, 53, 56, 59 },
        ["C5"] = new[] { 36, 43, 48 }, ["F5"] = new[] { 41, 48, 53 }, ["G5"] = new[] { 43, 50, 55 },
        ["F/C"] = new[] { 36, 53, 57, 60 }, ["Bb/C"] = new[] { 36, 53, 58, 62 }, ["C/G"] = new[] { 43, 55, 60, 64 },
        ["F/G"] = new[] { 43, 53, 57, 60 }, ["Bb/D"] = new[] { 38, 53, 58, 62 }, ["C/D"] = new[] { 38, 55, 60, 64 },
        ["A5"] = new[] { 45, 52, 57 }, ["D5"] = new[] { 38, 45, 50 }, ["Bb5"] = new[] { 46, 53, 58 },
    };

    private static readonly int[] _cScale = { 60, 62, 64, 65, 67, 69, 71, 72, 74, 76, 77, 79 };

    private static Step[] _bars(string chords, int beats = 4)
    {
        return chords.Split(' ').Select(name => new Step(name, beats)).ToArray();
    }

    private static Step[] _mixed(string chords)
    {
        return chords.Split(' ').Select(c => c.Split(':')).Select(c => new Step(c[0], int.Parse(c[1]))).ToArray();
    }

    internal static readonly Style[] Styles =
    {
        new Style("pop strummed", _strum, true, new[] { _bars("C G Am F C G F C"), _bars("Am F C G Am F G Am"), _bars("C Em F G C Am Dm G") }),
        new Style("two chords a bar", _strum, true, new[] { _bars("C G Am F C G F G C Am Dm G C F G C", 2) }),
        new Style("quick turnarounds", _strum, false, new[] { _mixed("Am:6 G:1 F:1 Am:4 Dm:2 G:1 E:1 Am:7 G:1 F:3 G:1 Am:4"), _mixed("C:3 G:1 Am:3 G:1 F:2 C:1 G:1 C:4 F:3 G:1 C:4") }),
        new Style("minor key", _strum, true, new[] { _bars("Am Dm E Am F Dm E Am"), _bars("Am G F E Am Dm E7 Am") }),
        new Style("jazz walking bass", _walk, false, new[] { _bars("Dm7 G7 Cmaj7 A7 Dm7 G7 Cmaj7 Cmaj7"), _bars("Bm7b5 E7 Am7 Am7 Dm7 G7 Cmaj7 Fmaj7") }),
        new Style("power chords", _chug, false, new[] { _bars("C5 F5 G5 C5 A5 F5 G5 C5"), _bars("A5 C5 D5 F5 A5 C5 G5 A5") }),
        new Style("arpeggio, ringing", _pickRinging, false, new[] { _bars("C Am F G C Am Dm G"), _bars("Am F C G Am Dm E Am") }),
        new Style("arpeggio, dry", _pickDry, false, new[] { _bars("C Am F G C Am Dm G"), _bars("Am F C G Am Dm E Am") }),
        new Style("alberti", _alberti, true, new[] { _bars("C G C F C Dm G C"), _bars("C Am Dm G C F G C") }),
        new Style("borrowed chords", _strum, false, new[] { _bars("C Fm C G C Ab Bb C"), _bars("C Bb F C Eb F Fm C") }),
        new Style("secondary dominants", _strum, false, new[] { _bars("C E7 Am D7 G7 C A7 Dm G7 C"), _bars("C F F#dim7 G C D7 G C") }),
        new Style("sus and altered", _strum, false, new[] { _bars("Dm7 G7sus4 G7 C Dm7 G7sus4 G7 C"), _bars("Am AmMaj7 Am7 D7 Dm7 E7b9 Am Am") }),
        new Style("clear outsiders", _strum, false, new[] { _bars("C C#m C F C Db7 C G C") }),
        new Style("pedal bass", _strum, false, new[] { _bars("C F/C C Bb/C F C/G G C"), _bars("Dm Bb/D C/D Dm G F/G G C") }),
    };

    /// <summary>
    /// The style's progressions in all twelve keys. Another take is the same music with other mistakes.
    /// </summary>
    internal static IEnumerable<Song> SongsOf(Style style, int take = 0)
    {
        for (int p = 0; p < style.Progressions.Length; p++)
        {
            for (int key = 0; key < 12; key++)
                yield return _play(style, style.Progressions[p], key > 6 ? key - 12 : key, 100000 * take + 1000 * p + key);
        }
    }

    /// <summary>
    /// Share of the time where root and full quality are both right, and the same for the root alone.
    /// </summary>
    internal static (float exact, float root) Score(Style style, int take = 0)
    {
        float exact = 0f, root = 0f, total = 0f;

        foreach (var song in SongsOf(style, take))
        {
            var chords = new SongChordAnalyzer(confidence: 0.65f, bpm: 60f / Beat).AnalyzeSong(song.Notes);

            foreach (var (start, end, truth) in song.Truth)
            {
                total += end - start;

                foreach (var chord in chords)
                {
                    float overlap = Math.Min(end, chord.EndTime) - Math.Max(start, chord.StartTime);
                    if (overlap <= 0f) continue;

                    var symbol = ChordSymbol.ParseDetectorName(chord.ChordName);
                    if (symbol.RootPitchClass != truth.RootPitchClass) continue;

                    root += overlap;
                    if (symbol.Quality == truth.Quality) exact += overlap;
                }
            }
        }

        return (exact / total, root / total);
    }

    private static Song _play(Style style, Step[] progression, int transpose, int seed)
    {
        var clean = new Song(seed);
        var song = new Song(seed);
        int beat = 0;

        foreach (var step in progression)
        {
            var voicing = _voicings[step.Name];
            style.Play(clean, voicing, beat, step.Beats);
            if (style.Melody) _melody(clean, voicing, beat, step.Beats);

            var symbol = ChordSymbol.ParseDetectorName(step.Name);
            song.Truth.Add((beat * Beat, (beat + step.Beats) * Beat,
                new ChordSymbol((symbol.RootPitchClass + transpose + 12) % 12, symbol.Quality)));

            beat += step.Beats;
        }

        _transcribe(clean, song, transpose);
        return song;
    }

    /// <summary>
    /// What a note transcriber makes of it.
    /// </summary>
    private static void _transcribe(Song clean, Song song, int transpose)
    {
        var random = song.Random;

        foreach (var note in clean.Notes)
        {
            if (random.NextDouble() < 0.06) continue;

            float start = Math.Max(0f, note.StartTime + (float)(random.NextDouble() - 0.5) * 0.04f);
            float end = Math.Max(start + 0.08f, note.EndTime + (float)(random.NextDouble() - 0.5) * 0.06f);
            float amplitude = note.Amplitude * (0.7f + 0.5f * (float)random.NextDouble());
            int pitch = note.Pitch + transpose;

            song.Notes.Add(new Note(start, end, pitch, amplitude, null));

            if (random.NextDouble() < 0.10)
                song.Notes.Add(new Note(start, end, pitch + (random.Next(2) == 0 ? 12 : 19), amplitude * 0.4f, null));
            if (random.NextDouble() < 0.03)
                song.Notes.Add(new Note(start, start + 0.15f, random.Next(45, 80), amplitude * 0.5f, null));
        }
    }

    private static void _strum(Song song, int[] voicing, int beat, int beats)
    {
        for (int b = 0; b < beats; b++)
        {
            foreach (int pitch in voicing)
                song.Add(beat + b, 0.9f, pitch);
        }
    }

    private static void _chug(Song song, int[] voicing, int beat, int beats)
    {
        for (int half = 0; half < beats * 2; half++)
        {
            foreach (int pitch in voicing)
                song.Add(beat + half * 0.5f, 0.42f, pitch);
        }
    }

    /// <summary>
    /// Root, a chord tone, the fifth or so, then a semitone from below into whatever comes next.
    /// The comping only holds the upper notes.
    /// </summary>
    private static void _walk(Song song, int[] voicing, int beat, int beats)
    {
        int root = voicing[0];
        int[] line = { root, voicing[1] - 12, voicing[2] - 12, root - 1 };

        for (int b = 0; b < beats; b++)
            song.Add(beat + b, 0.9f, line[b % 4], 0.8f);

        foreach (int pitch in voicing.Skip(1))
        {
            song.Add(beat, 1.4f, pitch, 0.6f);
            song.Add(beat + 1.5f, 2.3f, pitch, 0.6f);
        }
    }

    private static void _pickRinging(Song song, int[] voicing, int beat, int beats)
    {
        _pick(song, voicing, beat, beats, true);
    }

    private static void _pickDry(Song song, int[] voicing, int beat, int beats)
    {
        _pick(song, voicing, beat, beats, false);
    }

    private static void _pick(Song song, int[] voicing, int beat, int beats, bool ringing)
    {
        int[] pattern = { 0, 2, 3, 1, 2, 1, 3, 2 };

        for (int half = 0; half < beats * 2; half++)
            song.Add(beat + half * 0.5f, ringing ? beats - half * 0.5f : 0.48f, voicing[pattern[half % 8]]);
    }

    /// <summary>
    /// Root, top, middle, top. The left hand of every other sonatina.
    /// </summary>
    private static void _alberti(Song song, int[] voicing, int beat, int beats)
    {
        int root = voicing[0] + 12;
        var upper = voicing.Select(p => root + (p - root + 48) % 12).Distinct().OrderBy(p => p).ToArray();
        int[] pattern = { root, upper[2], upper[1], upper[2] };

        for (int half = 0; half < beats * 2; half++)
            song.Add(beat + half * 0.5f, 0.48f, pattern[half % 4]);
    }

    /// <summary>
    /// Eighths that start every beat on a chord tone and step through the scale in between.
    /// </summary>
    private static void _melody(Song song, int[] voicing, int beat, int beats)
    {
        for (int b = 0; b < beats; b++)
        {
            int chordTone = voicing[song.Random.Next(1, voicing.Length)] + 12;
            song.Add(beat + b, 0.48f, chordTone, 0.75f);
            song.Add(beat + b + 0.5f, 0.48f, _cScale.OrderBy(p => Math.Abs(p - chordTone - 2)).First(), 0.75f);
        }
    }
}
