using System;
using System.Collections.Generic;
using System.Numerics;
using Logger;
using OwnaudioNET.Dsp;

namespace OwnaudioNET.Effects.SmartMaster.Components
{
    /// <summary>
    /// The maths of the room measurement, from the recordings to a config. Knows nothing about
    /// mixers or mics, so a made up room can be put through it.
    /// </summary>
    internal sealed class RoomAnalysis
    {
        /// <summary>
        /// Curves are kept on a 1/12 octave grid from 20Hz to 20kHz.
        /// </summary>
        private const int GridPoints = 121;

        private const double MidFromHz = 200.0;
        private const double MidToHz = 2000.0;

        /// <summary>
        /// How much of the response counts: the room is part of what we hear, its late tail isn't.
        /// </summary>
        private const double ResponseSeconds = 0.5;
        private const double PreRollSeconds = 0.003;

        /// <summary>
        /// Where the noise is read off, far behind the sound but ahead of the next sweep.
        /// </summary>
        private const double NoiseAtSeconds = 1.3;

        private const double MinSnrDb = 10.0;
        private const float DeadChannelDb = 18f;

        /// <summary>
        /// Mismatch we trim on our own. More than that is a knob on an amp, same rule a PA2 has.
        /// </summary>
        private const float MaxTrimDb = 3f;
        private const float MinTrimDb = 0.3f;

        /// <summary>
        /// A speaker this far down is out of its range, a boost there only costs headroom.
        /// </summary>
        private const double RollOffDb = 10.0;

        private const float WeakLowDb = 12f;
        private const float SubDropDb = 12f;

        /// <summary>
        /// One spot says less about the system, so it gets less of a correction.
        /// </summary>
        private const double SinglePositionStrength = 0.7;

        /// <summary>
        /// Recommended curve in dB per EQ band: warm at the bottom, falling towards the top.
        /// </summary>
        private static readonly float[] _houseCurve =
        {
             3.0f,  2.8f,  2.6f,  2.3f,  2.0f,  1.7f,  1.4f,  1.0f,  0.7f,  0.4f,
             0.2f,  0.0f,  0.0f,  0.0f,  0.0f,  0.0f,  0.0f,  0.0f,  0.0f, -0.2f,
            -0.4f, -0.7f, -1.0f, -1.3f, -1.6f, -1.9f, -2.2f, -2.6f, -3.0f, -3.5f
        };

        private readonly SweepProbe _probe;
        private readonly MeasurementOptions _options;
        private readonly double[] _grid = new double[GridPoints];
        private readonly double[] _power = new double[GridPoints];
        private readonly double[] _noise = new double[GridPoints];
        private readonly List<string> _warnings = new List<string>();
        private readonly float[] _levels = new float[SmartMasterConfig.AlignChannels];
        private readonly float[] _delays = new float[SmartMasterConfig.AlignChannels];
        private readonly bool[] _inverted = new bool[SmartMasterConfig.AlignChannels];

        private int _curves;
        private int _positions;
        private bool _stereo;

        public RoomAnalysis(SweepProbe probe, MeasurementOptions options)
        {
            _probe = probe;
            _options = options;
            for (int i = 0; i < GridPoints; i++) _grid[i] = 20.0 * Math.Pow(2.0, i / 12.0);
        }

        /// <summary>
        /// One sweep's response, with where it starts in the deconvolved recording.
        /// </summary>
        private sealed class Reading
        {
            public int Arrival;
            public double[] Power = Array.Empty<double>();
            public double[] Noise = Array.Empty<double>();
            public double LevelDb;
            public double SnrDb;
        }

        /// <summary>
        /// Takes in what the mic heard at one position. The first one also gives the level, the
        /// timing and the wiring of the two sides. slots is what was played.
        /// </summary>
        public void AddPosition(ReadOnlySpan<float> recording, int[] slots)
        {
            double[] _h = _probe.Deconvolve(recording);
            int _start = _findStart(_h, recording.Length, slots.Length);

            var _readings = new Reading[slots.Length];
            for (int i = 0; i < slots.Length; i++) _readings[i] = _read(_h, _start + i * _probe.SlotFrames);

            Reading _left = _readings[0];
            Reading? _right = Array.IndexOf(slots, 1) is int r and >= 0 ? _readings[r] : null;

            _checkArrived(_left, _right);
            if (_positions == 0) _firstPosition(_h, _readings, _left, _right);

            _accumulate(_left);
            if (_right != null) _accumulate(_right);
            _positions++;
        }

        /// <summary>
        /// All sweeps came through the same delay, so their responses are added up slot over slot
        /// and the start is where the most energy piles up. Works with a dead speaker too.
        /// </summary>
        private int _findStart(double[] h, int recorded, int slots)
        {
            int _span = Math.Min(_probe.SlotFrames, recorded - (slots - 1) * _probe.SlotFrames);
            int _window = _probe.SampleRate / 200;
            double _sum = 0, _best = 0;
            int _at = 0;

            double _energy(int n)
            {
                double e = 0;
                for (int s = 0; s < slots; s++) { double v = h[n + s * _probe.SlotFrames]; e += v * v; }
                return e;
            }

            for (int n = 0; n < _span; n++)
            {
                _sum += _energy(n);
                if (n >= _window) _sum -= _energy(n - _window);
                if (_sum > _best) { _best = _sum; _at = n; }
            }

            return Math.Max(0, _at - _window);
        }

        private Reading _read(double[] h, int around)
        {
            int _rate = _probe.SampleRate;
            int _from = Math.Max(0, around - _rate / 50);
            int _to = Math.Min(h.Length, around + _rate / 50);

            var _reading = new Reading { Arrival = _from };
            for (int n = _from; n < _to; n++)
                if (Math.Abs(h[n]) > Math.Abs(h[_reading.Arrival])) _reading.Arrival = n;

            _reading.Power = _spectrum(h, _reading.Arrival);
            _reading.Noise = _spectrum(h, _reading.Arrival + (int)(NoiseAtSeconds * _rate));
            _reading.LevelDb = _groupDb(_reading.Power, MidFromHz, MidToHz);
            _reading.SnrDb = _reading.LevelDb - _groupDb(_reading.Noise, MidFromHz, MidToHz);
            return _reading;
        }

        /// <summary>
        /// Power on the grid, averaged over a sixth of an octave.
        /// </summary>
        private double[] _spectrum(double[] h, int at)
        {
            int _rate = _probe.SampleRate;
            int _pre = (int)(PreRollSeconds * _rate);
            int _length = (int)(ResponseSeconds * _rate);
            int _tail = _length / 4;
            var _fft = new Complex[(int)BitOperations.RoundUpToPowerOf2((uint)(_pre + _length))];

            for (int i = 0; i < _pre + _length; i++)
            {
                int n = at - _pre + i;
                if (n < 0 || n >= h.Length) continue;

                double w = 1.0;
                if (i < _pre) w = 0.5 - 0.5 * Math.Cos(Math.PI * i / _pre);
                int _left = _pre + _length - i;
                if (_left < _tail) w = 0.5 - 0.5 * Math.Cos(Math.PI * _left / _tail);
                _fft[i] = h[n] * w;
            }

            OwnAudioFft.Forward(_fft);

            var _out = new double[GridPoints];
            double _bin = (double)_rate / _fft.Length;
            for (int g = 0; g < GridPoints; g++)
            {
                int _lo = Math.Max(1, (int)Math.Round(_grid[g] * Math.Pow(2, -1.0 / 12) / _bin));
                int _hi = Math.Min(_fft.Length / 2 - 1, Math.Max(_lo, (int)Math.Round(_grid[g] * Math.Pow(2, 1.0 / 12) / _bin)));
                if (_lo > _hi) _lo = _hi;

                double _sum = 0;
                for (int k = _lo; k <= _hi; k++) _sum += _fft[k].Real * _fft[k].Real + _fft[k].Imaginary * _fft[k].Imaginary;
                _out[g] = _sum / (_hi - _lo + 1);
            }

            return _out;
        }

        /// <summary>
        /// A silent or far off channel makes the room curve meaningless, we'd rather stop there.
        /// </summary>
        private static void _checkArrived(Reading left, Reading? right)
        {
            double _snr = Math.Max(left.SnrDb, right?.SnrDb ?? double.MinValue);
            if (_snr < MinSnrDb)
                throw new InvalidOperationException("Neither channel reached the mic - check the output, the mic and its level.");

            if (right == null) return;

            double _diff = left.LevelDb - right.LevelDb;
            if (Math.Abs(_diff) < DeadChannelDb) return;

            throw new InvalidOperationException(
                $"{(_diff < 0 ? "Left" : "Right")} channel error: {Math.Abs(_diff):F0} dB down - dead speaker, or the mic is far off centre.");
        }

        /// <summary>
        /// Level, timing and polarity of the right side against the left. The left sweep runs a
        /// second time at the end: how far that one moved is the drift between the two clocks.
        /// </summary>
        private void _firstPosition(double[] h, Reading[] readings, Reading left, Reading? right)
        {
            _levels[0] = (float)left.LevelDb;
            if (right == null) return;

            _levels[1] = (float)right.LevelDb;
            _stereo = true;

            int _slot = _probe.SlotFrames;
            var (_lag, _match) = _correlate(h, left.Arrival, right.Arrival - _slot, _slot);

            double _drift = 0;
            if (readings.Length > 2)
            {
                var (_moved, _same) = _correlate(h, left.Arrival, readings[2].Arrival - 2 * _slot, 2 * _slot);
                _drift = _same > 0.7 ? _moved / 2.0 : 0;
                if (_same < 0.7 || Math.Abs(_drift) > _probe.SampleRate * 0.001)
                {
                    Log.Warning("[SmartMaster] The recording has a gap, no timing from it");
                    return;
                }
            }

            //Two different speakers, or one behind a plant. Says nothing about the wiring then
            if (Math.Abs(_match) < 0.5) return;

            double _ms = (_lag - _drift) * 1000.0 / _probe.SampleRate;
            _delays[_ms > 0 ? 0 : 1] = (float)Math.Abs(_ms);
            _inverted[1] = _match < 0;

            if (_match < 0)
                _warn("The two speakers are wired in opposite polarity - swap plus and minus on one of them");
            if (Math.Abs(_ms) > 1.0)
                _warn($"The {(_ms > 0 ? "right" : "left")} speaker arrives {Math.Abs(_ms):F1} ms late - the mic is not centred, or one speaker is further away");
        }

        /// <summary>
        /// Lines the direct sound at b + offset up with the one at a. Positive lag is later.
        /// </summary>
        /// <returns>The lag in frames and how alike the two are, negative when one is upside down.</returns>
        private (double lag, double match) _correlate(double[] h, int a, int b, int offset)
        {
            int _reach = _probe.SampleRate / 1000;
            int _length = _reach * 5;
            int _guess = b - a;

            double _dot(int from, int to)
            {
                double s = 0;
                for (int i = -_reach; i < _length; i++)
                    if (from + i >= 0 && to + i >= 0 && from + i < h.Length && to + i < h.Length) s += h[from + i] * h[to + i];
                return s;
            }

            var _values = new double[2 * _reach + 1];
            int _best = 0;
            for (int i = 0; i < _values.Length; i++)
            {
                _values[i] = _dot(a, a + offset + _guess + i - _reach);
                if (Math.Abs(_values[i]) > Math.Abs(_values[_best])) _best = i;
            }

            int _lag = _guess + _best - _reach;
            double _norm = Math.Sqrt(_dot(a, a) * _dot(a + offset + _lag, a + offset + _lag));

            double _fraction = 0;
            if (_best > 0 && _best < _values.Length - 1)
            {
                double _curve = _values[_best - 1] - 2 * _values[_best] + _values[_best + 1];
                if (Math.Abs(_curve) > 1e-30) _fraction = 0.5 * (_values[_best - 1] - _values[_best + 1]) / _curve;
            }

            return (_lag + _fraction, _norm > 0 ? _values[_best] / _norm : 0);
        }

        /// <summary>
        /// Every curve counts the same, however near its speaker was.
        /// </summary>
        private void _accumulate(Reading reading)
        {
            double _scale = Math.Pow(10.0, -reading.LevelDb / 10.0);
            for (int i = 0; i < GridPoints; i++)
            {
                _power[i] += reading.Power[i] * _scale;
                _noise[i] += reading.Noise[i] * _scale;
            }
            _curves++;
        }

        /// <summary>
        /// Turns everything heard so far into a config, on top of basis.
        /// </summary>
        public SmartMasterConfig BuildConfig(SmartMasterConfig basis)
        {
            var _measured = new double[GridPoints];
            var _snr = new double[GridPoints];
            for (int i = 0; i < GridPoints; i++)
            {
                _measured[i] = 10.0 * Math.Log10(_power[i] / _curves + 1e-20) - _onGrid(_options.MicResponse, _grid[i]);
                _snr[i] = 10.0 * Math.Log10((_power[i] + 1e-20) / (_noise[i] + 1e-20));
            }

            double _mid = _meanDb(_measured, MidFromHz, MidToHz);
            for (int i = 0; i < GridPoints; i++) _measured[i] -= _mid;

            _fitCorrection(_measured, _snr, basis);
            _matchLevels(basis);
            _judgeLowEnd(_measured, _snr, basis);

            var _results = new MeasurementResults
            {
                MeasurementDate = DateTime.Now,
                ChannelLevels = _levels,
                ChannelDelays = _delays,
                ChannelPolarity = _inverted,
                Warnings = _warnings.ToArray()
            };
            for (int b = 0; b < SmartMasterConfig.EqBands; b++)
                _results.FrequencyResponse[b] = -(float)_measured[_nearest(_bandHz(b))];

            basis.LastMeasurement = _results;
            return basis;
        }

        private void _fitCorrection(double[] measured, double[] snr, SmartMasterConfig config)
        {
            var _wanted = new double[GridPoints];
            var _weights = new double[GridPoints];
            double _strength = _positions > 1 ? 1.0 : SinglePositionStrength;

            for (int i = 0; i < GridPoints; i++)
            {
                double _target = _options.Target == MeasurementTarget.Flat ? 0.0 : _onGrid(_houseCurve, _grid[i]);
                _wanted[i] = (_target - measured[i]) * _strength;
            }

            int _low = 0, _high = GridPoints - 1;
            int _middle = _nearest(1000.0);
            while (_low < _middle && _outOfRange(_low)) _low++;
            while (_high > _middle && _outOfRange(_high)) _high--;

            bool _outOfRange(int i) => snr[i] < MinSnrDb || _wanted[i] > RollOffDb * _strength;

            double[] _broad = _runningMedian(_wanted, 6);
            int _masked = 0;
            for (int i = _low; i <= _high; i++)
            {
                //A null is two waves cancelling. Pushing more in cancels just the same, so only a wide dip gets filled
                if (_wanted[i] > 0) _wanted[i] = Math.Min(_wanted[i], Math.Max(0.0, _broad[i]));

                _wanted[i] = Math.Clamp(_wanted[i], -12.0, _grid[i] < 60.0 ? 3.0 : 6.0);
                _weights[i] = snr[i] < MinSnrDb ? 0.0 : 1.0;
                if (_weights[i] == 0) _masked++;
            }

            //Outside its range the speaker is left alone, but no band may spill into it either
            for (int i = 0; i < _low; i++) { _wanted[i] = 0; _weights[i] = 0.3; }
            for (int i = _high + 1; i < GridPoints; i++) { _wanted[i] = 0; _weights[i] = 0.3; }

            if (_masked > GridPoints / 4)
                _warn("The room is loud against the test signal, the correction leaves the drowned parts out - turn the system up or the noise down");

            var _fit = new ParametricFit(_grid, _wanted, _weights, _probe.SampleRate);
            config.ParametricEQ = _fit.Solve();
            Log.Info($"[SmartMaster] Correction over {_grid[_low]:F0}-{_grid[_high]:F0} Hz, {_fit.ErrorDb:F1} dB rms left over");
        }

        /// <summary>
        /// Turns the louder side down to the other one.
        /// </summary>
        private void _matchLevels(SmartMasterConfig config)
        {
            float _diff = _levels[0] - _levels[1];
            config.OutputGains[0] = 0f;
            config.OutputGains[1] = 0f;
            if (!_stereo || MathF.Abs(_diff) < MinTrimDb) return;

            if (MathF.Abs(_diff) > MaxTrimDb)
            {
                _warn($"The {(_diff > 0 ? "left" : "right")} side is {MathF.Abs(_diff):F1} dB louder - set it at the amp, over {MaxTrimDb:F0} dB is not trimmed here");
                return;
            }

            config.OutputGains[_diff > 0 ? 0 : 1] = -MathF.Abs(_diff);
        }

        /// <summary>
        /// 40-80Hz against the midrange, 20-31.5Hz against that. The synth only helps a box that
        /// does 60Hz but nothing under it: an octave down from a box that can't is wasted power.
        /// </summary>
        private void _judgeLowEnd(double[] measured, double[] snr, SmartMasterConfig config)
        {
            float _lowDb = -(float)_meanDb(measured, 40, 80);
            float _subDb = -(float)_meanDb(measured, 20, 31.5) - _lowDb;
            _levels[2] = _levels[0] - _lowDb;

            if (_meanDb(snr, 40, 80) < MinSnrDb)
            {
                _warn("Low end not judged: it drowns in the noise of the room");
                return;
            }

            Log.Info($"[SmartMaster] Low end: 40-80Hz {_lowDb:F1} dB under the midrange, 20-31.5Hz {_subDb:F1} dB under that");

            if (_lowDb > WeakLowDb) { _warn($"The low end sits {_lowDb:F0} dB under the midrange"); return; }
            if (_options.KeepCurrentSettings || _subDb <= SubDropDb) return;

            config.SubharmonicEnabled = true;
            config.SubharmonicMix = Math.Clamp(0.08f + (_subDb - SubDropDb) * 0.01f, 0.08f, 0.18f);
        }

        private void _warn(string text)
        {
            _warnings.Add(text);
            Log.Warning($"[SmartMaster] {text}");
        }

        /// <summary>
        /// Runs a per band curve through a point of the grid, straight lines over log frequency.
        /// </summary>
        private static double _onGrid(float[]? bands, double hz)
        {
            if (bands == null) return 0;

            double _at = Math.Clamp(Math.Log2(hz / 20.0) * 3.0, 0, bands.Length - 1);
            int i = Math.Min((int)_at, bands.Length - 2);
            return bands[i] + (bands[i + 1] - bands[i]) * (_at - i);
        }

        private static double _bandHz(int band) => 20.0 * Math.Pow(2.0, band / 3.0);

        private static int _nearest(double hz) => Math.Clamp((int)Math.Round(Math.Log2(hz / 20.0) * 12.0), 0, GridPoints - 1);

        private static double _groupDb(double[] power, double fromHz, double toHz)
        {
            int _from = _nearest(fromHz), _to = _nearest(toHz);
            double _sum = 0;
            for (int i = _from; i <= _to; i++) _sum += power[i];
            return 10.0 * Math.Log10(_sum / (_to - _from + 1) + 1e-20);
        }

        private static double _meanDb(double[] db, double fromHz, double toHz)
        {
            int _from = _nearest(fromHz), _to = _nearest(toHz);
            double _sum = 0;
            for (int i = _from; i <= _to; i++) _sum += db[i];
            return _sum / (_to - _from + 1);
        }

        /// <summary>
        /// Median over an octave. A mean gets dragged along by the deep narrow dip we want gone.
        /// </summary>
        private static double[] _runningMedian(double[] x, int reach)
        {
            var _out = new double[x.Length];
            for (int i = 0; i < x.Length; i++)
            {
                int _from = Math.Max(0, i - reach), _to = Math.Min(x.Length - 1, i + reach);
                double[] _around = x[_from..(_to + 1)];
                Array.Sort(_around);
                _out[i] = _around[_around.Length / 2];
            }
            return _out;
        }
    }
}
