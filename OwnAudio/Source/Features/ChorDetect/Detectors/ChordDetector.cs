using OwnaudioNET.Features.Extensions;
using OwnaudioNET.Features.OwnChordDetect.Analysis;
using OwnaudioNET.Features.OwnChordDetect.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace OwnaudioNET.Features.OwnChordDetect.Detectors
{
    /// <summary>
    /// The chord matcher. Builds weighted templates for the current key, then scores a chromagram
    /// against all of them — cosine similarity nudged by a handful of musical priors. Key
    /// handling, the templates and the scoring pass live in the sibling partials.
    /// </summary>
    public partial class ChordDetector
    {
        /// <summary>
        /// Name to 12 bin pattern. Only the public template API uses this, matching goes through
        /// the baked entries.
        /// </summary>
        private Dictionary<string, float[]> _templates;

        /// <summary>
        /// Name to pitch classes, root first. The spelling and the bass naming go by this.
        /// </summary>
        private Dictionary<string, int[]> _chordTones;

        /// <summary>
        /// The same templates with everything precomputed that the matching loop would otherwise
        /// redo per call — inverse magnitude, tone count, key bonus.
        /// </summary>
        private TemplateEntry[] _templateEntries;

        /// <summary>
        /// Candidates kept while ranking. Small and fixed so the buffer can live on the stack.
        /// </summary>
        private const int TopCandidateCount = 5;

        /// <summary>
        /// A triad is the baseline, everything above it pays.
        /// </summary>
        private const int TriadToneCount = 3;

        /// <summary>
        /// Fourth tone (7ths, 6ths, add9). Cheap, a real tetrad still has to be able to win.
        /// </summary>
        private const float FourthTonePenalty = 0.03f;

        /// <summary>
        /// On top of that for a sixth or an added ninth, the two a melody makes up most easily.
        /// </summary>
        private const float ColourTonePenalty = 0.065f;

        /// <summary>
        /// For the sus chords, no third in them. Same reason.
        /// </summary>
        private const float SusPenalty = 0.07f;

        /// <summary>
        /// How loud root, third and fifth have to be next to the loudest note to count in full.
        /// On the compressed scale, a fifth of its energy.
        /// </summary>
        private const float ExpectedToneLevel = 0.35f;

        /// <summary>
        /// The same for sevenths, ninths, suspensions and altered tones, a good two thirds.
        /// </summary>
        private const float ExpectedExtensionLevel = 0.8f;

        /// <summary>
        /// Level of the bass note a chord starts on. The ear keeps hearing the root after the
        /// bass has walked away from it.
        /// </summary>
        private const float EntryBassLevel = 1f;

        /// <summary>
        /// Fifth tone (9ths). Steeper — five tones cover so much of the octave that they latch
        /// onto noisy windows unless the voicing really backs them up.
        /// </summary>
        private const float FifthTonePenalty = 0.05f;

        /// <summary>
        /// Sixth tone and beyond (11ths, 13ths). Steepest: those templates are basically whole
        /// scales and match the chimera chromagram of a chord change almost perfectly, so they
        /// only get reported when they beat every simpler reading outright.
        /// </summary>
        private const float SixthTonePenalty = 0.12f;

        /// <summary>
        /// How hard we hit template tones with too little energy behind them, as a fraction of the
        /// template's total weight. Parsimony with evidence: a seventh that's actually sounding
        /// costs nothing, one hallucinated onto a bare triad drops below the triad.
        /// </summary>
        private const float MissingTonePenaltyWeight = 0.7f;

        /// <summary>
        /// Below this fraction of the loudest bin a tone counts as not there.
        /// </summary>
        internal const float MissingToneThresholdRatio = 0.05f;

        /// <summary>
        /// A missing perfect fifth costs only this much of its weight, when there is a third.
        /// Players leave it out all the time. An altered fifth has to be heard.
        /// </summary>
        private const float OmittedFifthFactor = 0.5f;

        /// <summary>
        /// For the root holding the bottom all the time. The bass is the strongest root evidence
        /// there is, this settles C6 vs Am7 and Cmaj7 vs Em/C.
        /// </summary>
        internal const float BassRootBonus = 0.04f;

        /// <summary>
        /// For the root in the bass where the chord starts. That is where bass players put it,
        /// even if they walk away from it right after.
        /// </summary>
        internal const float BassEntryBonus = 0.06f;

        /// <summary>
        /// The bass note has to last at least this much of the longest note to count, otherwise
        /// a quick low passing tone would hijack the root prior.
        /// </summary>
        private const float BassMinimumDurationRatio = 0.25f;

        /// <summary>
        /// Highest MIDI pitch (E5) that still counts with full weight in the chromagram.
        /// </summary>
        private const int MelodyRegisterStart = 76;

        /// <summary>
        /// Semitones above <see cref="MelodyRegisterStart"/> where a note's weight has halved.
        /// </summary>
        private const float MelodyRegisterHalfLife = 12f;

        /// <summary>
        /// γ of the chromagram's log compression. Mild on purpose: doubled roots and fifths stop
        /// dominating, but a quiet passing tone stays well below the chord tones.
        /// </summary>
        private const double ChromaCompression = 3.0;

        /// <summary>
        /// Joins the tied readings of an ambiguous call in Optimized mode. Not a slash, that one
        /// means an inversion.
        /// </summary>
        private const string AmbiguitySeparator = " | ";

        /// <summary>
        /// Sampling step for following the lowest sounding note through a span.
        /// </summary>
        private const float BassLineStepSeconds = 0.02f;

        /// <summary>
        /// Share of the time one pitch class has to hold the bottom before it counts as the bass.
        /// An alternating root–fifth bass never gets there, a held inversion does.
        /// </summary>
        private const float BassLineDominance = 0.6f;

        private readonly float _confidenceThreshold;
        private readonly float _ambiguityThreshold;
        private readonly KeyDetector _keyDetector;
        private MusicalKey _currentKey;
        private readonly DetectionMode _mode;

        /// <summary>
        /// Recent calls for the realtime stability vote. A null means that frame was under the
        /// threshold — it still counts in the denominator, we just don't vote with it.
        /// </summary>
        private readonly Queue<string?> _detectedChords = new Queue<string?>();

        private readonly int _bufferSize;

        /// <summary>
        /// ambiguityThreshold is how close a runner-up may come before we call it ambiguous,
        /// bufferSize is the realtime stability history length.
        /// </summary>
        #nullable disable
        public ChordDetector(DetectionMode mode = DetectionMode.Extended,
                            float confidenceThreshold = 0.6f,
                            float ambiguityThreshold = 0.1f,
                            int bufferSize = 5)
        {
            _mode = mode;
            _confidenceThreshold = confidenceThreshold;
            _ambiguityThreshold = ambiguityThreshold;
            _keyDetector = new KeyDetector();
            _bufferSize = bufferSize;
            _updateTemplates();
        }
        #nullable restore

        /// <summary>
        /// The full story for one set of notes: chord, confidence, explanation, the notes behind it.
        /// </summary>
        public ChordAnalysis AnalyzeChord(List<Note> notes)
        {
            if (notes.Count == 0)
                return new ChordAnalysis("N", 0.9f, "No notes detected", new string[0]);

            var chromagram = ComputeChromagram(notes);
            var (chord, confidence, isAmbiguous, alternatives) = DetectChordAdvanced(chromagram, ComputeBassPitchClass(notes));

            var (pitchClasses, noteNames) = _buildPresentNotes(notes, chord);

            if (!isAmbiguous)
                chord = NameWithBass(chord, ComputeBassLine(notes));

            return new ChordAnalysis(chord, confidence, _explain(noteNames, chord, confidence, isAmbiguous), noteNames)
            {
                IsAmbiguous = isAmbiguous,
                Alternatives = alternatives,
                PitchClasses = pitchClasses,
                Chromagram = chromagram
            };
        }

        /// <summary>
        /// Pitch classes actually sounding, plus their names. With a known chord only its own tones
        /// are listed, from the root up and spelled for it, so passing notes don't show up.
        /// </summary>
        private (int[] pitchClasses, string[] noteNames) _buildPresentNotes(List<Note> notes, string chord)
        {
            int presentMask = 0;
            foreach (var note in notes)
                presentMask |= 1 << (note.Pitch % 12);

            int root = 0;
            if (_chordTones.TryGetValue(chord, out var tones))
            {
                root = tones[0] % 12;

                int chordMask = 0;
                foreach (int tone in tones)
                    chordMask |= 1 << (tone % 12);
                presentMask &= chordMask;
            }

            int pitchCount = BitOperations.PopCount((uint)presentMask);
            var pitchClasses = new int[pitchCount];
            var noteNames = new string[pitchCount];
            for (int i = 0, w = 0; i < 12; i++)
            {
                int pc = (root + i) % 12;
                if ((presentMask & (1 << pc)) == 0) continue;

                pitchClasses[w] = pc;
                noteNames[w] = tones != null ? _toneName(pc, tones) : NoteSpelling.NoteName(pc, _currentKey);
                w++;
            }

            return (pitchClasses, noteNames);
        }

        /// <summary>
        /// A chord tone spelled for its chord, or by the key when it isn't one.
        /// </summary>
        private string _toneName(int pitchClass, int[] tones)
        {
            int root = tones[0] % 12;
            var intervals = new int[tones.Length];
            bool inChord = false;

            for (int i = 0; i < tones.Length; i++)
            {
                intervals[i] = (tones[i] - root + 12) % 12;
                if (tones[i] % 12 == pitchClass) inChord = true;
            }

            if (!inChord) return NoteSpelling.NoteName(pitchClass, _currentKey);

            return NoteSpelling.ToneName(pitchClass, NoteSpelling.RootName(root, intervals, _currentKey), intervals);
        }

        /// <summary>
        /// Note names of a window filtered to one chord's tones. The song analyzer needs this
        /// because the decoder may pick a different chord than the locally best matching one.
        /// </summary>
        internal string[] GetChordNoteNames(string chordName, List<Note> notes)
        {
            return _buildPresentNotes(notes, chordName).noteNames;
        }

        /// <summary>
        /// How much a note counts in a window: the overlap when we have bounds, the full length
        /// otherwise. Same rule the chromagram uses. Pass -1 for both bounds to skip clipping.
        /// </summary>
        private static float _effectiveDuration(Note note, float windowStart, float windowEnd)
        {
            if (windowStart >= 0f && windowEnd > windowStart)
                return Math.Max(Math.Min(note.EndTime, windowEnd) - Math.Max(note.StartTime, windowStart), 0f);

            return note.EndTime - note.StartTime;
        }

        /// <summary>
        /// Pitch class of the lowest note that lasts long enough to be taken seriously.
        /// -1 when nothing qualifies. Bounds of -1 mean full note durations.
        /// </summary>
        internal static int ComputeBassPitchClass(List<Note> notes, float windowStart = -1f, float windowEnd = -1f)
        {
            if (notes == null || notes.Count == 0) return -1;

            float maxDuration = 0f;
            foreach (var note in notes)
            {
                float duration = _effectiveDuration(note, windowStart, windowEnd);
                if (duration > maxDuration) maxDuration = duration;
            }

            if (maxDuration <= 0f) return -1;

            float minimumDuration = maxDuration * BassMinimumDurationRatio;
            int bassPitch = int.MaxValue;

            foreach (var note in notes)
            {
                float duration = _effectiveDuration(note, windowStart, windowEnd);
                if (duration >= minimumDuration && note.Pitch < bassPitch)
                    bassPitch = note.Pitch;
            }

            return bassPitch == int.MaxValue ? -1 : bassPitch % 12;
        }

        /// <summary>
        /// The pitch class holding the bottom of the texture across a span: at every step the
        /// lowest sounding note gets the vote, weighted by its amplitude. -1 unless one pitch class
        /// holds at least <see cref="BassLineDominance"/> of it. Bounds of -1 take the span of the
        /// notes themselves.
        /// </summary>
        internal static int ComputeBassLine(List<Note> notes, float spanStart = -1f, float spanEnd = -1f)
        {
            if (notes == null || notes.Count == 0) return -1;

            if (spanStart < 0f || spanEnd <= spanStart)
            {
                spanStart = float.MaxValue;
                spanEnd = float.MinValue;
                foreach (var note in notes)
                {
                    if (note.StartTime < spanStart) spanStart = note.StartTime;
                    if (note.EndTime > spanEnd) spanEnd = note.EndTime;
                }

                if (spanEnd <= spanStart) return -1;
            }

            Span<float> votes = stackalloc float[12];
            votes.Clear();
            AddBassVotes(notes, spanStart, spanEnd, votes);

            float total = 0f;
            int bass = 0;
            for (int pc = 0; pc < 12; pc++)
            {
                total += votes[pc];
                if (votes[pc] > votes[bass]) bass = pc;
            }

            return total > 0f && votes[bass] >= total * BassLineDominance ? bass : -1;
        }

        /// <summary>
        /// Follows the lowest sounding note through the span, every step votes for its pitch class
        /// with its amplitude.
        /// </summary>
        internal static void AddBassVotes(List<Note> notes, float spanStart, float spanEnd, Span<float> votes)
        {
            int steps = Math.Max(1, (int)Math.Ceiling((spanEnd - spanStart) / BassLineStepSeconds));
            float step = (spanEnd - spanStart) / steps;

            for (int s = 0; s < steps; s++)
            {
                float time = spanStart + (s + 0.5f) * step;
                int lowestPitch = int.MaxValue;
                float lowestAmplitude = 0f;

                foreach (var note in notes)
                {
                    if (note.StartTime <= time && time < note.EndTime && note.Pitch < lowestPitch)
                    {
                        lowestPitch = note.Pitch;
                        lowestAmplitude = note.Amplitude;
                    }
                }

                if (lowestPitch != int.MaxValue) votes[lowestPitch % 12] += lowestAmplitude;
            }
        }

        /// <summary>
        /// The chord name with its bass: "C/E" for an inversion, "F/G" when the bass holds a note
        /// that isn't in the chord. An added ninth in the bass is only the bass, so Fadd9 over G is
        /// F/G too. Plain name in root position, without a clear bass, or for a chord we don't know.
        /// </summary>
        internal string NameWithBass(string chordName, int bassPitchClass)
        {
            if (bassPitchClass < 0 || !_chordTones.TryGetValue(chordName, out var tones) || bassPitchClass == tones[0] % 12)
                return chordName;

            string bassName = _toneName(bassPitchClass, tones);

            if (chordName.EndsWith("add9", StringComparison.Ordinal) && bassPitchClass == (tones[0] + 2) % 12)
                chordName = chordName.Substring(0, chordName.Length - 4);

            return chordName + "/" + bassName;
        }

        /// <summary>
        /// Chords we know. Index, root and order don't depend on the key, only the names do.
        /// </summary>
        internal int TemplateCount => _templateEntries.Length;

        internal int RootAt(int index) => _templateEntries[index].Root;

        /// <summary>
        /// Pitch classes of a chord, root first.
        /// </summary>
        internal int[] TonesAt(int index) => _chordTones[NameAt(index)];

        internal string NameAt(int index) => _templateEntries[index].Name;

        /// <summary>
        /// Key bonus of every chord in the current key, by template index.
        /// </summary>
        internal float[] GetKeyBonuses()
        {
            return Array.ConvertAll(_templateEntries, entry => entry.KeyBonus);
        }

        /// <summary>
        /// Cosine of one chord against the notes of a window, the number we report as confidence.
        /// </summary>
        internal float ConfidenceOf(int index, List<Note> notes, float windowStart, float windowEnd)
        {
            var chroma = ComputeChromagram(notes, windowStart, windowEnd);

            float magnitudeSquared = 0f;
            foreach (float value in chroma)
                magnitudeSquared += value * value;

            if (magnitudeSquared <= 0f) return 0f;

            ref readonly TemplateEntry entry = ref _templateEntries[index];
            return _match(entry, chroma, 1f, out _) * entry.InverseMagnitude / (float)Math.Sqrt(magnitudeSquared);
        }

        /// <summary>
        /// The ranked chords with their scores, no threshold applied.
        /// </summary>
        /// <returns>Best first, empty when the window has no usable energy.</returns>
        internal List<ChordCandidate> GetChordCandidates(List<Note> notes, int topN = 8, float windowStart = -1f, float windowEnd = -1f)
        {
            var result = new List<ChordCandidate>();

            if (notes == null || notes.Count == 0 || topN < 1) return result;

            var chromagram = ComputeChromagram(notes, windowStart, windowEnd);
            int bassPitchClass = ComputeBassPitchClass(notes, windowStart, windowEnd);

            Span<ScoredChord> top = topN <= 32
                ? stackalloc ScoredChord[topN]
                : new ScoredChord[Math.Min(topN, _templateEntries.Length)];

            int count = _rankChords(chromagram, bassPitchClass, top);

            for (int i = 0; i < count; i++)
            {
                ref readonly TemplateEntry entry = ref _templateEntries[top[i].TemplateIndex];
                result.Add(new ChordCandidate(entry.Name, top[i].Cosine, top[i].Score, entry.Root));
            }

            return result;
        }

        /// <summary>
        /// Null when we couldn't name it — that's the signal the pruning loop in SongChordAnalyzer
        /// waits for.
        /// </summary>
        public ChordAnalysis? TryAnalyzeChord(List<Note> notes)
        {
            if (notes.Count < 3) return null;

            var analysis = AnalyzeChord(notes);
            return (analysis.ChordName == "Unknown" || analysis.ChordName == "N") ? null : analysis;
        }

        /// <summary>
        /// A template with everything precomputed that stays constant for it.
        /// </summary>
        private readonly struct TemplateEntry
        {
            /// <summary>
            /// Chord name, e.g. "Cmaj7".
            /// </summary>
            public readonly string Name;

            /// <summary>
            /// The 12 bin weighted pattern.
            /// </summary>
            public readonly float[] Vector;

            /// <summary>
            /// 1 / magnitude, for the cosine.
            /// </summary>
            public readonly float InverseMagnitude;

            /// <summary>
            /// Parsimony penalty, baked in.
            /// </summary>
            public readonly float ComplexityPenalty;

            /// <summary>
            /// What each tone costs when it isn't sounding, as a share of the total weight.
            /// </summary>
            public readonly float[] MissingWeights;

            /// <summary>
            /// How loud each tone has to be next to the loudest one to count in full.
            /// </summary>
            public readonly float[] ExpectedLevels;

            /// <summary>
            /// How well it sits in the key, see <see cref="KeyFit"/>.
            /// </summary>
            public readonly float KeyBonus;

            /// <summary>
            /// Root pitch class.
            /// </summary>
            public readonly int Root;

            /// <summary>
            /// Everything precomputed by _rebuildEntries.
            /// </summary>
            public TemplateEntry(string name, float[] vector, float[] missingWeights, float[] expectedLevels, float inverseMagnitude, float complexityPenalty, float keyBonus, int root)
            {
                Name = name;
                Vector = vector;
                MissingWeights = missingWeights;
                ExpectedLevels = expectedLevels;
                InverseMagnitude = inverseMagnitude;
                ComplexityPenalty = complexityPenalty;
                KeyBonus = keyBonus;
                Root = root;
            }
        }

        /// <summary>
        /// A ranked hit. Holds the template index rather than the name so the struct stays
        /// unmanaged and the ranking buffer can sit on the stack.
        /// </summary>
        private readonly struct ScoredChord
        {
            /// <summary>
            /// Index into _templateEntries.
            /// </summary>
            public readonly int TemplateIndex;

            /// <summary>
            /// Raw cosine, what we report as confidence.
            /// </summary>
            public readonly float Cosine;

            /// <summary>
            /// Cosine after the priors, what we rank by.
            /// </summary>
            public readonly float Score;

            /// <summary>
            /// Straight assignment.
            /// </summary>
            public ScoredChord(int templateIndex, float cosine, float score)
            {
                TemplateIndex = templateIndex;
                Cosine = cosine;
                Score = score;
            }
        }
    }
}
