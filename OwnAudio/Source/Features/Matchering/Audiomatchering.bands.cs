using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using OwnaudioNET.Dsp;

namespace OwnaudioNET.Features.Matchering;

/// <summary>
/// The readings the single spectrum can't give: mid against side per band, and how much each of
/// the four compressor bands moves.
/// </summary>
partial class AudioAnalyzer
{
    #region Mid / Side

    /// <summary>
    /// Long term mid and side levels on the ISO bands, linear RMS like FrequencyBands.
    /// </summary>
    private (float[] Mid, float[] Side) _midSideBands(float[] interleaved, int sampleRate)
    {
        SpectrumContext ctx = _spectrumContext(sampleRate);
        int size = ctx.FftSize, hop = size / 2;
        int windows = Math.Max(0, (interleaved.Length / 2 - size) / hop + 1);

        var mid = new double[_freqBands.Length];
        var side = new double[_freqBands.Length];
        object gate = new object();

        Parallel.For(0, windows,
            () => (Fft: new Complex[size], Mid: new double[_freqBands.Length], Side: new double[_freqBands.Length]),
            (w, _, local) =>
            {
                for (int i = 0; i < size; i++)
                {
                    int n = (w * hop + i) * 2;
                    double l = interleaved[n], r = interleaved[n + 1];
                    local.Fft[i] = new Complex(0.5 * (l + r), 0.5 * (l - r)) * ctx.Window[i];
                }

                OwnAudioFft.Forward(local.Fft);

                for (int band = 0; band < _freqBands.Length; band++)
                {
                    for (int k = ctx.BandStart[band]; k <= ctx.BandEnd[band]; k++)
                    {
                        Complex a = local.Fft[k], b = Complex.Conjugate(local.Fft[size - k]);
                        local.Mid[band] += _power(0.5 * (a + b));
                        local.Side[band] += _power(0.5 * (a - b));
                    }
                }

                return local;
            },
            local =>
            {
                lock (gate)
                    for (int i = 0; i < mid.Length; i++) { mid[i] += local.Mid[i]; side[i] += local.Side[i]; }
            });

        double scale = 2.0 / (size * ctx.WindowPowerSum * Math.Max(1, windows));

        return (Array.ConvertAll(mid, p => (float)Math.Sqrt(p * scale)),
                Array.ConvertAll(side, p => (float)Math.Sqrt(p * scale)));
    }

    private static double _power(Complex c) => c.Real * c.Real + c.Imaginary * c.Imaginary;

    #endregion

    #region Compressor Bands

    /// <summary>
    /// Per channel RMS of the four compressor bands every 20 ms or so, dB, sorted, everything more
    /// than 40 dB under the loudest one dropped. curveDb is an EQ to hear them through.
    /// </summary>
    private static float[][] _bandLevels(float[] interleaved, int sampleRate, int channels, float[]? curveDb = null)
    {
        int size = 256;
        while (size < sampleRate * 0.03) size *= 2;

        int hop = size / 2;
        int frames = interleaved.Length / channels;
        int windows = Math.Max(0, (frames - size) / hop + 1);

        var weight = new double[MasteringFilter.Bands][];
        for (int b = 0; b < weight.Length; b++) weight[b] = new double[size / 2 + 1];

        for (int k = 1; k <= size / 2; k++)
        {
            double f = (double)k * sampleRate / size;
            int band = 0;
            while (band < MasteringFilter.Crossovers.Length && f >= MasteringFilter.Crossovers[band]) band++;

            weight[band][k] = curveDb is null ? 1.0 : Math.Pow(10.0, MasteringFilter.CurveAt(_freqBands, curveDb, f) / 10.0);
        }

        var window = new double[size];
        double powerSum = 0;
        for (int i = 0; i < size; i++)
        {
            window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / size);
            powerSum += window[i] * window[i];
        }

        int used = Math.Min(channels, 2);
        double scale = 1.0 / (size * powerSum * used);
        var levels = new float[MasteringFilter.Bands][];
        for (int b = 0; b < levels.Length; b++) levels[b] = new float[windows];

        Parallel.For(0, windows, () => new Complex[size], (w, _, fft) =>
        {
            for (int i = 0; i < size; i++)
            {
                int n = (w * hop + i) * channels;
                fft[i] = new Complex(interleaved[n], used == 2 ? interleaved[n + 1] : 0.0) * window[i];
            }

            OwnAudioFft.Forward(fft);

            for (int b = 0; b < levels.Length; b++)
            {
                double sum = 0;
                for (int k = 1; k < size / 2; k++)
                    if (weight[b][k] > 0) sum += (_power(fft[k]) + _power(fft[size - k])) * weight[b][k];

                levels[b][w] = (float)(10.0 * Math.Log10(sum * scale + 1e-20));
            }

            return fft;
        }, _ => { });

        for (int b = 0; b < levels.Length; b++)
        {
            Array.Sort(levels[b]);
            if (windows == 0) continue;

            float floor = levels[b][windows - 1] - 40f;
            levels[b] = Array.FindAll(levels[b], v => v >= floor);
        }

        return levels;
    }

    /// <summary>
    /// How far the loud moments of a band stand over its usual level, dB.
    /// </summary>
    private static float _density(float[] levels) =>
        levels.Length == 0 ? 0f : _percentile(levels, 0.95f) - _percentile(levels, 0.5f);

    #endregion

    #region Several References

    /// <summary>
    /// The common ground of a few references. Tones average in dB with their levels taken out, so
    /// a loud one doesn't outvote the rest and the notes of a single song fade away.
    /// </summary>
    private static AudioSpectrum _averageReferences(List<AudioSpectrum> references)
    {
        if (references.Count == 1) return references[0];

        float mean(Func<AudioSpectrum, float> pick)
        {
            float sum = 0f;
            foreach (var r in references) sum += pick(r);
            return sum / references.Count;
        }

        float[]? bands(Func<AudioSpectrum, float[]?> pick, bool levelled)
        {
            foreach (var r in references) if (pick(r) is null) return null;

            var result = new float[pick(references[0])!.Length];
            for (int i = 0; i < result.Length; i++)
                result[i] = levelled
                    ? MathF.Pow(10f, mean(r => _toDb(pick(r)![i]) - _toDb(r.RMSLevel)) / 20f) * mean(r => r.RMSLevel)
                    : mean(r => pick(r)![i]);

            return result;
        }

        float lufs = mean(r => new Levels(r).Lufs);

        return new AudioSpectrum
        {
            FrequencyBands = bands(r => r.FrequencyBands, true)!,
            MidBands = bands(r => r.MidBands, true),
            SideBands = bands(r => r.SideBands, true),
            BandDensityDb = bands(r => r.BandDensityDb, false),
            RMSLevel = mean(r => r.RMSLevel),
            PeakLevel = mean(r => r.PeakLevel),
            DynamicRange = mean(r => r.DynamicRange),
            Loudness = mean(r => r.Loudness),
            LoudnessStats = new LoudnessInfo
            {
                IntegratedLufs = lufs,
                LoudnessRangeLu = mean(r => new Levels(r).Range),
                TruePeakDbtp = lufs + mean(r => new Levels(r).PeakToLoudness),
                NoiseFloorLufs = mean(r => new Levels(r).Floor),
                SideToMidDb = mean(r => new Levels(r).SideToMid)
            }
        };
    }

    #endregion
}
