using FluentAssertions;
using OwnaudioNET.Features.Extensions;
using Xunit;

namespace Ownaudio.OwnaudioNET.Tests.ChordDetect;

/// <summary>
/// What the note transcribers promise ChordDetect: the BasicPitch rate and the labels on a note.
/// </summary>
public class NoteTranscriberTests
{
    [Fact]
    public void BasicPitch_transcriber_still_runs_at_22050()
    {
        using var transcriber = new BasicPitchTranscriber();

        transcriber.PreferredSampleRate.Should().Be(Constants.AUDIO_SAMPLE_RATE);
    }

    [Fact]
    public void Notes_carry_program_and_drum_labels()
    {
        var drum = new Note(0f, 0.01f, 36, 0.8f, null, 0, true);
        var bass = new Note(0f, 1f, 40, 0.9f, null, 33, false);

        drum.IsDrum.Should().BeTrue();
        bass.IsDrum.Should().BeFalse();
        bass.Program.Should().Be(33);
    }

    [Fact]
    public void Notes_from_the_old_constructor_are_pitched_and_unlabelled()
    {
        var note = new Note(0f, 1f, 60, 0.5f, null);

        note.Program.Should().Be(0);
        note.IsDrum.Should().BeFalse();
    }
}
