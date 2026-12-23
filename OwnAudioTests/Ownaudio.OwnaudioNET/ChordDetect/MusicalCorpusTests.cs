using System.Linq;
using FluentAssertions;
using OwnaudioNET.Features.OwnChordDetect.Analysis;
using OwnaudioNET.Features.OwnChordDetect.Evaluation;
using Xunit;
using Xunit.Abstractions;

namespace Ownaudio.OwnaudioNET.Tests.ChordDetect;

/// <summary>
/// Accuracy per playing style on <see cref="MusicalCorpus"/>. The floors sit a few points under
/// what we measured, so a change that costs one style shows up here even if the others gain.
/// </summary>
public sealed class MusicalCorpusTests
{
    private readonly ITestOutputHelper _output;

    public MusicalCorpusTests(ITestOutputHelper output)
    {
        _output = output;
    }

    /// <summary>
    /// exact is root and full quality right, root only the root. Both are shares of the time.
    /// </summary>
    [Theory]
    [InlineData("pop strummed", 0.94, 0.96)]
    [InlineData("two chords a bar", 0.93, 0.96)]
    [InlineData("quick turnarounds", 0.91, 0.94)]
    [InlineData("minor key", 0.95, 0.96)]
    [InlineData("jazz walking bass", 0.76, 0.77)]
    [InlineData("power chords", 0.96, 0.96)]
    [InlineData("arpeggio, ringing", 0.89, 0.94)]
    [InlineData("arpeggio, dry", 0.89, 0.94)]
    [InlineData("alberti", 0.67, 0.79)]
    [InlineData("borrowed chords", 0.94, 0.96)]
    [InlineData("secondary dominants", 0.93, 0.95)]
    [InlineData("sus and altered", 0.88, 0.95)]
    [InlineData("clear outsiders", 0.93, 0.96)]
    [InlineData("pedal bass", 0.90, 0.90)]
    public void Chords_PerStyle_StayAccurate(string name, double exactFloor, double rootFloor)
    {
        var (exact, root) = MusicalCorpus.Score(MusicalCorpus.Styles.Single(s => s.Name == name));
        _output.WriteLine($"{name}: exact {exact:P1}, root {root:P1}");

        exact.Should().BeGreaterThan((float)exactFloor);
        root.Should().BeGreaterThan((float)rootFloor);
    }

    /// <summary>
    /// Every song in every key. The notes alone got 77% of these right, with the chords and
    /// their cadences it is 97%.
    /// </summary>
    [Fact]
    public void Key_AcrossTheCorpus_IsMostlyRight()
    {
        int right = 0, total = 0;

        foreach (var style in MusicalCorpus.Styles)
        {
            int index = 0;
            foreach (var song in MusicalCorpus.SongsOf(style))
            {
                bool isMinor = style.Progressions[index / 12][0].Name.StartsWith('A');
                int tonic = (index % 12 + (isMinor ? 9 : 0)) % 12;
                index++;

                var analyzer = new SongChordAnalyzer(confidence: 0.65f, bpm: 120f);
                analyzer.AnalyzeSong(song.Notes);

                total++;
                var key = analyzer.DetectedKey!;
                if (key.IsMajor != isMinor && ChordSymbol.ParseDetectorName(key.KeyName).RootPitchClass == tonic) right++;
            }
        }

        _output.WriteLine($"{right} of {total}");
        ((double)right / total).Should().BeGreaterThan(0.92);
    }
}
