using Ownaudio.Core;
using OwnaudioNET.Core;
using OwnaudioNET.Effects.SmartMaster.Components;
using OwnaudioNET.Mixing;
using OwnaudioNET.Sources;
using Logger;

namespace OwnaudioNET.Effects.SmartMaster
{
    /// <summary>
    /// Runs the room measurement: sweeps out through the mixer, mic back in through the monitor,
    /// one position after the other. The maths is RoomAnalysis.
    /// </summary>
    internal sealed class SmartMasterMeasurementService
    {
        /// <summary>
        /// Recorded on top of the sweeps, has to cover the latency of the whole round trip.
        /// </summary>
        private const double ExtraSeconds = 2.0;

        /// <summary>
        /// How far behind the clock the mic may fall before we call it dead.
        /// </summary>
        private const double MicTimeoutSeconds = 4.0;

        private const float ClipLevel = 0.985f;

        private readonly AudioConfig _config;
        private readonly string _presetsDirectory;

        /// <param name="config">The mixer's config, the sweep runs at its rate and width.</param>
        /// <param name="presetsDirectory"></param>
        public SmartMasterMeasurementService(AudioConfig config, string presetsDirectory)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _presetsDirectory = presetsDirectory ?? throw new ArgumentNullException(nameof(presetsDirectory));
        }

        /// <summary>
        /// The whole run, mic has to be recording already. current is what KeepCurrentSettings
        /// builds on. Nothing gets applied, the result is saved as 'measured' and handed back.
        /// </summary>
        public async Task<SmartMasterConfig> PerformMeasurementAsync(
            AudioMixer mixer,
            SmartMasterMicMonitor mic,
            MeasurementOptions options,
            SmartMasterConfig current,
            Action<MeasurementStatusInfo> statusCallback,
            CancellationToken cancellationToken)
        {
            var status = new MeasurementStatusInfo();
            UpdateStatus(status, statusCallback, MeasurementStatus.Initializing, 0.0f, "Initializing measurement...");

            var probe = new SweepProbe(_config.SampleRate);
            var analysis = new RoomAnalysis(probe, options);

            for (int p = 0; p < options.Positions; p++)
            {
                string _where = options.Positions > 1 ? $"Position {p + 1} of {options.Positions}: " : "";
                float _from = 0.02f + 0.9f * p / options.Positions;
                float _share = 0.9f / options.Positions;

                if (p > 0)
                {
                    UpdateStatus(status, statusCallback, MeasurementStatus.Initializing, _from, _where + "move the microphone");
                    await options.MoveMicrophone!(p + 1, cancellationToken);
                }

                int[] _slots = _config.Channels < 2 ? new[] { 0 } : p == 0 ? new[] { 0, 1, 0 } : new[] { 0, 1 };

                float[] _recording = await _playAndRecordAsync(mixer, mic, probe, _slots, cancellationToken, (slot, ratio) =>
                {
                    MeasurementStatus _step = slot == 0 ? MeasurementStatus.CheckingLeftChannel
                        : slot == 1 ? MeasurementStatus.CheckingRightChannel : MeasurementStatus.AnalyzingSpectrum;
                    string _what = slot == 0 ? "left speaker" : slot == 1 ? "right speaker" : "timing check";
                    UpdateStatus(status, statusCallback, _step, _from + _share * ratio, _where + _what);
                });

                if (_recording.Any(v => MathF.Abs(v) > ClipLevel))
                    throw new InvalidOperationException("The mic input clips - turn its gain or the system down and measure again.");

                await Task.Run(() => analysis.AddPosition(_recording, _slots), cancellationToken);
            }

            UpdateStatus(status, statusCallback, MeasurementStatus.CalculatingCorrection, 0.95f, "Calculating correction...");

            SmartMasterConfig _basis = options.KeepCurrentSettings ? _copyOf(current) : new SmartMasterConfig();
            SmartMasterConfig _result = await Task.Run(() => analysis.BuildConfig(_basis), cancellationToken);

            string _path = Path.Combine(_presetsDirectory, "measured.smartmaster.json");
            File.WriteAllText(_path, _toJson(_result));

            string[] _warnings = _result.LastMeasurement!.Warnings;
            status.Warnings = _warnings;
            UpdateStatus(status, statusCallback, MeasurementStatus.Completed, 1.0f,
                $"Measurement completed{(_warnings.Length > 0 ? $" with {_warnings.Length} warning(s)" : "")}. Results saved to 'measured' preset (not applied).");

            return _result;
        }

        /// <summary>
        /// Starts the recording, then the sweeps, and waits until all of them are in.
        /// </summary>
        private async Task<float[]> _playAndRecordAsync(AudioMixer mixer, SmartMasterMicMonitor mic, SweepProbe probe,
            int[] slots, CancellationToken token, Action<int, float> onProgress)
        {
            int _frames = probe.SlotFrames * slots.Length + (int)(ExtraSeconds * probe.SampleRate);

            var _source = new StreamingSource(
                (buffer, count, frame) => probe.Render(buffer, _config.Channels, frame, slots),
                new AudioConfig
                {
                    SampleRate = _config.SampleRate,
                    Channels = _config.Channels,
                    BufferSize = _config.BufferSize
                });

            try
            {
                mic.BeginRecording(_frames);
                mixer.AddSource(_source);
                if (_source.State != AudioState.Playing) _source.Play();

                var _clock = System.Diagnostics.Stopwatch.StartNew();
                int _lastSlot = -1;

                while (mic.RecordedFrames < _frames)
                {
                    await Task.Delay(50, token);

                    if (_clock.Elapsed.TotalSeconds > (double)_frames / probe.SampleRate + MicTimeoutSeconds)
                        throw new InvalidOperationException("The mic stopped delivering audio - check the input device.");

                    int _slot = Math.Min(mic.RecordedFrames / probe.SlotFrames, slots.Length - 1);
                    if (_slot == _lastSlot) continue;

                    _lastSlot = _slot;
                    onProgress(_slot, (float)_slot / slots.Length);
                }

                return mic.EndRecording();
            }
            finally
            {
                mic.EndRecording();
                mixer.RemoveSource(_source.Id);
                _source.Dispose();
            }
        }

        private static string _toJson(SmartMasterConfig config)
            => System.Text.Json.JsonSerializer.Serialize(config, SmartMasterRustNextJsonContext.Default.SmartMasterConfig);

        private static SmartMasterConfig _copyOf(SmartMasterConfig config)
            => System.Text.Json.JsonSerializer.Deserialize(_toJson(config), SmartMasterRustNextJsonContext.Default.SmartMasterConfig)!;

        private static void UpdateStatus(MeasurementStatusInfo status, Action<MeasurementStatusInfo> callback,
            MeasurementStatus newStatus, float progress, string step)
        {
            status.Status = newStatus;
            status.Progress = progress;
            status.CurrentStep = step;

            callback?.Invoke(status);
            Log.Info($"[SmartMaster] {step} ({progress * 100:F0}%)");
        }
    }
}
