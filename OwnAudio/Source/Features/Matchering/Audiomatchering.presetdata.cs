using OwnaudioNET.Effects;
using System.Collections.Generic;

namespace OwnaudioNET.Features.Matchering
{
    /// <summary>
    /// The baked-in playback system presets.
    /// </summary>
    partial class AudioAnalyzer
    {
        /// <summary>
        /// Copy of the preset table, safe to poke at.
        /// </summary>
        public static Dictionary<PlaybackSystem, PlaybackPreset> GetAvailablePresets()
        {
            return new Dictionary<PlaybackSystem, PlaybackPreset>(_systemPresets);
        }

        /// <summary>
        /// Curves and dynamics per playback system. Each FrequencyResponse row lines up
        /// with the 30 ISO bands, three lines of ten.
        /// </summary>
        private static readonly Dictionary<PlaybackSystem, PlaybackPreset> _systemPresets = new Dictionary<PlaybackSystem, PlaybackPreset>
        {
            [PlaybackSystem.ConcertPA] = new PlaybackPreset
            {
                Name = "Concert PA System",
                Description = "Large venue sound reinforcement, subs protected and nothing harsh at level",
                FrequencyResponse = new float[]
            {
                -9f, -6f, -3f, -1f, 0f, 0f, 0f, 0f, 0f, 0f,
                -0.5f, -1f, -1.5f, -1.5f, -1f, -0.5f, 0f, 0f, 0f, 0f,
                -0.5f, -1f, -1.5f, -1.5f, -1f, -0.5f, 0f, 0f, 0f, 0f
            },
                TargetLoudness = -14f,
                DynamicRange = 13f,
                Compression = new CompressionSettings
                {
                    Threshold = -18f,
                    Ratio = 1.5f,
                    AttackTime = 30f,
                    ReleaseTime = 150f,
                    MakeupGain = 0f
                },
                DynamicAmp = new DynamicAmpSettings
                {
                    TargetLevel = -14f,
                    AttackTime = 0.2f,
                    ReleaseTime = 0.8f,
                    MaxGain = 3f
                },
                Compressor = new OwnCompressorSettings
                {
                    ThresholdDb = -18f, Ratio = 1.5f, KneeDb = 8f,
                    AttackMs = 30f, ReleaseMs = 150f, AutoRelease = true, LookaheadMs = 2f,
                    Detector = OwnCompressorDetector.Rms,
                    ChannelMode = OwnCompressorChannelMode.MidSide, StereoLink = 0.8f,
                    SidechainHighPassHz = 60f, MakeupDb = 0f, RangeDb = 3f
                },
                Leveler = new OwnDynamicAmpSettings
                {
                    TargetLoudness = -14f, WindowSeconds = 20f, MaxBoostDb = 0f, MaxCutDb = 0f,
                    RiseRateDbPerSec = 0.5f, FallRateDbPerSec = 1f, ToleranceDb = 1.5f, SmoothingMs = 1000f,
                    RelativeGateLu = -10f,
                    CeilingDbtp = -1f, LookaheadMs = 5f, LimiterReleaseMs = 150f
                }
            },

            [PlaybackSystem.ClubPA] = new PlaybackPreset
            {
                Name = "Club/DJ Sound System",
                Description = "Loud and tight, weight in the subs and clear low mids",
                FrequencyResponse = new float[]
            {
                0f, +0.5f, +1f, +1.5f, +2f, +2f, +2f, +1f, 0f, -0.5f,
                -1.5f, -1.5f, -1.5f, -1.5f, -1f, -0.5f, 0f, 0f, 0f, 0f,
                0f, 0f, 0f, 0f, +0.5f, +0.5f, +1f, +1f, +1f, +0.5f
            },
                TargetLoudness = -8f,
                DynamicRange = 7.5f,
                Compression = new CompressionSettings
                {
                    Threshold = -16f,
                    Ratio = 2f,
                    AttackTime = 20f,
                    ReleaseTime = 80f,
                    MakeupGain = 0f
                },
                DynamicAmp = new DynamicAmpSettings
                {
                    TargetLevel = -8f,
                    AttackTime = 0.15f,
                    ReleaseTime = 0.6f,
                    MaxGain = 2.5f
                },
                Compressor = new OwnCompressorSettings
                {
                    ThresholdDb = -16f, Ratio = 2f, KneeDb = 6f,
                    AttackMs = 20f, ReleaseMs = 80f, AutoRelease = true, LookaheadMs = 2f,
                    Detector = OwnCompressorDetector.Peak,
                    ChannelMode = OwnCompressorChannelMode.LeftRight, StereoLink = 1f,
                    SidechainHighPassHz = 100f, MakeupDb = 0f, RangeDb = 4f
                },
                Leveler = new OwnDynamicAmpSettings
                {
                    TargetLoudness = -8f, WindowSeconds = 10f, MaxBoostDb = 0f, MaxCutDb = 0f,
                    RiseRateDbPerSec = 1f, FallRateDbPerSec = 2f, ToleranceDb = 1f, SmoothingMs = 500f,
                    RelativeGateLu = -10f,
                    CeilingDbtp = -0.5f, LookaheadMs = 5f, LimiterReleaseMs = 60f
                }
            },

            [PlaybackSystem.HiFiSpeakers] = new PlaybackPreset
            {
                Name = "Hi-Fi Home Speakers",
                Description = "As good as flat, dynamics untouched",
                FrequencyResponse = new float[]
            {
                0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f,
                0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f,
                0f, 0f, 0f, 0f, 0f, 0f, +0.5f, +0.5f, +0.5f, +0.5f
            },
                TargetLoudness = -16f,
                DynamicRange = 15f,
                Compression = new CompressionSettings
                {
                    Threshold = -20f,
                    Ratio = 1.2f,
                    AttackTime = 30f,
                    ReleaseTime = 200f,
                    MakeupGain = 0f
                },
                DynamicAmp = new DynamicAmpSettings
                {
                    TargetLevel = -16f,
                    AttackTime = 0.4f,
                    ReleaseTime = 1.5f,
                    MaxGain = 2f
                },
                Compressor = new OwnCompressorSettings
                {
                    ThresholdDb = -20f, Ratio = 1.2f, KneeDb = 12f,
                    AttackMs = 30f, ReleaseMs = 200f, AutoRelease = true, LookaheadMs = 2f,
                    Detector = OwnCompressorDetector.Rms,
                    ChannelMode = OwnCompressorChannelMode.MidSide, StereoLink = 0.9f,
                    SidechainHighPassHz = 30f, MakeupDb = 0f, RangeDb = 2f
                },
                Leveler = new OwnDynamicAmpSettings
                {
                    TargetLoudness = -16f, WindowSeconds = 30f, MaxBoostDb = 0f, MaxCutDb = 0f,
                    RiseRateDbPerSec = 0.5f, FallRateDbPerSec = 1f, ToleranceDb = 2f, SmoothingMs = 1500f,
                    RelativeGateLu = -8f,
                    CeilingDbtp = -1f, LookaheadMs = 5f, LimiterReleaseMs = 250f
                }
            },

            [PlaybackSystem.StudioMonitors] = new PlaybackPreset
            {
                Name = "Studio Near-Field Monitors",
                Description = "Flat reference, for checking a mix",
                FrequencyResponse = new float[]
            {
                0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f,
                0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f,
                0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f
            },
                TargetLoudness = -18f,
                DynamicRange = 17f,
                Compression = new CompressionSettings
                {
                    Threshold = -20f,
                    Ratio = 1.1f,
                    AttackTime = 30f,
                    ReleaseTime = 250f,
                    MakeupGain = 0f
                },
                DynamicAmp = new DynamicAmpSettings
                {
                    TargetLevel = -18f,
                    AttackTime = 0.5f,
                    ReleaseTime = 2f,
                    MaxGain = 1.5f
                },
                Compressor = new OwnCompressorSettings
                {
                    ThresholdDb = -20f, Ratio = 1.1f, KneeDb = 12f,
                    AttackMs = 30f, ReleaseMs = 250f, AutoRelease = true, LookaheadMs = 2f,
                    Detector = OwnCompressorDetector.Rms,
                    ChannelMode = OwnCompressorChannelMode.MidSide, StereoLink = 0.9f,
                    SidechainHighPassHz = 20f, MakeupDb = 0f, RangeDb = 1f
                },
                Leveler = new OwnDynamicAmpSettings
                {
                    TargetLoudness = -18f, WindowSeconds = 30f, MaxBoostDb = 0f, MaxCutDb = 0f,
                    RiseRateDbPerSec = 0.3f, FallRateDbPerSec = 0.6f, ToleranceDb = 2f, SmoothingMs = 2000f,
                    RelativeGateLu = -6f,
                    CeilingDbtp = -1f, LookaheadMs = 5f, LimiterReleaseMs = 300f
                }
            },

            [PlaybackSystem.Headphones] = new PlaybackPreset
            {
                Name = "Over-Ear Headphones",
                Description = "A little weight, the ear canal peak eased",
                FrequencyResponse = new float[]
            {
                +1.5f, +1.5f, +1.5f, +1.5f, +1.5f, +1.5f, +1f, +0.5f, 0f, 0f,
                0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f,
                0f, -0.5f, -1f, -1f, -1f, -0.5f, 0f, +0.5f, +0.5f, 0f
            },
                TargetLoudness = -14f,
                DynamicRange = 13f,
                Compression = new CompressionSettings
                {
                    Threshold = -20f,
                    Ratio = 1.5f,
                    AttackTime = 20f,
                    ReleaseTime = 120f,
                    MakeupGain = 0f
                },
                DynamicAmp = new DynamicAmpSettings
                {
                    TargetLevel = -14f,
                    AttackTime = 0.25f,
                    ReleaseTime = 1f,
                    MaxGain = 2.5f
                },
                Compressor = new OwnCompressorSettings
                {
                    ThresholdDb = -20f, Ratio = 1.5f, KneeDb = 8f,
                    AttackMs = 20f, ReleaseMs = 120f, AutoRelease = true, LookaheadMs = 2f,
                    Detector = OwnCompressorDetector.Rms,
                    ChannelMode = OwnCompressorChannelMode.MidSide, StereoLink = 0.8f,
                    SidechainHighPassHz = 50f, MakeupDb = 0f, RangeDb = 3f
                },
                Leveler = new OwnDynamicAmpSettings
                {
                    TargetLoudness = -14f, WindowSeconds = 20f, MaxBoostDb = 1f, MaxCutDb = 1f,
                    RiseRateDbPerSec = 0.5f, FallRateDbPerSec = 1f, ToleranceDb = 1.5f, SmoothingMs = 800f,
                    RelativeGateLu = -10f,
                    CeilingDbtp = -1f, LookaheadMs = 5f, LimiterReleaseMs = 150f
                }
            },

            [PlaybackSystem.Earbuds] = new PlaybackPreset
            {
                Name = "In-Ear Monitors/Earbuds",
                Description = "Low end the seal loses, less edge right at the eardrum",
                FrequencyResponse = new float[]
            {
                0f, +0.5f, +1f, +1f, +1f, +1f, +1f, +0.5f, 0f, 0f,
                0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, -0.5f,
                -1f, -1.5f, -1.5f, -1.5f, -1f, -1f, -1f, -0.5f, 0f, 0f
            },
                TargetLoudness = -13f,
                DynamicRange = 12f,
                Compression = new CompressionSettings
                {
                    Threshold = -18f,
                    Ratio = 1.8f,
                    AttackTime = 15f,
                    ReleaseTime = 100f,
                    MakeupGain = 0f
                },
                DynamicAmp = new DynamicAmpSettings
                {
                    TargetLevel = -13f,
                    AttackTime = 0.2f,
                    ReleaseTime = 0.7f,
                    MaxGain = 3f
                },
                Compressor = new OwnCompressorSettings
                {
                    ThresholdDb = -18f, Ratio = 1.8f, KneeDb = 8f,
                    AttackMs = 15f, ReleaseMs = 100f, AutoRelease = true, LookaheadMs = 2f,
                    Detector = OwnCompressorDetector.Rms,
                    ChannelMode = OwnCompressorChannelMode.MidSide, StereoLink = 0.8f,
                    SidechainHighPassHz = 80f, MakeupDb = 0f, RangeDb = 3f
                },
                Leveler = new OwnDynamicAmpSettings
                {
                    TargetLoudness = -13f, WindowSeconds = 10f, MaxBoostDb = 1.5f, MaxCutDb = 1.5f,
                    RiseRateDbPerSec = 1f, FallRateDbPerSec = 2f, ToleranceDb = 1f, SmoothingMs = 500f,
                    RelativeGateLu = -12f,
                    CeilingDbtp = -1f, LookaheadMs = 5f, LimiterReleaseMs = 120f
                }
            },

            [PlaybackSystem.CarStereo] = new PlaybackPreset
            {
                Name = "Car Stereo System",
                Description = "Less boom in the cabin, presence over the road noise",
                FrequencyResponse = new float[]
            {
                -3f, -2.5f, -2f, -1.5f, -1.5f, -0.5f, 0f, -0.5f, -1f, -1f,
                -1f, -1f, -0.5f, 0f, 0f, 0f, 0f, +0.5f, +0.5f, +1f,
                +1.5f, +1.5f, +1.5f, +1.5f, +1f, +0.5f, +0.5f, +0.5f, +0.5f, 0f
            },
                TargetLoudness = -11f,
                DynamicRange = 10f,
                Compression = new CompressionSettings
                {
                    Threshold = -18f,
                    Ratio = 2f,
                    AttackTime = 15f,
                    ReleaseTime = 100f,
                    MakeupGain = 0f
                },
                DynamicAmp = new DynamicAmpSettings
                {
                    TargetLevel = -11f,
                    AttackTime = 0.15f,
                    ReleaseTime = 0.5f,
                    MaxGain = 3f
                },
                Compressor = new OwnCompressorSettings
                {
                    ThresholdDb = -18f, Ratio = 2f, KneeDb = 6f,
                    AttackMs = 15f, ReleaseMs = 100f, AutoRelease = true, LookaheadMs = 2f,
                    Detector = OwnCompressorDetector.Rms,
                    ChannelMode = OwnCompressorChannelMode.LeftRight, StereoLink = 1f,
                    SidechainHighPassHz = 60f, MakeupDb = 0f, RangeDb = 4f
                },
                Leveler = new OwnDynamicAmpSettings
                {
                    TargetLoudness = -11f, WindowSeconds = 6f, MaxBoostDb = 2f, MaxCutDb = 2f,
                    RiseRateDbPerSec = 2f, FallRateDbPerSec = 4f, ToleranceDb = 1f, SmoothingMs = 400f,
                    RelativeGateLu = -20f,
                    CeilingDbtp = -1f, LookaheadMs = 5f, LimiterReleaseMs = 100f
                }
            },

            [PlaybackSystem.Television] = new PlaybackPreset
            {
                Name = "Television/Soundbar",
                Description = "Speech first, small drivers, late-night friendly",
                FrequencyResponse = new float[]
            {
                -9f, -8f, -6f, -4f, -2.5f, -1f, 0f, 0f, -0.5f, -1.5f,
                -1.5f, -1.5f, -1f, -0.5f, 0f, 0f, +0.5f, +1.5f, +2f, +2f,
                +2f, +2f, +2f, +1.5f, +1f, +0.5f, 0f, 0f, 0f, 0f
            },
                TargetLoudness = -14f,
                DynamicRange = 12f,
                Compression = new CompressionSettings
                {
                    Threshold = -20f,
                    Ratio = 2f,
                    AttackTime = 10f,
                    ReleaseTime = 100f,
                    MakeupGain = 0f
                },
                DynamicAmp = new DynamicAmpSettings
                {
                    TargetLevel = -14f,
                    AttackTime = 0.2f,
                    ReleaseTime = 0.9f,
                    MaxGain = 2.5f
                },
                Compressor = new OwnCompressorSettings
                {
                    ThresholdDb = -20f, Ratio = 2f, KneeDb = 8f,
                    AttackMs = 10f, ReleaseMs = 100f, AutoRelease = true, LookaheadMs = 3f,
                    Detector = OwnCompressorDetector.Rms,
                    ChannelMode = OwnCompressorChannelMode.LeftRight, StereoLink = 1f,
                    SidechainHighPassHz = 120f, MakeupDb = 0f, RangeDb = 4f
                },
                Leveler = new OwnDynamicAmpSettings
                {
                    TargetLoudness = -14f, WindowSeconds = 4f, MaxBoostDb = 2f, MaxCutDb = 2f,
                    RiseRateDbPerSec = 2f, FallRateDbPerSec = 4f, ToleranceDb = 1f, SmoothingMs = 300f,
                    RelativeGateLu = -20f,
                    CeilingDbtp = -2f, LookaheadMs = 5f, LimiterReleaseMs = 100f
                }
            },

            [PlaybackSystem.RadioBroadcast] = new PlaybackPreset
            {
                Name = "Radio Broadcast",
                Description = "Dense and even, inside the FM audio band",
                FrequencyResponse = new float[]
            {
                -6f, -4f, -2f, -0.5f, 0f, 0f, 0f, 0f, 0f, 0f,
                0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, +0.5f,
                +1f, +1f, +1f, +1f, +0.5f, +0.5f, 0f, 0f, -1f, -6f
            },
                TargetLoudness = -10f,
                DynamicRange = 9f,
                Compression = new CompressionSettings
                {
                    Threshold = -16f,
                    Ratio = 2.5f,
                    AttackTime = 5f,
                    ReleaseTime = 80f,
                    MakeupGain = 0f
                },
                DynamicAmp = new DynamicAmpSettings
                {
                    TargetLevel = -10f,
                    AttackTime = 0.1f,
                    ReleaseTime = 0.3f,
                    MaxGain = 4f
                },
                Compressor = new OwnCompressorSettings
                {
                    ThresholdDb = -16f, Ratio = 2.5f, KneeDb = 6f,
                    AttackMs = 5f, ReleaseMs = 80f, AutoRelease = true, LookaheadMs = 5f,
                    Detector = OwnCompressorDetector.Peak,
                    ChannelMode = OwnCompressorChannelMode.LeftRight, StereoLink = 1f,
                    SidechainHighPassHz = 80f, MakeupDb = 0f, RangeDb = 4f
                },
                Leveler = new OwnDynamicAmpSettings
                {
                    TargetLoudness = -10f, WindowSeconds = 3f, MaxBoostDb = 2f, MaxCutDb = 2f,
                    RiseRateDbPerSec = 3f, FallRateDbPerSec = 6f, ToleranceDb = 0.5f, SmoothingMs = 200f,
                    RelativeGateLu = -24f,
                    CeilingDbtp = -1f, LookaheadMs = 5f, LimiterReleaseMs = 60f
                }
            },

            [PlaybackSystem.Smartphone] = new PlaybackPreset
            {
                Name = "Smartphone/Tablet Speaker",
                Description = "Bass moved up to where a tiny driver can play it",
                FrequencyResponse = new float[]
            {
                -9f, -9f, -8f, -8f, -7f, -6.5f, -6f, -3f, -1f, 0f,
                +1.5f, +1.5f, +1.5f, +1.5f, +0.5f, 0f, 0f, 0f, 0f, +0.5f,
                +1f, +1f, +0.5f, -1.5f, -1.5f, -1.5f, -0.5f, 0f, 0f, -1f
            },
                TargetLoudness = -11f,
                DynamicRange = 10f,
                Compression = new CompressionSettings
                {
                    Threshold = -16f,
                    Ratio = 2.2f,
                    AttackTime = 5f,
                    ReleaseTime = 80f,
                    MakeupGain = 0f
                },
                DynamicAmp = new DynamicAmpSettings
                {
                    TargetLevel = -11f,
                    AttackTime = 0.1f,
                    ReleaseTime = 0.4f,
                    MaxGain = 4f
                },
                Compressor = new OwnCompressorSettings
                {
                    ThresholdDb = -16f, Ratio = 2.2f, KneeDb = 6f,
                    AttackMs = 5f, ReleaseMs = 80f, AutoRelease = true, LookaheadMs = 3f,
                    Detector = OwnCompressorDetector.Peak,
                    ChannelMode = OwnCompressorChannelMode.MidSide, StereoLink = 0.8f,
                    SidechainHighPassHz = 150f, MakeupDb = 0f, RangeDb = 4f
                },
                Leveler = new OwnDynamicAmpSettings
                {
                    TargetLoudness = -11f, WindowSeconds = 4f, MaxBoostDb = 2f, MaxCutDb = 2f,
                    RiseRateDbPerSec = 2f, FallRateDbPerSec = 4f, ToleranceDb = 0.5f, SmoothingMs = 250f,
                    RelativeGateLu = -20f,
                    CeilingDbtp = -1f, LookaheadMs = 5f, LimiterReleaseMs = 60f
                }
            }
        };
    }

    /// <summary>
    /// Playback systems we have a preset curve for.
    /// </summary>
    public enum PlaybackSystem
    {
        /// <summary>
        /// Large venue sound reinforcement.
        /// </summary>
        ConcertPA,

        /// <summary>
        /// Club / DJ rig, dance music.
        /// </summary>
        ClubPA,

        /// <summary>
        /// Hi-Fi home speakers.
        /// </summary>
        HiFiSpeakers,

        /// <summary>
        /// Near-field studio monitors.
        /// </summary>
        StudioMonitors,

        /// <summary>
        /// Over-ear headphones.
        /// </summary>
        Headphones,

        /// <summary>
        /// IEMs and earbuds.
        /// </summary>
        Earbuds,

        /// <summary>
        /// Car audio, compensated for road noise.
        /// </summary>
        CarStereo,

        /// <summary>
        /// TV or soundbar, dialogue first.
        /// </summary>
        Television,

        /// <summary>
        /// FM/AM broadcast chain.
        /// </summary>
        RadioBroadcast,

        /// <summary>
        /// Phone or tablet speaker.
        /// </summary>
        Smartphone
    }

    /// <summary>
    /// One playback system preset - curve plus its dynamics settings.
    /// </summary>
    public class PlaybackPreset
    {
        /// <summary>
        /// Display name.
        /// </summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>
        /// What it's meant for.
        /// </summary>
        public string Description { get; set; } = string.Empty;

        /// <summary>
        /// 30 band EQ curve in dB, 20Hz to 16kHz, on top of a neutral master.
        /// </summary>
        public float[] FrequencyResponse { get; set; } = new float[30];

        /// <summary>
        /// Target loudness in LUFS.
        /// </summary>
        public float TargetLoudness { get; set; }

        /// <summary>
        /// Peak to loudness ratio at the target loudness, dB: the ceiling minus the loudness.
        /// </summary>
        public float DynamicRange { get; set; }

        /// <summary>
        /// Compressor settings for this system, the older five-field form of <see cref="Compressor"/>.
        /// </summary>
        public CompressionSettings Compression { get; set; } = new CompressionSettings();

        /// <summary>
        /// AGC settings for this system, the older <see cref="DynamicAmpEffect"/> form.
        /// </summary>
        public DynamicAmpSettings DynamicAmp { get; set; } = new DynamicAmpSettings();

        /// <summary>
        /// The system's OwnCompressor. On a match its knee, timing, look-ahead, detector and key
        /// high-pass replace the measured ones, while threshold, ratio, range and the stereo
        /// handling stay measured.
        /// </summary>
        public OwnCompressorSettings Compressor { get; set; } = new OwnCompressorSettings();

        /// <summary>
        /// The system's OwnDynamicAmp. On a match its target, window, rates, tolerance, gates,
        /// true-peak ceiling and limiter timing replace the measured ones. MaxBoostDb and MaxCutDb
        /// are how far the rider may move in a render, a live profile gets the room it needs.
        /// </summary>
        public OwnDynamicAmpSettings Leveler { get; set; } = new OwnDynamicAmpSettings();
    }
}
