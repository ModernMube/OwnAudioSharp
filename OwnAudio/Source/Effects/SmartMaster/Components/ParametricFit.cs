using System;

namespace OwnaudioNET.Effects.SmartMaster.Components
{
    /// <summary>
    /// Draws a correction curve with the eight parametric bands. Takes the bell that helps most,
    /// again and again, then nudges all of them until the rest stops shrinking.
    /// </summary>
    internal sealed class ParametricFit
    {
        private const float MaxCutDb = -12f;
        private const float MaxBoostDb = 6f;

        /// <summary>
        /// Over this a sharp filter only chases reflections, they are different half a metre away.
        /// </summary>
        private const double SharpUntilHz = 300.0;
        private const double MaxSharpQ = 6.0;
        private const double MaxWideQ = 2.5;

        /// <summary>
        /// A band that takes less than this off the rms error is not worth having.
        /// </summary>
        private const double WorthwhileDb = 0.05;

        private static readonly double[] _qs = { 0.5, 0.7, 1.0, 1.4, 2.0, 2.5, 3.5, 5.0, 6.0 };

        private readonly double[] _freqs;
        private readonly double[] _weights;
        private readonly double _rate;
        private readonly double[] _rest;

        /// <summary>
        /// weights of 0 leave a point out of it, all three arrays run over the same frequencies.
        /// </summary>
        public ParametricFit(double[] freqs, double[] wanted, double[] weights, double sampleRate)
        {
            _freqs = freqs;
            _weights = weights;
            _rate = sampleRate;
            _rest = (double[])wanted.Clone();
        }

        /// <summary>
        /// Weighted rms of what the bands leave over, dB.
        /// </summary>
        public double ErrorDb => Math.Sqrt(_error() / Math.Max(_weightSum(), 1e-9));

        public ParametricBand[] Solve()
        {
            var _bands = ParametricBand.CreateDefaults();
            int _used = 0;

            while (_used < _bands.Length)
            {
                double _before = ErrorDb;
                var _candidate = _bestBell();
                if (_candidate == null) break;

                _add(_candidate, -1);
                if (_before - ErrorDb < WorthwhileDb) { _add(_candidate, 1); break; }

                _bands[_used++] = _candidate;
                _refine(_bands, _used, 3);
            }

            _refine(_bands, _used, 25);
            Array.Sort(_bands, 0, _used, System.Collections.Generic.Comparer<ParametricBand>.Create((a, b) => a.Frequency.CompareTo(b.Frequency)));
            return _bands;
        }

        /// <summary>
        /// Scans centres and Qs, the gain comes out of a least squares fit to the rest.
        /// </summary>
        private ParametricBand? _bestBell()
        {
            ParametricBand? _best = null;
            double _bestGain = 0;

            for (int f = 0; f < _freqs.Length; f += 2)
            {
                if (_weights[f] <= 0) continue;

                foreach (double q in _qs)
                {
                    if (q > _maxQ(_freqs[f])) break;

                    double _along = 0, _norm = 0;
                    for (int i = 0; i < _freqs.Length; i++)
                    {
                        double _b = GraphicEq.BellDb(_freqs[f], q, 6.0, _freqs[i], _rate) / 6.0;
                        _along += _weights[i] * _b * _rest[i];
                        _norm += _weights[i] * _b * _b;
                    }

                    double _gain = Math.Clamp(_along / _norm, MaxCutDb, MaxBoostDb);
                    double _taken = 2.0 * _gain * _along - _gain * _gain * _norm;
                    if (_taken <= _bestGain) continue;

                    _bestGain = _taken;
                    _best = new ParametricBand { Frequency = (float)_freqs[f], Q = (float)q, GainDb = (float)_gain };
                }
            }

            return _best;
        }

        /// <summary>
        /// Pattern search, one band and one knob at a time.
        /// </summary>
        private void _refine(ParametricBand[] bands, int used, int rounds)
        {
            double _step = 1.0;

            for (int r = 0; r < rounds; r++)
            {
                bool _moved = false;
                for (int b = 0; b < used; b++)
                {
                    _moved |= _try(bands, b, x => x.GainDb += (float)(0.8 * _step)) || _try(bands, b, x => x.GainDb -= (float)(0.8 * _step));
                    _moved |= _try(bands, b, x => x.Frequency *= (float)Math.Pow(2, _step / 12)) || _try(bands, b, x => x.Frequency /= (float)Math.Pow(2, _step / 12));
                    _moved |= _try(bands, b, x => x.Q *= (float)(1 + 0.25 * _step)) || _try(bands, b, x => x.Q /= (float)(1 + 0.25 * _step));
                }

                if (!_moved) _step *= 0.5;
                if (_step < 0.05) return;
            }
        }

        private bool _try(ParametricBand[] bands, int index, Action<ParametricBand> move)
        {
            ParametricBand _old = bands[index];
            var _new = new ParametricBand { Frequency = _old.Frequency, Q = _old.Q, GainDb = _old.GainDb };
            move(_new);

            _new.Frequency = Math.Clamp(_new.Frequency, (float)_freqs[0], (float)_freqs[^1]);
            _new.Q = Math.Clamp(_new.Q, 0.5f, (float)_maxQ(_new.Frequency));
            _new.GainDb = Math.Clamp(_new.GainDb, MaxCutDb, MaxBoostDb);

            double _before = _error();
            _add(_old, 1);
            _add(_new, -1);
            if (_error() < _before - 1e-9) { bands[index] = _new; return true; }

            _add(_new, 1);
            _add(_old, -1);
            return false;
        }

        private void _add(ParametricBand band, int sign)
        {
            for (int i = 0; i < _freqs.Length; i++)
                _rest[i] += sign * GraphicEq.BellDb(band.Frequency, band.Q, band.GainDb, _freqs[i], _rate);
        }

        private double _error()
        {
            double _sum = 0;
            for (int i = 0; i < _rest.Length; i++) _sum += _weights[i] * _rest[i] * _rest[i];
            return _sum;
        }

        private double _weightSum()
        {
            double _sum = 0;
            foreach (double w in _weights) _sum += w;
            return _sum;
        }

        private static double _maxQ(double hz) => hz < SharpUntilHz ? MaxSharpQ : MaxWideQ;
    }
}
