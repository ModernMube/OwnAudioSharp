using OwnaudioNET.Features.Extensions;
using OwnaudioNET.Features.OwnChordDetect.Core;
using OwnaudioNET.Features.OwnChordDetect.Detectors;

namespace OwnaudioNET.Features.OwnChordDetect.Analysis
{
    /// <summary>
    /// A chord with the span it covers.
    /// </summary>
    public class TimedChord
    {
        /// <summary>
        /// Start, seconds.
        /// </summary>
        public float StartTime { get; }

        /// <summary>
        /// End, seconds.
        /// </summary>
        public float EndTime { get; }

        /// <summary>
        /// The chord we called it.
        /// </summary>
        public string ChordName { get; }

        /// <summary>
        /// 0..1.
        /// </summary>
        public float Confidence { get; }

        /// <summary>
        /// The notes behind it, spelled for the key.
        /// </summary>
        public string[] Notes { get; }

        /// <summary>
        /// All read-only, set once.
        /// </summary>
        public TimedChord(float startTime, float endTime, string chordName, float confidence, string[] notes)
        {
            StartTime = startTime;
            EndTime = endTime;
            ChordName = chordName;
            Confidence = confidence;
            Notes = notes;
        }

        /// <summary>
        /// Span, name, confidence and notes on one line.
        /// </summary>
        public override string ToString()
        {
            return $"{StartTime:F1}s-{EndTime:F1}s: {ChordName} ({Confidence:F2}) [{string.Join(", ", Notes)}]";
        }
    }

    /// <summary>
    /// Whole-song chord analysis. Tracks the key, cuts the song into beats and lets
    /// <see cref="ChordProgressionDecoder"/> find the chords and the beats they change on.
    /// </summary>
    public class SongChordAnalyzer
    {
        private readonly ChordDetector _detector;
        private readonly float _hopSize;
        private readonly float _minimumChordDuration;

        /// <summary>
        /// Nominal beat length in seconds, 0 on the fixed-size path without a tempo.
        /// </summary>
        private readonly float _beatPeriod;

        /// <summary>
        /// Doubles as the no-chord score in the decoder, a chord under this isn't worth naming.
        /// </summary>
        private readonly float _confidence;

        /// <summary>
        /// Notes alive in the current cell or chord. Reused.
        /// </summary>
        private readonly List<Note> _windowNotes = new List<Note>();

        /// <summary>
        /// The song's key — with modulation, the one that holds for the longest total time.
        /// </summary>
        public MusicalKey? DetectedKey { get; private set; }

        /// <summary>
        /// Key segments of the last analysis, in order. One segment if nothing modulates.
        /// </summary>
        internal IReadOnlyList<TimedKey>? KeyTimeline { get; private set; }

        /// <summary>
        /// What the detector is currently set to, so we only pay for a template rebuild
        /// when we actually cross a segment boundary.
        /// </summary>
        private MusicalKey? _appliedKey;

        /// <summary>
        /// With bpm &gt; 0 the beat sets everything and windowSize/hopSize/minimumChordDuration are
        /// ignored: chords change on beats and last a quarter note at least. The beats are tracked
        /// from the note onsets, so they are where the music has them rather than counted from
        /// zero, and follow the tempo if it drifts. Pass the tempo unrounded, a fraction of a BPM
        /// adds up over a song. Without a tempo a chord can change every hopSize and has to last
        /// for windowSize or minimumChordDuration, whichever is longer.
        /// </summary>
        public SongChordAnalyzer(
            float windowSize = 1.0f,
            float hopSize = 0.5f,
            float minimumChordDuration = 0.8f,
            float confidence = 0.6f,
            float bpm = 0f)
        {
            _detector = new ChordDetector(DetectionMode.KeyAware, confidence);
            _confidence = confidence;

            if (bpm > 0f)
            {
                float quarterNote = 60f / bpm;

                _beatPeriod = quarterNote;
                _hopSize = quarterNote;
                _minimumChordDuration = quarterNote;
            }
            else
            {
                _hopSize = hopSize;
                _minimumChordDuration = Math.Max(windowSize, minimumChordDuration);
            }
        }

        /// <summary>
        /// The full run: key timeline first, then the chords.
        /// </summary>
        public List<TimedChord> AnalyzeSong(List<Note> songNotes)
        {
            if (songNotes.Count == 0) return new List<TimedChord>();

            var sortedNotes = songNotes.OrderBy(n => n.StartTime).ToList();

            var timeline = _detector.DetectKeyTimelineFromNotes(sortedNotes);
            if (timeline.Count == 0)
                timeline.Add(new TimedKey(0f, float.MaxValue, _detector.DetectKeyFromNotes(sortedNotes)));

            KeyTimeline = timeline;
            var grid = _grid(sortedNotes, out float minimumDuration);
            var chords = _findChords(sortedNotes, grid, minimumDuration);

            //The chords know more about the key than the notes did, so we ask them and go again.
            KeyTimeline = _refineKeys(timeline, chords, grid, sortedNotes);
            DetectedKey = _dominantKey(KeyTimeline);
            chords = _findChords(sortedNotes, grid, minimumDuration);

            return _describe(chords, grid, sortedNotes);
        }

        /// <summary>
        /// Same, but you tell us the key and we skip detection.
        /// </summary>
        public List<TimedChord> AnalyzeSongInKey(List<Note> songNotes, MusicalKey key)
        {
            if (songNotes.Count == 0) return new List<TimedChord>();

            var sortedNotes = songNotes.OrderBy(n => n.StartTime).ToList();

            DetectedKey = key;
            KeyTimeline = new List<TimedKey> { new TimedKey(0f, float.MaxValue, key) };

            var grid = _grid(sortedNotes, out float minimumDuration);
            return _describe(_findChords(sortedNotes, grid, minimumDuration), grid, sortedNotes);
        }

        /// <summary>
        /// The key holding for the most total time, segments of the same key added up.
        /// </summary>
        private static MusicalKey _dominantKey(IReadOnlyList<TimedKey> timeline)
        {
            var durations = new Dictionary<string, float>();
            var keys = new Dictionary<string, MusicalKey>();

            foreach (var segment in timeline)
            {
                string label = segment.Key.ToString();
                durations.TryGetValue(label, out float total);
                durations[label] = total + (segment.EndTime - segment.StartTime);
                keys[label] = segment.Key;
            }

            string? bestLabel = null;
            float bestDuration = float.MinValue;

            foreach (var (label, total) in durations)
            {
                if (total > bestDuration)
                {
                    bestDuration = total;
                    bestLabel = label;
                }
            }

            return keys[bestLabel!];
        }

        private void _applyKey(MusicalKey key)
        {
            if (ReferenceEquals(_appliedKey, key)) return;

            _appliedKey = key;
            _detector.SetKey(key);
        }

        /// <summary>
        /// Picks the key segment covering the given position. Before the first or past the last
        /// segment we just take the nearest one.
        /// </summary>
        private void _applyKeyForTime(float time)
        {
            var timeline = KeyTimeline;
            if (timeline == null || timeline.Count == 0) return;

            for (int i = 0; i < timeline.Count; i++)
            {
                if (time < timeline[i].EndTime || i == timeline.Count - 1)
                {
                    _applyKey(timeline[i].Key);
                    return;
                }
            }
        }

        private List<DecodedChord> _findChords(List<Note> notes, List<float> grid, float minimumDuration)
        {
            var decoder = new ChordProgressionDecoder(_detector, _confidence, _hopSize, minimumDuration);
            return decoder.Decode(_cells(notes, grid));
        }

        /// <summary>
        /// Every key segment again, this time going by its chords. Neighbours that turn out to be
        /// in the same key become one.
        /// </summary>
        private List<TimedKey> _refineKeys(IReadOnlyList<TimedKey> timeline, List<DecodedChord> chords, List<float> grid, List<Note> notes)
        {
            var refined = new List<TimedKey>();

            foreach (var segment in timeline)
            {
                var inside = new List<(int[] tones, float duration)>();
                foreach (var chord in chords)
                {
                    float overlap = Math.Min(grid[chord.LastCell + 1], segment.EndTime) - Math.Max(grid[chord.FirstCell], segment.StartTime);
                    if (overlap > _hopSize * 0.5f) inside.Add((_detector.TonesAt(chord.Chord), overlap));
                }

                var key = _detector.DetectKeyFromChords(notes, segment.StartTime, segment.EndTime, inside);

                if (refined.Count > 0 && refined[^1].Key.KeyName == key.KeyName)
                    refined[^1] = new TimedKey(refined[^1].StartTime, segment.EndTime, refined[^1].Key);
                else
                    refined.Add(new TimedKey(segment.StartTime, segment.EndTime, key));
            }

            return refined;
        }

        /// <summary>
        /// Where a chord may change, from zero to the end: the tracked beats, or every hop without
        /// a tempo. A tracked beat can come out a bit shorter than the nominal one, and a chord on
        /// it still has to be long enough.
        /// </summary>
        private List<float> _grid(List<Note> notes, out float minimumDuration)
        {
            float songDuration = 0f;
            foreach (var note in notes)
                songDuration = Math.Max(songDuration, note.EndTime);

            minimumDuration = _minimumChordDuration;
            var grid = new List<float> { 0f };

            if (_beatPeriod > 0f)
            {
                var beats = BeatTracker.Track(notes, _beatPeriod, songDuration);
                for (int i = 0; i < beats.Count; i++)
                {
                    if (i > 0) minimumDuration = Math.Min(minimumDuration, beats[i] - beats[i - 1]);
                    if (beats[i] > 0f && beats[i] < songDuration) grid.Add(beats[i]);
                }
            }
            else
            {
                for (int i = 1; i * _hopSize < songDuration - 0.001f; i++)
                    grid.Add(i * _hopSize);
            }

            grid.Add(songDuration);
            return grid;
        }

        private List<HarmonyCell> _cells(List<Note> notes, List<float> grid)
        {
            var cells = new List<HarmonyCell>(grid.Count);
            var keyBonuses = new Dictionary<MusicalKey, float[]>();

            for (int i = 0; i + 1 < grid.Count; i++)
            {
                float start = grid[i];
                float end = grid[i + 1];

                _applyKeyForTime((start + end) * 0.5f);
                if (!keyBonuses.TryGetValue(_appliedKey!, out var keyBonus))
                    keyBonuses[_appliedKey!] = keyBonus = _detector.GetKeyBonuses();

                _collectWindowNotes(notes, start, end);

                var energy = new float[12];
                var bass = new float[12];
                ChordDetector.AddEnergy(_windowNotes, start, end, energy);
                ChordDetector.AddBassVotes(_windowNotes, start, end, bass);

                cells.Add(new HarmonyCell(start, end, energy, bass,
                    ChordDetector.ComputeBassPitchClass(_windowNotes, start, end), keyBonus));
            }

            return cells;
        }

        private void _collectWindowNotes(List<Note> allNotes, float windowStart, float windowEnd)
        {
            _windowNotes.Clear();
            for (int i = 0; i < allNotes.Count; i++)
            {
                var note = allNotes[i];
                if (note.StartTime < windowEnd && note.EndTime > windowStart)
                    _windowNotes.Add(note);
            }
        }

        /// <summary>
        /// A C5 right next to a C or a Cm is that chord with the third left out for a moment, so it
        /// becomes part of it. On its own it stays C5.
        /// </summary>
        private void _completePowerChords(List<DecodedChord> chords)
        {
            bool isPower(DecodedChord chord) => _detector.TonesAt(chord.Chord).Length == 2;
            bool completes(DecodedChord chord, DecodedChord other) => !isPower(other)
                && _detector.RootAt(chord.Chord) == _detector.RootAt(other.Chord);

            for (int i = 0; i < chords.Count; i++)
            {
                var chord = chords[i];
                if (!isPower(chord)) continue;

                if (i > 0 && chords[i - 1].LastCell + 1 == chord.FirstCell && completes(chord, chords[i - 1]))
                    chords[i] = chord with { Chord = chords[i - 1].Chord };
                else if (i + 1 < chords.Count && chord.LastCell + 1 == chords[i + 1].FirstCell && completes(chord, chords[i + 1]))
                    chords[i] = chord with { Chord = chords[i + 1].Chord };
            }

            for (int i = chords.Count - 1; i > 0; i--)
            {
                if (chords[i].Chord != chords[i - 1].Chord || chords[i - 1].LastCell + 1 != chords[i].FirstCell) continue;

                chords[i - 1] = chords[i - 1] with { LastCell = chords[i].LastCell };
                chords.RemoveAt(i);
            }
        }

        private List<TimedChord> _describe(List<DecodedChord> decoded, List<float> grid, List<Note> notes)
        {
            _completePowerChords(decoded);

            var chords = new List<TimedChord>(decoded.Count);
            foreach (var chord in decoded)
                chords.Add(_describe(chord, grid[chord.FirstCell], grid[chord.LastCell + 1], notes));

            return chords;
        }

        /// <summary>
        /// Name, bass, notes and confidence over the whole length of the chord. The bass goes by
        /// the whole chord too, so one that walks doesn't chop it into inversions.
        /// </summary>
        private TimedChord _describe(DecodedChord chord, float start, float end, List<Note> notes)
        {
            _applyKeyForTime((start + end) * 0.5f);
            _collectWindowNotes(notes, start, end);

            string name = _detector.NameAt(chord.Chord);

            return new TimedChord(
                start, end,
                _detector.NameWithBass(name, ChordDetector.ComputeBassLine(_windowNotes, start, end)),
                _detector.ConfidenceOf(chord.Chord, _windowNotes, start, end),
                _detector.GetChordNoteNames(name, _windowNotes));
        }
    }
}
