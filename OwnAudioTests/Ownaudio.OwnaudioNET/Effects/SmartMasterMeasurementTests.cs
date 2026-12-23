using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Ownaudio.Core;
using OwnaudioNET.Dsp;
using OwnaudioNET.Effects;
using OwnaudioNET.Effects.SmartMaster;
using OwnaudioNET.Effects.SmartMaster.Components;
using OwnaudioNET.Engine;
using OwnaudioNET.Mixing;
using Xunit;
using Xunit.Abstractions;
using AudioEngineFactory = OwnaudioNET.Engine.AudioEngineFactory;

namespace Ownaudio.Test.OwnaudioNET.Effects
{
    /// <summary>
    /// The room measurement without a room: made up speakers through the analysis, and the mixer
    /// wiring the measurement plays and records through.
    /// </summary>
    [Collection("RustNativeChain")]
    public sealed class SmartMasterMeasurementTests : IDisposable
    {
        private const int SampleRate = 48000;
        private const int Channels = 2;
        private const int BufferFrames = 512;

        private readonly bool? _priorOverride;
        private readonly IAudioEngine _engine;
        private readonly ITestOutputHelper _output;

        public SmartMasterMeasurementTests(ITestOutputHelper output)
        {
            _output = output;
            _priorOverride = RustNativeChain.Override;
            RustNativeChain.Override = true;

            _engine = AudioEngineFactory.CreateMockEngine(
                new AudioConfig { SampleRate = SampleRate, Channels = Channels, BufferSize = BufferFrames });
        }

        public void Dispose()
        {
            RustNativeChain.Override = _priorOverride;
            _engine.Dispose();
        }

        [Fact]
        public void FlatSystem_NeedsNoCorrection()
        {
            var options = new MeasurementOptions { Target = MeasurementTarget.Flat };
            var config = _measure(options, new Speaker(), new Speaker());

            config.LastMeasurement!.Warnings.Should().BeEmpty();
            config.LastMeasurement.FrequencyResponse.Take(29).Should().OnlyContain(v => MathF.Abs(v) < 0.5f);
            config.ParametricEQ.Should().OnlyContain(b => MathF.Abs(b.GainDb) < 0.5f);
            config.OutputGains.Should().OnlyContain(g => g == 0f);
        }

        [Fact]
        public void CrookedSystem_ComesOutOnTarget()
        {
            var options = new MeasurementOptions { Target = MeasurementTarget.Flat, Positions = 3, MoveMicrophone = (_, _) => Task.CompletedTask };
            var speaker = new Speaker
            {
                Shape = { (63, 3.0, 8.0), (180, 1.5, -4.0), (900, 1.0, 3.0), (3500, 1.4, -4.0), (9000, 0.8, 4.0) }
            };

            var config = _measure(options, speaker, speaker);

            double before = 0, after = 0;
            int points = 0;
            for (double hz = 35; hz < 14000; hz *= 1.12, points++)
            {
                double _room = speaker.ShapeDb(hz);
                double _eq = config.ParametricEQ.Sum(b => GraphicEq.BellDb(b.Frequency, b.Q, b.GainDb, hz, SampleRate));
                before += _room * _room;
                after += (_room + _eq) * (_room + _eq);
            }

            Math.Sqrt(before / points).Should().BeGreaterThan(2.4);
            Math.Sqrt(after / points).Should().BeLessThan(0.8, "the correction has to undo the system");
        }

        /// <summary>
        /// Every spot in a live room hears its own reflections. The average has to find the system
        /// under them, one spot alone may be further off.
        /// </summary>
        [Fact]
        public void ReverberantRoom_FourPositionsFindTheSystem()
        {
            var speaker = new Speaker { Shape = { (70, 1.5, 6.0), (400, 1.0, -4.0), (3000, 1.0, 4.0) }, Reverb = 0.02 };

            double _left(int positions)
            {
                var options = new MeasurementOptions { Target = MeasurementTarget.Flat, Positions = positions, MoveMicrophone = (_, _) => Task.CompletedTask };
                var config = _measure(options, speaker, speaker);

                var _rest = new List<double>();
                for (double hz = 40; hz < 14000; hz *= 1.12)
                    _rest.Add(speaker.ShapeDb(hz) + config.ParametricEQ.Sum(b => GraphicEq.BellDb(b.Frequency, b.Q, b.GainDb, hz, SampleRate)));

                double _mean = _rest.Average();
                return Math.Sqrt(_rest.Average(r => (r - _mean) * (r - _mean)));
            }

            double _one = _left(1), _four = _left(4);
            _output.WriteLine($"left over: {_one:F2} dB from one position, {_four:F2} dB from four");

            _four.Should().BeLessThan(1.2);
            _four.Should().BeLessThan(_one);
        }

        [Fact]
        public void NarrowNull_IsNotFilled()
        {
            var options = new MeasurementOptions { Target = MeasurementTarget.Flat };
            var speaker = new Speaker { Shape = { (110, 8.0, -18.0) } };

            var config = _measure(options, speaker, speaker);

            double _eq = config.ParametricEQ.Sum(b => GraphicEq.BellDb(b.Frequency, b.Q, b.GainDb, 110, SampleRate));
            _eq.Should().BeLessThan(2.5, "a null only eats the headroom");
        }

        [Fact]
        public void SmallSpeaker_IsNotPushedBelowItsRange()
        {
            var speaker = new Speaker { HighPassHz = 120 };
            var config = _measure(new MeasurementOptions(), speaker, speaker);

            double _eq = config.ParametricEQ.Sum(b => GraphicEq.BellDb(b.Frequency, b.Q, b.GainDb, 35, SampleRate));
            Math.Abs(_eq).Should().BeLessThan(1.5);
            config.SubharmonicEnabled.Should().BeFalse();
            config.LastMeasurement!.Warnings.Should().Contain(w => w.Contains("low end"));
        }

        [Fact]
        public void LouderSide_IsTurnedDown()
        {
            var config = _measure(new MeasurementOptions(), new Speaker { GainDb = 2.0 }, new Speaker());

            config.OutputGains[0].Should().BeApproximately(-2f, 0.2f);
            config.OutputGains[1].Should().Be(0f);
        }

        [Fact]
        public void BigLevelDifference_IsReportedNotTrimmed()
        {
            var config = _measure(new MeasurementOptions(), new Speaker(), new Speaker { GainDb = -7.0 });

            config.OutputGains.Should().OnlyContain(g => g == 0f);
            config.LastMeasurement!.Warnings.Should().ContainSingle(w => w.Contains("left side is 7"));
        }

        [Fact]
        public void SwappedCableAndDistance_AreFound()
        {
            var config = _measure(new MeasurementOptions(), new Speaker(), new Speaker { GainDb = -1.0, Inverted = true, ExtraFrames = 96 });
            var result = config.LastMeasurement!;

            result.ChannelPolarity[1].Should().BeTrue();
            result.ChannelDelays[0].Should().BeApproximately(2f, 0.05f);
            result.Warnings.Should().Contain(w => w.Contains("polarity")).And.Contain(w => w.Contains("right speaker arrives"));
        }

        [Fact]
        public void ClockDrift_DoesNotLookLikeDistance()
        {
            var config = _measure(new MeasurementOptions(), new Speaker(), new Speaker(), driftPpm: 80);
            config.LastMeasurement!.ChannelDelays.Should().OnlyContain(d => d < 0.05f);
        }

        [Fact]
        public void DeadChannel_StopsTheMeasurement()
        {
            Action act = () => _measure(new MeasurementOptions(), new Speaker { GainDb = -60 }, new Speaker());
            act.Should().Throw<InvalidOperationException>().WithMessage("Left channel error*");
        }

        [Fact]
        public void Silence_StopsTheMeasurement()
        {
            Action act = () => _measure(new MeasurementOptions(), new Speaker { GainDb = -140 }, new Speaker { GainDb = -140 });
            act.Should().Throw<InvalidOperationException>().WithMessage("Neither channel*");
        }

        [Fact]
        public void KeepCurrentSettings_OnlyTouchesTheCorrection()
        {
            var probe = new SweepProbe(SampleRate);
            var analysis = new RoomAnalysis(probe, new MeasurementOptions { KeepCurrentSettings = true });
            analysis.AddPosition(_record(probe, new[] { 0, 1, 0 }, new Speaker(), new Speaker(), 0), new[] { 0, 1, 0 });

            var club = SmartMasterPresetFactory.CreatePreset(SpeakerType.Club);
            var config = analysis.BuildConfig(club);

            config.GraphicEQGains[3].Should().Be(4.4f);
            config.OutputGains[2].Should().Be(1.5f);
            config.CrossoverEnabled.Should().BeTrue();
        }

        [Fact]
        public async Task SeveralPositions_NeedSomeoneToMoveTheMic()
        {
            using var effect = new SmartMasterEffect();
            effect.Initialize(new AudioConfig { SampleRate = SampleRate, Channels = Channels, BufferSize = BufferFrames });

            Func<Task> act = () => effect.StartMeasurementAsync(new MeasurementOptions { Positions = 3 });
            await act.Should().ThrowAsync<ArgumentException>();
        }

        [Fact]
        public async Task Measurement_OffTheBus_FailsWithAReason()
        {
            using var effect = new SmartMasterEffect();
            effect.Initialize(new AudioConfig { SampleRate = SampleRate, Channels = Channels, BufferSize = BufferFrames });

            await effect.StartMeasurementAsync();

            effect.GetMeasurementStatus().ErrorMessage.Should().Contain("AddMasterEffect");
            effect.Enabled.Should().BeTrue("the bypass during the measurement is undone");
        }

        [Fact]
        public async Task Measurement_StoppedMixer_FailsWithoutTouchingTheConfig()
        {
            using var mixer = new AudioMixer(_engine, BufferFrames);
            var effect = new SmartMasterEffect();
            mixer.AddMasterEffect(effect);

            effect.GetConfiguration().GraphicEQGains[5] = 3.5f;

            await effect.StartMeasurementAsync();

            effect.GetMeasurementStatus().ErrorMessage.Should().Contain("not running");
            effect.GetConfiguration().GraphicEQGains[5].Should().Be(3.5f, "a failed measurement leaves the live settings alone");
        }

        [Fact]
        public async Task Measurement_AfterRemoveMasterEffect_ForgetsTheMixer()
        {
            using var mixer = new AudioMixer(_engine, BufferFrames);
            using var effect = new SmartMasterEffect();
            mixer.AddMasterEffect(effect);
            mixer.RemoveMasterEffect(effect);

            await effect.StartMeasurementAsync();

            effect.GetMeasurementStatus().ErrorMessage.Should().Contain("AddMasterEffect");
        }

        /// <summary>
        /// A made up speaker in a made up room.
        /// </summary>
        private sealed class Speaker
        {
            public double GainDb { get; set; }
            public bool Inverted { get; set; }
            public int ExtraFrames { get; set; }
            public float HighPassHz { get; set; }

            /// <summary>
            /// Level of a 0.4 s noise tail, a different one every time it plays.
            /// </summary>
            public double Reverb { get; set; }

            private readonly Random _room = new Random(11);
            public List<(double Hz, double Q, double Db)> Shape { get; } = new List<(double, double, double)>();

            public double ShapeDb(double hz) => Shape.Sum(s => GraphicEq.BellDb(s.Hz, s.Q, s.Db, hz, SampleRate));

            public float[] Play(float[] x)
            {
                var y = (float[])x.Clone();
                foreach (var (hz, q, db) in Shape) _biquad(y, hz, q, db);
                if (HighPassHz > 0) _highPass(y, HighPassHz);

                if (Reverb > 0) y = _reverberate(y);

                double _gain = Math.Pow(10, GainDb / 20) * (Inverted ? -1 : 1);
                var _out = new float[x.Length];
                for (int i = ExtraFrames; i < x.Length; i++) _out[i] = (float)(y[i - ExtraFrames] * _gain);
                return _out;
            }

            private static void _biquad(float[] x, double hz, double q, double db)
            {
                double a = Math.Pow(10, db / 40), w = 2 * Math.PI * hz / SampleRate, al = Math.Sin(w) / (2 * q), c = Math.Cos(w);
                _run(x, 1 + al * a, -2 * c, 1 - al * a, 1 + al / a, -2 * c, 1 - al / a);
            }

            private float[] _reverberate(float[] x)
            {
                int _size = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)(x.Length + SampleRate));
                var _x = new System.Numerics.Complex[_size];
                var _h = new System.Numerics.Complex[_size];

                for (int i = 0; i < x.Length; i++) _x[i] = x[i];
                _h[0] = 1;
                for (int i = 200; i < SampleRate; i++)
                    _h[i] = (_room.NextDouble() * 2 - 1) * Reverb * Math.Exp(-6.9 * i / (0.4 * SampleRate));

                OwnAudioFft.Forward(_x);
                OwnAudioFft.Forward(_h);
                for (int i = 0; i < _size; i++) _x[i] *= _h[i];
                OwnAudioFft.Inverse(_x);

                var _out = new float[x.Length];
                for (int i = 0; i < _out.Length; i++) _out[i] = (float)(_x[i].Real / _size);
                return _out;
            }

            private static void _highPass(float[] x, double hz)
            {
                foreach (double q in new[] { 0.541196, 1.306563 })
                {
                    double w = 2 * Math.PI * hz / SampleRate, al = Math.Sin(w) / (2 * q), c = Math.Cos(w);
                    _run(x, (1 + c) / 2, -(1 + c), (1 + c) / 2, 1 + al, -2 * c, 1 - al);
                }
            }

            private static void _run(float[] x, double b0, double b1, double b2, double a0, double a1, double a2)
            {
                double z1 = 0, z2 = 0;
                for (int i = 0; i < x.Length; i++)
                {
                    double y = (b0 * x[i] + z1) / a0;
                    z1 = b1 * x[i] - a1 * y + z2;
                    z2 = b2 * x[i] - a2 * y;
                    x[i] = (float)y;
                }
            }
        }

        private static SmartMasterConfig _measure(MeasurementOptions options, Speaker left, Speaker right, double driftPpm = 0)
        {
            var probe = new SweepProbe(SampleRate);
            var analysis = new RoomAnalysis(probe, options);

            for (int p = 0; p < options.Positions; p++)
            {
                int[] slots = p == 0 ? new[] { 0, 1, 0 } : new[] { 0, 1 };
                analysis.AddPosition(_record(probe, slots, left, right, driftPpm), slots);
            }

            return analysis.BuildConfig(new SmartMasterConfig());
        }

        /// <summary>
        /// What the mic would have picked up: both speakers, 0.31 s of latency and some hiss.
        /// </summary>
        private static float[] _record(SweepProbe probe, int[] slots, Speaker left, Speaker right, double driftPpm)
        {
            int _frames = probe.SlotFrames * slots.Length + 2 * SampleRate;
            var _stereo = new float[_frames * Channels];
            probe.Render(_stereo, Channels, 0, slots);

            var l = left.Play(Enumerable.Range(0, _frames).Select(i => _stereo[i * 2]).ToArray());
            var r = right.Play(Enumerable.Range(0, _frames).Select(i => _stereo[i * 2 + 1]).ToArray());

            var _random = new Random(5);
            var _mic = new float[_frames];
            for (int i = 0; i < _frames; i++)
            {
                double _at = i * (1.0 + driftPpm * 1e-6) - 0.31 * SampleRate;
                int k = (int)Math.Floor(_at);
                if (k >= 0 && k + 1 < _frames)
                {
                    double t = _at - k;
                    _mic[i] = (float)((l[k] + r[k]) * (1 - t) + (l[k + 1] + r[k + 1]) * t);
                }
                _mic[i] += (float)((_random.NextDouble() * 2 - 1) * 3e-4);
            }

            return _mic;
        }
    }
}
