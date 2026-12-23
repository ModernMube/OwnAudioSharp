using System;
using System.Threading;
using Logger;
using OwnaudioNET.Mixing;
using OwnaudioNET.Monitoring;
using OwnaudioNET.Sources;

namespace OwnaudioNET.Effects.SmartMaster
{
    /// <summary>
    /// Measurement mic. The capture hangs on the mixer as a muted InputSource and we read it
    /// through an effect tap, which sits ahead of the track gain - full level with nothing
    /// fed back into the speakers. The only reader of that tap, the measurement goes through here too.
    /// </summary>
    internal sealed class SmartMasterMicMonitor : IDisposable
    {
        private const int PollMilliseconds = 40;

        private readonly AudioMixer _mixer;
        private readonly object _lock = new object();

        private InputSource? _input;
        private EffectTap? _tap;
        private Timer? _timer;
        private float[] _pre = Array.Empty<float>();
        private float[] _post = Array.Empty<float>();
        private float _lastMicLevel = -100.0f;
        private float[]? _recording;
        private int _recorded;
        private bool _disposed;

        public SmartMasterMicMonitor(AudioMixer mixer)
        {
            _mixer = mixer;
        }

        /// <summary>
        /// Scales the capture before anything is measured, 1 is unity.
        /// </summary>
        public float Gain { get; set; } = 1.0f;

        /// <summary>
        /// Mic peak in dBFS from the last poll.
        /// </summary>
        public float LastMicLevel => _lastMicLevel;

        public bool IsRunning => _input != null;

        /// <summary>
        /// Hangs the capture on the mixer and starts polling. False when the engine came up
        /// without its input side.
        /// </summary>
        public bool Start()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SmartMasterMicMonitor));

            lock (_lock)
            {
                if (_input != null) return true;

                var _engine = OwnaudioNet.Engine;
                if (_engine == null || !_engine.Config.EnableInput)
                {
                    Log.Warning("[SmartMaster] Audio input is not enabled (AudioConfig.EnableInput), nothing to measure with");
                    return false;
                }

                var _source = new InputSource(_engine, 2048);
                _source.Volume = 0f;

                _mixer.AddSource(_source);
                _source.Play();

                //200ms of ring, a GC pause must not cost the measurement a window
                int _capacity = _mixer.Config.SampleRate / 5 * _mixer.Config.Channels;

                try
                {
                    _tap = _mixer.CreateEffectTap(_source.Id, _capacity);
                }
                catch (Exception ex)
                {
                    Log.Error("[SmartMaster] Could not tap the mic track", ex);
                    _mixer.RemoveSource(_source.Id);
                    _source.Dispose();
                    return false;
                }

                if (_pre.Length < _capacity)
                {
                    _pre = new float[_capacity];
                    _post = new float[_capacity];
                }

                _input = _source;
                _timer = new Timer(_ => _poll(), null, PollMilliseconds, PollMilliseconds);
            }

            Log.Info("[SmartMaster] Mic capture running");
            return true;
        }

        public void Stop()
        {
            _timer?.Dispose();
            _timer = null;

            lock (_lock)
            {
                var _source = _input;
                if (_source == null) return;

                _input = null;
                _tap?.Dispose();
                _tap = null;

                _mixer.RemoveSource(_source.Id);
                _source.Dispose();

                _lastMicLevel = -100.0f;
            }

            Log.Info("[SmartMaster] Mic capture stopped");
        }

        /// <summary>
        /// Keeps the next frames of the mic, summed to mono.
        /// </summary>
        public void BeginRecording(int frames)
        {
            var _buffer = new float[frames];
            lock (_lock)
            {
                _recorded = 0;
                _recording = _buffer;
            }
        }

        /// <summary>
        /// How much of the recording is in already.
        /// </summary>
        public int RecordedFrames => Volatile.Read(ref _recorded);

        /// <summary>
        /// Stops recording and hands over what there is, nothing if it wasn't running.
        /// </summary>
        public float[] EndRecording()
        {
            lock (_lock)
            {
                float[] _done = _recording ?? Array.Empty<float>();
                _recording = null;
                return _recorded < _done.Length ? _done.AsSpan(0, _recorded).ToArray() : _done;
            }
        }

        /// <summary>
        /// Drains the tap once. Timer thread, allocation free.
        /// </summary>
        private void _poll()
        {
            lock (_lock)
            {
                if (_tap == null) return;

                int _read;
                try { _read = _tap.Read(_pre, _post); }
                catch (Exception ex)
                {
                    //A ClearSources took the mic track away under us; a throw here would take the process down
                    Log.Warning($"[SmartMaster] Mic tap went away, capture stops: {ex.Message}");
                    _tap = null;
                    return;
                }

                if (_read <= 0) return;

                float _gain = Gain;
                float _peak = 0f;

                for (int i = 0; i < _read; i++)
                {
                    float _v = _pre[i] * _gain;
                    _pre[i] = _v;

                    float _abs = Math.Abs(_v);
                    if (_abs > _peak) _peak = _abs;
                }

                _lastMicLevel = _peak > 0.00001f ? MathF.Max(20f * MathF.Log10(_peak), -100f) : -100f;
                _record(_read, Math.Max(1, _tap.Channels));
            }
        }

        private void _record(int samples, int channels)
        {
            if (_recording == null) return;

            int _at = _recorded;
            for (int i = 0; i + channels <= samples && _at < _recording.Length; i += channels)
            {
                float _sum = 0f;
                for (int c = 0; c < channels; c++) _sum += _pre[i + c];
                _recording[_at++] = _sum / channels;
            }

            Volatile.Write(ref _recorded, _at);
        }

        public void Dispose()
        {
            if (_disposed) return;

            Stop();
            _disposed = true;
        }
    }
}
