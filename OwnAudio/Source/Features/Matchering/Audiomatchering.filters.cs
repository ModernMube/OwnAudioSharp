using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using Ownaudio.Safe.Effects;
using OwnaudioNET.Dsp;

namespace OwnaudioNET.Features.Matchering;

/// <summary>
/// The linear phase part of the render: the match curve on mid and side, and the split into four
/// bands that add back up to the input. Both sit in one FFT, so a pass costs one forward and four
/// inverse transforms per block. Zero phase, the output lines up with the input on its own.
/// </summary>
internal sealed class MasteringFilter
{
    internal const int Bands = 4;

    /// <summary>
    /// Where the bands meet, Hz.
    /// </summary>
    internal static readonly float[] Crossovers = { 120f, 800f, 5000f };

    private readonly int _fftSize;
    private readonly int _reach;
    private readonly int _hop;
    private readonly double[] _mid;
    private readonly double[] _side;
    private readonly double[][] _split;

    /// <summary>
    /// The curves are dB on the given frequencies, anything between them is interpolated on a log axis.
    /// </summary>
    internal MasteringFilter(int sampleRate, float[] frequencies, float[] midDb, float[] sideDb)
    {
        int eqReach = 1024;
        while (eqReach < sampleRate * 0.08) eqReach *= 2;

        _fftSize = eqReach * 8;
        _reach = eqReach + eqReach / 2;
        _hop = _fftSize - 2 * _reach;

        _mid = _realize(sampleRate, eqReach, f => _dbToLin(CurveAt(frequencies, midDb, f)));
        _side = _realize(sampleRate, eqReach, f => _dbToLin(CurveAt(frequencies, sideDb, f)));

        double[][] low = new double[Crossovers.Length][];
        for (int i = 0; i < low.Length; i++)
        {
            float fc = Crossovers[i];
            low[i] = _realize(sampleRate, eqReach / 2, f => _lowSide(f, fc));
        }

        _split = new double[Bands][];
        for (int b = 0; b < Bands; b++)
        {
            _split[b] = new double[_fftSize];
            for (int k = 0; k < _fftSize; k++)
                _split[b][k] = (b < Bands - 1 ? low[b][k] : 1.0) - (b > 0 ? low[b - 1][k] : 0.0);
        }
    }

    /// <summary>
    /// Filters source into destination, every band through its own compressor on the way. A null
    /// list only equalizes. The compressors must share one latency, it is taken out here.
    /// </summary>
    internal void Process(float[] source, float[] destination, int channels, StandaloneEffect[]? compressors)
    {
        int frames = source.Length / channels;
        int latency = compressors is null ? 0 : compressors[0].LatencySamples;
        int pairs = (channels + 1) / 2;
        int lanes = compressors is null ? 1 : Bands;

        var spectrum = new Complex[_fftSize];
        var lane = new Complex[lanes][];
        var band = new float[lanes][];

        for (int b = 0; b < lanes; b++)
        {
            lane[b] = new Complex[_fftSize];
            band[b] = new float[_hop * channels];
        }

        Array.Clear(destination);

        for (int start = 0; start < frames + latency; start += _hop)
        {
            int count = Math.Min(_hop, frames + latency - start);

            for (int p = 0; p < pairs; p++)
            {
                int left = p * 2;
                bool paired = left + 1 < channels;

                for (int i = 0; i < _fftSize; i++)
                {
                    int f = start - _reach + i;
                    spectrum[i] = f < 0 || f >= frames ? Complex.Zero
                        : new Complex(source[f * channels + left], paired ? source[f * channels + left + 1] : 0.0);
                }

                OwnAudioFft.Forward(spectrum);
                _equalize(spectrum, channels == 2);

                Parallel.For(0, lanes, b =>
                {
                    Complex[] y = lane[b];

                    if (lanes == 1) Array.Copy(spectrum, y, _fftSize);
                    else for (int k = 0; k < _fftSize; k++) y[k] = spectrum[k] * _split[b][k];

                    OwnAudioFft.Inverse(y);

                    double scale = 1.0 / _fftSize;
                    for (int i = 0; i < count; i++)
                    {
                        band[b][i * channels + left] = (float)(y[_reach + i].Real * scale);
                        if (paired) band[b][i * channels + left + 1] = (float)(y[_reach + i].Imaginary * scale);
                    }
                });
            }

            for (int b = 0; b < lanes; b++)
            {
                compressors?[b].Process(band[b].AsSpan(0, count * channels), count);

                int skip = Math.Max(0, latency - start);
                for (int i = skip * channels; i < count * channels; i++)
                    destination[(start - latency) * channels + i] += band[b][i];
            }
        }
    }

    /// <summary>
    /// The buffer is L + jR. Mid and side fall out of the bin and its mirror, so the pair costs
    /// a single transform. Without stereo both channels just get the mid curve.
    /// </summary>
    private void _equalize(Complex[] x, bool stereo)
    {
        if (!stereo)
        {
            for (int k = 0; k < _fftSize; k++) x[k] *= _mid[k];
            return;
        }

        for (int k = 0; k <= _fftSize / 2; k++)
        {
            int m = (_fftSize - k) % _fftSize;
            Complex a = x[k], b = Complex.Conjugate(x[m]);

            Complex l = 0.5 * (a + b);
            Complex r = new Complex(0, -0.5) * (a - b);
            Complex mid = 0.5 * (l + r) * _mid[k];
            Complex side = 0.5 * (l - r) * _side[k];

            l = mid + side;
            r = mid - side;

            x[k] = l + Complex.ImaginaryOne * r;
            x[m] = Complex.Conjugate(l) + Complex.ImaginaryOne * Complex.Conjugate(r);
        }
    }

    /// <summary>
    /// Samples a magnitude response, cuts its impulse to `reach` taps either side with a Hann
    /// window and hands back the response that is left. Real, the impulse is symmetric.
    /// </summary>
    private double[] _realize(int sampleRate, int reach, Func<double, double> magnitude)
    {
        var h = new Complex[_fftSize];
        for (int k = 0; k <= _fftSize / 2; k++)
        {
            double g = magnitude((double)k * sampleRate / _fftSize);
            h[k] = g;
            if (k > 0) h[_fftSize - k] = g;
        }

        OwnAudioFft.Inverse(h);

        for (int i = 0; i <= _fftSize / 2; i++)
        {
            double w = i < reach ? (0.5 + 0.5 * Math.Cos(Math.PI * i / reach)) / _fftSize : 0.0;
            h[i] *= w;
            if (i > 0 && i < _fftSize / 2) h[_fftSize - i] *= w;
        }

        OwnAudioFft.Forward(h);

        var response = new double[_fftSize];
        for (int k = 0; k < _fftSize; k++) response[k] = h[k].Real;

        return response;
    }

    /// <summary>
    /// One at the bottom, zero at the top, an octave and a half of raised cosine around fc.
    /// Steeper would ring in front of the transients.
    /// </summary>
    private static double _lowSide(double f, float fc)
    {
        if (f <= 0) return 1.0;

        double x = Math.Clamp(Math.Log2(f / fc) / 1.5 + 0.5, 0.0, 1.0);
        return 0.5 + 0.5 * Math.Cos(Math.PI * x);
    }

    /// <summary>
    /// Catmull-Rom through the points over log frequency, flat outside of them.
    /// </summary>
    internal static double CurveAt(float[] frequencies, float[] db, double f)
    {
        int last = frequencies.Length - 1;
        if (f <= frequencies[0]) return db[0];
        if (f >= frequencies[last]) return db[last];

        int i = 0;
        while (f > frequencies[i + 1]) i++;

        double t = Math.Log(f / frequencies[i]) / Math.Log((double)frequencies[i + 1] / frequencies[i]);
        double p0 = db[Math.Max(i - 1, 0)], p1 = db[i], p2 = db[i + 1], p3 = db[Math.Min(i + 2, last)];

        return p1 + 0.5 * t * (p2 - p0 + t * (2 * p0 - 5 * p1 + 4 * p2 - p3 + t * (3 * (p1 - p2) + p3 - p0)));
    }

    private static double _dbToLin(double db) => Math.Pow(10.0, db / 20.0);
}

/// <summary>
/// Shaves the top of the peaks before a limiter that would have to work hard. Runs 4x oversampled
/// and only takes the overshoot out, everything under the knee stays bit exact.
/// </summary>
internal static class PeakShaver
{
    private const int Phases = 4;
    private const int Reach = 16;

    private static readonly float[] _kernel = _buildKernel();

    /// <summary>
    /// True peak off the long kernel, linear. The 8 taps of the rider's limiter read up to half
    /// a dB low on bright material, too much to sign a ceiling off with.
    /// </summary>
    internal static float TruePeak(float[] audio, int channels)
    {
        int frames = audio.Length / channels;
        float loudest = 0f;
        foreach (float v in audio) loudest = Math.Max(loudest, Math.Abs(v));

        float[] peaks = new float[channels];

        Parallel.For(0, channels, c =>
        {
            float peak = loudest;

            for (int f = 0; f < frames; f++)
            {
                if (Math.Abs(audio[f * channels + c]) < loudest * 0.6f) continue;
                for (int p = 1; p < Phases; p++) peak = Math.Max(peak, Math.Max(Math.Abs(_between(audio, channels, frames, c, f, p)),
                    Math.Abs(_between(audio, channels, frames, c, f - 1, p))));
            }

            peaks[c] = peak;
        });

        foreach (float p in peaks) loudest = Math.Max(loudest, p);
        return loudest;
    }

    /// <summary>
    /// The value phase / 4 of a sample after frame f.
    /// </summary>
    private static float _between(float[] audio, int channels, int frames, int channel, int f, int phase)
    {
        float v = 0f;
        for (int j = -Reach + 1; j <= Reach; j++)
        {
            int n = f + j;
            if (n >= 0 && n < frames) v += audio[n * channels + channel] * _kernel[Reach * Phases + j * Phases - phase];
        }

        return v;
    }

    /// <summary>
    /// Bends everything over the knee so a peak at `peak` comes out at `limit`. Linear levels.
    /// </summary>
    internal static void Process(float[] audio, int channels, float peak, float limit)
    {
        float knee = limit * 0.8f;
        if (peak <= limit || knee <= 0f) return;

        int frames = audio.Length / channels;
        float room = limit - knee;
        float drive = (peak - knee) / room;

        Parallel.For(0, channels, c =>
        {
            var hits = new List<(int At, float Over)>();

            for (int f = 0; f < frames; f++)
            {
                if (Math.Abs(audio[f * channels + c]) < knee * 0.6f) continue;

                for (int p = 0; p < Phases; p++)
                {
                    float v = _between(audio, channels, frames, c, f, p);
                    float over = Math.Abs(v) - knee;
                    if (over <= 0f) continue;

                    float x = over / room;
                    float bent = room * x / (1f + x * (1f - 1f / drive));
                    hits.Add((f * Phases + p, MathF.CopySign(over - bent, v)));
                }
            }

            foreach (var (at, over) in hits)
            {
                int centre = at / Phases;
                for (int n = Math.Max(0, centre - Reach + 1); n <= Math.Min(frames - 1, centre + Reach); n++)
                    audio[n * channels + c] -= over * _kernel[Reach * Phases + n * Phases - at] / Phases;
            }
        });
    }

    private static float[] _buildKernel()
    {
        int half = Reach * Phases;
        var kernel = new float[2 * half + 1];

        for (int i = -half; i <= half; i++)
        {
            double x = Math.PI * i / Phases;
            double w = 0.5 + 0.5 * Math.Cos(Math.PI * i / half);
            kernel[i + half] = (float)((i == 0 ? 1.0 : Math.Sin(x) / x) * w);
        }

        return kernel;
    }
}
