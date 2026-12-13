using System;
using System.Runtime.InteropServices;

namespace Ownaudio.Native.RustAudio.Interop;

/// <summary>
/// Mixer and track P/Invokes: lifecycle, transport, params and the various source kinds.
/// 0 is ok, anything else is an error code.
/// </summary>
internal static partial class OwnAudioNative
{
    #region Mixer lifecycle

    /// <summary>
    /// Makes a multi track mixer, handle in outMixer.
    /// </summary>
    /// <param name="sampleRate">Hz</param>
    /// <param name="channels">1 mono, 2 stereo</param>
    /// <param name="outMixer"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_create(
        float sampleRate,
        ushort channels,
        out IntPtr outMixer);

    /// <summary>
    /// Drops the mixer and everything it owns. Zero handle is fine.
    /// </summary>
    /// <param name="mixer"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial void ownaudio_v1_mixer_destroy(IntPtr mixer);

    /// <summary>
    /// Starts every track at once against the shared clock.
    /// </summary>
    /// <param name="mixer"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_play_all(IntPtr mixer);

    /// <summary>
    /// Pauses every track at once.
    /// </summary>
    /// <param name="mixer"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_pause_all(IntPtr mixer);

    /// <summary>
    /// Stops every track at once.
    /// </summary>
    /// <param name="mixer"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_stop_all(IntPtr mixer);

    /// <summary>
    /// Master gain over the summed mix, linear, 1.0 unity and 0.0 silence. Ramped on the audio thread.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="gain"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_set_master_gain(IntPtr mixer, float gain);

    /// <summary>
    /// Master pan, -1 hard left, 0 center, +1 hard right. Equal power law normalized to unity in the
    /// middle, clamped and ramped.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="pan"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_set_master_pan(IntPtr mixer, float pan);

    /// <summary>
    /// Last measured master peaks, absolute and post gain. Mono mixer reports the same on both.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="outLeft"></param>
    /// <param name="outRight"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_get_master_peaks(
        IntPtr mixer,
        out float outLeft,
        out float outRight);

    /// <summary>
    /// Holds every gated track after a seek or a start until all of them have their source
    /// ready, then lets them go on one block.
    /// </summary>
    /// <param name="mixer"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_arm_resume_gate(IntPtr mixer);

    /// <summary>
    /// The gate's last release, once. released is 1 when it let go since the previous call.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_take_resume_gate_report(
        IntPtr mixer,
        out int released,
        out ulong heldFrames,
        out int gaveUp);

    /// <summary>
    /// Starts tapping the master output into a ring so the control thread can write it out somewhere.
    /// Overflow just gets dropped, a lazy reader never stalls the render.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="capacitySamples">ring size in interleaved samples</param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_capture_start(IntPtr mixer, nuint capacitySamples);

    /// <summary>
    /// Drains up to len samples out of the capture ring. Single consumer, so never run it next to
    /// capture_stop on another thread.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="outBuffer"></param>
    /// <param name="len">max samples to take</param>
    /// <param name="outRead">how many we actually got</param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static unsafe partial int ownaudio_v1_mixer_capture_read(
        IntPtr mixer,
        float* outBuffer,
        nuint len,
        out nuint outRead);

    /// <summary>
    /// Stops the capture and drops the read side. Fine to call when nothing is running.
    /// </summary>
    /// <param name="mixer"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_capture_stop(IntPtr mixer);

    #endregion

    #region Effect chain tap

    /// <summary>
    /// Taps the audio on both sides of a track's effect chain. Capacity is per side, in interleaved
    /// samples — a few blocks is plenty, an analyzer has no use for stale audio.
    /// </summary>
    /// <param name="capacitySamples">ring size per side</param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_fx_tap_start(
        IntPtr mixer,
        IntPtr track,
        nuint capacitySamples);

    /// <summary>
    /// Drains a chunk out of both tap rings. Both buffers get the same count back, so index i is the
    /// same instant of audio on either side.
    /// </summary>
    /// <param name="outRead">how many samples landed in each buffer</param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static unsafe partial int ownaudio_v1_track_fx_tap_read(
        IntPtr mixer,
        IntPtr track,
        float* preOut,
        float* postOut,
        nuint len,
        out nuint outRead);

    /// <summary>
    /// Stops the track tap and drops the read sides. No-op when nothing is tapping.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="track"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_fx_tap_stop(IntPtr mixer, IntPtr track);

    /// <summary>
    /// Same tap around the master chain, so it sees the summed mix. Sits ahead of the master gain
    /// and pan.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="capacitySamples"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_master_fx_tap_start(
        IntPtr mixer,
        nuint capacitySamples);

    /// <summary>
    /// Master side of the tap read.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static unsafe partial int ownaudio_v1_mixer_master_fx_tap_read(
        IntPtr mixer,
        float* preOut,
        float* postOut,
        nuint len,
        out nuint outRead);

    /// <summary>
    /// Master side of the tap stop.
    /// </summary>
    /// <param name="mixer"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_master_fx_tap_stop(IntPtr mixer);

    #endregion

    #region Track lifecycle

    /// <summary>
    /// New track on the mixer, handle in outTrack.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="outTrack"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_create(
        IntPtr mixer,
        out IntPtr outTrack);

    /// <summary>
    /// Handle only, the track stays in the mixer. Zero handle is fine.
    /// </summary>
    /// <param name="track"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial void ownaudio_v1_track_destroy(IntPtr track);

    /// <summary>
    /// Takes the track out of the mixer.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="track"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_remove(IntPtr mixer, IntPtr track);

    #endregion

    #region Track transport

    /// <summary>Play or resume.</summary>
    /// <param name="track"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_play(IntPtr track);

    /// <summary>Pause, position stays where it was.</summary>
    /// <param name="track"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_pause(IntPtr track);

    /// <summary>Stop and rewind to zero.</summary>
    /// <param name="track"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_stop(IntPtr track);

    /// <summary>Jumps to an absolute sample position.</summary>
    /// <param name="track"></param>
    /// <param name="samplePosition"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_seek(IntPtr track, ulong samplePosition);

    #endregion

    #region Track position

    /// <summary>
    /// Output frames rendered since the last position reset, so wall clock time.
    /// </summary>
    /// <param name="track"></param>
    /// <param name="outFrames"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_get_rendered_frames(IntPtr track, out ulong outFrames);

    /// <summary>
    /// Content frames on the source timeline instead, this one integrates the per block tempo.
    /// That's what a file source reports as its Position, same as the old chain did.
    /// </summary>
    /// <param name="track"></param>
    /// <param name="outFrames"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_get_rendered_content_frames(IntPtr track, out double outFrames);

    /// <summary>
    /// Last measured peaks of this track's own post effect, post gain contribution. Mono gives the
    /// same on both channels.
    /// </summary>
    /// <param name="track"></param>
    /// <param name="outLeft"></param>
    /// <param name="outRight"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_get_peaks(
        IntPtr track,
        out float outLeft,
        out float outRight);

    /// <summary>
    /// Zeroes the rendered frame counter.
    /// </summary>
    /// <param name="track"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_reset_position(IntPtr track);

    #endregion

    #region Track parameters

    /// <summary>Track gain, linear amplitude, 1.0 is unity.</summary>
    /// <param name="track"></param>
    /// <param name="gain"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_set_gain(IntPtr track, float gain);

    /// <summary>
    /// Track pan, -1 to +1, equal power and normalized to unity at center.
    /// </summary>
    /// <param name="track"></param>
    /// <param name="pan"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_set_pan(IntPtr track, float pan);

    /// <summary>Tempo ratio, 1.0 normal, range is 0.25 to 4.0.</summary>
    /// <param name="track"></param>
    /// <param name="ratio"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_set_tempo(IntPtr track, float ratio);

    /// <summary>Pitch shift in semitones, -24 to +24.</summary>
    /// <param name="track"></param>
    /// <param name="semitones"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_set_pitch(IntPtr track, float semitones);

    /// <summary>
    /// Nails the soundtouch stage on for the whole track life so it goes through the stretcher from the
    /// very first block even at unity, instead of switching in from the zero latency bypass later.
    /// Tempo/pitch capable sources set this once when they bind, otherwise the first tempo change
    /// clicks, comb filters and drifts the track out of sync.
    /// </summary>
    /// <param name="track"></param>
    /// <param name="enabled">nonzero pins it on</param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_set_stretch_always_on(IntPtr track, int enabled);

    /// <summary>Mute, 0.0 off and 1.0 on.</summary>
    /// <param name="track"></param>
    /// <param name="muted"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_set_mute(IntPtr track, float muted);

    /// <summary>
    /// How many output frames the track emits as silence before it starts pulling its source, so its
    /// entry is delayed sample accurately against the shared clock. 0 clears it.
    /// </summary>
    /// <param name="track"></param>
    /// <param name="frames"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_set_start_delay_frames(IntPtr track, ulong frames);

    /// <summary>
    /// 1 (default): the resume gate holds the track after a seek. 0: it is left alone, a live input.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_set_gated(IntPtr track, int gated);

    /// <summary>
    /// 0: the session's play/pause/stop-all calls pass the track by. 1 (default): they move it.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_set_follows_transport(IntPtr track, int follows);

    /// <summary>
    /// Project frames the track's source jumped by since the last position reset.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_get_jump_shift_frames(IntPtr track, out long frames);

    /// <summary>
    /// Per track channel routing: source channel i lands on physical output map[i], and any output
    /// the map doesn't name gets nothing from this track. len 0 clears the routing.
    /// </summary>
    /// <param name="track"></param>
    /// <param name="map">first zero based output channel index</param>
    /// <param name="len">how many source channels the map covers</param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_set_output_channel_map(
        IntPtr track,
        in uint map,
        nuint len);

    /// <summary>
    /// Drops the routing, back to the straight i to i mix.
    /// </summary>
    /// <param name="track"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_clear_output_channel_map(IntPtr track);

    /// <summary>
    /// Destination indexed routing: bus channel dst takes source channel map[dst] at gain[dst],
    /// negative means nothing. Two destinations may name the same source, that's the fan out.
    /// </summary>
    /// <param name="map">first source channel index, one per bus channel</param>
    /// <param name="gain">first linear gain, or null ref for unity</param>
    /// <param name="len">how many bus channels the route covers, 0 clears it</param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_set_output_route(
        IntPtr track,
        in int map,
        in float gain,
        nuint len);

    /// <summary>
    /// Drops the destination indexed route.
    /// </summary>
    /// <param name="track"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_clear_output_route(IntPtr track);

    /// <summary>
    /// The width the track decodes, stretches and effects at, independent of the bus. 0 follows
    /// the bus, which is what everyone got before this existed.
    /// </summary>
    /// <param name="track"></param>
    /// <param name="channels"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_set_source_channels(IntPtr track, ushort channels);

    /// <summary>
    /// Confines the master chain, gain and pan to these bus channels. Everything outside reaches
    /// the driver as mixed, so a direct out stays clean. len 0 gives the whole bus back.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="channels">first zero based bus channel index</param>
    /// <param name="len"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_set_master_channel_scope(
        IntPtr mixer,
        in uint channels,
        nuint len);

    #endregion

    #region Shared capture bridge

    /// <summary>
    /// Opens the input device once at its full physical width, handle in outCapture. Every live
    /// track then taps this one stream instead of opening its own - on ASIO that's the only way.
    /// Starts paused.
    /// </summary>
    /// <param name="engine"></param>
    /// <param name="deviceName">null for the default</param>
    /// <param name="sampleRate">Hz</param>
    /// <param name="bufferFrames">0 lets the engine pick</param>
    /// <param name="outCapture"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ownaudio_v1_capture_open(
        IntPtr engine,
        string? deviceName,
        uint sampleRate,
        uint bufferFrames,
        out IntPtr outCapture);

    /// <summary>
    /// How many physical capture channels the bridge actually opened.
    /// </summary>
    /// <param name="capture"></param>
    /// <param name="outChannels"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_capture_channel_count(IntPtr capture, out ushort outChannels);

    /// <summary>
    /// Hangs a track off the bridge: capture channel map[i] becomes the track's channel i. Also
    /// sets the track's own width to len. Attaching again replaces the map, that's a live reroute.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="track"></param>
    /// <param name="capture"></param>
    /// <param name="map">first zero based capture channel index</param>
    /// <param name="len">track side channel count</param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_attach_capture(
        IntPtr mixer,
        IntPtr track,
        IntPtr capture,
        in uint map,
        nuint len);

    /// <summary>
    /// Stops feeding this track from the bridge, it just underruns into silence afterwards.
    /// </summary>
    /// <param name="capture"></param>
    /// <param name="track"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_detach_capture(IntPtr capture, IntPtr track);

    /// <summary>
    /// Starts or resumes capture for every attached tap.
    /// </summary>
    /// <param name="capture"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_capture_play(IntPtr capture);

    /// <summary>
    /// Pauses capture, whatever is already in the rings still plays out.
    /// </summary>
    /// <param name="capture"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_capture_pause(IntPtr capture);

    /// <summary>
    /// Device side peaks over the first two physical channels.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_capture_get_peaks(
        IntPtr capture,
        out float outLeft,
        out float outRight);

    /// <summary>
    /// Error kind and monotonic error count the backend recorded on the capture stream.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_capture_get_error_state(
        IntPtr capture,
        out uint outKind,
        out ulong outCount);

    /// <summary>
    /// Closes the bridge and releases the stream. Zero handle is fine.
    /// </summary>
    /// <param name="capture"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial void ownaudio_v1_capture_close(IntPtr capture);

    #endregion

    #region Track source feed

    /// <summary>
    /// Lock free ring feeding the track, the write side handle comes back in outSource.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="track"></param>
    /// <param name="capacitySamples">interleaved f32 samples, sampleRate * channels * latencySeconds</param>
    /// <param name="outSource"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_set_ring_source(
        IntPtr mixer,
        IntPtr track,
        nuint capacitySamples,
        out IntPtr outSource);

    /// <summary>
    /// Pushes interleaved f32 into the feed. Rt safe and never blocks, a full ring simply takes less.
    /// </summary>
    /// <param name="source"></param>
    /// <param name="samples">first sample to push</param>
    /// <param name="sampleCount"></param>
    /// <param name="outWritten">how many samples actually landed there</param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_source_write(
        IntPtr source,
        in float samples,
        nuint sampleCount,
        out nuint outWritten);

    /// <summary>
    /// Room left in the ring right now, in samples.
    /// </summary>
    /// <param name="source"></param>
    /// <param name="outFree"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_source_free_samples(
        IntPtr source,
        out nuint outFree);

    /// <summary>
    /// Drops the track's source, it goes silent.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="track"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_clear_source(IntPtr mixer, IntPtr track);

    /// <summary>
    /// Kills the write handle and its ring producer. Zero handle is fine.
    /// </summary>
    /// <param name="source"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial void ownaudio_v1_track_source_destroy(IntPtr source);

    #endregion

    #region File-backed track source

    /// <summary>
    /// Opens a file and puts a decoding source on the track. Decode and resample happen on a native
    /// prefetch thread and feed the track straight from the audio thread, no managed pump anywhere.
    /// Looping and eof are native too, poll them through the returned handle.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="track"></param>
    /// <param name="path">utf8 path</param>
    /// <param name="targetSampleRate">0 keeps the source rate</param>
    /// <param name="targetChannels">0 keeps the source layout</param>
    /// <param name="prefetchFrames">ring capacity in frames, 0 takes the default</param>
    /// <param name="outSource"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ownaudio_v1_track_open_file(
        IntPtr mixer,
        IntPtr track,
        string path,
        uint targetSampleRate,
        uint targetChannels,
        nuint prefetchFrames,
        out IntPtr outSource);

    /// <summary>Seamless looping on the file source.</summary>
    /// <param name="source"></param>
    /// <param name="enabled">nonzero loops, zero stops at eof</param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_file_source_set_loop(IntPtr source, byte enabled);

    /// <summary>
    /// 1 when the file ran out and isn't looping, 0 while it still has something.
    /// </summary>
    /// <param name="source"></param>
    /// <param name="outFinished"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_file_source_is_finished(IntPtr source, out byte outFinished);

    /// <summary>
    /// How long the last round of a loop was, output frames. 0 before the first one is over.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_file_source_get_round_frames(IntPtr source, out ulong outFrames);

    /// <summary>Asks for a seek, position is in output frames.</summary>
    /// <param name="source"></param>
    /// <param name="framePosition"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_file_source_seek(IntPtr source, ulong framePosition);

    /// <summary>Kills the file source handle. Zero handle is fine.</summary>
    /// <param name="source"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial void ownaudio_v1_file_source_destroy(IntPtr source);

    /// <summary>
    /// Copies an interleaved f32 buffer into native memory and serves the track from there. The copy
    /// happens once on the control thread, never on the audio path, and after that the managed side is
    /// only a remote control. Looping and eof are handled natively.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="track"></param>
    /// <param name="samples">first interleaved f32 sample</param>
    /// <param name="sampleCount">frames * channels</param>
    /// <param name="channels"></param>
    /// <param name="loopEnabled"></param>
    /// <param name="outSource"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_open_memory(
        IntPtr mixer,
        IntPtr track,
        in float samples,
        nuint sampleCount,
        uint channels,
        byte loopEnabled,
        out IntPtr outSource);

    /// <summary>Seamless looping on the memory source.</summary>
    /// <param name="source"></param>
    /// <param name="enabled"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_memory_source_set_loop(IntPtr source, byte enabled);

    /// <summary>
    /// 1 when the buffer ran out and isn't looping.
    /// </summary>
    /// <param name="source"></param>
    /// <param name="outFinished"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_memory_source_is_finished(IntPtr source, out byte outFinished);

    /// <summary>Seek on the memory source, output frames.</summary>
    /// <param name="source"></param>
    /// <param name="framePosition"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_memory_source_seek(IntPtr source, ulong framePosition);

    /// <summary>Kills the memory source handle.</summary>
    /// <param name="source"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial void ownaudio_v1_memory_source_destroy(IntPtr source);

    /// <summary>
    /// Loads a file for groups, independent of any track. Short files decode into memory inside
    /// this call, longer ones are only probed and stream once placed.
    /// </summary>
    /// <param name="path">utf8 path</param>
    /// <param name="sampleRate">decode rate, has to match the groups it goes on</param>
    /// <param name="channels">decode width, has to match the groups it goes on</param>
    /// <param name="memoryMaxFrames">memory up to this length, stream above it</param>
    /// <param name="outClip"></param>
    /// <param name="outLengthFrames"></param>
    /// <param name="outInMemory">1 memory, 0 streamed</param>
    [LibraryImport(NativeLibraryLoader.LogicalName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ownaudio_v1_group_clip_open(
        string path,
        uint sampleRate,
        uint channels,
        ulong memoryMaxFrames,
        out IntPtr outClip,
        out ulong outLengthFrames,
        out byte outInMemory);

    /// <summary>Kills a clip handle, groups it sits on keep playing it. Zero handle is fine.</summary>
    /// <param name="clip"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial void ownaudio_v1_group_clip_destroy(IntPtr clip);

    /// <summary>
    /// Puts an empty group on the track: clips laid out on one content timeline, summed into this
    /// single track so they share its stretch, effects, gain, pan and route.
    /// </summary>
    /// <param name="mixer"></param>
    /// <param name="track"></param>
    /// <param name="sampleRate">every placed clip decodes to this, pass the session rate</param>
    /// <param name="channels">every placed clip decodes to this width</param>
    /// <param name="outSource"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_open_group(
        IntPtr mixer,
        IntPtr track,
        uint sampleRate,
        uint channels,
        out IntPtr outSource);

    /// <summary>
    /// Places a loaded clip on the group timeline. A memory clip only shares its buffer.
    /// </summary>
    /// <param name="source"></param>
    /// <param name="clip"></param>
    /// <param name="startFrame">clip start on the content timeline</param>
    /// <param name="outId">placement id to move and remove it by</param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_group_source_add_clip(
        IntPtr source,
        IntPtr clip,
        ulong startFrame,
        out ulong outId);

    /// <summary>Takes a clip off the timeline, outRemoved 0 for an unknown id.</summary>
    /// <param name="source"></param>
    /// <param name="clipId"></param>
    /// <param name="outRemoved"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_group_source_remove_clip(IntPtr source, ulong clipId, out byte outRemoved);

    /// <summary>Moves a clip, outFound 0 for an unknown id.</summary>
    /// <param name="source"></param>
    /// <param name="clipId"></param>
    /// <param name="startFrame"></param>
    /// <param name="outFound"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_group_source_set_clip_start(
        IntPtr source,
        ulong clipId,
        ulong startFrame,
        out byte outFound);

    /// <summary>Jumps the group's content cursor, frames.</summary>
    /// <param name="source"></param>
    /// <param name="framePosition"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_group_source_seek(IntPtr source, ulong framePosition);

    /// <summary>
    /// At content frame at the cursor goes on from to, inside the block. id 0 arms nothing.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_group_source_arm_jump(IntPtr source, ulong id, ulong at, ulong to);

    /// <summary>
    /// The same on a file: a second stream of it is opened on the first call (may block on the
    /// file) and seeked to `to` on every one.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_file_source_arm_jump(IntPtr source, ulong id, ulong at, ulong to);

    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_file_source_disarm_jump(IntPtr source);

    /// <summary>
    /// Last jump carried out, and last one missed because its target was not ready; 0 for none.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_file_source_jump_state(IntPtr source, out ulong taken, out ulong missed);

    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_group_source_disarm_jump(IntPtr source);

    /// <summary>
    /// Id of the last jump carried out, 0 before the first.
    /// </summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_group_source_jump_taken(IntPtr source, out ulong id);

    /// <summary>
    /// 1 once the cursor ran past the last clip end.
    /// </summary>
    /// <param name="source"></param>
    /// <param name="outFinished"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_group_source_is_finished(IntPtr source, out byte outFinished);

    /// <summary>Frame just past the last clip end, 0 when empty.</summary>
    /// <param name="source"></param>
    /// <param name="outFrames"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_group_source_get_end_frame(IntPtr source, out ulong outFrames);

    /// <summary>Kills the group source handle. Zero handle is fine.</summary>
    /// <param name="source"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial void ownaudio_v1_group_source_destroy(IntPtr source);

    /// <summary>
    /// Wires device capture straight into the track's ring, no managed callback in the way, so audio
    /// data never crosses into managed code. Starts paused.
    /// </summary>
    /// <param name="engine"></param>
    /// <param name="mixer"></param>
    /// <param name="track"></param>
    /// <param name="deviceName">utf8 name, null takes the default device</param>
    /// <param name="sampleRate"></param>
    /// <param name="channels">capture and track channel count</param>
    /// <param name="bufferFrames">0 lets the engine pick</param>
    /// <param name="outInput"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName, StringMarshalling = StringMarshalling.Utf8)]
    internal static partial int ownaudio_v1_track_open_input(
        IntPtr engine,
        IntPtr mixer,
        IntPtr track,
        string? deviceName,
        uint sampleRate,
        ushort channels,
        uint bufferFrames,
        out IntPtr outInput);

    /// <summary>Starts or resumes the capture feeding the track.</summary>
    /// <param name="input"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_input_source_play(IntPtr input);

    /// <summary>Pauses the capture.</summary>
    /// <param name="input"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_input_source_pause(IntPtr input);

    /// <summary>Last capture peaks.</summary>
    /// <param name="input"></param>
    /// <param name="outLeft"></param>
    /// <param name="outRight"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_input_source_get_peaks(
        IntPtr input,
        out float outLeft,
        out float outRight);

    /// <summary>Kills the input source handle and stops the capture with it.</summary>
    /// <param name="input"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial void ownaudio_v1_input_source_destroy(IntPtr input);

    #endregion

    #region Fades

    /// <summary>
    /// Ramps the track's fade to target (0 silence, 1 unity) over frames, straight in dB. 0 frames jumps.
    /// </summary>
    /// <param name="track"></param>
    /// <param name="target"></param>
    /// <param name="frames"></param>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_fade(IntPtr track, float target, uint frames);

    /// <summary>Fade level after the last rendered block, done = 1 once the last request landed.</summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_track_get_fade(IntPtr track, out float level, out byte done);

    /// <summary>Same ramp on the master, inside the master scope, before the master gain.</summary>
    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_master_fade(IntPtr mixer, float target, uint frames);

    [LibraryImport(NativeLibraryLoader.LogicalName)]
    internal static partial int ownaudio_v1_mixer_get_master_fade(IntPtr mixer, out float level, out byte done);

    #endregion
}
