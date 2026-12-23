using OwnaudioNET.Features.Extensions;
using OwnaudioNET.Features.OwnChordDetect.Analysis;
using OwnaudioNET.Features.OwnChordDetect.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace OwnaudioNET.Features.OwnChordDetect.Detectors
{
    /// <summary>
    /// Chromagram building and the ranking pass that turns it into a chord name.
    /// </summary>
    public partial class ChordDetector
    {
        /// <summary>
        /// The real one. Ranking happens on the perceptual score, but the confidence we report is
        /// always the raw cosine, so the threshold keeps meaning what it always meant. Ambiguity
        /// compares scores too — a bare triad and its unsupported seventh aren't "ambiguous" anymore,
        /// the priors already separated them. bassPitchClass of -1 means we don't know the bass.
        /// </summary>
        internal (string chord, float confidence, bool isAmbiguous, string[] alternatives) DetectChordAdvanced(float[]? chromagram, int bassPitchClass)
        {
            if (chromagram == null || _templateEntries.Length == 0)
                return ("Unknown", 0f, false, new string[0]);

            Span<ScoredChord> top = stackalloc ScoredChord[TopCandidateCount];
            int count = _rankChords(chromagram, bassPitchClass, top);

            if (count == 0) return ("Unknown", 0f, false, new string[0]);

            ScoredChord best = top[0];

            if (_mode == DetectionMode.Optimized)
            {
                int ambiguousCount = 0;
                for (int i = 0; i < count; i++)
                {
                    if (best.Score - top[i].Score <= _ambiguityThreshold) ambiguousCount++;
                }

                bool isAmbiguous = ambiguousCount > 1;

                if (best.Cosine >= _confidenceThreshold)
                {
                    if (isAmbiguous)
                    {
                        var ambiguous = new string[ambiguousCount];
                        for (int i = 0, w = 0; i < count && w < ambiguousCount; i++)
                        {
                            if (best.Score - top[i].Score <= _ambiguityThreshold)
                                ambiguous[w++] = _templateEntries[top[i].TemplateIndex].Name;
                        }

                        var combinedName = string.Join(AmbiguitySeparator, ambiguous, 0, Math.Min(3, ambiguous.Length));
                        return (combinedName, best.Cosine, true, ambiguous);
                    }

                    return (_templateEntries[best.TemplateIndex].Name, best.Cosine, false, new string[0]);
                }

                int altCount = Math.Min(3, count);
                var alternatives = new string[altCount];
                for (int i = 0; i < altCount; i++)
                    alternatives[i] = _templateEntries[top[i].TemplateIndex].Name;

                return ("Unknown", best.Cosine, false, alternatives);
            }

            var chord = best.Cosine >= _confidenceThreshold
                ? _templateEntries[best.TemplateIndex].Name
                : "Unknown";
            return (chord, best.Cosine, false, new string[0]);
        }

        /// <summary>
        /// Pitch class histogram weighted by amplitude times sounding time — a held note counts
        /// for more than an ornament — and by register, so a melody line high above the chord
        /// doesn't pass for a chord tone. Then log-compressed against the loudest bin, which keeps
        /// a root doubled in three octaves from drowning out the third, and normalized to sum 1.
        /// Pass -1 for the bounds to use full note durations instead of the window overlap.
        /// </summary>
        public float[] ComputeChromagram(List<Note> notes, float windowStart = -1f, float windowEnd = -1f)
        {
            var chroma = new float[12];
            AddEnergy(notes, windowStart, windowEnd, chroma);
            _compressAll(chroma);

            float sum = 0f;
            for (int i = 0; i < 12; i++)
                sum += chroma[i];

            if (sum > 0f)
            {
                float inverseSum = 1f / sum;
                for (int i = 0; i < 12; i++)
                    chroma[i] *= inverseSum;
            }

            return chroma;
        }

        /// <summary>
        /// The raw energies of a window on top of what is in there already, before any compression.
        /// </summary>
        internal static void AddEnergy(List<Note> notes, float windowStart, float windowEnd, Span<float> energy)
        {
            foreach (var note in notes)
            {
                energy[note.Pitch % 12] += note.Amplitude
                    * _effectiveDuration(note, windowStart, windowEnd)
                    * _registerWeight(note.Pitch);
            }
        }

        /// <summary>
        /// Log compression against the loudest bin, which ends up at 1.
        /// </summary>
        private static void _compressAll(Span<float> chroma)
        {
            float max = 0f;
            for (int i = 0; i < 12; i++)
                max = Math.Max(max, chroma[i]);

            if (max <= 0f) return;

            float inverseMax = 1f / max;
            for (int i = 0; i < 12; i++)
                chroma[i] = _compress(chroma[i] * inverseMax);
        }

        /// <summary>
        /// Every template against pooled raw energies: cosine less the parsimony and missing-tone
        /// penalties. entryBass is the bass note the chord starts on, it counts in full even if it is
        /// gone after a beat. The bonuses are up to the caller. False when a single pitch class is all
        /// there is, that names no chord.
        /// </summary>
        internal bool ScoreChords(ReadOnlySpan<float> energy, int entryBass, Span<float> scores)
        {
            Span<float> chroma = stackalloc float[12];
            energy.CopyTo(chroma);
            _compressAll(chroma);
            if (entryBass >= 0) chroma[entryBass] = Math.Max(chroma[entryBass], EntryBassLevel);

            float magnitudeSquared = 0f;
            int sounding = 0;
            for (int pc = 0; pc < 12; pc++)
            {
                magnitudeSquared += chroma[pc] * chroma[pc];
                if (chroma[pc] >= _missingToneThresholdRatio) sounding++;
            }

            if (sounding < 2) return false;

            float inverseMagnitude = (float)(1.0 / Math.Sqrt(magnitudeSquared));
            for (int e = 0; e < _templateEntries.Length; e++)
            {
                ref readonly TemplateEntry entry = ref _templateEntries[e];
                scores[e] = _match(entry, chroma, 1f, out float missing) * inverseMagnitude * entry.InverseMagnitude
                    - entry.ComplexityPenalty
                    - MissingTonePenaltyWeight * missing;
            }

            return true;
        }

        /// <summary>
        /// Dot product of chroma and template, and what the silent chord tones cost.
        /// </summary>
        private static float _match(in TemplateEntry entry, ReadOnlySpan<float> chroma, float loudest, out float missing)
        {
            float[] vector = entry.Vector;
            float[] missingWeights = entry.MissingWeights;
            float dot = 0f;
            missing = 0f;

            for (int pc = 0; pc < 12; pc++)
            {
                if (vector[pc] <= 0f) continue;

                dot += chroma[pc] * vector[pc];

                float expected = entry.ExpectedLevels[pc] * loudest;
                if (chroma[pc] < expected) missing += missingWeights[pc] * (1f - chroma[pc] / expected);
            }

            return dot;
        }

        /// <summary>
        /// Full weight up to the top of the usual chord voicings, then falling off — an octave
        /// higher a note counts half. Chords rarely live up there, melodies and ornaments do.
        /// </summary>
        private static float _registerWeight(int pitch)
        {
            if (pitch <= MelodyRegisterStart) return 1f;

            return MelodyRegisterHalfLife / (MelodyRegisterHalfLife + (pitch - MelodyRegisterStart));
        }

        /// <summary>
        /// log(1 + γx) scaled so 0 stays 0 and 1 stays 1. Only ratios survive the normalization,
        /// and this squeezes them: three times the energy reads as twice the weight.
        /// </summary>
        private static float _compress(float relativeValue)
        {
            return (float)(Math.Log(1.0 + ChromaCompression * relativeValue) * _inverseCompressionScale);
        }

        private static readonly double _inverseCompressionScale = 1.0 / Math.Log(1.0 + ChromaCompression);

        /// <summary>
        /// The missing-tone cut-off on the compressed scale, so it still means 5% of the loudest
        /// bin's energy.
        /// </summary>
        private static readonly float _missingToneThresholdRatio = _compress(MissingToneThresholdRatio);

        /// <summary>
        /// The hot loop. Scores every template and keeps the best ones in the caller's buffer
        /// (usually stack allocated) — no allocations, no LINQ, insertion sort on the way in.
        /// <para>
        /// Score is cosine minus the parsimony penalty, minus the missing-tone penalty, plus the
        /// key and bass-root bonuses. The raw cosine travels along untouched so callers can
        /// report honest confidence.
        /// </para>
        /// </summary>
        /// <returns>How many candidates actually landed in the buffer.</returns>
        private int _rankChords(float[] chromagram, int bassPitchClass, Span<ScoredChord> top)
        {
            float chromaMagnitudeSquared = 0f;
            float chromaMax = 0f;
            for (int i = 0; i < 12; i++)
            {
                float value = chromagram[i];
                chromaMagnitudeSquared += value * value;
                if (value > chromaMax) chromaMax = value;
            }

            if (chromaMagnitudeSquared <= 0f) return 0;

            float inverseChromaMagnitude = (float)(1.0 / Math.Sqrt(chromaMagnitudeSquared));

            int capacity = top.Length;
            int filled = 0;
            var entries = _templateEntries;

            for (int e = 0; e < entries.Length; e++)
            {
                ref readonly TemplateEntry entry = ref entries[e];
                float dot = _match(entry, chromagram, chromaMax, out float missingWeight);
                float cosine = dot * inverseChromaMagnitude * entry.InverseMagnitude;
                if (cosine <= 0f) continue;

                float score = cosine
                    - entry.ComplexityPenalty
                    - MissingTonePenaltyWeight * missingWeight
                    + entry.KeyBonus;
                if (bassPitchClass >= 0 && entry.Root == bassPitchClass) score += BassRootBonus + BassEntryBonus;

                if (filled == capacity && score <= top[capacity - 1].Score) continue;

                int j = filled < capacity ? filled : capacity - 1;
                while (j > 0 && top[j - 1].Score < score)
                {
                    top[j] = top[j - 1];
                    j--;
                }

                top[j] = new ScoredChord(e, cosine, score);

                if (filled < capacity) filled++;
            }

            return filled;
        }

        /// <summary>
        /// The sentence that ends up in ChordAnalysis.Explanation. noteNames comes from the
        /// present-notes pass, no point recomputing it.
        /// </summary>
        private string _explain(string[] noteNames, string chord, float confidence, bool isAmbiguous)
        {
            var keyInfo = _currentKey != null ? $" (Key: {_currentKey})" : "";

            if (noteNames.Length < 2)
                return $"Too few notes ({noteNames.Length}) for reliable chord detection{keyInfo}.";

            if (isAmbiguous)
                return $"Ambiguous chord with notes [{string.Join(", ", noteNames)}]{keyInfo}. Multiple interpretations possible.";

            return confidence switch
            {
                >= 0.9f => $"Clear {chord} chord with notes [{string.Join(", ", noteNames)}]{keyInfo}.",
                >= 0.7f => $"Likely {chord} chord with notes [{string.Join(", ", noteNames)}]{keyInfo}.",
                >= 0.5f => $"Possible {chord} chord with notes [{string.Join(", ", noteNames)}]{keyInfo}, but uncertain.",
                _ => $"Unclear chord with notes [{string.Join(", ", noteNames)}]{keyInfo}. Consider adding more notes."
            };
        }
    }
}
