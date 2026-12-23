using System;

namespace OwnaudioNET.Features.OwnChordDetect.Core
{
    /// <summary>
    /// How much a chord belongs in a key. Three levels: the key's own chords, the ones harmony
    /// borrows or uses to lead somewhere (E7 in C major, Fm, Bb, Db7), and everything else.
    /// <para>
    /// It is only ever a bonus. A chord from nowhere gets nothing, but nothing is taken away
    /// either, and the bonus is smaller than the lead of a chord that is clearly played.
    /// </para>
    /// </summary>
    internal sealed class KeyFit
    {
        /// <summary>
        /// For a chord made of the key's own notes.
        /// </summary>
        internal const float InKeyBonus = 0.05f;

        /// <summary>
        /// For secondary dominants, leading-tone diminished chords, borrowed chords, the
        /// Neapolitan and tritone substitutes.
        /// </summary>
        internal const float FunctionalBonus = 0.02f;

        private const int MajorScale = 0b1010_1011_0101;
        private const int NaturalMinor = 0b0101_1010_1101;
        private const int HarmonicMinor = 0b1001_1010_1101;
        private const int MelodicMinor = 0b1010_1010_1101;
        private const int Dorian = 0b0110_1010_1101;

        private readonly int _tonic;
        private readonly bool _isMajor;

        /// <summary>
        /// Without a key every chord fits the same.
        /// </summary>
        internal KeyFit(MusicalKey? key)
        {
            _tonic = key == null ? -1 : NoteSpelling.PitchClassOf(key.IsMajor ? key.KeyName : key.KeyName.TrimEnd('m'));
            _isMajor = key?.IsMajor ?? true;
        }

        /// <summary>
        /// The bonus for a chord given as pitch classes, root first.
        /// </summary>
        internal float BonusOf(int[] tones)
        {
            if (_tonic < 0) return InKeyBonus;

            int mask = 0;
            foreach (int tone in tones)
                mask |= 1 << ((tone - _tonic + 12) % 12);

            //The raised leading tone belongs to a minor key, so E7 and G#dim7 are at home in A minor.
            if (_fits(mask, _isMajor ? MajorScale : NaturalMinor | HarmonicMinor)) return InKeyBonus;

            return _isBorrowed(mask) || _leadsSomewhere(tones) ? FunctionalBonus : 0f;
        }

        private bool _isBorrowed(int mask)
        {
            return _isMajor
                ? _fits(mask, NaturalMinor)
                : _fits(mask, Dorian) || _fits(mask, MelodicMinor) || _fits(mask, MajorScale);
        }

        /// <summary>
        /// Dominants a fifth or a semitone above a chord of the key, diminished chords a semitone
        /// under one, and the Neapolitan.
        /// </summary>
        private bool _leadsSomewhere(int[] tones)
        {
            int root = (tones[0] - _tonic + 12) % 12;
            bool has(int interval) => Array.IndexOf(tones, (tones[0] + interval) % 12) >= 0;

            if (has(4))
            {
                if (has(11)) return root == 1;

                return _isTarget(root + 5) || (has(10) && _isTarget(root + 11)) || root == 1;
            }

            return has(3) && has(6) && _isTarget(root + 1);
        }

        /// <summary>
        /// Degrees with a major or minor chord on them, the only ones that can be led to.
        /// </summary>
        private bool _isTarget(int degree)
        {
            ReadOnlySpan<int> targets = _isMajor
                ? stackalloc int[] { 0, 2, 4, 5, 7, 9 }
                : stackalloc int[] { 0, 3, 5, 7, 8, 10 };

            return targets.Contains(degree % 12);
        }

        private static bool _fits(int mask, int scale)
        {
            return (mask & ~scale) == 0;
        }
    }
}
