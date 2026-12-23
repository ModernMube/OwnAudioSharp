using Logger;
using System;
using System.IO;

namespace OwnaudioNET.Features.Matchering
{
    /// <summary>
    /// Preset based matching - the target is a neutral master with the preset curve on it.
    /// </summary>
    partial class AudioAnalyzer
    {
        /// <summary>
        /// Third octave levels of an average commercial master, dB against 100 Hz: 5 dB per octave
        /// down between 100 Hz and 4 kHz in density terms, steeper above, cut under 40 Hz. After
        /// Pestana et al., Spectral Characteristics of Popular Commercial Recordings, AES 135.
        /// </summary>
        private static readonly float[] _neutralMaster = {
            -14f, -9.5f, -5.5f, -2.5f, -0.5f, +0.5f, +0.5f, 0f, -0.6f, -1.3f,
            -2f, -2.6f, -3.3f, -4f, -4.6f, -5.3f, -6f, -6.6f, -7.3f, -8f,
            -8.6f, -9.3f, -10f, -10.6f, -11.4f, -12.3f, -13.3f, -14.6f, -16.3f, -19.5f
        };

        /// <summary>
        /// Renders the source for a playback system.
        /// </summary>
        /// <param name="sourceFile"></param>
        /// <param name="outputFile"></param>
        /// <param name="system">Which preset to go for.</param>
        /// <param name="tempDirectory">Not used any more, nothing goes to disk on the way.</param>
        /// <param name="eqOnlyMode">Tone and level only, no compression.</param>
        public void ProcessWithEnhancedPreset(string sourceFile, string outputFile,
            PlaybackSystem system, string? tempDirectory = null, bool eqOnlyMode = false)
        {
            ProcessWithEnhancedPreset(sourceFile, outputFile, system,
                eqOnlyMode ? new MatchOptions { DynamicsAmount = 0f } : MatchOptions.Default);
        }

        /// <summary>
        /// The same with a say in how far it goes.
        /// </summary>
        public void ProcessWithEnhancedPreset(string sourceFile, string outputFile, PlaybackSystem system, MatchOptions options)
        {
            Log.Info($"=== PRESET PROCESSING: {_systemPresets[system].Name} ===");
            _renderFile(sourceFile, outputFile, GetPresetTargetSpectrum(system), _systemPresets[system], options);
        }

        /// <summary>
        /// The preset on a recording of the caller's own: its tone with the preset curve on top,
        /// at the preset's loudness, and matched like any reference.
        /// </summary>
        private AudioSpectrum _presetOnBase(string baseSampleFile, PlaybackPreset preset)
        {
            AudioSpectrum target = AnalyzeAudioFile(baseSampleFile);

            for (int i = 0; i < target.FrequencyBands.Length; i++)
                target.FrequencyBands[i] *= MathF.Pow(10f, preset.FrequencyResponse[i] / 20f);

            LoudnessInfo stats = target.LoudnessStats!;
            stats.IntegratedLufs = preset.TargetLoudness;
            stats.TruePeakDbtp = preset.Leveler.CeilingDbtp;

            return target;
        }

        /// <summary>
        /// Same preset run over a bunch of files.
        /// </summary>
        /// <param name="baseSampleFile">A recording the preset curve goes on instead of the neutral master, empty for none.</param>
        /// <param name="fileNameSuffix">Appended to each output name, defaults to the system name.</param>
        public void BatchProcessWithEnhancedPreset(string[] sourceFiles, string baseSampleFile,
            string outputDirectory, PlaybackSystem system, string? fileNameSuffix = null)
        {
            string? ownBaseSample = string.IsNullOrEmpty(baseSampleFile) ? null : baseSampleFile;
            if (ownBaseSample is not null && !File.Exists(ownBaseSample))
                throw new FileNotFoundException("Base sample not found.", ownBaseSample);

            Directory.CreateDirectory(outputDirectory);

            string suffix = fileNameSuffix ?? $"_{system.ToString().ToLower()}";
            PlaybackPreset preset = _systemPresets[system];

            AudioSpectrum target = ownBaseSample is null ? GetPresetTargetSpectrum(system) : _presetOnBase(ownBaseSample, preset);

            Log.Info($"=== BATCH PRESET PROCESSING: {preset.Name}, {sourceFiles.Length} files ===");

            foreach (string file in sourceFiles)
            {
                string outputFile = Path.Combine(outputDirectory, $"{Path.GetFileNameWithoutExtension(file)}{suffix}.wav");

                try
                {
                    _renderFile(file, outputFile, target, ownBaseSample is null ? preset : null, MatchOptions.Default);
                }
                catch (Exception ex)
                {
                    Log.Error($"Error processing {Path.GetFileName(file)}", ex);
                }
            }
        }
    }
}
