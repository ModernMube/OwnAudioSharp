using System;
using System.Collections.Generic;
using Logger;
using Ownaudio.Safe.Effects;
using OwnaudioNET.Effects;
using OwnaudioNET.Sources;

namespace OwnaudioNET.Features.Matchering;

/// <summary>
/// The offline render. Linear phase mid/side EQ, four bands of compression, a gentle bus
/// compressor, then gain, rider and true-peak limiter. The result is measured and what the
/// dynamics did to the tone and the level goes back into the next pass, which starts from the
/// untouched source again.
/// </summary>
partial class AudioAnalyzer
{
    #region Constants

    private const int RenderPasses = 3;

    /// <summary>
    /// Level the EQ and the compressors work at. Thresholds stay in range whatever came in.
    /// </summary>
    private const float WorkingLufs = -20f;

    private const float MaxWidthChangeDb = 4f;
    private const float WidenAboveHz = 125f;
    private const float MaxBandReductionDb = 4f;
    private const float MaxBusReductionDb = 2f;
    private const float RiderRoomDb = 2f;
    private const float MaxShaveDb = 3f;

    private static readonly float[] _bandAttackMs = { 30f, 20f, 12f, 6f };
    private static readonly float[] _bandReleaseMs = { 220f, 160f, 110f, 80f };

    #endregion

    #region Rendering

    private void _renderFile(string inputFile, string outputFile, AudioSpectrum target, PlaybackPreset? preset,
        MatchOptions options)
    {
        float[] audio;
        int channels, sampleRate;

        lock (_analyzerLock)
        {
            using var source = new FileSource(inputFile);

            if (source.Duration == 0)
                throw new InvalidOperationException($"Cannot load audio file: {inputFile}");

            audio = source.GetFloatAudioData(TimeSpan.Zero);
            channels = source.StreamInfo.Channels;
            sampleRate = source.StreamInfo.SampleRate;
        }

        float[] master = RenderMatch(audio, sampleRate, channels, target, preset, options);

        OwnaudioNET.Recording.WaveFile.Create(outputFile, master, sampleRate, channels, 24);
        Log.Info($"Processing completed: {outputFile}");
    }

    /// <summary>
    /// The whole chain on samples in memory. The source buffer is only read.
    /// </summary>
    internal float[] RenderMatch(float[] audio, int sampleRate, int channels, AudioSpectrum target,
        PlaybackPreset? preset, MatchOptions options)
    {
        options = options.Checked();

        AudioSpectrum source = AnalyzeAudioBuffer(audio, sampleRate, channels);
        var s = new Levels(source);

        float[] wanted = _calcEqAdjustments(source, target, options, preset);
        float[] width = _widthCurve(source, target, preset, options);
        float[] correction = new float[wanted.Length];

        OwnDynamicAmpSettings limiter = _limiterSettings(source, target, preset);
        float ceiling = limiter.CeilingDbtp;
        float trim = 0f, lastTrim = 0f, lastMissing = 0f;

        OwnCompressorSettings[]? bands = null;
        OwnCompressorSettings? bus = null;
        float[] master = new float[audio.Length / channels * channels];

        for (int pass = 1; ; pass++)
        {
            var (mid, side) = _midSideCurves(source, wanted, correction, width, WorkingLufs - s.Lufs);
            var filter = new MasteringFilter(sampleRate, _freqBands, mid, side);

            bands ??= _bandCompressors(_bandLevels(audio, sampleRate, channels, mid), source, target, preset, options);
            StandaloneEffect[] compressors = Array.ConvertAll(bands, b => NativeMastering.OwnCompressor(sampleRate, channels, b));

            filter.Process(audio, master, channels, compressors);
            foreach (var c in compressors) c.Dispose();

            LoudnessInfo shaped = MeasureLoudness(master, sampleRate, channels);
            if (pass == 1) bus = _busCompressor(shaped, source, target, preset, options);

            if (bus is not null)
            {
                using StandaloneEffect glue = NativeMastering.OwnCompressor(sampleRate, channels, bus);
                _runInPlace(master, channels, glue);
                shaped = MeasureLoudness(master, sampleRate, channels);
            }

            _pushToLevel(master, channels, shaped, limiter, trim);

            using (StandaloneEffect last = NativeMastering.OwnDynamicAmp(sampleRate, channels, limiter))
                _runInPlace(master, channels, last);

            float missing = limiter.TargetLoudness - MeasureLoudness(master, sampleRate, channels).IntegratedLufs;
            float over = _toDb(PeakShaver.TruePeak(master, channels)) - ceiling;
            float off = _toneError(source, wanted, _analyzeChannels(master, sampleRate, channels), out float[] residual);

            Log.Info($"Pass {pass}: {missing:+0.0;-0.0} LU to go, tone {off:F2} dB off, {over:+0.0;-0.0} dB to the ceiling, " +
                     $"limiter had {shaped.TruePeakDbtp + limiter.TargetLoudness - shaped.IntegratedLufs + trim - ceiling:F1} dB to take");

            if (pass == RenderPasses || (Math.Abs(missing) < 0.15f && off < 0.2f && over < 0.05f))
            {
                if (over > 0f) _gain(master, -over);
                return master;
            }

            if (over > 0f) limiter = limiter with { CeilingDbtp = limiter.CeilingDbtp - over };

            float gained = trim - lastTrim, step = 1.2f;
            if (gained > 0.2f) step = Math.Clamp(gained / Math.Max(lastMissing - missing, 0.1f), 1f, 3f);

            (lastTrim, lastMissing) = (trim, missing);
            trim = Math.Clamp(trim + missing * step, -4f, 6f);
            for (int i = 0; i < correction.Length; i++)
                correction[i] = Math.Clamp(correction[i] + residual[i], -3f, 3f);
        }
    }

    private static void _runInPlace(float[] audio, int channels, StandaloneEffect effect)
    {
        var chain = new[] { effect };
        NativeMastering.Render(audio, channels, chain);
        NativeMastering.CompensateLatency(audio, audio.Length, channels, chain);
    }

    private static void _gain(float[] audio, float db)
    {
        float gain = MathF.Pow(10f, db / 20f);
        for (int i = 0; i < audio.Length; i++) audio[i] *= gain;
    }

    /// <summary>
    /// Static gain to the target. When the limiter would have more than 3 dB to do, the very tips
    /// of the peaks get shaved off first, that is less audible than the limiter ducking for them.
    /// </summary>
    private static void _pushToLevel(float[] audio, int channels, LoudnessInfo shaped, OwnDynamicAmpSettings limiter, float trim)
    {
        float gainDb = limiter.TargetLoudness - shaped.IntegratedLufs + trim;
        _gain(audio, gainDb);

        float peakDb = shaped.TruePeakDbtp + gainDb;
        float shave = Math.Clamp((peakDb - limiter.CeilingDbtp - 3f) * 0.5f, 0f, MaxShaveDb);

        if (shave > 0f)
            PeakShaver.Process(audio, channels, MathF.Pow(10f, peakDb / 20f), MathF.Pow(10f, (peakDb - shave) / 20f));
    }

    #endregion

    #region Tone and Width

    /// <summary>
    /// Mid and side gains for the filter. The side gets the width change on top, and both move
    /// back a little so the band as a whole still lands on the EQ curve.
    /// </summary>
    private static (float[] Mid, float[] Side) _midSideCurves(AudioSpectrum source, float[] wanted, float[] correction,
        float[] width, float levelDb)
    {
        float[] mid = new float[wanted.Length];
        float[] side = new float[wanted.Length];

        for (int i = 0; i < wanted.Length; i++)
        {
            float balance = 0f;

            if (width[i] != 0f)
            {
                double m = (double)source.MidBands![i] * source.MidBands[i];
                double s = (double)source.SideBands![i] * source.SideBands[i];
                balance = (float)(10.0 * Math.Log10((m + s) / (m + s * Math.Pow(10.0, width[i] / 10.0))));
            }

            mid[i] = wanted[i] + correction[i] + balance + levelDb;
            side[i] = mid[i] + width[i];
        }

        return (mid, side);
    }

    /// <summary>
    /// What the side needs against the mid to be as wide as the reference, dB per band. The low
    /// end only ever gets narrower, and a band with next to no side in it isn't blown up.
    /// </summary>
    private static float[] _widthCurve(AudioSpectrum source, AudioSpectrum target, PlaybackPreset? preset, MatchOptions options)
    {
        float[] width = new float[_freqBands.Length];

        if (preset is not null || source.MidBands is null || source.SideBands is null || target.MidBands is null || target.SideBands is null)
            return width;

        if (!new Levels(source).Stereo || !new Levels(target).Stereo) return width;

        bool[] usable = new bool[width.Length];
        for (int i = 0; i < width.Length; i++)
        {
            float have = Math.Max(_toDb(source.SideBands[i]) - _toDb(source.MidBands[i]), -40f);
            float want = Math.Max(_toDb(target.SideBands[i]) - _toDb(target.MidBands[i]), -40f);

            usable[i] = _toDb(source.FrequencyBands[i]) > -80f;
            width[i] = want - have;
        }

        width = _contour(width, usable, 0.8f);

        for (int i = 0; i < width.Length; i++)
        {
            bool narrowOnly = _freqBands[i] < WidenAboveHz || _toDb(source.SideBands[i]) - _toDb(source.MidBands[i]) < StereoSideToMidDb;

            width[i] = _softLimit(narrowOnly ? Math.Min(width[i], 0f) : width[i], MaxWidthChangeDb) * options.WidthAmount * _insideLimits(_freqBands[i], options);
        }

        return width;
    }

    /// <summary>
    /// How far the rendered tone is from the source plus the curve. RMS over 100 Hz - 10 kHz.
    /// </summary>
    private static float _toneError(AudioSpectrum source, float[] wanted, AudioSpectrum rendered, out float[] residual)
    {
        residual = new float[wanted.Length];
        bool[] usable = new bool[wanted.Length];

        for (int i = 0; i < wanted.Length; i++)
        {
            float have = _toDb(rendered.FrequencyBands[i]), before = _toDb(source.FrequencyBands[i]);
            usable[i] = have > -80f && before > -80f;
            residual[i] = before + wanted[i] - have;
        }

        float offset = _midrangeMean(residual, usable);
        float sum = 0f;
        int count = 0;

        for (int i = 0; i < residual.Length; i++)
        {
            residual[i] = usable[i] ? residual[i] - offset : 0f;
            if (_freqBands[i] >= 100f && _freqBands[i] <= 10000f) { sum += residual[i] * residual[i]; count++; }
        }

        return MathF.Sqrt(sum / count);
    }

    #endregion

    #region Dynamics

    /// <summary>
    /// One compressor per band, set from how much looser the band is than the reference's. The
    /// threshold sits on the usual level of the band, so it holds the loud moments and leaves the
    /// rest. A preset has no bands to compare with, there the peak to loudness excess decides.
    /// </summary>
    private static OwnCompressorSettings[] _bandCompressors(float[][] levels, AudioSpectrum source, AudioSpectrum target,
        PlaybackPreset? preset, MatchOptions options)
    {
        var settings = new OwnCompressorSettings[levels.Length];
        float excess = new Levels(source).PeakToLoudness - new Levels(target).PeakToLoudness;

        for (int b = 0; b < settings.Length; b++)
        {
            float spread = _density(levels[b]);
            float reduction = preset is null
                ? (target.BandDensityDb is null ? 0f : spread - target.BandDensityDb[b])
                : excess * 0.25f;

            reduction = Math.Clamp(reduction, 0f, preset is null ? MaxBandReductionDb : 3f) * options.DynamicsAmount;
            reduction = Math.Min(reduction, spread * 0.6f);

            settings[b] = new OwnCompressorSettings
            {
                ThresholdDb = levels[b].Length == 0 ? 0f : Math.Clamp(_percentile(levels[b], 0.5f), -60f, 0f),
                Ratio = reduction < 0.3f ? 1f : Math.Clamp(spread / (spread - reduction), 1f, 2.5f),
                KneeDb = 6f,
                AttackMs = _bandAttackMs[b],
                ReleaseMs = _bandReleaseMs[b],
                AutoRelease = true,
                LookaheadMs = 2f,
                Detector = OwnCompressorDetector.Rms,
                RangeDb = reduction < 0.3f ? 0f : reduction + 1.5f
            };

            Log.Info($"Band {b + 1}: spread {spread:F1} dB, {settings[b].Ratio:F2}:1 over {settings[b].ThresholdDb:F1} dB, up to {settings[b].RangeDb:F1} dB");
        }

        return settings;
    }

    /// <summary>
    /// The glue. Never more than 2 dB at 2:1 whatever is missing, and half of that against a
    /// reference, where the bands know better what is loose. The limiter gets the rest. Null when
    /// the bands already got it dense enough.
    /// </summary>
    private static OwnCompressorSettings? _busCompressor(LoudnessInfo shaped, AudioSpectrum source, AudioSpectrum target,
        PlaybackPreset? preset, MatchOptions options)
    {
        float excess = shaped.PeakToLoudnessDb - new Levels(target).PeakToLoudness;
        float reduction = Math.Min(excess * 0.4f, preset is null ? MaxBusReductionDb / 2f : MaxBusReductionDb) * options.DynamicsAmount;
        if (excess < 1f || reduction < 0.3f) return null;

        float threshold = shaped.IntegratedLufs + Math.Clamp(shaped.PeakToLoudnessDb * 0.35f, 3f, 8f);
        float over = Math.Max(shaped.TruePeakDbtp - threshold, reduction * 2f);

        var settings = new OwnCompressorSettings
        {
            ThresholdDb = Math.Clamp(threshold, -60f, 0f),
            Ratio = Math.Clamp(over / (over - reduction), 1.1f, 2f),
            KneeDb = 8f,
            AttackMs = 30f,
            ReleaseMs = 150f,
            LookaheadMs = 2f,
            SidechainHighPassHz = _sidechainHighPass(source),
            RangeDb = reduction
        };

        if (preset is not null)
            settings = settings with
            {
                KneeDb = preset.Compressor.KneeDb,
                AttackMs = preset.Compressor.AttackMs,
                ReleaseMs = preset.Compressor.ReleaseMs,
                AutoRelease = preset.Compressor.AutoRelease,
                Detector = preset.Compressor.Detector,
                SidechainHighPassHz = preset.Compressor.SidechainHighPassHz
            };

        Log.Info($"Bus: {settings.Ratio:F2}:1 over {settings.ThresholdDb:F1} dB, up to {settings.RangeDb:F1} dB");

        return settings;
    }

    /// <summary>
    /// The last stage. The gain is static and goes on in front of it, the rider only gets a couple
    /// of dB, and only for the loudness range the limiter won't take out anyway. The more the
    /// limiter has to do the faster it lets go, a slow one would sit on the whole song. A reference peaking over our ceiling gets matched in density, not in level: as loud as it is
    /// under a lower ceiling would mean squashing the song harder than the reference ever was.
    /// </summary>
    private OwnDynamicAmpSettings _limiterSettings(AudioSpectrum source, AudioSpectrum target, PlaybackPreset? preset)
    {
        OwnDynamicAmpSettings planned = _levelerSettings(source, target, preset?.Compressor ?? new OwnCompressorSettings(), preset);

        var s = new Levels(source);
        var t = new Levels(target);

        float loudness = planned.TargetLoudness;
        if (preset is null) loudness = Math.Min(loudness, planned.CeilingDbtp - t.PeakToLoudness);

        float rangeExcess = s.Range - t.Range;
        float hot = s.PeakToLoudness - (planned.CeilingDbtp - loudness);
        float room = preset is null ? Math.Clamp((rangeExcess - 1f - Math.Max(hot, 0f) * 0.3f) * 0.5f, 0f, RiderRoomDb) : preset.Leveler.MaxBoostDb;

        return planned with
        {
            TargetLoudness = loudness,
            InitialGainDb = 0f,
            MaxBoostDb = room,
            MaxCutDb = room,
            WindowSeconds = Math.Max(planned.WindowSeconds, 3f),
            LimiterReleaseMs = Math.Min(planned.LimiterReleaseMs, Math.Clamp(150f - 14f * hot, 45f, 150f)),
            FreezeThresholdLufs = _shiftFreeze(planned.FreezeThresholdLufs, loudness - s.Lufs)
        };
    }

    #endregion
}
