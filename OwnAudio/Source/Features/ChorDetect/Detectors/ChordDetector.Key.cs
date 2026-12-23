using OwnaudioNET.Features.Extensions;
using OwnaudioNET.Features.OwnChordDetect.Analysis;
using OwnaudioNET.Features.OwnChordDetect.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace OwnaudioNET.Features.OwnChordDetect.Detectors
{
    /// <summary>
    /// Key-aware analysis: detecting the key and holding on to it.
    /// </summary>
    public partial class ChordDetector
    {
        /// <summary>
        /// Same as AnalyzeChord, the naming already follows the key.
        /// </summary>
        public ChordAnalysis AnalyzeChordWithKey(List<Note> notes)
        {
            return AnalyzeChord(notes);
        }

        /// <summary>
        /// Detects the key from the whole song once, then analyzes the chord in that context.
        /// allSongNotes is only used for the key, chordNotes is what gets named.
        /// </summary>
        public ChordAnalysis AnalyzeChordInSongContext(List<Note> allSongNotes, List<Note> chordNotes)
        {
            if (_currentKey == null)
            {
                _currentKey = _keyDetector.DetectKey(allSongNotes);
                _updateTemplates();
            }

            return AnalyzeChord(chordNotes);
        }

        /// <summary>
        /// Sets the key by hand. Rebuilds every template, so don't call it in a tight loop.
        /// </summary>
        public void SetKey(MusicalKey key)
        {
            _currentKey = key;
            _updateTemplates();
        }

        /// <summary>
        /// Null until something set or detected a key.
        /// </summary>
        public MusicalKey GetCurrentKey() => _currentKey;

        /// <summary>
        /// One key for the whole note list.
        /// </summary>
        public MusicalKey DetectKeyFromNotes(List<Note> notes)
        {
            return _keyDetector.DetectKey(notes);
        }

        /// <summary>
        /// Key segments with modulation tracking. One segment if the song stays put.
        /// </summary>
        internal List<TimedKey> DetectKeyTimelineFromNotes(List<Note> notes)
        {
            return _keyDetector.DetectKeyTimeline(notes);
        }

        /// <summary>
        /// Second opinion on the key of a stretch, from the chords found in it.
        /// </summary>
        internal MusicalKey DetectKeyFromChords(List<Note> notes, float start, float end, IReadOnlyList<(int[] tones, float duration)> chords)
        {
            return _keyDetector.DetectKeyFromChords(notes, start, end, chords);
        }

        /// <summary>
        /// Realtime call: detect, push into the history, then report whichever chord shows up most.
        /// </summary>
        /// <returns>The winner and how much of the history it holds, 0..1.</returns>
        public (string chord, float stability) ProcessNotes(List<Note> newNotes)
        {
            var (chord, confidence, _, _) = DetectChordAdvanced(ComputeChromagram(newNotes), ComputeBassPitchClass(newNotes));

            _detectedChords.Enqueue(confidence > 0.5f ? chord : null);
            if (_detectedChords.Count > _bufferSize)
                _detectedChords.Dequeue();

            string? bestChord = null;
            int bestCount = 0;

            foreach (var candidate in _detectedChords)
            {
                if (candidate == null) continue;

                int candidateCount = 0;
                foreach (var other in _detectedChords)
                {
                    if (other == candidate) candidateCount++;
                }

                if (candidateCount > bestCount)
                {
                    bestCount = candidateCount;
                    bestChord = candidate;
                }
            }

            if (bestChord == null) return ("Unknown", 0.0f);

            return (bestChord, (float)bestCount / _detectedChords.Count);
        }

        /// <summary>
        /// The topN best matches with their raw cosine, no threshold applied.
        /// </summary>
        public List<(string chord, float confidence)> GetTopMatches(List<Note> notes, int topN = 5)
        {
            if (notes.Count == 0)
                return new List<(string, float)> { ("N", 0.9f) };

            if (topN < 1) topN = 1;

            var chromagram = ComputeChromagram(notes);

            Span<ScoredChord> top = topN <= 32
                ? stackalloc ScoredChord[topN]
                : new ScoredChord[Math.Min(topN, _templateEntries.Length)];

            int count = _rankChords(chromagram, ComputeBassPitchClass(notes), top);

            var result = new List<(string chord, float confidence)>(count);
            for (int i = 0; i < count; i++)
                result.Add((_templateEntries[top[i].TemplateIndex].Name, top[i].Cosine));

            return result;
        }

        /// <summary>
        /// Chord straight from a 12 bin chromagram, no bass information.
        /// </summary>
        public (string chord, float confidence) DetectChordFromChromagram(float[] chromagram)
        {
            var (chord, confidence, _, _) = DetectChordAdvancedBase(chromagram);
            return (chord, confidence);
        }

        /// <summary>
        /// Detection without bass information.
        /// </summary>
        protected (string chord, float confidence, bool isAmbiguous, string[] alternatives) DetectChordAdvancedBase(float[]? chromagram)
        {
            return DetectChordAdvanced(chromagram, -1);
        }
    }
}
