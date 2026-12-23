using System;
using System.Collections.Generic;
using OwnaudioNET.Effects.VST;
using OwnaudioNET.Interfaces;
using ME = OwnaudioNET.Effects;
using SM = OwnaudioNET.Effects.SmartMaster;
using EffectType = Ownaudio.Audio.Effects.EffectType;

namespace OwnaudioNET.Mixing;

/// <summary>
/// Pairs a managed effect with its native Rust twin and shoves the managed
/// parameters onto the native side. The mixer never calls Process — the twin
/// on the audio thread is the live DSP. Direct Process() / Matchering use a
/// separate standalone native instance (same engine, different handle).
/// VST3 has no adapter of its own — it is built from the plugin instance, not from a
/// type tag — but enable, mix and its latency still travel through Mirror. Any other
/// type with no adapter throws when it is added to a mixer.
/// </summary>
internal static class RustEffectAdapters
{
    /// <summary>Shared id: enable/bypass (0 = bypass).</summary>
    private const uint ParamEnabled = 0;

    /// <summary>Shared id: wet/dry mix (ignored where the native effect has none).</summary>
    private const uint ParamMix = 1;

    /// <summary>VST bridge only: plugin latency in frames, PARAM_LATENCY over there.</summary>
    private const uint ParamVstLatency = 2;

    /// <summary>One native param change (id + value) for the paired effect.</summary>
    internal delegate void ParamSink(uint paramId, float value);

    /// <summary>
    /// Managed effect type → native type + the mirror that pushes its params.
    /// </summary>
    private sealed record Adapter(EffectType Type, Action<IEffectProcessor, ParamSink> Mirror);

    /// <summary>
    /// Keyed by concrete managed effect type.
    /// </summary>
    private static readonly IReadOnlyDictionary<Type, Adapter> _adapters =
        new Dictionary<Type, Adapter>
        {
            [typeof(ME.ReverbEffect)]           = new Adapter(EffectType.Reverb, _mirrorReverb),
            [typeof(ME.OwnReverbEffect)]        = new Adapter(EffectType.OwnReverb, _mirrorOwnReverb),
            [typeof(ME.OwnCompressorEffect)]    = new Adapter(EffectType.OwnCompressor, _mirrorOwnCompressor),
            [typeof(ME.OwnDelayEffect)]         = new Adapter(EffectType.OwnDelay, _mirrorOwnDelay),
            [typeof(ME.OwnDynamicAmpEffect)]    = new Adapter(EffectType.OwnDynamicAmp, _mirrorOwnDynamicAmp),
            [typeof(ME.EqualizerEffect)]        = new Adapter(EffectType.Equalizer, _mirrorEqualizer),
            [typeof(ME.Equalizer30BandEffect)]  = new Adapter(EffectType.Equalizer30, _mirrorEqualizer30),
            [typeof(ME.CompressorEffect)]       = new Adapter(EffectType.Compressor, _mirrorCompressor),
            [typeof(ME.LimiterEffect)]          = new Adapter(EffectType.Limiter, _mirrorLimiter),
            [typeof(ME.DelayEffect)]            = new Adapter(EffectType.Delay, _mirrorDelay),
            [typeof(ME.ChorusEffect)]           = new Adapter(EffectType.Chorus, _mirrorChorus),
            [typeof(ME.DistortionEffect)]       = new Adapter(EffectType.Distortion, _mirrorDistortion),
            [typeof(ME.OverdriveEffect)]        = new Adapter(EffectType.Overdrive, _mirrorOverdrive),
            [typeof(ME.FlangerEffect)]          = new Adapter(EffectType.Flanger, _mirrorFlanger),
            [typeof(ME.PhaserEffect)]           = new Adapter(EffectType.Phaser, _mirrorPhaser),
            [typeof(ME.RotaryEffect)]           = new Adapter(EffectType.Rotary, _mirrorRotary),
            [typeof(ME.AutoGainEffect)]         = new Adapter(EffectType.AutoGain, _mirrorAutoGain),
            [typeof(ME.EnhancerEffect)]         = new Adapter(EffectType.Enhancer, _mirrorEnhancer),
            [typeof(ME.GateEffect)]             = new Adapter(EffectType.Gate, _mirrorGate),
            [typeof(ME.PitchShiftEffect)]       = new Adapter(EffectType.PitchShift, _mirrorPitchShift),
            [typeof(ME.DynamicAmpEffect)]       = new Adapter(EffectType.DynamicAmp, _mirrorDynamicAmp),
            [typeof(SM.SmartMasterEffect)]      = new Adapter(EffectType.SmartMaster, _mirrorSmartMaster),
        };

    /// <summary>
    /// Native effect type for a managed effect, if we have an adapter for it.
    /// </summary>
    internal static bool TryGetEffectType(IEffectProcessor effect, out EffectType effectType)
    {
        if (effect is not null && _adapters.TryGetValue(effect.GetType(), out Adapter? adapter))
        {
            effectType = adapter.Type;
            return true;
        }

        effectType = default;
        return false;
    }

    /// <summary>
    /// Pushes the managed effect's current params onto its native twin: always
    /// the common enable + mix, then the effect-specific ones.
    /// </summary>
    internal static void Mirror(IEffectProcessor effect, ParamSink sink)
    {
        if (effect is null) return;

        sink(ParamEnabled, effect.Enabled ? 1f : 0f);
        sink(ParamMix, effect.Mix);

        if (effect is VST3EffectProcessor vst)
            sink(ParamVstLatency, vst.LatencySamples);
        else if (_adapters.TryGetValue(effect.GetType(), out Adapter? adapter))
            adapter.Mirror(effect, sink);
    }


    private static void _mirrorReverb(IEffectProcessor e, ParamSink sink)
    {
        var r = (ME.ReverbEffect)e;
        sink(2, r.RoomSize);
        sink(3, r.Damping);
        sink(4, r.Width);
        sink(5, r.WetLevel);
        sink(6, r.DryLevel);
    }

    private static void _mirrorOwnReverb(IEffectProcessor e, ParamSink sink)
    {
        var r = (ME.OwnReverbEffect)e;
        sink(2, r.PreDelay);
        sink(3, r.Decay);
        sink(4, r.Size);
        sink(5, r.Damping);
        sink(6, r.LowDamping);
        sink(7, r.Diffusion);
        sink(8, r.ModRate);
        sink(9, r.ModDepth);
        sink(10, r.Width);
        sink(11, r.EarlyLevel);
        sink(12, r.LateLevel);
        sink(13, r.DuckDepth);
        sink(14, r.DuckAttack);
        sink(15, r.DuckRelease);
        sink(16, r.Freeze ? 1f : 0f);
    }

    private static void _mirrorOwnCompressor(IEffectProcessor e, ParamSink sink)
    {
        var c = (ME.OwnCompressorEffect)e;
        sink(2, c.Threshold);
        sink(3, c.Ratio);
        sink(4, c.Knee);
        sink(5, c.Attack);
        sink(6, c.Release);
        sink(7, c.AutoRelease ? 1f : 0f);
        sink(8, c.Lookahead);
        sink(9, (float)c.Detector);
        sink(10, (float)c.Topology);
        sink(11, c.StereoLink);
        sink(12, (float)c.ChannelMode);
        sink(13, c.SidechainHighPass);
        sink(14, c.Makeup);
        sink(15, c.AutoMakeup ? 1f : 0f);
        sink(16, c.Range);
    }

    private static void _mirrorOwnDelay(IEffectProcessor e, ParamSink sink)
    {
        var d = (ME.OwnDelayEffect)e;
        sink(2, d.TimeLeft);
        sink(3, d.TimeRight);
        sink(4, d.Feedback);
        sink(5, d.CrossFeedback);
        sink(6, (float)d.TimeMode);
        sink(7, d.Glide);
        sink(8, d.Drive);
        sink(9, d.LowCut);
        sink(10, d.HighCut);
        sink(11, d.Diffusion);
        sink(12, d.ModRate);
        sink(13, d.ModDepth);
        sink(14, d.DuckAmount);
        sink(15, d.DuckThreshold);
        sink(16, d.DuckAttack);
        sink(17, d.DuckRelease);
        sink(18, d.Width);
        sink(19, d.Freeze ? 1f : 0f);
    }

    private static void _mirrorOwnDynamicAmp(IEffectProcessor e, ParamSink sink)
    {
        var d = (ME.OwnDynamicAmpEffect)e;
        sink(2, d.TargetLoudness);
        sink(3, d.Window);
        sink(4, d.MaxBoost);
        sink(5, d.MaxCut);
        sink(6, d.RiseRate);
        sink(7, d.FallRate);
        sink(8, d.Tolerance);
        sink(9, d.Smoothing);
        sink(10, d.RelativeGate);
        sink(11, d.FreezeThreshold);
        sink(12, d.Ceiling);
        sink(13, d.LimiterEnabled ? 1f : 0f);
        sink(14, d.Lookahead);
        sink(15, d.LimiterRelease);
        sink(16, d.InitialGain);
    }

    private static void _mirrorEqualizer(IEffectProcessor e, ParamSink sink)
    {
        var q = (ME.EqualizerEffect)e;
        for (int i = 0; i < 10; i++)
            sink((uint)(2 + i), q.GetFilterGain(i));
    }

    private static void _mirrorEqualizer30(IEffectProcessor e, ParamSink sink)
    {
        var q = (ME.Equalizer30BandEffect)e;
        for (int i = 0; i < 30; i++)
        {
            sink((uint)(2 + i), q.GetFilterGain(i));
            //SetBandGain takes a Q and a centre too, and Matchering varies both
            sink((uint)(32 + i), q.GetBandQ(i));
            sink((uint)(62 + i), q.GetBandFrequency(i));
        }
    }

    private static void _mirrorCompressor(IEffectProcessor e, ParamSink sink)
    {
        var c = (ME.CompressorEffect)e;
        sink(2, c.Threshold);
        sink(3, c.Ratio);
        sink(4, c.AttackTime);
        sink(5, c.ReleaseTime);
        sink(6, c.MakeupGain);
        sink(7, c.KneeWidth);
    }

    private static void _mirrorLimiter(IEffectProcessor e, ParamSink sink)
    {
        var l = (ME.LimiterEffect)e;
        sink(2, l.Threshold);
        sink(3, l.Ceiling);
        sink(4, l.Release);
        sink(5, l.LookAheadMs);
    }

    private static void _mirrorDelay(IEffectProcessor e, ParamSink sink)
    {
        var d = (ME.DelayEffect)e;
        sink(2, d.Time);
        sink(3, d.Repeat);
        sink(4, d.Damping);
        sink(5, d.PingPong ? 1f : 0f);
    }

    private static void _mirrorChorus(IEffectProcessor e, ParamSink sink)
    {
        var c = (ME.ChorusEffect)e;
        sink(2, c.Rate);
        sink(3, c.Depth);
        sink(4, c.Voices);
    }

    private static void _mirrorDistortion(IEffectProcessor e, ParamSink sink)
    {
        var d = (ME.DistortionEffect)e;
        sink(2, d.Drive);
        sink(3, d.OutputGain);
    }

    private static void _mirrorOverdrive(IEffectProcessor e, ParamSink sink)
    {
        var o = (ME.OverdriveEffect)e;
        sink(2, o.Gain);
        sink(3, o.Tone);
        sink(4, o.OutputLevel);
    }

    private static void _mirrorFlanger(IEffectProcessor e, ParamSink sink)
    {
        var f = (ME.FlangerEffect)e;
        sink(2, f.Rate);
        sink(3, f.Depth);
        sink(4, f.Feedback);
    }

    private static void _mirrorPhaser(IEffectProcessor e, ParamSink sink)
    {
        var p = (ME.PhaserEffect)e;
        sink(2, p.Rate);
        sink(3, p.Depth);
        sink(4, p.Feedback);
        sink(5, p.Stages);
    }

    private static void _mirrorRotary(IEffectProcessor e, ParamSink sink)
    {
        var r = (ME.RotaryEffect)e;
        sink(2, r.HornSpeed);
        sink(3, r.RotorSpeed);
        sink(4, r.Intensity);
        sink(5, r.IsFast ? 1f : 0f);
    }

    private static void _mirrorAutoGain(IEffectProcessor e, ParamSink sink)
    {
        var a = (ME.AutoGainEffect)e;
        sink(2, a.TargetLevel);
        sink(3, a.AttackCoefficient);
        sink(4, a.ReleaseCoefficient);
        sink(5, a.MaximumGain);
        sink(6, a.MinimumGain);
        sink(7, a.GateThreshold);
    }

    private static void _mirrorEnhancer(IEffectProcessor e, ParamSink sink)
    {
        var h = (ME.EnhancerEffect)e;
        sink(2, h.Gain);
        sink(3, h.CutoffFrequency);
    }

    private static void _mirrorGate(IEffectProcessor e, ParamSink sink)
    {
        var g = (ME.GateEffect)e;
        sink(2, g.Threshold);
        sink(3, g.Attack);
        sink(4, g.Release);
        sink(5, g.Hold);
    }

    private static void _mirrorPitchShift(IEffectProcessor e, ParamSink sink)
    {
        var p = (ME.PitchShiftEffect)e;
        sink(2, p.Semitones);
    }

    private static void _mirrorDynamicAmp(IEffectProcessor e, ParamSink sink)
    {
        var d = (ME.DynamicAmpEffect)e;
        sink(2, d.TargetRmsLevelDb);
        sink(3, d.AttackTime);
        sink(4, d.ReleaseTime);
        sink(5, d.NoiseGateThresholdDb);
        sink(6, d.MaxGain);
        sink(7, d.MaxGainReductionDb);
        sink(8, d.RmsWindowSeconds);
        sink(9, d.MaxGainChangePerSecondDb);
        sink(10, d.InitialGain);
    }

    /// <summary>
    /// Mirrors the composite SmartMaster config onto its single native effect.
    /// Param layout matches the Rust smartmaster module: EQ gains 2–31 (dB),
    /// subharmonic 32–33, compressor 34–38, crossover 39, phase align 40–45,
    /// limiter 46–48, subsonic 49–50, knee 51, sub band levels 52–53, crossover
    /// switch 54, output trims 55–57, band limiters 58–59, PEQ 60–91.
    /// Enable/mix (0–1) come from the base Mirror.
    /// </summary>
    private static void _mirrorSmartMaster(IEffectProcessor e, ParamSink sink)
    {
        var sm = (SM.SmartMasterEffect)e;
        SM.SmartMasterConfig cfg = sm.GetConfiguration();

        float[] eqGains = sm.GraphicFilterGains();
        for (int i = 0; i < SM.SmartMasterConfig.EqBands; i++)
            sink((uint)(2 + i), eqGains[i]);

        sink(32, cfg.SubharmonicEnabled ? 1f : 0f);
        sink(33, cfg.SubharmonicMix);

        sink(34, cfg.CompressorEnabled ? 1f : 0f);
        sink(35, cfg.CompressorThreshold);
        sink(36, cfg.CompressorRatio);
        sink(37, cfg.CompressorAttack);
        sink(38, cfg.CompressorRelease);

        sink(39, cfg.CrossoverFrequency);

        float[] delays = cfg.TimeDelays;
        bool[] invert = cfg.PhaseInvert;
        float[] outGains = cfg.OutputGains;
        for (int ch = 0; ch < SM.SmartMasterConfig.AlignChannels; ch++)
        {
            sink((uint)(40 + ch), delays[ch]);
            sink((uint)(43 + ch), invert[ch] ? 1f : 0f);
            sink((uint)(55 + ch), outGains[ch]);
        }

        sink(46, cfg.LimiterThreshold);
        sink(47, cfg.LimiterCeiling);
        sink(48, cfg.LimiterRelease);

        sink(49, cfg.SubsonicEnabled ? 1f : 0f);
        sink(50, cfg.SubsonicFrequency);
        sink(51, cfg.CompressorKnee);
        sink(52, cfg.SubharmonicLowLevel);
        sink(53, cfg.SubharmonicHighLevel);
        sink(54, cfg.CrossoverEnabled ? 1f : 0f);
        sink(58, cfg.MainLimiterThreshold);
        sink(59, cfg.SubLimiterThreshold);

        SM.ParametricBand[] peq = cfg.ParametricEQ;
        for (int b = 0; b < SM.SmartMasterConfig.ParametricBands; b++)
        {
            uint id = (uint)(60 + b * 4);
            sink(id, (float)peq[b].Shape);
            sink(id + 1, peq[b].Frequency);
            sink(id + 2, peq[b].Q);
            sink(id + 3, peq[b].GainDb);
        }
    }
}
