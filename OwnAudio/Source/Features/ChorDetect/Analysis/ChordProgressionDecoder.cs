using System;
using System.Collections.Generic;
using OwnaudioNET.Features.OwnChordDetect.Detectors;

namespace OwnaudioNET.Features.OwnChordDetect.Analysis
{
    /// <summary>
    /// The smallest stretch a chord can start or end on, a beat when we have a tempo.
    /// </summary>
    internal sealed class HarmonyCell
    {
        internal readonly float StartTime;
        internal readonly float EndTime;

        /// <summary>
        /// Energy per pitch class, not compressed yet so cells can be added up.
        /// </summary>
        internal readonly float[] Energy;

        /// <summary>
        /// How long each pitch class holds the bottom.
        /// </summary>
        internal readonly float[] Bass;

        /// <summary>
        /// Lowest note to be taken seriously, -1 in silence. For the chord that starts here.
        /// </summary>
        internal readonly int EntryBass;

        /// <summary>
        /// Key bonus of every chord in the key that holds here.
        /// </summary>
        internal readonly float[] KeyBonus;

        internal HarmonyCell(float startTime, float endTime, float[] energy, float[] bass, int entryBass, float[] keyBonus)
        {
            StartTime = startTime;
            EndTime = endTime;
            Energy = energy;
            Bass = bass;
            EntryBass = entryBass;
            KeyBonus = keyBonus;
        }
    }

    /// <summary>
    /// A run of cells under one chord. Chord is a template index.
    /// </summary>
    internal readonly record struct DecodedChord(int FirstCell, int LastCell, int Chord);

    /// <summary>
    /// Finds the chords and where they change in one go. It tries every stretch of cells as one
    /// chord and scores it on all the notes in there together, the way a listener does: a picked
    /// chord is complete after a bar and not after a beat, the root of a Dm7 may only be in the
    /// bass on the one, and a melody note passing by is small against four beats of harmony.
    /// Dynamic programming picks the best chain, every change costs a bit.
    /// </summary>
    internal sealed class ChordProgressionDecoder
    {
        /// <summary>
        /// Longest stretch scored as a whole, in cells. A chord can go on after that for free.
        /// </summary>
        private const int LongestStretch = 8;

        /// <summary>
        /// Price of a chord change, in cells of score.
        /// </summary>
        private const float ChordChangePenalty = 0.08f;

        /// <summary>
        /// Extra per level of <see cref="_rootMotion"/>.
        /// </summary>
        private const float RootMotionWeight = 0.03f;

        /// <summary>
        /// How unusual a root moving up by 0-11 semitones is. Fifths and fourths carry most
        /// progressions (V-I, ii-V), steps and thirds are everyday (IV-V, I-vi, I-iii),
        /// semitones less so, a tritone hardly ever.
        /// </summary>
        private static readonly int[] _rootMotion = { 1, 2, 1, 1, 1, 0, 3, 0, 1, 1, 1, 2 };

        /// <summary>
        /// Extra for a chord that only leaves something out of the one before it, Cmaj7 to Em or
        /// Dm7 to F. Mostly that isn't a change, the root just stopped sounding.
        /// </summary>
        private const float SubsetPenalty = 0.15f;

        /// <summary>
        /// For every beat with a note at the bottom that isn't in the chord. Enough to tell a C from
        /// the Am after it when both are picked note by note, little enough for a bass to walk.
        /// </summary>
        private const float ForeignBassPenalty = 0.09f;

        /// <summary>
        /// For the share of a beat's notes that isn't in the chord. Four beats added up can hide
        /// one that belongs to the next chord already, a beat on its own can't.
        /// </summary>
        private const float ForeignNotePenalty = 0.3f;

        /// <summary>
        /// Into or out of no-chord. In and out together cost as much as a change, or the decoder
        /// would slip through a beat of no-chord to save on it.
        /// </summary>
        private const float NoChordTransitionPenalty = ChordChangePenalty * 0.5f;

        /// <summary>
        /// What a chord scores on an empty cell. Just under the no-chord threshold, so a chord
        /// holds through one beat of rest but not through two.
        /// </summary>
        private const float RestShortfall = NoChordTransitionPenalty * 4f / 3f;

        private readonly ChordDetector _detector;
        private readonly float _noChordScore;
        private readonly float _cellLength;
        private readonly float _minimumDuration;
        private readonly int[] _toneMasks;

        /// <summary>
        /// The same without ninths and beyond. Those are passing notes more often than not, and the
        /// chord that has them shouldn't win on that.
        /// </summary>
        private readonly int[] _coreMasks;

        private readonly float[][] _changeCosts;

        /// <summary>
        /// noChordScore is what a chord has to beat, minimumDuration the shortest one in seconds.
        /// </summary>
        internal ChordProgressionDecoder(ChordDetector detector, float noChordScore, float cellLength, float minimumDuration)
        {
            _detector = detector;
            _noChordScore = noChordScore;
            _cellLength = cellLength;
            _minimumDuration = minimumDuration;
            _toneMasks = new int[detector.TemplateCount];
            _coreMasks = new int[detector.TemplateCount];
            _buildMasks();
            _changeCosts = _buildChangeCosts();
        }

        /// <summary>
        /// The chords in order, stretches without one left out.
        /// </summary>
        internal List<DecodedChord> Decode(IReadOnlyList<HarmonyCell> cells)
        {
            int chordCount = _detector.TemplateCount;
            int noChord = chordCount;
            int cellCount = cells.Count;

            //score[t][c] is the best chain over the first t cells that ends in chord c
            var score = new float[cellCount + 1][];
            var cameFrom = new (int cell, int chord)[cellCount + 1][];

            for (int t = 0; t <= cellCount; t++)
            {
                score[t] = new float[chordCount + 1];
                Array.Fill(score[t], t == 0 ? 0f : float.NegativeInfinity);
                cameFrom[t] = new (int, int)[chordCount + 1];
            }

            var entry = new float[chordCount + 1];
            var entryChord = new int[chordCount + 1];
            var fit = new float[chordCount];
            var bonus = new float[chordCount];
            var energy = new float[12];
            var bass = new float[12];

            for (int start = 0; start < cellCount; start++)
            {
                _enter(score[start], entry, entryChord, start == 0);

                //No-chord explains none of the notes, so it pays too. Half, or a chromatic run turns into a chord
                float noChordScore = _noChordScore - (_isHarmony(cells[start].Energy) ? ForeignNotePenalty * 0.5f : 0f);
                float rest = entry[noChord] + _weight(cells[start]) * noChordScore;
                if (rest > score[start + 1][noChord])
                {
                    score[start + 1][noChord] = rest;
                    cameFrom[start + 1][noChord] = (start, entryChord[noChord]);
                }

                Array.Clear(energy);
                Array.Clear(bass);
                Array.Clear(bonus);
                float sounding = 0f;
                float resting = 0f;
                int entryBass = cells[start].EntryBass;

                for (int end = start + 1; end <= Math.Min(cellCount, start + LongestStretch); end++)
                {
                    var cell = cells[end - 1];
                    float weight = _weight(cell);
                    bool silent = cell.EntryBass < 0;

                    if (silent) resting += weight;
                    else sounding += weight;

                    for (int pc = 0; pc < 12; pc++)
                    {
                        energy[pc] += cell.Energy[pc];
                        bass[pc] += cell.Bass[pc];
                    }
                    for (int c = 0; c < chordCount && !silent; c++)
                    {
                        bonus[c] += weight * cell.KeyBonus[c];
                        if ((_toneMasks[c] & (1 << cell.EntryBass)) == 0) bonus[c] -= weight * ForeignBassPenalty;
                        bonus[c] -= weight * ForeignNotePenalty * _outside(cell.Energy, _coreMasks[c]);
                    }

                    //Too short to be a chord of its own
                    if (cell.EndTime - cells[start].StartTime < _minimumDuration - 0.001f) continue;

                    bool named = _detector.ScoreChords(energy, entryBass, fit);
                    float bassTotal = 0f;
                    foreach (float value in bass)
                        bassTotal += value;
                    float bassScale = bassTotal > 0f ? ChordDetector.BassRootBonus / bassTotal : 0f;

                    for (int c = 0; c < chordCount; c++)
                    {
                        int root = _detector.RootAt(c);
                        float perCell = named
                            ? fit[c] + bass[root] * bassScale + (root == entryBass ? ChordDetector.BassEntryBonus : 0f)
                            : _noChordScore - RestShortfall;

                        float total = entry[c] + sounding * perCell + resting * (_noChordScore - RestShortfall) + bonus[c];
                        if (total <= score[end][c]) continue;

                        score[end][c] = total;
                        cameFrom[end][c] = (start, entryChord[c]);
                    }
                }
            }

            return _readBack(score[cellCount], cameFrom, noChord);
        }

        private static float _outside(float[] energy, int toneMask)
        {
            float outside = 0f;
            float total = 0f;

            for (int pc = 0; pc < 12; pc++)
            {
                total += energy[pc];
                if ((toneMask & (1 << pc)) == 0) outside += energy[pc];
            }

            return total > 0f ? outside / total : 0f;
        }

        /// <summary>
        /// More than one pitch class in there, leaving out what is barely audible.
        /// </summary>
        private static bool _isHarmony(float[] energy)
        {
            float loudest = 0f;
            foreach (float value in energy)
                loudest = Math.Max(loudest, value);

            int sounding = 0;
            foreach (float value in energy)
            {
                if (value > loudest * ChordDetector.MissingToneThresholdRatio) sounding++;
            }

            return sounding > 1;
        }

        private float _weight(HarmonyCell cell)
        {
            return (cell.EndTime - cell.StartTime) / _cellLength;
        }

        /// <summary>
        /// Best way into every chord from what came before: going on with the same one is free,
        /// a change is paid for.
        /// </summary>
        private void _enter(float[] previous, float[] entry, int[] entryChord, bool isStart)
        {
            int noChord = previous.Length - 1;

            if (isStart)
            {
                Array.Clear(entry);
                Array.Fill(entryChord, -1);
                return;
            }

            entry[noChord] = previous[noChord];
            entryChord[noChord] = noChord;

            for (int to = 0; to < noChord; to++)
            {
                float best = previous[noChord] - NoChordTransitionPenalty;
                int bestFrom = noChord;
                var costs = _changeCosts[to];

                for (int from = 0; from < noChord; from++)
                {
                    float value = previous[from] - costs[from];
                    if (value <= best) continue;

                    best = value;
                    bestFrom = from;
                }

                entry[to] = best;
                entryChord[to] = bestFrom;

                if (previous[to] - NoChordTransitionPenalty > entry[noChord])
                {
                    entry[noChord] = previous[to] - NoChordTransitionPenalty;
                    entryChord[noChord] = to;
                }
            }
        }

        private void _buildMasks()
        {
            for (int c = 0; c < _toneMasks.Length; c++)
            {
                var tones = _detector.TonesAt(c);
                for (int i = 0; i < tones.Length; i++)
                {
                    int interval = (tones[i] - tones[0] + 12) % 12;

                    _toneMasks[c] |= 1 << tones[i];
                    if (i < 3 || interval >= 9) _coreMasks[c] |= 1 << tones[i];
                }
            }
        }

        /// <summary>
        /// Price of every change, by target and then source.
        /// </summary>
        private float[][] _buildChangeCosts()
        {
            int count = _toneMasks.Length;
            var costs = new float[count][];
            for (int to = 0; to < count; to++)
            {
                costs[to] = new float[count];
                for (int from = 0; from < count; from++)
                {
                    if (from == to) continue;

                    int motion = (_detector.RootAt(to) - _detector.RootAt(from) + 12) % 12;
                    costs[to][from] = ChordChangePenalty + RootMotionWeight * _rootMotion[motion];
                    if ((_toneMasks[to] & ~_toneMasks[from]) == 0) costs[to][from] += SubsetPenalty;
                }
            }

            return costs;
        }

        private static List<DecodedChord> _readBack(float[] final, (int cell, int chord)[][] cameFrom, int noChord)
        {
            int chord = 0;
            for (int c = 1; c < final.Length; c++)
            {
                if (final[c] > final[chord]) chord = c;
            }

            var chords = new List<DecodedChord>();
            int end = cameFrom.Length - 1;

            while (end > 0)
            {
                var (start, previous) = cameFrom[end][chord];

                if (chord != noChord)
                {
                    if (chords.Count > 0 && chords[^1].Chord == chord && chords[^1].FirstCell == end)
                        chords[^1] = new DecodedChord(start, chords[^1].LastCell, chord);
                    else
                        chords.Add(new DecodedChord(start, end - 1, chord));
                }

                end = start;
                chord = previous;
            }

            chords.Reverse();
            return chords;
        }
    }
}
