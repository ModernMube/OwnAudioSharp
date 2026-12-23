using System;
using System.Numerics;
using OwnaudioNET.Dsp;

namespace OwnaudioNET.Effects.SmartMaster.Components
{
    /// <summary>
    /// Logarithmic sweep and its deconvolution: plays one sweep per slot and turns the recording
    /// into the impulse responses of the speakers in the room. Distortion ends up ahead of each
    /// response and noise gets spread out, neither lands in the measurement.
    /// </summary>
    internal sealed class SweepProbe
    {
        private const double StartHz = 15.0;
        private const double SweepSeconds = 2.7;

        /// <summary>
        /// Silence behind each sweep, the room has to ring out before the next one.
        /// </summary>
        private const double GapSeconds = 1.0;

        private const float Level = 0.2f;

        private readonly float[] _sweep;
        private readonly double _topHz;

        public SweepProbe(int sampleRate)
        {
            SampleRate = sampleRate;
            _topHz = Math.Min(22000.0, sampleRate * 0.46);

            _sweep = new float[(int)(sampleRate * SweepSeconds)];
            SlotFrames = _sweep.Length + (int)(sampleRate * GapSeconds);

            double _rate = Math.Log(_topHz / StartHz);
            double _k = 2.0 * Math.PI * StartHz * SweepSeconds / _rate;
            int _fadeIn = sampleRate / 20, _fadeOut = sampleRate / 200;

            for (int i = 0; i < _sweep.Length; i++)
            {
                double _v = Math.Sin(_k * (Math.Exp(i / (double)_sweep.Length * _rate) - 1.0));
                if (i < _fadeIn) _v *= 0.5 - 0.5 * Math.Cos(Math.PI * i / _fadeIn);
                int _left = _sweep.Length - 1 - i;
                if (_left < _fadeOut) _v *= 0.5 - 0.5 * Math.Cos(Math.PI * _left / _fadeOut);
                _sweep[i] = (float)(_v * Level);
            }
        }

        public int SampleRate { get; }

        /// <summary>
        /// Frames from the start of one sweep to the next.
        /// </summary>
        public int SlotFrames { get; }

        /// <summary>
        /// Fills a block of the test signal. slots says which channel each sweep goes to.
        /// </summary>
        public void Render(Span<float> buffer, int channels, long frame, int[] slots)
        {
            buffer.Clear();

            for (int i = 0; i + channels <= buffer.Length; i += channels, frame++)
            {
                long _slot = frame / SlotFrames;
                if (_slot >= slots.Length) return;

                int _at = (int)(frame % SlotFrames);
                if (_at < _sweep.Length) buffer[i + slots[_slot]] = _sweep[_at];
            }
        }

        /// <summary>
        /// Impulse response of the whole recording. Slot k's response sits k * SlotFrames after
        /// the first one, wherever the output and input latency put that.
        /// </summary>
        public double[] Deconvolve(ReadOnlySpan<float> recording)
        {
            int _size = (int)BitOperations.RoundUpToPowerOf2((uint)(recording.Length + _sweep.Length));
            var _x = new Complex[_size];
            var _y = new Complex[_size];

            for (int i = 0; i < _sweep.Length; i++) _x[i] = _sweep[i];
            for (int i = 0; i < recording.Length; i++) _y[i] = recording[i];

            OwnAudioFft.Forward(_x);
            OwnAudioFft.Forward(_y);

            double _peak = 0;
            foreach (Complex c in _x) _peak = Math.Max(_peak, c.Real * c.Real + c.Imaginary * c.Imaginary);
            double _floor = _peak * 1e-7;

            for (int i = 0; i < _size; i++)
            {
                double _hz = Math.Min(i, _size - i) * (double)SampleRate / _size;
                if (_hz < StartHz || _hz > _topHz) { _y[i] = Complex.Zero; continue; }

                Complex c = _x[i];
                _y[i] = _y[i] * Complex.Conjugate(c) / (c.Real * c.Real + c.Imaginary * c.Imaginary + _floor);
            }

            OwnAudioFft.Inverse(_y);

            //The FFT leaves the scaling to us
            var _h = new double[_size];
            for (int i = 0; i < _size; i++) _h[i] = _y[i].Real / _size;
            return _h;
        }
    }
}
