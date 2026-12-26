# Changelog

All notable changes to OwnAudioSharp are documented here.
Releases before 4.0.0 are documented on the [GitHub Releases](https://github.com/ModernMube/OwnAudioSharp/releases) page.

## 4.0.15-preview.8 — 2026-12-26

### Fixed

- **A resume no longer throws tracks with a `StartOffset` out of place after a tempo change.** With the tempo
  changed since the last seek, `Pause` then `Start` moved them away from the rest, by seconds in a longer song.
  They go on from where they were paused now.
- **The same for a track added while the song plays or is paused**, a `SourceWithEffects` swapped in for its source
  included: it comes in beside the others.
- **The same for a `StartOffset` changed while playing**: the track moves by the difference, and the master clock
  stays as it was.
- **`ArmJump` and `ArmStop` land together on tracks with a `StartOffset` after a tempo change.** Such a track went
  too early or too late, 0.1 s with half a second of offset and the tempo from 80% to 100%.

## 4.0.15-preview.7 — 2026-12-24

### Changed

- **OwnAudioVst 2.2.1.** What you notice of it here:
  - A VST3 plugin that changes its latency twice in a short time is followed both times. The second change could
    get lost.
  - AUv2 plugins on macOS are freed when they are unloaded, every load used to leak one. Unloading right after
    loading no longer hangs.
  - A preset the AudioUnit switches to by itself reaches the host.

## 4.0.15-preview.6 — 2026-12-23

### Added

- **Chord detection knows more chords**: power chords (`C5`), `7sus4`, `9sus4`, `mMaj7`, `7b9` and `69`.
- **A held bass note from outside the chord is named**: `F/G`.

### Changed

- **Chord and key names follow the key.** In C it is `Bb` and `Ab`, no longer `A#` and `G#`; `C# major` is
  `Db major`, `A#m` is `Bbm`. `TimedChord.Notes` starts at the root and is spelled for the chord: C7 is
  C E G Bb. Check your code if it compares names.
- **Songs are analysed in whole stretches and not beat by beat.** Broken chords, power chords and a walking bass
  come out as the chords they are. On our synthetic test songs in 14 styles, root and quality are right 95% of
  the time (was 64%), the root 97% (was 75%). Jazz with a walking bass went from 15% to 82%.
- Chords that make sense in the key get a small preference, borrowed chords and secondary dominants included. A
  chord from outside the key that is clearly played stays.
- The key is decided with the help of the chords, so a major key is mixed up with its relative minor less often.

### Fixed

- C E Bb is `C7`. Without the fifth it could come out as `C7b5` or `C7#5`.

## 4.0.15-preview.5 — 2026-12-23

### Added

- **`MatchOptions`** for `AudioAnalyzer.ProcessEQMatching` and `ProcessWithEnhancedPreset`: EQ amount,
  frequency limits, smooth contour, tilt, and how much of the dynamics and the stereo width gets matched.
- **Several references** in `ProcessEQMatching`, matched to their average.
- `AudioSpectrum.MidBands`, `SideBands` and `BandDensityDb`.
- **SmartMaster measures the room from up to four mic positions.** `StartMeasurementAsync(MeasurementOptions)`
  also takes a target curve, the calibration of the mic, and `KeepCurrentSettings`, which puts the correction
  on top of the speaker preset in use.

### Changed

- **The SmartMaster room measurement is new.** It plays logarithmic sweeps instead of noise and corrects with
  the eight parametric bands, the graphic EQ stays free for the sound you want. It turns down the louder side
  (up to 3 dB) and warns about swapped speaker cables. In a simulated live room 1.0 dB of error is left from
  one position, 0.3 dB from four. A `measured` preset from before still loads.
- **The SmartMaster compressor follows the RMS level** and not the peaks. Loud music comes out up to 0.8 dB
  louder with the presets, and a kick drum no longer pulls the mix down.
- `SmartMasterConfig.OutputGains` works for left and right without the crossover too.
- A new `SmartMasterConfig` has the limiter at -1 dBFS with a ceiling of -0.3, as in the `Default` preset. At
  -0.1 for both, the start of a loud passage was clipped.
- **A rendered match can get much closer to its reference.** The EQ is linear phase on mid and side, the stereo
  width is matched, compression works in four bands, and the result is measured and corrected. Matched in
  full, the tone of our test mix ends up 0.8 dB from the reference instead of 1.6, and the width 3.7 dB
  instead of 5.7.
- **The EQ goes 65% of the way to a reference by default**, along its broad contour, so the song keeps some of
  its own tone. This goes for `CalculateProfile` with a reference too. For a full render pass
  `new MatchOptions { EqAmount = 1f, Smooth = false }`. Presets still get their whole curve.
- A reference that peaks over the ceiling is matched in density and not in level: the render comes out quieter
  by the difference instead of being squashed harder than the reference is.
- **The matchering presets are new, they sound different from before.** They used to carry the tone of the one
  song they were built on; `StudioMonitors` coloured a mix by 3 dB, now by 0.7. The curves, the compressors and
  the loudness were all set again: Club is at -8 LUFS (was -11), Hi-Fi at -16, studio at -18, concert at -14.
- `CalculateProfile` returns a smoother curve and a gentler compressor, 5 dB of reduction at most. The limiter
  behind it takes the rest.
- The main and the mobile package are smaller by up to 15 MB, `basesample.bin` is gone from them.

### Fixed

- **A rendered match stays under its true-peak ceiling.** Bright material went over by up to 0.5 dB.
- **SmartMaster and the 30-band EQ no longer add noise.** Their low filters ran in single precision: noise at
  -60 dB at 48 kHz and at -42 dB at 192 kHz, where the EQ also missed its gain at 40 Hz by 2 dB. It is below
  -140 dB now, with no more CPU.
- **SmartMaster settings can be moved while the music plays.** The crossover, the delays, the polarity, the
  gains and the compressor switch used to click.
- A SmartMaster EQ boost past full scale goes to the limiter. It was clipped in the EQ.

## 4.0.15-preview.4 — 2026-12-23

### Added

- **`VST3PluginHost.PluginEvent`** tells what the user does in the plugin's own window (`GestureBegin`,
  `ParameterEdited`, `GestureEnd`) and when the plugin changes its latency, channels, parameter list or
  unsaved state, or its editor is closed. New types: `VST3PluginEvent`, `VST3PluginEventType`.

### Changed

- **OwnAudioVst 2.2.0.** What you notice of it here:
  - A mono plugin on a stereo track gets both sides, (L+R)/2, and plays on both. It used to process the left
    channel and leave the right one dry.
  - No parameter change is lost any more. More than 1024 between two blocks, a project loading with the
    engine stopped for one, used to be dropped.
  - `VST3PluginHost.IsEditorOpen` turns false when the user closes the window.
  - A block with NaN or infinity in it is muted and no longer reaches the mixer.
  - On macOS, opening the editor of some AudioUnits (Apple's AUDelay for one) a second time no longer crashes.
  - Linux needs glibc 2.35 for plugins instead of 2.38, Windows no Visual C++ Redistributable.
- `VST3PluginHost.DisposeAsync` unloads the plugin off the calling thread on Windows and Linux too, a slow
  one no longer holds up the UI.

### Fixed

- **The tracks stay together when a plugin changes its latency while it runs**, with an oversampling menu or
  a look-ahead switch. The mixer went by the latency the plugin had when it was added: the other tracks, a
  partial mix and the bypassed signal were off by the difference from then on.

## 4.0.15-preview.3 — 2026-12-22

A release about timing, dropouts and load; the native engine was reviewed from end to end. In short:

- **Tracks stay together.** An effect that looks ahead delays its track, and the mixer holds the others back
  to match. With the limiter, AutoGain, PitchShift and SmartMaster the two did not always agree, and a track
  came a few milliseconds early or late, 91 ms early behind a bypassed PitchShift.
- **Effects do what they are set to.** SmartMaster has all eight of its EQ bands, and PitchShift has no
  silent gaps.
- **Fewer reasons for a dropout.** Changing the pitch, a source or an effect during playback no longer makes
  the audio thread wait for memory.
- **Less CPU**, with many open files above all.

There is nothing to change in calling code, except where it sets `AudioTrack.SourceChannels` itself, see below.
A project that made up for one of these delays by hand should take that out again.

### Changed

- **Less CPU.** The decoder threads rest while they have nothing to do; with 32 files open they took a third
  of a core, playing or not. Summing the tracks into the output takes about a third less time, or better.
- **Memory moved from the mixer to the tracks.** A mixer takes 2.4 MB less. A stereo track takes about 75 KB
  more, and a 5.1 source on a stereo output 1.3 MB more, since their buffers are now there before playback
  needs them.
- Setting `AudioTrack.SourceChannels` goes through the engine's command queue now and throws when that is
  full, like the other structural changes. `MultiTrackSession.AddTrack` takes the track off again then.

### Fixed

- **SmartMaster: all eight parametric EQ bands work.** Only the first one reached the native effect.
- **Switching an effect off no longer pulls its track ahead of the others.** The limiter, AutoGain and
  SmartMaster came 5 ms early while bypassed, PitchShift 91 ms.
- **The other tracks follow when an effect's delay changes later**: the look-ahead of a limiter, or the
  crossover of a SmartMaster, which left its track 5 ms late.
- **PitchShift stays in time and has no holes.** The shifted sound came up to 40 ms early and ran dry now
  and then. Going from a shift down to a shift up left a silence of up to 22 ms. Switching it off fades,
  and switching it on again no longer plays what was left in it.
- **AutoGain delays every channel of a surround track**, not just the first two. The level still follows
  the front pair alone.
- **No memory is allocated on the audio thread by live changes**: a pitch change, a source of another
  width, a 5.1 file on a stereo output, or an effect's first block. Each of them could cause a dropout.
- **A start offset is always kept.** Now and then a delayed track started without its silence, or a block
  of it was heard ahead of it.
- **Changing the channels the master stage runs on** no longer lets the master effects onto the direct
  outs for a block.

## 4.0.15-preview.2 — 2026-12-19

### Fixed

- **The master clock follows an armed jump back behind the last seek.** A loop or a repeat whose target lay
  before the point the tracks were last seeked to (or added at) left the clock standing there until the song
  had passed it again, though the sound had jumped. A track added meanwhile was put to the wrong place.
  `AudioTrack.Position` counts from the last reset and goes below zero after such a jump, it was held at zero.

## 4.0.15-preview.1 — 2026-12-16

### Added

- **Offline time-stretch: `Ownaudio.Safe.TimeStretch`.** The SoundTouch the tracks play through, driven
  from the caller's thread, for rendering a stretched copy of a file: `Put` frames in, `Receive` them out,
  change `Tempo` between pushes as often as needed, `Flush` at the end. Set up like the playback path, so a
  rendered copy sounds like a live stretch. Native side: `ownaudio_v1_stretch_*`.

## 4.0.14 — 2026-12-15

The preview line closes here. Since `4.0.14-preview.8` only the two entries below have landed. What the
release brings over 4.0.13: playback that survives an unplugged device; a Linux and ALSA output that
starts fast, plays on a device that takes a single stream and stops without hanging; a looping file with
no gap between its rounds; and Play, Stop, Seek and `Position` that do what they say around the end of a
track, at another tempo and in a loop. Several of these change behaviour, they are marked in the sections
below.

### Changed

- **OwnAudioVst 2.1.2.** An AudioUnit editor opens again after it was closed; on macOS some AUv2 plugins
  (Plogue sforzando, for one) came back as an empty window. Nothing in OwnAudioSharp changes behaviour.

### Fixed

- **A network sync client finds its server on Windows.** Looking for one by its announcement, the client
  could get the announcement port for its own socket and then failed to listen there. It opens that port
  first now. With the default port 9876 it could only happen with a server on a port the system picked.

## 4.0.14-preview.8 — 2026-12-13

### Fixed

- **Pausing and resuming a song that goes on after its last file no longer starts that file over.** When
  only a `StreamingSource` (a click, a synth) was still going, `Play` on the file took the master clock
  back to zero. It stays over now if it was paused after its end. `Play` without a pause before it still
  starts it over, also beside a running stream.
- `AudioMixer.Seek` past the end of a file or a group that is playing leaves the master clock there. For
  a quarter of a second the track took it back to its own end, and there it stayed.

## 4.0.14-preview.7 — 2026-12-13

### Added

- **Real-time priority for the audio threads on ALSA.** On a sound card opened directly a busy process
  could hold up the callback, which was heard as dropouts. It takes root or an rtprio limit
  (`@audio - rtprio 95` in `limits.conf`); without either the stream plays as before. Behind PipeWire
  or PulseAudio it isn't asked for.

### Changed

- **Behaviour change: `AudioMixer.Seek` brings back the files and groups that had run out.** They were
  heard again, but stayed in `EndOfStream` with the master clock standing. Now they are `Playing`, on a
  paused mixer from the next `Start`. A `PlaybackEnded` handler that only calls `mixer.Seek(0)` therefore
  repeats the song for good, where it used to be heard once more: call `Stop` or `Pause` in it if that
  isn't what you want.
- **Behaviour change: `Play` on a source that has run out starts it over.** It stayed silent. While the
  rest of the song is still going a file or a group stays over, so pausing and resuming every track
  sounds as before. A `SampleSource` does start again, unless it was paused after its end.
- **Behaviour change:** `Stop` works on a paused mixer. It did nothing there, and the next `Start` went
  on from the pause; now that begins at the start of the song.
- **Behaviour change:** a file or a group added while the master clock stands further on starts from the
  clock's position. To swap a file on a paused mixer and hear the new one from its beginning, call
  `mixer.Seek(0)` first.
- **Behaviour change:** the `Position` of a looping `FileSource` or `SampleSource` goes back to zero in
  each round. On a mixer it counted on past `Duration`. The master clock still runs on.
- **Behaviour change:** the `Position` of a `SampleSource` follows its `Tempo` on a mixer, as that of a
  `FileSource` does. It counted the time that passed, so `Seek(source.Position)` went to the wrong place.
  If you multiplied it by the tempo yourself, leave that out. A `StreamingSource` is unchanged.

### Fixed

- **A looping `FileSource` has no gap between its rounds.** There was a hole of 3 to 20 ms at each one,
  and `Position` counted it, so it got ahead of the sound. The silence some encoders leave at the ends
  of an M4A or MP3 file is still there; use WAV or FLAC for a seamless loop.
- An M4A file can be played again after its end. It stayed silent after a `Seek` or `Play`, and a
  looping one from its second round on.
- A `Seek` in a file with another sample rate than the engine's always lands on the same place. It could
  be up to 13 ms off, depending on where the file had been, with a little of that mixed into the start.
- **A source starts where its `Position` says.** A `SampleSource` sought before `AddSource`, and a file
  or a group added to a mixer that stood further on, told the right position but played from the
  beginning. A track that ended before that point stays silent.
- `StartPreparedSources(startPosition)` starts the files and groups at that position, which it ignored.
  If one of them is playing already, none is moved. Without a position they start where they stand, as
  before.
- A track with a `StartOffset` no longer runs ahead of the others after `Stop` and `Start`. The master
  clock can still be read after `Stop`; the next `Start` or `AddSource` takes it back to zero, unless you
  have moved it since or it is network controlled.
- `Position` stands at the end of a source that has run out, it counted on. `SampleSource.IsEndOfStream`
  turns true on a mixer, where it never did.
- A file replayed with `Seek(0)` and `Play` now and then reported its end again at once. A file or a
  sample stopped after its end could fall back into `EndOfStream`, and the next `Start` played it with
  the master clock standing.
- In a paused song, a seek no longer makes a track that had already ended sound before the others are
  resumed. It comes back `Paused` like them.
- **`ReadSamples` and `Position` agree without a mixer.** The `Position` of a `FileSource`, a
  `SampleSource` and a `StreamingSource` didn't follow what was read, and neither `Seek` nor `Stop` moved
  where a `SampleSource` reads from.
- **An ALSA stream that is still starting is no longer reported as a fault.** Through the PulseAudio
  plugin `StreamFaulted` was raised for a stream that went on to play, and the first sound came late. On
  Linux a backend error counts once it has lasted for 500 ms without any audio; a lost device is still
  reported at once.
- A `StreamingSource` played without a mixer gives its first frame first. Its beginning was lost, as much
  as its `LookAheadSeconds` (120 ms by default). Added to a mixer later, it goes on from the position it
  has.

## 4.0.14-preview.6 — 2026-12-12

### Fixed

- **The first sound no longer pays for two slow opens on a shared device** (dmix, PipeWire). Since
  preview.3 the engine closed its own output before the mixer opened one, on every platform. The mixer
  opens next to it again, as in 4.0.13, and the engine lets go first only where the device refuses a
  second stream (#49).
- An ALSA device that was busy at one try isn't probed again at the next.

## 4.0.14-preview.5 — 2026-12-12

### Changed

- **On Linux `AudioMixer.Start` opens the output ahead, even with no sources on the mixer.** The first
  source used to wait for it, 2 s on a Raspberry Pi sound HAT (#49). An app that already sends samples
  to the engine itself keeps its output.
- An ALSA output is probed only once. The same open again skips it, which saves seconds on some cards.

### Fixed

- **`Stop` and `Dispose` no longer hang on Linux** when listing the ALSA devices gets stuck after the
  default device was lost. The default is reopened without a listing, and `Dispose` waits 2 s at most
  for one that is stuck.
- A lost ALSA output finds the default device to reopen on. ALSA names its default differently in the
  device list, so none was ever marked as the default.
- `Stop` right after `Start` no longer leaves the engine in `Error` on ALSA.

## 4.0.14-preview.3 — 2026-12-10

### Changed

- `Initialize` lists the devices only to find one by name, or on ASIO. On ALSA a listing opens every
  device, which took seconds on a Raspberry Pi before the first sound (#49).

### Fixed

- **A mixer plays on a device that takes a single stream**, such as an ALSA `hw` device without dmix. The
  engine still held it when the mixer opened its output, so the first source failed with "device busy"
  (#49).
- `Stop` works on an ALSA device that can't pause. It failed, and every shutdown logged an error; the
  stream now runs on in silence (#49).

## 4.0.14-preview.2 — 2026-12-08

### Added

- `MultiTrackSession.AddMemoryTrack(samples, channels)` takes a buffer narrower or wider than the
  session, `MemoryTrack.Channels` tells its width. `AddTrack(channels)` does the same for a track you
  feed with `Write`.

### Fixed

- **A `SampleSource` plays at the right speed on a mixer with another channel count.** Its samples
  were read at the mixer's channel count whatever its own config said, so stereo samples on four
  outputs ran at double speed, with their channels mixed up. A mono one is heard on the first two
  outputs unless it is routed elsewhere.
- **So does a `StreamingSource`.** A narrow one also queued more than its `LookAheadSeconds`, and one
  with more channels than the mixer was silent.
- `EffectTap.Channels` is the channel count of the source. It was the mixer's, so for a source with
  another one the spectrum in `EffectSpectrumAnalyzer` was wrong. `AudioTrack.SourceChannels` tells it
  for file, memory, group and capture bridge tracks too, where it always read 0.

## 4.0.14-preview.1 — 2026-12-07

### Added

- `MultiTrackSession.CloseOutput()` closes the output and keeps the tracks, `OpenOutput` then works
  again, also on another device. `CloseCapture(bridge)` does the same for a capture bridge. Natively
  an output stream only borrows the mixer and gives it back when it is destroyed.

### Changed

- **Behaviour change: playback survives an unplugged device.** The mixer moves its output, and the
  shared capture, to the system's default device and goes back when the one named in the
  `AudioConfig` returns. This is what `FallbackToDefaultOnDisconnect` always promised, and it is on
  by default: a host that rebuilds the engine on `StreamFaulted` should turn it off. With `false`
  the engine waits in `EngineStatus.DeviceDisconnected` for the same device. Not on ASIO, where a
  live driver can't be switched.
- **Behaviour change:** Android needs API 26. The engine links AAudio, so the 24 the package asked
  for never worked. `OwnAudioSharp.Midi` stays at 24.
- **Behaviour change:** `BatchProcessWithEnhancedPreset` throws `FileNotFoundException` when its
  `baseSampleFile` doesn't exist. It used to ignore the argument; an empty string still takes the
  built-in sample.
- `EngineHostType.JACK`, `WDMKS`, `OPENSL` and `WEBAUDIO` are obsolete and logged: the engine has no
  backend for them and opens the system's default. `IDeviceEnumerator` is obsolete too, nothing
  implements it.
- The `bufferSizeInFrames` of `AudioMixer` is documented as unused. It had no effect on audio before
  either, the block size is `AudioConfig.BufferSize`.

### Fixed

- **The device events are raised.** `OutputDeviceChanged`, `InputDeviceChanged`, `DeviceStateChanged`
  and `DeviceReconnected` were declared and never fired. While one of them has a handler the engine
  looks at the device list once a second; `PauseDeviceMonitoring` and `ResumeDeviceMonitoring`, empty
  until now, stop and resume that.
- **A source added before `Start` says so when it plays.** It was heard, but its `State` stayed
  `Stopped` and the master clock didn't move. An `InputSource` and a `StreamingSource` still wait
  for their own `Play`.
- **`targetChannels: 1` plays a file in mono on a mixer**, on the first two outputs unless it is
  routed elsewhere. It was ignored. A `FileSource` with `DecodeChannels = 1` and no route was heard
  on the left only, that is fixed with it. Pan works on a mono track routed to a pair.
- `PositionChanged` is raised while a source plays on a mixer, from the control tick.
- `BatchProcessWithEnhancedPreset` uses the base sample it is given.

## 4.0.13 — 2026-12-04

### Added

- **Files out of a stream.** `FileSource(stream)` takes any readable stream, also one that can't
  seek, finds out the format by itself and decodes from memory; nothing is written to disk. The
  stream is disposed unless `leaveOpen`.
- **One-shots.** `AudioMixer.PlayOneShot` plays samples, a stream or a file once, whatever the
  transport does, and cleans up after itself. `LoadSamples` decodes a sound that is fired often,
  `ActiveOneShots` counts the ones still sounding.

- **A source the transport doesn't move.** `SampleSource.FollowsTransport = false` takes a source
  out of the mixer's start, pause and stop: it sits on the mixer ready, and only its own `Play()`,
  `Pause()` and `Stop()` move it — a one-shot pad that sounds whether the song runs, is paused or
  stopped. Neither `AddSource` on a running mixer nor `StartPreparedSources` plays it, the
  mixer's `Stop()` leaves it ringing, and the resume gate after a seek leaves it alone too. Native: `TrackShared::follows_transport`,
  passed by in `play_all` / `pause_all` / `stop_all`; FFI `ownaudio_v1_track_set_follows_transport`,
  `AudioTrack.SetFollowsTransport`.

- **Jumps the tracks carry out themselves.** `AudioMixer.ArmJump(atSongSeconds, toSongSeconds)`
  arms a jump ahead of time, in song (content) seconds — the markers' own, which a tempo change
  leaves where they are — — a loop's way back, a skipped section, a queued jump — and every track
  that can carries it out inside the block, on the exact frame, with a 5 ms equal-power crossfade:
  no seek, no hole, no cold stretch refill, the effect tails ring on. `JumpTaken` says when every
  armed track took it, or (`Late`) that its moment passed without that, and the caller seeks
  there itself. A track's `Position` moves with the jump (`AudioTrack.JumpShiftFrames`), so the
  master clock follows on its own. One jump at a time; arming again replaces it, a seek takes it
  back, a tempo change needs a re-arm. A `GroupSource` (clip track) takes it in its cursor. A
  `FileSource` takes it on a second stream of its file: the first jump armed opens the file again
  (on the caller's thread, so arm ahead), every arm seeks that spare stream to the target, and at
  the frame the two swap roles — nobody ever seeks the stream that is playing, so a decoder that
  cannot seek to the exact frame cannot click it. If the moment comes before the spare is ready
  the file does not jump and `JumpTaken` reports `Late` at once. `ArmJump` returns false when a
  track cannot take it at all (its target past the file's end). Native:
  `GroupSourceControl` / `FileSourceControl::arm_jump` / `disarm_jump`, `jump_taken`, `jump_missed`,
  `TrackSource::take_jump`, `TrackShared::jump_shift_frames`.
- **Stops the tracks carry out themselves.** `AudioMixer.ArmStop(atSongSeconds)` arms the end of
  a song or an End marker the same way: at the frame every file and clip track fades out over 5 ms
  (on into the next block when the frame falls near a block's end) and stays silent until the
  next seek. No second stream is opened for it. `JumpTaken` answers with `IsStop`
  (`ToSongSeconds` is NaN). The mixer and the clock keep running, so stopping the transport is
  the caller's. `ArmStop` returns false when a track cannot take it, or when no track still
  sounds at that moment (then nothing is armed). Native: a jump target of `u64::MAX`
  (`file_source::STOP`), `FileSourceControl` / `GroupSourceControl::arm_stop`.

- **When a removed effect may be disposed.** `AudioMixer.WhenEffectReleasedAsync(effect)` returns
  once the audio thread can no longer call into the effect: its native twin is off every chain and
  the output has rendered two whole blocks since (the one rendering while the removal was queued,
  and the next, which drains the queue first thing). Straight away while no output runs. A VST3
  effect is called straight from the native chain, so unloading one before that is a crash —
  callers no longer have to guess with a fixed delay after `RemoveEffect` / `RemoveMasterEffect`.
  Rust-native only.
- **A count-in in front of a start.** `AudioMixer.StartPreparedSources(startPosition, preRoll)`
  holds every file and clip track silent for `preRoll`, sample for sample, then lets them enter at
  `startPosition`, the master clock standing there all the while. Generator sources (a click, a
  synth) render from the first block and count for themselves. Built on the native start silence
  the start offsets already use; `MultiTrackSession.HasRemovalsOwed` / `SettleRemovals()` came
  with the release wait. Rust-native only.

- **Fades the engine runs itself.** `AudioMixer.FadeMaster(target, duration)` /
  `FadeMasterAsync` and `FadeSource(source, target, duration)` ramp the master (inside the
  master scope, before the master gain) or one source's track (after its effects, so a reverb
  tail fades with it) frame by frame on the audio thread, straight in dB with silence at −60 dB.
  The fade is a multiplier of its own: `MasterVolume` and a source's volume stay where the user
  put them. `IsMasterFadeDone` / `IsSourceFadeDone` turn true once the audio thread has rendered
  the end of the ramp, and `FadeMasterAsync` returns then — a stop after a fade out no longer
  has to guess how long to wait. A master fade asked for before the session exists (a fade in
  armed before the first source) lands on it when it is built. Rust-native only; the managed mix
  throws `NotSupportedException`. Underneath: `ownaudio_v1_track_fade`, `_track_get_fade`,
  `_mixer_master_fade`, `_mixer_get_master_fade`, `AudioTrack.FadeTo` / `FadeState` and
  `MultiTrackSession.FadeMaster` / `MasterFadeState`.

- **A full command queue has its own error.** The native side answers with
  `OwnAudioErrorCode::CommandQueueFull` (16) wherever the mixer's command queue refuses a change,
  instead of `InternalError` plus a sentence, and the managed side throws
  `CommandQueueFullException` (`AudioEngineErrorCode.CommandQueueFull`). The call changed nothing,
  so it can be retried once the output has rendered a block. A native binary from before the code
  still maps to the same exception through its message.
- `AudioMixer.AddSourcesPrepared(sources)`: the whole line-up in one call, each source left stopped
  as `AddSourcePrepared` leaves it. A full queue is waited out a device block at a time while the
  output drains it (up to a second), so a big song no longer needs the caller to pace its adds.

### Changed

- **OwnAudioVst 2.1.1.** Adds `ProcessMidi(ReadOnlySpan<MidiEvent>)` next to the array overload;
  nothing in OwnAudioSharp changes behaviour.

### Fixed

- A `FileSource` built from a stream plays on a mixer. It tried to open a file that didn't exist.

- **A jump near a block's end crossfades in full.** The 5 ms crossfade of an armed jump was cut
  to what was left of the block, so a frame in its last 5 ms ended the old stream almost dead — a
  click. File and clip tracks now read the old stream's 5 ms at the jump and finish the crossfade
  in the next block, as the stop's fade already does.

- **Tracks come back together after a seek or a start.** Every file track repositions on its own
  prefetch thread, and until it has audio at the new place it renders silence while its position
  keeps counting. A track whose prefetch took longer than a block came in a block late and stayed
  that far behind the others until the next seek — a 10.7 ms flam at 512 frames, measured on 4 of
  30 tracks. The native mixer now has a resume gate: `AudioMixer.Seek` and `StartPreparedSources`
  arm it, and every gated track is held, silent and not moving, until each one's source is ready
  (`TrackSource::ready`; a file source once its prefetch holds 8192 fresh frames, enough for a cold
  stretch stage), then all
  are let go on the same block. Live inputs are left out (`AudioTrack.SetGated(false)`), so
  monitoring never drops out. It gives up after 0.5 s and says so in the log. A seek's silence now
  lasts as long as the slowest track needs instead of one block, without the flam. (preview.3 and
  preview.4 held 320 ms on 30 tracks: the gate stopped asking at the first source not ready, and
  it is the asking that drops the ring a seek left behind, so the sources became ready one per
  block. preview.3 also waited for a full prefetch ring, two seconds of audio a track.) New:
  `MultiTrackSession.ArmResumeGate`, `TakeResumeGateReport`, `AudioTrack.SetGated`.
- A seek's leftover ring samples are dropped without being copied anywhere (`RingBufferReader::skip`).
- **A refused effect removal is no longer lost.** Taking an effect off the master or a track chain
  while the command queue was full logged a warning and dropped the removal: the native twin stayed
  on its chain until the session died, and a VST3 behind it kept being called after its host was
  unloaded. The removal is now owed and retried on the control tick, and a track removal owed by the
  session goes out on the tick too instead of waiting for the next track call.
- **A refused source is not left on the mixer.** `AddSource` / `AddSourcePrepared` registered the
  source and attached its clock before the engine got its say; when the native attach threw, the
  source stayed on the mixer with nothing behind it and had to be removed before it could be asked
  for again. Now the mixer forgets it, takes it off the clock and drops whatever native track it
  had got, then rethrows.
- A track whose rollback removal hit a full queue was destroyed without leaving the native mixer, so
  it stayed there, silent, taking a track slot for the life of the session. The removal is now owed
  and goes out with the next track call (`MultiTrackSession`).

## 4.0.12 — 2026-11-08

### Changed

- **Graphic EQ bands are the curve at their centre.** The 30-band EQ ran 1/3-octave bells
  (Q 4.32): the summed curve rippled 2+ dB between the bands, and an even row of faders came out
  1.3–1.6× as strong as set. `Equalizer30BandEffect` now runs 0.57-octave bells
  (`DefaultBandQ` = 2.5) and solves the band gains against their overlap (ridge-regularised, so a
  zigzag of faders does not ring into huge filters). The curve runs through the faders, also
  between them, within ~0.3 dB. `EqualizerEffect` keeps its two Q=1 biquads per band and gets the
  same solver; the Smart Master's graphic EQ runs the same bells (`SmartMasterConfig.GraphicBandQ`,
  `GRAPHIC_Q` in the native chain). A lone fader lands within ~0.2 dB of its value.
- The native 10-band EQ clamps its filter gains at ±18 dB instead of ±12 — the faders still stop at
  ±12, but the solved filter behind a lone +12 fader runs to about +14.
- **Behaviour change:** a saved band value now means the curve, not a raw bell. Settings saved
  against 4.0.11 sound milder where neighbouring bands pushed the same way; convert them by summing
  the old bells at each centre (`GraphicEq.BellDb`).
- The built-in EQ presets were retuned for that: their numbers are now the curve you hear. They
  are milder than before and boost by +6 dB at most. Bass no longer lifts the top, Voice is a
  speech curve with the rumble cut, and Rock, Pop, Jazz, Electronic and Acoustic got clearer
  shapes.

### Added

- Instrument presets for both graphic EQs (`EqualizerPreset`, `Equalizer30Preset`): `MaleVocal`,
  `FemaleVocal`, `AcousticGuitar`, `BassGuitar`, `Piano`, `Drums`, `Brass`. They are added after the
  existing members, so the enum values you have saved stay the same.
- `GraphicEq.BellDb` (exact RBJ peaking magnitude), `Equalizer30BandEffect.GetFilterGain` /
  `GetBandQ`, `EqualizerEffect.GetFilterGain` / `BandQ`, `SmartMasterEffect.GetGraphicFilterGains` —
  draw a response off these, not off the band gains.

## 4.0.11 — 2026-11-01

A dependency release: the engine and the OwnAudioSharp API are the same as in 4.0.10. What changes
is the plugin host underneath — `OwnAudioSharp`, `OwnAudioSharp.Basic` and `OwnAudioSharp.Mobile`
move from OwnAudioVst 1.7.0 to 2.1.0 (via 2.0.0 in `4.0.11-preview.1`).

### Changed

- **The plugin host has no JUCE in it any more** (OwnAudioVst 2.0.0). A new native library sits
  behind the same C ABI, so `VST3PluginHost` and `AudioPluginBrowser` work unchanged. VST3 is built
  directly on the VST3 SDK 3.8.1, and AudioUnits on macOS go through `AUAudioUnit` for v2 and v3
  units. Saved plugin states (the `VC2!` container of 1.6/1.7 and the raw 1.5.x blobs) and
  `plugin-cache.xml` keep loading. Editor windows are owned by the native library. The natives are
  much smaller: the win-x64 DLL went from ~3.1 MB to ~0.4 MB, the macOS dylib from ~18.9 MB to ~1.3 MB.
- **`OwnAudioSharp.Mobile` hosts AudioUnits on iOS / iPadOS 15+** (OwnAudioVst 2.1.0). This covers
  Apple's built-in units and third-party AUv3 extensions, which run out of process. They are found
  through `AudioPluginBrowser` and load with `VST3PluginHost.CreateAsync` like on macOS, and
  `AudioUnitSupported` is `true` there. `ownvst3.xcframework` is embedded into the app by a
  `buildTransitive` target. iOS has no plugin windows, so `OpenEditor` throws there. VST3 stays
  desktop-only, and Android has no plugin host.
- The macOS native builds run on the `macos-15` runner image. GitHub retires `macos-14`, and the
  deployment targets did not change.

### Fixed

- On macOS, AudioUnits are created on the main thread, so popup menus no longer stay open in some
  plugins. Editor teardown is safer, and the editor receives mouse-moved events.
- The plugin host's native library is found in single-file publishes and in macOS app bundles.

## 4.0.10 — 2026-10-23

The preview line closes here — nothing has landed since `4.0.10-preview.3`. What the release brings
over 4.0.9: Symphonia 0.6 for decoding, with sample-accurate seeking under its gapless handling and
correct VBR MP3 durations; `cpal` 0.18.2, and xruns no longer reported as stream faults; a full
native command queue that no longer fails the control tick; and a unity-tempo track that no longer
runs behind its clock. The sections below have it in detail.

## 4.0.10-preview.3 — 2026-10-16

### Changed

- **`cpal` 0.18.1 → 0.18.2** in the engine. Mostly backend fixes: WASAPI no longer panics when the
  device is lost and packs 24-bit samples into the right bits, CoreAudio no longer plays stale audio
  when a callback fills only part of its buffer, iOS streams resume after an audio session
  interruption, and stream timestamps stay monotonic across device changes.
- **Symphonia 0.5 → 0.6** for decoding. The supported formats stay the same; what changes is how
  much a bad file can do. A long list of panics found by fuzzing is fixed, and the demuxers no longer
  allocate whatever a crafted header asks for. The Matroska demuxer and parts of the MP4 one, which
  M4A goes through, were rewritten. Gapless trimming moved into the decoders, and the end of the
  stream is now signalled apart from a read error.

### Fixed

- **VBR MP3 durations from a Xing/Info or VBRI header that sits in a CRC-protected frame.** That
  header used to be skipped, so the duration was estimated and seeking could land off.
- **Silent sections of an MP3 are decoded again.** Under certain conditions Symphonia 0.5 skipped
  them.
- **Seeking stays sample-accurate under the new gapless handling.** The frames dropped after a seek
  are now counted from each decoded packet's own timestamp, so it holds when the decoder trims the
  encoder delay or the MP3 reader steps back a few frames for its bit reservoir. Matroska
  timestamps are converted from the file's timestamp scale (1 ms by default) instead of being read
  as frames.
- **An xrun no longer counts as a stream fault.** cpal reports buffer under- and overruns through
  the stream error callback — on ALSA, PulseAudio, JACK and ASIO already, and since 0.18.2 on
  CoreAudio, AAudio, PipeWire and WASAPI capture too. Each one was recorded as a `BackendSpecific`
  fault, so a single dropout raised `AudioMixer.StreamFaulted` and logged a fatal error. Xruns are
  left out now; device loss and backend failures are reported as before.

## 4.0.10-preview.2 — 2026-10-16

### Fixed

- **A full command queue no longer fails the control tick.** Thirty tracks with five effects each,
  started by one Play, put more on the 1024-slot queue than one render block drains, and the next
  effect add threw out of the tick (`Rust-native control sync tick failed`, logged as an error) or
  out of `SourceWithEffects.AddEffect`. The rebuild now stops for that track and picks up on the
  next tick, and the other tracks still get their pass, so a removal never waits behind someone
  else's add. A parameter or reset the queue turned away is sent again instead of being marked as
  delivered — before, that value was lost until it changed again.

## 4.0.10-preview.1 — 2026-10-12

### Fixed

- **A track at unity tempo no longer runs behind its clock.** At tempo 1.0 the stretch skips its
  overlap search and joined each sequence at offset 0, but the first sequence had already stepped
  the input back by half a seek window. Every sequence after it replayed that half window, so a
  track through the stretch stage played about 9 ms late against anything that bypasses it — the
  metronome click landed ahead of the music. The join now sits mid-window, and no join moves the
  output any more at 44.1 or 48 kHz.

## 4.0.9 — 2026-10-10

The preview line closes here — nothing has landed since `4.0.9-preview.8` but a rustfmt pass over
the MIDI crates. What the release brings over 4.0.8: `OwnCompressorEffect`, `OwnDelayEffect` and
`OwnDynamicAmpEffect`, native in the Rust engine too, with matchering rebuilt on them and measuring
loudness in LUFS; chord detection that follows the beat and names inversions; Windows natives
that always carry ASIO; and an `OwnAudioSharp.Mobile` without Avalonia that ships MIDI on Android
and iOS. The sections below have it in detail.

## 4.0.9-preview.8 — 2026-10-09

### Changed

- **`OwnAudioSharp.Mobile` carries MIDI.** `OwnAudio.Midi.dll` ships in the package, and on iOS the
  MIDI exports are built into the same `libownaudio_ffi.a` as the audio engine (`ownaudio-ffi`
  feature `midi`). Two static Rust archives side by side each brought their own Rust std and broke
  the app's link with duplicate symbols. Android gets the MIDI shared libraries next to the audio
  one. `OwnAudioSharp.Midi` no longer links its own iOS archive when the Mobile package is there.
- **`midir` 0.10 → 0.11** in the MIDI core: 0.11 accepts the `alsa` that `cpal` 0.18 uses, so the
  two can share one dependency graph.

### Fixed

- **MIDI on iOS lost all its native symbols.** The MIDI loader resolved its library to the main
  image through a resolver, which references nothing, so `-dead_strip` removed every
  `ownaudio_midi_v1_*` export and the first call threw `EntryPointNotFoundException`. On iOS it now
  imports from `__Internal`, like the audio engine.
- **The Mobile package packs for Android again** when a local MT3 build is lying around:
  `Mt3/bin` and `Mt3/obj` are out of the project's item globs.

## 4.0.9-preview.7 — 2026-10-07

### Changed

- **`OwnAudioSharp.Mobile` no longer depends on Avalonia.** The package ships no visual controls
  any more, `WaveDisplayControl` included, so it works under any mobile UI stack (MAUI, Avalonia,
  Uno, native Android/iOS). For a waveform, read the data with `FileSource.GetPeaks` and draw it
  with your own UI. The desktop `OwnAudioSharp` package keeps the Avalonia control.

## 4.0.9-preview.6 — 2026-10-04

### Changed

- **Windows natives always ship with ASIO.** The native build fails when the ASIO SDK can't be
  fetched, instead of falling back to WASAPI-only binaries without a word, and checks both Windows
  DLLs for the ASIO code. The SDK download is retried when the host answers with a page instead
  of the zip.

## 4.0.9-preview.5 — 2026-10-01

### Added

- **Chord detection follows the beat of the song.** With a tempo, `SongChordAnalyzer` no longer
  lays its quarter-note grid from zero: a beat tracker places the beats on the note onsets
  (dynamic programming after Ellis 2007), finds the phase and follows a tempo that drifts or
  breathes. One window sits on every beat and another on every off-beat; only the beat cells are
  reported, so chord changes land on the beats and consecutive chords tile the song.
- **Inversions are named.** When a chord tone other than the root holds the bass for most of a
  chord's span, the name carries it after a slash — `C/E`, `Am/C`. `SongChordAnalyzer` decides
  per merged chord, so a walking or alternating bass under one chord doesn't chop it into
  inversions; `ChordDetector.AnalyzeChord` decides over the notes it is given.

### Changed

- **`TimedChord.ChordName` and `ChordAnalysis.ChordName` can contain a slash** for an inversion
  (see above). Code that looks a name up as is should split at the `/` first.
- **Ambiguous names in Optimized mode are joined with `" | "`** instead of `"/"`, which now means
  an inversion: `"C | Am"`.
- **`SongChordAnalyzer` takes the tempo as `float`.** `ChordDetect` hands it the detected tempo
  unrounded, since a fraction of a BPM drifts the beat grid by whole beats over a song. Source
  passing an `int` compiles as before; code built against preview.4 has to be recompiled.
- **The chromagram weighs register and compresses.** Notes above E5 count less — an octave higher,
  half — so a melody line doesn't pass for a chord tone, and the chroma is log-compressed against
  its loudest bin, so a root doubled in three octaves no longer drowns out the third.
- **Minor keys include the raised leading tone.** The diatonic mask of a minor key is natural and
  harmonic minor together, so the major dominant (`E`, `E7` in A minor) and the diminished seventh
  on the leading tone count as in key instead of losing to the minor v.
- **OwnCompressor carries every channel through its look-ahead.** Channels past the stereo pair are
  delayed with the first two (up to 16), instead of leaving the compressed pair behind them.
- **Matchering picks mid/side only for a real stereo source.** The compressor goes mid/side when
  the side is above −30 dB against the mid; a near-mono source with a faint decorrelation stays
  left/right.

### Fixed

- **A bypassed OwnCompressor or OwnDynamicAmp keeps its track aligned.** Delay compensation kept
  counting the look-ahead of a disabled effect while the chain skipped it, so the track ran early
  by up to 10 ms and replayed stale audio when the effect came back. Bypassed, both now pass the
  delayed dry signal.
- **The matchering rider's freeze threshold follows the level it hears.** It was planned on the
  source, while the rider gets the audio after the pre-gain, the EQ and the compressor — or the
  cut-only shift in a profile — so quiet passages froze the gain more often than planned.
- **Chords no longer leave holes.** A segment shorter than the minimum gives its time to its
  neighbours: between two different chords the boundary moves to its middle, between two of the
  same chord the three become one, next to a single chord that chord takes it. Only an isolated
  short segment is dropped.
- **Reported chord times don't overlap.** Each window reports the stretch between its neighbours'
  centres, so `TimedChord` spans tile the song.
- **Note pruning keeps the bass.** When a window doesn't detect as a chord the weakest note goes
  first — amplitude times its time inside the window — and the bass note never goes, judged on
  the same window-clipped chromagram the candidates are built from.
- **`ChordDetector.AddChordTemplate` takes effect at once and survives a key change.** A custom
  template used to sit unused until the next rebuild, and a key change wiped it.
- **The scale mask of a Cb major key** is built from the parsed tonic; the key's spelling table
  has no entry for Cb, so it fell back to no key at all.

## 4.0.9-preview.4 — 2026-09-30

### Added

- **`OwnCompressorEffect` — a log-domain compressor.** Soft knee up to 24 dB, look-ahead up to
  10 ms, programme dependent auto release, peak or RMS detection, feed-forward or feedback
  topology, stereo link, mid/side processing, a sidechain high-pass that keeps the low end from
  driving the gain reduction, a range that caps the deepest reduction, auto makeup and a parallel
  mix whose dry path is delayed by the look-ahead so blending never comb filters. Nine presets
  through `OwnCompressorPreset`, from `Vocal` and `Bus` to `Mastering` and `Parallel`.
- **`OwnDelayEffect` — a tape style stereo delay.** In-loop ADAA saturation, diffusion and
  low/high cut, so every repeat darkens and smears like tape; glide or crossfade on a time change,
  wow, ping-pong, ducking, width and freeze. Times follow the tempo through `OwnDelayNoteValue`,
  straight, dotted or triplet. Nine presets through `OwnDelayPreset`.
- **`OwnDynamicAmpEffect` — a loudness based level rider.** The grown-up twin of
  `DynamicAmpEffect`: it measures BS.1770 loudness (K-weighting, LUFS), follows a gated programme
  estimate over a window of 0.4–60 s, leaves material inside its tolerance alone and moves the
  gain with rate limited, smoothed curves. Passages under the relative gate and silence under the
  freeze threshold never move the gain, so a pianissimo stays one and room noise is never pumped
  up. A 4× true-peak look-ahead limiter holds the ceiling in dBTP. `ProgramLoudness`,
  `MomentaryLoudness`, `CurrentGainDb` and `LimiterGainReductionDb` read it back; seven presets
  through `OwnDynamicAmpPreset`, from `Speech` and `Broadcast` to `Mastering`.
- **All three run in the Rust engine** as `EffectType.OwnCompressor`, `OwnDelay` and
  `OwnDynamicAmp`; the C# classes are parameter models mirrored onto the native twins, the same
  way as every other effect.
- **Delay compensation follows a look-ahead change.** An effect can now name the parameter its
  latency depends on, so moving the look-ahead of a compressor or rider that is already on the
  mixer re-aligns the tracks instead of leaving them at the old offset.
- **`AudioAnalyzer.MeasureLoudness` and `AudioSpectrum.LoudnessStats`.** Every matchering analysis
  now measures the whole track the way `OwnDynamicAmpEffect` hears it — the rider's own
  K-weighting coefficients at any sample rate, gated integrated loudness, EBU Tech 3342 loudness
  range, the limiter's 4× true peak, the noise floor and the side/mid balance — and a
  `LoudnessInfo` carries them, `PeakToLoudnessDb` included.
- **`MatcheringProfile.Compressor` and `MatcheringProfile.Leveler`.** The full
  `OwnCompressorSettings` and `OwnDynamicAmpSettings` a match settled on, with `ApplyTo` to set a
  live `OwnCompressorEffect` / `OwnDynamicAmpEffect` in one call. Both are records, so they
  serialize and copy with `with`. `SourcePeakToLoudnessDb` and `TargetPeakToLoudnessDb` report
  what the compressor worked from.
- **`PlaybackPreset.Compressor` and `PlaybackPreset.Leveler`.** Every playback system has its own
  OwnCompressor and OwnDynamicAmp setup — the club's fast attack and 100 Hz key high-pass, the
  studio's 30 s window that keeps the quiet parts, the car's and the radio's riders that level
  them, the TV's −2 dBTP ceiling.

### Changed

- **Matchering builds its dynamics on `OwnCompressor` and `OwnDynamicAmp`.** The compressor
  takes the source's peak to loudness ratio to the target's; its range stops it there, so it can
  never squash further than the match asks, and knee, attack, release, look-ahead, mid/side link
  and key high-pass follow the material. The rider chases the target's integrated LUFS, sizes its
  window, rates, tolerance and gates from the two loudness ranges, and holds the target's true
  peak as its ceiling.
- **The offline render is EQ → OwnCompressor → OwnDynamicAmp.** The separate compressor, dynamic
  amp and limiter are gone; the rider's true-peak limiter is the last stage. The render runs in
  two passes: what the EQ and the compressor leave is measured, and the rider starts on exactly
  the gain the target needs instead of slewing there. Latency compensation now covers every
  look-ahead in the chain.
- **Against a preset, the system's character wins where it belongs to the system.** The
  preset's knee, timing, look-ahead, detector and key high-pass, and its rider window, rates,
  tolerance, gates, ceiling and limiter timing replace the derived ones; threshold, ratio, range,
  stereo handling and the rider's start gain stay measured. The baked preset target is
  compressed by the preset's `Compressor` and normalized to its `TargetLoudness` in LUFS under
  its own ceiling.
- **Matchering loudness is LUFS.** `MatcheringProfile.TargetLoudness` and `SourceLoudness` are
  integrated LUFS now, not RMS dBFS. `CompThresholdDb`, `CompRatio`, `MaxGain`,
  `AmpAttackSeconds`, `AmpReleaseSeconds` and the presets' `Compression` / `DynamicAmp` blocks
  stay and carry the same numbers, for code still on `CompressorEffect` / `DynamicAmpEffect`.

### Fixed

- **Network sync threads no longer die on an exception.** A throwing application event handler
  only logs now, an unexpected socket error on receive logs and carries on instead of silently
  ending the thread, and a failure listing the network cards skips that announcement.
- **A client follows a server that starts in silence.** A server start still inside its offset
  silence counts as playing and the song time runs on from where play began, so clients go in
  before the first sound; a go-in that leaves the client silent is retried every 5 s.
- **SmartMaster cancels a running room measurement when it leaves the mixer**, before the
  microphone goes away. `CancelMeasurement` no longer throws when it races the measurement's end.

### Deprecated

- **`SyncTolerance`, `SoftSyncTolerance`, `SoftSyncMaxTempoAdjustment` and `SyncDiagnostics`.**
  Nothing reads them since the network sync trims the tempo of the whole mixer. They stay so old
  code compiles; `NetworkSyncStatus` has the live sync numbers.

## 4.0.8 — 2026-09-20

The preview line closes here — nothing has landed since `4.0.8-preview.13` but the CI job that
builds the native engine the .NET suite runs against. What the release brings over 4.0.7, in the
order it arrived: one DSP behind `IEffectProcessor.Process` and the mixer twin, `GateEffect` and
`PitchShiftEffect`, dry/wet and bypass that work on a VST3 in a mixer chain, AudioUnit hosting on
macOS, three fixes to what the stretch stage costs, and `GroupSource` — several clips on one
track timeline. The sections below have it in detail.

## 4.0.8-preview.13 — 2026-09-19

### Added

- **`GroupSource` — several audio files on one track timeline.** A DAW lane with its clips: the
  files are laid out on one content timeline and summed natively into a single track, so they
  share one tempo and pitch stage, one effect chain, one volume, pan and route, and an effect tail
  rings on across a clip edge instead of stopping with it. `AddClip(path, startSeconds)` loads a
  file once — up to `memoryMaxSeconds` (30 s by default) into memory, anything longer streams
  from disk — and returns a `SourceClip`; setting its `StartSeconds` moves it and `RemoveClip`
  takes it off, all three while the source plays. Gaps between clips cost nothing. Taking the
  source off the mixer and adding it back, the usual stop/play cycle, decodes nothing again.
  It rides the master clock like a `FileSource` does: start offset, seek, tempo-aware position
  and network drift correction all work the same way. Playback is native only — in managed mode
  `ReadSamples` hands back silence.
- **The mixer refuses a `GroupSource` at another sample rate.** Its clips are decoded at the
  group's own rate when they are added, so a group created at 44.1 kHz on a 48 kHz mixer could
  only have played nothing. `AddSource` and `AddSourcePrepared` throw `ArgumentException` for it
  instead, before the source is registered — also when it sits inside a `SourceWithEffects`.
- **`GroupTrack` and `GroupClip` on the low-level session.** `MultiTrackSession.AddGroupTrack()`
  installs an empty native group on a new track; a `GroupClip` loaded with `GroupClip.Open` is
  independent of any session and can be placed on any number of groups without being decoded
  again. `GroupTrack.Completed` fires once the cursor runs past the last clip end, and adding or
  moving a clip ahead of the cursor clears `IsFinished` again, paused or not.
- **Native `ownaudio_v1_group_clip_*` and `ownaudio_v1_group_source_*` exports**, plus
  `ownaudio_v1_track_open_group`. A group holds up to 256 clips.

### Fixed

- **A streamed track reported end of stream while a seek was still in flight.** Once a file had
  been decoded to its end, a seek back into it kept `is_eof` true until the prefetch thread got
  round to the seek, a few milliseconds later. A `FileSource` could flag the end again straight
  after such a seek, and a streamed group clip lost those milliseconds for good and played late
  against the rest of the lane. End of stream now reads false for as long as a seek is pending.

## 4.0.8-preview.12 — 2026-09-13

### Changed

- **The SoundTouch FIR filter vectorises.** Mono and stereo now sum in eight independent `f32`
  lanes instead of one `f64` chain per tap — a single running sum cannot be reordered, so the
  compiler could never turn it into SIMD. Multichannel keeps the scalar loop. The filter output
  can differ from the old one in the last bits of a sample; a test holds it to the previous
  scalar loop as reference.

## 4.0.8-preview.11 — 2026-09-12

### Changed

- **Tempo-only projects no longer run the anti-alias filter.** At a rate of exactly 1.0 the
  rate transposer is a plain copy, and the filter it would guard is set to a Nyquist cut-off that
  limits nothing — yet it still cost 64 taps per sample, about a third of the mix load when only
  the tempo is changed. Right after a seek, when the stretch stage pushes a whole sequence
  through in one block, it was what took the render block past its deadline. It is skipped at
  unity rate now, and the stage's latency loses the half-filter term with it.

## 4.0.8-preview.10 — 2026-09-11

### Changed

- **Tracks off unity tempo no longer run their stretch search in the same block.** SoundTouch
  idles until a whole WSOLA sequence has built up and then does the entire seek search at once,
  and tracks started together at one tempo filled their FIFOs in lockstep — 22 of them spent
  ~15 ms in one block against a 10.7 ms deadline, a dropout every sequence for as long as the
  tempo stayed off 1.0. Each track now keeps a slightly different amount of processed audio in
  hand, picked from its track id, which moves its search into a different render block. The
  emitted samples are unchanged, so the tracks stay in sync with each other; the cost is FIFO
  depth only.

## 4.0.8-preview.9 — 2026-09-08

### Added

- **AudioUnit plugins on macOS, next to VST3.** Built on OwnAudioVst 1.7.0 (up from 1.6.7).
  `AudioPluginBrowser` lists what is installed across both formats — AudioUnits live in the
  macOS component registry, not in a directory, so `VST3PluginHost.FindPlugins` could never see
  them. `ScanAsync` is a near-instant quick scan that leaves the channel counts at `-1`;
  `ResolveAsync` loads the one plugin to fill them in, and `GetCacheXml` / `RestoreCache`
  round-trip the results so the next start can skip the scan. `IsSupported` and
  `AudioUnitSupported` tell what the platform offers.
- **`VST3PluginHost.CreateAsync` takes an `AudioPluginInfo` or a bundle sub-index**, and the
  host reports the `Format` and `Identifier` it actually resolved to, plus `IsAudioUnit`.

### Changed

- **`HasEditor` comes from the plugin.** It used to be hard-coded `true`; plenty of AudioUnits
  have no view at all, so gate an "open editor" action on it.

### Fixed

- **A wider block no longer re-prepares the plugin on the audio thread.** The native host
  refuses a block wider than the one `Initialize` prepared for, so the bridge passes the dry
  signal through for that block while a background re-prepare widens both the plugin and its
  scratch buffers.

## 4.0.8-preview.8 — 2026-09-05

### Fixed

- **A track entering the mix slid into its gain and pan instead of taking them.** A track the
  mixer has just been handed starts at unity, so a source added at zero gain — a muted metronome,
  a track muted before the transport rolls — spent its first ~5 ms fading down rather than being
  silent, which is long enough for a whole click to get out. The per-track gain and pan smoothers
  now snap on the first block a track renders and ramp only while it keeps rendering, so a live
  fader move still glides. The mixer re-arms the snap on every block a track sits out, so pause,
  mute and someone else's solo all come back on the value the track was given, not on a ramp.

## 4.0.8-preview.7 — 2026-09-05

A cleanup pass over the managed side: the copy-paste the 4.0 native migration left behind, and
the dead managed DSP it stranded. Most of it is invisible from outside, but the drift between the
copies had produced a handful of real differences, and unifying them changes behaviour.

### Fixed

- **`TrackEffectChain.RemoveAt` and `Clear` left the effect running natively.** Both dropped the
  managed lists and returned without calling `ownaudio_v1_effect_remove`, so the effect stayed in
  the native chain and kept processing audio, and its `EffectHandle` later destroyed an effect the
  mixer still owned. `Remove` had it right all along. Latent rather than hit — nothing in the tree
  calls either method — but `MasterEffectChain` had the correct path and the two had silently
  diverged. Note both can now throw from `ErrorCodeMapper` where they previously could not fail.
- **`Dispose` was not idempotent on `ChorusEffect`, `DynamicAmpEffect`, `EqualizerEffect` and
  `DelayEffect`.** They had no `_disposed` guard, so a second `Dispose()` — a `using` inside a
  chain that also disposes its effects, for instance — freed the native handle twice.
- **The MT3 native loader could not find its library on x86 or 32-bit ARM.** Its runtime-id table
  had lost the `X86` and `Arm` cases the engine and MIDI loaders have, so it fell through to
  `x64` and looked in a folder that does not exist on those hosts.

### Changed

- **Seven effects now reject a null `AudioConfig`.** `LimiterEffect`, `PhaserEffect`,
  `FlangerEffect`, `GateEffect`, `OverdriveEffect`, `PitchShiftEffect` and `RotaryEffect` stored
  it without checking and failed later with a `NullReferenceException` from somewhere unrelated;
  they throw `ArgumentNullException` from `Initialize` like the other eleven now.
- **`AutoGainEffect.Initialize` throws `ArgumentNullException` instead of wrapping it in an
  `AudioException`.** It was the only one of the eighteen that did.
- **`Dispose` no longer calls `Reset()`** on the seven effects that did. It bumped
  `ResetGeneration` on the way out, which made the mixer carry a reset over to a twin that was
  about to be dropped.
- **`Equalizer30BandEffect.Process` names its span `buffer`, not `samples`.** Only matters to a
  caller passing it by name.

### Deprecated

- **`AudioFramePool` and `PooledAudioFrame`.** Decoding is native, nothing rents from them any
  more. `AudioBufferPool` is the managed pool still in use. They join `LockFreeRingBuffer<T>`,
  `AudioRecorder`, `CircularBuffer` and `TrackPerformanceMetrics`, all of which go in 5.0.

### Documentation

- **`EqualizerEffect.SetBandGain` never applied its `frequency` and `q` arguments.** The native
  10-band filter bank runs fixed ISO centres at Q = 1.0 and takes gain only, so the two have been
  inert since 4.0 while the docs told you to set them. The signature stays for source
  compatibility and both the API reference and the XML comment now say what it actually does.
  `Equalizer30BandEffect` is the one that honours a centre and a width.

### Internal

- Dead managed DSP deleted: the complete biquad engine both equalizers still carried after the
  native migration (coefficients written and never read, per-channel state only ever cleared),
  plus `DistortionEffect.SoftClip`, `OverdriveEffect.TubeSaturation` and its tone filter.
- The `#if WINDOWS` MTA init thread removed from both `AudioEngineFactory` copies. No project
  defines `WINDOWS`, and WASAPI lives in cpal on the Rust side now.
- Shared base classes for what was eighteen, nineteen and two copies of the same scaffolding:
  `NativeBackedEffect`, `NativePtrHandle`/`MidiPtrHandle` and `NativeEffectChain`. The effects'
  public surface is unchanged member for member.
- One `NativeLibResolver` behind the three native library loaders, source-linked into the three
  assemblies since they have nothing in common to reference.
- Seven files over 400 code lines split into 32 partials and per-type files; the largest managed
  file is now 381 code lines.

## 4.0.8-preview.6 — 2026-09-05

### Added

- **`GateEffect` and `PitchShiftEffect`.** The engine has had a noise gate and a WSOLA pitch
  shifter for a while and the low-level wrappers were wired for both, but neither had a managed
  `IEffectProcessor` — so nothing could pair them with a native twin and both were out of reach
  from `Process()` and from `AddMasterEffect()`. They follow the usual model: parameter holders
  whose DSP runs on the native engine, with the ranges the Rust side uses. `PitchShiftEffect`
  reports its pipeline latency, so the mixer's delay compensation keeps a shifted track aligned.
  Its `Mix` blends against that delay-aligned dry rather than the original samples — a raw dry
  blend would comb-filter.

### Changed

- **A VST3's `Mix` and bypass go through the bridge on both call paths.**
  `VST3EffectProcessor.Process` used to convert to planar, call the plugin and blend dry/wet
  itself while the mixer went through the Rust bridge — two hosts for one plugin, disagreeing on
  what bypass and mix mean. `Process` builds a standalone bridge from the same plugin instance
  now, and the mixer stopped ignoring `Mix` and toggling the host's own bypass. Both use the
  bridge's soft bypass and dry/wet. `Mix` defaults to 1.0, so this is only audible to someone who
  had set it; in exchange `Mix` works on a mixer chain, where it never did, and bypass no longer
  depends on the host implementing one.

### Fixed

- **A VST3's dry path is delayed by the plugin latency.** The bridge blended an undelayed dry
  against a wet the plugin had delayed, so a partial mix comb-filtered the two and flipping bypass
  shifted the output by that latency — which is why the mixer had to reach past the bridge and
  toggle the host's bypass instead. A dry ring of `latency` frames fixes both, and it keeps
  running at full wet so the dry it hands back after a mix change is not stale by however long
  `Mix` sat at 1.0.

## 4.0.8-preview.3 — 2026-09-04

### Changed

- **`IEffectProcessor.Process` runs on the native engine.** Two call paths remain — the mixer twin
  and a direct `Process()` — but they are one DSP now: every built-in effect holds a
  `NativeEffectEngine`, `Initialize` builds a standalone native instance from the config, and
  `Process` mirrors the parameters that moved onto it and hands it the buffer. Matchering,
  `SourceWithEffects.ReadSamples` and the DSP suite all reach the engine the mixer plays through,
  so the same preset can no longer sound two ways. Same types, properties, presets and
  constructors — the public surface does not move.
- **`Equalizer30BandEffect` takes a Q and a centre frequency per band, `DynamicAmpEffect` an
  initial gain.** All three were accepted, clamped, stored and then dropped on the way to the
  engine. The EQ defaults to the 1/3-octave values, so a filterbank nobody reshapes sounds the
  same; the gain rider's seed is what `Reset` returns to now, instead of unity. Matchering needs
  both: it picks a Q per band and deconvolves its band gains against exactly those widths, and it
  pulls the file down to make room for the EQ boosts and expects the rider to open back up from
  the inverse.

### Fixed

- **An effect with no native twin could stop the mixer.** It was logged and skipped, so it played
  silently; refusing it is right, but refusing it from inside the chain rebuild was not. The
  control tick runs that same rebuild, the cached version never advanced past the throw, and the
  tick then threw every 15 ms: the master clock stopped advancing, `PlaybackEnded` never fired,
  other tracks stopped mirroring, and after 500 passes the loop gave up. The check moved to where
  the caller can act on it — `AddMasterEffect` validates before the effect reaches the list, and
  `SourceWithEffects` gets a validator the mixer installs, which is a no-op off a mixer since
  there the managed `Process` is the chain. The rebuild logs and skips, because the tick is its
  other caller.
- **The gain meters would have frozen.** `AutoGainEffect.CurrentGain` / `InputLevel`,
  `DynamicAmpEffect.CurrentGain` and the limiter's gain reduction were managed properties fed by
  managed state, which nothing updates once `Process` is on the engine. They read two read-only
  parameter ids off the native instance now, falling back to the managed field until it is up.
- **Matchering renders on the engine.** The mastering render built managed effects and called
  `Process` on them, so it went through a parameter model meant for a mixer chain and lost
  anything that model does not mirror. It builds the four native effects by type and addresses
  them by parameter id now. The README's chain order is corrected too — it had the compressor
  ahead of the EQ, while the code has always run the EQ first.

### Internal

- A mixer-free standalone effect surface on the ABI (`ownaudio_v1_standalone_effect_*`) and its
  `StandaloneEffect` wrapper. The mixer keeps its DSP on the audio thread behind a command queue,
  so there was no way to run an effect anywhere else; a twin and a standalone instance are never
  the same handle, since sharing one would race the audio thread.

## 4.0.7 — 2026-09-03

### Added

- **`OwnReverbEffect`.** A 16-line feedback delay network next to the existing Freeverb: pre-delay,
  all-pass input diffusion, per-line low-pass and low-shelf damping, LFO-modulated read taps,
  tapped early reflections, mid/side width and a ducker driven by the dry signal. `Decay` is a real
  RT60 in seconds because the Hadamard feedback matrix is orthogonal, so the loop itself neither
  gains nor loses energy. 14 presets, and the delay lines are sized for the widest `Size` at
  construction, so `Process` never allocates.
- **`StreamingSource.LookAheadSeconds`.** How far ahead the pump renders is no longer a private
  constant. The 0.12 s default is invisible on anything scheduled — a metronome, a sequenced part —
  but it is the whole latency of a generator being *played*, so a VST instrument fed from a MIDI
  keyboard through a `StreamingSource` was about 120 ms late and unusable for practice. Setting it
  lower trades CPU for latency: the pump tops the feed up more often, and the nap on a full feed
  follows the look-ahead down instead of sitting at the fixed 4 ms poll. Clamped to
  `MinLookAheadSeconds` (5 ms — under that the feed starves before it fills, which is dropouts, not
  lower latency) and `MaxLookAheadSeconds` (1 s). A change takes effect once the audio already
  queued has drained; flushing it would only click.

### Changed

- **`AudioConstants.MaxAudioSources` is 30, up from 25.** A full band plus MIDI instruments runs
  out at 25, and the ceiling only costs what it says when every one of those sources is being
  time-stretched.

### Fixed

- **Two threads in the mixer could free a track's ring buffer twice.** `mixer_from_ptr` and
  `capture_from_ptr` handed every caller a `&mut` to the same state, and nothing on the managed side
  ever promised the calls arrive one at a time. Two threads inside `MixerController` meant two
  `&mut` to one retirement queue, and a removed track's ring buffer was dropped twice — a segfault
  in `Arc::drop_slow` hours into a session, with nothing in the log pointing at it. The state now
  lives behind a mutex and both cast helpers return a guard, so every entry point is serialized by
  construction. The lock is control-side only: once a stream has taken the mixer the audio thread
  owns it outright, so no render block ever waits on it.
- **The audio thread could render one block with a half-written output route.** `load_routing` is a
  seqlock, and it read the route table `Relaxed` but closed with an `Acquire` load of the version.
  Acquire only orders what follows it, so on a weak memory model — every ARM machine, meaning every
  Apple Silicon Mac and every phone — those table loads were free to sink below the check and pick
  up a route the control thread was still writing. The reader accepted it as consistent, and a
  channel went to the wrong output for one block. An `Acquire` fence before the version check pins
  the loads above it. The existing torn-route test failed 8 runs in 30 before the fix and 0 in 60
  after it.
- **Sustained tones bubbled on a streaming source that never changed tempo.** The rust-native path
  pinned the SoundTouch stage on for every `StreamingSource`, so a unity-tempo generator — a synth,
  a VST instrument fed from a keyboard, a metronome — was routed through overlap-add for the life of
  the track whether or not anything was being stretched. The stage is now pinned on the first
  non-unity tempo or pitch and stays pinned from then on, so later changes still land on a warm
  FIFO.

## 4.0.6 — 2026-08-27

### Added

- **`Log.Sink`.** Every line that passes `LoggerLevel` is handed to the host, so the engine's
  diagnostics can go into a file, an `ILogger`, a UI panel or a bug report. Until now the only
  destination was `Console.Write`, which is nowhere in a GUI, Android or iOS app — the init lines
  reporting what the device actually granted were unreachable exactly where they are needed.
  Subscribing turns the console fallback off, and a handler that throws or logs from inside itself
  is ignored rather than allowed to take the caller down.
- **`Log.ToFile`.** Opt-in file logging that cannot fill the drive: the live file rotates into
  numbered siblings at `maxFileSizeKb`, only `keepFiles` generations are kept, and disk use is
  therefore capped at roughly `maxFileSizeKb × (keepFiles + 1)`. Rotated files past the count, and
  past `maxAgeDays`, are pruned when the file is opened — at open, because a process that crashes
  never gets to clean up on the way out.
- **The shared capture stream reports its faults.** `ownaudio_v1_capture_get_error_state` is the
  capture counterpart of the output stream's error state, and the mixer control tick now polls both.
  A capture device lost mid-session used to take every input source silent with nothing in the log;
  it raises `StreamFaulted` and a fatal log line. `AudioStreamFaultEventArgs` carries a `Direction`
  saying which side died.
- **Orphaned temp files are swept once per process.** A killed process leaves its stream-decode spill
  (`ownaudio_stream_*`) or matchering work directory (`enhanced_preset_*`) in the temp directory
  forever, since the dispose or `finally` that removes them never ran. Entries older than 24 hours
  are deleted at engine init and before the next spill is written.
- **`FileSource.GetPeaks`.** Signed peaks for a waveform display in one decoder pass. Building that
  curve out of `GetFloatAudioData` meant either holding the whole file in memory or walking it in
  windows — and every window opened a decoder of its own, so a four minute stereo track cost six
  opens and a few hundred megabytes of large-object churn per track just to draw a few thousand
  pixels. The scan buckets the file into as many points as the display asks for and keeps the
  loudest sample of each, sign and all, so nothing file-sized is ever allocated. A container that
  will not say how long it is halves its own bucket resolution as the scan runs, so it needs no
  length up front either.
- **`AudioMixer.SessionLoad` and `ResetSessionLoad`.** The DSP load of the session's device callback,
  where until now the host could not reach it: `AudioOutputStream.GetLoad` sits on a stream the
  mixer keeps to itself. This is the only dropout signal on the rust-native path — the mixer renders
  inside the callback, so no ring ever drains and every underrun counter in the process legitimately
  reads zero. A late block shows up as `PeakLoad` crossing 1.0.
- **Initialize reports what the device granted.** Every adaptation between the requested
  configuration and what the hardware serves was silent: a device may open wider than asked —
  CoreAudio hands a 2 in / 4 out box back as 4 for a stereo session — and the render ring the engine
  settles on is rarely the depth the config named. Both decide latency and which physical socket a
  route reaches. Init and the device-switch lines now put the opened widths next to the requested
  ones, with the granted ring in frames and ms and the buffer; the shared capture bridge, which had
  no logging at all, names its device and the width it opened at — the range an `InputSource`'s
  `CaptureChannels` may address, and otherwise unknowable. The figures also survive a native session
  taking the device, which is the mode everyone runs in: the engine's own streams are closed by
  then, so the callback and ring numbers used to read zero and the widths quietly fell back to the
  request, indistinguishable from a real answer.
- **`AudioConfig.Validate(out string? error)`.** A config is rejected before a single device is
  touched, and "invalid audio configuration" left the host guessing between nine settings. The
  overload names the field that failed and why, and every call site reports it.
- **`AudioConfig.OutputRingFrames`**, with `MaxOutputRingMilliseconds`, `MinRingFrames` and
  `MaxRingFrames` — the requested ring depth in frames, inside the range the native side accepts,
  and 0 when the request is out of range.

### Fixed

- **Raw extraction held the file three times over.** `GetFloatAudioData` decoded into a
  `MemoryStream`, copied that out with `ToArray`, then copied it again into the `float[]` it
  returned — three full-size buffers on the large object heap for one read, and a five minute
  stereo song is over eighty megabytes each. The read now sizes its result up front from the
  stream info and decodes straight into it, growing instead when a header lied about the duration
  or the container never gave one. `GetByteAudioData` returns the same bytes it always did.
- **The log file never said what day it was.** Lines carry `[HH:mm:ss]` and nothing else, so a file
  holding more than one day's runs reads as if the clock jumped backwards. Opening or rotating the
  file now writes a dated line first.
- **A disabled logger still printed exceptions.** `Log.Error` and `Log.FatalError` wrote the
  exception straight to the console, outside the level check, so a host that turned logging off got
  the exception line anyway — without the message that says what failed, since that one was filtered
  out. Both now go through the level filter as one line, and carry the whole inner-exception chain
  and the stack trace instead of just the type and message.
- **A route the engine cannot render is rejected instead of silently truncated.**
  `ownaudio_v1_track_set_output_route` took a route longer than the 16 channel reach by dropping the
  tail, took a source channel the track has not got by rendering silence there, and took a NaN gain
  that spreads across the whole bus. All three now come back as `UnsupportedConfig` with a message,
  the track keeps the routing it had, and the mixer reports it — the catch around the route apply
  could not fire before, because nothing ever failed.
- **`BufferSize` never reached the native session path.** `OpenOutput` always took the platform
  default there, and that is the whole latency knob on the session path, since the mixer renders in
  the device callback and stacks no ring on top of it.
- **An attach the engine refuses no longer leaves a half-wired track.** An output route or capture
  map rejected while a source was being added threw out of `AddSource`, with the source already
  registered, while the identical failure on the control tick was caught and logged. Both log now
  and leave the track playing plain.

## 4.0.5 — 2026-08-24

### Fixed

- **Removing an effect could free a plugin under the audio thread.** Track level effect edits were
  only picked up by the 15 ms control tick, so `RemoveEffect` and `ClearEffects` returned while the
  native twin was still on the chain and being called every block by the real time thread. Disposing
  the effect right after — a VST3 in particular — freed the plugin out from under that thread.
  `SourceWithEffects` now runs the reconcile on the caller's thread, through a hook the mixer
  installs when the source is attached, and its `Dispose` clears the chain before freeing anything.
- Reconciling no longer rebuilds the whole chain: the pairs matching the new list up to the first
  difference stay in place, so adding an effect during playback keeps the reverb tails and
  compressor envelopes already running on that track instead of wiping them.
- `RemoveSource` could not detach a source that had been disposed first, because it read the (now
  null) track off the source. The mixer keeps its own map and removes the native track either way.
- A source hot added to a running mixer is put on the master clock before it is played, instead of
  running from the head of the file until the next control tick.
- An effect with no native twin is reported through `Log.Warning` on both the track and the master
  path. The track path said nothing at all, and the master path only wrote to `Debug`.
- **Five engine device tests never ran.** They injected `_engineStatusValue`, `_isDeviceDisconnected`
  and `_disconnectedOutputDeviceName` through reflection — fields belonging to the removed
  `NativeAudioEngine` — so the helper fell through to `Assert.Inconclusive` every time, and
  `Start_NoLongerPausesDeviceMonitoring` read a missing `_isMonitoringPaused` field and passed on the
  null fallback. They now assert what the Rust backend actually does: `Status` only walks
  Idle/Running/Error, the four hot plug events are declared and never raised,
  `Pause`/`ResumeDeviceMonitoring` are no-ops, and `GetStream` returns `IntPtr.Zero` because the Rust
  engine keeps its streams behind SafeHandles. Putting hot plug back will fail these on purpose.

### Changed

- `AttachToClock` is a no-op when the source already rides that clock. Re-attaching used to detach
  and seek back to the same position, and since `AddSource` and `AddSourcePrepared` attach every
  source they register, a caller that also attached by hand paid a pointless seek on every add.
  `IMasterClockSource` documents that the mixer does the attaching, and that `StartOffset` has to be
  set before it.

### Documentation

- The redundant `AttachToClock` calls are gone from the recipes, the concept and API pages, the
  package READMEs and the sample projects — they taught a step nobody needs. The multitrack player
  example started its tracks before they reached the mixer and now registers first and plays second,
  and the Android sample sets `StartOffset` before adding, since the offset is read when the source
  is attached.

## 4.0.5-preview.3 — 2026-08-23

### Added

- **Per-source output routing.** `OutputRoute` is destination indexed: bus channel `dst` takes source
  channel `SourceForChannel[dst]` at `Gains[dst]`, with `-1` for a bus channel that gets nothing from
  this source. Two destinations may name the same source channel, which is the fan-out — one mono
  click onto two physical outputs — that the source indexed `OutputChannelMapping` cannot express.
  The old map stays on its own branch rather than being converted, because it can sum several source
  channels into one bus channel and folding that into a destination indexed table would silently
  change what existing callers hear: set `OutputRoute` and it wins, leave it null and the map is
  still in charge. Both `BaseAudioSource` and `SourceWithEffects` carry it, with a `RouteTo`
  shorthand, and the mixer reconciles a changed route on its control tick, so a live re-patch never
  reopens a stream.
- **Per-track processing width.** `FileSource.DecodeChannels` decouples a track from the mixer bus:
  a stereo file on an eight channel bus used to be decoded, time stretched and run through its effect
  chain at eight channels, and now costs a stereo pass, with only the summation into the bus wide.
  Null keeps the previous behaviour. On the native side `track_open_file` and `track_open_memory` set
  the track's width from what they actually decoded; callers passing the session channel count — which
  is everyone today — see no change.
- **Master channel scope.** `AudioMixer.MasterChannelScope` confines the master chain, gain and pan to
  named bus channels, so a click feed on 3/4 reaches the driver as it was mixed instead of being
  squashed by the limiter working on the main pair. It runs in a pre-allocated scratch — two memcpys
  per block, no allocation — and is handed to the session at creation, so a scope set before the first
  source is added is not lost.
- **Shared capture.** `InputSource.CaptureChannels` names the physical channels a track takes, and the
  mixer moves onto a shared capture bridge: one device stream fanned out to every live input instead
  of one stream each. On ASIO that is the only workable shape, since the driver takes a single client
  and every registered callback walks its buffers. The default map still repeats the last channel, so
  a mono microphone fills a stereo track the way it always did. `CaptureBridge` attaches and detaches
  tracks to physical channels, and re-attaching replaces a track's map, which is how a live re-route
  happens without touching a stream. The per-track `AddInputTrack` path is unchanged.
- **`AudioConfig` describes the two directions separately.** A 2-in / 8-out interface cannot be
  written down with `Channels` alone, so `OutputChannels` and `InputChannels` join it, both nullable
  and both defaulting to null, which resolves to `Channels` — exactly the previous behaviour.
  `EffectiveOutputChannels` / `EffectiveInputChannels` say what each direction really asks for, and
  `Validate()` measures each channel selector against its own direction's width instead of against
  `Channels`, rejecting an index past `MaxRouteChannels` since nothing beyond 16 is routable. The
  output side follows `EffectiveOutputChannels` end to end — wrapper ring, mix bus, device stream — so
  the producer and the stream cannot disagree.
- The requested width is only a request, so `AudioEngineWrapper.ActualOutputChannels` and
  `ActualInputChannels` expose the widths the streams really opened with; the engine type itself is
  internal and they were unreachable from managed code. Underneath, both stream directions report the
  channel count they were opened with, which the requested width never told anyone.
- Managed bindings for all of it: `AudioTrack.SetOutputRoute` / `ClearOutputRoute` / `SourceChannels`,
  `MultiTrackSession.MasterChannelScope` and an `AddFileTrack(path, channels)` overload, `CaptureBridge`
  with transport and device side peaks, and `ChannelCount` on both stream types.
- Every FFI export here is new — `ownaudio_v1_track_set_output_route` / `_clear_output_route`,
  `_track_set_source_channels`, `_mixer_set_master_channel_scope`, the `ownaudio_v1_capture_*` family
  with `_track_attach_capture` / `_detach_capture`, and the per-direction channel count exports. No
  existing signature, parameter order or struct layout changed, and `ABI_VERSION` stays 1.

### Fixed

- **Every WAV was 8 bytes short.** The header patch subtracted 8 from a value that was already the
  file length minus 8, so every file `WaveFileWriter` produced declared itself 8 bytes shorter than it
  is. Tolerant players ignore it; strict ones drop the last two stereo frames. Found while covering
  the writer with tests, which now check the header byte by byte and exercise the source-to-WAV loop
  end to end.
- **A latent tear in the routing tables.** Dropping a table's length to zero for the duration of a
  write only protects a reader that loads the length inside the write window; one that loaded it a
  moment earlier still walked a table being rewritten under it. It is a seqlock with bounded retries
  now, and the track keeps its last clean snapshot, so a read landing mid-rewrite costs a block of
  staleness rather than a block of wrong routing. A stress test covers it.
- The MT3 raw f32 sample read goes through `as_chunks` to satisfy clippy.

### Documentation

- Routing is documented end to end: `OutputRoute` with fan-out, per-source decode width, capture
  channel selection and the master scope, plus a recipe that puts playback on 1/2 and a click on 3/4
  with the limiter kept off the cue feed. `AudioConfig` gains the per-direction widths, with a warning
  that the requested width is only a request and the real one has to come off the engine.
- **WAV writing was missing entirely.** `StartRecording` was documented, but `WaveFileWriter` — the
  public writer behind it, and the way to get any single source onto disk — was not mentioned
  anywhere. It is on the mixer page, in the recipes and in the main README now; the snippets are the
  loop the new tests cover, including the `Play()` call without which a source only hands back
  silence. The sidebar is duplicated across all thirteen pages, so the new anchors were patched into
  every one of them.

## 4.0.5-preview.2 — 2026-08-23

### Fixed

- **Output devices that only advertise a wider channel count were rejected.** CoreAudio reports a
  single channel count per device, so a 2-in / 4-out interface only ever advertises four outputs and
  an exact match validation turned it down outright. Output validation now adapts the same way the
  input side already did: the mix keeps the session's own width until the last step spreads it into
  the device buffer — channel *i* goes to channel *i*, unused outputs stay silent, and narrowing to
  mono averages.

## 4.0.5-preview.1 — 2026-08-20

### Added

- **The buffer size the driver granted is readable.** `FramesPerBuffer` echoed the size that was
  requested even when the driver rounded it, while its own documentation promised "what the device
  actually gave us" — so the contract said one thing and the code did another, and a host had to
  infer the real size from callback drain sizes. cpal treats a fixed buffer size as a request and
  never reports back what was settled on, and `FramesPerBuffer` is read at init (the engine wrapper
  and the mixer size their buffers from it), so it has to stay the request. The callback length —
  the only ground truth — is now recorded on both directions and surfaced as
  `AudioEngineWrapper.OutputCallbackFrames` and `InputCallbackFrames`, 0 until audio has run. Two
  properties rather than one because outside ASIO the render and capture sides need not agree, and
  they report the most recent callback rather than a fixed contract: ASIO holds one size, WASAPI
  shared and CoreAudio may vary the block. No extra work on the audio thread — the frame count was
  already being computed for the load counters.

- **The output render ring depth is configurable.** It was a fixed 0.1 s in the FFI layer, and
  because the producer keeps the ring topped up, that depth was paid as output latency on every
  buffer no matter how small the device buffer was — for live monitoring it was the single biggest
  term. `AudioConfig.OutputRingMilliseconds` sets it, defaulting to 100 so nothing moves for
  existing users. Underneath it is a new additive export, `ownaudio_v1_open_output_stream_ex`,
  taking the depth in frames; the old entry point delegates to it with 0 = default, so the ABI
  version stays put and C consumers are untouched. A request shallower than three device buffers
  is pulled back up — a ring under one callback period underruns every time — and
  `AudioEngineWrapper.OutputRingFrames` reports the depth that was actually used, so a clamped
  request is visible rather than silent. That floor also fixes a latent case: an 8192-frame device
  buffer used to get a 4800-frame ring and partial-read on every callback.

- **Matchering can drive a live chain instead of rendering a file.** The whole matching pipeline
  was only reachable as an offline renderer — file in, 24-bit wav out — with the interesting part,
  the settings it computed on the way, private. Three additions expose it without touching the
  offline path: `AnalyzeAudioBuffer(float[], int, int)` runs the same segmented analysis on samples
  already in memory (no `FileSource`, no static lock, no decode round trip — `AnalyzeAudioFile` now
  delegates to it, so the two cannot drift apart), `CalculateProfile` returns a `MatcheringProfile`
  carrying the 30 band gains, Q factors, compressor and AGC settings, and `GetPresetTargetSpectrum`
  builds a preset's target spectrum entirely in memory instead of writing two temp wavs, cached per
  system.
- `CalculateProfile` defaults its `fixedQ` to `AudioAnalyzer.NativeBandQ` (4.318474), the constant Q
  of the native 30-band equalizer, because the engine has no per-band Q parameter — solving the
  filter bank against the optimized per-band Qs would model a bank that is not the one making the
  sound. `fixedQ: 0` still gets the per-band Qs, which is what the offline render uses.
- `cutOnly` (on by default) drops the whole curve so no band is boosted, for chains with no gain
  stage in front of the EQ; the AGC behind it takes the level back. The shift stops short of
  pushing the deepest cut into the ±9 dB clamp, and `CutOnlyShiftDb` reports what was applied.

### Fixed

- **The equalizer's "soft" limiter was a step, not a knee.** Above 0.95 it computed
  `0.95 * tanh(x)` instead of scaling into the headroom, so a sample crossing the threshold
  did not saturate — it dropped from 0.95 to 0.70, a 2.6 dB notch cut straight out of the
  waveform, and the output could never reach past 0.95 however hard it was driven. It now
  squeezes everything past the threshold into what is left below unity, joining the linear
  part with a continuous knee (same value and same slope at 0.95) and asymptoting at 1.0.
  **This changes how the EQ sounds** on anything it boosts past 0.95; below that nothing
  moves. Both the managed `EqualizerEffect` and the native port carried it, as did the f64
  reference the native port is tested against — which is why comparing the two to each other
  never caught it. Both sides now have a test that measures the knee itself.
- That step is also what made the native reference comparison platform-dependent: one sample
  landing on the far side of the discontinuity is worth −54.3 dB of RMS error against a
  −60 dB budget, so 1 ulp of libm difference between glibc and Apple's decided whether the
  test passed. It was green on aarch64 and red on x86_64 for the same commit.
- **The test suite read the developer's own SmartMaster presets.** `SmartMasterEffect` loads
  presets from `~/.ownaudio/smartmasterpresets` and only falls back to the factory curves when
  that fails, so any test calling `LoadSpeakerPreset` measured whatever happened to be saved on
  the machine. A Club preset saved months earlier held +4 dB at 20 Hz where the factory curve
  has +1.5, which kept a stale expectation green locally and red on CI — and it masked a second
  failure entirely. Presets now take an internal directory override (the public surface is
  unchanged) and every test run gets its own empty folder.
- The SmartMaster long-duration stability test compared the very first block against the tenth.
  The chain starts from zeroed filter states with the compressor not yet engaged, so those
  blocks are it settling in — it converges monotonically and is within 0.05 dB by the tenth.
  Reading the transient as drift, the test measured 1.47 dB against a 0.5 dB budget. Both
  readings are now taken after the chain has arrived, which is what "maintains stability" means.
- The `sine_wave_output_smoke` integration test is `#[ignore]`d: it opens a real output device,
  which a headless CI runner does not have, so it failed the whole Rust job. Run it with
  `--ignored` on a machine with a sound card.
- **The phaser barely did anything.** Its all-pass coefficient is built correctly —
  `a = (t−1)/(t+1)` for `t = tan(πf/fs)`, which comes out negative anywhere well under Nyquist —
  but the difference equation applied `−a`, and flipping that sign moves the stage's corner from
  the nominal frequency to about 23 kHz. Six cascaded stages shifted roughly 3° across the audio
  band instead of 540°, so the dry signal and the phase-shifted copy never cancelled and there was
  no notch to sweep: a steady tone moved 0.007 dB where a working phaser moves several dB. Fixed
  on both the managed and the native side, which carried the same equation. **This changes how
  every phaser preset sounds** — the effect is audible now, so settings dialled in against the
  broken version will be far stronger than before.
- **The delay crashed on the real-time thread for most delay times.** A time that is not a whole
  number of samples — 150 ms at 48 kHz is 7200.0005 — leaves the read position a hair below zero,
  and the negative wrap rounds it straight back up to exactly the buffer length in f32. The
  interpolation's second index was clamped, the first was not, so it indexed one past the end the
  moment the write pointer caught up with the delay length. Both the managed and the native delay
  carried it, the native one on all three code paths.
- **The native flanger had the same overrun**, and hit it far more easily: its LFO makes the delay
  fractional on every single sample. The managed flanger uses an integer delay and was never
  affected.
- **`DynamicAmpEffect.Reset()` did not restore the state the constructor set.** The preset
  constructor primes the level estimate at −20 dBFS so the AGC does not slam the gain on the first
  block; reset zeroed it instead, so an effect that had been reset behaved differently from a fresh
  one for about a second.
- **SmartMaster measured the low end against an absolute level.** The subwoofer step compared a
  broadband RMS to a fixed −40 dBFS, so the verdict moved with playback volume, mic gain and
  distance, and room rumble could carry it on its own. It now falls out of the pink noise pass in
  three tiers: a capture-level gate so a dead mic cannot read as a healthy system, a weak-low case
  left to the EQ, and a subharmonic case limited to systems that carry 40–80 Hz but run out under
  it — the synth is an octave divider, so on a box already down at 60 Hz it would only write
  energy further down. `SubharmonicMix` ramps 0.08–0.18 with the deficit instead of snapping to a
  fixed 0.15. The separate 2 second low-frequency pass is gone, which also makes the measurement
  shorter.
- **The spectrum analyzer read the wrong frequencies.** The captured audio went into the FFT
  interleaved, which drags every band down an octave, and each band averaged over its bins, which
  tilted the whole readout by 1.5 dB per octave. Both skewed the EQ correction, not just the low
  end verdict. The per-band deviation is now taken against the same noise run through the same
  analyzer, so the window's low-frequency smearing cancels too and a perfect system reads 0 dB at
  every band.

### Changed

- The `HiFi` speaker preset drops its subharmonic mix from 0.12 to 0.06 — a bookshelf pair may not
  reach where the octave divider writes.

### Documentation

- `SmartMasterConfig` in the effects API page listed a `SubharmonicFreqRange` field that does not
  exist; replaced with the real `SubharmonicLowLevel` / `SubharmonicHighLevel` band levels.
- **The FFmpeg fallback described everywhere was removed in 4.0 and never came back.** There is no
  FFmpeg code left in the product — no library loading, no process invocation, in either the
  managed or the native layer — but the package READMEs still told users to `brew install ffmpeg`
  for "any format the native backend cannot handle", and the reference page documented an
  `FFmpegConfig.CustomLibraryPath` / `IsAvailable` API that does not exist. Corrected in
  `README.Desktop.md`, `README.Basic.md`, `Ownaudio.Core/README.md`, `index.html`,
  `api-reference.html` and `troubleshooting.html`; the misleading comments in `RustNativeDecoder`
  and in four places on the Rust side, all claiming FFmpeg decoding lived in the other layer, are
  gone too. A format outside the Symphonia list now honestly fails.
- **The Matchering page called every entry point static and named four `PlaybackSystem` values that
  do not exist.** `AudioAnalyzer`'s methods are instance methods, the namespace is
  `OwnaudioNET.Features.Matchering` rather than `OwnaudioNET.Features`, and the enum has ten members
  (`ConcertPA`, `ClubPA`, `HiFiSpeakers`, `StudioMonitors`, `Headphones`, `Earbuds`, `CarStereo`,
  `Television`, `RadioBroadcast`, `Smartphone`) — not `Club` / `Car` / `Studio` / `HomeTheater`. None
  of the samples in `api-advanced.html` compiled as printed.
- The desktop and mobile package READMEs advertised vocal removal as a feature of the package and
  opened their quick start with `using OwnaudioNET.Features.Vocalremover;` — a namespace neither
  package contains, so the sample did not compile. Vocal separation now points at the separate
  `OwnVocalRemover` add-on, as the site already did; the mobile README says outright that it is
  desktop only.

## 4.0.4-preview.2 — 2026-08-09

### Added

- **Effect chain tap.** `mixer.CreateEffectTap(sourceId)` and `mixer.CreateMasterEffectTap()` hand
  back an `EffectTap` carrying the same block of audio twice — as the chain received it and as the
  chain left it. The Rust mixer mirrors each rendered block into a pair of lock-free rings on both
  sides of the chain; a slow drain drops whole pre/post pairs rather than one side alone, so the
  two streams can never slide apart. The tap sits ahead of gain, pan and delay compensation, and
  holds the dry side back by the running effects' latency, so a look-ahead limiter or a hosted
  VST3 does not smear the comparison.
- `EffectSpectrumAnalyzer` — a live before/after spectrum over a tap. Hann-windowed, sine
  calibrated (a full-scale tone reads 0 dBFS), with the magnitudes exposed as dBFS spans and the
  bin centres in Hz.
- `SourceWithEffects.ActiveEffectLatencySamples` — the latency of the effects actually running,
  as opposed to `EffectLatencySamples`, which counts bypassed ones too so PDC alignment stays put
  across a bypass toggle.

### Documentation

- The site claimed 17 built-in DSP effects on the pages that describe the C# API, but only 15 of
  the Rust engine's 17 are surfaced there — `Gate` and `PitchShift` have no managed wrapper, and
  the effect table on the same page always listed 15. Corrected everywhere the count refers to the
  managed API; the architecture table still says 17 for `ownaudio-core`, now with the split spelled
  out.

## 4.0.4-preview.1 — 2026-08-09

### Added

- SmartMaster is laid out like a dbx DriveRack style PA processor now: everything that shapes
  the program runs before the crossover, everything that protects the drivers runs after it,
  per band. New stages are a 24 dB/oct subsonic high-pass, an 8-band sweepable input parametric
  EQ, and an output section with per-band trim, alignment, polarity and driver-protection
  limiters behind an explicit `CrossoverEnabled` switch. The native parameter map grew to 0–91
  with full managed mirroring.
- `CompressorEffect.KneeWidth` — the soft-knee width, what dbx calls OverEasy.
- `SmartMasterEffect.SanitizedSampleCount` — how many NaN/Inf samples the chain has had to zero
  out, since `Process` can no longer log from the audio thread.

### Fixed

- **30-band EQ transfer.** The band Q ran 0.6–1.4 on 1/3-octave centres, so every bell was about
  1.4 octaves wide and a drawn curve summed to roughly 5× its written values. It is constant-Q
  (4.318) now, and the built-in preset curves were redrawn against the corrected transfer.
- **Limiter gain law.** The required gain divided by the excess twice (`thr²/peak²`), so a peak
  6 dB over threshold was pulled 12 dB down and the output ducked 6 dB *under* the threshold.
- **Limiter look-ahead.** The ring buffer was exactly the look-ahead long, so the read index
  landed back on the write index: no delay at all, while `LatencySamples` reported one — and
  reported it in interleaved samples, double the real figure on stereo. The limiter is
  frame-based and stereo-linked now, with a window-minimum deque replacing a per-sample linear
  scan, and `LatencySamples` is in frames.
- **Subharmonic synth.** It band-passed 40–120 Hz into a waveshaper, which makes harmonics
  rather than subharmonics, and crossfaded the result over the program — at mix 0.4 the whole
  mix dropped 4.4 dB. Replaced with a two-band octave divider (48–72 → 24–36 Hz, 72–112 →
  36–56 Hz) added in parallel.
- **Compressor detection.** A single envelope walked the interleaved samples, so stereo channels
  drifted apart and the configured attack/release were effectively halved. Detection is per
  frame off the loudest channel.
- **SmartMaster compressor threshold** was fed the config's linear 0–1 value straight into a
  dB-facing property, pinning it at 0 dBFS in managed mode while the native side converted it
  properly.
- **Matchering spectrum measurement.** Band readings averaged bin magnitudes and normalised by
  the window's coherent gain — correct for an isolated sine, wrong for broadband material, and
  scaling as `1/sqrt(fftSize)`, so a 44.1k source and a 48k reference came out about 3 dB apart
  before comparison. Band power is now normalised by the window's noise power, Flat-Top gave way
  to Hann, band edges are geometric 1/3-octave ones widened where the transform cannot resolve
  them (the 20 Hz band spanned one bin at 48k and none at 44.1k), the FFT size comes from a
  fixed 0.35 s window, and outlier statistics moved to dB.
- **Matchering EQ curve.** The per-band delta carried the broadband level difference with it, so
  a source 6 dB down got +6 dB on every band — a gain change dressed as EQ, which the AGC then
  corrected a second time. The offset is removed and handled as gain, the per-band limit is
  ±9 dB rather than ±18, and the wanted curve is deconvolved against the filter bank's own
  response so the realised curve lands within 0.11–0.35 dB of the request instead of 1.31–2.41.
- **Matchering chain order.** The compressor ran before the EQ, controlling the uncorrected
  signal while the EQ boosted bands underneath it, and its threshold was derived from the
  original RMS while the audio was pushed down by up to 12 dB of pre-gain.
- **Segment position weight** read `StartTime / (StartTime + Duration)`, which is not a position
  in the track — past about 40 s every segment scored above 0.8.
- 16 and 24 bit WAV writes round instead of truncating toward zero, and carry highpass TPDF
  dither.

### Changed

- SmartMaster's AutoEQ smooths the measured deviation over three bands, aims at a house target
  curve and applies 65 % of it, with short boost caps — a room is not minimum phase, and filling
  a null costs headroom without filling it.
- Matchering analysis caches its window and FFT context per sample rate, treats segments as
  views over the shared buffer instead of copies, and runs across cores.
- The managed SmartMaster chain no longer calls `Parallel.Invoke` or logs from `Process`, and
  every IIR state is denormal-flushed.

### Breaking

- `SmartMasterConfig.SubharmonicFreqRange` and `ParametricEQGains` are removed. Neither did
  anything; the parametric stage is `ParametricEQ` (8 `ParametricBand` entries) now, and
  `ParametricBands` is 8.
- Existing 30-band EQ presets need retuning: with constant Q the same gain values produce about
  a third of the boost they used to.
- `LimiterEffect` genuinely delays by its look-ahead now. Offline callers should flush and shift
  by `LatencySamples`, as `Matchering` does.

## 4.0.3 — 2026-08-07

### API

- `ChordDetect.DetectFromFile` and `DetectFromFiles` now take an optional
  `Action<double>? progress` callback that reports 0..1 over the whole job — decoding, note
  transcription, tempo detection and chord analysis, weighted by phase. With the MT3
  transcriber an analysis is minutes of work on a full song and there was no way to show that
  to the user. The parameter is last on both overloads, so existing calls are unaffected, and
  without a callback the transcription percentage still goes to the log as before.

## 4.0.2 — 2026-08-04

### Fixed

- BPM detection was inaccurate in several ways at once. The spectral flux was computed in the
  power domain instead of magnitude, which gave an accented beat a squared weight and locked the
  autocorrelation onto the accent period — tempi from about 112 BPM up came back halved on
  ordinary kick/snare material. On top of that the log-Gaussian tempo prior is symmetric, so above
  `PREFERRED_BPM * sqrt(2)` (169.7 BPM with the old centre of 120) the half tempo won on prior
  weight alone and everything fast was reported at half speed.
- The estimate only ever looked at the last 8 seconds of input. Since `ChordDetect` feeds a whole
  track and asks once at the end, the outro decided the tempo: a fade, a reverb tail or trailing
  silence produced a confident wrong answer (silence came back as 190 BPM). Every analysis window
  now folds into an accumulated autocorrelation, so the whole track has a say.
- No confidence check at all, and the final `clamp` made failures look like plausible readings —
  white noise reported 152 BPM, digital silence 190. Below a minimum peak correlation the detector
  now returns 0, and the "enough data" threshold went from 1.7 to 4 seconds, which was also the
  point below which slow tempi could not be represented at all and came back doubled.
- Onset frames are twice as dense (64-sample hop instead of 128) for finer lag resolution near
  `MAX_BPM`, and a candidate is compared against its twice-as-fast reading, so a pattern accented
  on every other beat no longer reads as half tempo. `get_bpm` is now allocation-free as well.

## 4.0.1 — 2026-08-03

### Diagnostics

- Every `catch` block in the audio package now reports through `Ownaudio.Core`'s `Log` instead of
  discarding the exception, and the silent failure returns beside them (`-1` / `false` / `null` on
  the device and stream paths) report the same way.
- Initialization, teardown and parameter changes are logged across the engine, mixer, sources,
  network sync and VST3 hosting.
- Real-time code stays off the logger. Audio-rate handlers count their failures and emit one line
  on the first hit plus a total on reset or dispose; control-rate and network loops report the
  first occurrence and every Nth after it, so a stuck fault stays visible without flooding.

### API

- `Log.LoggerLevel` now starts at `Disabled` instead of `Info`, so the library is silent unless
  asked otherwise.
- `OwnaudioNet.Initialize` and `InitializeAsync` take an optional `logLevel` argument that turns
  the console logger on. It sits last on every overload, so existing positional calls keep
  compiling; `Log.LoggerLevel` can still be changed at any time while the API is running.

## 4.0.0 — 2026-07-27

The whole audio engine was rewritten in **Rust**. Everything below the public C# API — device
I/O, decoding, resampling, mixing, effects and the real-time thread — is now native code reached
through a versioned C ABI. The managed platform engines (WASAPI / PulseAudio / CoreAudio written
in C#) are gone, and so is the managed mix thread: audio data never travels through the GC heap
any more.

The public C# API was kept as close to 3.x as possible, but this is a major version and there are
breaking changes — see [Breaking changes](#breaking-changes).

### Engine

- New Rust workspace: `ownaudio-core` (engine, mixer, decoders, resampler, effects, ring buffer,
  RT guards), `ownaudio-ffi` (the C ABI surface) and `ownaudio-soundtouch` (time-stretch / pitch).
- Native-only real-time path — the managed mix thread and `OnSamplesRead` pipeline were removed;
  the Rust mixer is the only mixing path.
- Host API selection: **WASAPI**, **ASIO**, **CoreAudio**, **ALSA** and **AAudio** (Android).
- Symphonia-backed streaming decoder with prefetch is the primary decoder; the managed decoders
  and managed DSP were removed and `AudioDecoderFactory` is native-only.
- Resampler switched from `SincFixedIn` to `FftFixedIn` for SIMD acceleration, and made
  allocation-free on the RT path.
- cpal audio callbacks and every FFI `destroy` function are panic-guarded, so a Rust panic can
  never unwind across the real-time or FFI boundary.
- ABI versioning (`ownaudio_v1_get_abi_version`) with two-sided struct-size parity tests, so a
  mismatched native binary fails loudly instead of corrupting memory.
- Library version is read from the assembly instead of a hardcoded constant.

### Mixing and sources

- Native per-track chain: volume, pan, tempo, pitch, effects and plugin delay compensation all run
  in Rust.
- Equal-power stereo pan for both sources and master.
- Native master volume and peak metering.
- Native per-track start offset (silence pre-roll plus content seek).
- `SampleSource`, `InputSource` and `FileSource` were ported fully to the native chain;
  `FileSource.ReadSamples` decodes synchronously and the managed source threads are gone.
- New `StreamingSource` with callback-driven native playback.
- Sample-accurate `play_all`, additive multitrack mixing, atomic parameter updates and
  anti-zipper gain ramps.
- Lock-free mixer command queue with a self-draining controller, so the retire queue can't back up.

### Effects

- All built-in effects ported to Rust with denormal protection: Equalizer, Compressor, Limiter,
  Gate, Delay, Reverb, Overdrive, Distortion, Chorus, Flanger, Phaser, Rotary, AutoGain,
  DynamicAmp, Enhancer and PitchShift.
- Stereo-linked, frame-based dynamics with RT-safe preallocation.
- Per-effect wet/dry ramping to remove zipper noise, block-rate EQ band-gain smoothing,
  look-ahead attack ramp on the limiter, and threshold hysteresis plus detector smoothing on
  the gate.
- Pitch shift reports a constant latency and aligns the dry path accordingly.
- **SmartMaster** runs as a native composite effect in the Rust chain.
- **VST3 plugins are hosted natively** inside the Rust effect chain; hosted plugins stay warm
  (soft bypass) so toggling them doesn't stall the stream.
- Default and preset parameters were retuned for real-world material.
- SoundTouch's WSOLA engine was ported to Rust; the managed SoundTouch implementation was removed.

### MIDI

- `OwnAudioSharp.Midi` is now Rust-backed, with native packaging and its own CI pipeline.
- Hot-plug port monitoring, hybrid clock timing and a capacity-aware parser.
- iOS support plus Android file and clock handling.
- FFI crossings are batched and the clock backlog handling was hardened.

### Features

- **Chord and key detection** rewritten to be musically informed, allocation-free on the hot path
  and AOT-safe.
- **BPM detection** moved to the Rust side over FFI.
- **ALAC** support, plus a fix for mono AAC/ALAC-in-M4A channel detection (#38).
- Hardware latency is exposed by the engine and compensated for in recordings.
- Mono capture channel adaptation and native master-output recording.

### Mobile

- `OwnAudioSharp.Mobile` ships **Android (arm, arm64, x64)** and **iOS (device + simulator)**
  natives, with the engine assemblies packed into the package.
- Device enumeration survives a missing JNI context on Android instead of throwing.
- An Android example app and a documented `BuildMobile` flag for building against the engine.

### Packaging and CI

- Multi-platform native builds in GitHub Actions: win-x64, win-arm64 (both with optional ASIO),
  linux-x64, linux-arm64, osx-x64, osx-arm64, android-arm/arm64/x64, ios-arm64 and the iOS
  simulator RIDs.
- Packages are packed from the real `OwnaudioNET*` projects and verified after packing, closing
  the regression where truncated, API-less packages could ship.
- Built natives are committed back into `runtimes/` so local development works without a Rust
  toolchain.
- `OwnAudioSharp.Basic` is a deliberately minimal audio in/out package — no ONNX, no AI features.

### Breaking changes

- **`VocalRemover` was removed** from the API along with its model asset.
- The managed platform engines, managed decoders, managed DSP and the managed SoundTouch
  implementation were removed. Code that depended on the managed mix path (`OnSamplesRead`-style
  interception) no longer receives audio.
- `MathNet.Numerics` was dropped from the full package in favour of the in-house `OwnAudioFft`;
  it remains a dependency of `OwnAudioSharp.Basic`.
- Target framework moved to **net10.0** (`net10.0-android` / `net10.0-ios` for the mobile package).
- Several device/channel properties are now backward-compatibility shims only and are documented
  as such.

### Fixes

- ASIO: one cpal device is shared between capture and playback for true duplex; device lists are
  served from a snapshot instead of fighting over the driver; engine-scoped enumeration, I32
  sample format and a 256-channel limit.
- Time-stretch stays transparent at unity, which removes the phaser artefact on tempo changes.
- Live tempo/pitch changes on file tracks no longer click, and stretch is only latched on real
  tempo/pitch use.
- `FileSource.Position` reports content time again and seeking is tempo-corrected.
- Master and track effect mirroring no longer floods the command queue.
- SmartMaster: EQ band count aligned, limiter release wired up, `ApplyConfiguration` added, and
  the subharmonic band-pass kernel rejects DC.
- Equalizer preset bypass and the `Receives` state guard were fixed.
