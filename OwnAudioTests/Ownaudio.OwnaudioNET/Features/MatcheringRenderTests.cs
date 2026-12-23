using System;
using FluentAssertions;
using Ownaudio.Safe.Effects;
using OwnaudioNET.Effects;
using OwnaudioNET.Features.Matchering;
using Xunit;

namespace Ownaudio.Test.OwnaudioNET.Features
{
    /// <summary>
    /// The rendered match, measured on what comes out: tone, width, level, peaks and alignment.
    /// </summary>
    public class MatcheringRenderTests
    {
        private const int Rate = 48000;

        private static readonly float[] _centres = {
            20f, 25f, 31.5f, 40f, 50f, 63f, 80f, 100f, 125f, 160f,
            200f, 250f, 315f, 400f, 500f, 630f, 800f, 1000f, 1250f, 1600f,
            2000f, 2500f, 3150f, 4000f, 5000f, 6300f, 8000f, 10000f, 12500f, 16000f
        };

        /// <summary>
        /// Pinkish stereo noise with a beat in it. side sets the width, dull closes the top.
        /// </summary>
        private static float[] _music(int seed, float side, float dull, float hit, float level = 0.2f, int seconds = 13)
        {
            var rng = new Random(seed);
            float[] x = new float[Rate * seconds * 2];
            float m1 = 0, m2 = 0, s1 = 0;

            float noise() => (float)(rng.NextDouble() * 2.0 - 1.0);

            for (int f = 0; f < x.Length / 2; f++)
            {
                float white = noise();
                m1 += 0.02f * (white - m1);
                m2 += dull * (white - m2);
                s1 += 0.3f * (noise() - s1);

                float env = f % (Rate / 2) < Rate / 50 ? hit : 1f;
                float mid = (m1 * 4f + m2) * env * level;
                float sd = s1 * side * level;

                x[f * 2] = mid + sd;
                x[f * 2 + 1] = mid - sd;
            }

            return x;
        }

        private static float _db(float v) => 20f * MathF.Log10(Math.Max(v, 1e-10f));

        /// <summary>
        /// Tone difference of two spectra with the level taken out, RMS over 100 Hz - 10 kHz.
        /// </summary>
        private static double _toneGap(AudioSpectrum a, AudioSpectrum b)
        {
            double sum = 0, sq = 0;
            for (int i = 7; i <= 27; i++)
            {
                double d = _db(a.FrequencyBands[i]) - _db(b.FrequencyBands[i]);
                sum += d;
                sq += d * d;
            }

            return Math.Sqrt(Math.Max(0, sq / 21 - sum / 21 * (sum / 21)));
        }

        private static float[] _flat(float db)
        {
            float[] a = new float[30];
            Array.Fill(a, db);
            return a;
        }

        [Fact]
        public void Filter_PlaysTheCurveWithoutMovingTheSignal()
        {
            float[] curve = new float[30];
            for (int i = 0; i < 30; i++) curve[i] = 6f * MathF.Sin(i * 0.4f);

            var filter = new MasteringFilter(Rate, _centres, curve, curve);

            foreach (int band in new[] { 7, 12, 17, 22, 27 })
            {
                float[] tone = new float[Rate * 2];
                for (int f = 0; f < Rate; f++)
                    tone[f * 2] = tone[f * 2 + 1] = 0.25f * MathF.Sin(2f * MathF.PI * _centres[band] * f / Rate);

                float[] y = new float[tone.Length];
                filter.Process(tone, y, 2, null);

                double xy = 0, xx = 0, yy = 0;
                for (int i = Rate / 2; i < Rate; i++) { xy += tone[i] * (double)y[i]; xx += tone[i] * (double)tone[i]; yy += y[i] * (double)y[i]; }

                (10 * Math.Log10(yy / xx)).Should().BeApproximately(curve[band], 0.3, $"that is the curve at {_centres[band]} Hz");
                (xy / Math.Sqrt(xx * yy)).Should().BeGreaterThan(0.9999, "a zero phase filter leaves the tone where it was");
            }
        }

        /// <summary>
        /// Four bands through compressors that do nothing: the split has to add back up, and their
        /// look-ahead has to be gone.
        /// </summary>
        [Fact]
        public void Bands_AddBackUpToTheInput()
        {
            float[] x = _music(1, 0.5f, 0.5f, 3f, seconds: 2);
            float[] y = new float[x.Length];

            var idle = new OwnCompressorSettings { ThresholdDb = 0f, Ratio = 1f, RangeDb = 0f, LookaheadMs = 2f };
            var compressors = new StandaloneEffect[MasteringFilter.Bands];
            for (int b = 0; b < compressors.Length; b++) compressors[b] = NativeMastering.OwnCompressor(Rate, 2, idle);

            new MasteringFilter(Rate, _centres, _flat(0f), _flat(0f)).Process(x, y, 2, compressors);
            foreach (var c in compressors) c.Dispose();

            float worst = 0f;
            for (int i = 0; i < x.Length; i++) worst = Math.Max(worst, Math.Abs(x[i] - y[i]));

            _db(worst).Should().BeLessThan(-80f);
        }

        [Fact]
        public void Filter_KeepsMidAndSideApart()
        {
            float[] x = new float[Rate * 2];
            for (int f = 0; f < Rate; f++)
            {
                x[f * 2] = 0.25f * MathF.Sin(2f * MathF.PI * 1000f * f / Rate);
                x[f * 2 + 1] = -x[f * 2];
            }

            float[] y = new float[x.Length];
            new MasteringFilter(Rate, _centres, _flat(-6f), _flat(3f)).Process(x, y, 2, null);

            int at = Rate / 2 * 2 + 24;
            (y[at] / x[at]).Should().BeApproximately(MathF.Pow(10f, 3f / 20f), 0.01f, "a pure side signal only sees the side curve");
            y[at + 1].Should().BeApproximately(-y[at], 1e-5f);
        }

        [Fact]
        public void Shaver_TakesThePeakAndLeavesTheRest()
        {
            float[] x = new float[Rate];
            for (int i = 0; i < x.Length; i++) x[i] = (i is > 20000 and < 21000 ? 1f : 0.3f) * MathF.Sin(2f * MathF.PI * 440f * i / Rate);

            float[] y = (float[])x.Clone();
            PeakShaver.Process(y, 1, 1f, 0.8f);

            PeakShaver.TruePeak(y, 1).Should().BeInRange(0.76f, 0.83f);
            for (int i = 0; i < 19000; i++) y[i].Should().Be(x[i], "nothing under the knee may change");
        }

        [Fact]
        public void Match_LandsOnToneWidthLevelAndCeiling()
        {
            var analyzer = new AudioAnalyzer();
            float[] source = _music(2, 0.25f, 0.15f, 5f, 0.1f);
            float[] reference = _music(3, 0.45f, 0.5f, 2f, 0.3f);

            AudioSpectrum target = analyzer.AnalyzeAudioBuffer(reference, Rate, 2);
            AudioSpectrum before = analyzer.AnalyzeAudioBuffer(source, Rate, 2);
            float[] master = analyzer.RenderMatch(source, Rate, 2, target, null, new MatchOptions { EqAmount = 1f, Smooth = false });
            AudioSpectrum after = analyzer.AnalyzeAudioBuffer(master, Rate, 2);

            _toneGap(before, target).Should().BeGreaterThan(2.0, "otherwise there is nothing to match");
            _toneGap(after, target).Should().BeLessThan(1.0);

            LoudnessInfo want = target.LoudnessStats!, had = before.LoudnessStats!, got = after.LoudnessStats!;
            float ceiling = Math.Clamp(want.TruePeakDbtp, -3f, -1f);
            got.IntegratedLufs.Should().BeApproximately(Math.Min(want.IntegratedLufs, ceiling - want.PeakToLoudnessDb), 0.3f);

            Math.Abs(got.SideToMidDb - want.SideToMidDb).Should().BeLessThan(Math.Abs(had.SideToMidDb - want.SideToMidDb) * 0.6f);
            _db(PeakShaver.TruePeak(master, 2)).Should().BeLessThan(ceiling + 0.05f);
        }

        /// <summary>
        /// A reference that peaks over our ceiling is matched in density. Chasing its level under a
        /// lower ceiling squashed the song harder than the reference itself.
        /// </summary>
        [Fact]
        public void Match_IsNoDenserThanAHotReference()
        {
            var analyzer = new AudioAnalyzer();
            float[] reference = _music(10, 0.3f, 0.4f, 2f, 0.3f);
            float hot = 1.1f / PeakShaver.TruePeak(reference, 2);
            for (int i = 0; i < reference.Length; i++) reference[i] *= hot;

            AudioSpectrum target = analyzer.AnalyzeAudioBuffer(reference, Rate, 2);
            float[] master = analyzer.RenderMatch(_music(11, 0.3f, 0.4f, 5f, 0.1f), Rate, 2, target, null, MatchOptions.Default);

            analyzer.MeasureLoudness(master, Rate, 2).PeakToLoudnessDb
                .Should().BeGreaterThan(target.LoudnessStats!.PeakToLoudnessDb - 0.5f);
        }

        /// <summary>
        /// Matched to itself a song has to come back as it was. Anything else is the chain talking.
        /// </summary>
        [Fact]
        public void Match_ToItselfChangesNothing()
        {
            var analyzer = new AudioAnalyzer();
            float[] song = _music(4, 0.3f, 0.4f, 2f, 0.1f);
            AudioSpectrum own = analyzer.AnalyzeAudioBuffer(song, Rate, 2);

            float[] master = analyzer.RenderMatch(song, Rate, 2, own, null, MatchOptions.Default);
            AudioSpectrum after = analyzer.AnalyzeAudioBuffer(master, Rate, 2);

            _toneGap(after, own).Should().BeLessThan(0.1);
            after.LoudnessStats!.IntegratedLufs.Should().BeApproximately(own.LoudnessStats!.IntegratedLufs, 0.2f);
            after.LoudnessStats.PeakToLoudnessDb.Should().BeApproximately(own.LoudnessStats.PeakToLoudnessDb, 0.7f);
        }

        [Fact]
        public void MonoStaysMono()
        {
            var analyzer = new AudioAnalyzer();
            AudioSpectrum wide = analyzer.AnalyzeAudioBuffer(_music(5, 0.6f, 0.5f, 2f), Rate, 2);

            float[] twoChannels = analyzer.RenderMatch(_music(6, 0f, 0.2f, 3f, 0.1f), Rate, 2, wide, null, MatchOptions.Default);
            for (int i = 0; i < twoChannels.Length; i += 2)
                Math.Abs(twoChannels[i] - twoChannels[i + 1]).Should().BeLessThan(1e-4f);

            float[] stereo = _music(6, 0f, 0.2f, 3f, 0.1f);
            float[] one = new float[stereo.Length / 2];
            for (int i = 0; i < one.Length; i++) one[i] = stereo[i * 2];

            float[] mono = analyzer.RenderMatch(one, Rate, 1, wide, null, MatchOptions.Default);
            mono.Length.Should().Be(one.Length);
            analyzer.MeasureLoudness(mono, Rate, 1).IntegratedLufs.Should().BeApproximately(wide.LoudnessStats!.IntegratedLufs, 0.5f);
        }

        /// <summary>
        /// The quiet presets leave the dynamics of a normal mix alone, the club one makes it dense.
        /// </summary>
        [Fact]
        public void Presets_CompressOnlyAsMuchAsTheirLevelNeeds()
        {
            var analyzer = new AudioAnalyzer();
            float[] mix = _music(7, 0.3f, 0.3f, 3f, 0.1f);
            float plr = analyzer.MeasureLoudness(mix, Rate, 2).PeakToLoudnessDb;

            LoudnessInfo rendered(PlaybackSystem system) => analyzer.MeasureLoudness(
                analyzer.RenderMatch(mix, Rate, 2, analyzer.GetPresetTargetSpectrum(system),
                    AudioAnalyzer.GetAvailablePresets()[system], MatchOptions.Default), Rate, 2);

            LoudnessInfo studio = rendered(PlaybackSystem.StudioMonitors), club = rendered(PlaybackSystem.ClubPA);

            studio.IntegratedLufs.Should().BeApproximately(-18f, 0.3f);
            studio.PeakToLoudnessDb.Should().BeApproximately(plr, 1.5f);
            club.IntegratedLufs.Should().BeApproximately(-8f, 0.6f);
            club.PeakToLoudnessDb.Should().BeLessThan(plr - 2f);
        }

        /// <summary>
        /// Out of the box a reference gets 65% of its broad curve, a preset keeps all of its own.
        /// </summary>
        [Fact]
        public void EqAmount_IsPartialForAReferenceAndFullForAPreset()
        {
            var analyzer = new AudioAnalyzer();
            float[] source = _music(12, 0.25f, 0.15f, 3f, 0.1f);
            AudioSpectrum target = analyzer.AnalyzeAudioBuffer(_music(13, 0.25f, 0.5f, 3f, 0.1f), Rate, 2);
            AudioSpectrum club = analyzer.GetPresetTargetSpectrum(PlaybackSystem.ClubPA);
            PlaybackPreset preset = AudioAnalyzer.GetAvailablePresets()[PlaybackSystem.ClubPA];

            analyzer.RenderMatch(source, Rate, 2, target, null, new MatchOptions())
                .Should().Equal(analyzer.RenderMatch(source, Rate, 2, target, null, new MatchOptions { EqAmount = 0.65f, Smooth = true }));

            analyzer.RenderMatch(source, Rate, 2, club, preset, new MatchOptions())
                .Should().Equal(analyzer.RenderMatch(source, Rate, 2, club, preset, new MatchOptions { EqAmount = 1f }));
        }

        [Fact]
        public void Options_LimitTheMatch()
        {
            var analyzer = new AudioAnalyzer();
            float[] source = _music(8, 0.25f, 0.15f, 3f, 0.1f);
            AudioSpectrum before = analyzer.AnalyzeAudioBuffer(source, Rate, 2);
            AudioSpectrum target = analyzer.AnalyzeAudioBuffer(_music(9, 0.25f, 0.5f, 3f, 0.1f), Rate, 2);

            var levelOnly = new MatchOptions { EqAmount = 0f, WidthAmount = 0f, DynamicsAmount = 0f };
            AudioSpectrum after = analyzer.AnalyzeAudioBuffer(analyzer.RenderMatch(source, Rate, 2, target, null, levelOnly), Rate, 2);
            _toneGap(after, before).Should().BeLessThan(0.2);

            AudioSpectrum brighter = analyzer.AnalyzeAudioBuffer(
                analyzer.RenderMatch(source, Rate, 2, target, null, levelOnly with { Balance = 3f }), Rate, 2);

            float tilt(AudioSpectrum s) => _db(s.FrequencyBands[27]) - _db(s.FrequencyBands[7]);
            (tilt(brighter) - tilt(before)).Should().BeApproximately(6f, 0.7f);
        }
    }
}
