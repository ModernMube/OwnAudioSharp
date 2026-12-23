using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using OwnaudioNET.Features.Extensions;
using OwnaudioNET.Features.OwnChordDetect.Analysis;
using OwnaudioNET.Features.OwnChordDetect.Core;
using OwnaudioNET.Features.OwnChordDetect.Detectors;
using OwnaudioNET.Features.OwnChordDetect.Evaluation;
using Xunit;

namespace Ownaudio.OwnaudioNET.Tests.ChordDetect;

/// <summary>
/// What a musician would complain about: wrong spelling, chords that make no sense in the key,
/// and just as much a chord from outside the key that was clearly played and got corrected away.
/// </summary>
public sealed class MusicTheoryTests
{
    private static List<Note> _held(params int[] pitches) => _at(0f, 2f, pitches);

    private static List<Note> _at(float start, float end, params int[] pitches)
    {
        return pitches.Select(p => new Note(start, end, p, 0.8f, null)).ToList();
    }

    private static MusicalKey _key(string name)
    {
        return new MusicalKey(name, !name.EndsWith('m'), 0, 0,
            new[] { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" });
    }

    private static ChordAnalysis _analyze(string key, params int[] pitches)
    {
        var detector = new ChordDetector(DetectionMode.KeyAware);
        detector.SetKey(_key(key));
        return detector.AnalyzeChord(_held(pitches));
    }

    /// <summary>
    /// Four strums per chord at 120.
    /// </summary>
    private static List<TimedChord> _song(params int[][] chords)
    {
        var notes = new List<Note>();
        for (int beat = 0; beat < chords.Length * 4; beat++)
            notes.AddRange(_at(beat * 0.5f, beat * 0.5f + 0.45f, chords[beat / 4]));

        return new SongChordAnalyzer(confidence: 0.65f, bpm: 120f).AnalyzeSong(notes);
    }

    [Theory]
    [InlineData("C", "Bb", new[] { 46, 58, 62, 65 }, "Bb D F")]
    [InlineData("C", "Ab", new[] { 44, 60, 63, 68 }, "Ab C Eb")]
    [InlineData("C", "Fm", new[] { 41, 56, 60, 65 }, "F Ab C")]
    [InlineData("C", "C7", new[] { 36, 64, 67, 70 }, "C E G Bb")]
    [InlineData("C", "Db7", new[] { 37, 65, 68, 71 }, "Db F Ab Cb")]
    [InlineData("C", "C#dim7", new[] { 37, 64, 67, 70 }, "C# E G Bb")]
    [InlineData("C", "F#dim7", new[] { 42, 57, 60, 63 }, "F# A C Eb")]
    [InlineData("Dm", "A7", new[] { 45, 61, 64, 67 }, "A C# E G")]
    [InlineData("Dm", "A7/C#", new[] { 37, 57, 64, 67, 69 }, "A C# E G")]
    [InlineData("Gm", "D7", new[] { 38, 54, 57, 60 }, "D F# A C")]
    [InlineData("Am", "G#dim7", new[] { 44, 59, 62, 65 }, "G# B D F")]
    [InlineData("Eb", "Abm", new[] { 44, 59, 63, 68 }, "Ab Cb Eb")]
    [InlineData("E", "G#7", new[] { 44, 60, 63, 66 }, "G# B# D# F#")]
    [InlineData("Eb", "Em", new[] { 40, 55, 59, 64 }, "E G B")]
    public void Spelling_FollowsTheChordAndItsPlaceInTheKey(string key, string name, int[] pitches, string notes)
    {
        var analysis = _analyze(key, pitches);

        analysis.ChordName.Should().Be(name);
        string.Join(" ", analysis.NoteNames).Should().Be(notes);
    }

    [Theory]
    [InlineData("C5", new[] { 36, 43, 48 })]
    [InlineData("G7sus4", new[] { 43, 60, 62, 65 })]
    [InlineData("Dm7", new[] { 38, 53, 60 })]
    [InlineData("C7", new[] { 36, 64, 70 })]
    [InlineData("AmMaj7", new[] { 45, 60, 64, 68 })]
    [InlineData("E7b9", new[] { 40, 56, 59, 62, 65 })]
    [InlineData("C69", new[] { 36, 64, 67, 69, 74 })]
    [InlineData("C6", new[] { 36, 64, 67, 69 })]
    [InlineData("Cadd9", new[] { 36, 64, 67, 74 })]
    [InlineData("Csus4", new[] { 36, 65, 67, 72 })]
    [InlineData("C/E", new[] { 40, 60, 64, 67 })]
    [InlineData("F/G", new[] { 43, 65, 69, 72 })]
    [InlineData("C/D", new[] { 38, 60, 64, 67 })]
    public void AnalyzeChord_NamesWhatIsPlayed(string name, int[] pitches)
    {
        _analyze("C", pitches).ChordName.Should().Be(name);
    }

    /// <summary>
    /// Clearly played chords in every quality on every root. None of them may be bent to the key,
    /// however far away they are.
    /// </summary>
    [Fact]
    public void AnalyzeChord_FarFromTheKey_IsStillReported()
    {
        var shapes = new Dictionary<string, int[]>
        {
            [""] = new[] { 0, 16, 19 }, ["m"] = new[] { 0, 15, 19 }, ["7"] = new[] { 0, 16, 19, 22 },
            ["m7"] = new[] { 0, 15, 19, 22 }, ["maj7"] = new[] { 0, 16, 19, 23 }, ["dim"] = new[] { 0, 15, 18 },
            ["m7b5"] = new[] { 0, 15, 18, 22 }, ["dim7"] = new[] { 0, 15, 18, 21 }, ["aug"] = new[] { 0, 16, 20 },
        };

        foreach (string key in new[] { "C", "F#", "Am", "Ebm" })
        {
            foreach (var (suffix, shape) in shapes)
            {
                for (int root = 36; root < 48; root++)
                {
                    string name = _analyze(key, shape.Select(i => root + i).ToArray()).ChordName;

                    ChordSymbol.ParseDetectorName(name).Should().Be(
                        new ChordSymbol(root % 12, ChordSymbol.ParseDetectorName("C" + suffix).Quality), $"{name} in {key}");
                }
            }
        }
    }

    /// <summary>
    /// The same inside a song that is plainly in C.
    /// </summary>
    [Fact]
    public void AnalyzeSong_OutsidersInC_Stay()
    {
        var chords = _song(
            new[] { 36, 52, 55, 60 }, new[] { 37, 52, 56, 61 }, new[] { 36, 52, 55, 60 }, new[] { 44, 51, 56, 60, 66 },
            new[] { 43, 55, 59, 62 }, new[] { 42, 57, 60, 63 }, new[] { 43, 55, 59, 62 }, new[] { 36, 52, 55, 60 });

        chords.Select(c => c.ChordName).Should().Equal("C", "C#m", "C", "Ab7", "G", "F#dim7", "G", "C");
    }

    /// <summary>
    /// When the notes leave it open the key decides: B, D and F on their own are the vii of C,
    /// and the chord doesn't lose to a stranger.
    /// </summary>
    [Fact]
    public void KeyFit_RanksInKeyOverFunctionalOverForeign()
    {
        var fit = new KeyFit(_key("C"));

        fit.BonusOf(new[] { 2, 5, 9 }).Should().Be(KeyFit.InKeyBonus);

        fit.BonusOf(new[] { 4, 8, 11, 2 }).Should().Be(KeyFit.FunctionalBonus, "E7 leads to Am");
        fit.BonusOf(new[] { 5, 8, 0 }).Should().Be(KeyFit.FunctionalBonus, "Fm is borrowed from C minor");
        fit.BonusOf(new[] { 1, 5, 8, 11 }).Should().Be(KeyFit.FunctionalBonus, "Db7 stands in for G7");
        fit.BonusOf(new[] { 1, 4, 7, 10 }).Should().Be(KeyFit.FunctionalBonus, "C#dim7 leads to Dm");

        fit.BonusOf(new[] { 1, 4, 8 }).Should().Be(0f, "C#m has no business here");
        new KeyFit(_key("Am")).BonusOf(new[] { 4, 8, 11, 2 }).Should().Be(KeyFit.InKeyBonus, "E7 is the V of A minor");
    }

    /// <summary>
    /// A flat key gets its flat name. C# major has seven sharps, Db five flats.
    /// </summary>
    [Theory]
    [InlineData(1, true, "Db")]
    [InlineData(11, true, "B")]
    [InlineData(6, true, "F#")]
    [InlineData(10, false, "Bbm")]
    [InlineData(3, false, "Ebm")]
    [InlineData(8, false, "G#m")]
    public void DetectKey_TakesTheNameWithFewerAccidentals(int tonic, bool isMajor, string name)
    {
        int third = isMajor ? 4 : 3;
        var notes = new List<Note>();
        notes.AddRange(_at(0f, 4f, 60 + tonic, 60 + tonic + third, 60 + tonic + 7));
        notes.AddRange(_at(4f, 6f, 60 + tonic + 5, 60 + tonic + 5 + third, 60 + tonic + 12));
        notes.AddRange(_at(6f, 8f, 60 + tonic + 7, 60 + tonic + 11, 60 + tonic + 14));

        new KeyDetector().DetectKey(notes).KeyName.Should().Be(name);
    }

    /// <summary>
    /// Power chords all the way stay power chords.
    /// </summary>
    [Fact]
    public void AnalyzeSong_PowerChords_KeepTheirName()
    {
        var chords = _song(new[] { 36, 43, 48 }, new[] { 41, 48, 53 }, new[] { 43, 50, 55 }, new[] { 36, 43, 48 });

        chords.Select(c => c.ChordName).Should().Equal("C5", "F5", "G5", "C5");
    }

    /// <summary>
    /// A bar without the third in the middle of a C is still that C, and the notes of the chord
    /// come from all of it.
    /// </summary>
    [Fact]
    public void AnalyzeSong_PowerChordNextToItsTriad_JoinsIt()
    {
        var chords = _song(new[] { 36, 43, 48 }, new[] { 36, 52, 55, 60 }, new[] { 41, 53, 57, 60 });

        chords.Select(c => c.ChordName).Should().Equal("C", "F");
        chords[0].StartTime.Should().Be(0f);
        chords[0].Notes.Should().Equal("C", "E", "G");
    }

    /// <summary>
    /// One note at a time. No beat has a whole chord in it.
    /// </summary>
    [Fact]
    public void AnalyzeSong_BrokenChords_AreHeardAsChords()
    {
        int[][] chords = { new[] { 48, 52, 55 }, new[] { 45, 48, 52 }, new[] { 41, 45, 48 }, new[] { 43, 47, 50 } };
        var notes = new List<Note>();

        for (int i = 0; i < 32; i++)
        {
            var chord = chords[i / 8];
            int[] pattern = { chord[0], chord[2], chord[1] + 12, chord[2] };
            notes.AddRange(_at(i * 0.25f, i * 0.25f + 0.24f, pattern[i % 4]));
        }

        var found = new SongChordAnalyzer(confidence: 0.65f, bpm: 120f).AnalyzeSong(notes);

        found.Select(c => c.ChordName).Should().Equal("C", "Am", "F", "G");
    }

    /// <summary>
    /// The pianist leaves the root to the bass, and the bass walks off after one beat.
    /// </summary>
    [Fact]
    public void AnalyzeSong_WalkingBassUnderRootlessChords_KeepsTheRoot()
    {
        var notes = new List<Note>();
        void bar(float start, int[] bass, params int[] chord)
        {
            for (int b = 0; b < 4; b++)
                notes.AddRange(_at(start + b * 0.5f, start + b * 0.5f + 0.45f, bass[b]));
            notes.AddRange(_at(start, start + 1.9f, chord));
        }

        bar(0f, new[] { 38, 41, 45, 44 }, 53, 57, 60);
        bar(2f, new[] { 43, 47, 50, 49 }, 53, 59, 62);
        bar(4f, new[] { 36, 40, 43, 36 }, 52, 55, 59);
        bar(6f, new[] { 36, 40, 43, 36 }, 52, 55, 59);

        var analyzer = new SongChordAnalyzer(confidence: 0.65f, bpm: 120f);

        analyzer.AnalyzeSong(notes).Select(c => c.ChordName).Should().Equal("Dm7", "G7", "Cmaj7");
        analyzer.DetectedKey!.KeyName.Should().Be("C");
    }

    /// <summary>
    /// The bass stays, the chords over it move. They change where the hands do and not a beat late.
    /// </summary>
    [Fact]
    public void AnalyzeSong_PedalBass_ChangesOnTheRightBeat()
    {
        var chords = _song(
            new[] { 36, 52, 55, 60 }, new[] { 36, 53, 57, 60 }, new[] { 36, 52, 55, 60 }, new[] { 43, 53, 57, 60 },
            new[] { 43, 55, 59, 62 });

        chords.Select(c => c.ChordName).Should().Equal("C", "F/C", "C", "F/G", "G");
        for (int i = 1; i < chords.Count; i++)
            chords[i].StartTime.Should().BeApproximately(i * 2f, 0.05f);
    }

    /// <summary>
    /// A single note isn't a chord, not even a long one.
    /// </summary>
    [Fact]
    public void AnalyzeSong_LoneNote_NamesNothing()
    {
        new SongChordAnalyzer(bpm: 120f).AnalyzeSong(_at(0f, 4f, 60)).Should().BeEmpty();
    }

    /// <summary>
    /// A beat of rest belongs to the chord around it, two bars of it don't.
    /// </summary>
    [Fact]
    public void AnalyzeSong_Rests_ShortOnesAreHeldLongOnesAreNot()
    {
        var notes = new List<Note>();
        foreach (int beat in new[] { 0, 1, 2, 4, 5, 6, 7, 16, 17, 18, 19 })
            notes.AddRange(_at(beat * 0.5f, beat * 0.5f + 0.5f, 48, 52, 55));

        var chords = new SongChordAnalyzer(bpm: 120f).AnalyzeSong(notes);

        chords.Select(c => c.ChordName).Should().Equal("C", "C");
        chords[0].EndTime.Should().BeApproximately(4f, 0.05f);
        chords[1].StartTime.Should().BeApproximately(8f, 0.05f);
    }

    /// <summary>
    /// Realtime names have no key to go by, a plain triad has to come out alone all the same.
    /// </summary>
    [Fact]
    public void OptimizedMode_PlainTriads_AreNotAmbiguous()
    {
        for (int root = 48; root < 60; root++)
        {
            foreach (int third in new[] { 3, 4 })
            {
                var analysis = new OptimizedChordDetector().AnalyzeChord(_held(root - 12, root, root + third, root + 7));
                analysis.IsAmbiguous.Should().BeFalse(analysis.ChordName);
            }
        }
    }

    [Fact]
    public void ParseDetectorName_KnowsTheNewNamesAndTheSeparator()
    {
        ChordSymbol.ParseDetectorName("C5").Quality.Should().Be(ChordQuality.Power);
        ChordSymbol.ParseDetectorName("G7sus4/D").Quality.Should().Be(ChordQuality.Dominant7Sus4);
        ChordSymbol.ParseDetectorName("Am7 | C6").Should().Be(new ChordSymbol(9, ChordQuality.Minor7));
    }
}
