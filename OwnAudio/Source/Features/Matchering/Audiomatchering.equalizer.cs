using Logger;
using System;
using System.Numerics;

namespace OwnaudioNET.Features.Matchering
{
    /// <summary>
    /// EQ curve calculation, and what a bank of bells has to be set to for it.
    /// </summary>
    partial class AudioAnalyzer
    {
        #region EQ Calculation and Smoothing

        /// <summary>
        /// How far a single band may be pushed, up or down. The curve bends into it from 6 dB on.
        /// </summary>
        private const float MaxBandCorrectionDb = 9.0f;

        /// <summary>
        /// Widths of the smoothing kernel in bands. The contour is about an octave wide, the other
        /// one only takes the edge off a band that sticks out alone.
        /// </summary>
        private const float ContourSigma = 1.5f;
        private const float DetailSigma = 0.45f;

        /// <summary>
        /// How much of a reference's curve goes on when nobody asks for more. Picked by ear.
        /// </summary>
        private const float ReferenceEqAmount = 0.65f;

        /// <summary>
        /// The curve we want to hear, per band. The broadband level difference is taken out first,
        /// that is a gain change and not an EQ. Against a preset the preset's own curve goes on in
        /// full, and the mix only gets pulled toward the neutral master where it is far from it.
        /// </summary>
        private float[] _calcEqAdjustments(AudioSpectrum source, AudioSpectrum target, MatchOptions options,
            PlaybackPreset? preset)
        {
            int bands = _freqBands.Length;
            float[] src = Array.ConvertAll(source.FrequencyBands, _toDb);
            float[] wanted = new float[bands];
            bool[] usable = new bool[bands];

            for (int i = 0; i < bands; i++)
            {
                float tgtDb = _toDb(target.FrequencyBands[i]);
                usable[i] = src[i] > -80.0f && tgtDb > -80.0f;

                wanted[i] = tgtDb - src[i] - (preset?.FrequencyResponse[i] ?? 0f);
            }

            float offset = _midrangeMean(wanted, usable);
            for (int i = 0; i < bands; i++) wanted[i] = usable[i] ? wanted[i] - offset : 0f;

            wanted = _contour(wanted, usable, preset is not null || options.Smooth ? ContourSigma : DetailSigma);

            if (preset is not null)
            {
                float curveMean = _midrangeMean(preset.FrequencyResponse, usable);
                for (int i = 0; i < bands; i++)
                    wanted[i] = _presetPull(wanted[i]) + preset.FrequencyResponse[i] - curveMean;
            }

            float amount = options.EqAmount ?? (preset is null ? ReferenceEqAmount : 1f);
            float loudest = float.MinValue;
            foreach (float db in src) loudest = Math.Max(loudest, db);

            for (int i = 0; i < bands; i++)
            {
                float g = wanted[i] * amount * _insideLimits(_freqBands[i], options);

                if (g > 0f)
                {
                    g *= Math.Clamp((src[i] - loudest + 50f) / 15f, 0f, 1f);
                    if (_freqBands[i] < 35f) g = Math.Min(g, 2f);
                }

                g += options.Balance * MathF.Log10(_freqBands[i] / 1000f);
                wanted[i] = usable[i] ? _softLimit(g, MaxBandCorrectionDb) : 0f;
            }

            Log.Info("\n=== CALCULATED EQ ADJUSTMENTS ===");
            Log.Info($"Broadband offset removed: {offset:+0.0;-0.0} dB (handled as gain, not EQ)");

            for (int i = 0; i < bands; i++)
                Log.Info($"{_bandNames[i],8}: {wanted[i],6:F1} dB{(usable[i] ? "" : " [NO DATA]")}");

            return wanted;
        }

        /// <summary>
        /// Mean over 100 Hz - 10 kHz. The extremes are the least reliable bands and the least
        /// loud ones, they don't get a say in where 0 dB is.
        /// </summary>
        private static float _midrangeMean(float[] db, bool[] usable)
        {
            float sum = 0f;
            int count = 0;

            for (int i = 0; i < db.Length; i++)
                if (usable[i] && _freqBands[i] >= 100f && _freqBands[i] <= 10000f) { sum += db[i]; count++; }

            return count > 0 ? sum / count : 0f;
        }

        /// <summary>
        /// Gaussian over the bands, in dB. sigma is in bands.
        /// </summary>
        private static float[] _contour(float[] db, bool[] usable, float sigma)
        {
            float[] smooth = new float[db.Length];

            for (int i = 0; i < db.Length; i++)
            {
                float sum = 0f, weights = 0f;

                for (int j = 0; j < db.Length; j++)
                {
                    if (!usable[j]) continue;

                    float d = (i - j) / sigma;
                    float w = MathF.Exp(-0.5f * d * d);
                    sum += db[j] * w;
                    weights += w;
                }

                smooth[i] = weights > 1e-6f ? sum / weights : 0f;
            }

            return smooth;
        }

        /// <summary>
        /// Within 2 dB of the neutral master is the character of the mix, that stays. Past it a bit
        /// more than half gets corrected.
        /// </summary>
        private static float _presetPull(float db) =>
            MathF.CopySign(_softLimit(Math.Max(0f, Math.Abs(db) - 2f) * 0.6f, 4f), db);

        /// <summary>
        /// Straight up to two thirds of the limit, then bends into it.
        /// </summary>
        private static float _softLimit(float db, float limit)
        {
            float knee = limit * 2f / 3f, over = Math.Abs(db) - knee;
            if (over <= 0f) return db;

            return MathF.CopySign(knee + (limit - knee) * MathF.Tanh(over / (limit - knee)), db);
        }

        /// <summary>
        /// 1 between the limits, gone a third of an octave outside of them.
        /// </summary>
        private static float _insideLimits(float frequency, MatchOptions options)
        {
            float under = MathF.Log2(options.LowLimitHz / frequency) * 3f;
            float over = MathF.Log2(frequency / options.HighLimitHz) * 3f;

            return 1f - Math.Clamp(Math.Max(under, over), 0f, 1f);
        }

        /// <summary>
        /// Turns the wanted curve into the gains the filter bank has to be set to.
        /// A 1/3 octave bell still bleeds into its neighbours, so setting every band
        /// to its wanted value overshoots by 60-120%. Solves the bank's response
        /// matrix instead, with a little ridge on the diagonal to stop the solution
        /// from ringing band to band.
        /// </summary>
        private float[] _deconvolveToBandGains(float[] wanted, float[] qFactors, int sampleRate)
        {
            int n = _freqBands.Length;
            var m = new double[n, n];

            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                    m[j, i] = _bellResponseDb(_freqBands[i], qFactors[i], 1.0f, _freqBands[j], sampleRate);

            var ata = new double[n, n];
            var atb = new double[n];
            double ridge = 0.05;

            for (int r = 0; r < n; r++)
            {
                for (int c = 0; c < n; c++)
                {
                    double sum = 0;
                    for (int k = 0; k < n; k++) sum += m[k, r] * m[k, c];
                    ata[r, c] = sum + (r == c ? ridge : 0.0);
                }

                double b = 0;
                for (int k = 0; k < n; k++) b += m[k, r] * wanted[k];
                atb[r] = b;
            }

            double[] solved = _solve(ata, atb, n);
            float[] gains = new float[n];

            for (int i = 0; i < n; i++)
            {
                float g = (float)solved[i];
                gains[i] = float.IsFinite(g) ? Math.Clamp(g, -MaxBandCorrectionDb, MaxBandCorrectionDb) : 0f;
            }

            Log.Info("\n=== FILTER BANK SOLUTION (wanted -> set) ===");
            for (int i = 0; i < n; i++)
                Log.Info($"{_bandNames[i],8}: wanted {wanted[i],5:F1} dB -> set {gains[i],5:F1} dB (Q={qFactors[i]:F2})");

            return gains;
        }

        /// <summary>
        /// Magnitude of an RBJ peaking filter at one frequency, in dB.
        /// </summary>
        private static float _bellResponseDb(float centreFreq, float q, float gainDb, float atFreq, int sampleRate)
        {
            double a = Math.Pow(10.0, gainDb / 40.0);
            double w0 = 2 * Math.PI * centreFreq / sampleRate;
            double alpha = Math.Sin(w0) / (2 * q);
            double cosW0 = Math.Cos(w0);

            double b0 = 1 + alpha * a, b1 = -2 * cosW0, b2 = 1 - alpha * a;
            double a0 = 1 + alpha / a, a1 = -2 * cosW0, a2 = 1 - alpha / a;

            double w = 2 * Math.PI * atFreq / sampleRate;
            Complex z1 = Complex.FromPolarCoordinates(1.0, -w);
            Complex z2 = z1 * z1;

            Complex num = b0 + b1 * z1 + b2 * z2;
            Complex den = a0 + a1 * z1 + a2 * z2;

            return (float)(20.0 * Math.Log10(Math.Max((num / den).Magnitude, 1e-12)));
        }

        /// <summary>
        /// Gaussian elimination with partial pivoting. Small and offline, nothing
        /// fancy needed.
        /// </summary>
        private static double[] _solve(double[,] a, double[] b, int n)
        {
            for (int col = 0; col < n; col++)
            {
                int pivot = col;
                for (int r = col + 1; r < n; r++)
                    if (Math.Abs(a[r, col]) > Math.Abs(a[pivot, col])) pivot = r;

                if (pivot != col)
                {
                    for (int c = 0; c < n; c++) (a[col, c], a[pivot, c]) = (a[pivot, c], a[col, c]);
                    (b[col], b[pivot]) = (b[pivot], b[col]);
                }

                double d = a[col, col];
                if (Math.Abs(d) < 1e-12) continue;

                for (int r = col + 1; r < n; r++)
                {
                    double f = a[r, col] / d;
                    if (f == 0) continue;

                    for (int c = col; c < n; c++) a[r, c] -= f * a[col, c];
                    b[r] -= f * b[col];
                }
            }

            var x = new double[n];
            for (int r = n - 1; r >= 0; r--)
            {
                double sum = b[r];
                for (int c = r + 1; c < n; c++) sum -= a[r, c] * x[c];

                x[r] = Math.Abs(a[r, r]) > 1e-12 ? sum / a[r, r] : 0.0;
            }

            return x;
        }

        #endregion
    }
}
