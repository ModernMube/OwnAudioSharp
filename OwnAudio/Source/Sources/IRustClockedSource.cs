using Ownaudio.Audio.Tracks;
using OwnaudioNET.Interfaces;

namespace OwnaudioNET.Sources;

/// <summary>
/// Native-backed sources that ride the shared timeline the way a file does (File/GroupSource):
/// a start offset, a content position that follows tempo, and a project position the master
/// clock is driven from. The mixer seeks, offsets and clocks them all through this one surface.
/// </summary>
internal interface IRustClockedSource : IMasterClockSource
{
    /// <summary>
    /// The native track rendering this source, null on legacy or before the backend exists.
    /// </summary>
    AudioTrack? RustTrack { get; }

    /// <summary>
    /// Project (wall clock) position: content divided by tempo, so a stretched source never runs
    /// the shared clock at its own content rate.
    /// </summary>
    double RustNativeRealPosition { get; }

    /// <summary>
    /// Right after a seek: the project position to count on from, where content over tempo isn't it.
    /// </summary>
    void RebaseRustNativeProject(double seconds);

    /// <summary>
    /// Puts the clock's network tempo trim onto the native track, from the mixer's control tick.
    /// </summary>
    void ApplyRustNativeSync();

    /// <summary>
    /// Arms a jump given in song (content) seconds on the native side, worked out to this source's
    /// own place (content less its start offset at the tempo). Back: the source's own frame of it,
    /// or null when the source cannot carry one out or the frames fall outside it.
    /// </summary>
    double? ArmRustNativeJump(ulong id, double atContent, double toContent);

    /// <summary>
    /// The same for a stop: at atContent the source fades out and stays silent until a seek. Back:
    /// its own frame, NaN when the moment falls outside the source (nothing there to stop), null
    /// when it cannot.
    /// </summary>
    double? ArmRustNativeStop(ulong id, double atContent);

    /// <summary>
    /// Called by Play on a track that has run out. The mixer sets it, only that knows whether
    /// the rest of the song is still going.
    /// </summary>
    Action? ReplayEnded { get; set; }

    /// <summary>
    /// A mixer seek has put a track that had run out back into the song. It plays on from there,
    /// or waits when the song is paused, or when Pause came after its end.
    /// </summary>
    void Revive(bool paused);

    /// <summary>
    /// Pause came after the end, so the next Play is the host resuming the song.
    /// </summary>
    bool PausedAtEnd { get; }

    /// <summary>
    /// The last seek went to our end or past it. We still say Playing for a moment, with nothing
    /// left to play.
    /// </summary>
    bool ParkedAtEnd { get; }

    /// <summary>
    /// The source's own content position, seconds — what an armed jump's frame is counted on.
    /// Past the end it still counts.
    /// </summary>
    double RustNativeContentPosition { get; }

    void DisarmRustNativeJump();

    /// <summary>
    /// Id of the last jump carried out, 0 for none.
    /// </summary>
    ulong RustNativeJumpTaken { get; }

    /// <summary>
    /// Id of the last jump whose moment came before the source was ready for it, so it did not
    /// happen; 0 for none.
    /// </summary>
    ulong RustNativeJumpMissed { get; }
}
