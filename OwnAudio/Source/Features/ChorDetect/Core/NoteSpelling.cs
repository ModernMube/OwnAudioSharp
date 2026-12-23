using System;

namespace OwnaudioNET.Features.OwnChordDetect.Core
{
    /// <summary>
    /// Writes notes the way a musician would. A pitch class alone doesn't know if it is C# or Db,
    /// its place in the key and in the chord does: the third of A7 is C# in D minor as well.
    /// </summary>
    internal static class NoteSpelling
    {
        private const string Letters = "CDEFGAB";

        private static readonly int[] _letterPitch = { 0, 2, 4, 5, 7, 9, 11 };

        /// <summary>
        /// Scale step for every semitone above the tonic: b2, b3, #4, b6, b7.
        /// </summary>
        private static readonly int[] _keySteps = { 0, 1, 1, 2, 2, 3, 3, 4, 5, 5, 6, 6 };

        private static readonly string[] _sharpNames = { "C", "C#", "D", "D#", "E", "F", "F#", "G", "G#", "A", "A#", "B" };
        private static readonly string[] _flatNames = { "C", "Db", "D", "Eb", "E", "F", "Gb", "G", "Ab", "A", "Bb", "B" };

        /// <summary>
        /// Name for a chord root. A diminished chord a semitone under a chord of the key gets the
        /// raised spelling, since it leads up (C#dim7 to Dm). Sharps when we have no key.
        /// </summary>
        internal static string RootName(int pitchClass, int[] intervals, MusicalKey? key)
        {
            if (key == null || !_parse(key.KeyName.TrimEnd('m'), out int tonicLetter, out int tonicPitch))
                return ChordTemplates.GetNoteName(pitchClass, key);

            int degree = (pitchClass - tonicPitch + 12) % 12;
            int step = _keySteps[degree];

            bool minorThird = Array.IndexOf(intervals, 3) > 0 && Array.IndexOf(intervals, 4) < 0;
            bool diminished = minorThird && Array.IndexOf(intervals, 6) > 0;

            if (key.IsMajor)
            {
                if (diminished && degree == 3) step = 1;
                if (minorThird && (degree == 1 || degree == 8)) step--;
            }
            else
            {
                if (diminished && degree == 1) step = 0;
                if (!diminished && degree == 6) step = 4;
            }

            int letter = (tonicLetter + step) % 7;
            int accidental = _accidental(letter, pitchClass);

            bool inScale = Array.IndexOf(key.IsMajor ? _majorScale : _minorScale, degree) >= 0;
            if (!inScale && Math.Abs(accidental) == 1 && Array.IndexOf(_letterPitch, pitchClass) >= 0)
                return _sharpNames[pitchClass];

            return _write(letter, accidental, pitchClass);
        }

        private static readonly int[] _majorScale = { 0, 2, 4, 5, 7, 9, 11 };
        private static readonly int[] _minorScale = { 0, 2, 3, 5, 7, 8, 10 };

        /// <summary>
        /// Name for a note that belongs to no chord, a pedal bass for instance.
        /// </summary>
        internal static string NoteName(int pitchClass, MusicalKey? key)
        {
            return RootName(pitchClass, Array.Empty<int>(), key);
        }

        /// <summary>
        /// Name for a chord tone, stacked in thirds on the root's letter. intervals are the
        /// chord's, counted from the root. Double accidentals are written as the plain note.
        /// </summary>
        internal static string ToneName(int pitchClass, string rootName, int[] intervals)
        {
            if (!_parse(rootName, out int rootLetter, out int rootPitch)) return _sharpNames[pitchClass];

            int letter = (rootLetter + _chordStep((pitchClass - rootPitch + 12) % 12, intervals)) % 7;
            return _write(letter, _accidental(letter, pitchClass), pitchClass);
        }

        /// <summary>
        /// Letters between the root and a chord tone. Three semitones are a third unless there is
        /// a major one already, then it is the #9; the same goes for the b5 and the #11.
        /// </summary>
        private static int _chordStep(int interval, int[] intervals)
        {
            bool has(int semitones) => Array.IndexOf(intervals, semitones) >= 0;

            return interval switch
            {
                0 => 0,
                1 or 2 => 1,
                3 => has(4) ? 1 : 2,
                4 => 2,
                5 => 3,
                6 => has(7) ? 3 : 4,
                7 => 4,
                8 => has(7) ? 5 : 4,
                9 => has(3) && has(6) ? 6 : 5,
                _ => 6
            };
        }

        /// <summary>
        /// Letter and accidentals of a name like "F#" or "Cb".
        /// </summary>
        private static bool _parse(string name, out int letter, out int pitchClass)
        {
            letter = name.Length > 0 ? Letters.IndexOf(name[0]) : -1;
            pitchClass = 0;
            if (letter < 0) return false;

            pitchClass = _letterPitch[letter];
            for (int i = 1; i < name.Length; i++)
            {
                if (name[i] == '#') pitchClass++;
                else if (name[i] == 'b') pitchClass--;
                else return false;
            }

            pitchClass = (pitchClass + 12) % 12;
            return true;
        }

        /// <summary>
        /// Sharps (positive) or flats the letter needs to reach the pitch class.
        /// </summary>
        private static int _accidental(int letter, int pitchClass)
        {
            return (pitchClass - _letterPitch[letter] + 18) % 12 - 6;
        }

        private static string _write(int letter, int accidental, int pitchClass)
        {
            if (accidental > 1) return _sharpNames[pitchClass];
            if (accidental < -1) return _flatNames[pitchClass];

            string name = Letters[letter].ToString();
            return accidental == 0 ? name : name + (accidental > 0 ? "#" : "b");
        }

        /// <summary>
        /// Pitch class of a note name, -1 when it isn't one.
        /// </summary>
        internal static int PitchClassOf(string noteName)
        {
            return _parse(noteName, out _, out int pitchClass) ? pitchClass : -1;
        }
    }
}
