using OwnaudioNET.Features.Extensions;
using OwnaudioNET.Features.OwnChordDetect.Analysis;
using OwnaudioNET.Features.OwnChordDetect.Core;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace OwnaudioNET.Features.OwnChordDetect.Detectors
{
    /// <summary>
    /// The chord template table and the penalties that shape how it is scored.
    /// </summary>
    public partial class ChordDetector
    {
        /// <summary>
        /// Chords added through <see cref="AddChordTemplate"/>, kept so a key change that rebuilds
        /// the built-in set doesn't wipe them.
        /// </summary>
        private readonly Dictionary<string, int[]> _customChords = new Dictionary<string, int[]>();

        /// <summary>
        /// Drops in your own template. pitchClasses must start with the root. Takes part in
        /// detection right away and survives later key changes.
        /// </summary>
        public void AddChordTemplate(string chordName, int[] pitchClasses)
        {
            var copy = Array.ConvertAll(pitchClasses, pc => pc % 12);
            _customChords[chordName] = copy;
            _chordTones[chordName] = copy;
            _templates[chordName] = ChordTemplates.CreateTemplate(copy);
            _rebuildEntries();
        }

        /// <summary>
        /// A copy, so callers can't scribble on our templates.
        /// </summary>
        public Dictionary<string, float[]> GetChordTemplates()
        {
            return new Dictionary<string, float[]>(_templates);
        }

        private void _updateTemplates()
        {
            _chordTones = ChordTemplates.CreateAllChords(_currentKey, _mode != DetectionMode.Basic);

            foreach (var (chordName, pitchClasses) in _customChords)
                _chordTones[chordName] = pitchClasses;

            _templates = new Dictionary<string, float[]>(_chordTones.Count);
            foreach (var (chordName, pitchClasses) in _chordTones)
                _templates[chordName] = ChordTemplates.CreateTemplate(pitchClasses);

            _rebuildEntries();
        }

        /// <summary>
        /// Bakes the templates into the matching entries: inverse magnitude, parsimony penalty,
        /// missing-tone weights and the key bonus, so the ranking loop has no square roots or
        /// allocations left.
        /// </summary>
        private void _rebuildEntries()
        {
            var keyFit = new KeyFit(_currentKey);
            var entries = new TemplateEntry[_templates.Count];
            int index = 0;

            foreach (var (chordName, template) in _templates)
            {
                var tones = _chordTones[chordName];
                float magnitudeSquared = 0f;
                float weightSum = 0f;
                int toneCount = 0;

                for (int pc = 0; pc < 12; pc++)
                {
                    float value = template[pc];
                    if (value <= 0f) continue;

                    weightSum += value;
                    magnitudeSquared += value * value;
                    toneCount++;
                }

                int root = tones[0] % 12;
                var missingWeights = new float[12];
                for (int pc = 0; pc < 12; pc++)
                    missingWeights[pc] = weightSum > 0f ? template[pc] / weightSum : 0f;

                if (_hasThird(template, root))
                    missingWeights[(root + 7) % 12] *= OmittedFifthFactor;

                entries[index++] = new TemplateEntry(
                    chordName, template, missingWeights, _expectedLevels(tones, root),
                    magnitudeSquared > 0f ? (float)(1.0 / Math.Sqrt(magnitudeSquared)) : 0f,
                    _complexityPenalty(toneCount) + (_isColoured(template, root) ? ColourTonePenalty : 0f) + (tones.Length > 2 && !_hasThird(template, root) ? SusPenalty : 0f), keyFit.BonusOf(tones), root);
            }

            _templateEntries = entries;
        }

        /// <summary>
        /// A sixth or a ninth without a seventh. A melody passing over a plain triad looks just
        /// like that. The dim7 has its own seventh there.
        /// </summary>
        private static bool _isColoured(float[] template, int root)
        {
            bool has(int interval) => template[(root + interval) % 12] > 0f;

            return !has(10) && !has(11) && has(7) && _hasThird(template, root) && (has(9) || has(2));
        }

        /// <summary>
        /// Root, third and fifth of any kind may be soft, the rest has to be heard properly
        /// before it gets into the name.
        /// </summary>
        private static float[] _expectedLevels(int[] tones, int root)
        {
            var levels = new float[12];
            foreach (int tone in tones)
            {
                int interval = (tone - root + 12) % 12;
                levels[tone] = interval is 0 or 3 or 4 or 7 ? ExpectedToneLevel : ExpectedExtensionLevel;
            }

            return levels;
        }

        private static bool _hasThird(float[] template, int root)
        {
            return template[(root + 3) % 12] > 0f || template[(root + 4) % 12] > 0f;
        }

        /// <summary>
        /// Adds up the per-tone penalties above a triad.
        /// </summary>
        private static float _complexityPenalty(int toneCount)
        {
            float penalty = 0f;

            for (int tone = TriadToneCount + 1; tone <= toneCount; tone++)
            {
                penalty += tone switch
                {
                    4 => FourthTonePenalty,
                    5 => FifthTonePenalty,
                    _ => SixthTonePenalty
                };
            }

            return penalty;
        }
    }
}
